namespace ReviewForge.Service;

/// <summary>Explicit operator consent to cache organization-wide code for model context.</summary>
public sealed class CrossRepositoryOptions
{
    public const string SectionName = "CrossRepository";
    public bool Enabled { get; set; }
}
