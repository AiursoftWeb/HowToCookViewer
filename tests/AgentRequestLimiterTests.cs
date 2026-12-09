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
    public async Task EnforcesPerMinuteRateLimitAndResetsAfterWindow()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero));
        var limiter = new AgentRequestLimiter(clock);

        for (var i = 0; i < 3; i++)
        {
            var acquired = await limiter.AcquireAsync("u1");
            Assert.AreEqual(AgentLimitStatus.Acquired, acquired.Status);
            acquired.Lease!.Dispose();
        }

        var limited = await limiter.AcquireAsync("u1");
        Assert.AreEqual(AgentLimitStatus.RateLimited, limited.Status);

        clock.Advance(TimeSpan.FromSeconds(61));
        var afterWindow = await limiter.AcquireAsync("u1");
        Assert.AreEqual(AgentLimitStatus.Acquired, afterWindow.Status);
        afterWindow.Lease!.Dispose();
    }
}
