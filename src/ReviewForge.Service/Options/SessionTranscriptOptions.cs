using System.ComponentModel.DataAnnotations;
using ReviewForge.Core.Transcripts;

namespace ReviewForge.Service;

/// <summary>Opt-in source-bearing content retention. SQLite volume/backups need deployment-managed protection.</summary>
public sealed class SessionTranscriptOptions
{
    public const string SectionName = "SessionTranscripts";
    public bool Enabled { get; set; } = true;
    [Range(1, 1000)] public int CleanupBatchSize { get; set; } = 10;
    [Range(1, 1440)] public int CleanupIntervalMinutes { get; set; } = 60;
    [Range(1, 365)] public int RetentionDays { get; set; } = 7;
    [Range(1, 100)] public int MaxSessions { get; set; } = 100;
    [Range(1, 10_000)] public int MaxMessages { get; set; } = 10_000;
    [Range(1024, 10 * 1024 * 1024)] public int MaxRunBytes { get; set; } = 10 * 1024 * 1024;
    [Range(1, 512 * 1024)] public int MaxContentBytes { get; set; } = 512 * 1024;
    public TranscriptLimits? CaptureLimits() => Enabled ? new(MaxMessages, MaxRunBytes, MaxContentBytes, MaxSessions) : null;
}
