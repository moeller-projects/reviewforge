using System.Diagnostics.Metrics;
using ReviewForge.Core.Telemetry;

namespace ReviewForge.Core.OrgContext;

public static class OrgContextTelemetry
{
    public static readonly Counter<long> SyncRepos = ReviewForgeTelemetry.Meter.CreateCounter<long>("reviewforge.org.sync.repos");
    public static readonly Histogram<double> SyncDuration = ReviewForgeTelemetry.Meter.CreateHistogram<double>("reviewforge.org.sync.duration", "s");
    public static readonly Counter<long> Searches = ReviewForgeTelemetry.Meter.CreateCounter<long>("reviewforge.org.search.calls");
    public static readonly Counter<long> DroppedChanged = ReviewForgeTelemetry.Meter.CreateCounter<long>("reviewforge.org.search.hits_dropped_changed");
    public static readonly Counter<long> Reads = ReviewForgeTelemetry.Meter.CreateCounter<long>("reviewforge.org.read.calls");
}
