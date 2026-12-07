using System.Diagnostics.CodeAnalysis;
using Aiursoft.HowToCookViewer.Entities;
using Aiursoft.WebTools;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.HowToCookViewer.Services;

/// <summary>
/// In-memory cache of recipe embedding vectors for fast cosine-similarity search.
/// Each recipe may have multiple embeddings: the original Chinese embedding on Recipe,
/// plus one per localized language on LocalizedRecipe. At search time the best-matching
/// language is used per recipe — no language detection needed.
/// Loaded at startup and refreshed periodically via RefreshEmbeddingCacheJob.
/// </summary>
[ExcludeFromCodeCoverage]
public class RecipeEmbeddingCache(ILogger<RecipeEmbeddingCache> logger)
{
    private Dictionary<int, List<float[]>> _cache = [];
    private readonly Lock _lock = new();
    private readonly Lock _queryLocksSync = new();
    private readonly Dictionary<string, KeyedLockEntry> _queryLocks = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _trimLock = new(1, 1);
    private const int MaxEntries = 10_000;

    public int Count
    {
        get { lock (_lock) return _cache.Count; }
    }

    /// <summary>Returns a snapshot of the current cache for search.</summary>
    public Dictionary<int, List<float[]>> Snapshot()
    {
        lock (_lock)
        {
            var copy = new Dictionary<int, List<float[]>>(_cache.Count);
            foreach (var (key, list) in _cache)
            {
                copy[key] = new List<float[]>(list);
            }
            return copy;
        }
    }

    /// <summary>
    /// Acquires a per-query-hash lock so concurrent identical searches compute and persist
    /// the query embedding once instead of racing into a duplicate-key database error.
    /// </summary>
    public async Task<IDisposable> AcquireQueryLockAsync(string cacheKey, CancellationToken ct)
    {
        KeyedLockEntry entry;
        lock (_queryLocksSync)
        {
            if (!_queryLocks.TryGetValue(cacheKey, out entry!))
            {
                entry = new KeyedLockEntry();
                _queryLocks[cacheKey] = entry;
            }

            entry.RefCount++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(ct);
        }
        catch
        {
            ReleaseQueryLockReference(cacheKey, entry);
            throw;
        }

        return new QueryLockLease(this, cacheKey, entry);
    }

    /// <summary>
    /// Acquires a lock for trimming the SearchEmbeddings LRU cache so concurrent trims
    /// do not race to delete the same oldest rows.
    /// </summary>
    public async Task<IDisposable> AcquireTrimLockAsync(CancellationToken ct)
    {
        await _trimLock.WaitAsync(ct);
        return new SemaphoreLease(_trimLock);
    }

    private void ReleaseQueryLockReference(string cacheKey, KeyedLockEntry entry)
    {
        lock (_queryLocksSync)
        {
            entry.RefCount--;
            if (entry.RefCount == 0)
            {
                _queryLocks.Remove(cacheKey);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class KeyedLockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount;
    }

    private sealed class QueryLockLease(RecipeEmbeddingCache owner, string cacheKey, KeyedLockEntry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            entry.Semaphore.Release();
            owner.ReleaseQueryLockReference(cacheKey, entry);
        }
    }

    private sealed class SemaphoreLease(SemaphoreSlim semaphore) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            semaphore.Release();
        }
    }

    public async Task LoadAsync(TemplateDbContext db)
    {
        var newCache = new Dictionary<int, List<float[]>>();

        // Load Chinese embeddings from Recipe table.
        var chineseEmbeddings = await db.Recipes
            .AsNoTracking()
            .Where(r => r.Embedding != null)
            .Select(r => new { r.Id, r.Embedding })
            .ToListAsync();

        foreach (var item in chineseEmbeddings)
        {
            var vector = EmbeddingHelper.Deserialize(item.Embedding!);
            if (vector != null)
            {
                if (!newCache.TryGetValue(item.Id, out var list))
                {
                    list = [];
                    newCache[item.Id] = list;
                }
                list.Add(vector);
            }
            else
            {
                logger.LogWarning(
                    "Failed to deserialize embedding for recipe {RecipeId}: byte length {Length} is not a multiple of 4.",
                    item.Id, item.Embedding!.Length);
            }
        }

        // Load localized embeddings from LocalizedRecipe table.
        var localizedEmbeddings = await db.LocalizedRecipes
            .AsNoTracking()
            .Where(lr => lr.Embedding != null)
            .Select(lr => new { lr.RecipeId, lr.Embedding })
            .ToListAsync();

        foreach (var item in localizedEmbeddings)
        {
            var vector = EmbeddingHelper.Deserialize(item.Embedding!);
            if (vector != null)
            {
                if (!newCache.TryGetValue(item.RecipeId, out var list))
                {
                    list = [];
                    newCache[item.RecipeId] = list;
                }
                list.Add(vector);
            }
        }

        if (newCache.Count > MaxEntries)
        {
            logger.LogWarning(
                "RecipeEmbeddingCache: loaded {Count} entries exceeds MaxEntries ({MaxEntries}), capping.",
                newCache.Count, MaxEntries);
            newCache = newCache.Take(MaxEntries).ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
        }

        lock (_lock)
        {
            _cache = newCache;
        }
    }
}
