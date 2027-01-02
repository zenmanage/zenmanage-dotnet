using Microsoft.Extensions.Caching.Distributed;

namespace Zenmanage.AspNetCore;

/// <summary>
/// Extension methods for configuring the SDK in an ASP.NET Core application.
/// </summary>
public static class ConfigBuilderExtensions
{
    /// <summary>
    /// Keeps the rules in the application's <see cref="IDistributedCache"/>, such as Redis, in place of a
    /// <see cref="Caching.CacheBackend"/>.
    /// </summary>
    /// <param name="builder">The configuration builder.</param>
    /// <param name="cache">The distributed cache the application registered.</param>
    /// <param name="keyPrefix">Goes in front of the key of the rules. None unless set.</param>
    /// <returns>The same builder.</returns>
    /// <example>
    /// <code>
    /// builder.Services.AddZenmanage((services, options) => options
    ///     .WithEnvironmentToken("srv_your_server_key_here")
    ///     .WithDistributedCache(services.GetRequiredService&lt;IDistributedCache&gt;()));
    /// </code>
    /// </example>
    public static ConfigBuilder WithDistributedCache(this ConfigBuilder builder, IDistributedCache cache, string keyPrefix = "")
        => builder.WithCache(new DistributedRulesCache(cache, keyPrefix));
}
