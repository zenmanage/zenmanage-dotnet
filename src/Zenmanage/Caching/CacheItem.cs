namespace Zenmanage.Caching;

internal sealed record CacheItem(string Value, DateTimeOffset? ExpiresAt)
{
    /// <summary>An item that is good for this many seconds from now, or forever with 0 or less.</summary>
    public static CacheItem For(string value, int ttlSeconds, DateTimeOffset now)
    {
        if (ttlSeconds <= 0)
        {
            return new CacheItem(value, null);
        }

        var ttl = TimeSpan.FromSeconds(ttlSeconds);
        return new CacheItem(value, ttl < DateTimeOffset.MaxValue - now ? now + ttl : DateTimeOffset.MaxValue);
    }

    public bool IsExpired(DateTimeOffset now) => ExpiresAt is not null && ExpiresAt <= now;
}
