using System.Collections.Immutable;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class FixContinuationTests
{
    private static FixContinuationSelection Selection() => new(Guid.NewGuid(), "head",
        new(AutoFixPublishMode.CommitOnHead, AutoFixCommitGranularity.Single, "bot", "bot@example.com", 8),
        [new("key", FixOrigin.Deterministic, new("a.cs", 1, 2, "replacement", "why"), null, null)]);

    [Fact]
    public void Budget_deferral_is_only_a_reversible_commit_capacity_decision_not_acceptance()
    {
        var checkpoint = FixContinuation.Create(Selection());
        var deferred = new FixContinuationProgress(FixContinuationStatus.BudgetDeferred, 42, null, null, "fix budget exhausted");
        foreach (var malformed in new[] { deferred with { ThreadId = null }, deferred with { Outcome = null },
            deferred with { Publication = new("body", new("a.cs", 1, 2), "key") }, deferred with { CommitSha = "sha" } })
            Assert.Throws<ArgumentException>(() => checkpoint.Advance(0, "key", malformed));
        foreach (var malformed in new[] { deferred with { Rejection = new("head", "other", "rejected") },
            deferred with { NotAttempted = new("no push") } })
            Assert.Throws<InvalidOperationException>(() => checkpoint.Advance(0, "key", malformed));
        var suggestion = FixContinuation.Create(Selection() with
        { Policy = Selection().Policy with { PublishMode = AutoFixPublishMode.Suggestion } });
        Assert.Throws<InvalidOperationException>(() => suggestion.Advance(0, "key", deferred));
        checkpoint = checkpoint.Advance(0, "key", deferred);
        Assert.False(checkpoint.IsComplete);
        Assert.False(checkpoint.Progress[0].IsTerminal);
        Assert.Throws<InvalidOperationException>(() => checkpoint.Advance(1, "key", deferred with
        { Status = FixContinuationStatus.Skipped, Outcome = "declined" }));
        Assert.Throws<InvalidOperationException>(() => checkpoint.Advance(1, "key", deferred with
        { Status = FixContinuationStatus.Selected }));
        foreach (var status in new[] { FixContinuationStatus.PublicationReady, FixContinuationStatus.CommitPreparing,
            FixContinuationStatus.PushPending, FixContinuationStatus.Pushed, FixContinuationStatus.PushRejected, FixContinuationStatus.Completed })
            Assert.Throws<InvalidOperationException>(() => checkpoint.Advance(1, "key", deferred with { Status = status }));
        Assert.Throws<InvalidOperationException>(() => checkpoint.Advance(1, "key", deferred with { Status = FixContinuationStatus.Skipped }));
        checkpoint = checkpoint.Advance(1, "key", deferred with { Status = FixContinuationStatus.Selected, Outcome = null });
        checkpoint = checkpoint.Advance(2, "key", deferred);
        checkpoint = checkpoint.Advance(3, "key", deferred);
        checkpoint = checkpoint.Advance(4, "key", deferred with
        { Status = FixContinuationStatus.PushNotAttempted, Outcome = null, NotAttempted = new("interrupted before push") });
        Assert.False(checkpoint.IsComplete);
        Assert.Null(checkpoint.Progress[0].Publication);
        checkpoint.Validate();
    }

    [Fact]
    public void Commit_progress_is_monotonic_and_keeps_intents_and_bindings()
    {
        var checkpoint = FixContinuation.Create(Selection());
        var intent = new FixPublicationIntent("reply", new("a.cs", 1, 2), "key");
        var progress = new FixContinuationProgress(FixContinuationStatus.PublicationReady, null, intent, null, null);
        checkpoint = checkpoint.Advance(0, "key", progress);
        checkpoint = checkpoint.Advance(1, "key", progress with { Status = FixContinuationStatus.PushPending, CommitSha = "commit" });
        var pushed = checkpoint.Progress[0] with { Status = FixContinuationStatus.Pushed, ThreadId = 12 };
        checkpoint = checkpoint.Advance(2, "key", pushed);
        Assert.Throws<InvalidOperationException>(() => checkpoint.Advance(3, "key", pushed with { CommitSha = "other" }));
        checkpoint = checkpoint.Advance(3, "key", pushed with { Status = FixContinuationStatus.Completed, Outcome = "committed" });
        Assert.True(checkpoint.IsComplete);
        checkpoint.Validate();
    }

    [Theory]
    [InlineData(FixContinuationStatus.PublicationReady, FixContinuationStatus.Failed)]
    [InlineData(FixContinuationStatus.PublicationReady, FixContinuationStatus.Skipped)]
    [InlineData(FixContinuationStatus.PublicationReady, FixContinuationStatus.Completed)]
    [InlineData(FixContinuationStatus.PushPending, FixContinuationStatus.Failed)]
    [InlineData(FixContinuationStatus.PushPending, FixContinuationStatus.Skipped)]
    [InlineData(FixContinuationStatus.PushPending, FixContinuationStatus.Completed)]
    [InlineData(FixContinuationStatus.Pushed, FixContinuationStatus.Failed)]
    [InlineData(FixContinuationStatus.Pushed, FixContinuationStatus.Skipped)]
    public void Unreconciled_external_work_cannot_be_discarded(FixContinuationStatus status, FixContinuationStatus terminal)
    {
        var checkpoint = FixContinuation.Create(Selection());
        var progress = new FixContinuationProgress(FixContinuationStatus.PublicationReady, 42,
            new("reply", new("a.cs", 1, 2), "key"), null, null);
        checkpoint = checkpoint.Advance(0, "key", progress);
        if (status is FixContinuationStatus.PushPending or FixContinuationStatus.Pushed)
            checkpoint = checkpoint.Advance(checkpoint.Revision, "key",
                checkpoint.Progress[0] with { Status = FixContinuationStatus.PushPending, CommitSha = "commit" });
        if (status == FixContinuationStatus.Pushed)
            checkpoint = checkpoint.Advance(checkpoint.Revision, "key",
                checkpoint.Progress[0] with { Status = FixContinuationStatus.Pushed });

        Assert.Throws<InvalidOperationException>(() => checkpoint.Advance(checkpoint.Revision, "key",
            checkpoint.Progress[0] with { Status = terminal, Outcome = "transport or reply error" }));
        Assert.False(checkpoint.IsComplete);
    }

    [Fact]
    public void Confirmed_head_rejection_preserves_evidence_until_failure_reply_completes()
    {
        var checkpoint = FixContinuation.Create(Selection());
        var ready = new FixContinuationProgress(FixContinuationStatus.PublicationReady, 42,
            new("fix committed", new("a.cs", 1, 2), "key"), null, null);
        checkpoint = checkpoint.Advance(0, "key", ready);
        checkpoint = checkpoint.Advance(1, "key", ready with { Status = FixContinuationStatus.PushPending, CommitSha = "commit" });
        var rejected = checkpoint.Progress[0] with
        {
            Status = FixContinuationStatus.PushRejected,
            Rejection = new FixPushRejection("head", "new-head", "push could not be applied"),
        };
        Assert.Throws<ArgumentException>(() => checkpoint.Advance(2, "key", rejected with { Rejection = null }));
        Assert.Throws<ArgumentException>(() => checkpoint.Advance(2, "key", rejected with { Rejection = new("wrong-pin", "new-head", "rejected") }));
        Assert.Throws<ArgumentException>(() => checkpoint.Advance(2, "key", rejected with { Rejection = new("head", "HEAD", "rejected") }));
        Assert.Throws<ArgumentException>(() => checkpoint.Advance(2, "key", rejected with { Rejection = new("head", "new-head", "") }));
        checkpoint = checkpoint.Advance(2, "key", rejected);
        Assert.False(checkpoint.IsComplete);
        Assert.Throws<InvalidOperationException>(() => checkpoint.Advance(3, "key", rejected with { Rejection = null }));
        Assert.Throws<InvalidOperationException>(() => checkpoint.Advance(3, "key", rejected with { Rejection = new("head", "different", "rejected") }));
        Assert.Throws<InvalidOperationException>(() => checkpoint.Advance(3, "key", rejected with { Status = FixContinuationStatus.Pushed }));
        checkpoint = checkpoint.Advance(3, "key", rejected with { Status = FixContinuationStatus.Completed, Outcome = "rejection reply confirmed" });
        Assert.True(checkpoint.IsComplete);
        Assert.Equal("commit", checkpoint.Progress[0].CommitSha);
        Assert.Equal(new FixPushRejection("head", "new-head", "push could not be applied"), checkpoint.Progress[0].Rejection);
        checkpoint.Validate();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void No_attempt_evidence_is_nonterminal_immutable_and_cannot_reclassify_pending_push(bool ready)
    {
        var checkpoint = FixContinuation.Create(Selection());
        if (ready)
            checkpoint = checkpoint.Advance(0, "key", new(FixContinuationStatus.PublicationReady, 42,
                new("immutable success intent", new("a.cs", 1, 2), "key"), "local", null));
        var previous = checkpoint.Progress[0] with { ThreadId = 42 };
        var abandoned = previous with { Status = FixContinuationStatus.PushNotAttempted, NotAttempted = new("push not attempted") };
        Assert.Throws<ArgumentException>(() => checkpoint.Advance(checkpoint.Revision, "key", abandoned with { NotAttempted = null }));
        Assert.Throws<ArgumentException>(() => checkpoint.Advance(checkpoint.Revision, "key", abandoned with { NotAttempted = new("") }));
        checkpoint = checkpoint.Advance(checkpoint.Revision, "key", abandoned);
        Assert.False(checkpoint.IsComplete);
        Assert.Throws<InvalidOperationException>(() => checkpoint.Advance(checkpoint.Revision, "key", abandoned with { NotAttempted = null }));
        Assert.Throws<InvalidOperationException>(() => checkpoint.Advance(checkpoint.Revision, "key", abandoned with { NotAttempted = new("different") }));
        Assert.Throws<InvalidOperationException>(() => checkpoint.Advance(checkpoint.Revision, "key", abandoned with { Status = FixContinuationStatus.Failed, Outcome = "drop" }));
        checkpoint = checkpoint.Advance(checkpoint.Revision, "key", abandoned with { Status = FixContinuationStatus.Completed, Outcome = "failure reply confirmed" });
        Assert.True(checkpoint.IsComplete);
        Assert.Equal(previous.CommitSha, checkpoint.Progress[0].CommitSha);
        Assert.Equal(previous.Publication, checkpoint.Progress[0].Publication);

        var pending = FixContinuation.Create(Selection());
        pending = pending.Advance(0, "key", new(FixContinuationStatus.PublicationReady, 42,
            new("intent", new("a.cs", 1, 2), "key"), "local", null));
        pending = pending.Advance(1, "key", pending.Progress[0] with { Status = FixContinuationStatus.PushPending });
        Assert.Throws<InvalidOperationException>(() => pending.Advance(2, "key", pending.Progress[0] with
            { Status = FixContinuationStatus.PushNotAttempted, NotAttempted = new("not safe") }));
    }

    [Fact]
    public void Preparing_phase_is_append_only_nonterminal_and_commit_only()
    {
        Assert.Equal(0, (int)FixContinuationStatus.Selected);
        Assert.Equal(1, (int)FixContinuationStatus.PublicationReady);
        Assert.Equal(8, (int)FixContinuationStatus.PushNotAttempted);
        Assert.Equal(9, (int)FixContinuationStatus.CommitPreparing);
        var checkpoint = FixContinuation.Create(Selection());
        var preparing = checkpoint.Progress[0] with { Status = FixContinuationStatus.CommitPreparing, ThreadId = 42 };
        Assert.Throws<ArgumentException>(() => checkpoint.Advance(0, "key", preparing with { ThreadId = null }));
        Assert.Throws<ArgumentException>(() => checkpoint.Advance(0, "key", preparing with { CommitSha = "local" }));
        Assert.Throws<ArgumentException>(() => checkpoint.Advance(0, "key", preparing with { Outcome = "started" }));
        checkpoint = checkpoint.Advance(0, "key", preparing);
        Assert.False(checkpoint.IsComplete);
        foreach (var status in new[] { FixContinuationStatus.Selected, FixContinuationStatus.Completed,
            FixContinuationStatus.Skipped, FixContinuationStatus.Failed, FixContinuationStatus.PushPending,
            FixContinuationStatus.Pushed, FixContinuationStatus.PushRejected })
            Assert.Throws<InvalidOperationException>(() => checkpoint.Advance(1, "key", preparing with { Status = status }));
        var copy = System.Text.Json.JsonSerializer.Deserialize<FixContinuation>(System.Text.Json.JsonSerializer.Serialize(checkpoint))!;
        copy.Validate();
        Assert.Equal(preparing, copy.Progress[0]);
        var suggestion = FixContinuation.Create(Selection() with { Policy = Selection().Policy with { PublishMode = AutoFixPublishMode.Suggestion } });
        Assert.Throws<InvalidOperationException>(() => suggestion.Advance(0, "key", preparing));
        var ready = preparing with { Status = FixContinuationStatus.PublicationReady, CommitSha = "local",
            Publication = new("body", new("a.cs", 1, 2), "key") };
        checkpoint = checkpoint.Advance(1, "key", ready);
        Assert.Equal("local", checkpoint.Progress[0].CommitSha);
        Assert.Throws<InvalidOperationException>(() => checkpoint.Advance(2, "key", preparing));
    }

    [Fact]
    public void Malformed_selection_is_rejected()
    {
        var selection = Selection(); var item = selection.Items[0]; var policy = selection.Policy;
        foreach (var invalid in new[] {
            selection with { Policy = null! }, selection with { Items = [null!] },
            selection with { Items = [item with { Key = "" }] },
            selection with { Policy = policy with { CommitGranularity = (AutoFixCommitGranularity)99 } },
            selection with { Policy = policy with { FixPassMaxIterations = 1 } },
            selection with { Policy = policy with { FixPassMaxIterations = 31 } },
            selection with { Policy = policy with { CommitAuthorEmail = "" } },
            selection with { Policy = policy with { CommitAuthorName = "" } },
            selection with { Items = [item with { Origin = (FixOrigin)99 }] },
            selection with { Items = [item with { SourceCommentAt = DateTimeOffset.UtcNow }] },
            selection with { Items = [item with { Command = new(1, new("a.cs", 1, 1), null, "quote") }] },
            selection with { Items = [item with { Proposal = item.Proposal! with { FilePath = "" } }] },
            selection with { Items = [item with { Proposal = item.Proposal! with { StartLine = 0 } }] },
            selection with { Items = [item with { Proposal = item.Proposal! with { EndLine = 0 } }] },
            selection with { Items = [item with { Proposal = item.Proposal! with { Replacement = null! } }] },
            selection with { Items = [item with { Proposal = item.Proposal! with { Rationale = null! } }] },
            selection with { Items = [item with { Proposal = item.Proposal! with { Origin = FixOrigin.LlmCommanded } }] },
            selection with { Items = [item with { Proposal = item.Proposal! with { SourceThreadId = 1 } }] },
            selection with { Items = [item, item] },
            selection with { Policy = policy with { MaxAppliedFixes = 0 } },
            selection with { Policy = policy with { MaxAppliedFixes = 51 } }
        }) Assert.Throws<ArgumentException>(() => FixContinuation.Create(invalid));
    }

    [Fact]
    public void Exact_command_scope_and_budgets_are_validated_without_expanding_writable_file()
    {
        var selection = Selection();
        var command = new FixCommand(23, new("b.cs", 4, 6), null, "quote");
        var item = new SelectedFixWork("thread-23", FixOrigin.LlmCommanded, null, command, DateTimeOffset.UtcNow);
        selection = selection with { Items = [item] };
        var checkpoint = FixContinuation.Create(selection);
        foreach (var bad in new[] { command with { ThreadId = 0 }, command with { Anchor = null! },
            command with { Anchor = command.Anchor with { FilePath = "" } },
            command with { Anchor = command.Anchor with { StartLine = 0 } },
            command with { Anchor = command.Anchor with { EndLine = 1 } },
            command with { Instruction = new string('x', ResolveCommandDetector.MaxFixInstructionChars + 1) },
            command with { QuotedComment = null! },
            command with { QuotedComment = new string('x', ResolveCommandDetector.MaxFixQuotedCommentChars + 2) } })
            Assert.Throws<ArgumentException>(() => FixContinuation.Create(selection with { Items = [item with { Command = bad }] }));
        Assert.Throws<ArgumentException>(() => FixContinuation.Create(selection with { Items = [item with { Proposal = new("b.cs", 1, 1, "", "") }] }));
        var ready = new FixContinuationProgress(FixContinuationStatus.PublicationReady, 22, new("body", command.Anchor, "thread-23"), null, null);
        Assert.Throws<ArgumentException>(() => checkpoint.Advance(0, "thread-23", ready));
        Assert.Throws<ArgumentException>(() => checkpoint.Advance(0, "thread-23", ready with { ThreadId = 23, Publication = ready.Publication! with { Anchor = new("other.cs", 1, 1) } }));
        checkpoint = checkpoint.Advance(0, "thread-23", ready with { ThreadId = 23 });
        Assert.Equal(23, checkpoint.Progress[0].ThreadId);
    }

    [Fact]
    public void Candidate_count_is_independent_of_budget_but_durable_acceptance_cannot_exceed_it()
    {
        var selection = Selection();
        selection = selection with { Policy = selection.Policy with { MaxAppliedFixes = 1 },
            Items = Enumerable.Range(0, 51).Select(i => selection.Items[0] with { Key = i.ToString() }).ToImmutableArray() };
        var checkpoint = FixContinuation.Create(selection);
        var ready = new FixContinuationProgress(FixContinuationStatus.PublicationReady, 42,
            new("body", new("a.cs", 1, 2), "0"), "commit", null);
        checkpoint = checkpoint.Advance(0, "0", ready);
        Assert.Throws<ArgumentException>(() => checkpoint.Advance(1, "1", ready with
        { Publication = ready.Publication! with { TargetKey = "1" } }));
    }

    [Fact]
    public void Malformed_progress_and_loaded_state_are_rejected()
    {
        var checkpoint = FixContinuation.Create(Selection());
        var intent = new FixPublicationIntent("body", new("a.cs", 1, 2), "key");
        var ready = new FixContinuationProgress(FixContinuationStatus.PublicationReady, null, intent, null, null);
        foreach (var bad in new[] { ready with { Status = (FixContinuationStatus)99 }, ready with { ThreadId = 0 },
            ready with { Publication = null }, ready with { Publication = intent with { Body = "" } },
            ready with { Publication = intent with { TargetKey = "wrong" } },
            ready with { Publication = intent with { Anchor = null! } },
            ready with { Publication = intent with { Anchor = new("a.cs", 0, 1) } },
            ready with { Status = FixContinuationStatus.PushPending },
            ready with { Status = FixContinuationStatus.Completed },
            ready with { Status = FixContinuationStatus.Skipped },
            ready with { Status = FixContinuationStatus.Failed } })
            Assert.Throws<ArgumentException>(() => (checkpoint with { Progress = [bad] }).Validate());
        Assert.Throws<ArgumentException>(() => checkpoint.Advance(0, "key", null!));
        Assert.Throws<ArgumentException>(() => (checkpoint with { Revision = -1 }).Validate());
        Assert.Throws<ArgumentException>(() => (checkpoint with { Progress = [] }).Validate());
        Assert.Throws<ArgumentException>(() => (checkpoint with { Progress = default }).Validate());
        Assert.Throws<ArgumentException>(() => (checkpoint with { Progress = [null!] }).Validate());
        Assert.Throws<InvalidOperationException>(() => checkpoint.Advance(-1, "key", ready));
        var suggestion = checkpoint with { Selection = checkpoint.Selection with { Policy = checkpoint.Selection.Policy with { PublishMode = AutoFixPublishMode.Suggestion } } };
        Assert.Throws<ArgumentException>(() => (suggestion with { Progress = [ready with { Status = FixContinuationStatus.Pushed, CommitSha = "sha" }] }).Validate());
    }
}
