using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MyBackup.Core.Config;
using MyBackup.Core.Jobs;
using MyBackup.Core.Restic;
using MyBackup.Core.Util;

namespace MyBackup.Core.Copies;

/// <summary>
/// Задача «Синхронизация папки»: папка копируется в место как есть, через rclone, без restic.
/// copy — новые и изменённые файлы; mirror — ещё и удалённые в источнике удаляются в копии.
/// Прежние версии и удалённые файлы откладываются в «папка (архив)/дата» и хранятся KeepArchiveDays дней.
/// </summary>
public sealed class SyncRunner(AppConfig config, ILogger logger)
{
    public const string SourceType = "sync";

    public async Task<RunReport> RunAsync(JobConfig job, string trigger, IJobProgress? progress, CancellationToken ct)
    {
        var sync = job.Sync ?? throw new ArgumentException("задача не является синхронизацией");
        var report = new RunReport
        {
            JobName = job.Name, ServerName = config.ServerName, Trigger = trigger, Started = DateTimeOffset.Now,
        };
        var source = Path.GetFullPath(Environment.ExpandEnvironmentVariables(sync.Source.Trim()));
        var unit = new UnitResult { Title = $"Синхронизация: {source}", SourceType = SourceType, Attempts = 1 };
        report.Units.Add(unit);
        logger.LogInformation("Задача {Job} запущена ({Trigger}): синхронизация {Source} → {Place}", job.Name, trigger, source, sync.Place);
        progress?.OnUnitStarted(unit.Title, 1, 1);

        var sw = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(job.MaxDuration > TimeSpan.FromDays(7) ? TimeSpan.FromDays(7) : job.MaxDuration);
        try
        {
            if (!Directory.Exists(source)) throw new DirectoryNotFoundException($"папка {source} не найдена");
            if (sync.Mode == SyncConfig.MirrorMode && !Directory.EnumerateFileSystemEntries(source).Any())
                throw new InvalidOperationException(
                    $"папка {source} пуста — синхронизация с удалением не выполнена, чтобы не стереть копию (диск не подключён?)");

            var placeConfig = config.Places.FirstOrDefault(p => p.Name.Trim().Equals(sync.Place.Trim(), StringComparison.OrdinalIgnoreCase))
                              ?? throw new InvalidOperationException($"место «{sync.Place}» не найдено в настройках");
            var bandwidth = new BandwidthSchedule(config.Bandwidth);
            await using var place = await Place.OpenAsync(placeConfig, config, logger, deadline.Token, bandwidth.RcloneLimit())
                .ConfigureAwait(false);

            var folder = string.IsNullOrWhiteSpace(sync.Folder)
                ? CopyLayout.JobFolder(config.ServerName, job.Name)
                : Place.NormalizeRelative(sync.Folder);
            var archive = ArchiveFolder(folder);
            var stamp = report.Started.ToLocalTime().ToString(CopyLayout.StampFormat, CultureInfo.InvariantCulture);
            unit.Notes.Add($"куда: {place.Describe(folder)}");

            var archiveTarget = sync.KeepArchiveDays > 0 ? place.RcloneTarget(Place.Combine(archive, stamp)) : null;
            var args = BuildArgs(sync, source, place.RcloneTarget(folder), archiveTarget, place.RcloneSyncArgs);
            var rclone = ResticSettings.ResolveExecutable(config.Restic.RcloneExecutable);
            if (!File.Exists(rclone)) throw new FileNotFoundException($"не найден rclone: {rclone}");

            var stats = new SyncStats();
            var psi = RcloneCli.StartInfo(rclone, config.RcloneConfigFile, args, place.RcloneEnvironment);
            var code = await ProcessRunner.RunAsync(psi, null, line => stats.Parse(line, progress), deadline.Token).ConfigureAwait(false);

            unit.BytesProcessed = stats.Bytes;
            unit.FilesProcessed = stats.Transfers;
            unit.DataAdded = unit.DataAddedPacked = stats.Bytes;
            var summary = stats.Summary(sync.Mode == SyncConfig.MirrorMode, sync.KeepArchiveDays > 0);
            if (code == 0)
            {
                unit.Status = UnitStatus.Ok;
                unit.Message = summary;
            }
            else if (stats.Errors > 0 && stats.Transfers + stats.Checks > 0)
            {
                // Часть файлов не скопирована (занят, нет доступа) — остальное на месте.
                unit.Status = UnitStatus.Warning;
                unit.Message = $"{summary}; не скопировано: {stats.Errors}";
                unit.Notes.AddRange(stats.ErrorLines.Take(3));
            }
            else
            {
                unit.Status = UnitStatus.Failed;
                unit.Message = stats.ErrorLines.LastOrDefault() ?? $"rclone завершился с кодом {code}";
                unit.Notes.AddRange(stats.ErrorLines.SkipLast(1).TakeLast(2));
            }

            if (unit.Status != UnitStatus.Failed && (sync.SourceKeepDays is not null || sync.TargetKeepDays is not null))
            {
                progress?.OnStage("удаление старых файлов");
                try
                {
                    var r = await ApplyRetentionAsync(sync, source, place, folder, archiveTarget, rclone, report.Started, deadline.Token)
                        .ConfigureAwait(false);
                    if (r.FromSource > 0) unit.Message += $", удалено из папки (старше {sync.SourceKeepDays} дн.): {r.FromSource}";
                    if (r.FromTarget > 0) unit.Message += $", удалено из копии (старше {sync.TargetKeepDays} дн.): {r.FromTarget}";
                    if (r.FromSource + r.FromTarget > 0)
                        logger.LogInformation("{Job}: удалено старых файлов — из папки {Source}, из копии {Target}", job.Name, r.FromSource, r.FromTarget);
                    if (r.Problems.Count > 0)
                    {
                        unit.Notes.AddRange(r.Problems);
                        if (unit.Status == UnitStatus.Ok) unit.Status = UnitStatus.Warning;
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogWarning(e, "{Job}: старые файлы не удалены", job.Name);
                    unit.Notes.Add($"старые файлы не удалены: {e.Message}");
                    if (unit.Status == UnitStatus.Ok) unit.Status = UnitStatus.Warning;
                }
                finally
                {
                    progress?.OnStage(null);
                }
            }

            if (sync.KeepArchiveDays > 0 && unit.Status != UnitStatus.Failed)
            {
                try
                {
                    var removed = await CleanupArchiveAsync(place, archive, report.Started.LocalDateTime, sync.KeepArchiveDays, ct)
                        .ConfigureAwait(false);
                    if (removed > 0) logger.LogInformation("{Job}: удалено старых папок архива: {Count}", job.Name, removed);
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    report.Notes.Add($"старые файлы архива не удалены: {e.Message}");
                }
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            unit.Status = UnitStatus.Failed;
            unit.Message = $"прервано: {progress?.CancelReason ?? "остановка службы"}";
        }
        catch (OperationCanceledException)
        {
            unit.Status = UnitStatus.Failed;
            unit.Message = "истекло время задачи";
        }
        catch (Exception e)
        {
            logger.LogError(e, "{Job}: синхронизация не выполнена", job.Name);
            unit.Status = UnitStatus.Failed;
            unit.Message = e.Message;
        }
        finally
        {
            unit.Duration = sw.Elapsed;
        }

        report.Finished = DateTimeOffset.Now;
        logger.LogInformation("Задача {Job} завершена: {Status:l} {Message}", job.Name, unit.Status.ToString(), unit.Message ?? "");
        return report;
    }

    /// <summary>«Сервер/Обмен» → «Сервер/Обмен (архив)».</summary>
    internal static string ArchiveFolder(string folder) => folder.Length == 0 ? "(архив)" : folder + " (архив)";

    /// <param name="verb">null — sync/copy по режиму; «move» — перенос старых файлов при очистке папки.</param>
    internal static List<string> BuildArgs(SyncConfig sync, string source, string target, string? archiveTarget,
        IEnumerable<string> placeArgs, string? verb = null)
    {
        List<string> args = [verb ?? (sync.Mode == SyncConfig.MirrorMode ? "sync" : "copy"), source, target];
        // При переносе пустые папки не создаются в копии и не удаляются в источнике: папки программ остаются.
        if (verb is null) args.Add("--create-empty-src-dirs");
        args.AddRange(["--ignore-case", "--use-json-log", "--stats", "5s", "--stats-log-level", "NOTICE", "--retries", "3"]);
        if (archiveTarget is not null) args.AddRange(["--backup-dir", archiveTarget]);
        args.AddRange(FilterArgs(sync));
        args.AddRange(placeArgs);
        return args;
    }

    private static IEnumerable<string> FilterArgs(SyncConfig sync) =>
        sync.Exclude.Where(p => !string.IsNullOrWhiteSpace(p)).SelectMany(p => new[] { "--exclude", RclonePattern(p) });

    /// <summary>Сколько старых файлов удалено из папки и из копии, и что не получилось.</summary>
    internal sealed record RetentionResult(int FromSource, int FromTarget, List<string> Problems);

    /// <summary>
    /// Сроки хранения (только режим copy). Из папки: файлы старше SourceKeepDays переносятся в копию через
    /// rclone move — rclone сам сверяет, что в копии такой же файл (иначе сначала докопирует), и только тогда
    /// удаляет его из папки. Из копии: файлы старше TargetKeepDays, которых уже нет в папке.
    /// </summary>
    private async Task<RetentionResult> ApplyRetentionAsync(SyncConfig sync, string source, Place place, string folder,
        string? archiveTarget, string rclone, DateTimeOffset now, CancellationToken ct)
    {
        var problems = new List<string>();
        var target = place.RcloneTarget(folder);
        var filters = FilterArgs(sync).ToList();
        int fromSource = 0, fromTarget = 0;

        if (sync.SourceKeepDays is { } sourceDays)
        {
            List<string> old = [.. filters, "--files-only", "--min-age", RcloneTime(now.AddDays(-sourceDays))];
            var before = (await ListTreeAsync(rclone, source, old, null, ct).ConfigureAwait(false)).Count;
            if (before > 0)
            {
                var stats = new SyncStats();
                var args = BuildArgs(sync, source, target, archiveTarget, place.RcloneSyncArgs, "move");
                args.AddRange(["--min-age", RcloneTime(now.AddDays(-sourceDays))]);
                var code = await ProcessRunner.RunAsync(RcloneCli.StartInfo(rclone, config.RcloneConfigFile, args, place.RcloneEnvironment),
                    null, l => stats.Parse(l, null), ct).ConfigureAwait(false);
                var left = (await ListTreeAsync(rclone, source, old, null, ct).ConfigureAwait(false)).Count;
                fromSource = Math.Max(0, before - left);
                if (left > 0 || code != 0)
                    problems.Add($"из папки не удалено старых файлов: {left}" +
                                 (stats.ErrorLines.LastOrDefault() is { } error ? $" — {error}" : ""));
            }
        }

        if (sync.TargetKeepDays is { } targetDays)
        {
            var inSource = await ListTreeAsync(rclone, source, filters, null, ct).ConfigureAwait(false);
            if (!inSource.Any(e => !e.IsDir))
            {
                // Пустая папка — скорее не подключился диск: не считаем, что файлов «уже нет в папке».
                problems.Add("папка пуста — старые файлы в копии не удаляются");
                return new RetentionResult(fromSource, 0, problems);
            }

            var sourceFiles = inSource.Where(e => !e.IsDir).Select(e => e.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var sourceDirs = inSource.Where(e => e.IsDir).Select(e => e.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var cutoff = now.AddDays(-targetDays);
            var expired = (await ListTreeAsync(rclone, target, [.. filters, "--files-only"], place.RcloneEnvironment, ct).ConfigureAwait(false))
                .Where(e => !sourceFiles.Contains(e.Path) && e.ModTime < cutoff)
                .Select(e => e.Path)
                .ToList();
            if (expired.Count > 0)
            {
                var list = Path.Combine(Path.GetTempPath(), $"mybackup-delete-{Guid.NewGuid():N}.txt");
                try
                {
                    await File.WriteAllLinesAsync(list, expired, new System.Text.UTF8Encoding(false), ct).ConfigureAwait(false);
                    var stats = new SyncStats();
                    List<string> args =
                    [
                        "delete", target, "--files-from-raw", list,
                        "--use-json-log", "--stats", "1h", "--stats-log-level", "NOTICE", "--retries", "3", .. place.RcloneSyncArgs,
                    ];
                    var code = await ProcessRunner.RunAsync(RcloneCli.StartInfo(rclone, config.RcloneConfigFile, args, place.RcloneEnvironment),
                        null, l => stats.Parse(l, null), ct).ConfigureAwait(false);
                    fromTarget = (int)stats.Deletes;
                    if (code != 0)
                        problems.Add($"из копии не удалено старых файлов: {Math.Max(0, expired.Count - fromTarget)}" +
                                     (stats.ErrorLines.LastOrDefault() is { } error ? $" — {error}" : ""));
                }
                finally
                {
                    File.Delete(list);
                }

                // Папки, которых нет в источнике и которые опустели, — тоже убрать (только пустые).
                foreach (var dir in EmptiedDirs(expired, sourceDirs))
                {
                    var psi = RcloneCli.StartInfo(rclone, config.RcloneConfigFile,
                        ["rmdirs", place.RcloneTarget(Place.Combine(folder, dir)), "--retries", "1"], place.RcloneEnvironment);
                    var (code, _, stderr) = await RcloneCli.RunAsync(psi, ct).ConfigureAwait(false);
                    if (code != 0) logger.LogWarning("Пустая папка {Dir} в копии не удалена: {Error}", dir, RcloneCli.ErrorText(stderr, code));
                }
            }
        }

        return new RetentionResult(fromSource, fromTarget, problems);
    }

    /// <summary>Верхние папки удалённых файлов, которых нет в источнике: «2026-11/день/a.bak» → «2026-11».</summary>
    internal static IEnumerable<string> EmptiedDirs(IEnumerable<string> deletedFiles, IReadOnlySet<string> sourceDirs)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in deletedFiles)
        {
            var parts = file.Split('/');
            for (var i = 1; i < parts.Length; i++)
            {
                var dir = string.Join('/', parts.Take(i));
                if (sourceDirs.Contains(dir)) continue;
                result.Add(dir);
                break;
            }
        }

        return result.Order(StringComparer.OrdinalIgnoreCase);
    }

    internal static string RcloneTime(DateTimeOffset t) => t.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    internal sealed record TreeEntry(string Path, DateTimeOffset ModTime, bool IsDir);

    /// <summary>Все файлы и папки (рекурсивно) через rclone lsjson; папки нет — пустой список.</summary>
    private async Task<List<TreeEntry>> ListTreeAsync(string rclone, string root, IEnumerable<string> extra,
        IReadOnlyDictionary<string, string>? environment, CancellationToken ct)
    {
        var psi = RcloneCli.StartInfo(rclone, config.RcloneConfigFile, ["lsjson", "-R", "--no-mimetype", root, .. extra], environment);
        var (code, stdout, stderr) = await RcloneCli.RunAsync(psi, ct).ConfigureAwait(false);
        if (code == 3) return []; // папки нет
        if (code != 0) throw new IOException($"список файлов {root}: {RcloneCli.ErrorText(stderr, code)}");
        return ParseTree(string.Join('\n', stdout));
    }

    internal static List<TreeEntry> ParseTree(string json)
    {
        using var doc = JsonDocument.Parse(json.Length == 0 ? "[]" : json);
        return doc.RootElement.EnumerateArray()
            .Select(e => new TreeEntry(
                e.GetProperty("Path").GetString() ?? "",
                DateTimeOffset.Parse(e.GetProperty("ModTime").GetString() ?? "", CultureInfo.InvariantCulture),
                e.TryGetProperty("IsDir", out var d) && d.GetBoolean()))
            .ToList();
    }

    /// <summary>«*.tmp» — файлы на любом уровне; «Temp\» — папка Temp на любом уровне; «\Temp» — только в корне.</summary>
    internal static string RclonePattern(string pattern)
    {
        var p = pattern.Trim().Replace('\\', '/');
        return p.EndsWith('/') ? p + "**" : p;
    }

    private static async Task<int> CleanupArchiveAsync(Place place, string archive, DateTime now, int keepDays, CancellationToken ct)
    {
        var removed = 0;
        foreach (var name in await place.ListDirsAsync(archive, ct).ConfigureAwait(false))
        {
            if (!DateTime.TryParseExact(name, CopyLayout.StampFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                || d >= now.AddDays(-keepDays))
                continue;
            await place.PurgeAsync(Place.Combine(archive, name), ct).ConfigureAwait(false);
            removed++;
        }

        return removed;
    }

    /// <summary>Разбор JSON-журнала rclone: итоги (stats) и ошибки по файлам.</summary>
    internal sealed class SyncStats
    {
        private readonly Lock _lock = new();
        public long Bytes { get; private set; }
        public long Transfers { get; private set; }
        public long Checks { get; private set; }
        public long Deletes { get; private set; }
        public long Moves { get; private set; }
        public long Errors { get; private set; }
        public List<string> ErrorLines { get; } = [];

        public void Parse(string line, IJobProgress? progress)
        {
            if (!line.StartsWith('{'))
            {
                // не JSON (например, паника rclone) — запомним как ошибку
                if (line.Trim().Length > 0)
                    lock (_lock) Remember(line.Trim());
                return;
            }

            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var level = root.TryGetProperty("level", out var l) ? l.GetString() : null;
                if (root.TryGetProperty("stats", out var s))
                {
                    ResticStatus status;
                    lock (_lock)
                    {
                        Bytes = Long(s, "bytes");
                        Transfers = Long(s, "transfers");
                        Checks = Long(s, "checks");
                        Deletes = Long(s, "deletes");
                        Moves = Math.Max(Long(s, "serverSideMoves"), Long(s, "renames")); // одно и то же перемещение считается в обоих
                        Errors = Long(s, "errors");
                        var total = Long(s, "totalBytes");
                        status = new ResticStatus
                        {
                            BytesDone = Bytes, TotalBytes = total, FilesDone = Transfers, TotalFiles = Long(s, "totalTransfers"),
                            PercentDone = total > 0 ? Math.Min(1, (double)Bytes / total) : 0,
                            SecondsElapsed = s.TryGetProperty("elapsedTime", out var e) && e.ValueKind == JsonValueKind.Number ? e.GetDouble() : 0,
                            SecondsRemaining = s.TryGetProperty("eta", out var eta) && eta.ValueKind == JsonValueKind.Number ? eta.GetDouble() : null,
                        };
                    }

                    progress?.OnStatus(status);
                    return;
                }

                if (level is "error" or "critical")
                {
                    var msg = root.TryGetProperty("msg", out var m) ? m.GetString() ?? "" : "";
                    var obj = root.TryGetProperty("object", out var o) ? o.GetString() : null;
                    lock (_lock) Remember(obj is null ? msg : $"{obj}: {msg}");
                }
            }
            catch (JsonException)
            {
                lock (_lock) Remember(line);
            }
        }

        private void Remember(string text)
        {
            text = Fmt.Truncate(text.Trim(), 300);
            if (ErrorLines.Count < 20 && !ErrorLines.Contains(text)) ErrorLines.Add(text);
        }

        private static long Long(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;

        public string Summary(bool mirror, bool archive)
        {
            var parts = new List<string>
            {
                Transfers == 0 ? "без изменений" : $"скопировано файлов: {Transfers} ({Fmt.Size(Bytes)})",
            };
            // С архивом удалённые файлы не удаляются, а откладываются — rclone всё равно считает их удалёнными.
            if (archive && Moves > 0) parts.Add($"в архив: {Moves}");
            else if (!archive && mirror && Deletes > 0) parts.Add($"удалено: {Deletes}");
            return string.Join(", ", parts);
        }
    }
}
