using Zenmanage.Caching;
using Microsoft.Extensions.Logging;

namespace Zenmanage;

/// <summary>
/// Immutable runtime configuration for the Zenmanage SDK.
/// </summary>
public sealed record Config(
    string EnvironmentToken,
    int CacheTtl = 3600,
    CacheBackend CacheBackend = CacheBackend.Memory,
    string? CacheDirectory = null,
    bool EnableUsageReporting = true,
    string ApiEndpoint = "https://api.zenmanage.com",
    ILogger? Logger = null,
    IZenmanageCache? CustomCache = null,
    Func<HttpClient>? HttpClientFactory = null,
    string? ClientAgent = null)
{
    /// <summary>Where the application runs, which decides the keys the SDK takes. <see cref="RuntimeEnvironment.Server"/> unless set.</summary>
    /// <remarks>Not a constructor parameter, because a new one would break callers compiled against the old constructor.</remarks>
    public RuntimeEnvironment RuntimeEnvironment { get; init; } = RuntimeEnvironment.Server;
}
