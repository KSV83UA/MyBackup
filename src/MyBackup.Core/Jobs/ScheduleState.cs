using System.Text.Json;
using Cronos;

namespace MyBackup.Core.Jobs;

/// <summary>
/// До какого момента расписание каждой задачи отработано (schedule-state.json в папке данных).
/// Нужно, чтобы после выключения сервера или остановки службы найти пропущенный запуск и выполнить его.
/// </summary>
public sealed class ScheduleState(string path)
{
    private readonly Lock _lock = new();
    private Dictionary<string, DateTimeOffset>? _handled;

    public DateTimeOffset? HandledUntil(string jobName)
    {
        lock (_lock)
        {
            return Load().TryGetValue(jobName, out var at) ? at : null;
        }
    }

    public void SetHandled(string jobName, DateTimeOffset at)
    {
        lock (_lock)
        {
            Load()[jobName] = at;
            Save();
        }
    }

    /// <summary>
    /// Последний запуск по расписанию между reference (с какого момента расписание не отработано) и now.
    /// null — ничего не пропущено.
    /// </summary>
    public static DateTimeOffset? FindMissed(CronExpression cron, DateTimeOffset? reference, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (reference is not { } from || from >= now) return null;
        DateTimeOffset? last = null;
        foreach (var at in cron.GetOccurrences(from, now, zone, fromInclusive: false, toInclusive: true))
            last = at;
        return last;
    }

    private Dictionary<string, DateTimeOffset> Load()
    {
        if (_handled is not null) return _handled;
        _handled = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(path))
            {
                var data = JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(path));
                if (data is not null)
                    foreach (var (job, at) in data)
                        _handled[job] = at;
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            // испорченный файл — начинаем заново: в худшем случае один пропущенный запуск не будет выполнен
        }

        return _handled;
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_handled));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // не критично: расписание работает и без файла, теряется только «догоняющий» запуск
        }
    }
}
