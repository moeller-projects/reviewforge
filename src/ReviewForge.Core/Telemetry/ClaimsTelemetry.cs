using System.Diagnostics.Metrics;

namespace ReviewForge.Core.Telemetry;

public static class ClaimsTelemetry
{
    public static readonly Counter<long> ClaimAcquired =
        ReviewForgeTelemetry.Meter.CreateCounter<long>("reviewforge.claims.acquired_total");

    public static readonly Counter<long> ClaimRejected =
        ReviewForgeTelemetry.Meter.CreateCounter<long>("reviewforge.claims.rejected_total"); // TryClaim returned false

    public static void RegisterGauges(Func<int> activeClaims)
    {
        ReviewForgeTelemetry.Meter.CreateObservableGauge("reviewforge.claims.active", activeClaims);
    }
}