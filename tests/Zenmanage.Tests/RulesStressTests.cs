using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Zenmanage.Caching;
using Zenmanage.Exceptions;
using Zenmanage.Flagging;
using Zenmanage.Tests.Helpers;
using static Zenmanage.Tests.Helpers.RulesFixtures;

namespace Zenmanage.Tests;

/// <summary>Tests that keep the thread pool busy, which others with short time limits don't survive.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class BusyTests
{
    public const string Name = "Busy";
}

/// <summary>Many tasks evaluate, refresh and cancel at random, while the API fails at random.</summary>
[Collection(BusyTests.Name)]
public sealed class RulesStressTests
{
    private const int Tasks = 24;

    // The time runs a thousand times as fast, so the TTL and the wait of ten seconds take ten milliseconds.
    private const int Speed = 1000;
    private const int ShortTtl = 10;

    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(3);

    // A slow machine gets more time to make every kind of event happen.
    private static readonly TimeSpan LongestDuration = TimeSpan.FromSeconds(9);

    private readonly Stopwatch timer = Stopwatch.StartNew();

    private readonly ConcurrentQueue<string> problems = new();
    private int loading;

    // The newest version that some evaluation has served.
    private int served;
    private int evaluated;
    private int waited;
    private int refreshed;
    private int failed;
    private int cancelled;

    [Fact]
    public async Task LoadsTakeTurns_AndRulesNeverGoBack()
    {
        var api = new FakeApi();
        api.Answer = async (number, _) =>
        {
            if (Interlocked.Increment(ref loading) > 1)
            {
                problems.Enqueue("two loads at a time");
            }

            try
            {
                await Pause();
                return Random.Shared.Next(3) switch
                {
                    0 => throw new FetchRulesException("the API is down"),
                    _ => RulesFile(number.ToString(CultureInfo.InvariantCulture)),
                };
            }
            finally
            {
                Interlocked.Decrement(ref loading);
            }
        };
        var time = new FastTime();
        var flags = Manager(api, new InMemoryCache(time), time, ShortTtl);
        IFlagManager[] managers = [flags, .. CopiesOf(flags)];

        bool EnoughHappened()
            => evaluated > 1000 && waited > 20 && refreshed > 20 && failed > 20 && cancelled > 20 && api.Requests > 50;

        var work = Enumerable.Range(0, Tasks).Select(number => Task.Run(async () =>
        {
            while (timer.Elapsed < Duration || (!EnoughHappened() && timer.Elapsed < LongestDuration))
            {
                await Act(managers[number % managers.Length], api);
            }
        })).ToArray();
        await Task.WhenAll(work).WaitAsync(LongestDuration + Patience);

        Assert.Empty(problems.Distinct().Take(10));
        var counts = $"{evaluated} evaluated, {waited} waited, {refreshed} refreshed, {failed} failed, {cancelled} cancelled, {api.Requests} requests";
        Assert.True(EnoughHappened(), $"too little happened: {counts}");
    }

    [Fact]
    public async Task ManyThreadPoolThreads_CanBlockOnTheFirstLoad()
    {
        var api = new FakeApi();
        var flags = Manager(api);
        api.Answer = async (number, cancellationToken) =>
        {
            await Task.Delay(1, cancellationToken);
            return RulesFile($"v{number}");
        };

        var calls = Enumerable.Range(0, Environment.ProcessorCount * 2)
            .Select(_ => Task.Run(() => flags.SingleAsync("flag", Default).GetAwaiter().GetResult().AsString()))
            .ToArray();

        Assert.All(await Task.WhenAll(calls).WaitAsync(Patience * 2), served => Assert.Equal("v1", served));
        Assert.Equal(1, api.Requests);
    }

    /// <summary>Only half of the time: many refreshes in a row keep the rules so new that no evaluation has to load them.</summary>
    private bool IsTimeToRefresh => timer.ElapsedMilliseconds / 100 % 2 == 0;

    private static Task Pause() => Random.Shared.Next(3) == 0 ? Task.Delay(1) : Task.Run(() => Thread.SpinWait(Random.Shared.Next(5000)));

    private async Task Act(IFlagManager flags, FakeApi api)
    {
        using var caller = new CancellationTokenSource();
        if (Random.Shared.Next(4) == 0)
        {
            caller.CancelAfter(TimeSpan.FromMilliseconds(Random.Shared.Next(3)));
        }

        try
        {
            if (IsTimeToRefresh && Random.Shared.Next(100) == 0)
            {
                await RefreshAndCheck(flags, api, caller.Token);
            }
            else
            {
                await EvaluateAndCheck(flags, caller.Token);
            }
        }
        catch (OperationCanceledException exception) when (exception.CancellationToken == caller.Token && caller.IsCancellationRequested)
        {
            Interlocked.Increment(ref cancelled);
        }
        catch (Exception exception)
        {
            problems.Enqueue(exception.ToString());
        }

        if (Random.Shared.Next(50) == 0)
        {
            await Task.Yield();
        }
    }

    private async Task EvaluateAndCheck(IFlagManager flags, CancellationToken cancellationToken)
    {
        var before = Volatile.Read(ref served);
        var evaluation = flags.SingleAsync("flag", "0", cancellationToken);
        if (!evaluation.IsCompleted)
        {
            Interlocked.Increment(ref waited);
        }

        var version = int.Parse((await evaluation).AsString(), CultureInfo.InvariantCulture);
        Interlocked.Increment(ref evaluated);
        if (version < before)
        {
            problems.Enqueue("rules went back");
        }

        NoteServed(version);
    }

    private async Task RefreshAndCheck(IFlagManager flags, FakeApi api, CancellationToken cancellationToken)
    {
        var before = api.Requests;
        try
        {
            await flags.RefreshRulesAsync(cancellationToken);
        }
        catch (FetchRulesException)
        {
            Interlocked.Increment(ref failed);
            return;
        }

        Interlocked.Increment(ref refreshed);
        var version = int.Parse((await flags.SingleAsync("flag", "0")).AsString(), CultureInfo.InvariantCulture);
        if (version <= before)
        {
            problems.Enqueue("a refresh succeeded with rules from before it");
        }

        NoteServed(version);
    }

    private void NoteServed(int version)
    {
        int seen;
        while ((seen = Volatile.Read(ref served)) < version)
        {
            Interlocked.CompareExchange(ref served, version, seen);
        }
    }

    private sealed class FastTime : TimeProvider
    {
        private readonly long start = Stopwatch.GetTimestamp();
        private readonly DateTimeOffset startWall = DateTimeOffset.UtcNow;
        private long last;

        public override long GetTimestamp() => start + ((Stopwatch.GetTimestamp() - start) * Speed);

        // Never the same millisecond twice, so that a request is never as old as the one before it.
        public override DateTimeOffset GetUtcNow()
        {
            var now = (long)(Stopwatch.GetElapsedTime(start).TotalMilliseconds * Speed);
            long previous;
            do
            {
                previous = Volatile.Read(ref last);
                now = Math.Max(now, previous + 1);
            }
            while (Interlocked.CompareExchange(ref last, now, previous) != previous);

            return startWall.AddMilliseconds(now);
        }
    }
}
