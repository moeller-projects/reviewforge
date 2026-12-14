namespace ReviewForge.Core.Domain;

/// <summary>Origin persisted with a fix proposal. LlmCommanded is retained only to read
/// historical review-side /fixit audit rows; new review fixes are deterministic suggestions.</summary>
public enum FixOrigin
{
    Deterministic,
    LlmCommanded
}
