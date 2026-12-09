using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ReviewForge.Core.Domain;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed partial class FixCheckpointBoundaryTests
{
    // JSON exercises the persisted contract too, including a legacy reader ignoring a new field.
    private static FixContinuationPolicy BudgetPolicy(AutoFixPublishMode mode, int budget) =>
        JsonSerializer.Deserialize<FixContinuationPolicy>($$"""
        {"PublishMode":{{(int)mode}},"CommitGranularity":0,"CommitAuthorName":"Bot",
         "CommitAuthorEmail":"bot@example.com","FixPassMaxIterations":2,"MaxAppliedFixes":{{budget}}}
        """)!;

    private async Task BudgetSelection(AutoFixPublishMode mode, int count = 2, bool deterministicFirst = false)
    {
        var items = Enumerable.Range(1, count).Select(i => new SelectedFixWork($"command:{i}", FixOrigin.LlmCommanded,
            null, new(i, new("A.cs", i, i), "fix", "quote"), DateTimeOffset.UtcNow.AddTicks(i))).ToImmutableArray();
        if (deterministicFirst)
            items = items.SetItem(0, new("first", FixOrigin.Deterministic, new("A.cs", 1, 1, "fixed", "safe"), null, null));
        File.WriteAllText(Path.Combine(_Root, "A.cs"), string.Join('\n', Enumerable.Repeat("old", count)));
        _Source.Threads = items.Select((item, i) => new ReviewThread(i + 1, item.Key, ReviewThreadStatus.Active,
            [new(_Source.User.Id, "bot", true, "finding", DateTimeOffset.UtcNow)], new("A.cs", i + 1, i + 1))).ToList();
        await _Store.CreateFixContinuationAsync(new(_Run, "head-sha", BudgetPolicy(mode, 1), items) { Pr = _Pr }, TestContext.Current.CancellationToken);
        for (var i = 0; i < items.Length; i++)
            await Boundary().BindTargetAsync(_Pr, _Run, items[i].Key, i + 1, () => true, TestContext.Current.CancellationToken);
    }

    private static ChatResponse BudgetEdit(int line) => ReviewForge.Testing.ScriptedChatClient.FunctionCalls(("EditFile",
        new Dictionary<string, object?> { ["path"] = "A.cs", ["edits"] = new[] { new ReviewForge.Core.Editing.LineEdit(null, null, line, line, "changed") } }));

    [Theory]
    [InlineData(AutoFixPublishMode.Suggestion, 1)]
    [InlineData(AutoFixPublishMode.CommitOnHead, 1)]
    [InlineData(AutoFixPublishMode.Suggestion, 50)]
    [InlineData(AutoFixPublishMode.CommitOnHead, 50)]
    public async Task Budget_declines_do_not_drop_later_frozen_candidates(AutoFixPublishMode mode, int declines)
    {
        await BudgetSelection(mode, declines + 1);
        _Chat.Reset([.. Enumerable.Range(0, declines).Select(_ => Done()), BudgetEdit(declines + 1), Done()]);
        var fix = Assert.Single(await Prepare());
        Assert.Equal($"command:{declines + 1}", fix.Key);
        var saved = (await Read())!;
        Assert.All(saved.Progress.Take(declines), p => Assert.Equal("declined or incomplete", p.Outcome));
        Assert.Equal(declines + 2, _Chat.Calls);
        if (mode == AutoFixPublishMode.CommitOnHead) fix.Editor.RevertFile("A.cs");
    }

    [Theory]
    [InlineData(AutoFixPublishMode.Suggestion)]
    [InlineData(AutoFixPublishMode.CommitOnHead)]
    public async Task Budget_partial_suggestions_spend_budget_but_incomplete_commits_do_not(AutoFixPublishMode mode)
    {
        await BudgetSelection(mode);
        _Chat.Reset(BudgetEdit(1), new ChatResponse(new ChatMessage(ChatRole.Assistant, "no task_done")), BudgetEdit(2), Done());
        var fix = Assert.Single(await Prepare());
        Assert.Equal(mode == AutoFixPublishMode.Suggestion ? "command:1" : "command:2", fix.Key);
        Assert.Equal(mode == AutoFixPublishMode.Suggestion ? 2 : 4, _Chat.Calls);
        Assert.Equal(mode == AutoFixPublishMode.Suggestion ? "fix budget exhausted" : "incomplete",
            (await Read())!.Progress[mode == AutoFixPublishMode.Suggestion ? 1 : 0].Outcome);
        if (mode == AutoFixPublishMode.CommitOnHead) fix.Editor.RevertFile("A.cs");
    }

    [Theory]
    [InlineData(AutoFixPublishMode.Suggestion, false)]
    [InlineData(AutoFixPublishMode.CommitOnHead, false)]
    [InlineData(AutoFixPublishMode.Suggestion, true)]
    [InlineData(AutoFixPublishMode.CommitOnHead, true)]
    public async Task Budget_acceptance_stops_agents_and_preserves_exact_exhausted_identity(AutoFixPublishMode mode, bool deterministic)
    {
        await BudgetSelection(mode, deterministicFirst: deterministic);
        _Chat.Reset(BudgetEdit(1), Done(), BudgetEdit(2), Done());
        var before = (await Read())!.Selection;
        var fix = Assert.Single(await Prepare());
        Assert.Equal(deterministic ? "first" : "command:1", fix.Key);
        Assert.Equal(deterministic ? 0 : 2, _Chat.Calls);
        var saved = (await Read())!;
        Assert.Equal("fix budget exhausted", saved.Progress[1].Outcome);
        Assert.Equal(mode == AutoFixPublishMode.CommitOnHead ? FixContinuationStatus.BudgetDeferred : FixContinuationStatus.Skipped,
            saved.Progress[1].Status);
        Assert.Equal(2, saved.Progress[1].ThreadId);
        Assert.Equal(before.Items[1], saved.Selection.Items[1]);
        if (mode == AutoFixPublishMode.CommitOnHead)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => Prepare());
            fix.Editor.RevertFile("A.cs");
        }
        else Assert.Empty(await Prepare());
    }

    [Theory]
    [InlineData(AutoFixPublishMode.Suggestion)]
    [InlineData(AutoFixPublishMode.CommitOnHead)]
    public async Task Budget_deterministic_first_is_stable_even_when_commands_precede_proposals(AutoFixPublishMode mode)
    {
        var at = DateTimeOffset.UtcNow;
        var command = new SelectedFixWork("command", FixOrigin.LlmCommanded, null, new(42, new("A.cs", 1, 1), "fix", "quote"), at);
        var proposal = new SelectedFixWork("proposal", FixOrigin.Deterministic, new("B.cs", 1, 1, "fixed", "safe"), null, null);
        _Source.Threads[1] = new(1, "proposal", ReviewThreadStatus.Active,
            [new(_Source.User.Id, "bot", true, "finding", at)], new("B.cs", 1, 1));
        await _Store.CreateFixContinuationAsync(new(_Run, "head-sha", BudgetPolicy(mode, 1), [command, proposal]) { Pr = _Pr }, TestContext.Current.CancellationToken);
        await Boundary().BindTargetAsync(_Pr, _Run, "command", 42, () => true, TestContext.Current.CancellationToken);
        await Boundary().BindTargetAsync(_Pr, _Run, "proposal", 1, () => true, TestContext.Current.CancellationToken);
        var fix = Assert.Single(await Prepare());
        Assert.Equal("proposal", fix.Key);
        Assert.Equal(0, _Chat.Calls);
        Assert.Equal("fix budget exhausted", (await Read())!.Progress[0].Outcome);
        if (mode == AutoFixPublishMode.CommitOnHead) fix.Editor.RevertFile("B.cs");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Budget_saved_suggestion_intents_and_completed_outcomes_prevent_refill(bool completed)
    {
        await BudgetSelection(AutoFixPublishMode.Suggestion);
        var saved = (await Read())!;
        saved = await _Store.AdvanceFixContinuationAsync(_Run, saved.Revision, "command:1", saved.Progress[0] with
        { Status = FixContinuationStatus.PublicationReady, Publication = new("saved", new("A.cs", 1, 1), "command:1") }, TestContext.Current.CancellationToken);
        if (completed)
            await _Store.AdvanceFixContinuationAsync(_Run, saved.Revision, "command:1", saved.Progress[0] with
            { Status = FixContinuationStatus.Completed, Outcome = "published" }, TestContext.Current.CancellationToken);
        Assert.Empty(await Prepare());
        Assert.Equal(0, _Chat.Calls);
        Assert.Equal("fix budget exhausted", (await Read())!.Progress[1].Outcome);
        Assert.Equal("old\nold", File.ReadAllText(Path.Combine(_Root, "A.cs")));
    }

    [Theory]
    [InlineData(FixContinuationStatus.Skipped)]
    [InlineData(FixContinuationStatus.Failed)]
    public async Task Budget_saved_declined_or_failed_work_does_not_spend_budget(FixContinuationStatus status)
    {
        await BudgetSelection(AutoFixPublishMode.Suggestion);
        var saved = (await Read())!;
        await _Store.AdvanceFixContinuationAsync(_Run, saved.Revision, "command:1", saved.Progress[0] with
        { Status = status, Outcome = "declined or incomplete" }, TestContext.Current.CancellationToken);
        _Chat.Reset(BudgetEdit(2), Done());
        Assert.Equal("command:2", Assert.Single(await Prepare()).Key);
        Assert.Equal(2, _Chat.Calls);
    }

    [Theory]
    [InlineData(FixContinuationStatus.PublicationReady)]
    [InlineData(FixContinuationStatus.PushPending)]
    public async Task Budget_commit_durable_phases_are_recovery_only(FixContinuationStatus status)
    {
        await BudgetSelection(AutoFixPublishMode.CommitOnHead);
        var saved = (await Read())!;
        saved = await _Store.AdvanceFixContinuationAsync(_Run, saved.Revision, "command:1", saved.Progress[0] with
        { Status = FixContinuationStatus.PublicationReady, CommitSha = "local", Publication = new("saved", new("A.cs", 1, 1), "command:1") }, TestContext.Current.CancellationToken);
        if (status == FixContinuationStatus.PushPending)
            await _Store.AdvanceFixContinuationAsync(_Run, saved.Revision, "command:1", saved.Progress[0] with
            { Status = status }, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Prepare());
        Assert.Equal(0, _Chat.Calls);
    }

    [Fact]
    public async Task Budget_receipt_failure_rolls_back_without_fencing_a_clean_retry()
    {
        // Windows sharing can block fingerprint reads while permitting atomic rollback replacement.
        if (!OperatingSystem.IsWindows()) return;
        await Select(deterministic: true, mode: AutoFixPublishMode.CommitOnHead);
        var path = Path.Combine(_Root, "A.cs");
        var original = File.ReadAllBytes(path);
        FileStream? blocked = null;
        _Git.BeforeLocalHead = () =>
        {
            if (blocked is null && File.ReadAllText(path).StartsWith("changed", StringComparison.Ordinal))
                blocked = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Write | FileShare.Delete);
        };
        void ReleaseForRollback(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs args)
        {
            if (blocked is not null && args.Exception is IOException
                && args.Exception.Message.Contains(path, StringComparison.OrdinalIgnoreCase))
                blocked.Dispose();
        }
        AppDomain.CurrentDomain.FirstChanceException += ReleaseForRollback;
        try { await Assert.ThrowsAnyAsync<IOException>(() => Prepare()); }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= ReleaseForRollback;
            _Git.BeforeLocalHead = null;
            blocked?.Dispose();
        }
        Assert.Equal(original, File.ReadAllBytes(path));

        var retry = Assert.Single(await Prepare());
        retry.Editor.RevertFile("A.cs");
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Budget_restart_reconsiders_later_candidate_when_prior_acceptance_is_lost(bool rollback)
    {
        await BudgetSelection(AutoFixPublishMode.CommitOnHead);
        _Chat.Reset(BudgetEdit(1), Done());
        if (rollback)
        {
            _Store.AfterFixContinuationAdvance = checkpoint =>
            {
                if (checkpoint.Progress[1].Outcome == "fix budget exhausted") throw new IOException("saved but disconnected");
            };
            await Assert.ThrowsAsync<IOException>(() => Prepare());
            _Store.AfterFixContinuationAdvance = null;
            Assert.Equal("old\nold", File.ReadAllText(Path.Combine(_Root, "A.cs")));
        }
        else Assert.Single(await Prepare());
        // A process restart discards private bytes and the live checkout fence, not the checkpoint.
        File.WriteAllText(Path.Combine(_Root, "A.cs"), "old\nold");
        using var fresh = new ReviewForge.Core.Workspaces.RepoCheckout(_Root, new Lease(), _Run, "repo");
        await Boundary().RecoverCommitsAsync(_Pr, _Run, fresh, () => true, TestContext.Current.CancellationToken);
        _Chat.Reset(Done(), BudgetEdit(2), Done());
        var retry = await Prepare(fresh);
        Assert.Equal("command:2", Assert.Single(retry).Key);
        await Boundary().CommitAsync(_Pr, _Run, fresh, retry, () => true, TestContext.Current.CancellationToken);
        Assert.Single(_Git.Pushes);
        Assert.True((await Read())!.IsComplete);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("preparing")]
    [InlineData("ready")]
    [InlineData("deferred-first")]
    [InlineData("deferred-middle")]
    [InlineData("deferred-last")]
    [InlineData("canonical")]
    [InlineData("canonical-saved")]
    public async Task Budget_commit_deferrals_finish_or_abandon_without_repreparing(string failure)
    {
        await BudgetSelection(AutoFixPublishMode.CommitOnHead, 4);
        _Chat.Reset(BudgetEdit(1), Done());
        var prepared = await Prepare();
        var writes = 0;
        _Store.AfterFixContinuationAdvance = checkpoint =>
        {
            if ((failure == "preparing" && checkpoint.Progress[0].Status == FixContinuationStatus.CommitPreparing)
                || (failure == "ready" && checkpoint.Progress[0].Status == FixContinuationStatus.PublicationReady))
                throw new IOException("phase response lost");
            if (checkpoint.Progress.Count(p => p.Status == FixContinuationStatus.Skipped) > writes)
            {
                writes++;
                if (failure == "deferred-first" && writes == 1 || failure == "deferred-middle" && writes == 2
                    || failure == "deferred-last" && writes == 3) throw new IOException("deferral response lost");
            }
        };
        _Store.ThrowOnPushedFixSave = failure == "canonical";
        _Store.AfterSavePushedIntent = failure == "canonical-saved" ? () => throw new IOException("canonical response lost") : null;
        if (failure == "success")
            await Boundary().CommitAsync(_Pr, _Run, _Checkout, prepared, () => true, TestContext.Current.CancellationToken);
        else
            await Assert.ThrowsAnyAsync<Exception>(() => Boundary().CommitAsync(_Pr, _Run, _Checkout, prepared, () => true, TestContext.Current.CancellationToken));
        _Store.AfterFixContinuationAdvance = null;
        _Store.ThrowOnPushedFixSave = false;
        _Store.AfterSavePushedIntent = null;
        using var fresh = new ReviewForge.Core.Workspaces.RepoCheckout(_Root, new Lease(), _Run, "repo");
        await Boundary().RecoverCommitsAsync(_Pr, _Run, fresh, () => true, TestContext.Current.CancellationToken);
        if (failure == "canonical-saved")
        {
            Assert.False((await Read())!.IsComplete);
            Assert.Empty(_Git.Pushes);
            // Positive ancestry is the only authority for completing an ambiguous canonical batch.
            _Git.RemoteTip = _Git.LocalHeadSha;
            await Boundary().RecoverCommitsAsync(_Pr, _Run, fresh, () => true, TestContext.Current.CancellationToken);
        }
        Assert.True((await Read())!.IsComplete);
        Assert.DoesNotContain((await Read())!.Progress, p => p.Status == FixContinuationStatus.BudgetDeferred);
        Assert.Equal(2, _Chat.Calls);
        Assert.Equal(failure == "success" ? 1 : 0, _Git.Pushes.Count);
        Assert.All((await Read())!.Progress.Skip(1), p => Assert.Equal(
            failure == "preparing" ? FixContinuationStatus.Completed : FixContinuationStatus.Skipped, p.Status));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Budget_partial_commit_group_and_interrupted_no_attempt_recovery_drain_deferrals(int crashAt)
    {
        var first = new SelectedFixWork("first", FixOrigin.Deterministic, new("A.cs", 1, 1, "fixed", "safe"), null, null);
        var second = new SelectedFixWork("second", FixOrigin.Deterministic, new("B.cs", 1, 1, "fixed", "safe"), null, null);
        var deferred = new SelectedFixWork("command:3", FixOrigin.LlmCommanded, null,
            new(3, new("A.cs", 3, 3), "only this", "quote"), DateTimeOffset.UtcNow);
        _Source.Threads = [new(1, "first", ReviewThreadStatus.Active,
            [new(_Source.User.Id, "bot", true, "finding", DateTimeOffset.UtcNow)], new("A.cs", 1, 1)),
            new(2, "second", ReviewThreadStatus.Active,
                [new(_Source.User.Id, "bot", true, "finding", DateTimeOffset.UtcNow)], new("B.cs", 1, 1)),
            new(3, null, ReviewThreadStatus.Active, [], deferred.Command!.Anchor)];
        await _Store.CreateFixContinuationAsync(new(_Run, "head-sha", BudgetPolicy(AutoFixPublishMode.CommitOnHead, 2) with
        { CommitGranularity = AutoFixCommitGranularity.PerFix }, [first, second, deferred]) { Pr = _Pr }, TestContext.Current.CancellationToken);
        foreach (var (key, id) in new[] { ("first", 1), ("second", 2), ("command:3", 3) })
            await Boundary().BindTargetAsync(_Pr, _Run, key, id, () => true, TestContext.Current.CancellationToken);
        var prepared = await Prepare();
        Assert.Equal(2, prepared.Count);
        _Store.AfterFixContinuationAdvance = checkpoint =>
        {
            if (checkpoint.Progress[1].Status == FixContinuationStatus.CommitPreparing) throw new IOException("second group interrupted");
        };
        await Assert.ThrowsAsync<IOException>(() => Boundary().CommitAsync(_Pr, _Run, _Checkout, prepared, () => true, TestContext.Current.CancellationToken));
        Assert.Single(_Git.Commits);
        _Store.AfterFixContinuationAdvance = null;
        using var fresh = new ReviewForge.Core.Workspaces.RepoCheckout(_Root, new Lease(), _Run, "repo");
        if (crashAt > 0)
        {
            _Store.AfterFixContinuationAdvance = checkpoint =>
            {
                if (checkpoint.Progress[crashAt - 1].Status == FixContinuationStatus.PushNotAttempted) throw new IOException("no-attempt response lost");
            };
            await Assert.ThrowsAsync<IOException>(() => Boundary().RecoverCommitsAsync(_Pr, _Run, fresh, () => true, TestContext.Current.CancellationToken));
            _Store.AfterFixContinuationAdvance = null;
        }
        await Boundary().RecoverCommitsAsync(_Pr, _Run, fresh, () => true, TestContext.Current.CancellationToken);
        Assert.True((await Read())!.IsComplete);
        Assert.All((await Read())!.Progress, p => Assert.NotNull(p.NotAttempted));
        Assert.Equal(3, _Source.Replies.Count);
        Assert.Equal(0, _Chat.Calls);
        Assert.Empty(_Git.Pushes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(51)]
    public void Budget_invalid_limits_reject_selection(int budget)
    {
        var selection = new FixContinuationSelection(_Run, "head", BudgetPolicy(AutoFixPublishMode.Suggestion, budget),
            [new("key", FixOrigin.Deterministic, new("A.cs", 1, 1, "fixed", "safe"), null, null)]);
        Assert.Throws<ArgumentException>(() => selection.Validate());
    }
}
