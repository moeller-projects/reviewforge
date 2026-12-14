using System.ComponentModel.DataAnnotations;

namespace ReviewForge.Core.AutoFix;

/// <summary>Configuration for deterministic suggestion publication (section "AutoFix").</summary>
public sealed class AutoFixOptions
{
    public const string SectionName = "AutoFix";

    public bool Enabled { get; init; }

    /// <summary>Immutable creator ids only; empty means disabled even when Enabled=true.</summary>
    public string[] AllowedAuthors { get; init; } = [];

    /// <summary>Rule ids eligible for auto-fix; intersected with the fixer registry.</summary>
    public string[] AllowedRuleIds { get; init; } = [];

    /// <summary>When true, every currently registered fixer is eligible regardless of AllowedRuleIds.</summary>
    public bool AllowAllRules { get; init; }

    /// <summary>Hard cap of deterministic suggestions per run.</summary>
    [Range(1, 50)]
    public int MaxFixesPerRun { get; init; } = 3;
}
