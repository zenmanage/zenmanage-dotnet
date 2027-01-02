using System.Diagnostics;
using System.Text.Json;
using Zenmanage.Caching;
using Zenmanage.Exceptions;
using Zenmanage.Flagging;
using Zenmanage.Tests.Helpers;
using static Zenmanage.Tests.Helpers.RulesFixtures;

namespace Zenmanage.Tests;

/// <summary>What the SDK keeps in its cache, and what another process or a restart makes of it.</summary>
public sealed class SavedRulesTests : IDisposable
{
    private readonly FakeApi api = new();
    private readonly FakeTime time = new();
    private readonly Recorder logger = new();
    private readonly RecordingCache cache = new();
    private readonly string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, true);
        }
    }

    /// <summary>An application that starts now, with whatever the cache has.</summary>
    private FlagManager Start(IZenmanageCache with, int ttl = Ttl) => Manager(api, with, time, ttl, logger);

    /// <summary>A cache of the SDK. Each call for files opens the directory anew, as a restart does.</summary>
    private Func<IZenmanageCache> SdkCache(string backend)
    {
        var memory = new InMemoryCache(time);
        return () => backend == "memory" ? memory : new FileSystemCache(directory, time);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("filesystem")]
    public async Task ARestartWithinTheTtl_UsesTheSavedRules_ForTheRestOfIt(string backend)
    {
        var saved = SdkCache(backend);
        await Serve(Start(saved()));
        time.Advance(Ttl - 10);

        var restarted = Start(saved());
        Assert.Equal("v1", await Serve(restarted));
        time.Advance(9);
        Assert.Equal("v1", await Serve(restarted));
        Assert.Equal(1, api.Requests);
        time.Advance(2);
        Assert.Equal("v2", await Serve(restarted));
    }

    [Theory]
    [InlineData("memory", 1, "v1")]
    [InlineData("filesystem", 1, "v1")]
    [InlineData("memory", ThirtyDays - 10, "v1")]
    [InlineData("filesystem", ThirtyDays - 10, "v1")]
    [InlineData("memory", ThirtyDays + 1, Default)]
    [InlineData("filesystem", ThirtyDays + 1, Default)]
    public async Task ARestartPastTheTtl_AsksTheApi_AndKeepsTheSavedRules_WhenThatFails(string backend, int pastTtl, string expected)
    {
        var saved = SdkCache(backend);
        await Serve(Start(saved()));
        time.Advance(Ttl + pastTtl);

        api.IsDown();
        var restarted = Start(saved());
        Assert.Equal(expected, await Serve(restarted));
        Assert.Equal(2, api.Requests);
        var served = expected == "v1" ? "keeping the old rules" : "falling back to configured defaults";
        Assert.Equal([$"Failed to load rules, {served}: the API is down (2)"], logger.Warnings);
        time.Advance(5);
        Assert.Equal(expected, await Serve(restarted));
        Assert.Equal(2, api.Requests);

        api.IsUp();
        Assert.Equal("v3", await Serve(Start(saved())));
    }

    [Fact]
    public async Task AnEntry_SaysWhenTheApiWasAsked_AndOutlivesTheTtl()
    {
        api.Answer = (_, _) =>
        {
            time.Advance(7);
            return Task.FromResult(RulesFile("v1"));
        };
        var asked = time.GetUtcNow();
        await Serve(Start(cache));

        Assert.Equal([$"get {CacheKey}", $"get {CacheKey}", $"set {CacheKey} {Ttl + ThirtyDays}"], cache.Calls);
        using var entry = JsonDocument.Parse(cache.Entries[CacheKey]);
        Assert.Equal(asked.ToUnixTimeMilliseconds() / 1000.0, entry.RootElement.GetProperty("zenmanage_asked_at").GetDouble());
        Assert.Equal("v1", cache.Saved);
    }

    [Theory]
    [InlineData(0, ThirtyDays)]
    [InlineData(-5, ThirtyDays)]
    [InlineData(int.MaxValue, int.MaxValue)]
    [InlineData(int.MaxValue - ThirtyDays, int.MaxValue)]
    public async Task TheLifetimeOfAnEntry_ForUnusualTtls(int ttl, int lifetime)
    {
        await Serve(Start(cache, ttl));

        Assert.Equal($"set {CacheKey} {lifetime}", cache.Calls.Last());
    }

    [Fact]
    public async Task TheEntriesOfOlderReleases_AreNeitherReadNorWritten()
    {
        string[] oldKeys = ["zenmanage_rules_v3", "zenmanage_rules_v3_client", "zenmanage_rules_v2", "zenmanage_rules"];
        foreach (var key in oldKeys)
        {
            cache.Entries[key] = Entry("old");
        }

        var flags = Start(cache);

        Assert.Equal("v1", await Serve(flags));
        await Refresh(flags);

        Assert.All(cache.Calls, call => Assert.Equal(CacheKey, call.Split(' ')[1]));
        Assert.All(oldKeys, key => Assert.Equal(Entry("old"), cache.Entries[key]));
    }

    [Fact]
    public async Task AnEntryWithoutATime_CountsAsNew()
    {
        cache.Entries[CacheKey] = Entry("mine");
        var flags = Start(cache);

        Assert.Equal("mine", await Serve(flags));
        time.Advance(Ttl - 1);
        Assert.Equal("mine", await Serve(flags));
        Assert.Equal(0, api.Requests);

        // After that it is as old as any other rules.
        time.Advance(2);
        Assert.Equal("v1", await Serve(flags));
    }

    [Fact]
    public async Task WithoutATtl_SavedRulesOnlyServeAnOutage()
    {
        await Serve(Start(cache, 0));

        Assert.Equal("v2", await Serve(Start(cache, 0)));
        api.IsDown();
        Assert.Equal("v2", await Serve(Start(cache, 0)));
        Assert.Equal(3, api.Requests);
    }

    [Theory]
    [InlineData("\"yesterday\"")]
    [InlineData("true")]
    [InlineData("-3")]
    [InlineData("{}")]
    [InlineData("1e999")]
    [InlineData("99999999999")]
    public async Task AnEntryWithATimeThatMakesNoSense_IsOld(string askedAt)
    {
        cache.Entries[CacheKey] = Entry("odd", askedAt);
        api.IsDown();
        Assert.Equal("odd", await Serve(Start(cache)));
        Assert.Equal(1, api.Requests);

        api.IsUp();
        Assert.Equal("v2", await Serve(Start(cache)));
        Assert.Equal("v2", cache.Saved);
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("null", 0)]
    [InlineData("[]", 0)]
    [InlineData("\"text\"", 0)]
    [InlineData("{}", 0)]
    [InlineData("{\"flags\":null}", 0)]
    [InlineData("{\"flags\":", 1)]
    [InlineData("{\"flags\":{}}", 1)]
    public async Task AnEntryThatCannotBeRead_IsReplaced(string entry, int warnings)
    {
        cache.Entries[CacheKey] = entry;

        Assert.Equal("v1", await Serve(Start(cache)));
        Assert.Equal("v1", cache.Saved);
        Assert.Equal(warnings, logger.Warnings.Length);
        Assert.All(logger.Warnings, warning => Assert.Contains("rules", warning, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AReload_UsesNewerRulesThatAnotherProcessSaved()
    {
        var flags = Start(cache);
        Assert.Equal("v1", await Serve(flags));
        time.Advance(Ttl - 10);
        await Refresh(Start(cache));
        time.Advance(11);

        Assert.Equal("v2", await Serve(flags));
        Assert.Equal(2, api.Requests);
        time.Advance(Ttl - 10);
        Assert.Equal("v3", await Serve(flags));
    }

    [Fact]
    public async Task AFailedReload_UsesNewerRulesThatAnotherProcessSaved()
    {
        var flags = Start(cache);
        Assert.Equal("v1", await Serve(flags));
        time.Advance(1);
        await Refresh(Start(cache));
        time.Advance(Ttl + 1);

        api.IsDown();
        Assert.Equal("v2", await Serve(flags));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASlowLoad_DoesNotPutOlderRulesBack(bool isRefresh)
    {
        var slow = Start(cache);
        var gate = api.Hold(1);
        var load = isRefresh ? Refresh(slow) : Serve(slow);
        await gate.Reached;

        time.Advance(40);
        await Refresh(Start(cache));
        gate.Open();
        await load;

        Assert.Equal("v2", cache.Saved);
        Assert.Equal("v2", await Serve(slow));
        Assert.Equal(2, api.Requests);
        Assert.Empty(logger.Warnings);
    }

    [Theory]
    [InlineData(Ttl, 3, "v3")]
    [InlineData(0, 2, "v2")]
    public async Task NewerRulesOfAnotherProcess_AreUsedForTheRestOfTheirTtl(int ttl, int requests, string expected)
    {
        var slow = Start(cache, ttl);
        var gate = api.Hold(1);
        var load = Refresh(slow);
        await gate.Reached;
        time.Advance(1);
        await Refresh(Start(cache, ttl));
        time.Advance(50);
        gate.Open();
        await load;

        time.Advance(Ttl - 51);
        Assert.Equal("v2", await Serve(slow));
        time.Advance(2);
        Assert.Equal(expected, await Serve(slow));
        Assert.Equal(requests, api.Requests);
    }

    [Theory]
    [InlineData(30, "theirs")]
    [InlineData(31, "v1")]
    public async Task ATimeInTheFuture_OnlyCounts_WhenTwoClocksCanDifferByIt(int ahead, string expected)
    {
        api.Answer = (_, _) =>
        {
            cache.Entries[CacheKey] = Entry("theirs", time.GetUtcNow().AddSeconds(ahead));
            return Task.FromResult(RulesFile("v1"));
        };

        await Refresh(Start(cache));
        Assert.Equal(expected, cache.Saved);
    }

    [Fact]
    public async Task AClockThatWasSetBack_DoesNotBringTheReplacedRulesBack()
    {
        var flags = Start(cache);
        Assert.Equal("v1", await Serve(flags));

        time.MoveWallClock(TimeSpan.FromSeconds(-20));
        await Refresh(flags);
        Assert.Equal("v2", await Serve(flags));
        Assert.Equal("v2", cache.Saved);

        time.MoveWallClock(TimeSpan.FromDays(-400));
        await Refresh(flags);
        Assert.Equal("v3", await Serve(flags));
        Assert.Equal("v3", cache.Saved);
    }

    /// <summary>The cache then still has them, and they can say they are newer than what is in memory.</summary>
    [Theory]
    [InlineData(false, -2)]
    [InlineData(false, -2, 0)]
    [InlineData(false, -2, 3, -2)]
    [InlineData(true, -2)]
    [InlineData(true, -2, 0)]
    public async Task ReplacedRules_StayAway_WhenSavingTheNewerOnesFailed(bool restarts, params int[] clockChangesInHours)
    {
        var flags = Start(cache);
        Assert.Equal("v1", await Serve(flags));
        cache.OnSet = _ => throw new IOException("disk full");
        if (restarts)
        {
            flags = Start(cache);
        }

        foreach (var hours in clockChangesInHours)
        {
            time.MoveWallClock(TimeSpan.FromHours(hours));
            time.Advance(1);
            await Refresh(flags);
        }

        var newest = $"v{clockChangesInHours.Length + 1}";
        Assert.Equal(newest, await Serve(flags));
        api.IsDown();

        // By now they don't say that they are from the future.
        time.Advance(2 * Ttl);
        Assert.Equal(newest, await Serve(flags));
        Assert.Equal("v1", cache.Saved);
    }

    [Fact]
    public async Task AFailedFirstRefresh_UsesSavedRules_AndTheNextLoadStillAsks()
    {
        await Serve(Start(cache));
        var restarted = Start(cache);
        api.IsDown();

        await Assert.ThrowsAsync<FetchRulesException>(() => Refresh(restarted));
        Assert.Equal("v1", await Serve(restarted));
        Assert.Equal(2, api.Requests);
        time.Advance(31);
        Assert.Equal("v1", await Serve(restarted));
        Assert.Equal(3, api.Requests);
    }

    [Fact]
    public async Task AfterAFailedRefresh_SavedRulesFromBeforeIt_AreNotUsed_UntilTheApiAnswers()
    {
        var flags = Start(cache);
        Assert.Equal("v1", await Serve(flags));
        time.Advance(1);
        await Refresh(Start(cache));
        api.IsDown();
        await Assert.ThrowsAsync<FetchRulesException>(() => Refresh(flags));

        // The cache has v2, which is newer than v1 and within its TTL, but older than the refresh.
        time.Advance(31);
        Assert.Equal("v1", await Serve(flags));
        Assert.Equal(4, api.Requests);
        time.Advance(31);
        Assert.Equal("v1", await Serve(flags));
        Assert.Equal(5, api.Requests);
        api.IsUp();
        time.Advance(31);
        Assert.Equal("v6", await Serve(flags));
    }

    /// <summary>Ways for a cache to break: when it is read, or when it is written.</summary>
    public static TheoryData<string, bool> BrokenCaches()
    {
        var data = new TheoryData<string, bool>();
        foreach (var how in new[] { "throws", "faults", "cancels", "null", "hangs", "hangs, ignoring its token" })
        {
            data.Add(how, false);
            data.Add(how, true);
        }

        return data;
    }

    private sealed class BrokenCache(string how, bool isWrite) : IZenmanageCache
    {
        public Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
            => isWrite ? Task.FromResult<string?>(null) : Break<string?>(cancellationToken);

        public Task SetAsync(string key, string value, int ttlSeconds, CancellationToken cancellationToken = default)
            => isWrite ? Break<string?>(cancellationToken) : Task.CompletedTask;

        public Task<bool> HasAsync(string key, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task ClearAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        private Task<T> Break<T>(CancellationToken cancellationToken) => how switch
        {
            "throws" => throw new InvalidOperationException("no connection"),
            "faults" => Task.FromException<T>(new CacheException("no connection")),
            "cancels" => Task.FromException<T>(new TaskCanceledException("no answer")),
            "null" => null!,
            "hangs" => new TaskCompletionSource<T>().Task.WaitAsync(cancellationToken),
            _ => new TaskCompletionSource<T>().Task,
        };
    }

    [Theory]
    [MemberData(nameof(BrokenCaches))]
    public async Task ABrokenCache_CostsNoRules_AndIsLoggedOnceForEachLoad(string how, bool isWrite)
    {
        var flags = Start(new BrokenCache(how, isWrite));
        flags.RuleStore.CacheTimeout = TimeSpan.FromMilliseconds(how.StartsWith("hangs", StringComparison.Ordinal) ? 50 : 10_000);

        Assert.Equal("v1", await Serve(flags));
        Assert.Equal("v1", await Serve(flags));
        var warning = Assert.Single(logger.Warnings);
        Assert.StartsWith(isWrite ? "Failed to save the rules to the cache: " : "Failed to read the rules from the cache: ", warning, StringComparison.Ordinal);

        await Refresh(flags);
        Assert.Equal("v2", await Serve(flags));
        Assert.Equal(2, logger.Warnings.Length);

        api.IsDown();
        time.Advance(Ttl + 1);
        Assert.Equal("v2", await Serve(flags));
        Assert.NotEmpty(await flags.AllAsync());
        Assert.Equal(3, api.Requests);
    }

    [Fact]
    public async Task ACacheThatNeverAnswers_KeepsALoadWaitingOnce()
    {
        cache.OnGet = _ => new TaskCompletionSource().Task;
        var flags = Start(cache);
        flags.RuleStore.CacheTimeout = TimeSpan.FromMilliseconds(50);

        Assert.Equal("v1", await Serve(flags));
        await Refresh(flags);
        Assert.Equal([$"get {CacheKey}", $"get {CacheKey}"], cache.Calls);

        cache.OnGet = null;
        await Refresh(flags);
        Assert.Equal("v3", cache.Saved);
    }

    [Fact]
    public async Task ACacheThatIsSlowToFail_LeavesLessTimeForTheSave()
    {
        cache.OnGet = async _ =>
        {
            await Task.Delay(TimeSpan.FromSeconds(1.5));
            throw new IOException("no connection");
        };
        cache.OnSet = _ => new TaskCompletionSource().Task;
        var flags = Start(cache);
        flags.RuleStore.CacheTimeout = TimeSpan.FromSeconds(2);

        var clock = Stopwatch.StartNew();
        Assert.Equal("v1", await Serve(flags));

        Assert.InRange(clock.Elapsed.TotalSeconds, 1.4, 3.2);
        Assert.Equal([$"get {CacheKey}", $"set {CacheKey} {Ttl + ThirtyDays}"], cache.Calls);
    }

    [Fact]
    public async Task ACacheThatThrowsWhenItIsRead_StillGetsTheNewRules()
    {
        cache.OnGet = _ => throw new TimeoutException("no answer");

        Assert.Equal("v1", await Serve(Start(cache)));
        Assert.Equal("v1", cache.Saved);
    }

    [Fact]
    public async Task ABrokenCacheInAnOutage_ServesTheDefaults()
    {
        api.IsDown();
        Assert.Equal(Default, await Serve(Start(new BrokenCache("throws", false))));
        Assert.Equal(2, logger.Warnings.Length);
    }

    [Fact]
    public void ACallToTheCache_IsLimitedToTenSeconds()
        => Assert.Equal(TimeSpan.FromSeconds(10), Start(cache).RuleStore.CacheTimeout);
}
