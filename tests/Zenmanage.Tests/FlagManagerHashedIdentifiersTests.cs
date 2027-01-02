using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Zenmanage.Api;
using Zenmanage.Caching;
using Zenmanage.Contexting;
using Zenmanage.Flagging;
using Zenmanage.Rules;
using Zenmanage.Tests.Helpers;

namespace Zenmanage.Tests;

/// <summary>
/// A rules file whose context and segment rules list digests (<c>identifier_hash</c>): the SDK hashes the
/// evaluating context's identifier the same way, keeps the marker with the flags through its cache, and
/// leaves rollout bucketing on the raw identifier.
/// </summary>
public sealed class FlagManagerHashedIdentifiersTests
{
    private const string Salt = IdentifierHashTests.Salt;
    private static readonly string CacheKey = RulesCacheKey.For("https://api.zenmanage.com", "srv_test");
    private const string Marker = "{\"algorithm\":\"sha256\",\"salt\":\"" + Salt + "\"}";

    private static readonly IdentifierHash Hash = new("sha256", Salt);

    [Fact]
    public async Task ServesAContextRuleThatListsDigests()
    {
        var manager = await FromCache(File(Marker, Flag(Rule(ContextClause("equal", "alice@example.com"), "vip"))));

        Assert.Equal("vip", await ValueFor(manager, "alice@example.com"));
        Assert.Equal("base", await ValueFor(manager, "bob@example.com"));
        Assert.Equal("base", (await manager.SingleAsync("flag", "unset")).AsString());
    }

    [Fact]
    public async Task ServesASegmentRuleThatListsDigests_LookupValuesToo()
    {
        var segment = "{\"selector\":\"segment\",\"comparer\":\"in\",\"values\":["
            + Entry("alice@example.com", "user") + "," + Entry("a-lookup-value", null) + "]}";
        var manager = await FromCache(File(Marker, Flag(Rule(segment, "member"))));

        Assert.Equal("member", await ValueFor(manager, "alice@example.com"));
        Assert.Equal("member", await ValueFor(manager, "a-lookup-value"));
        Assert.Equal("base", await ValueFor(manager, "bob@example.com"));
    }

    [Fact]
    public async Task AFileWithoutAMarker_IsComparedRawAsBefore()
    {
        var raw = "{\"selector\":\"context\",\"comparer\":\"equal\",\"values\":[{\"identifier\":\"alice@example.com\",\"type\":\"user\"}]}";
        var manager = await FromCache(File(null, Flag(Rule(raw, "vip"))));

        Assert.Equal("vip", await ValueFor(manager, "alice@example.com"));
        Assert.Equal("base", await ValueFor(manager, "bob@example.com"));
    }

    [Fact]
    public async Task AContextWithNoIdentifier_MatchesNoContextRule_EvenWhenTheFileListsTheDigestOfNothing()
    {
        var rule = "{\"selector\":\"context\",\"comparer\":\"notequal\",\"values\":[" + Entry("", null) + "]}";
        var manager = await FromCache(File(Marker, Flag(Rule(rule, "vip"))));

        Assert.Equal("base", (await manager.SingleAsync("flag", "unset")).AsString());
        Assert.Equal("base", (await manager.WithContext(new Context("user")).SingleAsync("flag", "unset")).AsString());
        Assert.Equal("base", await ValueFor(manager, ""));
        Assert.Equal("vip", await ValueFor(manager, "alice@example.com"));
    }

    [Fact]
    public async Task APercentageRollout_BucketsTheRawIdentifier_NotItsDigest()
    {
        // One identifier only its raw form puts in the rollout, and one only its digest does.
        var rawOnly = Identifier(raw => RolloutEvaluator.IsInBucket("s", raw, 50) && !RolloutEvaluator.IsInBucket("s", Hash.Digest(raw), 50));
        var digestOnly = Identifier(raw => !RolloutEvaluator.IsInBucket("s", raw, 50) && RolloutEvaluator.IsInBucket("s", Hash.Digest(raw), 50));
        var manager = await FromCache(File(Marker, Flag(rules: "", rollout: Rollout("new", 50))));

        Assert.Equal("new", await ValueFor(manager, rawOnly));
        Assert.Equal("base", await ValueFor(manager, digestOnly));
    }

    [Fact]
    public async Task ARuleInsideAHashedRollout_IsMatchedOnDigests()
    {
        var rollout = Rollout("new", 100, Rule(ContextClause("equal", "alice@example.com"), "new-vip"));
        var manager = await FromCache(File(Marker, Flag(rules: "", rollout: rollout)));

        Assert.Equal("new-vip", await ValueFor(manager, "alice@example.com"));
        Assert.Equal("new", await ValueFor(manager, "bob@example.com"));
    }

    [Fact]
    public async Task AMarkerTheSdkCantUse_MakesContextAndSegmentRulesNotMatch_AndWarnsOncePerLoad()
    {
        var unusable = "{\"algorithm\":\"sha512\",\"salt\":\"" + Salt + "\"}";
        var attribute = "{\"selector\":\"attribute\",\"selector_subtype\":\"country\",\"comparer\":\"equal\",\"values\":[\"US\"]}";
        var flag = Flag(string.Join(
            ",",
            Rule(ContextClause("notequal", "someone@example.com"), "by-context"),
            Rule(attribute, "by-country")));
        var logger = new TestLogger();
        var manager = await FromCache(File(unusable, flag), logger);

        var alice = manager.WithContext(Context.Single("user", "alice@example.com"));
        Assert.Equal("base", (await alice.SingleAsync("flag", "unset")).AsString());
        Assert.Equal("base", (await alice.SingleAsync("flag", "unset")).AsString());

        var american = Context.Single("user", "alice@example.com");
        american.AddAttribute(new Contexting.Attribute("country", ["US"]));
        Assert.Equal("by-country", (await alice.WithContext(american).SingleAsync("flag", "unset")).AsString());

        Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("sha512", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("\"sha256\"")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"algorithm\":\"sha256\",\"salt\":7}")]
    [InlineData("{\"algorithm\":\"sha256\",\"salt\":\"\"}")]
    public async Task AMarkerThatIsMalformed_DoesNotFailTheFile(string marker)
    {
        var manager = await FromCache(File(marker, Flag(Rule(ContextClause("equal", "alice@example.com"), "vip"))));

        Assert.Equal("base", await ValueFor(manager, "alice@example.com"));
        Assert.Single((await manager.AllAsync()));
    }

    [Fact]
    public async Task TheRulesAreCachedUnderANewKey_WithTheMarkerKeptBesideTheFlags()
    {
        var cache = new InMemoryCache();
        var file = File(Marker, Flag(Rule(ContextClause("equal", "alice@example.com"), "vip")));
        var manager = Manager(file, cache);

        Assert.Equal("vip", await ValueFor(manager, "alice@example.com"));

        Assert.False(await cache.HasAsync("zenmanage_rules"));
        var cached = await cache.GetAsync(CacheKey);
        Assert.NotNull(cached);
        Assert.Contains("identifier_hash", cached, StringComparison.Ordinal);
        Assert.Contains(Salt, cached, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACachedRead_UsesTheMarkerItWasStoredWith_WithoutAFetch()
    {
        var cache = new InMemoryCache();
        var file = File(Marker, Flag(Rule(ContextClause("equal", "alice@example.com"), "vip")));

        // A first manager fetches and fills the cache. A second one, with nothing to fetch, reads it.
        Assert.Equal("vip", await ValueFor(Manager(file, cache), "alice@example.com"));

        var handler = new TestHttpMessageHandler(_ => throw new InvalidOperationException("The rules should come from the cache"));
        var second = Manager(handler, cache);

        Assert.Equal("vip", await ValueFor(second, "alice@example.com"));
        Assert.Equal("base", await ValueFor(second, "bob@example.com"));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ARulesFileCachedByAnEarlierRelease_IsNotRead()
    {
        // An earlier release stored its rules, raw, under the old key. They aren't read: the rules are
        // fetched again, and the fetched ones are stored under the new key. An earlier release downgraded to
        // later never sees what this one wrote.
        var cache = new InMemoryCache();
        var stale = File(null, Flag(Rule("{\"selector\":\"context\",\"comparer\":\"equal\",\"values\":[{\"identifier\":\"bob@example.com\",\"type\":\"user\"}]}", "stale")));
        await cache.SetAsync("zenmanage_rules", stale, 3600);
        var fresh = File(Marker, Flag(Rule(ContextClause("equal", "alice@example.com"), "vip")));
        var manager = Manager(fresh, cache);

        Assert.Equal("vip", await ValueFor(manager, "alice@example.com"));
        Assert.Equal("base", await ValueFor(manager, "bob@example.com"));
        Assert.Equal(stale, await cache.GetAsync("zenmanage_rules"));
        Assert.Contains("identifier_hash", await cache.GetAsync(CacheKey), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARefresh_ReplacesTheMarkerWithTheFlags_ASaltFromOneResponseIsNeverKeptWithAnother()
    {
        var hashed = File(Marker, Flag(Rule(ContextClause("equal", "alice@example.com"), "vip")));
        var raw = File(null, Flag(Rule("{\"selector\":\"context\",\"comparer\":\"equal\",\"values\":[{\"identifier\":\"bob@example.com\",\"type\":\"user\"}]}", "vip")));
        var responses = new Queue<string>(new[] { hashed, raw });
        var cache = new InMemoryCache();
        var manager = Manager(() => responses.Dequeue(), cache);

        Assert.Equal("vip", await ValueFor(manager, "alice@example.com"));
        Assert.Equal("base", await ValueFor(manager, "bob@example.com"));

        await manager.RefreshRulesAsync();

        // Raw again: the marker was cleared with the old flags, so bob is compared as bob.
        Assert.Equal("vip", await ValueFor(manager, "bob@example.com"));
        Assert.Equal("base", await ValueFor(manager, "alice@example.com"));
        Assert.DoesNotContain("identifier_hash", await cache.GetAsync(CacheKey), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AllAsync_EvaluatesWithTheMarker()
    {
        var manager = await FromCache(File(Marker, Flag(Rule(ContextClause("equal", "alice@example.com"), "vip"))));

        var flags = await manager.WithContext(Context.Single("user", "alice@example.com")).AllAsync();

        Assert.Equal("vip", Assert.Single(flags).AsString());
    }

    private static async Task<string> ValueFor(IFlagManager manager, string identifier)
        => (await manager.WithContext(new Context("user", identifier: identifier)).SingleAsync("flag", "unset")).AsString();

    private static string Identifier(Func<string, bool> accept)
        => Enumerable.Range(0, 5000).Select(index => $"user-{index}").First(accept);

    private static async Task<IFlagManager> FromCache(string file, ILogger? logger = null)
    {
        var cache = new InMemoryCache();
        await cache.SetAsync(CacheKey, file, 3600);
        var handler = new TestHttpMessageHandler(_ => throw new InvalidOperationException("The rules should come from the cache"));

        return Manager(handler, cache, logger);
    }

    private static IFlagManager Manager(string file, IZenmanageCache cache) => Manager(() => file, cache);

    private static IFlagManager Manager(Func<string> file, IZenmanageCache cache)
        => Manager(
            new TestHttpMessageHandler(request => request.RequestUri!.AbsolutePath == "/v1/flag-json"
                ? TestHttpMessageHandler.Json("""{"data":{"cdn":"https://cdn.zenmanage.com","path":"/flags.json"}}""")
                : TestHttpMessageHandler.Json(file())),
            cache);

    private static IFlagManager Manager(TestHttpMessageHandler handler, IZenmanageCache cache, ILogger? logger = null)
    {
        var apiClient = new ApiClient("srv_test", "https://api.zenmanage.com", NullLogger.Instance, false, new HttpClient(handler));
        return new FlagManager(apiClient, cache, new RuleEngine(), 3600, logger ?? NullLogger.Instance);
    }

    private static string File(string? marker, string flag)
        => "{\"version\":\"1\"," + (marker is null ? "" : "\"identifier_hash\":" + marker + ",") + "\"flags\":[" + flag + "]}";

    private static string Flag(string rules = "", string rollout = "")
        => "{\"version\":\"1\",\"type\":\"string\",\"key\":\"flag\",\"name\":\"Flag\","
            + "\"target\":{\"value\":{\"value\":{\"string\":\"base\"}}},"
            + (rules.Length > 0 ? "\"rules\":[" + rules + "]," : "")
            + (rollout.Length > 0 ? "\"rollout\":" + rollout + "," : "")
            + "\"id\":\"x\"}";

    private static string Rollout(string value, int percentage, string rules = "")
        => "{\"target\":{\"value\":{\"value\":{\"string\":\"" + value + "\"}}},\"rules\":[" + rules + "],\"percentage\":" + percentage + ",\"salt\":\"s\",\"status\":\"active\"}";

    private static string Rule(string clause, string value)
        => "{\"clauses\":[" + clause + "],\"value\":{\"value\":{\"string\":\"" + value + "\"}}}";

    private static string ContextClause(string comparer, string identifier)
        => "{\"selector\":\"context\",\"comparer\":\"" + comparer + "\",\"values\":[" + Entry(identifier, "user") + "]}";

    /// <summary>One entry of a hashed file: the digest of the identifier, and the type as it was.</summary>
    private static string Entry(string identifier, string? type)
        => "{\"identifier\":\"" + Hash.Digest(identifier) + "\",\"type\":" + (type is null ? "null" : "\"" + type + "\"") + "}";
}
