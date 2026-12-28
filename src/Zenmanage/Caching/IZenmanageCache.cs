namespace Zenmanage.Caching;

/// <summary>
/// Abstraction for rule caching.
/// </summary>
/// <remarks>
/// <para>
/// The SDK keeps the rules for 30 days longer than the configured cache TTL, for an application that restarts while the
/// API can't be reached, and <see cref="SetAsync"/> gets that longer time. A cache doesn't have to check how old the
/// rules are, because the entry says when they were requested. Memcached reads more than 30 days as a date and drops
/// the entry at once, so pass it the current Unix time plus <c>ttlSeconds</c>.
/// </para>
/// <para>
/// If a cache throws, or takes longer than 10 seconds, the SDK logs a warning and goes on without it. The token it gets
/// is cancelled after those 10 seconds. It is not the token of a caller, because callers share a load. A cache that
/// blocks its thread instead of returning a task can't be stopped, so give it a time limit of its own. The calls are
/// made on the thread pool, without the <c>AsyncLocal</c> values of the caller, such as the current <c>HttpContext</c>.
/// </para>
/// <para>
/// A cache may evaluate a flag while the rules are being loaded: it gets the old rules, or the default. If it calls
/// <c>RefreshRulesAsync()</c> then, that throws. The SDK recognizes such a call by the <see cref="ExecutionContext"/>. A
/// cache must not wait for one that it makes where that doesn't flow, such as on a thread of its own.
/// </para>
/// </remarks>
public interface IZenmanageCache
{
    Task<string?> GetAsync(string key, CancellationToken cancellationToken = default);

    Task SetAsync(string key, string value, int ttlSeconds, CancellationToken cancellationToken = default);

    Task<bool> HasAsync(string key, CancellationToken cancellationToken = default);

    Task DeleteAsync(string key, CancellationToken cancellationToken = default);

    Task ClearAsync(CancellationToken cancellationToken = default);
}
