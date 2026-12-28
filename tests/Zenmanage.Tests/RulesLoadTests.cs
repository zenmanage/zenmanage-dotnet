using System.Text.Json;
using Zenmanage.Caching;
using Zenmanage.Contexting;
using Zenmanage.Defaults;
using Zenmanage.Exceptions;
using Zenmanage.Flagging;
using Zenmanage.Tests.Helpers;
using static Zenmanage.Tests.Helpers.RulesFixtures;

namespace Zenmanage.Tests;

/// <summary>When the rules are loaded, what happens when that fails, and that a manager and its copies share it all.</summary>
public sealed class RulesLoadTests
{
    private readonly FakeApi api = new();
    private readonly FakeTime time = new();
    private readonly Recorder logger = new();

    private FlagManager Start(int ttl = Ttl, IZenmanageCache? cache = null) => Manager(api, cache, time, ttl, logger);

    private static async Task AssertAllServe(string expected, IFlagManager flags, IEnumerable<IFlagManager> early)
    {
        foreach (var each in early.Append(flags).Concat(CopiesOf(flags)))
        {
            Assert.Equal(expected, await Serve(each));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ManagerAndCopies_ShareTheRules_WhicheverLoadsThem(int first)
    {
        var flags = Start();
        var early = CopiesOf(flags);

        Assert.Equal("v1", await Serve(early.Append(flags).ElementAt(first)));
        await AssertAllServe("v1", flags, early);
        Assert.Equal(1, api.Requests);

        await Refresh(early[2]);
        await AssertAllServe("v2", flags, early);
        Assert.Equal(2, api.Requests);
    }

    [Fact]
    public async Task ManagerAndCopies_ShareTheIdentifierHash()
    {
        var marker = new Rules.IdentifierHash("sha256", "salt");
        var file = RulesFixtures.Entry("base").Replace(
            "\"key\"",
            """
            "rules":[{"clauses":[{"selector":"context","comparer":"equal","values":[{"identifier":"DIGEST","type":"user"}]}],"value":{"value":{"string":"matched"}}}],"key"
            """.Replace("DIGEST", marker.Digest("1"), StringComparison.Ordinal),
            StringComparison.Ordinal);
        var rules = JsonSerializer.Deserialize<RulesResponse>(file, Internal.Serialization.JsonOptions)! with { IdentifierHash = marker };
        api.Answer = (_, _) => Task.FromResult(rules);
        var flags = Start();
        var early = flags.WithContext(Context.Single("user", "1"));

        Assert.Equal("base", await Serve(flags));
        Assert.Equal("matched", await Serve(early));
        Assert.Equal(1, api.Requests);
    }

    [Fact]
    public async Task Rules_AreLoadedAgain_AfterTheTtl()
    {
        var flags = Start();
        var early = CopiesOf(flags);
        await Serve(flags);

        time.Advance(Ttl - 1);
        await AssertAllServe("v1", flags, early);
        time.Advance(2);
        await AssertAllServe("v2", flags, early);
        Assert.Equal(2, api.Requests);
    }

    [Theory]
    [InlineData(Ttl, 30)]
    [InlineData(10, 10)]
    public async Task AfterAFailedLoad_NoEvaluationAsks_UntilTheWaitIsOver(int ttl, int wait)
    {
        api.IsDown();
        var flags = Start(ttl);
        var early = CopiesOf(flags);
        await AssertAllServe(Default, flags, early);
        Assert.Equal(1, api.Requests);

        time.Advance(wait - 1);
        await AssertAllServe(Default, flags, early);
        Assert.Equal(1, api.Requests);
        time.Advance(2);
        await AssertAllServe(Default, flags, early);
        Assert.Equal(2, api.Requests);

        api.IsUp();
        time.Advance(wait + 1);
        await AssertAllServe("v3", flags, early);
    }

    [Theory]
    [InlineData(Ttl, 30)]
    [InlineData(10, 10)]
    public async Task OldRules_Stay_WhenTheReloadFails(int ttl, int wait)
    {
        var flags = Start(ttl);
        var early = CopiesOf(flags);
        await Serve(flags);
        api.IsDown();

        time.Advance(ttl + 1);
        await AssertAllServe("v1", flags, early);
        time.Advance(wait - 1);
        await AssertAllServe("v1", flags, early);
        Assert.Equal(2, api.Requests);
        time.Advance(2);
        await AssertAllServe("v1", flags, early);
        Assert.Equal(3, api.Requests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task WithoutATtl_RulesInMemoryNeverExpire_AndTheWaitIsThirtySeconds(int ttl)
    {
        api.IsDown();
        var flags = Start(ttl);
        await Serve(flags);
        time.Advance(29);
        await Serve(flags);
        Assert.Equal(1, api.Requests);

        api.IsUp();
        time.Advance(2);
        Assert.Equal("v2", await Serve(flags));
        time.Advance(400.0 * 24 * 3600);
        time.MoveWallClock(TimeSpan.FromDays(-4000));
        Assert.Equal("v2", await Serve(flags));
    }

    [Fact]
    public async Task TheLongestTtl_DoesNotOverflow()
    {
        var flags = Start(int.MaxValue);
        await Serve(flags);
        time.Advance(int.MaxValue - 1.0);
        Assert.Equal("v1", await Serve(flags));
        time.Advance(2);
        Assert.Equal("v2", await Serve(flags));
    }

    [Fact]
    public async Task Rules_AreDue_WhenEitherClockSaysSo()
    {
        var flags = Start();
        await Serve(flags);

        // A device that slept: only the wall clock went on.
        time.MoveWallClock(TimeSpan.FromSeconds(Ttl + 1));
        Assert.Equal("v2", await Serve(flags));
        time.MoveMonotonicClock(TimeSpan.FromSeconds(Ttl + 1));
        Assert.Equal("v3", await Serve(flags));
    }

    [Theory]
    [InlineData(-20, 1)]
    [InlineData(-31, 2)]
    [InlineData(-4000000, 2)]
    [InlineData(4000000, 2)]
    public async Task AWallClockThatWasSet_CostsOneLoadAtMost(int seconds, int requests)
    {
        var flags = Start();
        await Serve(flags);

        time.MoveWallClock(TimeSpan.FromSeconds(seconds));
        await Serve(flags);
        await Serve(flags);
        time.Advance(Ttl - 1);
        await Serve(flags);

        Assert.Equal(requests, api.Requests);
    }

    [Fact]
    public async Task Refresh_IgnoresTheWait()
    {
        api.IsDown();
        var flags = Start();
        await Serve(flags);
        api.IsUp();

        await Refresh(flags);

        Assert.Equal("v2", await Serve(flags));
        Assert.Equal(2, api.Requests);
    }

    [Fact]
    public async Task AFailedRefresh_Throws_KeepsTheOldRules_AndStartsTheWaitAgain()
    {
        var cache = new RecordingCache();
        var flags = Start(cache: cache);
        var early = CopiesOf(flags);
        await Serve(flags);
        api.IsDown();
        time.Advance(5);

        await Assert.ThrowsAsync<FetchRulesException>(() => Refresh(flags));
        time.Advance(20);
        var exception = await Assert.ThrowsAsync<FetchRulesException>(() => Refresh(early[0]));
        Assert.Equal("the API is down (3)", exception.Message);
        time.Advance(29);
        await AssertAllServe("v1", flags, early);
        Assert.Equal(3, api.Requests);

        // The cache still has v1, well within its TTL, but the refresh was to replace it.
        time.Advance(2);
        await AssertAllServe("v1", flags, early);
        Assert.Equal(4, api.Requests);
        time.Advance(31);
        api.IsUp();
        await AssertAllServe("v5", flags, early);

        // From here on the cache counts again.
        time.Advance(31);
        await AssertAllServe("v5", flags, early);
        Assert.Equal(5, api.Requests);
    }

    [Fact]
    public async Task AFailedFirstRefresh_StartsTheWait()
    {
        api.IsDown();
        var flags = Start();
        await Assert.ThrowsAsync<FetchRulesException>(() => Refresh(flags));

        Assert.Equal(Default, await Serve(flags));
        time.Advance(29);
        Assert.Equal(Default, await Serve(flags));
        Assert.Equal(1, api.Requests);
        time.Advance(2);
        await Serve(flags);
        Assert.Equal(2, api.Requests);
    }

    public static TheoryData<Exception> AnyExceptions() => new()
    {
        new InvalidRulesException("bad file"),
        new InvalidOperationException("a bug"),
        new OutOfMemoryException("too much"),
        new NullReferenceException(),
        new OperationCanceledException("nobody asked"),
        new TaskCanceledException("timed out", new TimeoutException("too slow")),
    };

    [Theory]
    [MemberData(nameof(AnyExceptions))]
    public async Task AnyException_IsAFailedLoad(Exception thrown)
    {
        api.Answer = (_, _) => throw thrown;
        var flags = Start();

        Assert.Equal(Default, await Serve(flags));
        Assert.Equal(Default, await Serve(flags));
        Assert.Equal(1, api.Requests);
        Assert.Single(logger.Warnings);

        var refresh = flags.RefreshRulesAsync();
        var exception = await Record.ExceptionAsync(() => refresh.WaitAsync(Patience));
        // One that nobody cancelled doesn't look as if somebody did.
        Assert.False(refresh.IsCanceled);
        if (thrown is OperationCanceledException)
        {
            Assert.Same(thrown, Assert.IsType<FetchRulesException>(exception).InnerException);
        }
        else
        {
            Assert.Same(thrown, exception);
        }
    }

    [Fact]
    public async Task AnApiClientThatReturnsNull_IsAFailedLoad()
    {
        api.Answer = (_, _) => null!;
        var flags = Start();

        Assert.Equal(Default, await Serve(flags));
        Assert.Single(logger.Warnings);
        await Assert.ThrowsAnyAsync<Exception>(() => Refresh(flags));
    }

    [Fact]
    public async Task AllAsync_FillsInTheDefaults_WithAndWithoutRules_AndReturnsTheSameKindOfList()
    {
        api.IsDown();
        var flags = Start().WithDefaults(new DefaultsCollection().Add("flag", "collected").Add("other", true));

        var without = await flags.AllAsync().WaitAsync(Patience);
        Assert.Equal(["flag:collected", "other:True"], without.Select(flag => $"{flag.Key}:{flag.GetValue()}"));

        api.IsUp();
        await Refresh(flags);
        var with = await flags.AllAsync();
        Assert.Equal(["flag:v2", "other:True"], with.Select(flag => $"{flag.Key}:{flag.GetValue()}"));
        Assert.Equal(with.GetType(), without.GetType());
        Assert.Equal(with.GetType(), (await Manager(new FakeApi { Answer = (_, _) => throw new TimeoutException() }).AllAsync()).GetType());
    }

    [Fact]
    public async Task SingleAsync_WithoutAnyDefault_NamesTheLoadError_AlsoDuringTheWait()
    {
        var error = new FetchRulesException("the API is down", new IOException("no route"));
        api.Answer = (_, _) => throw error;
        var flags = Start();

        for (var i = 0; i < 2; i++)
        {
            var exception = await Assert.ThrowsAsync<EvaluationException>(() => flags.SingleAsync("flag").WaitAsync(Patience));
            Assert.Equal("Flag not found: flag (rules failed to load: the API is down: no route)", exception.Message);
            Assert.Same(error, exception.InnerException);
        }

        Assert.Equal(1, api.Requests);
        api.IsUp();
        await Refresh(flags);
        var missing = await Assert.ThrowsAsync<EvaluationException>(() => flags.SingleAsync("missing"));
        Assert.Equal("Flag not found: missing", missing.Message);
        Assert.Null(missing.InnerException);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedLoad_IsLoggedOnce(bool hasRules)
    {
        var flags = Start();
        var expected = "Failed to load rules, falling back to configured defaults: the API is down (1)";
        if (hasRules)
        {
            await Serve(flags);
            time.Advance(Ttl + 1);
            expected = "Failed to load rules, keeping the old rules: the API is down (2)";
        }

        api.IsDown();
        for (var i = 0; i < 3; i++)
        {
            await Serve(flags);
        }

        Assert.Equal([expected], logger.Warnings);

        // The next failed load has a warning of its own, however many evaluations share it.
        time.Advance(31);
        await Task.WhenAll(Enumerable.Range(0, 12).Select(number => Serve(CopiesOf(flags)[number % 3])));
        Assert.Equal(2, logger.Warnings.Length);
        await Assert.ThrowsAsync<FetchRulesException>(() => Refresh(flags));
        Assert.Equal(3, logger.Warnings.Length);
        Assert.All(logger.Entries.Where(entry => entry.Exception is not null), entry => Assert.IsType<FetchRulesException>(entry.Exception));
    }

    [Fact]
    public async Task TheWarning_SaysMoreThanAnExceptionWithoutAMessage()
    {
        api.Answer = (_, _) => throw new InvalidOperationException(" ");

        await Serve(Start());

        Assert.EndsWith(": InvalidOperationException", Assert.Single(logger.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheRealClocks_Work()
    {
        var flags = new FlagManager(api, new InMemoryCache(), new Rules.RuleEngine(), Ttl, logger);

        Assert.Equal("v1", await Serve(flags));
        Assert.Equal("v1", await Serve(flags));
        Assert.Equal(1, api.Requests);
    }
}
