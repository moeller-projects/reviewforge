using System.Diagnostics.Metrics;

namespace ReviewForge.Core.Telemetry;

public static class AutoFixTelemetry
{
    public static readonly Counter<long> FixesApplied =
        ReviewForgeTelemetry.Meter.CreateCounter<long>("reviewforge.fixes.applied_total"); // tags: origin, rule

    public static readonly Counter<long> FixesDeclined =
        ReviewForgeTelemetry.Meter.CreateCounter<long>("reviewforge.fixes.declined_total"); // tags: origin, rule

    public static readonly Counter<long> DeterministicGuardSkipped =
        ReviewForgeTelemetry.Meter.CreateCounter<long>("reviewforge.autofix.deterministic.guard_skipped");

    /// <summary>Crash-recovery replies posted by a later run's publish reconciliation.</summary>
    public static readonly Counter<long> AutoFixReconciledReplies =
        ReviewForgeTelemetry.Meter.CreateCounter<long>("reviewforge.autofix.reconciled_replies_total");
}