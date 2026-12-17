using ReviewForge.Core.Domain;

namespace ReviewForge.Service;

public sealed record CachedPullRequestMetadata(PullRequestMetadata? Metadata, DateTimeOffset FetchedAt, string? Warning);

public sealed partial class DashboardInventoryCache
{
    internal const int MetadataCapacity = 500;
    internal static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(10);
    private readonly Dictionary<PrKey, Task<CachedPullRequestMetadata>> _Metadata = [];
    private readonly SemaphoreSlim _MetadataSlots = new(4);

    /// <summary>Bounded, single-flight metadata reads for PRs absent from open inventory.
    /// Both successful and unknown results expire after 30 seconds; waiter cancellation never
    /// cancels a shared read. Host stop/disposal and a ten-second budget own fetch cancellation.</summary>
    public Task<CachedPullRequestMetadata> GetPullRequestMetadataAsync(PrKey pr, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_Gate)
        {
            ObjectDisposedException.ThrowIf(_Disposed, this);
            if (_Metadata.TryGetValue(pr, out var fetch) && (!fetch.IsCompleted ||
                fetch.IsCompletedSuccessfully && _Clock.GetUtcNow() - fetch.Result.FetchedAt < Ttl))
                return fetch.WaitAsync(ct);
            if (!_Metadata.ContainsKey(pr) && _Metadata.Count >= MetadataCapacity)
            {
                var oldest = _Metadata.Where(p => p.Value.IsCompleted)
                    .OrderBy(p => p.Value.IsCompletedSuccessfully ? p.Value.Result.FetchedAt : DateTimeOffset.MinValue).FirstOrDefault();
                if (oldest.Value is null)
                    return Task.FromResult(new CachedPullRequestMetadata(null, _Clock.GetUtcNow(), "PR metadata lookup capacity reached; PR status is unknown."));
                _Metadata.Remove(oldest.Key);
            }
            fetch = FetchMetadataAsync(pr);
            _Metadata[pr] = fetch;
            return fetch.WaitAsync(ct);
        }
    }

    private async Task<CachedPullRequestMetadata> FetchMetadataAsync(PrKey pr)
    {
        using var timeout = new CancellationTokenSource(MetadataTimeout, _Clock);
        using var fetch = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, _Stop.Token);
        var entered = false;
        try
        {
            await _MetadataSlots.WaitAsync(fetch.Token).ConfigureAwait(false);
            entered = true;
            var metadata = await _Source.GetPullRequestMetadataAsync(pr, fetch.Token).WaitAsync(fetch.Token).ConfigureAwait(false);
            fetch.Token.ThrowIfCancellationRequested();
            if (metadata?.Pr != pr)
                return new(null, _Clock.GetUtcNow(), "PR metadata is unavailable; PR status is unknown.");
            return new(metadata, _Clock.GetUtcNow(), metadata.State == PullRequestState.Unknown ? "PR status is unknown." : null);
        }
        catch (Exception) when (!_Stop.IsCancellationRequested)
        {
            return new(null, _Clock.GetUtcNow(), "PR metadata is unavailable; PR status is unknown.");
        }
        finally
        {
            if (entered) _MetadataSlots.Release();
        }
    }
}
