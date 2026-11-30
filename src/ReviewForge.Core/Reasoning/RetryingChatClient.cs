using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace ReviewForge.Core.Reasoning;

/// <summary>Retries transient chat transport failures before a response is observed.</summary>
internal sealed class RetryingChatClient(IChatClient inner, Func<Exception, bool> isTransientFailure, ILogger? logger = null) : DelegatingChatClient(inner)
{
    private const int MaxAttempts = 3;
    private static readonly TimeSpan BaseDelay = TimeSpan.FromMilliseconds(250);

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        for (var number = 1;; number++)
        {
            try { return await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex)
            {
                if (!ShouldRetry(ex, number, cancellationToken)) throw;
                await DelayAsync(number, ex, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var materialized = messages as ChatMessage[] ?? messages.ToArray();
        for (var number = 1;; number++)
        {
            IAsyncEnumerator<ChatResponseUpdate>? stream = null;
            var observedUpdate = false;
            Exception? failure = null;
            try
            {
                // Synchronous stream creation failures retain their original behavior: no retry.
                try { stream = base.GetStreamingResponseAsync(materialized, options, cancellationToken).GetAsyncEnumerator(cancellationToken); }
                catch (Exception ex) { failure = ex; throw; }
                while (true)
                {
                    bool next;
                    try { next = await stream.MoveNextAsync().ConfigureAwait(false); }
                    catch (Exception ex)
                    {
                        failure = ex;
                        if (!observedUpdate && ShouldRetry(ex, number, cancellationToken)) break;
                        throw;
                    }
                    if (!next) yield break;
                    observedUpdate = true;
                    yield return stream.Current;
                }
            }
            finally
            {
                try { if (stream is not null) await stream.DisposeAsync().ConfigureAwait(false); }
                catch when (failure is not null) { /* Preserve the original transport failure, not a secondary disposal error. */ }
            }
            await DelayAsync(number, failure!, cancellationToken).ConfigureAwait(false);
        }
    }

    private bool ShouldRetry(Exception exception, int attempt, CancellationToken ct)
    {
        if (attempt >= MaxAttempts || ct.IsCancellationRequested || exception is OperationCanceledException) return false;
        return isTransientFailure(exception);
    }

    private async Task DelayAsync(int attempt, Exception exception, CancellationToken ct)
    {
        var delayMs = BaseDelay.TotalMilliseconds * (1 << (attempt - 1));
        var jittered = TimeSpan.FromMilliseconds(delayMs * (0.75 + Random.Shared.NextDouble() * 0.5));
        logger?.LogWarning(exception,
            "Chat request failed transiently (attempt {Attempt}/{MaxAttempts}); retrying in {DelayMs} ms",
            attempt, MaxAttempts, jittered.TotalMilliseconds);
        await Task.Delay(jittered, ct).ConfigureAwait(false);
    }
}
