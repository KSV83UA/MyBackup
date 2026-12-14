using MyBackup.Core.Config;
using MyBackup.Core.Watch;

namespace MyBackup.Service;

/// <summary>
/// Контроль баз по расписанию: первая проверка через несколько минут после старта службы (SQL Server успевает
/// запуститься), дальше раз в час и вскоре после каждого сохранения настроек — чтобы сводка сразу показывала,
/// что базу добавили в задачу.
/// </summary>
internal sealed class WatchService(ConfigStore store, WatchMonitor monitor, ILogger<WatchService> logger) : BackgroundService
{
    private static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    private static readonly TimeSpan AfterChange = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var changed = new SemaphoreSlim(0, 1);
        void OnChanged(AppConfig _)
        {
            try
            {
                changed.Release();
            }
            catch (SemaphoreFullException)
            {
                // уже отмечено
            }
        }

        store.Changed += OnChanged;
        try
        {
            await Task.Delay(FirstDelay, ct);
            while (!ct.IsCancellationRequested)
            {
                if (store.Current.Watch.Enabled)
                {
                    try
                    {
                        var r = await monitor.CheckAsync(ct);
                        logger.LogDebug("Контроль баз: без копии {Count}", r.Items.Count);
                    }
                    catch (Exception e) when (!ct.IsCancellationRequested)
                    {
                        logger.LogWarning(e, "Контроль баз: проверка не выполнена");
                    }
                }

                var tick = Task.Delay(Interval, ct);
                var change = changed.WaitAsync(ct);
                if (await Task.WhenAny(tick, change) == change)
                {
                    await change;
                    await Task.Delay(AfterChange, ct);
                }

                ct.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // остановка службы
        }
        finally
        {
            store.Changed -= OnChanged;
        }
    }
}
