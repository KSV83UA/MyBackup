using Microsoft.Extensions.Logging;
using MyBackup.Core.Restic;

namespace MyBackup.Web;

/// <summary>Одно восстановление в папку: что, куда и как идёт.</summary>
internal sealed class RestoreState(string snapshot, string path, string target, bool isFile, long? size)
{
    public string Snapshot => snapshot;
    public string Path => path;
    public string Target => target;
    public bool IsFile => isFile;
    public long? Size => size;
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;
    public DateTimeOffset? FinishedAt { get; set; }
    public RestoreProgress? Progress { get; private set; }
    public string? Error { get; set; }
    public bool Cancelled { get; set; }
    public bool Running => FinishedAt is null;

    public void Report(RestoreProgress progress) => Progress = progress;

    public object View() => new
    {
        snapshot = Snapshot,
        path = Path,
        target = Target,
        isFile = IsFile,
        startedAt = StartedAt,
        finishedAt = FinishedAt,
        running = Running,
        percent = Progress?.Percent,
        bytesDone = Progress?.BytesDone,
        totalBytes = Progress?.TotalBytes ?? Size,
        filesDone = Progress?.FilesDone,
        totalFiles = Progress?.TotalFiles,
        error = Error,
        cancelled = Cancelled,
    };
}

/// <summary>Восстановление идёт в фоне по одному: страницу можно закрыть и открыть снова — ход не теряется.</summary>
internal sealed class RestoreTracker
{
    private readonly Lock _lock = new();
    private CancellationTokenSource? _cts;

    public RestoreState? Current { get; private set; }
    public bool Running => Current?.Running == true;

    public bool TryStart(RestoreState state, Func<RestoreState, CancellationToken, Task> run, ILogger log)
    {
        CancellationToken ct;
        lock (_lock)
        {
            if (Running) return false;
            Current = state;
            _cts = new CancellationTokenSource();
            ct = _cts.Token;
        }

        log.LogInformation("Восстановление {Path} из снимка {Id} → {Target}", state.Path, state.Snapshot[..8], state.Target);
        _ = Task.Run(async () =>
        {
            try
            {
                await run(state, ct);
                log.LogInformation("Восстановлено: {Target}", state.Target);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                state.Cancelled = true;
                log.LogWarning("Восстановление {Target} остановлено", state.Target);
            }
            catch (Exception e)
            {
                state.Error = e.Message;
                log.LogWarning("Восстановление {Target} не удалось: {Error}", state.Target, e.Message);
            }
            finally
            {
                state.FinishedAt = DateTimeOffset.Now;
            }
        }, CancellationToken.None);
        return true;
    }

    public bool Cancel()
    {
        lock (_lock)
        {
            if (!Running) return false;
            _cts!.Cancel();
            return true;
        }
    }
}
