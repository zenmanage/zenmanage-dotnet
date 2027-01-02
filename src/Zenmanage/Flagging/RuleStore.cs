using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Zenmanage.Api;
using Zenmanage.Caching;
using Zenmanage.Exceptions;
using Zenmanage.Internal;

namespace Zenmanage.Flagging;

/// <summary>
/// Holds the rules for a flag manager and all its copies, and loads them when they are due.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>One load runs at a time, on the thread pool. It belongs to no caller, so one that cancels only stops waiting.
/// The load goes on, even with nobody left, because the next call needs the rules too.</item>
/// <item>Without rules, evaluations wait for the load in progress. With rules, only the evaluation that starts a reload
/// waits for it. The others use the old rules.</item>
/// <item>After a failed load, evaluations use the old rules, or the defaults, and don't ask again until a wait is
/// over.</item>
/// <item>A refresh always asks the API after it was called, so it waits for the load in progress to end. Refreshes that
/// wait at the same time share the next load.</item>
/// </list>
/// </remarks>
internal sealed class RuleStore
{
    /// <summary>
    /// Older releases have keys of their own, because an application that goes back to one must not get what this
    /// release saves. 2.2.0 (<c>zenmanage_rules_v2</c>) uses an entry however old it is, and never loads the rules
    /// again. Those before it (<c>zenmanage_rules</c>) compare digests of identifiers with raw ones. This release
    /// doesn't read their keys either, so the first load after an upgrade asks the API.
    /// </summary>
    internal const string CacheKey = "zenmanage_rules_v3";

    /// <summary>
    /// The key in client mode. A client or mobile key reads only some of the flags, so its rules and those of a server
    /// key must not take each other's place, such as in an app that changes from one key to the other.
    /// </summary>
    internal const string ClientCacheKey = "zenmanage_rules_v3_client";

    /// <summary>The field of a cache entry with the time the API was asked for the rules, in Unix seconds.</summary>
    internal const string AskedAtField = "zenmanage_asked_at";

    /// <summary>How long past the TTL the cache keeps the rules, for an application that restarts while the API is down.</summary>
    private const int KeepExpiredSeconds = 30 * 24 * 60 * 60;

    private const double MillisecondsPerSecond = 1000;

    /// <summary>How long no evaluation asks for the rules after a load failed, or the TTL if that is shorter.</summary>
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(30);

    /// <summary>The load that the running code is a part of, if any.</summary>
    private static readonly AsyncLocal<Load?> OwnLoad = new();

    private static readonly ExecutionContext? EmptyContext = CaptureEmptyContext();

    private readonly ApiClient apiClient;
    private readonly IZenmanageCache cache;
    private readonly string cacheKey;
    private readonly ILogger logger;
    private readonly TimeProvider time;
    private readonly int cacheTtlSeconds;

    /// <summary>How long loaded rules are good for. With a TTL of 0 or less they never expire.</summary>
    private readonly TimeSpan lifetime;
    private readonly TimeSpan failedLoadWait;

    // Only the load in progress replaces the state.
    private volatile RulesState state = RulesState.Initial;

    // The time in the cache entry that was last read or saved, as it is there, or null when it had none. Only the load
    // in progress uses it.
    private double? entryTime;

    // The same, of the last entry that rules from the API have replaced. When saving those failed, the cache still has
    // that entry. It isn't newer then, even if the clock was set back since.
    private double? replacedEntryTime;
    private Load lastLoad = Load.None;

    public RuleStore(ApiClient apiClient, IZenmanageCache cache, int cacheTtlSeconds, ILogger logger, TimeProvider time, string cacheKey = CacheKey)
    {
        this.apiClient = apiClient;
        this.cache = cache;
        this.cacheKey = cacheKey;
        this.cacheTtlSeconds = cacheTtlSeconds;
        this.logger = logger;
        this.time = time;
        lifetime = cacheTtlSeconds > 0 ? TimeSpan.FromSeconds(cacheTtlSeconds) : TimeSpan.MaxValue;
        failedLoadWait = lifetime < LongestWait ? lifetime : LongestWait;
    }

    /// <summary>
    /// How long one call to the cache may take. Without a limit, one that never answers would keep the rules from ever
    /// being loaded again.
    /// </summary>
    internal TimeSpan CacheTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The rules to evaluate with, loaded first when they are due.</summary>
    /// <exception cref="OperationCanceledException">The caller cancelled, and there were no rules yet or it was waiting.</exception>
    public ValueTask<RulesState> CurrentAsync(CancellationToken cancellationToken)
    {
        var now = state;
        return IsDue(now) ? new(LoadIfDueAsync(cancellationToken)) : new(Serve(now, cancellationToken));
    }

    /// <summary>Loads the rules from the API, with a request made after this was called.</summary>
    /// <exception cref="Exception">That failed. The old rules then stay.</exception>
    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var lastWhenCalled = Volatile.Read(ref lastLoad).Number;
        while (true)
        {
            var last = Volatile.Read(ref lastLoad);
            if (last.IsRunning)
            {
                if (last == OwnLoad.Value)
                {
                    throw new FetchRulesException(
                        "RefreshRulesAsync() can't be called by the cache or the logger while the rules are being loaded");
                }

                await last.Ended.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (last.Number > lastWhenCalled && last.AnswersRefresh)
            {
                last.ThrowIfFailed();
                return;
            }
            else if (TryStart(last, isRefresh: true) is { } load)
            {
                await load.Ended.WaitAsync(cancellationToken).ConfigureAwait(false);
                load.ThrowIfFailed();
                return;
            }
        }
    }

    /// <summary>What went wrong, with the cause if the message doesn't have it already.</summary>
    internal static string Reason(Exception exception)
    {
        var message = MessageOf(exception);
        if (exception.InnerException is null)
        {
            return message;
        }

        var cause = MessageOf(exception.InnerException);
        return message.Contains(cause, StringComparison.Ordinal) ? message : $"{message}: {cause}";
    }

    private static string MessageOf(Exception exception)
        => string.IsNullOrWhiteSpace(exception.Message) ? exception.GetType().Name : exception.Message;

    /// <summary>A caller that has cancelled still gets rules that are there. Only one that would need a load is stopped.</summary>
    private static RulesState Serve(RulesState now, CancellationToken cancellationToken)
    {
        if (now.Rules is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        return now;
    }

    private async Task<RulesState> LoadIfDueAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            // Read before the state: if this load has ended and is still the last one further down, the state
            // can't have changed in between.
            var last = Volatile.Read(ref lastLoad);
            var isSettled = last.Settled.IsCompleted;
            var now = state;
            if (cancellationToken.IsCancellationRequested || !IsDue(now))
            {
                return Serve(now, cancellationToken);
            }

            if (last.IsRunning)
            {
                // The cache or the logger can evaluate a flag during a load. It gets what there is, since the
                // load may not go on until it has returned.
                if (now.Rules is null && !isSettled && last != OwnLoad.Value)
                {
                    await last.Settled.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                return state;
            }

            if (TryStart(last, isRefresh: false) is { } load)
            {
                // Until the rules are saved, not just loaded: a program that evaluates one flag and exits would
                // never save them otherwise.
                await load.Ended.WaitAsync(cancellationToken).ConfigureAwait(false);
                return state;
            }
        }
    }

    /// <summary>
    /// Whether evaluations should load the rules, because their time or the wait after a failed load is over. That is
    /// so when either clock says it: the monotonic one can stand still while a device sleeps, and the wall clock can be
    /// set. Both times are taken anew with each load, so a clock that was set costs one load at most.
    /// </summary>
    private bool IsDue(RulesState now)
    {
        if (time.GetTimestamp() >= now.DueAtTimestamp)
        {
            return true;
        }

        var wallTime = time.GetUtcNow().UtcTicks;
        return wallTime >= now.DueAtWallTime || wallTime < now.EarliestWallTime;
    }

    /// <summary>Starts a load, unless another one has started since <paramref name="last"/>.</summary>
    private Load? TryStart(Load last, bool isRefresh)
    {
        var load = new Load(last.Number + 1, isRefresh);
        if (Interlocked.CompareExchange(ref lastLoad, load, last) != last)
        {
            return null;
        }

        // Either way without the caller's ExecutionContext: a load outlives the request that started it.
        if (EmptyContext is not null
            && Thread.CurrentThread.IsThreadPoolThread
            && SynchronizationContext.Current is null
            && TaskScheduler.Current == TaskScheduler.Default)
        {
            // It may begin right here. In an application that blocks all its threads until it has the rules, no other
            // one could, though the cache may have them at once.
            ExecutionContext.Run(EmptyContext, started => _ = RunAsync((Load)started!), load);
        }
        else
        {
            // Not on a caller's own thread, such as that of a UI.
            ThreadPool.UnsafeQueueUserWorkItem(started => _ = RunAsync(started), load, preferLocal: false);
        }

        return load;
    }

    /// <summary>
    /// Only a thread that was started without a context has one with nothing in it. Null where no thread can be started,
    /// such as in a browser.
    /// </summary>
    private static ExecutionContext? CaptureEmptyContext()
    {
        if (OperatingSystem.IsBrowser())
        {
            return null;
        }

        try
        {
            ExecutionContext? empty = null;
            var thread = new Thread(() => empty = ExecutionContext.Capture());
            thread.UnsafeStart();
            thread.Join();
            return empty;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Runs a load to its end. Never throws, so its task needs no one to look at it.</summary>
    private async Task RunAsync(Load load)
    {
        OwnLoad.Value = load;
        try
        {
            if (load.IsRefresh)
            {
                logger.LogInformation("Refreshing rules from API");
            }

            if (load.IsRefresh || state.AskApi || !await UseSavedRulesAsync(load).ConfigureAwait(false))
            {
                await AskApiAsync(load).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            // What can go wrong is handled further down. This is for what nobody thought of.
            load.Error ??= exception;
        }
        finally
        {
            load.End();
        }
    }

    /// <summary>Uses the rules in the cache, if they are newer than those in memory and still good.</summary>
    private async Task<bool> UseSavedRulesAsync(Load load)
    {
        if (await ReadCacheAsync(load).ConfigureAwait(false) is not { } saved || !IsNewer(saved.AskedAt, state.Rules))
        {
            return false;
        }

        var timeLeft = TimeLeft(saved.AskedAt);
        if (timeLeft <= TimeSpan.Zero)
        {
            return false;
        }

        Settle(load, ToRules(saved.Response, saved.AskedAt), timeLeft);
        return true;
    }

    private async Task AskApiAsync(Load load)
    {
        var askedAt = WallTimeMilliseconds();
        var entryBefore = entryTime;
        RulesResponse response;
        LoadedRules rules;
        try
        {
            response = await apiClient.GetRulesAsync(apiClient.Closed).ConfigureAwait(false);
            rules = ToRules(response, askedAt);
        }
        catch (Exception exception)
        {
            await FailAsync(load, exception).ConfigureAwait(false);
            return;
        }

        replacedEntryTime = entryBefore;
        Settle(load, rules, lifetime);
        load.IsFromApi = true;
        await SaveAsync(load, response, rules).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts the wait after a load that failed, and logs it.
    /// <para>
    /// The old rules can be the ones in the cache, even if they are past the TTL: when an application starts in an
    /// outage, or when another process saved newer ones than this one has. When a refresh failed, an application that
    /// has rules keeps those.
    /// </para>
    /// </summary>
    private async Task FailAsync(Load load, Exception exception)
    {
        // A disposed client is not an outage. The wait still keeps later evaluations from trying each time.
        var isClosed = apiClient.Closed.IsCancellationRequested;
        load.Error = isClosed ? new FetchRulesException("The client has been disposed", exception)
            // Nobody cancelled the load, so a refresh must not look as if its caller did.
            : exception is OperationCanceledException ? new FetchRulesException($"Failed to fetch rules: {Reason(exception)}", exception)
            : exception;

        var rules = state.Rules;
        var askApi = state.AskApi || load.IsRefresh;
        if ((rules is null || !askApi)
            && await ReadCacheAsync(load).ConfigureAwait(false) is { } saved
            && IsNewer(saved.AskedAt, rules))
        {
            rules = ToRules(saved.Response, saved.AskedAt);
        }

        Settle(load, rules, failedLoadWait, load.Error, askApi);
        logger.Log(
            isClosed ? LogLevel.Debug : LogLevel.Warning,
            exception,
            "Failed to load rules, {Served}: {Reason}",
            rules is null ? "falling back to configured defaults" : "keeping the old rules",
            Reason(load.Error));
    }

    /// <summary>Replaces the state, good from now on, and releases the evaluations that wait for it.</summary>
    private void Settle(Load load, LoadedRules? rules, TimeSpan goodFor, Exception? error = null, bool askApi = false)
    {
        state = RulesState.From(time, rules, goodFor, LongestWait, error, askApi);
        load.Settle();
    }

    private async Task SaveAsync(Load load, RulesResponse response, LoadedRules rules)
    {
        // Another process can have asked later and saved its rules already. Those stay, and are used here too.
        if (await ReadCacheAsync(load).ConfigureAwait(false) is { } saved
            && IsNewer(saved.AskedAt, rules))
        {
            Settle(load, ToRules(saved.Response, saved.AskedAt), cacheTtlSeconds > 0 ? TimeLeft(saved.AskedAt) : lifetime);
            return;
        }

        replacedEntryTime = entryTime;
        if (load.CacheFailed && apiClient.Closed.IsCancellationRequested)
        {
            // Disposed while the cache kept the callers waiting. Don't let it do that again.
            return;
        }

        try
        {
            var entry = JsonSerializer.SerializeToNode(response, Serialization.JsonOptions.TypeInfo<RulesResponse>())!.AsObject();
            double? askedAt = rules.AskedAt / MillisecondsPerSecond;
            entry[AskedAtField] = askedAt;
            var value = entry.ToJsonString(Serialization.JsonOptions);
            var ttl = (int)Math.Min(Math.Max(cacheTtlSeconds, 0L) + KeepExpiredSeconds, int.MaxValue);
            await WithinLimitAsync(async limit =>
            {
                await NotNull(cache.SetAsync(cacheKey, value, ttl, limit)).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
            entryTime = askedAt;
        }
        catch (Exception exception)
        {
            ReportCacheFailure(load, exception, "Failed to save the rules to the cache");
        }
    }

    /// <summary>The rules in the cache, or null when it has none that can be read.</summary>
    private async Task<SavedRules?> ReadCacheAsync(Load load)
    {
        if (load.CacheFailed)
        {
            return null;
        }

        string? cached;
        try
        {
            cached = await WithinLimitAsync(limit => NotNull(cache.GetAsync(cacheKey, limit))).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            ReportCacheFailure(load, exception, "Failed to read the rules from the cache");
            return null;
        }

        if (string.IsNullOrWhiteSpace(cached))
        {
            return null;
        }

        try
        {
            using var entry = JsonDocument.Parse(cached);
            var root = entry.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || root.Deserialize(Serialization.JsonOptions.TypeInfo<RulesResponse>()) is not { Flags: not null } response)
            {
                return null;
            }

            entryTime = root.TryGetProperty(AskedAtField, out var stored)
                && stored.ValueKind == JsonValueKind.Number
                && stored.TryGetDouble(out var seconds) ? seconds : null;
            return new SavedRules(response, ReadTime(root));
        }
        catch (Exception exception)
        {
            ReportCacheFailure(load, exception, "Failed to parse cached rules");
            return null;
        }
    }

    /// <summary>
    /// Waits for a call to the cache, whatever it makes of its token, but no longer than <see cref="CacheTimeout"/> or
    /// until the client is disposed. One that blocks its thread before it returns a task can't be limited: giving it
    /// another thread would hang an application that has none to spare.
    /// </summary>
    private async Task<T> WithinLimitAsync<T>(Func<CancellationToken, Task<T>> call)
    {
        // Evaluations after the disposal can still get their rules from the cache.
        var closed = apiClient.Closed.IsCancellationRequested ? CancellationToken.None : apiClient.Closed;
        var limit = new CancellationTokenSource(CacheTimeout);
        Task<T>? running = null;
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, closed);
            running = call(limit.Token);
            try
            {
                return await running.WaitAsync(stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (stop.IsCancellationRequested)
            {
                // It can still fail later, with nobody waiting for it any more.
                _ = running.ContinueWith(
                    static late => late.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                throw limit.IsCancellationRequested
                    ? new TimeoutException($"The cache took longer than {CacheTimeout.TotalSeconds} seconds", exception)
                    : new OperationCanceledException("The client has been disposed", exception);
            }
        }
        finally
        {
            // A call that is still running needs its limit.
            if (running is null or { IsCompleted: true })
            {
                limit.Dispose();
            }
        }
    }

    private static T NotNull<T>(T? task)
        where T : Task
        => task ?? throw new InvalidOperationException("The cache returned null instead of a task");

    /// <summary>
    /// When a cache entry says the API was asked, in Unix milliseconds, or null when it doesn't say.
    /// <para>
    /// A time that makes no sense counts as long ago. Two servers can differ by a little, but a time further ahead means
    /// that a clock was set back, and the rules could seem new for years.
    /// </para>
    /// </summary>
    private long? ReadTime(JsonElement entry)
    {
        if (!entry.TryGetProperty(AskedAtField, out var stored) || stored.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var askedAt = stored.ValueKind == JsonValueKind.Number && stored.TryGetDouble(out var seconds)
            ? Math.Round(seconds * MillisecondsPerSecond)
            : 0;
        return askedAt >= 0 && askedAt <= WallTimeMilliseconds() + LongestWait.TotalMilliseconds ? (long)askedAt : 0;
    }

    /// <summary>
    /// Whether the rules that were just read from the cache are newer than others, and weren't replaced here.
    /// </summary>
    private bool IsNewer(long? askedAt, LoadedRules? others)
        => others is null
            || (askedAt is not null
                && (others.AskedAt is null || askedAt > others.AskedAt)
                && (entryTime is null || !entryTime.Equals(replacedEntryTime)));

    /// <summary>
    /// What is left of the lifetime of rules from the cache. An entry that doesn't say how old it is counts as new: an
    /// application may have put it there. With a TTL of 0 or less, one that does say has nothing left. It only serves an
    /// outage.
    /// </summary>
    private TimeSpan TimeLeft(long? askedAt)
        => askedAt is null
            ? lifetime
            : TimeSpan.FromSeconds(cacheTtlSeconds) - TimeSpan.FromMilliseconds(Math.Max(0, WallTimeMilliseconds() - askedAt.Value));

    private long WallTimeMilliseconds() => time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>
    /// The flags and the marker replace the previous ones together: a file with no marker clears it, and the salt of one
    /// file is never kept with the flags of another.
    /// </summary>
    private LoadedRules ToRules(RulesResponse response, long? askedAt)
    {
        var flags = response.Flags?.Select(Flag.FromData).ToArray() ?? [];
        LogUnreadableFlags(flags);

        // The rules list their identifiers as digests this release can't make, so context and segment
        // rules match nothing; attribute rules, rollouts and the flags' own values still work. Said
        // once for each set of rules loaded.
        if (response.IdentifierHash is { IsUsable: false } marker)
        {
            logger.LogWarning(
                "The rules hash their identifiers in a way this SDK version can't read (algorithm '{Algorithm}'); context and segment rules will not match. Upgrade this SDK",
                marker.Algorithm);
        }

        return new LoadedRules(flags, response.IdentifierHash, askedAt);
    }

    /// <summary>
    /// Logs once per loaded flag set (rather than silently swallowing it) when the
    /// payload contains a flag this SDK version can't read, e.g. one of a type introduced
    /// on the wire after this SDK shipped, or one with no value. Those flags are treated as
    /// missing during evaluation instead of throwing.
    /// </summary>
    private void LogUnreadableFlags(IReadOnlyList<Flag> loadedFlags)
    {
        foreach (var flag in loadedFlags)
        {
            if (flag.Type == FlagType.Unknown)
            {
                logger.LogWarning(
                    "Flag '{Key}' has a type this SDK version does not recognize, or a field it can't read; treating it as missing and falling back to the caller's default",
                    flag.Key);
            }
        }
    }

    /// <summary>Logs trouble with the cache, once for each load.</summary>
    private void ReportCacheFailure(Load load, Exception exception, string what)
    {
        if (!load.CacheFailed)
        {
            load.CacheFailed = true;
            logger.Log(
                apiClient.Closed.IsCancellationRequested ? LogLevel.Debug : LogLevel.Warning,
                exception,
                "{What}: {Reason}",
                what,
                Reason(exception));
        }
    }

    private sealed record SavedRules(RulesResponse Response, long? AskedAt);

    /// <summary>One load. The code that runs it writes the fields, and others read them after it has ended.</summary>
    private sealed class Load(long number, bool isRefresh)
    {
        /// <summary>What comes before the first load.</summary>
        public static readonly Load None = CreateNone();

        // Those who wait must not go on inside the load.
        private readonly TaskCompletionSource settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long Number => number;

        public bool IsRefresh => isRefresh;

        /// <summary>Completes when the load has replaced the state. Evaluations don't wait until the rules are saved.</summary>
        public Task Settled => settled.Task;

        public Task Ended => ended.Task;

        public bool IsRunning => !ended.Task.IsCompleted;

        public bool IsFromApi { get; set; }

        public Exception? Error { get; set; }

        public bool CacheFailed { get; set; }

        /// <summary>Whether a refresh that waited for this load has its result.</summary>
        public bool AnswersRefresh => IsFromApi || IsRefresh;

        public void ThrowIfFailed()
        {
            if (Error is not null)
            {
                // Several callers can throw it, so each needs the original stack trace.
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(Error);
            }
        }

        public void Settle() => settled.TrySetResult();

        public void End()
        {
            // In this order: a load that is settled and still running has replaced the state.
            ended.TrySetResult();
            settled.TrySetResult();
        }

        private static Load CreateNone()
        {
            var none = new Load(0, false);
            none.End();
            return none;
        }
    }
}
