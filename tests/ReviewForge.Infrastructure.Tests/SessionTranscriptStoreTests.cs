using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Transcripts;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public class SessionTranscriptStoreTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Store_and_shared_fake_bound_actual_json_and_enforce_public_contract(bool sqlite)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        var ct = TestContext.Current.CancellationToken;
        try
        {
            ISessionTranscriptStore store = sqlite ? new SqliteFindingStore($"Data Source={path};Pooling=False") : new FakeFindingStore();
            Assert.Equal("legacy-not-recorded", (await store.ReadTranscriptAsync(id, 0, 1, now, ct)).State);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ReadTranscriptAsync(id, -1, 1, now, ct));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ExpireTranscriptsAsync(now, 0, ct));
            var collector = new RunTranscriptCollector(id, new TranscriptLimits());
            collector.Retain("ExecuteReasoning", "Review", "main", now, now, false,
                Enumerable.Range(0, 10).Select(_ => new ChatMessage(ChatRole.User, new string('\0', 512 * 1024))), new(100, 20, 120));
            var snapshot = collector.Snapshot(now, now.AddDays(7));
            Assert.True(JsonSerializer.SerializeToUtf8Bytes(snapshot).Length <= 10 * 1024 * 1024);
            await store.FinalizeTranscriptAsync(snapshot, ct);
            long after = 0;
            var observed = new List<long>();
            do
            {
                var page = await store.ReadTranscriptAsync(id, after, 100, now, ct);
                Assert.True(JsonSerializer.SerializeToUtf8Bytes(page).Length <= TranscriptPages.MaxPageBytes);
                Assert.Equal(new TokenUsageDiagnostic(100, 20, 120), Assert.Single(page.Sessions).Usage);
                observed.AddRange(page.Messages.Select(m => m.Sequence));
                if (page.NextSequence is not { } next) break;
                Assert.True(next > after);
                after = next;
            } while (true);
            Assert.Equal(snapshot.Messages.Select(m => m.Sequence), observed);
            Assert.Equal(1, await store.ExpireTranscriptsAsync(now.AddDays(8), 10, ct));
            Assert.Equal("expired", (await store.ReadTranscriptAsync(id, 0, 1, now.AddDays(8), ct)).State);
            Assert.Equal(0, await store.ExpireTranscriptsAsync(now.AddDays(8), 10, ct));
            if (store is FakeFindingStore fake)
            {
                fake.ThrowOnTranscriptRead = true;
                await Assert.ThrowsAsync<InvalidOperationException>(() => fake.ReadTranscriptAsync(id, 0, 1, now, ct));
                fake.ThrowOnTranscriptWrite = true;
                await Assert.ThrowsAsync<InvalidOperationException>(() => fake.FinalizeTranscriptAsync(snapshot, ct));
            }
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Expiry_is_bounded_and_finalization_cannot_resurrect_cleaned_content(bool sqlite)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        var now = DateTimeOffset.UtcNow;
        var ct = TestContext.Current.CancellationToken;
        try
        {
            ISessionTranscriptStore store = sqlite ? new SqliteFindingStore($"Data Source={path};Pooling=False") : new FakeFindingStore();
            var snapshots = Enumerable.Range(0, 3).Select(_ =>
            {
                var collector = new RunTranscriptCollector(Guid.NewGuid(), new());
                collector.Retain("s", "p", "1", now, now, false, [new(ChatRole.User, "expired-private")]);
                return collector.Snapshot(now.AddDays(-8), now.AddDays(-1));
            }).ToArray();
            foreach (var snapshot in snapshots) await store.FinalizeTranscriptAsync(snapshot, ct);
            Assert.Equal(2, await store.ExpireTranscriptsAsync(now, 2, ct));
            foreach (var snapshot in snapshots)
            {
                await store.FinalizeTranscriptAsync(snapshot, ct);
                var page = await store.ReadTranscriptAsync(snapshot.RunId, 0, 100, now, ct);
                Assert.Equal("expired", page.State);
                Assert.Empty(page.Sessions);
                Assert.Empty(page.Messages);
            }
            Assert.Equal(1, await store.ExpireTranscriptsAsync(now, 2, ct));
            Assert.Equal(0, await store.ExpireTranscriptsAsync(now, 2, ct));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ExpireTranscriptsAsync(now, 2, cancelled.Token));
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Append_preserves_terminal_history_and_rebases_sequences(bool sqlite)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        var now = DateTimeOffset.UtcNow;
        var ct = TestContext.Current.CancellationToken;
        try
        {
            ISessionTranscriptStore store = sqlite ? new SqliteFindingStore($"Data Source={path};Pooling=False") : new FakeFindingStore();
            var id = Guid.NewGuid();
            TranscriptSnapshot Capture(string text)
            {
                var collector = new RunTranscriptCollector(id, new(MaxMessages: 3));
                collector.Retain("compare", "Review", "main", now, now, false, [new(ChatRole.User, text)]);
                return collector.Snapshot(now, now.AddDays(7));
            }
            var original = Capture("original");
            await store.FinalizeTranscriptAsync(original, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendTranscriptAsync(Capture("not terminal"), ct));
            await ((IRunExecutionStore)store).FinalizeExecutionAsync(id, now, ct);
            await store.AppendTranscriptAsync(Capture("second") with { ExpiresAt = now.AddDays(30) }, ct);
            await store.AppendTranscriptAsync(Capture("third"), ct);
            await store.AppendTranscriptAsync(Capture("over limit"), ct);
            var page = await store.ReadTranscriptAsync(id, 0, 100, now, ct);
            Assert.Equal(new[] { "original", "second", "third" }, page.Messages.Select(m => m.Text));
            Assert.Equal(new long[] { 1, 2, 3 }, page.Messages.Select(m => m.Sequence));
            Assert.Equal(original.Sessions[0], page.Sessions[0]);
            Assert.True(page.Truncated);
            Assert.True(await ((IRunExecutionStore)store).IsExecutionFinalizedAsync(id, ct));
            Assert.Equal("expired", (await store.ReadTranscriptAsync(id, 0, 100, now.AddDays(8), ct)).State);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Append_does_not_resurrect_disabled_or_expired_and_can_create_for_completed_legacy(bool sqlite)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        var now = DateTimeOffset.UtcNow;
        var ct = TestContext.Current.CancellationToken;
        try
        {
            ISessionTranscriptStore store = sqlite ? new SqliteFindingStore($"Data Source={path};Pooling=False") : new FakeFindingStore();
            foreach (var state in new[] { "disabled", "expired", "available", "legacy" })
            {
                var id = Guid.NewGuid();
                var collector = new RunTranscriptCollector(id, new());
                collector.Retain("compare", "Review", "main", now, now, true, [new(ChatRole.User, "new")]);
                var addition = collector.Snapshot(now, now.AddDays(7));
                await ((IFindingStore)store).SaveRunAsync(new ReviewRun(id, new("org", "project", "repo", 1), "head", ReviewKind.Full,
                    now, now, true, []), ct);
                Assert.False(await ((IRunExecutionStore)store).IsExecutionFinalizedAsync(id, ct));
                if (state != "legacy")
                    await store.FinalizeTranscriptAsync(addition with { State = state, ExpiresAt = state == "disabled" ? now.AddDays(7) : now.AddDays(-1) }, ct);
                await store.AppendTranscriptAsync(addition, ct);
                var page = await store.ReadTranscriptAsync(id, 0, 100, now, ct);
                Assert.Equal(state == "legacy" ? "partial" : state == "disabled" ? "disabled" : "expired", page.State);
                if (state == "legacy") Assert.Single(page.Messages); else Assert.Empty(page.Messages);
                await store.ExpireTranscriptsAsync(now, 10, ct);
                await store.AppendTranscriptAsync(addition, ct);
                Assert.Equal(page.State, (await store.ReadTranscriptAsync(id, 0, 100, now, ct)).State);
                Assert.False(await ((IRunExecutionStore)store).IsExecutionFinalizedAsync(id, ct));
            }
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Additive_store_finalizes_once_pages_and_expires_content()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        try
        {
            var store = new SqliteFindingStore($"Data Source={path}");
            var id = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var collector = new RunTranscriptCollector(id, new TranscriptLimits());
            collector.Retain("ExecuteReasoning", "Review", "main", now, now, false,
                [new(ChatRole.User, "first"), new(ChatRole.Assistant, "second")]);
            var snapshot = collector.Snapshot(now, now.AddDays(7));
            await store.FinalizeTranscriptAsync(snapshot, TestContext.Current.CancellationToken);
            // An additive upgrade/reopen preserves immutable terminal content.
            var reopened = (ISessionTranscriptStore)new SqliteFindingStore($"Data Source={path}");
            await reopened.FinalizeTranscriptAsync(snapshot with { Messages = [] }, TestContext.Current.CancellationToken);
            var page = await reopened.ReadTranscriptAsync(id, 0, 1, now, TestContext.Current.CancellationToken);
            Assert.Equal("first", Assert.Single(page.Messages).Text);
            Assert.Equal(1, page.NextSequence);
            page = await reopened.ReadTranscriptAsync(id, 1, 1, now, TestContext.Current.CancellationToken);
            Assert.Equal("second", Assert.Single(page.Messages).Text);
            Assert.Null(page.NextSequence);
            page = await reopened.ReadTranscriptAsync(id, 0, 50, now.AddDays(8), TestContext.Current.CancellationToken);
            Assert.Equal("expired", page.State);
            Assert.Empty(page.Messages);
            Assert.Equal(1, await reopened.ExpireTranscriptsAsync(now.AddDays(8), 10, TestContext.Current.CancellationToken));
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }
}
