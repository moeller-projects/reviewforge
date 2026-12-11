using ReviewForge.Core.Ports;

namespace ReviewForge.Service;

/// <summary>Renews one durable queue attempt and cancels execution if its lease is lost.</summary>
public sealed class QueueLeaseHeartbeat(
    Func<QueueLease, QueueLease?> renewClaim,
    QueueLease initialLease,
    CancellationTokenSource executionCancellation,
    TimeProvider? clock = null)
{
    private static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxInterval = TimeSpan.FromMinutes(3);
    private readonly TimeProvider _Clock = clock ?? TimeProvider.System;
    private readonly TimeSpan _Interval = GetInterval(initialLease.ExpiresAt - (clock ?? TimeProvider.System).GetUtcNow());
    private readonly object _Gate = new();
    private QueueLease _CurrentLease = initialLease;
    private Exception? _Failure;

    public QueueLease CurrentLease
    {
        get { lock (_Gate) return _CurrentLease; }
    }

    public bool IsValid
    {
        get
        {
            lock (_Gate)
            {
                if (_Failure is not null) return false;
                if (_Clock.GetUtcNow() < _CurrentLease.ExpiresAt) return true;
            }

            Lose(new InvalidOperationException("The durable queue lease expired."));
            return false;
        }
    }

    public async Task RunUntilCancelled(CancellationToken stoppingToken)
    {
        if (!IsValid) return;
        using var timer = new PeriodicTimer(_Interval, _Clock);
        using var expiryStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var expiry = WatchExpiryAsync(expiryStop.Token);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                // Synchronous SQLite waits must not hold up the provider's timer callbacks.
                await Task.Yield();
                if (!IsValid) return;
                var current = CurrentLease;
                QueueLease? renewed;
                try
                {
                    renewed = renewClaim(current);
                }
                catch (Exception ex)
                {
                    Lose(new InvalidOperationException("Durable queue lease renewal failed.", ex));
                    return;
                }

                // A late response cannot bridge a gap in locally confirmed ownership.
                if (!IsValid) return;
                if (renewed is null || renewed.RunId != current.RunId || renewed.Token != current.Token
                    || renewed.ExpiresAt <= _Clock.GetUtcNow())
                {
                    Lose(new InvalidOperationException("The durable queue lease was lost or expired."));
                    return;
                }

                lock (_Gate)
                {
                    if (_Failure is not null) return;
                    if (_Clock.GetUtcNow() < _CurrentLease.ExpiresAt)
                    {
                        _CurrentLease = renewed;
                        continue;
                    }
                }
                Lose(new InvalidOperationException("The durable queue lease expired during renewal."));
                return;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            expiryStop.Cancel();
            await expiry.ConfigureAwait(false);
        }
    }

    private async Task WatchExpiryAsync(CancellationToken ct)
    {
        try
        {
            while (IsValid)
            {
                var remaining = CurrentLease.ExpiresAt - _Clock.GetUtcNow();
                if (remaining <= TimeSpan.Zero) continue;
                await Task.Delay(remaining < _Interval ? remaining : _Interval, _Clock, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    public void ThrowIfLost()
    {
        if (IsValid) return;
        lock (_Gate)
        {
            throw new InvalidOperationException("The durable queue lease was lost.", _Failure);
        }
    }

    private void Lose(Exception failure)
    {
        lock (_Gate)
        {
            _Failure ??= failure;
        }

        executionCancellation.Cancel();
    }

    private static TimeSpan GetInterval(TimeSpan remaining)
        => TimeSpan.FromTicks(Math.Clamp(remaining.Ticks / 3, MinInterval.Ticks, MaxInterval.Ticks));
}
