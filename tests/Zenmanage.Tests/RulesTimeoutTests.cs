using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Zenmanage.Api;
using Zenmanage.Caching;
using Zenmanage.Defaults;
using Zenmanage.Exceptions;
using Zenmanage.Flagging;
using Zenmanage.Rules;
using Zenmanage.Tests.Helpers;

namespace Zenmanage.Tests;

/// <summary>
/// A rules request that times out is a failed attempt like any other. Only the caller's own
/// cancellation reaches the caller.
/// </summary>
public sealed class RulesTimeoutTests
{
    // Long enough that only a test that is really stuck reaches it.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(100);

    public enum Stall
    {
        Metadata,
        Cdn,
        CdnBody,
    }

    [Theory]
    [InlineData(Stall.Metadata, 3)]
    [InlineData(Stall.Cdn, 6)]
    [InlineData(Stall.CdnBody, 6)]
    public async Task GetRulesAsync_MakesThreeAttempts_WhenEachTimesOut(Stall stall, int requests)
    {
        var handler = Server(stall);
        using var apiClient = Client(handler);

        var exception = await Assert.ThrowsAsync<FetchRulesException>(() => apiClient.GetRulesAsync().WaitAsync(Patience));

        Assert.Equal(requests, handler.Requests.Count);
        Assert.Null(exception.StatusCode);
        Assert.IsType<TimeoutException>(exception.InnerException);
        Assert.Contains("request took longer than", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Stall.Metadata, 3)]
    [InlineData(Stall.Cdn, 4)]
    [InlineData(Stall.CdnBody, 4)]
    public async Task SingleAsync_ServesTheLiveValue_WhenOnlyTheFirstAttemptTimesOut(Stall stall, int requests)
    {
        var handler = Server(stall, times: 1);
        using var apiClient = Client(handler);
        // Leaves a slow machine time for the attempt that succeeds.
        apiClient.RulesTimeout = TimeSpan.FromMilliseconds(500);

        var flag = await Flags(apiClient).SingleAsync("plan", "default").WaitAsync(Patience);

        Assert.Equal("live", flag.AsString());
        Assert.Equal(requests, handler.Requests.Count);
    }

    [Theory]
    [InlineData(Stall.Metadata)]
    [InlineData(Stall.Cdn)]
    [InlineData(Stall.CdnBody)]
    public async Task SingleAsync_ServesTheInlineDefault_WhenEveryAttemptTimesOut(Stall stall)
    {
        using var apiClient = Client(Server(stall));

        var flag = await Flags(apiClient).SingleAsync("plan", "default").WaitAsync(Patience);

        Assert.Equal("default", flag.AsString());
    }

    [Fact]
    public async Task SingleAsync_ServesTheDefaultsCollection_WhenEveryAttemptTimesOut()
    {
        using var apiClient = Client(Server(Stall.Metadata));
        var flags = Flags(apiClient).WithDefaults(new DefaultsCollection().Add("plan", "collected"));

        var flag = await flags.SingleAsync("plan").WaitAsync(Patience);

        Assert.Equal("collected", flag.AsString());
    }

    [Fact]
    public async Task SingleAsync_NamesTheTimeout_WhenEveryAttemptTimesOutAndThereIsNoDefault()
    {
        using var apiClient = Client(Server(Stall.Metadata));

        var exception = await Assert.ThrowsAsync<EvaluationException>(() => Flags(apiClient).SingleAsync("plan").WaitAsync(Patience));

        Assert.StartsWith("Flag not found: plan (rules failed to load: Failed to fetch rules after 3 attempts: API metadata request took longer than", exception.Message, StringComparison.Ordinal);
        Assert.IsType<FetchRulesException>(exception.InnerException);
    }

    [Fact]
    public async Task AllAsync_ServesTheDefaultsCollection_WhenEveryAttemptTimesOut()
    {
        using var apiClient = Client(Server(Stall.Metadata));
        var flags = Flags(apiClient).WithDefaults(new DefaultsCollection().Add("plan", "collected"));

        var flag = Assert.Single(await flags.AllAsync().WaitAsync(Patience));

        Assert.Equal("plan", flag.Key);
        Assert.Equal("collected", flag.AsString());
    }

    [Fact]
    public async Task AllAsync_IsEmpty_WhenEveryAttemptTimesOutAndThereAreNoDefaults()
    {
        using var apiClient = Client(Server(Stall.Metadata));

        Assert.Empty(await Flags(apiClient).AllAsync().WaitAsync(Patience));
    }

    [Theory]
    [InlineData(Stall.Metadata, 3)]
    [InlineData(Stall.Cdn, 6)]
    [InlineData(Stall.CdnBody, 6)]
    public async Task SingleAsync_ServesTheDefault_WhenTheTimeoutOfASuppliedHttpClientIsShorter(Stall stall, int requests)
    {
        var handler = Server(stall);
        using var httpClient = new HttpClient(handler) { Timeout = ShortTimeout };
        using var apiClient = new ApiClient("srv_test", "https://api.zenmanage.com", NullLogger.Instance, false, httpClient);

        var flag = await Flags(apiClient).SingleAsync("plan", "default").WaitAsync(Patience);

        Assert.Equal("default", flag.AsString());
        Assert.Equal(requests, handler.Requests.Count);
        Assert.Equal(ShortTimeout, httpClient.Timeout);
    }

    [Fact]
    public async Task GetRulesAsync_LimitsEachRequestSeparately()
    {
        // Two requests of 0.6 seconds: together over the limit of 1 second, each within it.
        var handler = new TestHttpMessageHandler(async (request, cancellationToken) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(0.6), cancellationToken);
            return Answer(request);
        });
        using var apiClient = Client(handler);
        apiClient.RulesTimeout = TimeSpan.FromSeconds(1);

        await apiClient.GetRulesAsync().WaitAsync(Patience);

        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public void Client_LimitsARulesRequestToTenSeconds()
    {
        using var apiClient = new ApiClient("srv_test", "https://api.zenmanage.com", NullLogger.Instance);

        Assert.Equal(TimeSpan.FromSeconds(10), apiClient.RulesTimeout);
    }

    [Fact]
    public async Task GetRulesAsync_TimesOut_WhenARealServerStopsHalfwayThroughTheBody()
    {
        using var server = new HalfAnswerServer();
        using var apiClient = new ApiClient("srv_test", server.Endpoint, NullLogger.Instance, false);
        apiClient.RulesTimeout = ShortTimeout;

        var exception = await Assert.ThrowsAsync<FetchRulesException>(() => apiClient.GetRulesAsync().WaitAsync(Patience));

        Assert.IsType<TimeoutException>(exception.InnerException);
        Assert.Equal(3, server.Connections);
    }

    [Fact]
    public async Task SingleAsync_IsCancelled_AndSendsNothing_WhenTheCallersTokenAlreadyIs()
    {
        var handler = Server(Stall.Metadata);
        using var apiClient = Client(handler);
        using var caller = new CancellationTokenSource();
        caller.Cancel();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Flags(apiClient).SingleAsync("plan", "default", caller.Token).WaitAsync(Patience));

        Assert.Equal(caller.Token, exception.CancellationToken);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task RefreshRulesAsync_IsCancelled_AndSendsNothing_WhenTheCallersTokenAlreadyIs()
    {
        using var server = new HalfAnswerServer();
        using var apiClient = new ApiClient("srv_test", server.Endpoint, NullLogger.Instance, false);

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Flags(apiClient).RefreshRulesAsync(new CancellationToken(canceled: true)).WaitAsync(Patience));

        Assert.True(exception.CancellationToken.IsCancellationRequested);
        Assert.Equal(0, server.Connections);
    }

    [Theory]
    [InlineData(Stall.Metadata, 1)]
    [InlineData(Stall.Cdn, 2)]
    [InlineData(Stall.CdnBody, 2)]
    public async Task SingleAsync_IsCancelled_AtOnce_WhenTheCallerCancelsDuringARequest(Stall stall, int requests)
    {
        using var caller = new CancellationTokenSource();
        var handler = Server(stall, onStall: () => caller.CancelAfter(20));
        using var apiClient = Client(handler);
        apiClient.RulesTimeout = Patience * 3;

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Flags(apiClient).SingleAsync("plan", "default", caller.Token).WaitAsync(Patience));

        // The caller's own token, not the one that also carries the time limit.
        Assert.Equal(caller.Token, exception.CancellationToken);
        Assert.Equal(requests, handler.Requests.Count);
    }

    [Fact]
    public async Task AllAsync_IsCancelled_WhenTheCallerCancelsDuringARequest()
    {
        using var caller = new CancellationTokenSource();
        var handler = Server(Stall.Metadata, onStall: () => caller.CancelAfter(20));
        using var apiClient = Client(handler);
        apiClient.RulesTimeout = Patience * 3;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Flags(apiClient).AllAsync(caller.Token).WaitAsync(Patience));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task SingleAsync_IsCancelled_WhenTheCallerCancelsBetweenAttempts_AndTheLoadGoesOnForTheNextCall()
    {
        using var caller = new CancellationTokenSource();
        var handler = Server(Stall.Metadata, times: 1);
        var logger = new CallbackLogger("Retrying rules fetch", caller.Cancel);
        using var apiClient = new ApiClient("srv_test", "https://api.zenmanage.com", logger, false, new HttpClient(handler));
        apiClient.RulesTimeout = TimeSpan.FromMilliseconds(500);
        var flags = Flags(apiClient);

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => flags.SingleAsync("plan", "default", caller.Token).WaitAsync(Patience));

        Assert.Equal(caller.Token, exception.CancellationToken);
        Assert.Equal("live", (await flags.SingleAsync("plan", "default").WaitAsync(Patience)).AsString());
        // One that timed out, then the metadata and the file: the next call made none of its own.
        Assert.Equal(3, handler.Requests.Count);
    }

    [Theory]
    [InlineData(Stall.Metadata)]
    [InlineData(Stall.Cdn)]
    [InlineData(Stall.CdnBody)]
    public async Task RefreshRulesAsync_ThrowsAndKeepsTheOldRules_WhenEveryAttemptTimesOut(Stall stall)
    {
        using var apiClient = Client(Server(stall, skip: 1));
        var flags = Flags(apiClient);
        await flags.SingleAsync("plan", "default");

        var exception = await Assert.ThrowsAsync<FetchRulesException>(() => flags.RefreshRulesAsync().WaitAsync(Patience));

        Assert.IsType<TimeoutException>(exception.InnerException);
        Assert.Equal("live", (await flags.SingleAsync("plan", "default")).AsString());
    }

    [Fact]
    public async Task RefreshRulesAsync_IsCancelled_AndKeepsTheOldRules_WhenTheCallerCancels()
    {
        using var caller = new CancellationTokenSource();
        var handler = Server(Stall.Metadata, skip: 1, onStall: () => caller.CancelAfter(20));
        using var apiClient = Client(handler);
        apiClient.RulesTimeout = Patience * 3;
        var flags = Flags(apiClient);
        await flags.SingleAsync("plan", "default");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => flags.RefreshRulesAsync(caller.Token).WaitAsync(Patience));

        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal("live", (await flags.SingleAsync("plan", "default")).AsString());
    }

    [Fact]
    public async Task SingleAsync_ServesTheDefault_WhenACustomCacheTimesOut()
    {
        using var apiClient = Client(Server(Stall.Metadata));
        var flags = new FlagManager(apiClient, new TimedOutCache(), new RuleEngine(), 3600, NullLogger.Instance);

        var flag = await flags.SingleAsync("plan", "default").WaitAsync(Patience);

        Assert.Equal("default", flag.AsString());
    }

    [Fact]
    public async Task SingleAsync_IsCancelled_WhenACustomCacheStopsForTheCallersCancellation()
    {
        using var apiClient = Client(Server(Stall.Metadata));
        var flags = new FlagManager(apiClient, new TimedOutCache(), new RuleEngine(), 3600, NullLogger.Instance);
        using var caller = new CancellationTokenSource();
        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => flags.SingleAsync("plan", "default", caller.Token).WaitAsync(Patience));
    }

    private static ApiClient Client(TestHttpMessageHandler handler)
        => new("srv_test", "https://api.zenmanage.com", NullLogger.Instance, false, new HttpClient(handler))
        {
            RulesTimeout = ShortTimeout,
        };

    private static IFlagManager Flags(ApiClient apiClient)
        => new FlagManager(apiClient, new NullCache(), new RuleEngine(), 3600, NullLogger.Instance);

    /// <summary>
    /// Stalls at one point of a rules load, <paramref name="times"/> times, once it has let
    /// <paramref name="skip"/> loads past it.
    /// </summary>
    private static TestHttpMessageHandler Server(Stall stall, int skip = 0, int times = int.MaxValue, Action? onStall = null)
    {
        var arrivals = 0;
        return new TestHttpMessageHandler(async (request, cancellationToken) =>
        {
            var isCdn = request.RequestUri!.Host == "cdn.zenmanage.com";
            if (isCdn != (stall != Stall.Metadata) || ++arrivals <= skip || arrivals - skip > times)
            {
                return Answer(request);
            }

            if (stall == Stall.CdnBody)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream(onStall)) };
            }

            onStall?.Invoke();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new UnreachableException();
        });
    }

    private static HttpResponseMessage Answer(HttpRequestMessage request)
        => TestHttpMessageHandler.Json(request.RequestUri!.Host == "cdn.zenmanage.com"
            ? """{"version":"2026-02-24","flags":[{"version":"1","type":"string","key":"plan","name":"Plan","target":{"value":{"value":{"string":"live"}}},"rules":[]}]}"""
            : """{"data":{"cdn":"https://cdn.zenmanage.com","path":"/flags.json"}}""");

    /// <summary>A body that starts and then never goes on.</summary>
    private sealed class StalledStream(Action? onStall) : MemoryStream
    {
        private bool started;

        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await destination.WriteAsync("{\"version\":"u8.ToArray(), cancellationToken);
            await ReadAsync(Memory<byte>.Empty, cancellationToken);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!started)
            {
                started = true;
                onStall?.Invoke();
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new UnreachableException();
        }
    }

    /// <summary>Answers each request with headers and one byte of the body, then keeps the connection open.</summary>
    private sealed class HalfAnswerServer : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly List<TcpClient> connections = new();

        public HalfAnswerServer()
        {
            listener.Start();
            _ = AcceptAsync();
        }

        // Plain HTTP is safe here: the server listens on the loopback address only, and only in this test.
#pragma warning disable S5332
        public string Endpoint => $"http://{listener.LocalEndpoint}";
#pragma warning restore S5332

        public int Connections
        {
            get
            {
                lock (connections)
                {
                    return connections.Count;
                }
            }
        }

        public void Dispose()
        {
            listener.Stop();
            lock (connections)
            {
                connections.ForEach(connection => connection.Dispose());
            }
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var connection = await listener.AcceptTcpClientAsync();
                    lock (connections)
                    {
                        connections.Add(connection);
                    }

                    await connection.GetStream().WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 1000\r\n\r\n{"));
                }
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException or IOException)
            {
                // The test is over.
            }
        }
    }

    private sealed class CallbackLogger(string message, Action callback) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).StartsWith(message, StringComparison.Ordinal))
            {
                callback();
            }
        }
    }

    /// <summary>A cache on a server that doesn't answer in time, as a client library reports it.</summary>
    private sealed class TimedOutCache : IZenmanageCache
    {
        public Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
            => Task.FromException<string?>(new TaskCanceledException("The cache did not answer in time"));

        public Task SetAsync(string key, string value, int ttlSeconds, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<bool> HasAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task ClearAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
