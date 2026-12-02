using Cronos;
using MyBackup.Core.Config;
using MyBackup.Core.Jobs;

namespace MyBackup.Service;

/// <summary>
/// Ставит задачи в очередь по расписанию cron. Проверка раз в 20 секунд: если сервер спал в момент запуска,
/// задача стартует сразу после пробуждения (один раз). Если служба не работала (сервер выключали или
/// перезагружали), пропущенный запуск выполняется через пару минут после старта службы — тоже один раз.
/// После сохранения настроек расписание пересчитывается без перезапуска службы.
/// </summary>
internal sealed class SchedulerService(
    ConfigStore store,
    JobQueue queue,
    ScheduleInfo schedule,
    ScheduleState state,
    HistoryStore history,
    ILogger<SchedulerService> logger) : BackgroundService
{
    /// <summary>Пауза после старта службы перед догоняющим запуском: сеть и другие службы успевают подняться.</summary>
    private static readonly TimeSpan CatchUpDelay = TimeSpan.FromMinutes(2);

    private const string ByScheduleTrigger = "по расписанию";

    private sealed record Entry(JobConfig Job, CronExpression Cron);

    private readonly Dictionary<string, DateTimeOffset> _catchUp = new(StringComparer.OrdinalIgnoreCase);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        AppConfig? applied = null;
        var entries = new List<Entry>();

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
        try
        {
            do
            {
                var config = store.Current;
                if (!ReferenceEquals(config, applied))
                {
                    entries = Apply(config, entries, startup: applied is null);
                    applied = config;
                }

                var now = DateTimeOffset.Now;
                foreach (var (job, cron) in entries)
                {
                    var at = schedule.NextRun(job.Name);
                    if (at is null || at > now) continue;

                    var trigger = _catchUp.Remove(job.Name, out var missed)
                        ? $"пропущенный запуск {missed.ToLocalTime():dd.MM HH:mm}"
                        : ByScheduleTrigger;
                    if (queue.TryEnqueue(job.Name, trigger))
                        logger.LogInformation("Задача {Job} поставлена в очередь ({Trigger})", job.Name, trigger);
                    else
                        logger.LogWarning("Задача {Job} ещё выполняется — запуск по расписанию пропущен", job.Name);

                    state.SetHandled(job.Name, now);
                    schedule.Set(job.Name, cron.GetNextOccurrence(now, TimeZoneInfo.Local));
                }
            } while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // остановка службы
        }
    }

    /// <summary>Новый список задач; у задач с прежним расписанием время следующего запуска не сбрасывается.</summary>
    private List<Entry> Apply(AppConfig config, List<Entry> previous, bool startup)
    {
        var result = new List<Entry>();
        schedule.Retain(config.Jobs.Select(j => j.Name));
        foreach (var job in config.Jobs)
        {
            if (!job.Enabled)
            {
                schedule.Set(job.Name, null);
                schedule.SetError(job.Name, null);
                _catchUp.Remove(job.Name);
                continue;
            }

            CronExpression cron;
            try
            {
                cron = CronExpression.Parse(job.Schedule);
            }
            catch (CronFormatException e)
            {
                schedule.Set(job.Name, null);
                schedule.SetError(job.Name, e.Message);
                _catchUp.Remove(job.Name);
                logger.LogError("Задача {Job}: неверное расписание {Schedule} — по расписанию не запускается", job.Name, job.Schedule);
                continue;
            }

            schedule.SetError(job.Name, null);
            var old = previous.FirstOrDefault(e => e.Job.Name.Equals(job.Name, StringComparison.OrdinalIgnoreCase));
            if (old is null || old.Job.Schedule != job.Schedule || schedule.NextRun(job.Name) is null)
            {
                var now = DateTimeOffset.Now;
                var missed = startup ? FindMissed(job, cron, now) : null;
                if (missed is { } m)
                {
                    var at = now + CatchUpDelay;
                    _catchUp[job.Name] = m;
                    schedule.Set(job.Name, at);
                    logger.LogWarning("Задача {Job}: запуск {Missed:dd.MM.yyyy HH:mm} пропущен (служба не работала) — выполним в {At:HH:mm}",
                        job.Name, m.ToLocalTime(), at.ToLocalTime());
                }
                else
                {
                    // Задачу добавили, включили или сменили расписание: прежние сроки не догоняем.
                    if (!startup || state.HandledUntil(job.Name) is null) state.SetHandled(job.Name, now);
                    _catchUp.Remove(job.Name);
                    var at = cron.GetNextOccurrence(now, TimeZoneInfo.Local);
                    schedule.Set(job.Name, at);
                    logger.LogInformation("Задача {Job}: следующий запуск {At:dd.MM.yyyy HH:mm}", job.Name, at?.ToLocalTime());
                }
            }

            result.Add(new Entry(job, cron));
        }

        return result;
    }

    /// <summary>
    /// Пропущенный запуск при старте службы: время по расписанию после последнего отработанного
    /// (по файлу состояния или журналу запусков), которое уже прошло.
    /// </summary>
    private DateTimeOffset? FindMissed(JobConfig job, CronExpression cron, DateTimeOffset now)
    {
        var handled = state.HandledUntil(job.Name);
        var lastRun = history.ReadLast(1, job.Name).FirstOrDefault()?.Started;
        var reference = handled is null ? lastRun : lastRun is null ? handled : handled > lastRun ? handled : lastRun;
        return ScheduleState.FindMissed(cron, reference, now, TimeZoneInfo.Local);
    }
}
