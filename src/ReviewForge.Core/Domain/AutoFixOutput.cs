namespace ReviewForge.Core.Domain;

public enum AutoFixCommitGranularity
{
    PerFix,
    Single,
}

public enum AutoFixPublishMode
{
    Suggestion,
    CommitOnHead,
}
