using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using Xunit.Abstractions;
using Zenmanage.AspNetCore;
using Zenmanage.Caching;
using Zenmanage.Flagging;
using Zenmanage.Tests.Helpers;
using static Zenmanage.Tests.Helpers.RulesFixtures;

namespace Zenmanage.Tests.AspNetCore;

/// <summary>Applications that share their rules through a real Redis, each set up as a server would do it.</summary>
public sealed class RedisRulesCacheTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const string Endpoint = "https://api.example.test";

    // What a cache that fails may cost, and some time for the rest.
    private static readonly TimeSpan CacheLimit = TimeSpan.FromSeconds(10 + 3);

    // Tests can run at the same time on one Redis, so each has an environment of its own.
    private readonly string token = $"srv_test_{Guid.NewGuid():N}";
    private readonly List<ServiceProvider> applications = [];
    private readonly List<string> keys = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var application in applications)
        {
            await application.DisposeAsync();
        }

        if (keys.Count > 0)
        {
            await using var redis = await ConnectAsync();
            await redis.GetDatabase().KeyDeleteAsync(keys.Select(key => (RedisKey)key).ToArray());
        }
    }

    [RedisFact]
    public async Task TwoApplications_ShareOneEntry_AndOnlyTheFirstAsksTheApi()
    {
        var (first, firstApi) = Start("first");
        var (second, secondApi) = Start("second");

        Assert.Equal("first", await Serve(first));
        Assert.Equal("first", await Serve(second));

        Assert.Equal(1, firstApi.Asked);
        Assert.Equal(0, secondApi.Asked);
    }

    [RedisFact]
    public async Task TwoEnvironments_DoNotReadEachOthersRules()
    {
        var (first, _) = Start("first");
        var (second, secondApi) = Start("second", environment: $"{token}_2");

        Assert.Equal("first", await Serve(first));
        Assert.Equal("second", await Serve(second));
        Assert.Equal(1, secondApi.Asked);

        var (third, thirdApi) = Start("third");
        Assert.Equal("first", await Serve(third));
        Assert.Equal(0, thirdApi.Asked);
    }

    [Fact]
    public async Task WhenRedisIsDown_FlagsComeFromTheApi()
    {
        var port = ClosedPort();
        var secret = Guid.NewGuid().ToString("N");
        var logger = new Recorder();
        var (flags, _) = Start("live", configuration: $"127.0.0.1:{port},password={secret}", logger: logger);

        await ServesWithinTheLimit("live", flags);

        Assert.StartsWith("Failed to read the rules from the cache: ", Assert.Single(logger.Warnings), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, string.Join('\n', logger.Entries.Select(entry => $"{entry.Message} {entry.Exception}")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhenRedisNeverAnswers_FlagsComeFromTheApi()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var logger = new Recorder();
        var (flags, _) = Start("live", configuration: $"127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}", logger: logger);
        // Connects, and then hears nothing.
        var connected = silent.AcceptTcpClientAsync();

        await ServesWithinTheLimit("live", flags);

        using var connection = await connected.WaitAsync(Patience);
        Assert.StartsWith("Failed to read the rules from the cache: ", Assert.Single(logger.Warnings), StringComparison.Ordinal);
    }

    [RedisFact]
    public async Task ClearAsync_RemovesTheEntryOfTheSdk_AndLeavesAnotherKeyAlone()
    {
        await using var services = Redis(RedisFactAttribute.Configuration).BuildServiceProvider();
        var store = services.GetRequiredService<IDistributedCache>();
        var cache = new DistributedRulesCache(store);
        var (flags, _) = Start("live", cache: cache);
        var other = $"other:{token}";
        keys.Add(other);
        await store.SetStringAsync(other, "mine");
        Assert.Equal("live", await Serve(flags));
        Assert.NotNull(await store.GetAsync(KeyOf(token)));

        await cache.ClearAsync();

        Assert.Null(await store.GetAsync(KeyOf(token)));
        Assert.Equal("mine", await store.GetStringAsync(other));
    }

    [RedisFact]
    public async Task SavedRules_AreUsedPastTheTtl_WhenTheApiIsDown()
    {
        var (first, _) = Start("saved", ttl: 1);
        Assert.Equal("saved", await Serve(first));
        await Task.Delay(TimeSpan.FromSeconds(1.2));

        var (restarted, api) = Start(null, ttl: 1);

        Assert.Equal("saved", await Serve(restarted));
        Assert.Equal(1, api.Asked);
    }

    [RedisFact]
    public async Task TheEntry_LivesForTheTtlAndThirtyDays_UnderThePrefixAndTheKey()
    {
        var (flags, _) = Start("live", keyPrefix: "my-app:");
        Assert.Equal("live", await Serve(flags));

        await using var redis = await ConnectAsync();
        var lifetime = await redis.GetDatabase().KeyTimeToLiveAsync("my-app:" + KeyOf(token));

        Assert.NotNull(lifetime);
        Assert.InRange(lifetime.Value.TotalSeconds, Ttl + ThirtyDays - 60, Ttl + ThirtyDays);
    }

    private static string KeyOf(string environment) => RulesCacheKey.For(Endpoint, environment);

    private static async Task<ConnectionMultiplexer> ConnectAsync()
        => await ConnectionMultiplexer.ConnectAsync(RedisFactAttribute.Configuration);

    private static IServiceCollection Redis(string configuration)
        => new ServiceCollection().AddStackExchangeRedisCache(options => options.Configuration = configuration);

    private static int ClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task ServesWithinTheLimit(string expected, IFlagManager flags)
    {
        var clock = Stopwatch.StartNew();
        var value = (await flags.SingleAsync("flag", Default).WaitAsync(CacheLimit)).AsString();
        output.WriteLine($"The first evaluation took {clock.Elapsed.TotalSeconds:0.0} seconds");
        Assert.Equal(expected, value);

        clock.Restart();
        Assert.Equal(expected, await Serve(flags));
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(1));
    }

    /// <summary>An application with an API that has this value for the flag, or that is down without one.</summary>
    private (IFlagManager Flags, Api Api) Start(
        string? value,
        string? environment = null,
        int ttl = Ttl,
        string? configuration = null,
        string keyPrefix = "",
        IZenmanageCache? cache = null,
        ILogger<global::Zenmanage.Zenmanage>? logger = null)
    {
        environment ??= token;
        if (configuration is null)
        {
            keys.Add(keyPrefix + KeyOf(environment));
        }

        var api = new Api(value);
        var services = Redis(configuration ?? RedisFactAttribute.Configuration);
        if (logger is not null)
        {
            services.AddSingleton(logger);
        }

        services.AddZenmanage((provider, options) =>
        {
            options
                .WithEnvironmentToken(environment)
                .WithApiEndpoint(Endpoint)
                .WithCacheTtl(ttl)
                .WithUsageReporting(false)
                .WithHttpClientFactory(() => new HttpClient(api.Handler));
            _ = cache is null
                ? options.WithDistributedCache(provider.GetRequiredService<IDistributedCache>(), keyPrefix)
                : options.WithCache(cache);
        });
        var application = services.BuildServiceProvider();
        applications.Add(application);
        return (application.GetRequiredService<IZenmanageClient>().Flags(), api);
    }

    private sealed class Api
    {
        private int asked;

        public Api(string? value) => Handler = new TestHttpMessageHandler(request =>
        {
            if (request.RequestUri!.Host == "cdn.example.test")
            {
                return TestHttpMessageHandler.Json(Entry(value!));
            }

            Interlocked.Increment(ref asked);
            // A 403 isn't tried again.
            return value is null
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : TestHttpMessageHandler.Json("""{"data":{"cdn":"https://cdn.example.test","path":"/flags.json"}}""");
        });

        public TestHttpMessageHandler Handler { get; }

        /// <summary>How often the application asked for the rules.</summary>
        public int Asked => Volatile.Read(ref asked);
    }

    /// <summary>What the client logs.</summary>
    private sealed class Recorder : ILogger<global::Zenmanage.Zenmanage>
    {
        private readonly Helpers.Recorder recorder = new();

        public string[] Warnings => recorder.Warnings;

        public IEnumerable<(LogLevel Level, string Message, Exception? Exception)> Entries => recorder.Entries;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => recorder.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => recorder.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => recorder.Log(logLevel, eventId, state, exception, formatter);
    }
}
