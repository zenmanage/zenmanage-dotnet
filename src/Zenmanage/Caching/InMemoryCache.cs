using System.Collections.Concurrent;

namespace Zenmanage.Caching;

/// <summary>
/// In-memory cache suitable for most applications and serverless workloads.
/// </summary>
public sealed class InMemoryCache : IZenmanageCache
{
    private readonly ConcurrentDictionary<string, CacheItem> cache = new();
    private readonly TimeProvider time;

    public InMemoryCache()
        : this(TimeProvider.System)
    {
    }

    /// <summary>With another clock, for tests.</summary>
    internal InMemoryCache(TimeProvider time) => this.time = time;

    public Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!cache.TryGetValue(key, out var item))
        {
            return Task.FromResult<string?>(null);
        }

        if (item.IsExpired(time.GetUtcNow()))
        {
            // Only this item: another thread may have just replaced it.
            cache.TryRemove(KeyValuePair.Create(key, item));
            return Task.FromResult<string?>(null);
        }

        return Task.FromResult<string?>(item.Value);
    }

    public Task SetAsync(string key, string value, int ttlSeconds, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        cache[key] = CacheItem.For(value, ttlSeconds, time.GetUtcNow());
        return Task.CompletedTask;
    }

    public async Task<bool> HasAsync(string key, CancellationToken cancellationToken = default)
        => await GetAsync(key, cancellationToken).ConfigureAwait(false) is not null;

    public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        cache.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        cache.Clear();
        return Task.CompletedTask;
    }
}