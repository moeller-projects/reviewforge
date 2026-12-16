using System.ComponentModel.DataAnnotations;

namespace ReviewForge.Service;

/// <summary>Explicit opt-in to sensitive private agent history exports and authenticated reads.</summary>
public sealed record AgentTraceOptions : IValidatableObject
{
    public const string SectionName = "AgentTrace";
    public bool Enabled { get; init; }
    public string? Directory { get; init; }
    [Range(65_536L, 67_108_864L)] public long MaxPassBytes { get; init; } = 8 * 1024 * 1024;
    [Range(65_536L, 10_737_418_240L)] public long MaxTotalBytes { get; init; } = 256 * 1024 * 1024;
    [Range(1, 30)] public int RetentionDays { get; init; } = 3;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Enabled && (string.IsNullOrWhiteSpace(Directory) || !Path.IsPathFullyQualified(Directory)))
            yield return new("AgentTrace:Directory must be an absolute private directory when enabled.", [nameof(Directory)]);
        if (MaxTotalBytes < MaxPassBytes)
            yield return new("AgentTrace:MaxTotalBytes must be at least MaxPassBytes.", [nameof(MaxTotalBytes)]);
    }
}
