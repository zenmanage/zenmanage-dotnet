using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Zenmanage.Api;
using Zenmanage.Caching;
using Zenmanage.Exceptions;
using Zenmanage.Flagging;
using Zenmanage.Internal;
using Zenmanage.Rules;

namespace Zenmanage;

/// <summary>
/// Main entry point for the Zenmanage SDK.
/// </summary>
public sealed class Zenmanage : IZenmanageClient, IAsyncDisposable
{
    private readonly ApiClient apiClient;
    private readonly IFlagManager flagManager;

    public Zenmanage(Config config)
    {
        // A Config created directly skips ConfigBuilder.Build(), so the key is checked here too.
        var isClient = config.RuntimeEnvironment == RuntimeEnvironment.Client;
        if (isClient)
        {
            ConfigBuilder.ValidateEnvironmentToken(config.EnvironmentToken, config.RuntimeEnvironment);
        }
        else
        {
            // Not the whole check: a server Config with a key of an unknown format has always been let through.
            ConfigBuilder.RejectUnsupportedKeyType(config.EnvironmentToken, config.RuntimeEnvironment);
        }

        var logger = config.Logger ?? NullLogger.Instance;
        var cache = CreateCache(config);
        var httpClient = config.HttpClientFactory?.Invoke();
        apiClient = new ApiClient(config.EnvironmentToken, config.ApiEndpoint, logger, config.EnableUsageReporting, httpClient, config.ClientAgent);
        var ruleEngine = new RuleEngine();

        flagManager = new FlagManager(apiClient, cache, ruleEngine, config.CacheTtl, logger, TimeProvider.System, isClient ? RuleStore.ClientCacheKey : RuleStore.CacheKey);
    }

    /// <summary>
    /// Returns the flag manager used for retrieving and evaluating flags.
    /// </summary>
    public IFlagManager Flags() => flagManager;

    /// <summary>
    /// Waits up to 10 seconds for usage reports still being sent, without blocking the thread. The client goes on
    /// working. Call it when the app goes to the background, because the system can end a suspended app without
    /// disposing anything.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled. The reports go on.</exception>
    public Task FlushUsageAsync(CancellationToken cancellationToken = default)
        => apiClient.PendingReports.FlushAsync(apiClient.FlushTimeout, cancellationToken);

    /// <summary>
    /// Waits up to 10 seconds for usage reports still being sent, then releases the client. If the SDK made its own
    /// <see cref="HttpClient"/>, a load of the rules in progress ends, and whoever waits for it gets the old rules or the
    /// defaults. In a browser, which can't block its only thread, this returns at once and the reports go on in the
    /// background.
    /// </summary>
    public void Dispose() => apiClient.Dispose();

    /// <summary>
    /// Like <see cref="Dispose"/>, but without blocking the thread while it waits. Use this one on the UI thread of an
    /// app, and in a browser.
    /// </summary>
    public ValueTask DisposeAsync() => apiClient.DisposeAsync();

    private static IZenmanageCache CreateCache(Config config)
    {
        if (config.CustomCache is not null)
        {
            return config.CustomCache;
        }

        return config.CacheBackend switch
        {
            CacheBackend.Memory => new InMemoryCache(),
            CacheBackend.Null => new NullCache(),
            CacheBackend.Filesystem => new FileSystemCache(config.CacheDirectory ?? throw new ConfigurationException("Cache directory is required for filesystem cache")),
            _ => throw new ConfigurationException($"Invalid cache backend: {config.CacheBackend}")
        };
    }
}