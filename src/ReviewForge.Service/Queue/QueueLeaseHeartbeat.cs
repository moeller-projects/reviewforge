using ReviewForge.Core.Ports;

namespace ReviewForge.Service;

/// <summary>Renews only the durable queue lease. Loss is irreversible for this execution.</summary>
public sealed class QueueLeaseHeartbeat(IReviewQueue queue, Guid runId, TimeSpan interval, TimeProvider time)
{
    private int _Lost;
    public bool Lost => Volatile.Read(ref _Lost) != 0;

    public async Task RunUntilCancelled(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(interval, time);
        while (true)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }

            // A renewal exception (including cancellation from storage) is not host shutdown.
            try
            {
                if (!queue.RenewClaim(runId))
                    throw new InvalidOperationException("Durable queue lease lost.");
            }
            catch
            {
                Interlocked.Exchange(ref _Lost, 1);
                throw;
            }
        }
    }
}
