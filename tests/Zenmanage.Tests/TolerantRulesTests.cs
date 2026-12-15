using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Zenmanage.Api;
using Zenmanage.Caching;
using Zenmanage.Contexting;
using Zenmanage.Exceptions;
using Zenmanage.Flagging;
using Zenmanage.Rules;
using Zenmanage.Tests.Helpers;

namespace Zenmanage.Tests;

/// <summary>
/// A rules file the SDK doesn't fully understand: what it can't read is treated as missing, and
/// every other flag is still served.
/// </summary>
public sealed class TolerantRulesTests
{
    private const string Good = """
        {"version":"1","type":"boolean","key":"good","name":"Good","target":{"value":{"value":{"boolean":true}}}}
        """;

    public static TheoryData<string> UnreadableFlags => new()
    {
        // What the API sends for a flag with no published value.
        """{"version":"1","type":"string","key":"bad","name":"Bad","target":[]}""",
        """{"version":"1","type":"string","key":"bad","name":"Bad"}""",
        """{"version":"1","type":"string","key":"bad","name":"Bad","target":null}""",
        """{"version":"1","type":"string","key":"bad","name":"Bad","target":{}}""",
        """{"version":"1","type":"string","key":"bad","name":"Bad","target":{"value":{}}}""",
        """{"version":"1","key":"bad","name":"Bad","target":{"value":{"value":{"string":"x"}}}}""",
        """{"version":"1","type":null,"key":"bad","name":"Bad","target":{"value":{"value":{"string":"x"}}}}""",
        """{"version":"1","type":"string","key":"bad","name":"Bad","target":{"value":{"value":{"string":7}}}}""",
        """{"version":"1","type":"string","key":"bad","name":"Bad","target":{"value":{"value":{"string":"x"}}},"rules":[{"criteria":{},"value":{"value":{"string":"y"}}}]}""",
        """{"version":"1","type":"string","key":"bad","name":"Bad","target":{"value":{"value":{"string":"x"}}},"rollout":{"target":[],"rules":[],"percentage":50,"salt":"s","status":"active"}}""",
        """{"version":"1","type":"string","key":"bad","name":"Bad","target":{"value":{"value":{"string":"x"}}},"rules":[null]}""",
        """{"version":"1","type":"string","key":"bad","name":"Bad","target":{"value":{"value":{"string":"x"}}},"rules":[{"criteria":{"attribute":"context","operator":"equal","value":["a"]}}]}""",
        """{"version":"1","type":"string","key":"bad","name":"Bad","target":{"value":{"value":{"string":"x"}}},"rollout":{"percentage":100,"salt":"s","status":"active","rules":[]}}""",
        """{"version":"1","type":"string","key":"bad","name":"Bad","target":{"value":{"value":{"string":"x"}}},"rollout":{"percentage":100,"salt":"s","status":"active","target":{"value":{"value":{"string":"y"}}}}}""",
        """{"version":"1","type":"string","key":"bad","name":"Bad","target":{"value":{"value":{}}}}""",
        """{"version":"1","type":"string","key":"bad","name":"Bad","target":{"value":{"value":{"number":1}}}}""",
        """{"version":"1","type":"number","key":"bad","name":"Bad","target":{"value":{"value":{}}}}""",
        """{"version":"1","type":"boolean","key":"bad","name":"Bad","target":{"value":{"value":{"boolean":null}}}}""",
        """{"version":"1","type":"string","key":"bad","name":"Bad","target":{"value":{"value":{"string":"x"}}},"rules":[{"clauses":[null],"value":{"value":{"string":"y"}}}]}""",
        """{"version":"1","type":"string","key":"bad","name":"Bad","target":{"value":{"value":{"string":"x"}}},"rules":[{"value":{"value":{}}}]}""",
        """{"version":"1","type":"string","key":"bad","name":"Bad","target":{"value":{"value":{"string":"x"}}},"rollout":{"percentage":100,"salt":"s","status":"active","rules":[],"target":{"value":{"value":{}}}}}""",
        """{"version":"1","type":"string","key":"bad","name":"Bad","target":{"value":{"value":{"string":"x"}}},"rollout":{"percentage":100,"salt":"s","status":"active","target":{"value":{"value":{"string":"y"}}},"rules":[{"value":{"value":{"boolean":true}}}]}}""",
    };

    [Theory]
    [MemberData(nameof(UnreadableFlags))]
    public async Task AFlagTheSdkCantRead_IsTreatedAsMissing_AndTheOthersAreServed(string unreadable)
    {
        var manager = CreateManager($"[{unreadable},{Good}]");

        Assert.Equal("fallback", (await manager.SingleAsync("bad", "fallback")).AsString());
        Assert.True((await manager.SingleAsync("good")).IsEnabled());
        Assert.Equal(["good"], (await manager.AllAsync()).Select(flag => flag.Key));
        await Assert.ThrowsAsync<EvaluationException>(() => manager.SingleAsync("bad"));
    }

    [Theory]
    [InlineData("""{"version":"1","type":"boolean","name":"No key","target":{"value":{"value":{"boolean":true}}}}""")]
    [InlineData("null")]
    [InlineData("7")]
    public async Task AnEntryWithoutAKey_IsLeftOut(string entry)
    {
        var manager = CreateManager($"[{entry},{Good}]");

        Assert.Equal(["good"], (await manager.AllAsync()).Select(flag => flag.Key));
    }

    [Fact]
    public async Task ACachedFileWithAnUnreadableFlag_IsKept()
    {
        var cache = new InMemoryCache();
        await cache.SetAsync("zenmanage_rules", $$"""{"version":"1","flags":[{"type":"string","key":"bad","target":[]},{{Good}}]}""", 3600);
        var handler = new TestHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var manager = CreateManager(handler, cache);

        Assert.True((await manager.SingleAsync("good", false)).IsEnabled());
        Assert.Equal("fallback", (await manager.SingleAsync("bad", "fallback")).AsString());
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task AFetchedFile_IsStillUnderstoodWhenReadBackFromTheCache()
    {
        var cache = new InMemoryCache();
        await CreateManager($$"""[{"type":"string","key":"bad","target":[]},{{Good}}]""", cache).AllAsync();
        var handler = new TestHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var manager = CreateManager(handler, cache);

        Assert.Equal(["good"], (await manager.AllAsync()).Select(flag => flag.Key));
        Assert.Equal("fallback", (await manager.SingleAsync("bad", "fallback")).AsString());
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task AJsonFlagWhoseValueIsNull_IsStillServed_BeforeAndAfterTheCache()
    {
        var cache = new InMemoryCache();
        const string flags = """[{"type":"json","key":"empty","target":{"value":{"value":{"json":null}}}}]""";

        Assert.Equal("empty", (await CreateManager(flags, cache).SingleAsync("empty", "fallback")).Key);
        var cached = CreateManager(new TestHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)), cache);

        Assert.Equal(FlagType.Json, (await cached.SingleAsync("empty", "fallback")).Type);
    }

    [Fact]
    public void ARuleAfterOneWithAnUnknownNegatedComparer_StillApplies()
    {
        var rules = new[]
        {
            TestData.Rule("country", "not_sounds_like", new[] { "US" }, "first"),
            TestData.Rule("country", "equal", new[] { "CA" }, "second"),
        };
        var context = new Context("user", identifier: "alice");
        context.AddAttribute(new Contexting.Attribute("country", ["CA"]));

        Assert.Same(rules[1], new RuleEngine().Evaluate(rules, context));
    }

    [Theory]
    [InlineData("attribute", "not_sounds_like")]
    [InlineData("attribute", "notsoundslike")]
    [InlineData("attribute", "not")]
    [InlineData("attribute", "notnotequal")]
    [InlineData("context", "not_sounds_like")]
    [InlineData("segment", "not_sounds_like")]
    public void ARuleWithAComparerTheSdkDoesntKnow_MatchesNobody(string selector, string comparer)
    {
        object values = selector == "attribute" ? new[] { "US" } : new[] { new RuleContextTarget("alice", "user") };
        var rules = new[] { TestData.Rule(selector == "attribute" ? "country" : selector, comparer, values, true) };
        var engine = new RuleEngine();

        foreach (var identifier in new[] { "alice", "bob" })
        {
            var context = new Context("user", identifier: identifier);
            context.AddAttribute(new Contexting.Attribute("country", ["CA"]));
            Assert.Null(engine.Evaluate(rules, context));
        }
    }

    private static FlagManager CreateManager(string flags, IZenmanageCache? cache = null)
        => CreateManager(
            new TestHttpMessageHandler(request => request.RequestUri!.ToString() switch
            {
                "https://api.zenmanage.com/v1/flag-json" => TestHttpMessageHandler.Json(
                    """{"data":{"cdn":"https://cdn.zenmanage.com","path":"/flags.json"}}"""),
                _ => TestHttpMessageHandler.Json($$"""{"version":"1","flags":{{flags}}}""")
            }),
            cache);

    private static FlagManager CreateManager(TestHttpMessageHandler handler, IZenmanageCache? cache)
    {
        var apiClient = new ApiClient("srv_test", "https://api.zenmanage.com", NullLogger.Instance, false, new HttpClient(handler));
        return new FlagManager(apiClient, cache ?? new NullCache(), new RuleEngine(), 60, NullLogger.Instance);
    }
}
