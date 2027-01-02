using System.Diagnostics;
using System.Net;
using System.Net.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Zenmanage.Api;
using Zenmanage.Caching;
using Zenmanage.Contexting;
using Zenmanage.Flagging;
using Zenmanage.Rules;
using Zenmanage.Tests.Helpers;

namespace Zenmanage.Tests;

/// <summary>Usage reports are sent in the background: they never delay or fail an evaluation.</summary>
public sealed class UsageReportingTests
{
    // Long enough that only a test that is really stuck reaches it.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task SingleAsync_ReturnsBeforeAStalledReportIsAnswered()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var handler = new TestHttpMessageHandler((_, _) => answer.Task);
        using var apiClient = Client(handler);

        var flag = await Flags(apiClient).SingleAsync("missing-flag", true).WaitAsync(Patience);

        Assert.True(flag.IsEnabled());
        await ReportsArriveAsync(handler, 1);
        answer.SetResult(new HttpResponseMessage(HttpStatusCode.Accepted));
    }

    [Fact]
    public async Task SingleAsync_DoesNotRunTheSendOnTheCallersThread()
    {
        using var release = new ManualResetEventSlim();
        // A handler that blocks before it returns a task, as a system proxy lookup can.
        var handler = new TestHttpMessageHandler((_, _) =>
        {
            release.Wait(Patience);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
        });
        using var apiClient = Client(handler);
        var flags = Flags(apiClient);

        var timer = Stopwatch.StartNew();
        await flags.SingleAsync("missing-flag", true);

        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5), $"the evaluation took {timer.Elapsed}");
        release.Set();
    }

    [Fact]
    public async Task SingleAsync_ReportsAfterItsCancellationTokenIsCancelled()
    {
        var handler = new TestHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Accepted));
        using var apiClient = Client(handler);
        using var request = new CancellationTokenSource();

        await Flags(apiClient).SingleAsync("missing-flag", true, request.Token);
        request.Cancel();

        await ReportsArriveAsync(handler, 1);
    }

    [Fact]
    public async Task SingleAsync_ReportsTheContextAsItWasWhenTheFlagWasRead()
    {
        var release = new TaskCompletionSource();
        var handler = new TestHttpMessageHandler(async (_, _) =>
        {
            await release.Task;
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });
        var apiClient = Client(handler);
        var context = Context.Single("user", "user-123");
        var flags = Flags(apiClient).WithContext(context);
        // Fills every send slot, so the last report is still waiting while the context changes.
        for (var i = 0; i < 9; i++)
        {
            await flags.SingleAsync("missing-flag", true);
        }

        context.AddAttribute(new global::Zenmanage.Contexting.Attribute("plan", new[] { "added-later" }));
        release.SetResult();
        apiClient.Dispose();

        Assert.Equal(9, handler.Requests.Count);
        Assert.All(handler.Requests, sent => Assert.DoesNotContain("added-later", sent.Headers.GetValues("X-ZEN-CONTEXT").Single()));
    }

    [Fact]
    public async Task ReportUsageAsync_LimitsEachAttempt_AndRetries()
    {
        var handler = new TestHttpMessageHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new UnreachableException();
        });
        using var apiClient = Client(handler);
        apiClient.UsageTimeout = TimeSpan.FromMilliseconds(50);

        await apiClient.ReportUsageAsync("slow-flag", null).WaitAsync(Patience);

        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task ReportUsageAsync_StopsAtTheCallersCancellation()
    {
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var handler = new TestHttpMessageHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new UnreachableException();
        });
        using var apiClient = Client(handler);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => apiClient.ReportUsageAsync("slow-flag", null, cancellationToken: caller.Token).WaitAsync(Patience));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public void Client_LimitsAnAttemptToFiveSeconds_AndWaitsTenWhenDisposed()
    {
        using var apiClient = Client(new TestHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Accepted)));

        Assert.Equal(TimeSpan.FromSeconds(5), apiClient.UsageTimeout);
        Assert.Equal(TimeSpan.FromSeconds(10), apiClient.FlushTimeout);
    }

    private static async Task DisposeAsync(ApiClient apiClient, bool isAsync)
    {
        if (isAsync)
        {
            await apiClient.DisposeAsync();
        }
        else
        {
            apiClient.Dispose();
        }
    }

    [Fact]
    public async Task FlushAsync_WaitsForQueuedReports_AndTakesNewOnes()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var handler = new TestHttpMessageHandler((_, _) => answer.Task);
        using var apiClient = Client(handler);
        await Flags(apiClient).SingleAsync("missing-flag", true);
        await ReportsArriveAsync(handler, 1);

        var flush = apiClient.PendingReports.FlushAsync(Patience, CancellationToken.None);

        Assert.False(flush.IsCompleted);
        answer.SetResult(new HttpResponseMessage(HttpStatusCode.Accepted));
        await flush;
        await Flags(apiClient).SingleAsync("missing-flag", true);
        await ReportsArriveAsync(handler, 2);
    }

    [Fact]
    public async Task FlushAsync_DoesNotWaitForReportsQueuedLater()
    {
        var first = new TaskCompletionSource();
        var later = new TaskCompletionSource();
        var queue = new UsageReportQueue(NullLogger.Instance);
        queue.Add("first", _ => first.Task);

        var flush = queue.FlushAsync(Patience, CancellationToken.None);
        queue.Add("later", _ => later.Task);
        first.SetResult();

        await flush.WaitAsync(Patience / 2);
        Assert.False(later.Task.IsCompleted);
        later.SetResult();
        await queue.CloseAsync(Patience);
    }

    [Fact]
    public async Task FlushUsageAsync_WaitsForTheReportsOfTheClient()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var handler = new TestHttpMessageHandler((_, _) => answer.Task);
        var cache = new InMemoryCache();
        await cache.SetAsync(RulesCacheKey.For("https://api.zenmanage.com", "srv_test"), "{\"version\":\"1\",\"flags\":[]}", 60);
        using var sdk = new global::Zenmanage.Zenmanage(
            ConfigBuilder.Create()
                .WithEnvironmentToken("srv_test")
                .WithCache(cache)
                .WithHttpClientFactory(() => new HttpClient(handler))
                .Build());
        await sdk.Flags().SingleAsync("missing-flag", true);

        var flush = sdk.FlushUsageAsync();

        Assert.False(flush.IsCompleted);
        answer.SetResult(new HttpResponseMessage(HttpStatusCode.Accepted));
        await flush.WaitAsync(Patience / 2);
    }

    [Fact]
    public async Task FlushAsync_GivesUpQuietlyAfterItsTimeout_AndWhenItIsCancelled()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var handler = new TestHttpMessageHandler((_, _) => answer.Task);
        using var apiClient = Client(handler);
        await apiClient.PendingReports.FlushAsync(Patience, CancellationToken.None);
        await Flags(apiClient).SingleAsync("missing-flag", true);

        await apiClient.PendingReports.FlushAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => apiClient.PendingReports.FlushAsync(Patience, new CancellationToken(canceled: true)));

        answer.SetResult(new HttpResponseMessage(HttpStatusCode.Accepted));
    }

    /// <summary>The thread of a UI must stay free while the reports are sent.</summary>
    [Fact]
    public async Task DisposeAsync_DoesNotBlockTheCaller()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var handler = new TestHttpMessageHandler((_, _) => answer.Task);
        var apiClient = Client(handler);
        await Flags(apiClient).SingleAsync("missing-flag", true);
        await ReportsArriveAsync(handler, 1);

        var disposal = apiClient.DisposeAsync().AsTask();

        Assert.False(disposal.IsCompleted);
        answer.SetResult(new HttpResponseMessage(HttpStatusCode.Accepted));
        await disposal.WaitAsync(Patience);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispose_WaitsForQueuedReports(bool isAsync)
    {
        var answered = 0;
        var handler = new TestHttpMessageHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(100, cancellationToken);
            Interlocked.Increment(ref answered);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });
        var apiClient = Client(handler);
        var flags = Flags(apiClient);
        for (var i = 0; i < 20; i++)
        {
            await flags.SingleAsync("missing-flag", true);
        }

        await DisposeAsync(apiClient, isAsync);

        Assert.Equal(20, answered);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispose_GivesUpOnReportsThatDoNotFinishInTime(bool isAsync)
    {
        var cancelled = new TaskCompletionSource();
        var handler = new TestHttpMessageHandler(async (_, cancellationToken) =>
        {
            using var registration = cancellationToken.Register(() => cancelled.TrySetResult());
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new UnreachableException();
        });
        var apiClient = Client(handler);
        apiClient.UsageTimeout = Patience * 3;
        apiClient.FlushTimeout = TimeSpan.FromMilliseconds(200);
        await Flags(apiClient).SingleAsync("missing-flag", true);
        await ReportsArriveAsync(handler, 1);

        var timer = Stopwatch.StartNew();
        await DisposeAsync(apiClient, isAsync);

        Assert.True(timer.Elapsed < Patience, $"Dispose took {timer.Elapsed}");
        await cancelled.Task.WaitAsync(Patience);
    }

    [Fact]
    public async Task SingleAsync_AfterDispose_EvaluatesAndSendsNoReport()
    {
        var handler = new TestHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Accepted));
        var apiClient = Client(handler);
        apiClient.Dispose();

        var flag = await Flags(apiClient).SingleAsync("missing-flag", true);
        await Task.Delay(200);

        Assert.True(flag.IsEnabled());
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task QueuedReports_AreSentEightAtATime_AndDroppedPastTheCapacity()
    {
        var release = new TaskCompletionSource();
        var handler = new TestHttpMessageHandler(async (_, _) =>
        {
            await release.Task;
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });
        var apiClient = Client(handler);
        apiClient.PendingReports.Capacity = 12;
        var flags = Flags(apiClient);
        for (var i = 0; i < 30; i++)
        {
            await flags.SingleAsync("missing-flag", true);
        }

        await ReportsArriveAsync(handler, 8);
        await Task.Delay(200);
        Assert.Equal(8, handler.Requests.Count);

        release.SetResult();
        apiClient.Dispose();

        Assert.Equal(12, handler.Requests.Count);
    }

    [Fact]
    public async Task SingleAsync_ReportsTheDefaultValueAsItWasWhenTheFlagWasRead()
    {
        var release = new TaskCompletionSource();
        var handler = new TestHttpMessageHandler(async (_, _) =>
        {
            await release.Task;
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });
        var apiClient = Client(handler);
        var flags = Flags(apiClient);
        var settings = new Dictionary<string, int> { ["limit"] = 10 };
        // Fills every send slot, so the last report is still waiting while the value changes.
        for (var i = 0; i < 9; i++)
        {
            await flags.SingleAsync("missing-flag", settings);
        }

        settings["limit"] = 99;
        release.SetResult();
        apiClient.Dispose();

        Assert.Equal(9, handler.Requests.Count);
        Assert.All(handler.Requests, sent => Assert.Equal("{\"missing-flag\":{\"limit\":10}}", sent.Headers.GetValues("X-ZEN-DEFAULT-VALUE").Single()));
    }

    [Fact]
    public async Task SingleAsync_IsUnaffectedByAReportThatThrows()
    {
        var handler = new TestHttpMessageHandler(_ => throw new InvalidOperationException("boom"));
        var apiClient = Client(handler);

        var flag = await Flags(apiClient).SingleAsync("missing-flag", true);

        Assert.True(flag.IsEnabled());
        await ReportsArriveAsync(handler, 3);
        apiClient.Dispose();
    }

    [Fact]
    public async Task AHandlerThatIgnoresCancellation_HoldsUpNeitherTheEvaluationNorDispose()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        var handler = new TestHttpMessageHandler((_, _) => answer.Task);
        var apiClient = Client(handler);
        apiClient.UsageTimeout = TimeSpan.FromMilliseconds(50);
        apiClient.FlushTimeout = TimeSpan.FromMilliseconds(200);

        var flag = await Flags(apiClient).SingleAsync("missing-flag", true).WaitAsync(Patience);
        await ReportsArriveAsync(handler, 1);
        var timer = Stopwatch.StartNew();
        apiClient.Dispose();

        Assert.True(flag.IsEnabled());
        Assert.True(timer.Elapsed < Patience, $"Dispose took {timer.Elapsed}");
        answer.SetCanceled();
    }

    [Fact]
    public async Task ProcessExit_WaitsFiveSecondsInAll_HoweverManyClientsAreStalled()
    {
        var release = new TaskCompletionSource();
        var handler = new TestHttpMessageHandler(async (_, _) =>
        {
            await release.Task;
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });
        var clients = new[] { Client(handler), Client(handler) };
        foreach (var apiClient in clients)
        {
            apiClient.UsageTimeout = Patience * 3;
            await Flags(apiClient).SingleAsync("missing-flag", true);
        }

        var timer = Stopwatch.StartNew();
        UsageReportQueue.WaitAtExit();
        var waited = timer.Elapsed;
        release.SetResult();
        foreach (var apiClient in clients)
        {
            apiClient.Dispose();
        }

        // Each client in turn would be 10 seconds.
        Assert.InRange(waited, TimeSpan.FromSeconds(4.5), TimeSpan.FromSeconds(9));
    }

    private static ApiClient Client(TestHttpMessageHandler handler)
        => new("srv_test", "https://api.zenmanage.com", NullLogger.Instance, true, new HttpClient(handler));

    // The cache already holds an empty rules file, so the only requests are usage reports.
    private static IFlagManager Flags(ApiClient apiClient)
        => new FlagManager(apiClient, new LoadedCache(), new RuleEngine(), 3600, NullLogger.Instance);

    private static async Task ReportsArriveAsync(TestHttpMessageHandler handler, int count)
    {
        var timer = Stopwatch.StartNew();
        while (handler.Requests.Count < count)
        {
            Assert.True(timer.Elapsed < Patience, $"only {handler.Requests.Count} of {count} usage reports arrived");
            await Task.Delay(10);
        }
    }

    private sealed class LoadedCache : IZenmanageCache
    {
        public Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>("""{"version":"2026-02-24","flags":[]}""");

        public Task SetAsync(string key, string value, int ttlSeconds, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<bool> HasAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task ClearAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
