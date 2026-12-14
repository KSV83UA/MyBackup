using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MyBackup.Core.Config;
using MyBackup.Core.Restic;

namespace MyBackup.Core.Copies;

/// <summary>
/// FTP, FTPS или SFTP через rclone. Подключение описывается прямо в командной строке (:ftp,host=…:папка),
/// а пароль передаётся переменной окружения в виде, который понимает rclone, — в rclone.conf ничего не пишется.
/// </summary>
internal sealed class RclonePlace : Place
{
    private readonly string _rclone;
    private readonly string _configFile;
    private readonly string _root;
    private readonly Dictionary<string, string> _environment;
    private readonly string? _bwLimit;

    private RclonePlace(PlaceConfig config, string rclone, string configFile, Dictionary<string, string> environment, string? bwLimit)
        : base(config)
    {
        _rclone = rclone;
        _configFile = configFile;
        _environment = environment;
        _bwLimit = bwLimit;
        _root = RemoteRoot(config);
    }

    public static async Task<RclonePlace> OpenAsync(PlaceConfig config, AppConfig app, string? bwLimit, CancellationToken ct)
    {
        var rclone = ResticSettings.ResolveExecutable(app.Restic.RcloneExecutable);
        if (!File.Exists(rclone)) throw new FileNotFoundException($"не найден rclone: {rclone}");
        var environment = new Dictionary<string, string>();
        var password = Secrets.Reveal(config.Password);
        if (password.Length > 0)
            environment[config.Type == PlaceConfig.Sftp ? "RCLONE_SFTP_PASS" : "RCLONE_FTP_PASS"] =
                await ObscureAsync(rclone, app.RcloneConfigFile, password, ct).ConfigureAwait(false);
        return new RclonePlace(config, rclone, app.RcloneConfigFile, environment, bwLimit);
    }

    /// <summary>«:ftp,host='nas',port=21,user='backup',explicit_tls=true:/backup» — значения в кавычках.</summary>
    internal static string RemoteRoot(PlaceConfig p)
    {
        var sftp = p.Type == PlaceConfig.Sftp;
        var options = new List<string> { "host=" + Quote(p.Host?.Trim() ?? "") };
        if (p.Port is { } port) options.Add($"port={port}");
        else if (!sftp && p.FtpTls == "implicit") options.Add("port=990"); // rclone без порта идёт на 21
        if (!string.IsNullOrWhiteSpace(p.User)) options.Add("user=" + Quote(p.User.Trim()));
        if (sftp)
        {
            options.Add("disable_hashcheck=true"); // не запускать md5sum на сервере
        }
        else
        {
            options.Add("concurrency=5"); // FTP-серверы часто ограничивают число соединений; синхронизация — 2+2 потока
            if (p.FtpTls == "explicit") options.Add("explicit_tls=true");
            else if (p.FtpTls == "implicit") options.Add("tls=true");
            if (p.SkipCertificateCheck && p.FtpTls is "explicit" or "implicit") options.Add("no_check_certificate=true");
        }

        var path = (p.Path ?? "").Trim().Replace('\\', '/').TrimEnd('/');
        return $":{(sftp ? "sftp" : "ftp")},{string.Join(',', options)}:{path}";
    }

    private static string Quote(string value) => "'" + value.Replace("'", "''") + "'";

    private string Target(string rel)
    {
        rel = NormalizeRelative(rel);
        if (rel.Length == 0) return _root;
        return _root.EndsWith(':') || _root.EndsWith('/') ? _root + rel : _root + "/" + rel;
    }

    public override string RcloneTarget(string rel) => Target(rel);

    public override IReadOnlyDictionary<string, string> RcloneEnvironment => _environment;

    public override string Describe(string rel)
    {
        var scheme = Config.Type == PlaceConfig.Sftp ? "sftp" : Config.FtpTls is "explicit" or "implicit" ? "ftps" : "ftp";
        var path = Combine((Config.Path ?? "").Trim().Replace('\\', '/').Trim('/'), NormalizeRelative(rel));
        return $"{scheme}://{Config.Host?.Trim()}{(Config.Port is { } p ? ":" + p : "")}/{path}";
    }

    private ProcessStartInfo StartInfo(IEnumerable<string> args) => RcloneCli.StartInfo(_rclone, _configFile, args, _environment);

    private async Task RunAsync(CancellationToken ct, params string[] args)
    {
        var (code, _, stderr) = await RcloneCli.RunAsync(StartInfo(args), ct).ConfigureAwait(false);
        if (code != 0) throw new IOException(RcloneCli.ErrorText(stderr, code));
    }

    public List<string> LimitArgs() => _bwLimit is { Length: > 0 } ? ["--bwlimit", _bwLimit] : [];

    public override IReadOnlyList<string> RcloneSyncArgs =>
        [.. LimitArgs(), .. Config.Type == PlaceConfig.Ftp ? new[] { "--transfers", "2", "--checkers", "2" } : []];

    public override Task<PlaceUpload> CreateAsync(string rel, CancellationToken ct)
    {
        var final = Target(rel);
        var part = final + ".part";
        var psi = StartInfo(["rcat", part, "--retries", "1", .. LimitArgs()]);
        psi.RedirectStandardInput = true;
        psi.RedirectStandardError = true;
        psi.RedirectStandardOutput = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.StandardErrorEncoding = Encoding.UTF8;
        var process = Process.Start(psi) ?? throw new IOException("rclone не запустился");
        var stderr = new List<string>();
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null) lock (stderr) stderr.Add(e.Data);
        };
        process.OutputDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();
        return Task.FromResult<PlaceUpload>(new Upload(this, process, stderr, part, final, ct));
    }

    public override Task DeleteAsync(string rel, CancellationToken ct) => RunAsync(ct, "deletefile", Target(rel));

    public override async Task<IReadOnlyList<PlaceEntry>> ListFilesAsync(string relDir, CancellationToken ct)
    {
        var list = new List<PlaceEntry>();
        foreach (var e in await ListJsonAsync(relDir, "--files-only", ct).ConfigureAwait(false))
            list.Add(new PlaceEntry(e.GetProperty("Name").GetString()!, e.GetProperty("Size").GetInt64(),
                e.TryGetProperty("ModTime", out var t) && t.TryGetDateTimeOffset(out var m) ? m : DateTimeOffset.MinValue));
        return list;
    }

    public override async Task<IReadOnlyList<string>> ListDirsAsync(string relDir, CancellationToken ct) =>
        (await ListJsonAsync(relDir, "--dirs-only", ct).ConfigureAwait(false)).Select(e => e.GetProperty("Name").GetString()!).ToList();

    private async Task<List<JsonElement>> ListJsonAsync(string relDir, string filter, CancellationToken ct)
    {
        var (code, stdout, stderr) = await RcloneCli.RunAsync(StartInfo(["lsjson", Target(relDir), filter]), ct).ConfigureAwait(false);
        if (code == 3) return []; // папки нет
        if (code != 0) throw new IOException(RcloneCli.ErrorText(stderr, code));
        using var doc = JsonDocument.Parse(string.Join('\n', stdout));
        return doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    public override Task PurgeAsync(string relDir, CancellationToken ct)
    {
        if (NormalizeRelative(relDir).Length == 0) throw new InvalidOperationException("нельзя удалять корень места");
        return RunAsync(ct, "purge", Target(relDir));
    }

    /// <summary>Пароль в виде, который rclone принимает в настройках (rclone obscure), — через stdin, не в командной строке.</summary>
    private static async Task<string> ObscureAsync(string rclone, string configFile, string password, CancellationToken ct)
    {
        var psi = RcloneCli.StartInfo(rclone, configFile, ["obscure", "-"]);
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        using var process = Process.Start(psi) ?? throw new IOException("rclone не запустился");
        await process.StandardInput.WriteAsync(password.AsMemory(), ct).ConfigureAwait(false);
        process.StandardInput.Close();
        var output = await process.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        var error = await process.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        if (process.ExitCode != 0 || output.Trim().Length == 0) throw new IOException($"rclone obscure: {error.Trim()}");
        return output.Trim();
    }

    /// <summary>Поток в stdin «rclone rcat имя.part»; по завершении — переименование в окончательное имя.</summary>
    private sealed class Upload : PlaceUpload
    {
        private readonly RclonePlace _place;
        private readonly Process _process;
        private readonly List<string> _stderr;
        private readonly string _part;
        private readonly string _final;
        private readonly CancellationTokenRegistration _cancel;
        private bool _done;

        public Upload(RclonePlace place, Process process, List<string> stderr, string part, string final, CancellationToken ct)
        {
            _place = place;
            _process = process;
            _stderr = stderr;
            _part = part;
            _final = final;
            // Отмена: rclone закрывается, запись в его stdin обрывается ошибкой.
            _cancel = ct.Register(Kill);
        }

        private Stream? _stream;

        public override Stream Stream => _stream ??= new PipeStream(this, _process.StandardInput.BaseStream);

        /// <summary>Запись оборвалась — значит, rclone завершился; настоящая причина (вход, нет места) — в его выводе.</summary>
        private IOException Explain(IOException e)
        {
            try
            {
                if (!_process.WaitForExit(TimeSpan.FromSeconds(15)) || _process.ExitCode == 0) return e;
                // С таймаутом WaitForExit не ждёт, пока дочитается вывод rclone: строка с причиной могла не успеть
                // прийти, и в сообщение попадала служебная «Config file … not found». Без таймаута — дождётся.
                _process.WaitForExit();
            }
            catch (InvalidOperationException)
            {
                return e;
            }

            string[] lines;
            lock (_stderr) lines = _stderr.ToArray();
            return new IOException(RcloneCli.ErrorText(lines, _process.ExitCode), e);
        }

        private sealed class PipeStream(Upload owner, Stream inner) : Stream
        {
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                try
                {
                    inner.Write(buffer, offset, count);
                }
                catch (IOException e)
                {
                    throw owner.Explain(e);
                }
            }

            // Все записи — синхронные. stdin процесса — буферизованный FileStream над синхронным каналом: вперемешку
            // синхронные (заголовки zip) и асинхронные (данные) записи в нём меняли порядок байтов — архив на FTP
            // получался испорченным. Отмена — rclone закрывается, и запись обрывается ошибкой.
            public override void Write(ReadOnlySpan<byte> buffer)
            {
                try
                {
                    inner.Write(buffer);
                }
                catch (IOException e)
                {
                    throw owner.Explain(e);
                }
            }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Write(buffer.Span);
                return ValueTask.CompletedTask;
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override void Flush()
            {
                try
                {
                    inner.Flush();
                }
                catch (IOException e)
                {
                    throw owner.Explain(e);
                }
            }

            public override Task FlushAsync(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Flush();
                return Task.CompletedTask;
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }

        public override async Task CompleteAsync(CancellationToken ct)
        {
            try
            {
                await Stream.FlushAsync(ct).ConfigureAwait(false);
                _process.StandardInput.Close();
            }
            catch (IOException)
            {
                // rclone уже завершился — причина будет в коде выхода
            }

            await _process.WaitForExitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (_process.ExitCode != 0)
            {
                string[] lines;
                lock (_stderr) lines = _stderr.ToArray();
                throw new IOException(RcloneCli.ErrorText(lines, _process.ExitCode));
            }

            await _place.RunAsync(ct, "moveto", _part, _final).ConfigureAwait(false);
            _done = true;
        }

        private void Kill()
        {
            try
            {
                if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // уже завершился
            }
        }

        public override async ValueTask DisposeAsync()
        {
            await _cancel.DisposeAsync().ConfigureAwait(false);
            if (!_done)
            {
                Kill();
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));
                    await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                    await _place.RunAsync(cts.Token, "deletefile", _part).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // недописанный .part удалит очистка старых копий
                }
            }

            _process.Dispose();
        }
    }
}
