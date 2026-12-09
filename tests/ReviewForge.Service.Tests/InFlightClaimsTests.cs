using Microsoft.Extensions.Time.Testing;
using ReviewForge.Core.Domain;
using Xunit;

namespace ReviewForge.Service.Tests;

public class InFlightClaimsTests
{
    private static readonly PrKey Key = new("org", "proj", "repo", 7);

    [Fact]
    public void Claim_does_not_expire_before_owner_releases_it()
    {
        var clock = new FakeTimeProvider();
        var claims = new InFlightClaims();
        var owner = Guid.NewGuid();
        Assert.True(claims.TryClaim(Key, owner, out var initialHolder));
        Assert.Null(initialHolder);
        clock.Advance(TimeSpan.FromDays(365));
        Assert.True(claims.IsHeldBy(Key, owner));
        Assert.False(claims.IsHeldBy(Key, Guid.NewGuid()));
        Assert.True(claims.IsClaimed(Key));
        Assert.Equal(owner, claims.Snapshot()[Key]);
        Assert.Equal(1, claims.ActiveCount);
        Assert.False(claims.TryClaim(Key, Guid.NewGuid(), out var holder));
        Assert.Equal(owner, holder);
        claims.Release(Key, owner);
        Assert.False(claims.IsClaimed(Key));
        Assert.False(claims.IsHeldBy(Key, owner));
        Assert.Equal(0, claims.ActiveCount);
    }

    [Fact]
    public void Foreign_and_stale_release_do_not_clear_new_owner_and_snapshot_is_independent()
    {
        var claims = new InFlightClaims();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        claims.TryClaim(Key, first, out _);
        claims.Release(Key, second);
        Assert.True(claims.IsHeldBy(Key, first));
        var snapshot = claims.Snapshot();
        claims.Release(Key, first);
        Assert.True(claims.TryClaim(Key, second, out _));
        claims.Release(Key, first);
        Assert.True(claims.IsHeldBy(Key, second));
        Assert.Equal(first, snapshot[Key]);
    }

    [Fact]
    public async Task Simultaneous_claims_admit_exactly_one_winner_and_foreign_releases_are_safe()
    {
        var claims = new InFlightClaims();
        var ids = Enumerable.Range(0, 32).Select(_ => Guid.NewGuid()).ToArray();
        var results = await Task.WhenAll(ids.Select(id => Task.Run(() => claims.TryClaim(Key, id, out _))));
        Assert.Equal(1, results.Count(win => win));
        var owner = ids[Array.IndexOf(results, true)];
        await Task.WhenAll(ids.Where(id => id != owner).Select(id => Task.Run(() => claims.Release(Key, id))));
        Assert.True(claims.IsHeldBy(Key, owner));
        Assert.Equal(owner, claims.Snapshot()[Key]);
        claims.Release(Key, owner);
        Assert.Empty(claims.Snapshot());
    }
}
