using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Zenmanage.Caching;
using Zenmanage.Contexting;
using Zenmanage.Defaults;
using Zenmanage.Exceptions;
using Zenmanage.Flagging;
using Zenmanage.Rules;

namespace Zenmanage.Tests;

public sealed class FlagManagerTests
{
    [Fact]
    public async Task SingleAsync_EvaluatesJsonFlag_AsKnownType()
    {
        var flagData = new FlagData("1", FlagType.Json, "json-flag", "Json Flag", TestData.JsonTarget("""{"a":1}"""), Array.Empty<Rule>());
        var manager = CreateManager(flagData);

        var flag = await manager.SingleAsync("json-flag");

        Assert.Equal(1, flag.AsJson().GetProperty("a").GetInt32());
    }

    [Fact]
    public async Task AllAsync_IncludesJsonFlag_AlongsideOtherTypes()
    {
        var flagData = new FlagData("1", FlagType.Json, "json-flag", "Json Flag", TestData.JsonTarget("[1,2,3]"), Array.Empty<Rule>());
        var manager = CreateManager(flagData);

        var flags = await manager.AllAsync();

        Assert.Contains(flags, f => f.Key == "json-flag");
    }

    [Fact]
    public async Task SingleAsync_UsesInlineDictionaryDefault_AsJsonFlag_WhenFlagMissing()
    {
        var manager = CreateManager(Array.Empty<FlagData>());

        var flag = await manager.SingleAsync("missing-flag", new Dictionary<string, object> { ["a"] = 1 });

        Assert.Equal(1, flag.AsJson().GetProperty("a").GetInt32());
    }

    [Fact]
    public async Task SingleAsync_UsesInlineListDefault_AsJsonFlag_WhenFlagMissing()
    {
        var manager = CreateManager(Array.Empty<FlagData>());

        var flag = await manager.SingleAsync("missing-flag", new List<int> { 1, 2, 3 });

        Assert.Equal(3, flag.AsJson().GetArrayLength());
    }

    [Fact]
    public async Task SingleAsync_UsesDefaultsCollectionJsonElement_WhenFlagMissing()
    {
        var jsonDefault = JsonDocument.Parse("""{"nested":true}""").RootElement;
        var defaults = new DefaultsCollection().Add("missing-flag", jsonDefault);
        var manager = CreateManager(Array.Empty<FlagData>()).WithDefaults(defaults);

        var flag = await manager.SingleAsync("missing-flag");

        Assert.True(flag.AsJson().GetProperty("nested").GetBoolean());
    }
    [Fact]
    public async Task SingleAsync_UsesInlineDefault_WhenFlagMissing()
    {
        var manager = CreateManager(Array.Empty<FlagData>());

        var flag = await manager.SingleAsync("missing-flag", true);

        Assert.True(flag.IsEnabled());
    }

    [Fact]
    public async Task SingleAsync_UsesDefaultsCollection_WhenFlagMissing()
    {
        var defaults = new DefaultsCollection().Add("missing-flag", "fallback");
        var manager = CreateManager(Array.Empty<FlagData>()).WithDefaults(defaults);

        var flag = await manager.SingleAsync("missing-flag");

        Assert.Equal("fallback", flag.AsString());
    }

    [Fact]
    public async Task SingleAsync_Throws_WhenFlagMissingAndNoDefaultExists()
    {
        var manager = CreateManager(Array.Empty<FlagData>());

        var exception = await Assert.ThrowsAsync<EvaluationException>(() => manager.SingleAsync("missing-flag"));

        Assert.Equal("Flag not found: missing-flag", exception.Message);
    }

    [Fact]
    public async Task AllAsync_EvaluatesRulesAgainstContext()
    {
        var flagData = new FlagData(
            "1",
            FlagType.String,
            "checkout-flow",
            "Checkout Flow",
            TestData.StringTarget("fallback"),
            new[] { TestData.Rule("country", "equal", "US", "one-page") });

        var manager = CreateManager(flagData).WithContext(new Context("user", identifier: "user-1", attributes: new[]
        {
            new ContextAttribute("country", new[] { "US" })
        }));

        var flags = await manager.AllAsync();

        Assert.Single(flags);
        Assert.Equal("one-page", flags[0].AsString());
    }

    [Fact]
    public async Task AllAsync_EvaluatesContainsRule()
    {
        var flagData = new FlagData(
            "1",
            FlagType.String,
            "email-check",
            "Email Check",
            TestData.StringTarget("default"),
            new[] { TestData.Rule("email", "contains", "@example.com", "matched") });

        var manager = CreateManager(flagData).WithContext(new Context("user", identifier: "user-1", attributes: new[]
        {
            new ContextAttribute("email", new[] { "alice@example.com" })
        }));

        var flags = await manager.AllAsync();

        Assert.Single(flags);
        Assert.Equal("matched", flags[0].AsString());
    }

    [Fact]
    public async Task AllAsync_EvaluatesNotContainsRule()
    {
        var flagData = new FlagData(
            "1",
            FlagType.String,
            "email-check",
            "Email Check",
            TestData.StringTarget("default"),
            new[] { TestData.Rule("email", "notcontains", "@other.com", "matched") });

        var manager = CreateManager(flagData).WithContext(new Context("user", identifier: "user-1", attributes: new[]
        {
            new ContextAttribute("email", new[] { "alice@example.com" })
        }));

        var flags = await manager.AllAsync();

        Assert.Single(flags);
        Assert.Equal("matched", flags[0].AsString());
    }

    [Fact]
    public async Task SingleAsync_UsesRolloutTarget_WhenContextIsInBucket()
    {
        var flagData = new FlagData(
            "1",
            FlagType.Boolean,
            "rollout-flag",
            "Rollout Flag",
            TestData.BooleanTarget(false),
            Array.Empty<Rule>(),
            new RolloutData(TestData.BooleanTarget(true), Array.Empty<Rule>(), 50, "test-salt", "active"));

        var manager = CreateManager(flagData).WithContext(Context.Single("user", "user-0"));

        var flag = await manager.SingleAsync("rollout-flag");

        Assert.True(flag.IsEnabled());
    }

    [Fact]
    public async Task SingleAsync_UsesFallbackTarget_WhenContextIsOutsideBucket()
    {
        var flagData = new FlagData(
            "1",
            FlagType.Boolean,
            "rollout-flag",
            "Rollout Flag",
            TestData.BooleanTarget(false),
            Array.Empty<Rule>(),
            new RolloutData(TestData.BooleanTarget(true), Array.Empty<Rule>(), 50, "test-salt", "active"));

        var manager = CreateManager(flagData).WithContext(Context.Single("user", "user-2"));

        var flag = await manager.SingleAsync("rollout-flag");

        Assert.False(flag.IsEnabled());
    }

    [Fact]
    public async Task SingleAsync_ReportsUsageWithoutAnonymousContext()
    {
        var flagData = new FlagData("1", FlagType.Boolean, "simple", "Simple", TestData.BooleanTarget(true), Array.Empty<Rule>());
        var apiClient = new Helpers.FakeApiClient(new RulesResponse("1", new[] { flagData }));
        var manager = new FlagManager(apiClient, new NullCache(), new RuleEngine(), 60, NullLogger.Instance);

        _ = await manager.SingleAsync("simple");

        var usage = Assert.Single(apiClient.UsageReports);
        Assert.Equal("simple", usage.Key);
        Assert.Null(usage.Identifier);
        Assert.Null(usage.DefaultValue);
    }

    [Fact]
    public async Task SingleAsync_ReportsUsageWithInlineDefaultValue_WhenFlagMissing()
    {
        var apiClient = new Helpers.FakeApiClient(new RulesResponse("1", Array.Empty<FlagData>()));
        var manager = new FlagManager(apiClient, new NullCache(), new RuleEngine(), 60, NullLogger.Instance);

        _ = await manager.SingleAsync("missing-flag", true);

        var usage = Assert.Single(apiClient.UsageReports);
        Assert.Equal("missing-flag", usage.Key);
        Assert.Equal(true, usage.DefaultValue);
    }

    [Fact]
    public async Task SingleAsync_ReportsUsageWithDefaultsCollectionValue_WhenFlagMissing()
    {
        var apiClient = new Helpers.FakeApiClient(new RulesResponse("1", Array.Empty<FlagData>()));
        var defaults = new DefaultsCollection().Add("missing-flag", "fallback");
        var manager = new FlagManager(apiClient, new NullCache(), new RuleEngine(), 60, NullLogger.Instance).WithDefaults(defaults);

        _ = await manager.SingleAsync("missing-flag");

        var usage = Assert.Single(apiClient.UsageReports);
        Assert.Equal("missing-flag", usage.Key);
        Assert.Equal("fallback", usage.DefaultValue);
    }

    [Fact]
    public async Task SingleAsync_ReportsUsageWithInlineDefaultValue_WhenFlagFound()
    {
        var flagData = new FlagData("1", FlagType.Boolean, "simple", "Simple", TestData.BooleanTarget(true), Array.Empty<Rule>());
        var apiClient = new Helpers.FakeApiClient(new RulesResponse("1", new[] { flagData }));
        var manager = new FlagManager(apiClient, new NullCache(), new RuleEngine(), 60, NullLogger.Instance);

        _ = await manager.SingleAsync("simple", false);

        var usage = Assert.Single(apiClient.UsageReports);
        Assert.Equal("simple", usage.Key);
        Assert.Equal(false, usage.DefaultValue);
    }

    [Fact]
    public async Task SingleAsync_ReportsUsageWithDefaultsCollectionValue_WhenFlagFound()
    {
        var flagData = new FlagData("1", FlagType.String, "simple", "Simple", TestData.StringTarget("actual"), Array.Empty<Rule>());
        var apiClient = new Helpers.FakeApiClient(new RulesResponse("1", new[] { flagData }));
        var defaults = new DefaultsCollection().Add("simple", "fallback");
        var manager = new FlagManager(apiClient, new NullCache(), new RuleEngine(), 60, NullLogger.Instance).WithDefaults(defaults);

        _ = await manager.SingleAsync("simple");

        var usage = Assert.Single(apiClient.UsageReports);
        Assert.Equal("simple", usage.Key);
        Assert.Equal("fallback", usage.DefaultValue);
    }

    [Fact]
    public async Task AllAsync_FallsBackToDefaults_WhenRuleLoadingFails()
    {
        var defaults = new DefaultsCollection().Add("missing-flag", true);
        var manager = new FlagManager(new Helpers.FailingApiClient(), new NullCache(), new RuleEngine(), 60, NullLogger.Instance)
            .WithDefaults(defaults);

        var flags = await manager.AllAsync();

        var flag = Assert.Single(flags);
        Assert.Equal("missing-flag", flag.Key);
        Assert.True(flag.IsEnabled());
    }

    [Fact]
    public async Task SingleAsync_FallsBackToCollectionDefault_WhenRuleLoadingFails()
    {
        var defaults = new DefaultsCollection().Add("missing-flag", "fallback");
        var manager = new FlagManager(new Helpers.FailingApiClient(), new NullCache(), new RuleEngine(), 60, NullLogger.Instance)
            .WithDefaults(defaults);

        var flag = await manager.SingleAsync("missing-flag");

        Assert.Equal("fallback", flag.AsString());
    }

    [Fact]
    public async Task SingleAsync_FallsBackToInlineDefault_WhenRuleLoadingFails()
    {
        var manager = new FlagManager(new Helpers.FailingApiClient(), new NullCache(), new RuleEngine(), 60, NullLogger.Instance);

        var flag = await manager.SingleAsync("missing-flag", true);

        Assert.True(flag.IsEnabled());
    }

    [Fact]
    public async Task SingleAsync_ThrowsEvaluationException_WhenRuleLoadingFailsAndNoDefaultExists()
    {
        var manager = new FlagManager(new Helpers.FailingApiClient(), new NullCache(), new RuleEngine(), 60, NullLogger.Instance);

        var exception = await Assert.ThrowsAsync<EvaluationException>(() => manager.SingleAsync("missing-flag"));

        Assert.Equal("Flag not found: missing-flag (rules failed to load: Simulated API failure)", exception.Message);
    }

    [Fact]
    public async Task RefreshRulesAsync_PropagatesFailure_RatherThanFallingBack()
    {
        var manager = new FlagManager(new Helpers.FailingApiClient(), new NullCache(), new RuleEngine(), 60, NullLogger.Instance);

        await Assert.ThrowsAsync<FetchRulesException>(() => manager.RefreshRulesAsync());
    }

    [Fact]
    public async Task AllAsync_MergesDefaultsCollection_ForKeysMissingFromLoadedFlags()
    {
        var flagData = new FlagData("1", FlagType.Boolean, "loaded-flag", "Loaded Flag", TestData.BooleanTarget(true), Array.Empty<Rule>());
        var defaults = new DefaultsCollection().Add("loaded-flag", false).Add("only-in-defaults", "fallback");
        var manager = CreateManager(flagData).WithDefaults(defaults);

        var flags = await manager.AllAsync();

        Assert.Equal(2, flags.Count);
        Assert.True(flags.Single(f => f.Key == "loaded-flag").IsEnabled());
        Assert.Equal("fallback", flags.Single(f => f.Key == "only-in-defaults").AsString());
    }

    private static FlagManager CreateManager(params FlagData[] flags)
    {
        var apiClient = new Helpers.FakeApiClient(new RulesResponse("2026-02-24", flags));
        return new FlagManager(apiClient, new NullCache(), new RuleEngine(), 60, NullLogger.Instance);
    }
}