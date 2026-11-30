using ReviewForge.Infrastructure.Chat;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public class GovernorProfileTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stream_disposal_releases_slot_and_preserves_primary_error(bool failDuringRead)
    {
        using var governor = new LlmGovernor(1);
        var primary = new InvalidOperationException("transport");
        var disposal = new IOException("dispose");
        var raw = new ScriptedChatClient { StreamingUpdates = [], ThrowOnStream = failDuringRead ? primary : null, ThrowOnStreamDispose = disposal };
        using var client = new GovernedChatClient(raw, governor);
        var actual = await Record.ExceptionAsync(async () => {
            await foreach (var _ in client.GetStreamingResponseAsync([], cancellationToken: TestContext.Current.CancellationToken)) { }
        });
        Assert.Same(failDuringRead ? primary : disposal, actual);
        Assert.Equal(0, governor.Inflight);
    }

    [Theory]
    [InlineData(false, "completed")]
    [InlineData(true, "completed")]
    [InlineData(false, "cancelled")]
    [InlineData(true, "cancelled")]
    [InlineData(false, "timeout")]
    [InlineData(true, "timeout")]
    public async Task Failed_admission_never_reaches_transport_and_releases_capacity(bool streaming, string outcome)
    {
        using var governor = new LlmGovernor(1);
        var blocker = await governor.AcquireAsync(TestContext.Current.CancellationToken);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var raw = new ScriptedChatClient { StreamingUpdates = [] };
        var client = new GovernedChatClient(raw, governor, outcome == "timeout" ? 0 : 30);
        var pending = Record.ExceptionAsync(async () => {
            if (streaming) await foreach (var _ in client.GetStreamingResponseAsync([], cancellationToken: cancelled.Token)) { }
            else await client.GetResponseAsync([], cancellationToken: cancelled.Token);
        });
        Assert.Equal(0, raw.ResponseAttempts);
        Assert.Equal(0, raw.StreamingCalls);
        if (outcome == "cancelled") cancelled.Cancel();
        if (outcome == "completed") blocker.Dispose();
        var error = await pending;
        if (outcome == "timeout") Assert.IsType<LlmGovernorTimeoutException>(error);
        else if (outcome == "cancelled") Assert.IsAssignableFrom<OperationCanceledException>(error);
        else Assert.Null(error);
        blocker.Dispose();
        Assert.Equal(outcome == "completed" ? 1 : 0, streaming ? raw.StreamingCalls : raw.ResponseAttempts);
        Assert.Equal(0, governor.Inflight);
    }
}
