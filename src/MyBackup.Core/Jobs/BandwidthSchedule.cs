using System.Globalization;
using MyBackup.Core.Config;

namespace MyBackup.Core.Jobs;

/// <summary>Ограничение скорости отправки по рабочему/нерабочему времени.</summary>
public sealed class BandwidthSchedule
{
    private readonly BandwidthConfig _config;
    private readonly TimeOnly _start;
    private readonly TimeOnly _end;
    private readonly bool _hasHours;

    public BandwidthSchedule(BandwidthConfig config)
    {
        _config = config;
        _hasHours = !string.IsNullOrWhiteSpace(config.WorkHours) && TryParseHours(config.WorkHours, out _start, out _end);
    }

    public static bool TryParseHours(string text, out TimeOnly start, out TimeOnly end)
    {
        start = end = default;
        var parts = text.Split('-', StringSplitOptions.TrimEntries);
        return parts.Length == 2
               && TimeOnly.TryParseExact(parts[0], ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out start)
               && TimeOnly.TryParseExact(parts[1], ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out end)
               && start < end;
    }

    public bool IsWorkTime(DateTime local) =>
        _hasHours
        && _config.WorkDays.Contains(local.DayOfWeek)
        && TimeOnly.FromDateTime(local) >= _start
        && TimeOnly.FromDateTime(local) < _end;

    /// <summary>Ограничение в КиБ/с на момент времени; null — без ограничения.</summary>
    public int? LimitAt(DateTime local)
    {
        var limit = IsWorkTime(local) ? _config.WorkHoursUploadLimitKiB : _config.OffHoursUploadLimitKiB;
        return limit > 0 ? limit : null;
    }

    /// <summary>
    /// Ограничение для rclone --bwlimit: «512K» или расписание по дням («Mon-08:00,512K Mon-20:00,off …»),
    /// которое rclone сам переключает во время работы; null — без ограничения.
    /// </summary>
    public string? RcloneLimit()
    {
        static string Rate(int kib) => kib > 0 ? $"{kib}K" : "off";

        if (!_hasHours || _config.WorkDays.Count == 0 || _config.WorkHoursUploadLimitKiB == _config.OffHoursUploadLimitKiB)
            return _config.OffHoursUploadLimitKiB > 0 ? Rate(_config.OffHoursUploadLimitKiB) : null;

        var entries = new List<string>();
        foreach (var day in new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
                     DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday })
        {
            var d = day.ToString()[..3];
            if (_config.WorkDays.Contains(day))
            {
                if (_start != TimeOnly.MinValue) entries.Add($"{d}-00:00,{Rate(_config.OffHoursUploadLimitKiB)}");
                entries.Add($"{d}-{_start.ToString("HH:mm", CultureInfo.InvariantCulture)},{Rate(_config.WorkHoursUploadLimitKiB)}");
                entries.Add($"{d}-{_end.ToString("HH:mm", CultureInfo.InvariantCulture)},{Rate(_config.OffHoursUploadLimitKiB)}");
            }
            else
            {
                entries.Add($"{d}-00:00,{Rate(_config.OffHoursUploadLimitKiB)}");
            }
        }

        return string.Join(' ', entries);
    }

    /// <summary>Ближайший момент смены ограничения; null — ограничение по времени не меняется.</summary>
    public DateTime? NextChange(DateTime local)
    {
        if (!_hasHours || _config.WorkHoursUploadLimitKiB == _config.OffHoursUploadLimitKiB || _config.WorkDays.Count == 0)
            return null;

        var current = IsWorkTime(local);
        for (var day = 0; day <= 8; day++)
        {
            var date = local.Date.AddDays(day);
            foreach (var t in new[] { _start, _end })
            {
                var candidate = date.Add(t.ToTimeSpan());
                if (candidate > local && IsWorkTime(candidate) != current) return candidate;
            }
        }

        return null;
    }
}
