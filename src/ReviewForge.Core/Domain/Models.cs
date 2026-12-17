using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;

namespace ReviewForge.Core.Domain;

/// <summary>Stable identity of a pull request across runs; key for the finding store.</summary>
public sealed record PrKey(string Org, string Project, string RepositoryId, int PrId)
{
    public override string ToString() => $"{Org}/{Project}/{RepositoryId}/{PrId}";
}

[ExcludeFromCodeCoverage]
public sealed record PullRequest(
    int Id,
    string Title,
    string? Description,
    string SourceCommitSha,
    string TargetCommitSha,
    string CloneUrl,
    bool IsDraft,
    string CreatorId,
    string CreatorName,
    string? SourceRefName = null, // "refs/heads/feature/x" — null when the provider doesn't expose it
    string? RepositoryId = null); // Canonical provider identity, independent of submitted names/renames

[ExcludeFromCodeCoverage]
public sealed record WorkItem(
    int Id,
    string Title,
    string Type,
    string? Description,
    string? AcceptanceCriteria,
    string State,
    string? ReproSteps = null,
    string? SystemInfo = null,
    IReadOnlyList<WorkItemComment>? Comments = null);

/// <summary>A visible linked-work-item comment and its creation and modification timestamps.</summary>
[ExcludeFromCodeCoverage]
public sealed record WorkItemComment(
    string Author,
    string Text,
    DateTimeOffset? CreatedDate = null,
    DateTimeOffset? ModifiedDate = null);

[ExcludeFromCodeCoverage]
public sealed record CurrentUser(string Id, string DisplayName);

public enum ChangedFileType
{
    Add,
    Edit,
    Delete,
    Rename,
    Unknown
}

/// <summary>Provider-authoritative file scope for the current pull-request iteration.</summary>
[ExcludeFromCodeCoverage]
public sealed record ChangedFile(string Path, ChangedFileType ChangeType);

public enum ReviewThreadStatus
{
    Unknown = 0,
    Active = 1,
    Fixed = 2,
    Closed = 3,
    Pending = 4,
    WontFix = 5,
    ByDesign = 6
}

public enum ThreadCommentOrigin
{
    Human,
    Bot,
    System
}

[ExcludeFromCodeCoverage]
public sealed record ThreadComment
{
    public ThreadComment(string AuthorId, string AuthorName, ThreadCommentOrigin Origin, string Text, DateTimeOffset PublishedAt)
    {
        this.AuthorId = AuthorId;
        this.AuthorName = AuthorName;
        this.Origin = Origin;
        this.Text = Text;
        this.PublishedAt = PublishedAt;
    }

    // Compatibility constructor for callers that predate system-comment classification.
    public ThreadComment(string AuthorId, string AuthorName, bool IsBot, string Text, DateTimeOffset PublishedAt)
        : this(AuthorId, AuthorName, IsBot ? ThreadCommentOrigin.Bot : ThreadCommentOrigin.Human, Text, PublishedAt)
    {
    }

    public string AuthorId { get; init; }
    public string AuthorName { get; init; }
    public ThreadCommentOrigin Origin { get; init; }
    public string Text { get; init; }
    public DateTimeOffset PublishedAt { get; init; }
    public bool IsBot => Origin == ThreadCommentOrigin.Bot;
    public bool IsHuman => Origin == ThreadCommentOrigin.Human;
}

public sealed record ReviewThread(
    int Id,
    string? DedupeKey,
    ReviewThreadStatus Status,
    IReadOnlyList<ThreadComment> Comments,
    ThreadAnchor? Anchor = null)
{
    public ThreadComment? LastComment => Comments.Count == 0 ? null : Comments[^1];
    public ThreadComment? LastNonSystemComment => Comments.LastOrDefault(comment => comment.Origin != ThreadCommentOrigin.System);
    public ThreadComment? LastNonRetiredComment => Comments.LastOrDefault(comment =>
        comment.Origin != ThreadCommentOrigin.System && !RetiredCommandDetector.IsFixit(comment.Text));
    public bool IsDecision => Status is ReviewThreadStatus.WontFix or ReviewThreadStatus.ByDesign;
    public bool HasPendingHumanReply => !IsDecision && LastNonRetiredComment is {IsHuman: true};
}

/// <summary>File location of a PR thread (from the provider's thread context). Null for
/// general (non-file) threads.</summary>
[ExcludeFromCodeCoverage]
public sealed record ThreadAnchor(string FilePath, int StartLine, int EndLine);

/// <summary>Location of a finding in the PR diff.</summary>
[ExcludeFromCodeCoverage]
public sealed record FindingAnchor(
    [property: Required] string FilePath,
    [property: Range(1, int.MaxValue)] int StartLine,
    [property: Range(1, int.MaxValue)] int EndLine);

/// <summary>One validated review finding, recorded via the record_finding tool.</summary>
public sealed record RichFinding
{
    public FindingLikelihood Likelihood { get; init; }
    public string? Trigger { get; init; }

    [Required] public required string RuleId { get; init; }
    [Required] public required string Title { get; init; }

    [Required, AllowedValues("critical", "high", "medium", "low", "info")]
    public required string Severity { get; init; }

    [Required, AllowedValues("bug", "security", "performance", "style", "docs")]
    public required string Category { get; init; }

    [Required] public required string Description { get; init; }

    [MaxLength(2000)] public string? Snippet { get; init; }
    public string? Suggestion { get; init; }

    // Set/corrected by the pipeline, not the model:
    public FindingAnchor? Anchor { get; set; }
    public string? DedupeKey { get; set; }
    public bool AnchorDowngraded { get; set; }
    public FindingComparison? Comparison { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsDuplicate => Comparison?.Status == FindingComparisonStatus.Duplicate;

    /// <summary>Publication-only provenance, derived by the host rather than the model.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? PublicationMarker { get; set; }

    /// <summary>True when this finding was accepted because a known key regressed verbatim
    /// against a Fixed/Closed thread — the thread is reopened instead of re-posted.</summary>
    public bool IsRegression { get; set; }

    /// <summary>Set by the auto-fix stage; when present the published body is the fix
    /// suggestion instead of the standard finding body. Not persisted on the entity.</summary>
    public AppliedFix? AppliedFix { get; set; }
}

[ExcludeFromCodeCoverage]
public sealed record ReviewUncertainty(string Topic, string Question, string? Context);

public enum AcStatus
{
    Met,
    Unmet,
    Unclear
}

/// <summary>Verdict on one acceptance criterion of a linked work item.</summary>
[ExcludeFromCodeCoverage]
public sealed record AcVerdict(
    [property: Required] int WorkItemId,
    [property: Required] string Criterion,
    [property: Required] AcStatus Status,
    string? Evidence);

public enum ThreadActionKind
{
    Answer,
    Resolve,
    Reopen
}

/// <summary>Agent-decided action on an existing PR thread.</summary>
[ExcludeFromCodeCoverage]
public sealed record ThreadAction(
    [property: Required] int ThreadId,
    [property: Required] ThreadActionKind Action,
    [property: Required] string Comment);

/// <summary>Final narrative, carried by the task_done tool call.</summary>
public sealed record ReviewNarrative
{
    public string? ReviewSummary { get; init; }
    public string? VerificationSummary { get; init; }
    public string? PrSummary { get; init; }
    public string[]? GoodPractices { get; init; }
    public AcVerdict[]? AcceptanceCriteria { get; init; }
    public ThreadAction[]? ThreadActions { get; init; }
}

public sealed record ReviewResult
{
    public required ReviewNarrative Narrative { get; init; }
    public required IReadOnlyList<RichFinding> Findings { get; init; }
    public required IReadOnlyList<ReviewUncertainty> Uncertainties { get; init; }
    public string ReviewDepth { get; set; } = "agentic tool loop";
    public string? RuleBookVersion { get; init; }
}

public enum ReviewKind
{
    Full,
    FollowUp
}

/// <summary>A human reply on a bot thread that has not been answered yet.</summary>
[ExcludeFromCodeCoverage]
public sealed record PendingReply(int ThreadId, string? DedupeKey, string Author, string Text);
