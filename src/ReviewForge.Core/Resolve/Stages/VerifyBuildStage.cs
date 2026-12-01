using Microsoft.Extensions.Logging;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Resolve;
using ReviewForge.Core.Resolve.Domain;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.Resolve.Stages;

public sealed class VerifyBuildStage(
    IProcessRunner runner,
    IReadOnlyList<string> command,
    TimeSpan timeout,
    bool singleCommit,
    ILogger<VerifyBuildStage>? logger = null) : IReviewStage
{
    public string Name => "verify-build";

    public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        var resolve = ctx.RequireResolveState();
        if (command.Count == 0 || resolve.AppliedResolutions.Count == 0)
        {
            logger?.LogDebug("verification skipped: commandConfigured={CommandConfigured}, appliedResolutions={AppliedResolutionCount}",
                command.Count > 0, resolve.AppliedResolutions.Count);
            return;
        }

        resolve.ResolveVerificationStatus = "passed";
        var outcomes = new Dictionary<int, ResolutionOutcome>(resolve.ResolutionOutcomes);
        var details = new Dictionary<int, string>(resolve.ResolutionDetails);
        var surviving = new List<AppliedResolution>();
        var failed = new List<(AppliedResolution[] Items, string Detail)>();
        foreach (var group in resolve.AppliedResolutions
                     .GroupBy(r => string.Join("\0", r.Files.Order(RepoPath.PathComparer)), StringComparer.Ordinal)
                     .OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var items = group.ToArray();
            if (logger?.IsEnabled(LogLevel.Debug) == true)
                logger.LogDebug("verification group: resolutionCount={ResolutionCount}, fileCount={FileCount}",
                    items.Length, items.SelectMany(item => item.Files).Distinct(RepoPath.PathComparer).Count());
            var result = await runner.RunAsync(command, ctx.RequireRepoDir(), timeout, ct).ConfigureAwait(false);
            if (result.Succeeded)
            {
                surviving.AddRange(items);
                continue;
            }

            var output = (result.StandardOutput + "\n" + result.StandardError).Trim();
            if (output.Length > 4000) output = output[^4000..];
            var detail = ScribanTextTemplateRenderer.Default.Render("Comments/resolve-detail", new
            {
                Status = result.TimedOut ? "verification-timeout" : "verification-failed",
                Seconds = timeout.TotalSeconds.ToString("0"),
                Output = output,
                result.ExitCode,
            });
            foreach (var item in items)
            {
                foreach (var file in item.Files)
                {
                    if (resolve.ResolutionEditors.TryGetValue(item.ThreadId, out var editor)
                        && editor.GetSessionChange(file) is not null)
                        editor.RevertFile(file);
                }

                failed.Add((items, detail));
                break;
            }
        }

        if (failed.Count > 0) resolve.ResolveVerificationStatus = "failed";

        if (singleCommit && failed.Count > 0)
        {
            var detail = failed[0].Detail;
            foreach (var item in surviving)
            {
                foreach (var file in item.Files)
                {
                    if (resolve.ResolutionEditors.TryGetValue(item.ThreadId, out var editor)
                        && editor.GetSessionChange(file) is not null)
                        editor.RevertFile(file);
                }

                outcomes[item.ThreadId] = ResolutionOutcome.VerifyFailed;
                details[item.ThreadId] = detail;
            }

            ResolveTelemetry.ResolveVerifyFailed.Add(surviving.Count);
            surviving.Clear();
        }

        foreach (var (items, detail) in failed)
        {
            ResolveTelemetry.ResolveVerifyFailed.Add(items.Length);
            foreach (var item in items)
            {
                outcomes[item.ThreadId] = ResolutionOutcome.VerifyFailed;
                details[item.ThreadId] = detail;
            }
        }

        logger?.LogDebug("verification completed: inputResolutions={InputResolutionCount}, failedGroups={FailedGroupCount}, survivingResolutions={SurvivingCount}, singleCommit={SingleCommit}",
            resolve.AppliedResolutions.Count, failed.Count, surviving.Count, singleCommit);
        resolve.AppliedResolutions = surviving;
        resolve.ResolutionOutcomes = outcomes;
        resolve.ResolutionDetails = details;
    }
}