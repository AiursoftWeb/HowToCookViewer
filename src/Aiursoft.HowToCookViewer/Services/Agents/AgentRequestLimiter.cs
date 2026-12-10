namespace Aiursoft.HowToCookViewer.Services.Agents;

public enum AgentLimitStatus
{
    Acquired,
    RateLimited,
    ConcurrencyLimited,
    AnonymousGlobalRateLimited
}

public sealed record AgentLimitResult(
    AgentLimitStatus Status,
    AgentRequestLimiter.Lease? Lease,
    TimeSpan? RetryAfter = null);

/// <summary>
/// Process-local concurrency and sliding-window rate limits for authenticated and anonymous visitors.
/// Authenticated users: up to 20 starts per 15 minutes per user, sharing up to 4 global concurrent slots.
/// Anonymous visitors: up to 4 starts per 15 minutes per IP/prefix, 40 starts per 15 minutes site-wide,
/// and at most 2 of the 4 global concurrent slots so authenticated users retain reserved capacity.
/// </summary>
public sealed class AgentRequestLimiter(TimeProvider? timeProvider = null)
{
    public const int MaxGlobalConcurrency = 4;
    public const int MaxAnonymousConcurrency = 2;
    public const int AuthenticatedRateLimit = 20;
    public static readonly TimeSpan AuthenticatedWindow = TimeSpan.FromMinutes(15);
    public const int AnonymousPerIpRateLimit = 4;
    public const int AnonymousGlobalRateLimit = 40;
    public static readonly TimeSpan AnonymousWindow = TimeSpan.FromMinutes(15);

    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly object sync = new();
    private readonly HashSet<string> inFlightOwners = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<DateTimeOffset>> authenticatedStarts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<DateTimeOffset>> anonymousIpStarts = new(StringComparer.Ordinal);
    private readonly Queue<DateTimeOffset> anonymousGlobalStarts = new();
    private int active;
    private int anonymousActive;

    public ValueTask<AgentLimitResult> AcquireAsync(string userKey, CancellationToken cancellationToken = default) =>
        AcquireAsync(userKey, userKey, isAnonymous: false, cancellationToken);

    public ValueTask<AgentLimitResult> AcquireAsync(
        string ownerKey,
        string rateLimitKey,
        bool isAnonymous,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(rateLimitKey);

        lock (sync)
        {
            var now = clock.GetUtcNow();
            Prune(now);

            if (inFlightOwners.Contains(ownerKey) ||
                active >= MaxGlobalConcurrency ||
                (isAnonymous && anonymousActive >= MaxAnonymousConcurrency))
            {
                return ValueTask.FromResult(new AgentLimitResult(AgentLimitStatus.ConcurrencyLimited, null));
            }

            if (isAnonymous)
            {
                if (anonymousIpStarts.TryGetValue(rateLimitKey, out var ipStarts) &&
                    ipStarts.Count >= AnonymousPerIpRateLimit)
                {
                    return ValueTask.FromResult(new AgentLimitResult(
                        AgentLimitStatus.RateLimited,
                        null,
                        ComputeRetryAfter(now, ipStarts.Peek(), AnonymousWindow)));
                }

                if (anonymousGlobalStarts.Count >= AnonymousGlobalRateLimit)
                {
                    return ValueTask.FromResult(new AgentLimitResult(
                        AgentLimitStatus.AnonymousGlobalRateLimited,
                        null,
                        ComputeRetryAfter(now, anonymousGlobalStarts.Peek(), AnonymousWindow)));
                }

                if (ipStarts is null)
                {
                    ipStarts = new Queue<DateTimeOffset>();
                    anonymousIpStarts[rateLimitKey] = ipStarts;
                }

                ipStarts.Enqueue(now);
                anonymousGlobalStarts.Enqueue(now);
                anonymousActive++;
            }
            else
            {
                if (authenticatedStarts.TryGetValue(rateLimitKey, out var userStarts) &&
                    userStarts.Count >= AuthenticatedRateLimit)
                {
                    return ValueTask.FromResult(new AgentLimitResult(
                        AgentLimitStatus.RateLimited,
                        null,
                        ComputeRetryAfter(now, userStarts.Peek(), AuthenticatedWindow)));
                }

                if (userStarts is null)
                {
                    userStarts = new Queue<DateTimeOffset>();
                    authenticatedStarts[rateLimitKey] = userStarts;
                }

                userStarts.Enqueue(now);
            }

            inFlightOwners.Add(ownerKey);
            active++;
            return ValueTask.FromResult(new AgentLimitResult(
                AgentLimitStatus.Acquired,
                new Lease(() => Release(ownerKey, isAnonymous))));
        }
    }

    public async ValueTask<Lease?> TryAcquireAsync(string userKey, CancellationToken cancellationToken = default) =>
        (await AcquireAsync(userKey, cancellationToken)).Lease;

    private void Prune(DateTimeOffset now)
    {
        PruneMap(authenticatedStarts, now, AuthenticatedWindow);
        PruneMap(anonymousIpStarts, now, AnonymousWindow);
        while (anonymousGlobalStarts.TryPeek(out var started) && now - started >= AnonymousWindow)
            anonymousGlobalStarts.Dequeue();
    }

    private static void PruneMap(
        Dictionary<string, Queue<DateTimeOffset>> map,
        DateTimeOffset now,
        TimeSpan window)
    {
        foreach (var pair in map.ToArray())
        {
            while (pair.Value.TryPeek(out var started) && now - started >= window)
                pair.Value.Dequeue();
            if (pair.Value.Count == 0)
                map.Remove(pair.Key);
        }
    }

    private static TimeSpan ComputeRetryAfter(DateTimeOffset now, DateTimeOffset oldestStart, TimeSpan window)
    {
        var remaining = window - (now - oldestStart);
        return remaining > TimeSpan.FromSeconds(1) ? remaining : TimeSpan.FromSeconds(1);
    }

    private void Release(string ownerKey, bool isAnonymous)
    {
        lock (sync)
        {
            inFlightOwners.Remove(ownerKey);
            active--;
            if (isAnonymous) anonymousActive--;
        }
    }

    public sealed class Lease(Action release) : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) release();
        }
    }
}
