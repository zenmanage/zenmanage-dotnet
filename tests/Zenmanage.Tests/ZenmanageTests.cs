using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Zenmanage.Caching;
using Zenmanage.Exceptions;
using Zenmanage.Flagging;
using Zenmanage.Tests.Helpers;

namespace Zenmanage.Tests;

public sealed class ZenmanageTests
{
    [Fact]
    public void Flags_ReturnsFlagManager()
    {
        var sdk = new global::Zenmanage.Zenmanage(ConfigBuilder.Create().WithEnvironmentToken("srv_test").Build());

        Assert.IsAssignableFrom<IFlagManager>(sdk.Flags());
    }

    [Theory]
    [InlineData("cli_test", "client key provided (cli_)")]
    [InlineData("mob_test", "mobile key provided (mob_)")]
    public void Constructor_RejectsClientAndMobileKeys_FromADirectlyCreatedConfig(string token, string expected)
    {
        var httpClientRequested = false;
        var config = new Config(token, HttpClientFactory: () =>
        {
            httpClientRequested = true;
            return new HttpClient();
        });

        var exception = Assert.Throws<ConfigurationException>(() => new global::Zenmanage.Zenmanage(config));

        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
        Assert.False(httpClientRequested);
    }

    [Fact]
    public void Constructor_RejectsServerKey_FromADirectlyCreatedClientConfig()
    {
        var config = new Config("srv_test") { RuntimeEnvironment = RuntimeEnvironment.Client };

        var exception = Assert.Throws<ConfigurationException>(() => new global::Zenmanage.Zenmanage(config));

        Assert.Contains("server key provided (srv_)", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("test_123")]
    public void Constructor_RejectsAnUnknownKey_FromADirectlyCreatedClientConfig(string token)
    {
        var config = new Config(token) { RuntimeEnvironment = RuntimeEnvironment.Client };

        var exception = Assert.Throws<ConfigurationException>(() => new global::Zenmanage.Zenmanage(config));

        Assert.Contains("Expected a client key (cli_...) or a mobile key (mob_...)", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>An app that changes from a server key to a client key must not keep the rules of every flag.</summary>
    [Fact]
    public async Task ServerAndClientMode_DoNotShareSavedRules()
    {
        var cache = new InMemoryCache();
        await cache.SetAsync(RulesCacheKey.For("https://api.zenmanage.com", "srv_test"), ServerRules, 3600);

        using var server = Start("srv_test", RuntimeEnvironment.Server);
        using var client = Start("cli_test", RuntimeEnvironment.Client);

        Assert.Equal("server", (await server.Flags().SingleAsync("who", "default")).AsString());
        Assert.Equal("default", (await client.Flags().SingleAsync("who", "default")).AsString());

        global::Zenmanage.Zenmanage Start(string token, RuntimeEnvironment runtime) => new(
            new Config(token, CustomCache: cache, EnableUsageReporting: false, HttpClientFactory: () => new HttpClient(new NotFound()))
            {
                RuntimeEnvironment = runtime,
            });
    }

    private const string ServerRules = """{"version":"1","flags":[{"version":"1","type":"string","key":"who","name":"Who","target":{"version":"1","value":{"version":"1","value":{"string":"server"}}},"rules":[]}]}""";

    private sealed class NotFound : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }

    [Theory]
    [InlineData("cli_test")]
    [InlineData("mob_test")]
    public void Constructor_AcceptsClientAndMobileKeys_FromADirectlyCreatedClientConfig(string token)
    {
        using var sdk = new global::Zenmanage.Zenmanage(new Config(token) { RuntimeEnvironment = RuntimeEnvironment.Client });

        Assert.NotNull(sdk.Flags());
    }

    [Fact]
    public async Task CustomCache_IsUsedWhenProvided()
    {
        var cache = new InMemoryCache();
        await cache.SetAsync(RulesCacheKey.For("https://api.zenmanage.com", "srv_test"), "{\"version\":\"1\",\"flags\":[]}", 60);

        var sdk = new global::Zenmanage.Zenmanage(
            ConfigBuilder.Create()
                .WithEnvironmentToken("srv_test")
                .WithCache(cache)
                .WithLogger(NullLogger.Instance)
                .Build());

        var flags = await sdk.Flags().AllAsync();

        Assert.Empty(flags);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task SingleAsync_UsesTheDefault_AfterOneRejectedRulesRequest(HttpStatusCode status)
    {
        var handler = new TestHttpMessageHandler(_ => new HttpResponseMessage(status));
        using var sdk = new global::Zenmanage.Zenmanage(
            ConfigBuilder.Create()
                .WithEnvironmentToken("srv_test")
                .WithUsageReporting(false)
                .WithHttpClientFactory(() => new HttpClient(handler))
                .Build());

        var flag = await sdk.Flags().SingleAsync("new-ui", true);

        Assert.True(flag.IsEnabled());
        Assert.Single(handler.Requests);
    }
}