using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MyBackup.Core.Config;
using MyBackup.Core.Util;

namespace MyBackup.Core.Restic;

public sealed record ResticSettings
{
    public required string ExecutablePath { get; init; }
    public required string Repository { get; init; }
    public required string Password { get; init; }

    /// <summary>Название сервера (--host); пусто — снимки всех серверов (режим восстановления).</summary>
    public required string Host { get; init; }
    public string? CacheDirectory { get; init; }
    public required string TempDirectory { get; init; }
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();
    public int? PackSizeMiB { get; init; }
    public string? Compression { get; init; }

    /// <summary>rclone.exe — для хранилищ вида rclone:облако:путь (Google Диск, OneDrive…).</summary>
    public string? RcloneExecutable { get; init; }

    /// <summary>Настройки rclone с токенами облаков: в папке данных MyBackup, а не в профиле пользователя.</summary>
    public string? RcloneConfigFile { get; init; }

    public static string ResolveExecutable(string configured)
    {
        var exe = System.Environment.ExpandEnvironmentVariables(configured);
        return Path.IsPathRooted(exe) ? exe : Path.Combine(AppContext.BaseDirectory, exe);
    }

    public static ResticSettings FromConfig(AppConfig config)
    {
        return new ResticSettings
        {
            ExecutablePath = ResolveExecutable(config.Restic.Executable),
            Repository = Secrets.Reveal(config.Restic.Repository),
            Password = Secrets.Reveal(config.Restic.Password),
            Host = config.ServerName,
            CacheDirectory = string.IsNullOrWhiteSpace(config.Restic.CacheDirectory)
                ? Path.Combine(config.ResolvedDataDirectory, "cache")
                : System.Environment.ExpandEnvironmentVariables(config.Restic.CacheDirectory),
            TempDirectory = config.StagingDirectory,
            Environment = config.Restic.Environment.ToDictionary(kv => kv.Key, kv => Secrets.Reveal(kv.Value)),
            PackSizeMiB = config.Restic.PackSizeMiB,
            Compression = config.Restic.Compression,
            RcloneExecutable = ResolveExecutable(config.Restic.RcloneExecutable),
            RcloneConfigFile = config.RcloneConfigFile,
        };
    }
}

/// <summary>Обёртка над restic.exe: собирает аргументы, читает JSON-вывод, классифицирует результат.</summary>
public sealed class ResticRunner(ResticSettings settings, ILogger logger)
{
    public ResticSettings Settings => settings;

    public async Task<ResticBackupResult> BackupAsync(ResticBackupRequest request, int? limitUploadKiB,
        IProgress<ResticStatus>? progress, CancellationToken ct)
    {
        var args = new List<string> { "backup", "--json", "--host=" + settings.Host };
        foreach (var tag in request.Tags)
        {
            args.Add("--tag");
            args.Add(SanitizeTag(tag));
        }

        if (request.UseVss) args.Add("--use-fs-snapshot");
        foreach (var pattern in request.IExcludes)
        {
            args.Add("--iexclude");
            args.Add(pattern);
        }

        AddUploadOptions(args, limitUploadKiB);

        string? listFile = null;
        if (request.Stdin is { } stdin)
        {
            args.Add("--stdin-from-command");
            args.Add("--stdin-filename");
            args.Add(stdin.FileName);
            args.Add("--");
            args.Add(stdin.Command);
            args.AddRange(stdin.Arguments);
        }
        else
        {
            if (request.Paths.Count == 0) throw new ArgumentException("Нет путей для копирования", nameof(request));
            Directory.CreateDirectory(settings.TempDirectory);
            listFile = Path.Combine(settings.TempDirectory, $"files-{Guid.NewGuid():N}.lst");
            // --files-from-raw: пути разделены нулевым символом, без проблем с пробелами и \r\n
            var content = string.Join('\0', request.Paths) + "\0";
            await File.WriteAllTextAsync(listFile, content, new UTF8Encoding(false), ct).ConfigureAwait(false);
            args.Add("--files-from-raw");
            args.Add(listFile);
        }

        ResticSummary? summary = null;
        string? exitError = null;
        var itemErrors = new List<string>();
        var stderr = new List<string>();
        var sync = new object();

        void Handle(string line, bool fromStderr)
        {
            var msg = ResticJson.TryParse(line);
            if (msg is null)
            {
                if (fromStderr && !string.IsNullOrWhiteSpace(line))
                {
                    lock (sync) stderr.Add(line);
                    logger.LogWarning("restic: {Line}", line);
                }

                return;
            }

            switch (msg.MessageType)
            {
                case "status":
                    progress?.Report(msg.ToStatus());
                    break;
                case "summary":
                    summary = msg.ToSummary();
                    break;
                case "error":
                    var text = string.IsNullOrEmpty(msg.Item) ? msg.ErrorText : $"{msg.Item}: {msg.ErrorText}";
                    lock (sync) itemErrors.Add(text);
                    logger.LogWarning("restic ({During}): {Error}", msg.During, text);
                    break;
                case "exit_error":
                    exitError = msg.Message;
                    break;
            }
        }

        int exitCode;
        try
        {
            exitCode = await ProcessRunner.RunAsync(CreateStartInfo(args, request.Environment),
                l => Handle(l, false), l => Handle(l, true), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new ResticBackupResult
            {
                ExitCode = -1, Outcome = ResticOutcome.Cancelled, ItemErrors = itemErrors,
                ErrorMessage = "запуск прерван",
            };
        }
        finally
        {
            if (listFile is not null) TryDelete(listFile);
        }

        var outcome = ResticJson.Classify(exitCode);
        string? error = null;
        if (outcome is not ResticOutcome.Success)
        {
            List<string> tail;
            lock (sync) tail = stderr.Where(l => !Rclone.IsNotice(l)).TakeLast(5).ToList();
            error = exitError ?? (tail.Count > 0 ? string.Join(" | ", tail) : null) ?? ResticJson.DescribeExitCode(exitCode);
            if (exitCode is 10 or 11 or 12) error = $"{ResticJson.DescribeExitCode(exitCode)} ({error})";
        }

        return new ResticBackupResult
        {
            ExitCode = exitCode, Outcome = outcome, Summary = summary, ItemErrors = itemErrors, ErrorMessage = error,
        };
    }

    /// <summary>true — хранилище есть, false — нет (код 10), null — не удалось проверить (сеть, пароль).</summary>
    public async Task<(bool? Exists, string? Error)> RepositoryExistsAsync(CancellationToken ct)
    {
        var r = await RunAsync(["cat", "config"], ct, quiet: true).ConfigureAwait(false);
        return r.ExitCode switch
        {
            0 => (true, null),
            10 => (false, null),
            _ => (null, r.ErrorMessage),
        };
    }

    public Task<ResticCommandResult> InitAsync(CancellationToken ct) => RunAsync(["init"], ct);

    public Task<ResticCommandResult> UnlockAsync(CancellationToken ct) => RunAsync(["unlock"], ct);

    public async Task<IReadOnlyList<ResticSnapshot>> SnapshotsAsync(IReadOnlyCollection<string>? tags, CancellationToken ct)
    {
        var args = new List<string> { "snapshots", "--json", "--no-lock" };
        if (!string.IsNullOrEmpty(settings.Host)) args.Add("--host=" + settings.Host);
        if (tags is { Count: > 0 })
        {
            args.Add("--tag");
            args.Add(string.Join(',', tags.Select(SanitizeTag)));
        }

        var r = await RunAsync(args, ct).ConfigureAwait(false);
        if (!r.Success) throw new InvalidOperationException(r.ErrorMessage ?? ResticJson.DescribeExitCode(r.ExitCode));
        return JsonSerializer.Deserialize<List<ResticSnapshot>>(r.Stdout, ResticJson.Options) ?? [];
    }

    /// <summary>
    /// После смены названия сервера: снимки MyBackup, сделанные под прежним названием, переводятся на текущее
    /// (restic rewrite --new-host --forget). Меняются только записи о снимках, данные не копируются.
    /// Возвращает число переименованных снимков; если хранилища ещё нет — 0.
    /// </summary>
    public async Task<int> RenameHostAsync(string fromHost, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(fromHost) || fromHost == settings.Host)
            throw new ArgumentException("Прежнее название не указано или совпадает с текущим", nameof(fromHost));

        var (exists, error) = await RepositoryExistsAsync(ct).ConfigureAwait(false);
        if (exists == false) return 0;
        if (exists is null) throw new InvalidOperationException("Хранилище недоступно: " + error);

        var list = await RunAsync(["snapshots", "--json", "--no-lock", "--host=" + fromHost, "--tag", "mybackup"], ct, quiet: true)
            .ConfigureAwait(false);
        if (!list.Success) throw new InvalidOperationException(list.ErrorMessage ?? ResticJson.DescribeExitCode(list.ExitCode));
        var count = (JsonSerializer.Deserialize<List<ResticSnapshot>>(list.Stdout, ResticJson.Options) ?? []).Count;
        if (count == 0) return 0;

        var r = await RunAsync(["rewrite", "--host=" + fromHost, "--tag", "mybackup", "--new-host=" + settings.Host, "--forget"], ct)
            .ConfigureAwait(false);
        if (!r.Success) throw new InvalidOperationException(r.ErrorMessage ?? ResticJson.DescribeExitCode(r.ExitCode));
        logger.LogInformation("Снимки «{From}» переименованы в «{To}»: {Count}", fromHost, settings.Host, count);
        return count;
    }

    /// <summary>Содержимое одной папки снимка (без вложенных); с <paramref name="includeSelf"/> — и сама папка или файл.</summary>
    public async Task<IReadOnlyList<ResticNode>> LsAsync(string snapshot, string path, CancellationToken ct, bool includeSelf = false)
    {
        var r = await RunAsync(["ls", "--json", "--no-lock", snapshot, path], ct, quiet: true).ConfigureAwait(false);
        if (!r.Success) throw new InvalidOperationException(r.ErrorMessage ?? ResticJson.DescribeExitCode(r.ExitCode));

        var self = path.TrimEnd('/');
        var nodes = new List<ResticNode>();
        foreach (var line in r.Stdout.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            if (!doc.RootElement.TryGetProperty("struct_type", out var st) || st.GetString() != "node") continue;
            var node = doc.RootElement.Deserialize<ResticNode>(ResticJson.Options);
            if (node is null || !includeSelf && node.Path.TrimEnd('/') == self) continue; // сама запрошенная папка
            nodes.Add(node);
        }

        return nodes;
    }

    /// <summary>
    /// Файл из снимка — как есть, папку — zip-архивом (restic dump) прямо в <paramref name="output"/>.
    /// Для папки снимок указывается как «id:родитель», чтобы в архиве была только сама папка, а не весь путь.
    /// </summary>
    public async Task DumpAsync(string snapshot, string path, bool asZip, Stream output, CancellationToken ct)
    {
        var args = new List<string> { "dump", "--no-lock", "--quiet" };
        if (asZip)
        {
            args.Add("--archive");
            args.Add("zip");
        }

        args.Add(snapshot);
        args.Add(path);

        var psi = CreateStartInfo(args, null);
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.StandardErrorEncoding = Encoding.UTF8;

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("restic не запустился");
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.StandardOutput.BaseStream.CopyToAsync(output, ct).ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception) when (!process.HasExited)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // уже завершился
            }

            throw;
        }

        var errors = await stderr.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            var message = errors.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
            throw new InvalidOperationException(message ?? ResticJson.DescribeExitCode(process.ExitCode));
        }
    }

    /// <summary>
    /// Папка снимка (или весь снимок, path = "/") — в папку <paramref name="target"/>: restic restore "id:путь" --target.
    /// Ход восстановления — из JSON-вывода restic, примерно раз в 5 секунд.
    /// </summary>
    public async Task RestoreFolderAsync(string snapshotId, string path, string target, Action<RestoreProgress>? progress,
        CancellationToken ct)
    {
        var snapshot = path == "/" ? snapshotId : $"{snapshotId}:{path.TrimEnd('/')}";
        string? lastError = null;
        var stderr = new List<string>();
        var code = await ProcessRunner.RunAsync(
            CreateStartInfo(["restore", "--json", "--no-lock", snapshot, "--target", target], null),
            line =>
            {
                var p = RestoreProgress.TryParse(line, out var error);
                if (p is not null) progress?.Invoke(p);
                if (error is not null) lastError = error;
            },
            line =>
            {
                var msg = ResticJson.TryParse(line);
                if (msg?.MessageType is "exit_error" or "error") lastError = msg.MessageType == "error" ? msg.ErrorText : msg.Message;
                else if (!string.IsNullOrWhiteSpace(line)) lock (stderr) stderr.Add(line.Trim());
            }, ct).ConfigureAwait(false);

        if (code != 0)
            throw new InvalidOperationException(lastError ?? stderr.LastOrDefault() ?? ResticJson.DescribeExitCode(code));
    }

    /// <summary>
    /// Файл из снимка (.bak, .dt, дамп PostgreSQL) — в файл <paramref name="targetFile"/> через restic dump:
    /// restore с --include воссоздал бы всю цепочку папок. Пишется во временный файл, готовый переименовывается.
    /// </summary>
    public async Task RestoreFileAsync(string snapshotId, string path, long? size, string targetFile,
        Action<RestoreProgress>? progress, CancellationToken ct)
    {
        var part = targetFile + ".part";
        var counting = new CountingStream(new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 20));
        using var stop = new CancellationTokenSource();
        var reporter = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), stop.Token).ConfigureAwait(false);
                    progress?.Invoke(RestoreProgress.ForFile(counting.Written, size));
                }
            }
            catch (OperationCanceledException)
            {
                // готово
            }
        }, CancellationToken.None);

        try
        {
            await using (counting)
            {
                await DumpAsync(snapshotId, path, asZip: false, counting, ct).ConfigureAwait(false);
            }

            File.Move(part, targetFile);
            progress?.Invoke(RestoreProgress.ForFile(counting.Written, counting.Written));
        }
        catch
        {
            TryDelete(part);
            throw;
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await reporter.ConfigureAwait(false);
        }
    }

    /// <summary>Удаляет старые снимки по правилам хранения отдельно для каждого источника (группировка по тегам).</summary>
    public Task<ResticCommandResult> ForgetAsync(RetentionConfig retention, int? limitUploadKiB, CancellationToken ct)
    {
        var args = new List<string>
        {
            "forget", "--host=" + settings.Host, "--tag", "mybackup", "--group-by", "host,tags",
            "--keep-daily", retention.KeepDaily.ToString(), "--keep-weekly", retention.KeepWeekly.ToString(),
            "--keep-monthly", retention.KeepMonthly.ToString(),
        };
        if (retention.Prune) args.Add("--prune");
        AddUploadOptions(args, limitUploadKiB);
        return RunAsync(args, ct);
    }

    public async Task<ResticCommandResult> RunAsync(IReadOnlyList<string> args, CancellationToken ct, bool quiet = false)
    {
        var stdout = new StringBuilder();
        var stderr = new List<string>();
        string? exitError = null;
        var sync = new object();

        var exitCode = await ProcessRunner.RunAsync(CreateStartInfo(args, null),
            line =>
            {
                lock (sync) stdout.AppendLine(line);
            },
            line =>
            {
                var msg = ResticJson.TryParse(line);
                if (msg?.MessageType == "exit_error") exitError = msg.Message;
                else if (!string.IsNullOrWhiteSpace(line))
                    lock (sync) stderr.Add(line);
            }, ct).ConfigureAwait(false);

        string? error = null;
        if (exitCode != 0)
        {
            var tail = stderr.Where(l => !Rclone.IsNotice(l)).TakeLast(5).ToList();
            error = exitError ?? (tail.Count > 0 ? string.Join(" | ", tail) : null)
                ?? ResticJson.DescribeExitCode(exitCode);
            if (!quiet) logger.LogWarning("restic {Command}: {Error}", args.FirstOrDefault(), error);
        }

        return new ResticCommandResult { ExitCode = exitCode, Stdout = stdout.ToString(), Stderr = stderr, ErrorMessage = error };
    }

    private void AddUploadOptions(List<string> args, int? limitUploadKiB)
    {
        if (limitUploadKiB is > 0)
        {
            args.Add("--limit-upload");
            args.Add(limitUploadKiB.Value.ToString());
        }

        if (settings.PackSizeMiB is { } pack)
        {
            args.Add("--pack-size");
            args.Add(pack.ToString());
        }

        if (!string.IsNullOrWhiteSpace(settings.Compression))
        {
            args.Add("--compression");
            args.Add(settings.Compression);
        }
    }

    /// <summary>
    /// Переменные, через которые restic выполняет команды или читает пароль/адрес из файлов: из настроек
    /// их не берём — иначе правка настроек равнялась бы запуску любой программы от имени службы.
    /// </summary>
    public static bool IsForbiddenVariable(string name) =>
        name.EndsWith("_COMMAND", StringComparison.OrdinalIgnoreCase)
        // RCLONE_*: параметры облаков (например, RCLONE_SFTP_SSH — внешняя программа) и путь к настройкам rclone.
        || name.StartsWith("RCLONE_", StringComparison.OrdinalIgnoreCase)
        || name.Equals("RESTIC_PASSWORD", StringComparison.OrdinalIgnoreCase)
        || name.Equals("RESTIC_PASSWORD_FILE", StringComparison.OrdinalIgnoreCase)
        || name.Equals("RESTIC_REPOSITORY", StringComparison.OrdinalIgnoreCase)
        || name.Equals("RESTIC_REPOSITORY_FILE", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Значение «-o rclone.program=…» разбирается дважды: флаг -o — как поле CSV, а сам путь — как командная строка
    /// оболочки («\» экранирует, пробел разделяет). Поэтому путь берётся в кавычки и пишется через «/» (Windows понимает
    /// оба разделителя), а всё значение — в кавычки CSV с удвоением внутренних. Иначе C:\Program Files\… не работает.
    /// </summary>
    internal static string RcloneProgramOption(string path)
    {
        var value = $"rclone.program=\"{path.Replace('\\', '/')}\"";
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private ProcessStartInfo CreateStartInfo(IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? extraEnv)
    {
        if (!File.Exists(settings.ExecutablePath))
            throw new FileNotFoundException($"Не найден restic: {settings.ExecutablePath}", settings.ExecutablePath);

        var psi = new ProcessStartInfo(settings.ExecutablePath);
        var viaRclone = Rclone.IsRcloneRepository(settings.Repository);
        if (viaRclone)
        {
            // Служба не ищет rclone в PATH: явно указываем программу рядом с MyBackup.
            if (!Rclone.IsSafeRepository(settings.Repository))
                throw new InvalidOperationException("адрес хранилища rclone должен быть вида rclone:имя_облака:путь");
            if (settings.RcloneExecutable is null || !File.Exists(settings.RcloneExecutable))
                throw new FileNotFoundException($"Не найден rclone: {settings.RcloneExecutable}", settings.RcloneExecutable);
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(RcloneProgramOption(settings.RcloneExecutable));
        }

        foreach (var a in args) psi.ArgumentList.Add(a);

        foreach (var name in new[] { "RESTIC_PASSWORD_FILE", "RESTIC_PASSWORD_COMMAND", "RESTIC_REPOSITORY_FILE" })
            psi.Environment.Remove(name);

        psi.Environment["RESTIC_REPOSITORY"] = settings.Repository;
        psi.Environment["RESTIC_PASSWORD"] = settings.Password;
        psi.Environment["RESTIC_PROGRESS_FPS"] = "0.2"; // статус раз в 5 секунд
        if (!string.IsNullOrWhiteSpace(settings.CacheDirectory)) psi.Environment["RESTIC_CACHE_DIR"] = settings.CacheDirectory;
        foreach (var name in psi.Environment.Keys.Where(k => k.StartsWith("RCLONE_", StringComparison.OrdinalIgnoreCase)).ToList())
            psi.Environment.Remove(name);
        if (viaRclone && settings.RcloneConfigFile is not null) psi.Environment["RCLONE_CONFIG"] = settings.RcloneConfigFile;
        foreach (var (k, v) in settings.Environment)
            if (!IsForbiddenVariable(k))
                psi.Environment[k] = v;
        if (extraEnv is not null)
            foreach (var (k, v) in extraEnv)
                psi.Environment[k] = v;

        return psi;
    }

    /// <summary>Для команды MyBackup restic …: restic с настройками хранилища, вывод прямо в консоль.</summary>
    public ProcessStartInfo CreatePassthroughStartInfo(IReadOnlyList<string> args)
    {
        var psi = CreateStartInfo(args, null);
        psi.UseShellExecute = false;
        return psi;
    }

    /// <summary>В --tag запятая разделяет теги, поэтому заменяем её.</summary>
    public static string SanitizeTag(string tag) => tag.Replace(',', '_');

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e)
        {
            logger.LogDebug(e, "Не удалось удалить {Path}", path);
        }
    }
}
