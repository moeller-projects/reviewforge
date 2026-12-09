using ReviewForge.Core.Domain;

namespace ReviewForge.Service;

/// <summary>One safe interpretation of stored payloads for projection and publication eligibility.</summary>
internal static class FindingPayloadReader
{
    public static RichFinding? Read(string? json) => FindingEligibility.ReadPayload(json);
}
