using System.Diagnostics.Metrics;

namespace ReviewForge.Core.Telemetry;

public static class QueueTelemetry
{
    public static readonly Counter<long> QueueRejected =
        ReviewForgeTelemetry.Meter.CreateCounter<long>("reviewforge.queue.rejected_total");

    public static readonly Counter<long> QueueReclaimed =
        ReviewForgeTelemetry.Meter.CreateCounter<long>("reviewforge.queue.reclaimed_total"); // expired queue lease reclaimed by a worker

    public static void RegisterGauges(Func<int> queueDepth, Func<int> queueCapacity)
    {
        ReviewForgeTelemetry.Meter.CreateObservableGauge("reviewforge.queue.depth", queueDepth);
        ReviewForgeTelemetry.Meter.CreateObservableGauge("reviewforge.queue.capacity", queueCapacity);
    }
}