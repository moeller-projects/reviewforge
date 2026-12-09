using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class SourceAttemptReservationTests
{
    private static SourcePublicationProgress Attempt(SourcePublicationEnvelope e, bool reply) => reply
        ? e.Progress with { Deliveries = [e.Progress.Deliveries[0] with { ReplyAttempted = true,
            ReplyNotAttempted = false, ReplyAttemptRevision = checked(e.Revision + 1) }] }
        : e.Progress with { SummaryAttempted = true, SummaryNotAttempted = false, SummaryAttemptRevision = checked(e.Revision + 1) };

    private static SourcePublicationProgress NoCall(SourcePublicationEnvelope e, bool reply) => reply
        ? e.Progress with { Deliveries = [e.Progress.Deliveries[0] with { ReplyNotAttempted = true }] }
        : e.Progress with { SummaryNotAttempted = true };

    private static SourcePublicationEnvelope Seed(FakePullRequestSource source, bool reply)
    {
        var now = DateTimeOffset.UtcNow;
        var run = new ReviewRun(Guid.NewGuid(), new("o", "p", "r", 1), source.Pr.SourceCommitSha,
            ReviewKind.Full, now, null, false, [], FindingObservations: []);
        var root = new ThreadComment(source.User.Id, "bot", true, "original", now);
        source.Threads.Add(new(7, "old", ReviewThreadStatus.Active, [root]));
        return SourcePublicationEnvelope.Bootstrap(new(run, source.Pr, source.User, new(), [], [],
            reply ? [new("triage-0", 7, "old", null, FixSourceComment.From(root)!, null, "exact reply", ReviewThreadStatus.Fixed)] : [], [],
            new(RunKind.Review, "Manual", false, null, now, run.HeadSha, [], [], false)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Canonical_reservations_roundtrip_and_only_positive_no_call_can_rearm(bool sqlite, bool reply)
    {
        var path = Path.Combine(Path.GetTempPath(), $"source-attempt-{Guid.NewGuid():N}.db");
        var connection = $"Data Source={path};Pooling=False";
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
            var initial = Seed(new(), reply);
            await store.SaveRunAsync(initial.Snapshot.Run, ct);
            var e = await store.CreateSourcePublicationAsync(initial, ct);
            e = await store.AdvanceSourcePublicationAsync(e.RunId, e.Revision, e.Progress with { Allocations = [] }, ct);
            e = await store.AdvanceSourcePublicationAsync(e.RunId, e.Revision, e.Progress with { SummaryBody = "frozen summary" }, ct);
            // Legacy attempts without a reservation stamp are unknown, not positive no-call evidence.
            var legacy = reply ? e.Progress with { Deliveries = [new("triage-0", ReplyAttempted: true)] }
                : e.Progress with { SummaryAttempted = true };
            var old = e.Advance(e.Revision, legacy);
            Assert.Throws<InvalidOperationException>(() => old.Advance(old.Revision, NoCall(old, reply)));
            Assert.Throws<InvalidOperationException>(() => old.Advance(old.Revision, Attempt(old, reply)));
            e = await store.AdvanceSourcePublicationAsync(e.RunId, e.Revision, Attempt(e, reply), ct);
            var first = e;
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceSourcePublicationAsync(e.RunId, e.Revision, Attempt(e, reply), ct));
            e = await store.AdvanceSourcePublicationAsync(e.RunId, e.Revision, NoCall(e, reply), ct);
            if (sqlite) store = new SqliteFindingStore(connection);
            e = (await store.GetSourcePublicationAsync(e.RunId, ct))!;
            Assert.False(e.IsComplete); Assert.False(e.Progress.SourceSuperseded);
            Assert.True(reply ? e.Progress.Deliveries[0].ReplyNotAttempted : e.Progress.SummaryNotAttempted);
            var badClear = reply ? e.Progress with { Deliveries = [e.Progress.Deliveries[0] with { ReplyNotAttempted = false }] }
                : e.Progress with { SummaryNotAttempted = false };
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceSourcePublicationAsync(e.RunId, e.Revision, badClear, ct));
            await Assert.ThrowsAsync<ArgumentException>(() => store.AdvanceSourcePublicationAsync(e.RunId, e.Revision,
                e.Progress with { SourceCompleted = true, SourceReviewPersisted = true }, ct));
            e = await store.AdvanceSourcePublicationAsync(e.RunId, e.Revision, Attempt(e, reply), ct);
            Assert.True((reply ? e.Progress.Deliveries[0].ReplyAttemptRevision : e.Progress.SummaryAttemptRevision)
                > (reply ? first.Progress.Deliveries[0].ReplyAttemptRevision : first.Progress.SummaryAttemptRevision));
            // An audit of the old reservation cannot clear the retry's new unknown attempt.
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceSourcePublicationAsync(e.RunId, first.Revision, NoCall(first, reply), ct));
            var receipt = reply ? e.Progress with { Deliveries = [e.Progress.Deliveries[0] with { ReplyDelivered = true }] }
                : e.Progress with { SummaryThreadId = 99 };
            e = await store.AdvanceSourcePublicationAsync(e.RunId, e.Revision, receipt, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceSourcePublicationAsync(e.RunId, e.Revision, Attempt(e, reply), ct));
            await Assert.ThrowsAsync<ArgumentException>(() => store.AdvanceSourcePublicationAsync(e.RunId, e.Revision, NoCall(e, reply), ct));
            var corrupt = reply ? e with { Progress = e.Progress with { Deliveries = [e.Progress.Deliveries[0] with { ReplyAttemptRevision = -1 }] } }
                : e with { Progress = e.Progress with { SummaryAttemptRevision = -1 } };
            Assert.Throws<ArgumentException>(corrupt.Validate);
            var overflow = first with { Revision = long.MaxValue };
            Assert.Throws<OverflowException>(() => overflow.Advance(overflow.Revision, overflow.Progress));
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Real_stage_restarts_known_uncalled_reservation_after_read_fault(bool sqlite, bool reply)
    {
        var path = Path.Combine(Path.GetTempPath(), $"source-retry-{Guid.NewGuid():N}.db");
        var connection = $"Data Source={path};Pooling=False";
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
            var source = new FakePullRequestSource { RetainPublicationEvidence = true };
            var initial = Seed(source, reply);
            await store.SaveRunAsync(initial.Snapshot.Run, ct); await store.CreateSourcePublicationAsync(initial, ct);
            var chat = new FakeChatClientFactory(new ScriptedChatClient());
            PublishReviewSourceStage Stage() => new(store, source, new FindingPublisher(store, source,
                (IFindingDecisionStore)store, chat), (IFindingDecisionStore)store, TimeProvider.System);
            source.BeforeGetPullRequest = () =>
            {
                var e = store.GetSourcePublicationAsync(initial.RunId, ct).GetAwaiter().GetResult()!;
                if (reply ? e.Progress.Deliveries[0].ReplyAttempted : e.Progress.SummaryAttempted)
                    throw new IOException("transient post-reservation read failure");
            };
            using var ctx = new ReviewContext(initial.Snapshot.Run.Pr, initial.Snapshot.Run.StartedAt, initial.RunId) { PublishGuard = () => true };
            await Assert.ThrowsAsync<IOException>(() => Stage().ExecuteAsync(ctx, ct));
            var pending = (await store.GetSourcePublicationAsync(initial.RunId, ct))!;
            Assert.False(pending.IsComplete); Assert.False(pending.Progress.SourceSuperseded);
            Assert.Empty(source.StatusChanges); Assert.Empty(source.Replies); Assert.Empty(source.GeneralComments);
            source.BeforeGetPullRequest = null;
            if (sqlite) store = new SqliteFindingStore(connection);
            using var resumed = new ReviewContext(initial.Snapshot.Run.Pr, initial.Snapshot.Run.StartedAt, initial.RunId) { PublishGuard = () => true };
            await Stage().ExecuteAsync(resumed, ct); await Stage().ExecuteAsync(resumed, ct);
            var completed = (await store.GetSourcePublicationAsync(initial.RunId, ct))!;
            Assert.True(completed.IsComplete); Assert.Single(source.GeneralComments);
            Assert.Equal(reply ? 1 : 0, source.Replies.Count);
            if (reply) Assert.Equal("exact reply", source.Replies.Single().Text);
            else Assert.Equal(pending.Progress.SummaryBody, source.GeneralComments.Single());
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }
}
