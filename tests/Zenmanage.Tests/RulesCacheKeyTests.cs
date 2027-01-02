using Zenmanage.Caching;
using Zenmanage.Tests.Helpers;
using static Zenmanage.Tests.Helpers.RulesFixtures;

namespace Zenmanage.Tests;

public class RulesCacheKeyTests
{
    private const string Endpoint = "https://api.zenmanage.com";

    /// <summary>The same values as in the other SDKs.</summary>
    [Theory]
    [InlineData(Endpoint, "srv_test_token", "941a0698b77d0343")]
    [InlineData(Endpoint, "cli_test_token", "66b06730c1ffcb45")]
    [InlineData(Endpoint + "/", "srv_test_token", "941a0698b77d0343")]
    [InlineData(Endpoint + "//", "srv_test_token", "941a0698b77d0343")]
    public void TheKey_HasAPartOfADigestOfTheEndpointAndTheToken(string endpoint, string token, string hash)
        => Assert.Equal($"zenmanage_dotnet_rules_v1_{hash}", RulesCacheKey.For(endpoint, token));

    [Fact]
    public void AnotherEndpoint_HasAnotherKey()
        => Assert.NotEqual(RulesCacheKey.For(Endpoint, "srv_test_token"), RulesCacheKey.For("https://api.example.test", "srv_test_token"));

    [Theory]
    [InlineData("srv_test_token", RuntimeEnvironment.Server, "941a0698b77d0343")]
    [InlineData("cli_test_token", RuntimeEnvironment.Client, "66b06730c1ffcb45")]
    public async Task AClient_UsesTheKeyOfItsToken_InEitherMode(string token, RuntimeEnvironment runtime, string hash)
    {
        var cache = new RecordingCache();
        cache.Entries[$"zenmanage_dotnet_rules_v1_{hash}"] = Entry("saved");
        using var client = new global::Zenmanage.Zenmanage(new Config(token, EnableUsageReporting: false, CustomCache: cache)
        {
            RuntimeEnvironment = runtime,
        });

        Assert.Equal("saved", await Serve(client.Flags()));
    }
}
