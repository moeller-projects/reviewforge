using System.Diagnostics;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class QueueRequestModelTests
{
    [Fact]
    public void Claimed_request_carries_an_attempt_token_and_lease_deadline()
    {
        var request = new ReviewRequest(Guid.NewGuid(), new("org", "project", "repo", 42), DateTimeOffset.UtcNow);
        var lease = new QueueLease(request.RunId, Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(10));
        var claimed = new ClaimedReviewRequest(request, lease);
        var renewed = lease with { ExpiresAt = lease.ExpiresAt.AddMinutes(10) };

        Assert.Equal(request.RunId, claimed.Request.RunId);
        Assert.Equal(lease.Token, claimed.Lease.Token);
        Assert.Equal(lease.ExpiresAt, claimed.Lease.ExpiresAt);
        Assert.Equal(lease.Token, renewed.Token);
        Assert.True(renewed.ExpiresAt > lease.ExpiresAt);
    }

    [Fact]
    public void Review_request_preserves_discovery_metadata()
    {
        var runId = Guid.NewGuid();
        var pr = new PrKey("org", "project", "repo", 42);
        var enqueuedAt = DateTimeOffset.UtcNow;
        var activity = new ActivityContext(
            ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);

        var request = new ReviewRequest(
            runId, pr, enqueuedAt, activity, "head-sha", EnqueueTrigger.Discovery);

        Assert.Equal(runId, request.RunId);
        Assert.Equal(pr, request.Pr);
        Assert.Equal(enqueuedAt, request.EnqueuedAt);
        Assert.Equal(activity, request.EnqueueContext);
        Assert.Equal("head-sha", request.HeadSha);
        Assert.Equal(EnqueueTrigger.Discovery, request.Trigger);
        Assert.Equal(RunKind.Review, request.Kind);

        var result = new EnqueueResult(true, 3);
        Assert.True(result.Accepted);
        Assert.Equal(3, result.QueueDepth);
    }
}
