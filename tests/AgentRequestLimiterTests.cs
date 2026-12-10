using System.Net;
using Aiursoft.HowToCookViewer.Controllers;
using Aiursoft.HowToCookViewer.Services.Agents;

namespace Aiursoft.HowToCookViewer.Tests;

[TestClass]
public class AgentRequestLimiterTests
{
    private sealed class FakeTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset now = initial;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan delta) => now += delta;
    }

    [TestMethod]
    public async Task EnforcesPerUserConcurrencyAndGlobalCap()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero));
        var limiter = new AgentRequestLimiter(clock);

        var r1 = await limiter.AcquireAsync("u1");
        Assert.AreEqual(AgentLimitStatus.Acquired, r1.Status);
        Assert.IsNotNull(r1.Lease);

        // Same user concurrent request rejected
        var r1Dup = await limiter.AcquireAsync("u1");
        Assert.AreEqual(AgentLimitStatus.ConcurrencyLimited, r1Dup.Status);
        Assert.IsNull(r1Dup.Lease);

        // Fill up to global cap of 4
        var r2 = await limiter.AcquireAsync("u2");
        var r3 = await limiter.AcquireAsync("u3");
        var r4 = await limiter.AcquireAsync("u4");
        Assert.AreEqual(AgentLimitStatus.Acquired, r2.Status);
        Assert.AreEqual(AgentLimitStatus.Acquired, r3.Status);
        Assert.AreEqual(AgentLimitStatus.Acquired, r4.Status);

        var r5 = await limiter.AcquireAsync("u5");
        Assert.AreEqual(AgentLimitStatus.ConcurrencyLimited, r5.Status);

        r1.Lease!.Dispose();
        r2.Lease!.Dispose();
        r3.Lease!.Dispose();
        r4.Lease!.Dispose();

        // After releasing, u5 succeeds
        var r5Retry = await limiter.TryAcquireAsync("u5");
        Assert.IsNotNull(r5Retry);
        r5Retry.Dispose();
    }

    [TestMethod]
    public async Task EnforcesAuthenticatedTwentyPerFifteenMinutesAndResetsAfterWindow()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero));
        var limiter = new AgentRequestLimiter(clock);

        for (var i = 0; i < 20; i++)
        {
            var acquired = await limiter.AcquireAsync("u1");
            Assert.AreEqual(AgentLimitStatus.Acquired, acquired.Status);
            acquired.Lease!.Dispose();
        }

        var limited = await limiter.AcquireAsync("u1");
        Assert.AreEqual(AgentLimitStatus.RateLimited, limited.Status);
        Assert.IsNull(limited.Lease);
        Assert.IsNotNull(limited.RetryAfter);
        Assert.IsTrue(limited.RetryAfter > TimeSpan.FromMinutes(14));

        // Still blocked at 14 minutes.
        clock.Advance(TimeSpan.FromMinutes(14));
        var stillLimited = await limiter.AcquireAsync("u1");
        Assert.AreEqual(AgentLimitStatus.RateLimited, stillLimited.Status);

        // Resets after 15 minutes.
        clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        var afterWindow = await limiter.AcquireAsync("u1");
        Assert.AreEqual(AgentLimitStatus.Acquired, afterWindow.Status);
        afterWindow.Lease!.Dispose();
    }

    [TestMethod]
    public void NormalizesIpv6ToSlash64AndPreservesIpv4AndLoopback()
    {
        Assert.AreEqual("unknown", AgentController.NormalizeIpForRateLimit(null));
        Assert.AreEqual("203.0.113.10", AgentController.NormalizeIpForRateLimit(IPAddress.Parse("203.0.113.10")));
        Assert.AreEqual("203.0.113.10", AgentController.NormalizeIpForRateLimit(IPAddress.Parse("::ffff:203.0.113.10")));
        Assert.AreEqual("::1", AgentController.NormalizeIpForRateLimit(IPAddress.IPv6Loopback));

        var key1 = AgentController.NormalizeIpForRateLimit(IPAddress.Parse("2001:db8:abcd:12::1"));
        var key2 = AgentController.NormalizeIpForRateLimit(IPAddress.Parse("2001:db8:abcd:12:ffff:eeee:dddd:cccc"));
        var otherSubnet = AgentController.NormalizeIpForRateLimit(IPAddress.Parse("2001:db8:abcd:13::1"));

        Assert.AreEqual("2001:db8:abcd:12::/64", key1);
        Assert.AreEqual(key1, key2);
        Assert.AreNotEqual(key1, otherSubnet);
    }

    [TestMethod]
    public async Task EnforcesAnonymousFourPerFifteenMinutesPerIpEvenAcrossDifferentSessionCookies()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero));
        var limiter = new AgentRequestLimiter(clock);

        for (var i = 0; i < 4; i++)
        {
            var acquired = await limiter.AcquireAsync($"anon:cookie-{i}", "ip:203.0.113.10", isAnonymous: true);
            Assert.AreEqual(AgentLimitStatus.Acquired, acquired.Status);
            acquired.Lease!.Dispose();
        }

        var blocked = await limiter.AcquireAsync("anon:cookie-4", "ip:203.0.113.10", isAnonymous: true);
        Assert.AreEqual(AgentLimitStatus.RateLimited, blocked.Status);
        Assert.IsNotNull(blocked.RetryAfter);
        Assert.IsTrue(blocked.RetryAfter > TimeSpan.FromMinutes(14));

        // Different IP is unaffected.
        var otherIp = await limiter.AcquireAsync("anon:other", "ip:203.0.113.11", isAnonymous: true);
        Assert.AreEqual(AgentLimitStatus.Acquired, otherIp.Status);
        otherIp.Lease!.Dispose();

        // After 15 minutes + 1 second, the first IP can ask again.
        clock.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(1));
        var afterWindow = await limiter.AcquireAsync("anon:cookie-5", "ip:203.0.113.10", isAnonymous: true);
        Assert.AreEqual(AgentLimitStatus.Acquired, afterWindow.Status);
        afterWindow.Lease!.Dispose();
    }

    [TestMethod]
    public async Task EnforcesAnonymousGlobalFortyPerFifteenMinutesWithoutBlockingAuthenticatedUsers()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero));
        var limiter = new AgentRequestLimiter(clock);

        for (var i = 0; i < 40; i++)
        {
            var acquired = await limiter.AcquireAsync($"anon:u-{i}", $"ip:198.51.100.{i + 1}", isAnonymous: true);
            Assert.AreEqual(AgentLimitStatus.Acquired, acquired.Status);
            acquired.Lease!.Dispose();
        }

        // 41st anonymous request from a brand new IP hits the global anonymous cap.
        var blocked = await limiter.AcquireAsync("anon:u-40", "ip:198.51.100.200", isAnonymous: true);
        Assert.AreEqual(AgentLimitStatus.AnonymousGlobalRateLimited, blocked.Status);
        Assert.IsNotNull(blocked.RetryAfter);

        // Authenticated user is completely unaffected by anonymous global budget exhaustion.
        var auth = await limiter.AcquireAsync("auth-user-1", "auth-user-1", isAnonymous: false);
        Assert.AreEqual(AgentLimitStatus.Acquired, auth.Status);
        auth.Lease!.Dispose();
    }

    [TestMethod]
    public async Task CapsAnonymousConcurrencyAtTwoSlotsAndReservesRemainingTwoForAuthenticatedUsers()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero));
        var limiter = new AgentRequestLimiter(clock);

        var a1 = await limiter.AcquireAsync("anon:1", "ip:192.0.2.1", isAnonymous: true);
        var a2 = await limiter.AcquireAsync("anon:2", "ip:192.0.2.2", isAnonymous: true);
        Assert.AreEqual(AgentLimitStatus.Acquired, a1.Status);
        Assert.AreEqual(AgentLimitStatus.Acquired, a2.Status);

        // 3rd concurrent anonymous request is rejected even though global slots are only 2/4 used.
        var a3 = await limiter.AcquireAsync("anon:3", "ip:192.0.2.3", isAnonymous: true);
        Assert.AreEqual(AgentLimitStatus.ConcurrencyLimited, a3.Status);

        // Authenticated users can still acquire the 2 reserved slots.
        var u1 = await limiter.AcquireAsync("u1", "u1", isAnonymous: false);
        var u2 = await limiter.AcquireAsync("u2", "u2", isAnonymous: false);
        Assert.AreEqual(AgentLimitStatus.Acquired, u1.Status);
        Assert.AreEqual(AgentLimitStatus.Acquired, u2.Status);

        a1.Lease!.Dispose();
        a2.Lease!.Dispose();
        u1.Lease!.Dispose();
        u2.Lease!.Dispose();

        // After releasing, another anonymous visitor can acquire.
        var a3Retry = await limiter.AcquireAsync("anon:3", "ip:192.0.2.3", isAnonymous: true);
        Assert.AreEqual(AgentLimitStatus.Acquired, a3Retry.Status);
        a3Retry.Lease!.Dispose();
    }
}
