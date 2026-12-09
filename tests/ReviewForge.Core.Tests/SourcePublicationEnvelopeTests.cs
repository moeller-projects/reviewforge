using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class SourcePublicationEnvelopeTests
{
    private static SourcePublicationEnvelope Envelope(bool finding = false)
    {
        var source = new FakePullRequestSource(); var now = DateTimeOffset.UtcNow;
        var payload = new RichFinding { DedupeKey = "key", RuleId = "bug", Title = "Issue", Severity = "high", Category = "bug", Description = "claim", Anchor = new("a.cs", 3, 3) };
        var observation = FindingEvidence.Model(payload);
        var run = new ReviewRun(Guid.NewGuid(), new("o", "p", "r", 1), "head-sha", ReviewKind.Full, now, null, false,
            finding ? [new("key", "bug", "high", "Issue", "a.cs", 3, null, FindingJson: JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)))] : [],
            FindingObservations: finding ? [observation] : []);
        var intent = new FindingPublicationIntent(1, run.HeadSha, source.User.Id, observation.Id.ToString("N"), "key",
            new(new("a.cs", 3, 3), "literal root", null, null, null, "literal update"), null, null, false);
        return SourcePublicationEnvelope.Create(new(run, source.Pr, source.User, new(), [], [],
            [new("reply", 9, "old-key", new("a.cs", 1, 1), FixSourceComment.From(new(source.User.Id, "Bot", true, "root", now))!, null, "reply", ReviewThreadStatus.Fixed)],
            finding ? [new(intent, 1, DecisionOrigin.Human, "header-key")] : []));
    }

    [Theory]
    [InlineData("format")]
    [InlineData("revision")]
    [InlineData("run")]
    [InlineData("head")]
    [InlineData("pr")]
    [InlineData("kind")]
    [InlineData("completed")]
    [InlineData("observations")]
    [InlineData("draftready")]
    [InlineData("delivery-id")]
    [InlineData("reply")]
    [InlineData("superseded")]
    [InlineData("status")]
    [InlineData("summary-receipt")]
    [InlineData("summary-body")]
    [InlineData("complete")]
    [InlineData("hash")]
    [InlineData("anchor")]
    [InlineData("credentials")]
    [InlineData("query")]
    [InlineData("orphan-receipt")]
    public void Malformed_context_and_delivery_cannot_be_operational_state(string corrupt)
    {
        var envelope = Envelope(); var s = envelope.Snapshot; var p = envelope.Progress;
        envelope = corrupt switch
        {
            "format" => envelope with { Format = 99 }, "revision" => envelope with { Revision = -1 },
            "run" => envelope with { Snapshot = s with { Run = s.Run with { Id = Guid.Empty } } },
            "head" => envelope with { Snapshot = s with { Run = s.Run with { HeadSha = "other" } } },
            "pr" => envelope with { Snapshot = s with { Run = s.Run with { Pr = s.Run.Pr with { PrId = 99 } } } },
            "kind" => envelope with { Snapshot = s with { Run = s.Run with { Pipeline = nameof(RunKind.Resolve) } } },
            "completed" => envelope with { Snapshot = s with { Run = s.Run with { Success = true } } },
            "observations" => envelope with { Snapshot = s with { Run = s.Run with { FindingObservations = null } } },
            "draftready" => envelope with { Progress = p with { DraftReady = false } },
            "delivery-id" => envelope with { Progress = p with { Deliveries = [new("other")] } },
            "reply" => envelope with { Progress = p with { Deliveries = [new("reply", ReplyDelivered: true)] } },
            "superseded" => envelope with { Progress = p with { Deliveries = [new("reply", ReplyAttempted: true, ReplySuperseded: true)] } },
            "status" => envelope with { Progress = p with { Deliveries = [new("reply", StatusSuperseded: true)] } },
            "summary-receipt" => envelope with { Progress = p with { SummaryThreadId = 7 } },
            "summary-body" => envelope with { Progress = p with { SummaryAttempted = true } },
            "complete" => envelope with { Progress = p with { SourceCompleted = true, SourceReviewPersisted = true } },
            "hash" => envelope with { Snapshot = s with { Writes = [s.Writes[0] with { Root = s.Writes[0].Root with { BodyHash = "bad" } }] } },
            "credentials" => envelope with { Snapshot = s with { PullRequest = s.PullRequest with { CloneUrl = "https://user:credential@example/repo" } } },
            "query" => envelope with { Snapshot = s with { PullRequest = s.PullRequest with { CloneUrl = "https://example/repo?token=credential" } } },
            "orphan-receipt" => envelope with { Snapshot = s with { Writes = [s.Writes[0] with { Body = null }] },
                Progress = p with { Deliveries = [new("reply", ReplyAttempted: true)] } },
            _ => envelope with { Snapshot = s with { Writes = [s.Writes[0] with { Anchor = new("a.cs", 2, 1) }] } },
        };
        Assert.Throws<ArgumentException>(envelope.Validate);
    }

    [Theory]
    [InlineData("origin")]
    [InlineData("location")]
    [InlineData("decision")]
    [InlineData("target")]
    [InlineData("head")]
    [InlineData("id")]
    public void Frozen_finding_requires_exact_candidate_location_head_and_trusted_decision_binding(string corrupt)
    {
        var envelope = Envelope(true); var s = envelope.Snapshot; var b = s.Findings[0];
        envelope = corrupt switch
        {
            "origin" => envelope with { Snapshot = s with { Run = s.Run with { FindingObservations = [s.Run.FindingObservations![0] with { Origin = CandidateOrigin.Unknown }] } } },
            "location" => envelope with { Snapshot = s with { Run = s.Run with { FindingObservations = [s.Run.FindingObservations![0] with { ValidatedLocation = null }] } } },
            "decision" => envelope with { Snapshot = s with { Findings = [b with { DecisionOrigin = DecisionOrigin.Unknown }] } },
            "target" => envelope with { Snapshot = s with { Findings = [b with { Intent = b.Intent with { Target = b.Intent.Target with { NewAnchor = new("wrong.cs", 3, 3) } } }] } },
            "head" => envelope with { Snapshot = s with { Findings = [b with { Intent = b.Intent with { HeadSha = "other" } }] } },
            _ => envelope with { Snapshot = s with { Findings = [b with { Intent = b.Intent with { FindingId = Guid.NewGuid().ToString("N") } }] } },
        };
        Assert.Throws<ArgumentException>(envelope.Validate);
    }

    [Fact]
    public void Draft_ready_is_not_completion_and_attempts_receipts_and_literal_summary_never_regress()
    {
        var e = Envelope(true);
        e.ValidateStoredRun(e.Snapshot.Run with { Success = true, CompletedAt = DateTimeOffset.UtcNow });
        Assert.Throws<InvalidOperationException>(() => e.ValidateStoredRun(e.Snapshot.Run with { HeadSha = "new" }));
        Assert.True(e.SameSnapshot(e.Copy()));
        Assert.False(e.SameSnapshot(e with { Format = 2 }));
        var p = e.Progress with { SourceReviewPersisted = true, SummaryBody = "literal summary", SummaryAttempted = true,
            Deliveries = [new("reply", ReplyAttempted: true, StatusAttempted: true)] };
        e = e.Advance(0, p);
        Assert.False(e.IsComplete);
        Assert.Throws<InvalidOperationException>(() => e.Advance(0, p));
        Assert.Throws<InvalidOperationException>(() => e.Advance(1, p with { SourceReviewPersisted = false }));
        Assert.Throws<InvalidOperationException>(() => e.Advance(1, p with { SummaryBody = "different" }));
        Assert.Throws<InvalidOperationException>(() => e.Advance(1, p with { SummaryAttempted = false }));
        Assert.Throws<InvalidOperationException>(() => e.Advance(1, p with { Deliveries = [new("reply")] }));
        Assert.Throws<InvalidOperationException>(() => e.Advance(1, p with { Deliveries = [] }));
        p = p with { SummaryThreadId = 8, Deliveries = [new("reply", true, true, StatusAttempted: true, StatusSettled: true)], SourceCompleted = true };
        e = e.Advance(1, p);
        Assert.True(e.IsComplete);
        Assert.Throws<InvalidOperationException>(() => e.Advance(2, p with { SummaryThreadId = 9 }));
        Assert.Throws<InvalidOperationException>(() => e.Advance(2, p with { SourceCompleted = false }));
        Assert.Throws<InvalidOperationException>(() => e.Advance(2, p with { Deliveries = [p.Deliveries[0] with { StatusSuperseded = true }] }));
        Assert.Throws<InvalidOperationException>(() => e.Advance(2, p with { Deliveries = [p.Deliveries[0] with { ReplyDelivered = false }] }));
    }

    [Theory]
    [InlineData("request")]
    [InlineData("kind")]
    [InlineData("trigger")]
    [InlineData("thread")]
    [InlineData("command")]
    [InlineData("enqueued")]
    [InlineData("head")]
    [InlineData("bindings")]
    [InlineData("unknown-format")]
    public void Bootstrap_scope_is_explicit_and_never_guessed_from_legacy_or_future_formats(string corrupt)
    {
        var old = Envelope(true);
        var snapshot = old.Snapshot with { Findings = [], Request = new(RunKind.Review, "FixCommand", true, 42,
            old.Snapshot.Run.StartedAt, old.Snapshot.Run.HeadSha, [], []) };
        snapshot = corrupt switch
        {
            "request" => snapshot with { Request = null },
            "kind" => snapshot with { Request = snapshot.Request! with { Kind = RunKind.Resolve } },
            "trigger" => snapshot with { Request = snapshot.Request! with { Trigger = "unknown" } },
            "thread" => snapshot with { Request = snapshot.Request! with { FixThreadId = 0 } },
            "command" => snapshot with { Request = snapshot.Request! with { FixThreadId = null } },
            "enqueued" => snapshot with { Request = snapshot.Request! with { EnqueuedAt = default } },
            "head" => snapshot with { Request = snapshot.Request! with { RequestedHeadSha = "new" } },
            "bindings" => snapshot with { Findings = old.Snapshot.Findings },
            _ => snapshot,
        };
        if (corrupt == "unknown-format")
        {
            var envelope = SourcePublicationEnvelope.Bootstrap(snapshot) with { Format = 3 };
            Assert.Throws<ArgumentException>(envelope.Validate);
        }
        else Assert.Throws<ArgumentException>(() => SourcePublicationEnvelope.Bootstrap(snapshot));
        Assert.Throws<ArgumentException>(() => (old with { Snapshot = old.Snapshot with { Request = new(RunKind.Review, "Manual", false, null,
            old.Snapshot.Run.StartedAt, null, [], []) } }).Validate());
        Assert.Throws<ArgumentException>(() => old.Advance(0, old.Progress with { Allocations = [] }));
    }

    [Fact]
    public void Bootstrap_freezes_only_allocations_then_keeps_original_snapshot_and_detached_plan()
    {
        var old = Envelope(true);
        var e = SourcePublicationEnvelope.Bootstrap(old.Snapshot with { Findings = [],
            Request = new(RunKind.Review, "Manual", false, null, old.Snapshot.Run.StartedAt, null, [], []) });
        Assert.Equal(2, e.Format); Assert.False(e.PlanFrozen); Assert.Empty(e.FindingBindings);
        Assert.Throws<ArgumentException>(() => e.Advance(0, e.Progress with { SummaryBody = "too early" }));
        Assert.Throws<InvalidOperationException>(() => e.Advance(0, e.Progress with { Allocations = [], SourceReviewPersisted = true }));
        var command = new SourceCommandScope(new(42, new("a.cs", 1, 1), "bounded", "quote"),
            old.Snapshot.PullRequest.CreatorId.ToUpperInvariant(), old.Snapshot.Run.StartedAt);
        var scoped = SourcePublicationEnvelope.Bootstrap(e.Snapshot with { Request = e.Snapshot.Request! with { Commands = [command], ChangedFiles = ["a.cs"] } });
        Assert.Equal(command.AuthorId, scoped.Snapshot.Request!.Commands[0].AuthorId);
        var p = e.Progress with { Allocations = old.Snapshot.Findings };
        var frozen = e.Advance(0, p);
        Assert.True(frozen.PlanFrozen); Assert.True(e.SameSnapshot(frozen));
        Assert.Single(frozen.FindingBindings); Assert.Empty(frozen.Snapshot.Findings);
        p.Allocations![0] = p.Allocations[0] with { DecisionActor = "changed" };
        Assert.Equal("header-key", frozen.FindingBindings[0].DecisionActor);
        Assert.Throws<InvalidOperationException>(() => frozen.Advance(1, frozen.Progress with { Allocations = null }));
        var read = JsonSerializer.Deserialize<SourcePublicationEnvelope>(JsonSerializer.Serialize(frozen))!;
        read.Validate(); Assert.Equal(frozen.FindingBindings[0], read.FindingBindings[0]);
        // Captured approval remains audit history; the publisher must still read the latest decision.
        var rejected = FindingDecision.Record(e.RunId, frozen.FindingBindings[0].Intent.FindingId, e.Snapshot.Run.HeadSha,
            FindingDecisionState.Rejected, "no", "header-key", DateTimeOffset.UtcNow, 2);
        Assert.False(FindingEligibility.CanPublish(e.Snapshot.Run, rejected.FindingId, rejected));
        Assert.Throws<InvalidOperationException>(() => e.ValidateStoredRun(e.Snapshot.Run with
            { Findings = [e.Snapshot.Run.Findings[0] with { FindingJson = "malformed" }] }));
    }

    [Fact]
    public void Unstarted_superseded_source_can_settle_but_an_unobserved_summary_attempt_cannot()
    {
        var e = Envelope();
        var p = e.Progress with { SourceReviewPersisted = true, SourceSuperseded = true,
            Deliveries = [new("reply", ReplySuperseded: true, StatusSettled: true, StatusSuperseded: true)] };
        e = e.Advance(0, p);
        Assert.False(e.IsComplete);
        Assert.Throws<InvalidOperationException>(() => e.Advance(1, p with { SourceSuperseded = false }));
        Assert.True(e.Advance(1, p with { SourceCompleted = true }).IsComplete);
        e = e.Advance(1, p with { SummaryBody = "literal", SummaryAttempted = true });
        Assert.Throws<ArgumentException>(() => e.Advance(2, e.Progress with { SourceCompleted = true }));
        var draft = Envelope().Snapshot;
        var ready = SourcePublicationEnvelope.Create(draft with { Run = draft.Run with { Pipeline = nameof(RunKind.ReviewDraft) }, Writes = [] });
        Assert.True(ready.Advance(0, ready.Progress with { SourceReviewPersisted = true, SourceCompleted = true }).IsComplete);
    }
}
