using OpenNetLimit.Service.Storage;

namespace OpenNetLimit.Service;

/// <summary>Keep the local control pipe available even when traffic collection couldn't start.</summary>
internal sealed class WorkerControlPipe(Func<CancellationToken, Task> runControlPipe, StateFileStore stateStore, ILogger logger)
{
    // While another program holds the name, only last-error.txt can tell the user why.
    public void NameTakenChanged(string? reason)
    {
        if (reason is null)
            stateStore.ClearLastError("pipe");
        else
            stateStore.RecordLastError("pipe", reason);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        int consecutiveFailures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await runControlPipe(ct);
                break;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                consecutiveFailures++;
                var delay = Math.Min(1000 * (1 << Math.Min(consecutiveFailures - 1, 5)), 30_000);
                logger.LogError(ex, "IPC pipe server crashed (attempt {Attempt}), restarting in {Delay}ms",
                    consecutiveFailures, delay);
                stateStore.RecordLastError("pipe", $"IPC pipe server crashed: {ex.Message}");
                try { await Task.Delay(delay, ct); }
                catch (OperationCanceledException) { break; }
            }
        }
    }
}
