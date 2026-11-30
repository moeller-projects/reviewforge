using System.ComponentModel.DataAnnotations;

namespace ReviewForge.Service;

/// <summary>Historical profile cleanup only. No new-run recording or retention policy.</summary>
public sealed class ModelProfilingOptions
{
    public const string SectionName = "ModelProfiling";
    [Range(1, 100)] public int CleanupBatchSize { get; set; } = 10;
    [Range(1, 1440)] public int CleanupIntervalMinutes { get; set; } = 60;
}
