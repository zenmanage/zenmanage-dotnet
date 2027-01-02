using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Distributed;
using Zenmanage.Caching;

namespace Zenmanage.AspNetCore;

/// <summary>
/// Keeps the rules in an <see cref="IDistributedCache"/>, such as Redis, so several processes or servers can share them.
/// </summary>
/// <remarks>
/// The application registers and configures the distributed cache. An error of that cache is thrown, and the SDK then
/// logs a warning and goes on without it.
/// </remarks>
public sealed class DistributedRulesCache : IZenmanageCache
{
    private readonly IDistributedCache cache;
    private readonly string keyPrefix;

    // An IDistributedCache can't list its keys, and the application can have entries of its own in there.
    private readonly ConcurrentDictionary<string, bool> usedKeys = new(StringComparer.Ordinal);

    /// <param name="cache">The distributed cache of the application.</param>
    /// <param name="keyPrefix">Goes in front of every key. None unless set.</param>
    public DistributedRulesCache(IDistributedCache cache, string keyPrefix = "")
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(keyPrefix);
        this.cache = cache;
        this.keyPrefix = keyPrefix;
    }

    /// <inheritdoc/>
    public Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
        => cache.GetStringAsync(Use(key), cancellationToken);

    /// <summary>Saves a value for this many seconds, or with no expiry of its own with 0 or less.</summary>
    public Task SetAsync(string key, string value, int ttlSeconds, CancellationToken cancellationToken = default)
    {
        var options = new DistributedCacheEntryOptions();
        if (ttlSeconds > 0)
        {
            options.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(ttlSeconds);
        }

        return cache.SetStringAsync(Use(key), value, options, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<bool> HasAsync(string key, CancellationToken cancellationToken = default)
        => await cache.GetAsync(Use(key), cancellationToken).ConfigureAwait(false) is not null;

    /// <inheritdoc/>
    public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        => cache.RemoveAsync(keyPrefix + key, cancellationToken);

    /// <summary>
    /// Removes only the entries that this object has read or written. Everything else in the distributed cache stays.
    /// </summary>
    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        foreach (var key in usedKeys.Keys)
        {
            await cache.RemoveAsync(key, cancellationToken).ConfigureAwait(false);
        }
    }

    private string Use(string key)
    {
        var fullKey = keyPrefix + key;
        usedKeys.TryAdd(fullKey, true);
        return fullKey;
    }
}
