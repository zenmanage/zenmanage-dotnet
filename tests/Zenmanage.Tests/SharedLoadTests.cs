using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Zenmanage.Api;
using Zenmanage.Exceptions;
using Zenmanage.Flagging;
using Zenmanage.Internal;
using Zenmanage.Tests.Helpers;
using static Zenmanage.Tests.Helpers.RulesFixtures;

namespace Zenmanage.Tests;

/// <summary>Callers that meet during a load: who waits, who doesn't, and what a caller can't do to the others.</summary>
public sealed class SharedLoadTests
{
    private static readonly AsyncLocal<string?> Ambient = new();

    private readonly FakeApi api = new();
    private readonly FakeTime time = new();
    private readonly Recorder logger = new();
    private readonly RecordingCache cache = new();

    private FlagManager Start() => Manager(api, cache, time, Ttl, logger);

    /// <summary>Twelve evaluations, on the manager and its copies. Each has begun to wait, or is done, when this returns.</summary>
    private static Task<string>[] Twelve(IFlagManager flags)
    {
        IFlagManager[] managers = [flags, .. CopiesOf(flags)];
        return Enumerable.Range(0, 12).Select(number => Serve(managers[number % managers.Length])).ToArray();
    }

    private static void AssertAll(string expected, IEnumerable<string> served) => Assert.All(served, value => Assert.Equal(expected, value));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Evaluations_ShareTheFirstLoad(bool works)
    {
        var gate = api.Hold(1);
        if (!works)
        {
            api.IsDown();
        }

        var calls = Twelve(Start());
        await gate.Reached;
        Assert.All(calls, call => Assert.False(call.IsCompleted));
        gate.Open();

        AssertAll(works ? "v1" : Default, await Task.WhenAll(calls));
        Assert.Equal(1, api.Requests);
        Assert.Equal(works ? 0 : 1, logger.Warnings.Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DuringAReload_OtherEvaluationsGetTheOldRulesAtOnce(bool works)
    {
        var flags = Start();
        await Serve(flags);
        time.Advance(Ttl + 1);
        var gate = api.Hold(2);
        if (!works)
        {
            api.IsDown();
        }

        var starter = Serve(CopiesOf(flags)[0]);
        await gate.Reached;
        var others = Twelve(flags);
        Assert.All(others, call => Assert.True(call.IsCompletedSuccessfully));
        AssertAll("v1", await Task.WhenAll(others));
        Assert.False(starter.IsCompleted);
        gate.Open();

        Assert.Equal(works ? "v2" : "v1", await starter);
        Assert.Equal(2, api.Requests);
        Assert.Equal(works ? 0 : 1, logger.Warnings.Length);
    }

    [Fact]
    public async Task EvaluationsThatWait_AreReleasedWhenTheRulesAreInMemory_NotWhenTheyAreSaved()
    {
        var saving = new Gate();
        cache.OnSet = saving.PassAsync;
        var gate = api.Hold(1);
        var flags = Start();
        var calls = Twelve(flags);
        gate.Open();
        await saving.Reached;

        // All but the one that started the load, which sees to it that the rules are saved.
        AssertAll("v1", await Task.WhenAll(calls[1..]));
        Assert.False(calls[0].IsCompleted);
        Assert.Equal("v1", await Serve(flags));
        saving.Open();
        Assert.Equal("v1", await calls[0]);
        Assert.Equal("v1", cache.Saved);
    }

    [Fact]
    public async Task ARefreshDuringTheFirstLoad_MakesItsOwnRequest()
    {
        var gate = api.Hold(1);
        var second = api.Hold(2);
        var flags = Start();
        var evaluation = Serve(flags);
        await gate.Reached;
        var refreshes = Enumerable.Range(0, 3).Select(_ => Refresh(flags)).ToArray();
        Assert.Equal(1, api.Requests);

        gate.Open();
        Assert.Equal("v1", await evaluation);
        await second.Reached;
        Assert.All(refreshes, refresh => Assert.False(refresh.IsCompleted));
        second.Open();
        await Task.WhenAll(refreshes);

        Assert.Equal("v2", await Serve(flags));
        Assert.Equal(2, api.Requests);
    }

    [Fact]
    public async Task ARefreshDuringAReload_MakesItsOwnRequest()
    {
        var flags = Start();
        await Serve(flags);
        time.Advance(Ttl + 1);
        var gate = api.Hold(2);
        var reload = Serve(flags);
        await gate.Reached;
        var refresh = Refresh(CopiesOf(flags)[1]);
        gate.Open();

        await refresh;
        await reload;
        Assert.Equal("v3", await Serve(flags));
        Assert.Equal(3, api.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefreshesThatWaitForAnother_ShareTheNextRequest(bool works)
    {
        var gate = api.Hold(1);
        var flags = Start();
        var first = Refresh(flags);
        await gate.Reached;
        var others = Enumerable.Range(0, 5).Select(number => Refresh(CopiesOf(flags)[number % 3])).ToArray();
        if (!works)
        {
            api.Answer = (number, _) => number == 1 ? Task.FromResult(RulesFile("v1")) : throw new FetchRulesException($"down ({number})");
        }

        gate.Open();
        await first;
        foreach (var other in others)
        {
            var exception = await Record.ExceptionAsync(() => other);
            Assert.Equal(works ? null : "down (2)", exception?.Message);
        }

        Assert.Equal(works ? "v2" : "v1", await Serve(flags));
        Assert.Equal(2, api.Requests);
        Assert.Equal(works ? 0 : 1, logger.Warnings.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACallerThatCancels_StopsWaitingAtOnce_AndTheLoadGoesOn(bool isRefresh)
    {
        var gate = api.Hold(1);
        var flags = Start();
        using var caller = new CancellationTokenSource();
        // The one that starts the load, and one that only waits for it.
        Task[] cancelled = isRefresh
            ? [flags.RefreshRulesAsync(caller.Token), flags.RefreshRulesAsync(caller.Token)]
            : [flags.SingleAsync("flag", Default, caller.Token), flags.AllAsync(caller.Token)];
        var other = Serve(flags);
        await gate.Reached;

        caller.Cancel();
        foreach (var call in cancelled)
        {
            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(Patience));
            Assert.Equal(caller.Token, exception.CancellationToken);
            Assert.True(call.IsCanceled);
        }

        Assert.False(other.IsCompleted);
        gate.Open();
        Assert.Equal("v1", await other);
        Assert.Equal(1, api.Requests);
        Assert.Empty(logger.Warnings);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhenEveryCallerCancels_TheLoadGoesOnForTheNextCall(bool works)
    {
        var gate = api.Hold(1);
        var saved = new Gate();
        cache.OnSet = saved.PassAsync;
        saved.Open();
        var flags = Start();
        using var caller = new CancellationTokenSource();
        var call = Serve(flags, caller.Token);
        await gate.Reached;
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.Empty(logger.Warnings);

        if (!works)
        {
            api.IsDown();
        }

        var next = Serve(flags);
        Assert.False(next.IsCompleted);
        gate.Open();
        Assert.Equal(works ? "v1" : Default, await next);
        Assert.Equal(1, api.Requests);
    }

    [Fact]
    public async Task ACancelledToken_StartsNoLoad_ButStillGetsRulesThatAreThere()
    {
        var flags = Start();
        var cancelled = new CancellationToken(canceled: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Serve(flags, cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => flags.AllAsync(cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Refresh(flags, cancelled));
        Assert.Empty(cache.Calls);

        await Serve(flags);
        Assert.Equal("v1", await Serve(flags, cancelled));
        // Also when they are due. The next caller loads them.
        time.Advance(Ttl + 1);
        Assert.Equal("v1", await Serve(flags, cancelled));
        Assert.Equal(1, api.Requests);
        Assert.Equal("v2", await Serve(flags));
    }

    [Fact]
    public async Task ACancelledToken_WithoutRules_IsCancelledDuringTheWaitToo()
    {
        api.IsDown();
        var flags = Start();
        await Serve(flags);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Serve(flags, new CancellationToken(canceled: true)));
    }

    /// <summary>The kinds of thread that call the SDK.</summary>
    public enum Caller
    {
        Ui,
        UiWithItsOwnScheduler,
        ThreadPool,
        SchedulerOnTheThreadPool,
    }

    private static Task<T> RunOn<T>(Caller caller, Func<T> action) => caller switch
    {
        Caller.Ui => RunBlocking(action),
        Caller.UiWithItsOwnScheduler => RunBlocking(() =>
        {
            var task = new Task<T>(action);
            task.RunSynchronously(TaskScheduler.FromCurrentSynchronizationContext());
            return task.GetAwaiter().GetResult();
        }),
        Caller.ThreadPool => Task.Run(action).WaitAsync(Patience),
        _ => Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.None, new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler).WaitAsync(Patience),
    };

    [Theory]
    [InlineData(Caller.Ui)]
    [InlineData(Caller.UiWithItsOwnScheduler)]
    [InlineData(Caller.ThreadPool)]
    [InlineData(Caller.SchedulerOnTheThreadPool)]
    public async Task ALoad_HasNothingOfItsCaller(Caller caller)
    {
        var seen = new ConcurrentQueue<string>();
        void Look(string where)
        {
            var scheduler = ReferenceEquals(TaskScheduler.Current, TaskScheduler.Default) ? "" : " a scheduler";
            var context = SynchronizationContext.Current is null ? "" : " a SynchronizationContext";
            seen.Enqueue($"{where}:{Ambient.Value}{Activity.Current?.OperationName}{context}{scheduler} {Thread.CurrentThread.Name}");
        }

        cache.OnGet = _ =>
        {
            Look("get");
            return Task.CompletedTask;
        };
        cache.OnSet = _ =>
        {
            Look("set");
            return Task.CompletedTask;
        };
        api.Answer = (_, _) =>
        {
            Look("api");
            return Task.FromResult(RulesFile("v1"));
        };
        logger.OnLog = _ => Look("log");
        var flags = Start();

        var served = RunOn(caller, () =>
        {
            Ambient.Value = "request";
            using var activity = new Activity("activity").Start();
            var value = Serve(flags).GetAwaiter().GetResult();
            Refresh(flags).GetAwaiter().GetResult();
            Assert.Equal("request", Ambient.Value);
            return value;
        });

        Assert.Equal("v1", await served);
        Assert.Equal(["get", "api", "get", "set", "log", "api", "get", "set"], seen.Select(entry => entry.Split(':')[0]));
        Assert.All(seen, entry => Assert.DoesNotContain(BlockingThread, entry, StringComparison.Ordinal));
        Assert.All(seen, entry => Assert.StartsWith(" ", entry.Split(':')[1], StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACallerOnTheThreadPool_NeedsNoOtherThread_WhenTheCacheHasTheRulesAtOnce()
    {
        cache.Entries[CacheKey] = Entry("saved");
        var flags = Start();

        // An application whose threads all block here has no other thread to give.
        Assert.True(await Task.Run(() => flags.SingleAsync("flag", Default).IsCompletedSuccessfully));
    }

    private const string BlockingThread = "ui";

    /// <summary>
    /// Runs something on a thread like that of a UI, with a SynchronizationContext that runs nothing until the thread is
    /// free.
    /// </summary>
    private static Task<T> RunBlocking<T>(Func<T> action)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new BusyContext());
            try
            {
                result.SetResult(action());
            }
            catch (Exception exception)
            {
                result.SetException(exception);
            }
        })
        {
            IsBackground = true,
            Name = BlockingThread,
        };
        thread.Start();
        return result.Task.WaitAsync(Patience);
    }

    /// <summary>Never gets to what is posted to it, because its one thread is blocked.</summary>
    private sealed class BusyContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }

        public override void Send(SendOrPostCallback d, object? state) => d(state);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CallersThatBlock_AThreadWithItsOwnContext_AreServed(bool works)
    {
        // Every step of the load really waits, so what follows has to find a thread.
        cache.OnGet = async cancellationToken => await Task.Delay(1, cancellationToken);
        cache.OnSet = async cancellationToken => await Task.Delay(1, cancellationToken);
        api.Answer = async (number, cancellationToken) =>
        {
            await Task.Delay(1, cancellationToken);
            return works ? RulesFile($"v{number}") : throw new FetchRulesException("down");
        };
        var flags = Start();

        var calls = Enumerable.Range(0, 4).Select(_ => RunBlocking(() => flags.SingleAsync("flag", Default).Result.AsString())).ToArray();
        AssertAll(works ? "v1" : Default, await Task.WhenAll(calls));
        if (works)
        {
            await RunBlocking(() => flags.RefreshRulesAsync().Wait(Patience));
            time.Advance(Ttl + 1);
            Assert.Equal("v3", await RunBlocking(() => flags.SingleAsync("flag", Default).GetAwaiter().GetResult().AsString()));
        }
    }

    [Fact]
    public async Task WhatACallerDoesNext_DoesNotHoldUpTheLoad()
    {
        var gate = api.Hold(1);
        using var saved = new ManualResetEventSlim();
        cache.OnSet = _ =>
        {
            saved.Set();
            return Task.CompletedTask;
        };
        var flags = Start();
        var starter = Serve(flags);
        await gate.Reached;

        async Task<bool> BlockAfterwards()
        {
            await flags.SingleAsync("flag", Default).ConfigureAwait(false);
            // The load comes to this only if it isn't the one that runs this.
            return saved.Wait(TimeSpan.FromSeconds(5));
        }

        var waiters = Enumerable.Range(0, 3).Select(_ => BlockAfterwards()).ToArray();
        gate.Open();

        Assert.All(await Task.WhenAll(waiters).WaitAsync(Patience), Assert.True);
        await starter;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALoggerThatThrows_DoesNotGetInTheWay(bool works)
    {
        logger.OnLog = _ => throw new InvalidOperationException("disk full");
        if (!works)
        {
            api.IsDown();
        }

        var flags = Start();
        Assert.Equal(works ? "v1" : Default, await Serve(flags));
        var exception = await Record.ExceptionAsync(() => Refresh(flags));
        Assert.Equal(works ? null : "the API is down (2)", exception?.Message);
        Assert.Equal(2, api.Requests);
    }

    [Fact]
    public async Task ALoggerThatThrows_CostsNoAttempts()
    {
        logger.OnLog = _ => throw new InvalidOperationException("disk full");
        var requests = 0;
        using var httpClient = new HttpClient(new TestHttpMessageHandler(request => ++requests == 1
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
            : TestHttpMessageHandler.Json(request.RequestUri!.Host == "cdn.example.test"
                ? Entry("live")
                : """{"data":{"cdn":"https://cdn.example.test","path":"/flags.json"}}""")));
        using var client = new ApiClient("srv_test", "https://api.example.test", logger, false, httpClient);

        Assert.Equal("live", await Serve(Manager(client, cache, time, Ttl, logger)));
    }

    [Fact]
    public async Task ACacheThatEvaluatesOrRefreshes_DuringALoad_GetsWhatThereIs()
    {
        FlagManager? flags = null;
        var results = new ConcurrentQueue<string>();
        async Task Call(CancellationToken cancellationToken)
        {
            // On another thread, after an await: still a part of the load.
            await Task.Delay(1, cancellationToken).ConfigureAwait(false);
            await Task.Run(async () =>
            {
                results.Enqueue(await Serve(CopiesOf(flags!)[0]).ConfigureAwait(false));
                var exception = await Record.ExceptionAsync(() => Refresh(flags!)).ConfigureAwait(false);
                results.Enqueue(exception is FetchRulesException ? "throws" : $"{exception}");
            }, cancellationToken).ConfigureAwait(false);
        }

        cache.OnGet = Call;
        cache.OnSet = Call;
        flags = Start();

        Assert.Equal("v1", await Serve(flags));
        Assert.Equal([Default, "throws", "v1", "throws", "v1", "throws"], results);
        Assert.Equal(1, api.Requests);
        Assert.Empty(logger.Warnings);

        results.Clear();
        time.Advance(Ttl + 1);
        Assert.Equal("v2", await Serve(flags));
        Assert.Equal(["v1", "throws", "v2", "throws", "v2", "throws"], results);
    }

    [Fact]
    public async Task ALoggerThatEvaluatesOrRefreshes_DuringALoad_GetsWhatThereIs()
    {
        FlagManager? flags = null;
        var results = new ConcurrentQueue<string>();
        logger.OnLog = _ =>
        {
            results.Enqueue(Serve(flags!).GetAwaiter().GetResult());
            results.Enqueue(Record.Exception(() => Refresh(flags!).GetAwaiter().GetResult()) is FetchRulesException ? "throws" : "");
        };
        api.IsDown();
        flags = Start();

        Assert.Equal(Default, await Serve(flags));
        Assert.Equal([Default, "throws"], results);
        Assert.Equal(1, api.Requests);

        // The one line of a refresh, before its request.
        api.IsUp();
        await Refresh(flags);
        Assert.Equal([Default, "throws", Default, "throws"], results);
    }

    [Fact]
    public async Task WorkThatALoadLeavesBehind_IsLikeAnyOtherCaller_Afterwards()
    {
        var gate = new Gate();
        Task<string>? leftBehind = null;
        FlagManager? flags = null;
        cache.OnSet = _ =>
        {
            leftBehind ??= Task.Run(async () =>
            {
                await gate.PassAsync();
                await Refresh(flags!);
                return await Serve(flags!);
            });
            return Task.CompletedTask;
        };
        flags = Start();
        await Serve(flags);

        gate.Open();
        Assert.Equal("v2", await leftBehind!.WaitAsync(Patience));
    }

    [Fact]
    public async Task Dispose_ReleasesWhoeverWaits_AndLogsNoWarnings()
    {
        api.Answer = async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return RulesFile("never");
        };
        var gate = api.Hold(1);
        var flags = Start();
        var evaluation = Serve(flags);
        await gate.Reached;
        var refresh = Refresh(flags);

        api.Dispose();

        Assert.Equal(Default, await evaluation);
        var exception = await Assert.ThrowsAsync<FetchRulesException>(() => refresh);
        Assert.Equal("The client has been disposed", exception.Message);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(Default, await Serve(flags));
            time.Advance(31);
        }

        await Assert.ThrowsAsync<FetchRulesException>(() => Refresh(flags));
        Assert.Empty(logger.Warnings);
        api.Dispose();
    }

    [Fact]
    public async Task ADisposedClient_StillServesTheRulesItHas_AndThoseInTheCache()
    {
        var flags = Start();
        await Serve(flags);
        api.Dispose();
        api.Answer = (_, cancellationToken) => Task.FromCanceled<RulesResponse>(cancellationToken);

        time.Advance(Ttl + 1);
        Assert.Equal("v1", await Serve(flags));
        Assert.Equal("v1", await Serve(Start()));
        Assert.Empty(logger.Warnings);
    }

    [Theory]
    [InlineData("get")]
    [InlineData("set")]
    [InlineData("get and set")]
    public async Task Dispose_ReleasesWhoeverWaitsForTheCache(string stalled)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Stall(CancellationToken cancellationToken)
        {
            reached.TrySetResult();
            return Task.Delay(Timeout.Infinite, CancellationToken.None);
        }

        var flags = Start();
        flags.RuleStore.CacheTimeout = TimeSpan.FromHours(1);
        // A refresh reads the cache only after the API has answered, before it saves.
        cache.OnGet = stalled.Contains("get", StringComparison.Ordinal) ? Stall : null;
        cache.OnSet = stalled.Contains("set", StringComparison.Ordinal) ? Stall : null;
        var refresh = Refresh(flags);
        await reached.Task.WaitAsync(Patience);

        api.Dispose();

        await refresh;
        Assert.Equal("v1", await Serve(flags));
        Assert.Empty(logger.Warnings);
    }

    [Fact]
    public async Task Dispose_ReleasesAnEvaluationThatWaitsForTheCache()
    {
        var gate = new Gate();
        cache.OnGet = _ => gate.PassAsync(CancellationToken.None);
        api.Answer = (_, cancellationToken) => Task.FromCanceled<RulesResponse>(cancellationToken);
        var flags = Start();
        flags.RuleStore.CacheTimeout = TimeSpan.FromHours(1);
        var evaluation = Serve(flags);
        await gate.Reached;

        api.Dispose();

        Assert.Equal(Default, await evaluation);
        Assert.Empty(logger.Warnings);
    }

    [Fact]
    public void ALoggerWhoseScopesThrow_DoesNotGetInTheWay()
        => Assert.Null(SafeLogger.Wrap(new LoggerWithoutScopes()).BeginScope("scope"));

    private sealed class LoggerWithoutScopes : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => throw new InvalidOperationException("no scopes");

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            // Only its scopes matter here.
        }
    }

    [Fact]
    public async Task Dispose_LeavesALoadAlone_WhenTheHttpClientIsTheCallers()
    {
        using var httpClient = new HttpClient();
        var supplied = new FakeApi(httpClient);
        var gate = supplied.Hold(1);
        var flags = Manager(supplied, cache, time, Ttl, logger);
        var evaluation = Serve(flags);
        await gate.Reached;

        supplied.Dispose();
        gate.Open();

        Assert.Equal("v1", await evaluation);
        await Refresh(flags);
        Assert.Equal("v2", await Serve(flags));
    }

    [Fact]
    public async Task Dispose_EndsARealRequest()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        // Plain HTTP is safe here: the server listens on the loopback address only, and only in this test.
#pragma warning disable S5332
        var client = new ApiClient("srv_test", $"http://{listener.LocalEndpoint}", logger, false);
#pragma warning restore S5332
        var flags = Manager(client, cache, time, Ttl, logger);
        var evaluation = Serve(flags);
        using var connection = await listener.AcceptTcpClientAsync().WaitAsync(Patience);

        var timer = Stopwatch.StartNew();
        client.Dispose();
        Assert.Equal(Default, await evaluation);

        // Not by the time limit of the request.
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(9), $"took {timer.Elapsed}");
        Assert.Equal(Default, await Serve(flags));
        await Assert.ThrowsAsync<FetchRulesException>(() => Refresh(flags));
        Assert.Empty(logger.Warnings);
    }

    [Fact]
    public async Task NoException_IsLeftUnobserved()
    {
        const string Mark = "left behind by a load";
        var unobserved = new ConcurrentQueue<Exception>();
        void Collect(object? sender, UnobservedTaskExceptionEventArgs arguments)
        {
            if (arguments.Exception.ToString().Contains(Mark, StringComparison.Ordinal))
            {
                unobserved.Enqueue(arguments.Exception);
            }
        }

        TaskScheduler.UnobservedTaskException += Collect;
        try
        {
            await LeaveBehindAsync(Mark);
            for (var i = 0; i < 5; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                await Task.Delay(10);
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Collect;
        }

        Assert.Empty(unobserved);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private async Task LeaveBehindAsync(string mark)
    {
        // A cache that is given up on and fails after that, and a failed load that nobody waits for any more.
        var late = new Gate();
        var failed = new Gate();
        cache.OnGet = async _ =>
        {
            await late.PassAsync(CancellationToken.None);
            failed.Open();
            throw new InvalidOperationException(mark);
        };
        var gate = api.Hold(1);
        api.Answer = (_, _) => throw new InvalidOperationException(mark);
        // Not with the recorder: the exceptions it keeps would keep the tasks alive.
        var flags = Manager(api, cache, time);
        flags.RuleStore.CacheTimeout = TimeSpan.FromMilliseconds(20);
        using var caller = new CancellationTokenSource();
        Task[] calls = [flags.SingleAsync("flag", Default, caller.Token), flags.RefreshRulesAsync(caller.Token)];
        await gate.Reached;
        caller.Cancel();
        foreach (var call in calls)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        }

        late.Open();
        await failed.PassAsync().WaitAsync(Patience);
        gate.Open();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Refresh(flags));
    }
}
