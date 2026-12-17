using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Zenmanage.Api;
using Zenmanage.Caching;
using Zenmanage.Contexting;
using Zenmanage.Defaults;
using Zenmanage.Exceptions;
using Zenmanage.Flagging;
using Zenmanage.Rules;
using Zenmanage.Tests.Helpers;

namespace Zenmanage.Tests;

/// <summary>
/// A value the SDK can't read, or no value at all, takes the flag out only for the contexts that are served it.
/// With a 50% rollout and the salt below, <c>user-0</c> is inside the rollout and <c>user-2</c> is outside.
/// </summary>
public sealed class UnreadableValueTests
{
    private const string Inside = "user-0";
    private const string Outside = "user-2";
    private const string Unreadable = """{"duration":"PT5S"}""";
    private const string Fine = """{"version":"1","type":"boolean","key":"fine","name":"Fine","target":{"value":{"value":{"boolean":true}}}}""";

    private const string NoBaseValue = "\"target\":[],";

    public static TheoryData<string> EmptyTargets => new()
    {
        NoBaseValue,
        "\"target\":null,",
        "\"target\":{},",
        "",
    };

    // A flag whose only published value is rolling out.

    [Theory]
    [MemberData(nameof(EmptyTargets))]
    public async Task ARolloutWithNoBaseValue_ServesTheRolloutValueInsideIt(string target)
    {
        var manager = Manager(Flag("boolean", target, Rollout("""{"boolean":true}""")), Inside);

        Assert.True((await manager.SingleAsync("odd", false)).IsEnabled());
        Assert.True((await manager.SingleAsync("odd")).IsEnabled());
        Assert.Equal(["fine", "odd"], Keys(await manager.AllAsync()));
    }

    [Theory]
    [MemberData(nameof(EmptyTargets))]
    public async Task ARolloutWithNoBaseValue_TreatsTheFlagAsMissingOutsideIt(string target)
    {
        var manager = Manager(Flag("boolean", target, Rollout("""{"boolean":true}""")), Outside);

        Assert.False((await manager.SingleAsync("odd", false)).IsEnabled());
        await Assert.ThrowsAsync<EvaluationException>(() => manager.SingleAsync("odd"));
        Assert.Equal(["fine"], Keys(await manager.AllAsync()));
    }

    [Theory]
    [InlineData(Inside)]
    [InlineData(Outside)]
    public async Task ARolloutWithNoBaseValueAndNoValueOfItsOwn_IsMissingForEveryone(string identifier)
    {
        var manager = Manager(Flag("boolean", NoBaseValue, Rollout("""{}""")), identifier);

        Assert.Equal("fallback", (await manager.SingleAsync("odd", "fallback")).AsString());
        Assert.Equal(["fine"], Keys(await manager.AllAsync()));
    }

    [Theory]
    [InlineData(Inside, true)]
    [InlineData(Outside, false)]
    public async Task ARolloutWithNoBaseValue_IsStillUnderstoodWhenReadBackFromTheCache(string identifier, bool served)
    {
        var cache = new InMemoryCache();
        var flags = "[" + Flag("boolean", NoBaseValue, Rollout("""{"boolean":true}""")) + "," + Fine + "]";
        await Manager(flags, identifier, cache).AllAsync();
        var handler = new TestHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var manager = Manager(handler, identifier, cache, null);

        Assert.Equal(served, Keys(await manager.AllAsync()).Contains("odd"));
        Assert.Equal(served, (await manager.SingleAsync("odd", false)).IsEnabled());
        Assert.Empty(handler.Requests);
    }

    // A value of the wrong shape, in each place a flag holds one.

    [Fact]
    public async Task AnUnreadableBaseValue_IsMissing_WhenNothingElseIsServed()
    {
        var manager = Manager(Flag("string", Target(Unreadable)), Outside);

        Assert.Equal("fallback", (await manager.SingleAsync("odd", "fallback")).AsString());
        await Assert.ThrowsAsync<EvaluationException>(() => manager.SingleAsync("odd"));
        Assert.Equal(["fine"], Keys(await manager.AllAsync()));
    }

    [Fact]
    public async Task AnUnreadableBaseValue_StillLetsAReadableRuleValueThrough()
    {
        var flag = Flag("string", Target(Unreadable), Rules(Rule("""{"string":"from-rule"}""", "CA")));

        Assert.Equal("from-rule", (await Manager(flag, Outside, country: "CA").SingleAsync("odd", "fallback")).AsString());
        Assert.Equal("fallback", (await Manager(flag, Outside, country: "US").SingleAsync("odd", "fallback")).AsString());
    }

    [Theory]
    [InlineData(Inside, "from-rollout")]
    [InlineData(Outside, "fallback")]
    public async Task AnUnreadableBaseValue_StillLetsAReadableRolloutValueThrough(string identifier, string expected)
    {
        var flag = Flag("string", Target(Unreadable), Rollout("""{"string":"from-rollout"}"""));

        Assert.Equal(expected, (await Manager(flag, identifier).SingleAsync("odd", "fallback")).AsString());
    }

    [Fact]
    public async Task AnUnreadableRuleValue_TakesTheFlagOutOnlyForTheContextThatMatchesIt()
    {
        var flag = Flag("string", Target("""{"string":"base"}"""), Rules(Rule(Unreadable, "CA")));

        var matching = Manager(flag, Outside, country: "CA");
        Assert.Equal("fallback", (await matching.SingleAsync("odd", "fallback")).AsString());
        await Assert.ThrowsAsync<EvaluationException>(() => matching.SingleAsync("odd"));
        Assert.Equal(["fine"], Keys(await matching.AllAsync()));

        var other = Manager(flag, Outside, country: "US");
        Assert.Equal("base", (await other.SingleAsync("odd", "fallback")).AsString());
        Assert.Equal(["fine", "odd"], Keys(await other.AllAsync()));
    }

    [Fact]
    public async Task AnUnreadableRuleValue_IsNotSkippedForTheRuleAfterIt()
    {
        var flag = Flag(
            "string",
            Target("""{"string":"base"}"""),
            Rules(Rule(Unreadable, "CA"), Rule("""{"string":"second"}""", "CA")));

        Assert.Equal("fallback", (await Manager(flag, Outside, country: "CA").SingleAsync("odd", "fallback")).AsString());
    }

    [Theory]
    [InlineData(Inside, "fallback")]
    [InlineData(Outside, "base")]
    public async Task AnUnreadableRolloutValue_TakesTheFlagOutOnlyInsideTheRollout(string identifier, string expected)
    {
        var flag = Flag("string", Target("""{"string":"base"}"""), Rollout(Unreadable));
        var manager = Manager(flag, identifier);

        Assert.Equal(expected, (await manager.SingleAsync("odd", "fallback")).AsString());
        Assert.Equal(expected == "base", Keys(await manager.AllAsync()).Contains("odd"));
    }

    [Theory]
    [InlineData(Inside, "fallback")]
    [InlineData(Outside, "base")]
    public async Task AnUnreadableRolloutRuleValue_TakesTheFlagOutOnlyInsideTheRollout(string identifier, string expected)
    {
        var flag = Flag(
            "string",
            Target("""{"string":"base"}"""),
            Rollout("""{"string":"from-rollout"}""", "[" + Rule(Unreadable) + "]"));

        Assert.Equal(expected, (await Manager(flag, identifier).SingleAsync("odd", "fallback")).AsString());
    }

    [Theory]
    [InlineData("""{"boolean":true}""")]
    [InlineData("""{"number":1}""")]
    public async Task AValueOfAnotherType_IsUnreadableToo(string value)
    {
        var manager = Manager(Flag("string", Target(value)), Outside);

        Assert.Equal("fallback", (await manager.SingleAsync("odd", "fallback")).AsString());
    }

    [Fact]
    public async Task AFlagWithAnUnreadableValue_IsFilledInByADefaultsCollectionEntry()
    {
        var manager = Manager(Flag("string", Target(Unreadable)), Outside)
            .WithDefaults(new DefaultsCollection().Add("odd", "from-defaults"));

        Assert.Equal("from-defaults", (await manager.SingleAsync("odd")).AsString());
        Assert.Equal("from-defaults", (await manager.AllAsync()).Single(flag => flag.Key == "odd").AsString());
    }

    [Fact]
    public async Task AnUnreadableValue_IsStillUnreadableWhenReadBackFromTheCache()
    {
        var cache = new InMemoryCache();
        var flags = "[" + Flag("string", Target("""{"string":"base"}"""), Rules(Rule(Unreadable, "CA"))) + "," + Fine + "]";
        await Manager(flags, Outside, cache, "CA").AllAsync();
        var handler = new TestHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        Assert.Equal("fallback", (await Manager(handler, Outside, cache, "CA").SingleAsync("odd", "fallback")).AsString());
        Assert.Equal("base", (await Manager(handler, Outside, cache, "US").SingleAsync("odd", "fallback")).AsString());
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task AJsonFlagWhoseValueIsOfAnotherType_IsUnreadable_ButANullValueIsNot()
    {
        var wrongType = Manager(Flag("json", Target("""{"string":"x"}""")), Outside);

        Assert.Equal("fallback", (await wrongType.SingleAsync("odd", "fallback")).AsString());
        Assert.Equal(["fine"], Keys(await wrongType.AllAsync()));

        var empty = Manager(Flag("json", Target("""{"json":null}""")), Outside);

        Assert.Equal(FlagType.Json, (await empty.SingleAsync("odd", "fallback")).Type);
    }

    [Fact]
    public async Task AValueOfTheWrongShape_IsAnUnreadableValue_NotAnUnreadableFlag()
    {
        // The base value, a rule's value and the rollout's value each hold a string where a number is expected.
        const string malformed = """{"string":7}""";
        var unreadableBase = Flag("string", Target(malformed), Rules(Rule("""{"string":"from-rule"}""", "CA")));
        Assert.Equal("from-rule", (await Manager(unreadableBase, Outside, country: "CA").SingleAsync("odd", "fallback")).AsString());
        Assert.Equal("fallback", (await Manager(unreadableBase, Outside, country: "US").SingleAsync("odd", "fallback")).AsString());

        var rule = Flag("string", Target("""{"string":"base"}"""), Rules(Rule(malformed, "CA")));
        Assert.Equal("fallback", (await Manager(rule, Outside, country: "CA").SingleAsync("odd", "fallback")).AsString());
        Assert.Equal("base", (await Manager(rule, Outside, country: "US").SingleAsync("odd", "fallback")).AsString());

        var rollout = Flag("string", Target("""{"string":"base"}"""), Rollout(malformed));
        Assert.Equal("fallback", (await Manager(rollout, Inside).SingleAsync("odd", "fallback")).AsString());
        Assert.Equal("base", (await Manager(rollout, Outside).SingleAsync("odd", "fallback")).AsString());
    }

    [Fact]
    public async Task ATargetThatIsNotAnObject_IsAnUnreadableValue()
    {
        var flag = Flag("string", "\"target\":\"x\",", Rollout("""{"string":"from-rollout"}"""));

        Assert.Equal("from-rollout", (await Manager(flag, Inside).SingleAsync("odd", "fallback")).AsString());
        Assert.Equal("fallback", (await Manager(flag, Outside).SingleAsync("odd", "fallback")).AsString());
    }

    [Theory]
    [InlineData(Inside, true)]
    [InlineData(Outside, false)]
    public async Task SingleAsync_ReportsUsageOnce_ForAFlagThatIsServedAndForOneThatIsNot(string identifier, bool served)
    {
        var flag = Flag("string", Target(Unreadable), Rollout("""{"string":"from-rollout"}"""));
        var handler = new TestHttpMessageHandler(request => Respond(request, flag));
        var apiClient = new ApiClient("srv_test", "https://api.zenmanage.com", NullLogger.Instance, true, new HttpClient(handler));
        var manager = new FlagManager(apiClient, new NullCache(), new RuleEngine(), 60, NullLogger.Instance)
            .WithContext(new Context("user", identifier: identifier));

        var result = await manager.SingleAsync("odd", "fallback");
        apiClient.Dispose();

        Assert.Equal(served ? "from-rollout" : "fallback", result.AsString());
        var reports = handler.Requests.Where(request => request.RequestUri!.AbsolutePath.EndsWith("/usage", StringComparison.Ordinal)).ToArray();
        Assert.Single(reports);
        Assert.EndsWith("/v1/flags/odd/usage", reports[0].RequestUri!.AbsolutePath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SingleAsync_ReportsNoUsage_WhenTheFlagIsMissingAndThereIsNoDefault()
    {
        var handler = new TestHttpMessageHandler(request => Respond(request, Flag("string", Target(Unreadable))));
        var apiClient = new ApiClient("srv_test", "https://api.zenmanage.com", NullLogger.Instance, true, new HttpClient(handler));
        var manager = new FlagManager(apiClient, new NullCache(), new RuleEngine(), 60, NullLogger.Instance)
            .WithContext(new Context("user", identifier: Outside));

        await Assert.ThrowsAsync<EvaluationException>(() => manager.SingleAsync("odd"));
        apiClient.Dispose();

        Assert.DoesNotContain(handler.Requests, request => request.RequestUri!.AbsolutePath.EndsWith("/usage", StringComparison.Ordinal));
    }

    private static HttpResponseMessage Respond(HttpRequestMessage request, string flag)
        => request.RequestUri!.AbsolutePath switch
        {
            var path when path.EndsWith("/usage", StringComparison.Ordinal) => new HttpResponseMessage(HttpStatusCode.Accepted),
            "/v1/flag-json" => TestHttpMessageHandler.Json("""{"data":{"cdn":"https://cdn.zenmanage.com","path":"/flags.json"}}"""),
            _ => TestHttpMessageHandler.Json("{\"version\":\"1\",\"flags\":[" + flag + "," + Fine + "]}")
        };

    private static string[] Keys(IEnumerable<Flag> flags) => flags.Select(flag => flag.Key).OrderBy(key => key, StringComparer.Ordinal).ToArray();

    private static string Target(string value) => "\"target\":{\"value\":{\"value\":" + value + "}},";

    private static string Rules(params string[] rules) => "\"rules\":[" + string.Join(",", rules) + "],";

    private static string Rule(string value, string? country = null)
        => country is null
            ? "{\"value\":{\"value\":" + value + "}}"
            : "{\"clauses\":[{\"attribute\":\"country\",\"operator\":\"equal\",\"value\":[\"" + country + "\"]}],\"value\":{\"value\":" + value + "}}";

    private static string Rollout(string value, string rules = "[]")
        => "\"rollout\":{\"target\":{\"value\":{\"value\":" + value + "}},\"rules\":" + rules + ",\"percentage\":50,\"salt\":\"test-salt\",\"status\":\"active\"},";

    private static string Flag(string type, params string[] parts)
        => "{\"version\":\"1\",\"type\":\"" + type + "\",\"key\":\"odd\",\"name\":\"Odd\"," + string.Concat(parts) + "\"id\":\"x\"}";

    private static IFlagManager Manager(string flag, string identifier, IZenmanageCache? cache = null, string? country = null)
        => Manager(
            new TestHttpMessageHandler(request => request.RequestUri!.ToString() switch
            {
                "https://api.zenmanage.com/v1/flag-json" => TestHttpMessageHandler.Json(
                    """{"data":{"cdn":"https://cdn.zenmanage.com","path":"/flags.json"}}"""),
                _ => TestHttpMessageHandler.Json("{\"version\":\"1\",\"flags\":" + (flag.StartsWith('[') ? flag : "[" + flag + "," + Fine + "]") + "}")
            }),
            identifier,
            cache,
            country);

    private static IFlagManager Manager(TestHttpMessageHandler handler, string identifier, IZenmanageCache? cache, string? country)
    {
        var apiClient = new ApiClient("srv_test", "https://api.zenmanage.com", NullLogger.Instance, false, new HttpClient(handler));
        var context = new Context("user", identifier: identifier);
        if (country is not null)
        {
            context.AddAttribute(new Contexting.Attribute("country", [country]));
        }

        return new FlagManager(apiClient, cache ?? new NullCache(), new RuleEngine(), 60, NullLogger.Instance).WithContext(context);
    }
}
