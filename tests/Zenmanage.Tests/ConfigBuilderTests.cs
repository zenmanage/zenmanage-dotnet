using Zenmanage.Caching;
using Zenmanage.Exceptions;

namespace Zenmanage.Tests;

public sealed class ConfigBuilderTests
{
    [Fact]
    public void Build_Throws_WhenEnvironmentTokenIsMissing()
    {
        var builder = ConfigBuilder.Create();

        var exception = Assert.Throws<ConfigurationException>(() => builder.Build());

        Assert.Equal("Environment token is required", exception.Message);
    }

    [Fact]
    public void Build_UsesExpectedDefaults()
    {
        var config = ConfigBuilder.Create()
            .WithEnvironmentToken("srv_test_123")
            .Build();

        Assert.Equal("srv_test_123", config.EnvironmentToken);
        Assert.Equal(3600, config.CacheTtl);
        Assert.Equal(CacheBackend.Memory, config.CacheBackend);
        Assert.True(config.EnableUsageReporting);
        Assert.Equal("https://api.zenmanage.com", config.ApiEndpoint);
        Assert.NotNull(config.Logger);
    }

    [Fact]
    public void Build_RequiresDirectory_ForFilesystemCache()
    {
        var builder = ConfigBuilder.Create()
            .WithEnvironmentToken("srv_test_123")
            .WithCacheBackend(CacheBackend.Filesystem);

        var exception = Assert.Throws<ConfigurationException>(() => builder.Build());

        Assert.Equal("Cache directory is required for filesystem cache", exception.Message);
    }

    [Theory]
    [InlineData("cli_test_123", "client key provided (cli_)")]
    [InlineData("mob_test_123", "mobile key provided (mob_)")]
    public void Build_RejectsClientAndMobileKeys(string token, string expected)
    {
        var builder = ConfigBuilder.Create().WithEnvironmentToken(token);

        var exception = Assert.Throws<ConfigurationException>(() => builder.Build());

        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
        Assert.Contains("Use a server key (srv_...)", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(token, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("test_123")]
    [InlineData("SRV_test_123")]
    public void Build_RejectsUnknownKeyFormat(string token)
    {
        var builder = ConfigBuilder.Create().WithEnvironmentToken(token);

        var exception = Assert.Throws<ConfigurationException>(() => builder.Build());

        Assert.Equal("Invalid environment token format. Expected a server key (srv_...).", exception.Message);
    }

    [Fact]
    public void FromEnvironment_ReadsSupportedVariables()
    {
        Environment.SetEnvironmentVariable("ZENMANAGE_ENVIRONMENT_TOKEN", "srv_env_test");
        Environment.SetEnvironmentVariable("ZENMANAGE_CACHE_TTL", "1800");
        Environment.SetEnvironmentVariable("ZENMANAGE_CACHE_BACKEND", "Null");
        Environment.SetEnvironmentVariable("ZENMANAGE_ENABLE_USAGE_REPORTING", "false");
        Environment.SetEnvironmentVariable("ZENMANAGE_API_ENDPOINT", "https://env.api.example");

        try
        {
            var config = ConfigBuilder.FromEnvironment().Build();

            Assert.Equal("srv_env_test", config.EnvironmentToken);
            Assert.Equal(1800, config.CacheTtl);
            Assert.Equal(CacheBackend.Null, config.CacheBackend);
            Assert.False(config.EnableUsageReporting);
            Assert.Equal("https://env.api.example", config.ApiEndpoint);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ZENMANAGE_ENVIRONMENT_TOKEN", null);
            Environment.SetEnvironmentVariable("ZENMANAGE_CACHE_TTL", null);
            Environment.SetEnvironmentVariable("ZENMANAGE_CACHE_BACKEND", null);
            Environment.SetEnvironmentVariable("ZENMANAGE_ENABLE_USAGE_REPORTING", null);
            Environment.SetEnvironmentVariable("ZENMANAGE_API_ENDPOINT", null);
        }
    }
}