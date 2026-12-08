namespace ReviewForge.Core.OrgContext;

/// <summary>Host-bound settings shared by sync, search and per-run evidence tools.</summary>
public record OrgContextPolicy
{
    public bool Enabled { get; init; }
    public bool ToolsEnabled { get; init; }
    public TimeSpan SyncInterval { get; init; } = TimeSpan.FromMinutes(30);
    public int SyncConcurrency { get; init; } = 2;
    public string[] ExcludeProjects { get; init; } = [];
    public string[] ExcludeRepositories { get; init; } = [];
    public int MaxRepositorySizeMb { get; init; } = 2048;
    public string RipgrepPath { get; init; } = "rg";
    public int SearchTimeoutSeconds { get; init; } = 10;
    public int MaxHitsPerSearch { get; init; } = 100;
    public int MaxSearchesPerRun { get; init; } = 20;
    public int MaxReadsPerRun { get; init; } = 40;
    public int MaxFileBytes { get; init; } = 1048576;
    public string[] ExcludeGlobs { get; init; } = ["bin/", "obj/", "node_modules/", "dist/", "*.min.js", "*.lock", "*.designer.cs", "*.g.cs"];
}
