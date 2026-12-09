namespace ReviewForge.Core.Domain;

/// <summary>Positive drift reasons for terminal, never-sent frozen operations, not host failures.</summary>
public static class FindingPublicationRetirement
{
    public static void Validate(StoredFinding finding)
    {
        if (finding.PublicationRetiredReason is not { } reason) return;
        ValidateReason(reason);
        if (finding.PublicationIntent is null || finding.PublicationAttempted || finding.Published)
            throw new InvalidOperationException("Retired publication conflicts with attempted or accepted output.");
        finding.PublicationIntent.Validate();
    }

    public static void ValidateReason(string reason)
    {
        if (reason is not ("head-changed" or "writer-changed" or "target-changed" or "approval-changed"))
            throw new ArgumentException("Unknown publication retirement reason.");
    }
}
