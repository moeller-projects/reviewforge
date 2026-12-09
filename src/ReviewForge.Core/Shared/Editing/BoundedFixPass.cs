using ReviewForge.Core.Domain;
using ReviewForge.Core.Reasoning;

namespace ReviewForge.Core.Editing;

/// <summary>Detached edit data remains available after suggestion rollback; no editor state is needed to render it.</summary>
public sealed record FixFileChange(string FilePath, int StartLine, int EndLine, string Replacement);

public enum FixPassCompletionPolicy { RequireTaskDone, AllowPartialSuggestion }

public sealed record BoundedFixPassResult(FixPassResult Pass, IReadOnlyList<FixFileChange> Changes, bool Incomplete);

/// <summary>Shared bounded model-edit lifecycle. Callers must supply a run-private checkout pinned
/// to the authorized head and the exact authorized writable set. They retain the original claim/lease
/// guard and own verification and durable publication. This low-level editing primitive does not
/// collect threads, apply Resolve configuration, commit, or publish anything.</summary>
public static class BoundedFixPass
{
    public static async Task<BoundedFixPassResult> RunAsync(NativeReviewAgent agent, string prompt,
        ContextStore contextStore, string repoDir, IReadOnlySet<string> writablePaths, int maxIterations,
        AutoFixPublishMode mode, CancellationToken ct, Action<TokenUsageDiagnostic>? usageRecorded = null,
        FixPassCompletionPolicy completionPolicy = FixPassCompletionPolicy.RequireTaskDone)
    {
        if (!Enum.IsDefined(completionPolicy)) throw new ArgumentOutOfRangeException(nameof(completionPolicy));
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (maxIterations < 1) throw new ArgumentOutOfRangeException(nameof(maxIterations));
        ct.ThrowIfCancellationRequested();
        var paths = writablePaths.Select(RepoPath.Normalize).ToHashSet(RepoPath.PathComparer);
        var snapshot = new HashLineEditor(new RepoPathGuard(repoDir), paths);
        // Capture independently of the agent's editor: a provider can throw after executing an edit tool.
        var captured = paths.Where(snapshot.CaptureSnapshot).ToArray();
        var keepEdits = false;
        try
        {
            var collector = new ReviewCollector();
            var pass = await agent.RunWithEditToolsAsync(prompt, collector, contextStore, repoDir, paths,
                maxIterations, ct, usageRecorded).ConfigureAwait(false);
            var changes = new List<FixFileChange>();
            foreach (var path in paths)
            {
                if (pass.Editor.GetOriginalSessionChange(path) is { } change)
                    changes.Add(new(path, change.StartLine, change.EndLine, change.Replacement));
            }
            var incomplete = !collector.Done && changes.Count > 0;
            keepEdits = mode == AutoFixPublishMode.CommitOnHead && collector.Done && changes.Count > 0;
            return new(pass, collector.Done || (mode == AutoFixPublishMode.Suggestion
                && completionPolicy == FixPassCompletionPolicy.AllowPartialSuggestion) ? changes : [], incomplete);
        }
        finally
        {
            // Deliberately synchronous and uncancellable: even a cancelled pass must leave exact original bytes.
            if (!keepEdits)
            {
                List<Exception>? failures = null;
                foreach (var path in captured)
                {
                    try { snapshot.RevertFile(path); }
                    catch (Exception error) { (failures ??= []).Add(error); }
                }
                if (failures is not null)
                    throw new AggregateException("Bounded fix rollback failed; checkout must not be reused.", failures);
            }
        }
    }
}
