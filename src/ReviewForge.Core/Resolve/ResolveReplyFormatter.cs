using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.Resolve;

internal static class ResolveReplyFormatter
{
    public static string Format(ReviewContext ctx, ResolveAction action, ITextTemplateRenderer? renderer = null)
    {
        var resolve = ctx.RequireResolveState();
        var verdict = resolve.ThreadVerdicts.FirstOrDefault(v => v.ThreadId == action.ThreadId);
        var head = action.Outcome == ResolutionOutcome.AlreadyFixed ? ctx.RequirePullRequest().SourceCommitSha : string.Empty;
        return CommentFormatter.WithBotPreamble((renderer ?? ScribanTextTemplateRenderer.Default).Render("Comments/resolve-outcome", new
        {
            Outcome = action.Outcome.ToString(),
            ShortSha = action.CommitSha is { } sha ? sha[..Math.Min(7, sha.Length)] : null,
            Subject = resolve.AppliedResolutions.FirstOrDefault(r => r.ThreadId == action.ThreadId)?.CommitSubject,
            Detail = resolve.ResolutionDetails.GetValueOrDefault(action.ThreadId),
            Evidence = verdict?.Evidence,
            verdict?.Answer,
            HeadSha = head[..Math.Min(7, head.Length)],
        }));
    }
}
