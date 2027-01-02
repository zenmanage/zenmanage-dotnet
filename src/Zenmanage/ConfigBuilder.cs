using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Zenmanage.Caching;
using Zenmanage.Exceptions;

namespace Zenmanage;

/// <summary>
/// Fluent builder for constructing validated <see cref="Config"/> instances.
/// </summary>
public sealed class ConfigBuilder
{
    private const string ServerKeyPrefix = "srv_";
    private const string ClientKeyPrefix = "cli_";
    private const string MobileKeyPrefix = "mob_";

    private string? environmentToken;
    private int cacheTtl = 3600;
    private CacheBackend cacheBackend = CacheBackend.Memory;
    private string? cacheDirectory;
    private bool enableUsageReporting = true;
    private string apiEndpoint = "https://api.zenmanage.com";
    private ILogger logger = NullLogger.Instance;
    private IZenmanageCache? customCache;
    private Func<HttpClient>? httpClientFactory;
    private string? clientAgent;
    private RuntimeEnvironment runtimeEnvironment = RuntimeEnvironment.Server;

    private ConfigBuilder()
    {
    }

    /// <summary>
    /// Creates a new empty builder.
    /// </summary>
    public static ConfigBuilder Create() => new();

    /// <summary>
    /// Creates a builder from supported environment variables.
    /// </summary>
    public static ConfigBuilder FromEnvironment()
    {
        var builder = new ConfigBuilder();

        var token = Environment.GetEnvironmentVariable("ZENMANAGE_ENVIRONMENT_TOKEN");
        if (!string.IsNullOrWhiteSpace(token))
        {
            builder.WithEnvironmentToken(token);
        }

        if (int.TryParse(Environment.GetEnvironmentVariable("ZENMANAGE_CACHE_TTL"), out var ttl))
        {
            builder.WithCacheTtl(ttl);
        }

        var backend = Environment.GetEnvironmentVariable("ZENMANAGE_CACHE_BACKEND");
        if (!string.IsNullOrWhiteSpace(backend) && Enum.TryParse<CacheBackend>(backend, true, out var parsedBackend))
        {
            builder.WithCacheBackend(parsedBackend);
        }

        var directory = Environment.GetEnvironmentVariable("ZENMANAGE_CACHE_DIR");
        if (!string.IsNullOrWhiteSpace(directory))
        {
            builder.WithCacheDirectory(directory);
        }

        var reporting = Environment.GetEnvironmentVariable("ZENMANAGE_ENABLE_USAGE_REPORTING");
        if (!string.IsNullOrWhiteSpace(reporting))
        {
            if (bool.TryParse(reporting, out var parsedReporting))
            {
                builder.WithUsageReporting(parsedReporting);
            }
            else if (reporting == "1")
            {
                builder.WithUsageReporting(true);
            }
            else if (reporting == "0")
            {
                builder.WithUsageReporting(false);
            }
        }

        var endpoint = Environment.GetEnvironmentVariable("ZENMANAGE_API_ENDPOINT");
        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            builder.WithApiEndpoint(endpoint);
        }

        return builder;
    }

    public ConfigBuilder WithEnvironmentToken(string token)
    {
        environmentToken = token;
        return this;
    }

    /// <summary>
    /// How many seconds rules are used before they are loaded again, 3600 unless set. With 0, rules in memory never
    /// expire by themselves, and a new process asks the API first.
    /// </summary>
    public ConfigBuilder WithCacheTtl(int ttl)
    {
        cacheTtl = ttl;
        return this;
    }

    public ConfigBuilder WithCacheBackend(CacheBackend backend)
    {
        cacheBackend = backend;
        return this;
    }

    public ConfigBuilder WithCacheDirectory(string directory)
    {
        cacheDirectory = directory;
        return this;
    }

    public ConfigBuilder WithUsageReporting(bool enabled)
    {
        enableUsageReporting = enabled;
        return this;
    }

    public ConfigBuilder WithApiEndpoint(string endpoint)
    {
        apiEndpoint = endpoint;
        return this;
    }

    public ConfigBuilder WithLogger(ILogger customLogger)
    {
        logger = customLogger ?? NullLogger.Instance;
        return this;
    }

    /// <summary>Uses a cache of your own in place of a <see cref="CacheBackend"/>. See <see cref="IZenmanageCache"/> for what it gets.</summary>
    public ConfigBuilder WithCache(IZenmanageCache cache)
    {
        customCache = cache;
        return this;
    }

    public ConfigBuilder WithHttpClientFactory(Func<HttpClient> factory)
    {
        httpClientFactory = factory;
        return this;
    }

    /// <summary>
    /// Says where the application runs, which decides the keys the SDK takes. Use
    /// <see cref="RuntimeEnvironment.Client"/> for an app that runs on a user's device, with a client or mobile key.
    /// </summary>
    public ConfigBuilder WithRuntimeEnvironment(RuntimeEnvironment runtime)
    {
        runtimeEnvironment = runtime;
        return this;
    }

    public ConfigBuilder WithClientAgent(string agent)
    {
        clientAgent = agent;
        return this;
    }

    /// <summary>
    /// Validates and builds the configuration.
    /// </summary>
    public Config Build()
    {
        if (string.IsNullOrWhiteSpace(environmentToken))
        {
            throw new ConfigurationException("Environment token is required");
        }

        ValidateEnvironmentToken(environmentToken, runtimeEnvironment);

        if (cacheBackend == CacheBackend.Filesystem && customCache is null && string.IsNullOrWhiteSpace(cacheDirectory))
        {
            throw new ConfigurationException("Cache directory is required for filesystem cache");
        }

        if (cacheTtl < 0)
        {
            throw new ConfigurationException("Cache TTL must be greater than or equal to 0");
        }

        return new Config(
            EnvironmentToken: environmentToken,
            CacheTtl: cacheTtl,
            CacheBackend: cacheBackend,
            CacheDirectory: cacheDirectory,
            EnableUsageReporting: enableUsageReporting,
            ApiEndpoint: apiEndpoint,
            Logger: logger,
            CustomCache: customCache,
            HttpClientFactory: httpClientFactory,
            ClientAgent: clientAgent)
        {
            RuntimeEnvironment = runtimeEnvironment,
        };
    }

    /// <summary>
    /// Throws for a key of a known type that doesn't fit where the application runs. The message never has the key.
    /// </summary>
    internal static void RejectUnsupportedKeyType(string? token, RuntimeEnvironment runtime)
    {
        var (keyType, prefix) = token switch
        {
            _ when HasPrefix(token, ServerKeyPrefix) => ("server", ServerKeyPrefix),
            _ when HasPrefix(token, ClientKeyPrefix) => ("client", ClientKeyPrefix),
            _ when HasPrefix(token, MobileKeyPrefix) => ("mobile", MobileKeyPrefix),
            _ => (null, null),
        };

        var isClient = runtime == RuntimeEnvironment.Client;
        var isServerKey = prefix == ServerKeyPrefix;
        var fits = isClient ? !isServerKey : isServerKey;
        if (keyType is null || fits)
        {
            return;
        }

        throw new ConfigurationException(isClient
            ? $"Unsupported key type for a client app: {keyType} key provided ({prefix}). Use a client key ({ClientKeyPrefix}...) or a mobile key ({MobileKeyPrefix}...). Anyone who has the app can extract the key."
            : $"Unsupported key type for a server app: {keyType} key provided ({prefix}). Use a server key ({ServerKeyPrefix}...), or set RuntimeEnvironment.Client if the app runs on a user's device.");
    }

    /// <summary>Throws for any key that doesn't fit where the application runs, one of an unknown format included.</summary>
    internal static void ValidateEnvironmentToken(string? token, RuntimeEnvironment runtime)
    {
        RejectUnsupportedKeyType(token, runtime);

        var isClient = runtime == RuntimeEnvironment.Client;
        var isKnown = isClient
            ? HasPrefix(token, ClientKeyPrefix) || HasPrefix(token, MobileKeyPrefix)
            : HasPrefix(token, ServerKeyPrefix);
        if (!isKnown)
        {
            throw new ConfigurationException(isClient
                ? $"Invalid environment token format. Expected a client key ({ClientKeyPrefix}...) or a mobile key ({MobileKeyPrefix}...)."
                : $"Invalid environment token format. Expected a server key ({ServerKeyPrefix}...).");
        }
    }

    private static bool HasPrefix(string? token, string prefix)
        => token?.StartsWith(prefix, StringComparison.Ordinal) == true;
}
