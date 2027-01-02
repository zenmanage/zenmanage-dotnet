using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Zenmanage.Api;
using Zenmanage.Caching;
using Zenmanage.Defaults;
using Zenmanage.Exceptions;
using Zenmanage.Flagging;
using Zenmanage.Rules;

namespace Zenmanage.Tests.Helpers;

/// <summary>What the tests of loading the rules share. Every rules file has one flag, whose value tells which file it is.</summary>
internal static class RulesFixtures
{
    /// <summary>The key of <see cref="FakeApi"/>.</summary>
    public const string CacheKey = "zenmanage_dotnet_rules_v1_eee5d965d3ef6261";
    public const string Default = "default";
    public const int Ttl = 3600;
    public const int ThirtyDays = 30 * 24 * 3600;

    // Long enough that only a test that is really stuck reaches it.
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    public static RulesResponse RulesFile(string value)
        => new("1", [new FlagData("1", FlagType.String, "flag", "Flag", TestData.StringTarget(value))]);

    /// <summary>A cache entry, with a time in Unix seconds as JSON or none.</summary>
    public static string Entry(string value, string? askedAt = null)
        => """{"version":"1","flags":[{"version":"1","type":"string","key":"flag","name":"Flag","target":{"value":{"value":{"string":"VALUE"}}}}]"""
                .Replace("VALUE", value, StringComparison.Ordinal)
            + (askedAt is null ? "}" : $",\"zenmanage_asked_at\":{askedAt}}}");

    public static string Entry(string value, DateTimeOffset askedAt)
        => Entry(value, (askedAt.ToUnixTimeMilliseconds() / 1000.0).ToString(CultureInfo.InvariantCulture));

    public static FlagManager Manager(ApiClient api, IZenmanageCache? cache = null, TimeProvider? time = null, int ttl = Ttl, ILogger? logger = null)
        => new(api, cache ?? new NullCache(), new RuleEngine(), ttl, logger ?? NullLogger.Instance, time ?? new FakeTime());

    public static async Task<string> Serve(IFlagManager flags, CancellationToken cancellationToken = default)
        => (await flags.SingleAsync("flag", Default, cancellationToken).WaitAsync(Patience).ConfigureAwait(false)).AsString();

    public static Task Refresh(IFlagManager flags, CancellationToken cancellationToken = default)
        => flags.RefreshRulesAsync(cancellationToken).WaitAsync(Patience);

    /// <summary>Copies of a manager: with a context, with defaults, and a copy of a copy.</summary>
    public static IFlagManager[] CopiesOf(IFlagManager flags)
    {
        var defaults = new DefaultsCollection().Add("other", "x");
        var scoped = flags.WithContext(Contexting.Context.Single("user", "1"));
        return [scoped, flags.WithDefaults(defaults), scoped.WithDefaults(defaults)];
    }
}

/// <summary>Both clocks, which only move when a test moves them.</summary>
internal sealed class FakeTime : TimeProvider
{
    private readonly object gate = new();
    private DateTimeOffset wall = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private long monotonic = 1_000_000;

    public override long TimestampFrequency => 1000;

    public override long GetTimestamp()
    {
        lock (gate)
        {
            return monotonic;
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (gate)
        {
            return wall;
        }
    }

    public void Advance(double seconds)
    {
        MoveWallClock(TimeSpan.FromSeconds(seconds));
        MoveMonotonicClock(TimeSpan.FromSeconds(seconds));
    }

    public void MoveWallClock(TimeSpan by)
    {
        lock (gate)
        {
            wall += by;
        }
    }

    public void MoveMonotonicClock(TimeSpan by)
    {
        lock (gate)
        {
            monotonic += (long)by.TotalMilliseconds;
        }
    }
}

/// <summary>An API whose first request gets v1, the second v2, and so on, unless a test says otherwise.</summary>
/// <param name="httpClient">A supplied client, which disposing the API client leaves alone, or null.</param>
internal sealed class FakeApi(HttpClient? httpClient = null)
    : ApiClient("srv_test", "https://api.example.test", NullLogger.Instance, false, httpClient)
{
    private readonly ConcurrentDictionary<int, Gate> gates = new();
    private int requests;

    public int Requests => Volatile.Read(ref requests);

    public Func<int, CancellationToken, Task<RulesResponse>> Answer { get; set; } = Up;

    public void IsUp() => Answer = Up;

    public void IsDown() => Answer = (number, _) => throw new FetchRulesException($"the API is down ({number})");

    /// <summary>Holds one request until the test opens the gate.</summary>
    public Gate Hold(int number) => gates.GetOrAdd(number, _ => new Gate());

    public override async Task<RulesResponse> GetRulesAsync(CancellationToken cancellationToken = default)
    {
        var number = Interlocked.Increment(ref requests);
        if (gates.TryGetValue(number, out var gate))
        {
            await gate.PassAsync(cancellationToken).ConfigureAwait(false);
        }

        return await Answer(number, cancellationToken).ConfigureAwait(false);
    }

    private static Task<RulesResponse> Up(int number, CancellationToken cancellationToken)
        => Task.FromResult(RulesFixtures.RulesFile($"v{number}"));
}

/// <summary>A place where a load stops until a test lets it go on.</summary>
internal sealed class Gate
{
    private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource open = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Reached => reached.Task.WaitAsync(RulesFixtures.Patience);

    public void Open() => open.TrySetResult();

    public Task PassAsync(CancellationToken cancellationToken = default)
    {
        reached.TrySetResult();
        return open.Task.WaitAsync(cancellationToken);
    }
}

/// <summary>A custom cache that never expires anything, keeps a list of its calls and does what a test wants during them.</summary>
internal sealed class RecordingCache : IZenmanageCache
{
    public ConcurrentDictionary<string, string> Entries { get; } = new();

    public ConcurrentQueue<string> Calls { get; } = new();

    public Func<CancellationToken, Task>? OnGet { get; set; }

    public Func<CancellationToken, Task>? OnSet { get; set; }

    /// <summary>The value of the flag in the entry the SDK reads.</summary>
    public string Saved
    {
        get
        {
            using var entry = JsonDocument.Parse(Entries[RulesFixtures.CacheKey]);
            return entry.RootElement.GetProperty("flags")[0].GetProperty("target").GetProperty("value").GetProperty("value").GetProperty("string").GetString()!;
        }
    }

    public async Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        Calls.Enqueue($"get {key}");
        if (OnGet is not null)
        {
            await OnGet(cancellationToken).ConfigureAwait(false);
        }

        return Entries.GetValueOrDefault(key);
    }

    public async Task SetAsync(string key, string value, int ttlSeconds, CancellationToken cancellationToken = default)
    {
        Calls.Enqueue($"set {key} {ttlSeconds}");
        if (OnSet is not null)
        {
            await OnSet(cancellationToken).ConfigureAwait(false);
        }

        Entries[key] = value;
    }

    public Task<bool> HasAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(Entries.ContainsKey(key));

    public Task DeleteAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(Entries.TryRemove(key, out _));

    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        Entries.Clear();
        return Task.CompletedTask;
    }
}

/// <summary>Keeps what it is told, from any thread, and does what a test wants for each warning.</summary>
internal sealed class Recorder : ILogger
{
    private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> entries = new();

    public Action<LogLevel>? OnLog { get; set; }

    public IEnumerable<(LogLevel Level, string Message, Exception? Exception)> Entries => entries;

    public string[] Warnings => entries.Where(entry => entry.Level >= LogLevel.Warning).Select(entry => entry.Message).ToArray();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
        => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        entries.Enqueue((logLevel, formatter(state, exception), exception));
        OnLog?.Invoke(logLevel);
    }
}
