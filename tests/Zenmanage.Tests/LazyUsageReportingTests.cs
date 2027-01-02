using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Zenmanage.Api;
using Zenmanage.Caching;
using Zenmanage.Contexting;
using Zenmanage.Defaults;
using Zenmanage.Exceptions;
using Zenmanage.Flagging;
using Zenmanage.Rules;
using Attribute = Zenmanage.Contexting.Attribute;

namespace Zenmanage.Tests;

/// <summary>A flag from AllAsync() reports its usage once, when its value is first read.</summary>
public sealed class LazyUsageReportingTests
{
    private readonly ReportingApiClient api = new();

    public static TheoryData<string, Func<Flag, object>> Reads => new()
    {
        { nameof(Flag.IsEnabled), flag => flag.IsEnabled() },
        { nameof(Flag.GetValue), flag => flag.GetValue() },
        { nameof(Flag.AsBool), flag => flag.AsBool() },
        { nameof(Flag.AsString), flag => flag.AsString() },
        { nameof(Flag.AsNumber), flag => flag.AsNumber() },
        { nameof(Flag.AsJson), flag => flag.AsJson() },
    };

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task EachWayToReadTheValueReportsOnce(string name, Func<Flag, object> read)
    {
        var flag = await TextAsync(Flags());

        read(flag);
        read(flag);

        Assert.True(api.Reports.Count == 1, name);
        Assert.Equal(("text", null, null), api.Reports.Single());
    }

    [Fact]
    public async Task NothingElseReports()
    {
        var flag = await TextAsync(Flags());

        Assert.Equal(("text", "Text", FlagType.String, "1"), (flag.Key, flag.Name, flag.Type, flag.Version));
        Assert.Empty(flag.Rules);
        Assert.Null(flag.Rollout);
        Assert.Equal("hello", flag.Target.Value.Value.String);
        Assert.Equal("hello", Flag.FromData(flag.ToData()).AsString());
        Assert.Contains("hello", JsonSerializer.Serialize(flag), StringComparison.Ordinal);
        Assert.Empty(api.Reports);
    }

    [Fact]
    public async Task AFlagReportsOnceOnAnyThreadAndEachCallStartsOver()
    {
        var flags = Flags();
        var flag = await TextAsync(flags);

        Parallel.For(0, 200, _ => Assert.Equal("hello", flag.AsString()));
        Assert.Single(api.Reports);

        (await TextAsync(flags)).AsString();
        Assert.Equal(2, api.Reports.Count);
    }

    [Fact]
    public async Task TheReportIsTheOneSingleAsyncSends()
    {
        var context = new Context("user", "Ada", "u-1", [new Attribute("plan", ["pro"])]);
        var fallback = new Dictionary<string, object> { ["MaxItems"] = new Limit { Value = 1 } };
        var flags = Flags().WithContext(context).WithDefaults(DefaultsCollection.FromDictionary(new Dictionary<string, object> { ["text"] = fallback }));
        (await flags.SingleAsync("text")).AsString();
        var flag = await TextAsync(flags);

        context.AddAttribute(new Attribute("added", ["later"]));
        ((Limit)fallback["MaxItems"]).Value = 2;
        flag.AsString();

        Assert.Equal(2, api.Reports.Count);
        Assert.Single(api.Reports.Distinct());
        Assert.Equal("""{"MaxItems":{"Value":1}}""", api.Reports.First().DefaultValue);
    }

    [Fact]
    public async Task FlagsFromTheDefaultsReport()
    {
        api.IsDown = true;

        var flag = Assert.Single(await Flags().WithDefaults(new DefaultsCollection().Add("limit", 5)).AllAsync());
        Assert.Equal(5, flag.AsNumber());

        Assert.Equal([("limit", null, "5")], api.Reports);
    }

    [Fact]
    public async Task ADefaultThatCanNotBeWrittenAsJsonDoesNotFailAllAsync()
    {
        static IEnumerable<int> Broken()
        {
            yield return 1;
            throw new InvalidOperationException("broken");
        }

        var defaults = DefaultsCollection.FromDictionary(new Dictionary<string, object> { ["text"] = Broken() });

        Assert.Single(await Flags().WithDefaults(defaults).AllAsync());
    }

    private sealed class Limit
    {
        public int Value { get; set; }
    }

    private FlagManager Flags()
        => new(api, new InMemoryCache(), new RuleEngine(), 3600, NullLogger.Instance);

    private static async Task<Flag> TextAsync(IFlagManager flags)
        => (await flags.AllAsync()).Single(flag => flag.Key == "text");

    /// <summary>Keeps what each report sends, encoded when it is made, as the real client does.</summary>
    private sealed class ReportingApiClient()
        : ApiClient("srv_test", "https://api.zenmanage.com", NullLogger.Instance, true, new HttpClient())
    {
        public ConcurrentQueue<(string Key, string? Context, string? DefaultValue)> Reports { get; } = new();

        public bool IsDown { get; set; }

        public override Task<RulesResponse> GetRulesAsync(CancellationToken cancellationToken = default)
            => IsDown
                ? throw new FetchRulesException("down")
                : Task.FromResult(new RulesResponse("1", [new FlagData("1", FlagType.String, "text", "Text",
                    new FlagTarget(null, null, null, null, new FlagValueData(null, new TypedValue(String: "hello"))), [])]));

        public override Task ReportUsageAsync(string key, Context? context, object? defaultValue = null, CancellationToken cancellationToken = default)
        {
            Reports.Enqueue((key, Encode(context?.ToData()), Encode(defaultValue)));
            return Task.CompletedTask;
        }

        private static string? Encode(object? value) => value is null ? null : JsonSerializer.Serialize(value);
    }
}
