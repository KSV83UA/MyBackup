using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using MyBackup.Core.Config;
using MyBackup.Core.Jobs;
using MyBackup.Core.Restic;
using MyBackup.Core.Sources;
using MyBackup.Core.Util;

namespace MyBackup.Core.Copies;

/// <summary>Где лежат копии в месте: «сервер/задача/источник/источник 2026-12-12 03-00.zip».</summary>
public static partial class CopyLayout
{
    public const string StampFormat = "yyyy-MM-dd HH-mm";

    public static string JobFolder(string serverName, string jobName) =>
        Place.Combine(RestoreNaming.SafeName(serverName), RestoreNaming.SafeName(jobName));

    public static string FileName(string baseName, DateTimeOffset stamp, string extension) =>
        $"{RestoreNaming.SafeName(baseName)} {stamp.ToLocalTime().ToString(StampFormat, CultureInfo.InvariantCulture)}{extension}";

    /// <summary>Дата копии из имени файла; не наш файл — null.</summary>
    public static DateTime? StampOf(string fileName)
    {
        var m = StampRegex().Match(fileName);
        return m.Success && DateTime.TryParseExact(m.Groups["stamp"].Value, StampFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var d)
            ? d
            : null;
    }

    [GeneratedRegex(@"^.+ (?<stamp>\d{4}-\d{2}-\d{2} \d{2}-\d{2})\.[^ ]+$")]
    private static partial Regex StampRegex();
}

/// <summary>
/// Копия результата единицы (.bak, .dt, дамп, папки) обычными файлами в место. Одиночный файл копируется
/// как есть (или в zip, если включено сжатие), папки — в zip. Файловая база 1С и папки читаются из
/// собственной теневой копии, если restic тоже работает с ней. Один экземпляр — на один запуск задачи.
/// </summary>
public sealed class FileCopier : IAsyncDisposable
{
    private readonly AppConfig _config;
    private readonly FileCopyConfig _copy;
    private readonly int _keepDays;
    private readonly string _jobFolder;
    private readonly DateTimeOffset _stamp;
    private readonly ILogger _logger;
    private readonly string? _bwLimit;
    private readonly HashSet<string> _usedFolders = new(StringComparer.OrdinalIgnoreCase);
    private Place? _place;
    private Exception? _openError;

    public FileCopier(AppConfig config, JobConfig job, DateTimeOffset stamp, ILogger logger, string? bwLimit)
    {
        _config = config;
        _copy = job.Copy ?? throw new ArgumentException("в задаче не включена копия файлами");
        _keepDays = Math.Clamp(_copy.KeepDays, 1, 3650);
        _jobFolder = CopyLayout.JobFolder(config.ServerName, job.Name);
        _stamp = stamp;
        _logger = logger;
        _bwLimit = bwLimit;
    }

    public string PlaceName => _copy.Place;

    /// <summary>Пауза перед повтором копии после сетевой ошибки.</summary>
    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Копия одной единицы. Не бросает исключений, кроме отмены: всё описано в результате.</summary>
    public async Task<CopyResult> CopyAsync(BackupUnit unit, ResticBackupRequest request, IJobProgress? progress, CancellationToken ct)
    {
        var result = new CopyResult { Place = _copy.Place };
        var sw = Stopwatch.StartNew();
        progress?.OnStage($"копия в «{_copy.Place}»");
        try
        {
            var place = await OpenPlaceAsync(ct).ConfigureAwait(false);
            var folder = Place.Combine(_jobFolder, UniqueFolder(unit.Name));

            for (var attempt = 1;; attempt++)
            {
                try
                {
                    result.Notes.Clear();
                    var meter = new Meter(progress);
                    await WriteAsync(place, folder, unit, request, result, meter, progress, ct).ConfigureAwait(false);
                    meter.Finish();
                    break;
                }
                catch (Exception e) when (attempt < 2 && !ct.IsCancellationRequested
                                           && e is (IOException and not FileNotFoundException and not DirectoryNotFoundException)
                                               or UnauthorizedAccessException)
                {
                    _logger.LogWarning("{Unit}: копия в {Place} не удалась ({Error}), повтор", unit.Title, _copy.Place, e.Message);
                    progress?.OnStage($"копия в «{_copy.Place}»: ошибка, повтор");
                    await Task.Delay(RetryDelay, ct).ConfigureAwait(false);
                    progress?.OnStage($"копия в «{_copy.Place}», попытка {attempt + 1}");
                }
            }

            try
            {
                var removed = await CleanupAsync(place, folder, ct).ConfigureAwait(false);
                if (removed > 0) _logger.LogInformation("{Unit}: удалено старых копий в {Place}: {Count}", unit.Title, _copy.Place, removed);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                result.Notes.Add($"старые копии не удалены: {e.Message}");
            }

            if (result.Notes.Count > 0 && result.Status == UnitStatus.Ok) result.Status = UnitStatus.Warning;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            _logger.LogError(e, "{Unit}: копия в {Place} не сделана", unit.Title, _copy.Place);
            result.Status = UnitStatus.Failed;
            result.Message = e is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException
                             or InvalidOperationException or ArgumentException
                ? e.Message
                : $"{e.GetType().Name}: {e.Message}";
        }
        finally
        {
            result.Duration = sw.Elapsed;
            progress?.OnStage(null);
        }

        _logger.LogInformation("{Unit}: копия в {Place}: {Status:l} {Location} {Message}", unit.Title, _copy.Place,
            result.Status.ToString(), result.Location ?? "", result.Message ?? "");
        return result;
    }

    private async Task<Place> OpenPlaceAsync(CancellationToken ct)
    {
        if (_place is not null) return _place;
        if (_openError is not null) throw new IOException(_openError.Message, _openError);
        var config = _config.Places.FirstOrDefault(p => p.Name.Trim().Equals(_copy.Place.Trim(), StringComparison.OrdinalIgnoreCase))
                     ?? throw new InvalidOperationException($"место «{_copy.Place}» не найдено в настройках");
        try
        {
            return _place = await Place.OpenAsync(config, _config, _logger, ct, _bwLimit).ConfigureAwait(false);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            _openError = e;
            throw;
        }
    }

    /// <summary>Папка единицы; если у двух единиц задачи одинаковое имя — вторая получает « (2)».</summary>
    private string UniqueFolder(string name)
    {
        var safe = RestoreNaming.SafeName(name);
        var candidate = safe;
        for (var i = 2; !_usedFolders.Add(candidate); i++) candidate = $"{safe} ({i})";
        return candidate;
    }

    private async Task WriteAsync(Place place, string folder, BackupUnit unit, ResticBackupRequest request, CopyResult result,
        Meter meter, IJobProgress? progress, CancellationToken ct)
    {
        result.Status = UnitStatus.Ok;
        result.Bytes = result.BytesWritten = result.Files = 0;

        if (request.Stdin is { } stdin)
        {
            // PostgreSQL: дамп ещё раз — прямо в место (restic принимал его из stdin и на диск не сохранял).
            var ext = Path.GetExtension(stdin.FileName);
            var name = CopyLayout.FileName(Path.GetFileNameWithoutExtension(stdin.FileName), _stamp, _copy.Compress ? ".zip" : ext);
            var rel = Place.Combine(folder, name);
            await using var upload = await place.CreateAsync(rel, ct).ConfigureAwait(false);
            await using (var counter = new CountingStream(upload.Stream, leaveOpen: true))
            {
                if (_copy.Compress)
                {
                    using var zip = new ZipArchive(counter, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8);
                    var entry = zip.CreateEntry(stdin.FileName, CompressionLevel.Fastest);
                    entry.LastWriteTime = DateTimeOffset.Now;
                    await using var es = entry.Open();
                    result.Bytes = await DumpAsync(stdin, request.Environment, es, meter, ct).ConfigureAwait(false);
                }
                else
                {
                    result.Bytes = await DumpAsync(stdin, request.Environment, counter, meter, ct).ConfigureAwait(false);
                }

                result.BytesWritten = counter.Written;
            }

            await upload.CompleteAsync(ct).ConfigureAwait(false);
            result.Files = 1;
            result.Location = place.Describe(rel);
            return;
        }

        var paths = request.Paths.Select(Path.GetFullPath).ToList();
        if (paths.Count == 0) throw new InvalidOperationException("нечего копировать");

        ShadowCopySet? shadow = null;
        try
        {
            if (request.UseVss)
            {
                progress?.OnStage($"копия в «{_copy.Place}»: теневая копия диска");
                try
                {
                    shadow = await Task.Run(() => ShadowCopySet.Create(paths, _logger), ct).ConfigureAwait(false);
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    // Без снимка открытые файлы (база 1С) читаются как есть — копия может оказаться несогласованной.
                    result.Notes.Add($"теневая копия не создана ({e.Message}) — файлы прочитаны напрямую");
                    _logger.LogWarning("{Unit}: теневая копия для копии файлами не создана: {Error}", unit.Title, e.Message);
                }

                progress?.OnStage($"копия в «{_copy.Place}»");
            }

            Func<string, string> map = shadow is null ? p => p : shadow.Map;

            // Нет ни одного пути — ошибка, а не пустой архив; нет части — в архиве остальное, в отчёте предупреждение.
            var skipped = new List<string>();
            var missing = paths.Where(p => !File.Exists(map(p)) && !Directory.Exists(map(p))).ToList();
            if (missing.Count == paths.Count)
                throw new DirectoryNotFoundException($"не найдено: {string.Join(", ", missing.Take(3))}");
            skipped.AddRange(missing.Select(p => $"{p}: не найдено"));
            paths = paths.Except(missing).ToList();

            if (paths.Count == 1 && File.Exists(map(paths[0])) && !_copy.Compress && skipped.Count == 0)
            {
                // Одиночный файл (.bak, .dt) — как есть.
                var source = paths[0];
                var name = CopyLayout.FileName(Path.GetFileNameWithoutExtension(source), _stamp, Path.GetExtension(source));
                var rel = Place.Combine(folder, name);
                await using var input = OpenRead(map(source));
                meter.Start(input.Length, 1);
                await using var upload = await place.CreateAsync(rel, ct).ConfigureAwait(false);
                await CopyWithProgressAsync(input, upload.Stream, meter, ct).ConfigureAwait(false);
                await upload.CompleteAsync(ct).ConfigureAwait(false);
                result.Bytes = result.BytesWritten = input.Length;
                result.Files = 1;
                result.Location = place.Describe(rel);
                return;
            }

            // Папки (или файл со сжатием) — в zip.
            var baseName = paths.Count == 1 && File.Exists(paths[0]) ? Path.GetFileNameWithoutExtension(paths[0]) : unit.Name;
            var zipRel = Place.Combine(folder, CopyLayout.FileName(baseName, _stamp, ".zip"));
            var excludes = new ExcludeMatcher(request.IExcludes);
            var roots = ZipRoots(paths);

            var (totalFiles, totalBytes) = Measure(paths, map, excludes);
            meter.Start(totalBytes, totalFiles);

            await using (var upload = await place.CreateAsync(zipRel, ct).ConfigureAwait(false))
            {
                await using (var counter = new CountingStream(upload.Stream, leaveOpen: true))
                {
                    using (var zip = new ZipArchive(counter, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8))
                    {
                        for (var i = 0; i < paths.Count; i++)
                            await AddAsync(zip, paths[i], map(paths[i]), roots[i], excludes, meter, skipped, result, ct).ConfigureAwait(false);
                    }

                    result.BytesWritten = counter.Written;
                }

                await upload.CompleteAsync(ct).ConfigureAwait(false);
            }

            result.Location = place.Describe(zipRel);
            if (skipped.Count > 0)
            {
                result.Status = UnitStatus.Warning;
                result.Message = $"не прочитано: {skipped.Count}";
                result.Notes.AddRange(skipped.Take(3));
            }
        }
        finally
        {
            if (shadow is not null) await Task.Run(shadow.Dispose, CancellationToken.None).ConfigureAwait(false);
        }
    }

    // ---------- zip ----------

    /// <summary>
    /// Имена папок верхнего уровня в архиве: последняя часть пути («Buh»), а если они совпадают
    /// (рабочие столы разных пользователей) — полный путь без двоеточия («C/Users/ivanov/Desktop»).
    /// </summary>
    internal static List<string> ZipRoots(IReadOnlyList<string> paths)
    {
        var last = paths.Select(p => Path.GetFileName(p.TrimEnd('\\')) is { Length: > 0 } n ? n : FullRoot(p)).ToList();
        var unique = last.Distinct(StringComparer.OrdinalIgnoreCase).Count() == last.Count;
        return unique ? last : paths.Select(FullRoot).ToList();
    }

    private static string FullRoot(string path)
    {
        path = path.TrimEnd('\\');
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) path = path.TrimStart('\\');
        return path.Replace(":", "").Replace('\\', '/');
    }

    private static (long Files, long Bytes) Measure(IEnumerable<string> paths, Func<string, string> map, ExcludeMatcher excludes)
    {
        long files = 0, bytes = 0;
        foreach (var path in paths)
        foreach (var (_, info) in Walk(path, map(path), excludes, null))
            if (info is FileInfo f)
            {
                files++;
                try
                {
                    bytes += f.Length;
                }
                catch (IOException)
                {
                    // размер узнаем при копировании
                }
            }

        return (files, bytes);
    }

    /// <summary>
    /// Файлы и пустые папки под path: (исходный путь, объект в теневой копии или на диске). Исключённое,
    /// ссылки на другие папки (junction вроде «Application Data») и недоступные папки пропускаются —
    /// недоступные записываются в errors.
    /// </summary>
    private static IEnumerable<(string Original, FileSystemInfo Info)> Walk(string original, string mapped, ExcludeMatcher excludes,
        List<string>? errors)
    {
        if (File.Exists(mapped))
        {
            if (!excludes.IsExcluded(original)) yield return (original, new FileInfo(mapped));
            yield break;
        }

        var stack = new Stack<(string Original, DirectoryInfo Dir)>();
        stack.Push((original, new DirectoryInfo(mapped)));
        while (stack.Count > 0)
        {
            var (orig, dir) = stack.Pop();
            List<FileSystemInfo> children;
            try
            {
                children = dir.EnumerateFileSystemInfos().ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                errors?.Add($"{orig}: {e.Message}");
                continue;
            }

            if (children.Count == 0 && !orig.Equals(original, StringComparison.OrdinalIgnoreCase))
            {
                yield return (orig, dir);
                continue;
            }

            foreach (var child in children.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
            {
                var childOrig = Path.Combine(orig, child.Name);
                if (excludes.IsExcluded(childOrig)) continue;
                if (child is DirectoryInfo d)
                {
                    // junction и ссылки на папки («Application Data», «Мои документы») — не заходим: петли и дубли
                    if (!d.Attributes.HasFlag(FileAttributes.ReparsePoint)) stack.Push((childOrig, d));
                }
                else
                {
                    yield return (childOrig, child);
                }
            }
        }
    }

    private static async Task AddAsync(ZipArchive zip, string original, string mapped, string root, ExcludeMatcher excludes,
        Meter meter, List<string> skipped, CopyResult result, CancellationToken ct)
    {
        var isFile = File.Exists(mapped);
        var buffer = new byte[1 << 20]; // один на все файлы: мелких файлов в профиле могут быть сотни тысяч
        foreach (var (orig, info) in Walk(original, mapped, excludes, skipped))
        {
            ct.ThrowIfCancellationRequested();
            var rel = isFile ? root : Place.Combine(root, Path.GetRelativePath(original, orig).Replace('\\', '/'));
            if (info is DirectoryInfo)
            {
                zip.CreateEntry(rel + "/");
                continue;
            }

            FileStream input;
            try
            {
                input = OpenRead(info.FullName);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                skipped.Add($"{orig}: {e.Message}");
                meter.Skip(SafeLength(info));
                continue;
            }

            await using (input)
            {
                // Начало файла читается до записи в архив: по нему видно, сжимаются ли данные.
                int read;
                try
                {
                    read = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
                }
                catch (IOException e) when (!ct.IsCancellationRequested)
                {
                    skipped.Add($"{orig}: {e.Message}");
                    meter.Skip(SafeLength(info));
                    continue;
                }

                var level = Compressible(buffer.AsSpan(0, read)) ? CompressionLevel.Fastest : CompressionLevel.NoCompression;
                var entry = zip.CreateEntry(rel, level);
                entry.LastWriteTime = ZipTime(info.LastWriteTime);
                await using (var es = entry.Open())
                {
                    while (read > 0)
                    {
                        await es.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        meter.Add(read);
                        try
                        {
                            read = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
                        }
                        catch (IOException e) when (!ct.IsCancellationRequested)
                        {
                            // Не дочитан (заблокирован участок файла) — в архиве останется неполным. Ошибки записи
                            // в место сюда не попадают: они прерывают копию.
                            skipped.Add($"{orig}: {e.Message}");
                            break;
                        }
                    }
                }

                result.Files++;
                result.Bytes += input.Length;
            }

            meter.FileDone();
        }
    }

    /// <summary>
    /// Сожмётся ли файл — по пробе его начала. Уже сжатое (видео, фото, архивы, .dt, сжатые .bak) быстрый режим
    /// deflate раздувает на несколько процентов — такие файлы кладутся в архив без сжатия. Маленькие — всегда сжимаются.
    /// </summary>
    internal static bool Compressible(ReadOnlySpan<byte> start)
    {
        if (start.Length < 64 * 1024) return true;
        var probe = start[..Math.Min(start.Length, 256 * 1024)];
        using var ms = new MemoryStream(probe.Length + 1024);
        using (var deflate = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true)) deflate.Write(probe);
        return ms.Length < probe.Length * 0.95;
    }

    private static long SafeLength(FileSystemInfo info)
    {
        try
        {
            return info is FileInfo f ? f.Length : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    /// <summary>В zip даты с 1980 по 2107 год.</summary>
    private static DateTimeOffset ZipTime(DateTime t) =>
        t.Year < 1980 ? new DateTime(1980, 1, 1) : t.Year > 2107 ? new DateTime(2107, 12, 31) : t;

    private static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, useAsync: true);

    private static async Task CopyWithProgressAsync(Stream input, Stream output, Meter meter, CancellationToken ct)
    {
        var buffer = new byte[1 << 20];
        int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            meter.Add(read);
        }
    }

    // ---------- PostgreSQL ----------

    private static async Task<long> DumpAsync(StdinCommand command, IReadOnlyDictionary<string, string>? environment, Stream output,
        Meter meter, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(command.Command)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in command.Arguments) psi.ArgumentList.Add(a);
        if (environment is not null)
            foreach (var (k, v) in environment)
                psi.Environment[k] = v;

        using var process = Process.Start(psi) ?? throw new IOException($"{command.Command} не запустился");
        var errors = new List<string>();
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) lock (errors) errors.Add(e.Data);
        };
        process.BeginErrorReadLine();
        meter.Start(0, 1);
        try
        {
            var before = meter.Done;
            await CopyWithProgressAsync(process.StandardOutput.BaseStream, output, meter, ct).ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                string text;
                lock (errors) text = string.Join(" | ", errors.TakeLast(3));
                throw new IOException($"{Path.GetFileName(command.Command)}: {(text.Length > 0 ? text : $"код {process.ExitCode}")}");
            }

            return meter.Done - before;
        }
        catch
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // уже завершился
            }

            throw;
        }
    }

    // ---------- удаление старых копий ----------

    /// <summary>
    /// Удаляет копии старше KeepDays (по дате в имени) и недописанные «.part». Самая свежая копия
    /// остаётся всегда — даже если копии давно не делались. Чужие файлы не трогаются.
    /// </summary>
    private async Task<int> CleanupAsync(Place place, string folder, CancellationToken ct)
    {
        var files = await place.ListFilesAsync(folder, ct).ConfigureAwait(false);
        var toDelete = SelectExpired(files.Select(f => f.Name), _stamp.LocalDateTime, _keepDays);
        foreach (var name in toDelete) await place.DeleteAsync(Place.Combine(folder, name), ct).ConfigureAwait(false);
        return toDelete.Count;
    }

    internal static List<string> SelectExpired(IEnumerable<string> names, DateTime now, int keepDays)
    {
        var all = names.ToList();
        var parts = all.Where(n => n.EndsWith(".part", StringComparison.OrdinalIgnoreCase)).ToList();
        var stamped = all.Except(parts).Select(n => (Name: n, Stamp: CopyLayout.StampOf(n))).Where(x => x.Stamp is not null).ToList();
        var newest = stamped.Count == 0 ? (DateTime?)null : stamped.Max(x => x.Stamp);
        var limit = now.AddDays(-keepDays);
        var expired = stamped.Where(x => x.Stamp < limit && x.Stamp != newest).Select(x => x.Name).ToList();
        // Недописанные файлы прошлых запусков: задачи выполняются по одной, текущая копия уже переименована.
        expired.AddRange(parts.Where(n => CopyLayout.StampOf(n[..^5]) is not null));
        return expired;
    }

    public async ValueTask DisposeAsync()
    {
        if (_place is not null) await _place.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Ход копии для веб-интерфейса — в том же виде, что и у restic.</summary>
    private sealed class Meter(IJobProgress? progress)
    {
        private readonly Stopwatch _sw = Stopwatch.StartNew();
        private long _total;
        private long _totalFiles;
        private long _filesDone;
        private long _lastReport;

        public long Done { get; private set; }

        public void Start(long totalBytes, long totalFiles)
        {
            _total = totalBytes;
            _totalFiles = totalFiles;
            Report(force: true);
        }

        public void Add(long bytes)
        {
            Done += bytes;
            Report(force: false);
        }

        public void Skip(long bytes)
        {
            _total = Math.Max(0, _total - bytes);
            FileDone();
        }

        public void FileDone()
        {
            _filesDone++;
            Report(force: false);
        }

        public void Finish()
        {
            _total = Math.Max(_total, Done);
            _totalFiles = Math.Max(_totalFiles, _filesDone);
            Report(force: true);
        }

        private void Report(bool force)
        {
            if (progress is null) return;
            var now = _sw.ElapsedMilliseconds;
            if (!force && now - _lastReport < 1000) return;
            _lastReport = now;
            var elapsed = _sw.Elapsed.TotalSeconds;
            var percent = _total > 0 ? Math.Min(1, (double)Done / _total) : 0;
            double? remaining = percent is > 0.01 and < 1 ? elapsed / percent * (1 - percent) : null;
            progress.OnStatus(new ResticStatus
            {
                PercentDone = percent, TotalBytes = _total, BytesDone = Done, TotalFiles = _totalFiles, FilesDone = _filesDone,
                SecondsElapsed = elapsed, SecondsRemaining = remaining,
            });
        }
    }
}
