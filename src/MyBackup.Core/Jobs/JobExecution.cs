using Microsoft.Extensions.Logging;
using MyBackup.Core.Config;
using MyBackup.Core.Copies;
using MyBackup.Core.Restic;

namespace MyBackup.Core.Jobs;

/// <summary>Запуск задачи любого вида: копирование через restic или синхронизация папки.</summary>
public static class JobExecution
{
    public static Task<RunReport> RunAsync(AppConfig config, JobConfig job, string trigger, IJobProgress? progress, ILogger logger,
        CancellationToken ct) =>
        job.IsSync
            ? new SyncRunner(config, logger).RunAsync(job, trigger, progress, ct)
            : new JobRunner(config, new ResticRunner(ResticSettings.FromConfig(config), logger), logger).RunAsync(job, trigger, progress, ct);
}
