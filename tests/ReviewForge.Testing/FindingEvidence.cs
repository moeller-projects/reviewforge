using ReviewForge.Core.Domain;
using ReviewForge.Core.Reasoning;

namespace ReviewForge.Testing;

/// <summary>Explicit test evidence, never applied implicitly by the fake store.</summary>
public static class FindingEvidence
{
    public static FindingObservation Model(RichFinding finding, FindingVerificationStatus status = FindingVerificationStatus.Confirmed)
    {
        var collector = new ReviewCollector();
        collector.AddFinding(finding);
        return collector.FindingObservations.Single() with
        {
            Validation = FindingValidationStatus.Accepted,
            ValidationReason = finding.AnchorDowngraded ? "weak-snippet-general-only" : "anchor-in-diff",
            ValidatedLocation = finding.Anchor is { FilePath: not null, StartLine: > 0 } anchor &&
                !string.IsNullOrWhiteSpace(anchor.FilePath) && anchor.EndLine >= anchor.StartLine
                ? new(anchor, finding.AnchorDowngraded) : null,
            ValidationProvenance = "anchor-diff-validation",
            Verification = status,
            VerificationReason = status == FindingVerificationStatus.Unverified ? "disabled" : "evidence",
            VerificationProvenance = status == FindingVerificationStatus.Unverified ? "verification-policy" : "read-only-verifier/fast",
        };
    }
}
