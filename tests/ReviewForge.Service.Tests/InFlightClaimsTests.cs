using ReviewForge.Core.Domain;
using Xunit;

namespace ReviewForge.Service.Tests;

public class InFlightClaimsTests
{
    private static readonly PrKey Key = new("org", "proj", "repo", 7);

    [Fact]
    public void Second_claim_is_rejected_with_holder_run_id()
    {
        var claims = new InFlightClaims();
        var first = Guid.NewGuid();

        Assert.True(claims.TryClaim(Key, first, out _));
        Assert.False(claims.TryClaim(Key, Guid.NewGuid(), out var holder));
        Assert.Equal(first, holder);
    }

    [Fact]
    public void Release_allows_reclaim()
    {
        var claims = new InFlightClaims();
        var first = Guid.NewGuid();
        claims.TryClaim(Key, first, out _);

        claims.Release(Key, first);

        Assert.True(claims.TryClaim(Key, Guid.NewGuid(), out _));
    }

    [Fact]
    public void Release_by_other_run_does_not_clear_claim()
    {
        var claims = new InFlightClaims();
        claims.TryClaim(Key, Guid.NewGuid(), out _);

        claims.Release(Key, Guid.NewGuid());

        Assert.False(claims.TryClaim(Key, Guid.NewGuid(), out _));
    }

    [Fact]
    public void Held_claim_is_only_valid_for_owner()
    {
        var claims = new InFlightClaims();
        var runId = Guid.NewGuid();
        claims.TryClaim(Key, runId, out _);

        Assert.True(claims.IsHeldBy(Key, runId));
        Assert.False(claims.IsHeldBy(Key, Guid.NewGuid()));
        Assert.Equal(1, claims.ActiveCount);
    }

    [Fact]
    public void Same_run_attempts_are_exclusive_and_stale_release_cannot_clear_successor()
    {
        var claims = new InFlightClaims();
        var runId = Guid.NewGuid();
        var firstAttempt = Guid.NewGuid();
        var secondAttempt = Guid.NewGuid();

        Assert.True(claims.TryClaimOrTransfer(Key, runId, runId, firstAttempt, out _));
        Assert.False(claims.TryClaimOrTransfer(Key, runId, runId, secondAttempt, out var holder));
        Assert.Equal(runId, holder);
        claims.Release(Key, runId, firstAttempt);
        Assert.True(claims.TryClaimOrTransfer(Key, runId, runId, secondAttempt, out _));

        claims.Release(Key, runId, firstAttempt);
        claims.Release(Key, runId); // a late enqueue rollback cannot release a transferred reservation

        Assert.True(claims.IsHeldBy(Key, runId, secondAttempt));
        Assert.Equal(runId, claims.Snapshot()[Key]);
    }

    [Fact]
    public async Task Simultaneous_claims_admit_exactly_one_winner()
    {
        var claims = new InFlightClaims();
        var ids = Enumerable.Range(0, 32).Select(_ => Guid.NewGuid()).ToArray();

        // Contend the claim boundary from many threads: exactly one must reserve the PR.
        var results = await Task.WhenAll(ids.Select(id => Task.Run(() => claims.TryClaim(Key, id, out _))));

        Assert.Equal(1, results.Count(win => win));
    }

    [Fact]
    public async Task Enqueue_reservation_transfers_to_exactly_one_competing_attempt()
    {
        var claims = new InFlightClaims();
        var runId = Guid.NewGuid();
        Assert.True(claims.TryClaim(Key, runId, out _));
        var attempts = Enumerable.Range(0, 32).Select(_ => Guid.NewGuid()).ToArray();
        var transferred = await Task.WhenAll(attempts.Select(token => Task.Run(
            () => claims.TryClaimOrTransfer(Key, runId, runId, token, out _), TestContext.Current.CancellationToken)));
        var owner = Assert.Single(attempts.Where((_, index) => transferred[index]));

        claims.Release(Key, runId);
        Assert.True(claims.IsHeldBy(Key, runId, owner));
        claims.Release(Key, runId, owner);
        Assert.Equal(0, claims.ActiveCount);
    }

    [Fact]
    public void ActiveCount_reflects_live_claims()
    {
        var claims = new InFlightClaims();
        Assert.Equal(0, claims.ActiveCount);

        var runId = Guid.NewGuid();
        Assert.True(claims.TryClaim(Key, runId, out _));
        Assert.Equal(1, claims.ActiveCount);

        claims.Release(Key, runId);
        Assert.Equal(0, claims.ActiveCount);
    }
}