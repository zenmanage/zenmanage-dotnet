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
    public async Task CustomCache_IsUsedWhenProvided()
    {
        var cache = new InMemoryCache();
        await cache.SetAsync("zenmanage_rules_v2", "{\"version\":\"1\",\"flags\":[]}", 60);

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