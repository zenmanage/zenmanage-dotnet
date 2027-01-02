using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Zenmanage.Contexting;
using Zenmanage.Exceptions;
using Zenmanage.Internal;

namespace Zenmanage.Api;

/// <summary>
/// HTTP client used to fetch flag rules and report usage.
/// </summary>
public class ApiClient : IDisposable, IAsyncDisposable
{
    private const string RulesPath = "v1/flag-json";
    private const int MaxRetries = 3;
    private const int RetryDelayMilliseconds = 100;
    private const int MaxConcurrentUsageReports = 8;

    private readonly HttpClient httpClient;
    private readonly bool ownsHttpClient;
    private readonly ILogger logger;
    private readonly bool enableUsageReporting;
    private readonly string environmentToken;
    private readonly string clientAgent;
    private readonly SemaphoreSlim usageSlots = new(MaxConcurrentUsageReports);

    // Never disposed: it has no timer, and a load can still read its token.
    private readonly CancellationTokenSource closed = new();

    public ApiClient(
        string environmentToken,
        string apiEndpoint,
        ILogger logger,
        bool enableUsageReporting = true,
        HttpClient? httpClient = null,
        string? clientAgent = null)
    {
        this.logger = logger = SafeLogger.Wrap(logger);
        this.enableUsageReporting = enableUsageReporting;
        this.environmentToken = environmentToken;
        PendingReports = new UsageReportQueue(logger);
        ownsHttpClient = httpClient is null;
        this.httpClient = httpClient ?? new HttpClient();
        this.httpClient.BaseAddress = BaseAddressFor(apiEndpoint);
        this.httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        this.clientAgent = $"{clientAgent ?? SdkInfo.ClientAgent}/{SdkInfo.Version}";

        // Fails here, at setup, for a key that can't be sent as a header.
        CreateApiRequest(HttpMethod.Get, RulesPath).Dispose();
        RulesCacheKey = Caching.RulesCacheKey.For(apiEndpoint, environmentToken);
    }

    /// <summary>The key to cache the rules of this environment under.</summary>
    internal string RulesCacheKey { get; }

    /// <summary>How long one request for the rules may take, to the API or to the CDN.</summary>
    internal TimeSpan RulesTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long one attempt to send a usage report may take.</summary>
    internal TimeSpan UsageTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How long <see cref="Dispose"/> waits for the usage reports not sent yet.</summary>
    internal TimeSpan FlushTimeout { get; set; } = TimeSpan.FromSeconds(10);

    internal UsageReportQueue PendingReports { get; }

    /// <summary>
    /// Cancelled when this instance is disposed and takes its <see cref="HttpClient"/> with it: no rules can be
    /// fetched from then on. An externally-supplied client goes on working, so this stays as it is.
    /// </summary>
    internal CancellationToken Closed => closed.Token;

    /// <summary>
    /// Waits up to 10 seconds for usage reports still being sent, then disposes the underlying
    /// <see cref="HttpClient"/>, but only when this instance created it itself (no external client
    /// or factory was supplied) — an externally-supplied client remains the caller's responsibility
    /// to dispose. A browser can't block its only thread, so there this returns at once and the
    /// reports go on in the background. <see cref="DisposeAsync"/> waits for them there too.
    /// </summary>
    public void Dispose()
    {
        GC.SuppressFinalize(this);
        if (OperatingSystem.IsBrowser())
        {
            _ = CloseAsync();
            return;
        }

        StopLoading();
        PendingReports.Close(FlushTimeout);
        DisposeHttpClient();
    }

    /// <summary>Like <see cref="Dispose"/>, but without blocking the thread while it waits.</summary>
    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return new ValueTask(CloseAsync());
    }

    private async Task CloseAsync()
    {
        StopLoading();
        await PendingReports.CloseAsync(FlushTimeout).ConfigureAwait(false);
        DisposeHttpClient();
    }

    private void StopLoading()
    {
        if (ownsHttpClient)
        {
            // Before the wait for the reports, so nobody waits for a load that can't be used. Async, so what
            // the load does next doesn't run here.
            _ = closed.CancelAsync();
        }
    }

    private void DisposeHttpClient()
    {
        if (ownsHttpClient)
        {
            httpClient.Dispose();
        }
    }

    /// <summary>
    /// Fetches metadata from the API and then loads the rules payload from the CDN URL.
    /// A 401, 403 or 404 from either fails at once; other failures get 3 attempts. Each request is
    /// limited to 10 seconds, and one that takes longer is a failed attempt.
    /// </summary>
    /// <exception cref="FetchRulesException">The rules could not be fetched, a timeout included.</exception>
    /// <exception cref="InvalidRulesException">The API or the CDN answered with something other than rules.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public virtual async Task<RulesResponse> GetRulesAsync(CancellationToken cancellationToken = default)
    {
        Exception? lastError = null;

        for (var attempt = 0; attempt < MaxRetries; attempt++)
        {
            try
            {
                if (attempt > 0)
                {
                    var delay = RetryDelayMilliseconds * (int)Math.Pow(2, attempt - 1);
                    logger.LogDebug("Retrying rules fetch in {Delay}ms (attempt {Attempt}/{MaxRetries})", delay, attempt + 1, MaxRetries);
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }

                var cdnUrl = await GetCdnRulesUrlAsync(cancellationToken).ConfigureAwait(false);
                using var request = new HttpRequestMessage(HttpMethod.Get, cdnUrl);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                var rules = await SendRulesRequestAsync<RulesResponse>(request, "CDN", cancellationToken).ConfigureAwait(false);

                if (rules is null || string.IsNullOrWhiteSpace(rules.Version) || rules.Flags is null)
                {
                    throw new InvalidRulesException("Invalid response format from CDN");
                }

                return rules;
            }
            catch (InvalidRulesException)
            {
                // Malformed data is not a transient failure — fail fast rather than retrying.
                throw;
            }
            catch (FetchRulesException exception) when (IsRejection(exception.StatusCode))
            {
                // A bad key, a suspended account or a missing file: asking again can't help.
                logger.LogWarning(exception, "Failed to fetch rules, not retrying");
                throw;
            }
            catch (Exception exception)
            {
                // A timed-out request is an OperationCanceledException too when the limit was the
                // HttpClient's own, so the caller's token tells the two apart, not the type.
                cancellationToken.ThrowIfCancellationRequested();

                lastError = exception;
                logger.LogWarning(exception, "Failed to fetch rules (attempt {Attempt}/{MaxRetries})", attempt + 1, MaxRetries);
            }
        }

        throw new FetchRulesException($"Failed to fetch rules after {MaxRetries} attempts: {lastError?.Message}", lastError!)
        {
            StatusCode = (lastError as FetchRulesException)?.StatusCode,
        };
    }

    /// <summary>
    /// Reports flag usage, retrying transient failures with exponential backoff. Errors are
    /// swallowed after the final attempt because usage reporting is non-critical and should
    /// never break the caller's application. Each attempt is limited to 5 seconds.
    /// </summary>
    public virtual async Task ReportUsageAsync(string key, Context? context, object? defaultValue = null, CancellationToken cancellationToken = default)
    {
        if (!enableUsageReporting)
        {
            return;
        }

        // Both headers are encoded before the first await, so they hold what the caller had at the
        // time of the call, however long the report waits to be sent.
        var contextHeader = context is not null && ShouldSendContext(context)
            ? JsonSerializer.Serialize(context.ToData(), Serialization.JsonOptions.TypeInfo<ContextData>())
            : null;
        var defaultValueHeader = EncodeDefaultValue(key, defaultValue);

        // Leaves the caller's thread, so a report sent in the background costs the caller no more.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

        await usageSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SendUsageReportAsync(key, contextHeader, defaultValueHeader, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            usageSlots.Release();
        }
    }

    /// <summary>Reports flag usage in the background. Returns at once and never throws.</summary>
    internal void QueueUsageReport(string key, Context? context, object? defaultValue)
    {
        if (enableUsageReporting)
        {
            PendingReports.Add(key, abandoned => ReportUsageAsync(key, context, defaultValue, abandoned));
        }
    }

    private async Task SendUsageReportAsync(string key, string? contextHeader, string? defaultValueHeader, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaxRetries; attempt++)
        {
            try
            {
                using var request = CreateApiRequest(HttpMethod.Post, $"v1/flags/{Uri.EscapeDataString(key)}/usage");

                if (contextHeader is not null)
                {
                    request.Headers.Add("X-ZEN-CONTEXT", contextHeader);
                }

                if (defaultValueHeader is not null)
                {
                    request.Headers.Add("X-ZEN-DEFAULT-VALUE", defaultValueHeader);
                }

                // A token for this attempt, not HttpClient.Timeout, which the rules requests share and
                // which is the caller's to set on a client they supply. It also covers the resends the
                // HTTP handler makes by itself.
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(UsageTimeout);

                using var response = await httpClient.SendAsync(request, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"Usage report failed with status {(int)response.StatusCode}");
                }

                return;
            }
            // A timed-out attempt is an OperationCanceledException too, so only the caller's own
            // cancellation is let through.
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                var nextAttempt = attempt + 1;
                if (nextAttempt < MaxRetries)
                {
                    var delay = RetryDelayMilliseconds * (int)Math.Pow(2, attempt);
                    logger.LogDebug(exception, "Failed to report flag usage for {Key}, retrying in {Delay}ms (attempt {Attempt}/{MaxRetries})", key, delay, nextAttempt, MaxRetries);
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    logger.LogWarning(exception, "Failed to report flag usage for {Key} after {MaxRetries} attempts", key, MaxRetries);
                }
            }
        }
    }

    private string? EncodeDefaultValue(string key, object? defaultValue)
    {
        if (defaultValue is null)
        {
            return null;
        }

        try
        {
            var payload = new Dictionary<string, object?> { [key] = defaultValue };
            return CallerValues.ToReportedText(payload);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogDebug(exception, "Failed to encode usage default value for {Key}", key);
            return null;
        }
    }

    private async Task<string> GetCdnRulesUrlAsync(CancellationToken cancellationToken)
    {
        using var request = CreateApiRequest(HttpMethod.Get, RulesPath);
        var metadata = await SendRulesRequestAsync<MetadataEnvelope>(request, "API metadata", cancellationToken).ConfigureAwait(false);

        if (metadata?.Data?.Cdn is null || metadata.Data.Path is null)
        {
            throw new InvalidRulesException("API response missing cdn or path fields");
        }

        if (!metadata.Data.Cdn.StartsWith("https://", StringComparison.Ordinal))
        {
            throw new InvalidRulesException("CDN URL must use HTTPS");
        }

        return metadata.Data.Cdn + metadata.Data.Path;
    }

    /// <summary>Sends one request for the rules and reads the answer, all within <see cref="RulesTimeout"/>.</summary>
    private async Task<T?> SendRulesRequestAsync<T>(HttpRequestMessage request, string name, CancellationToken cancellationToken)
    {
        // A token for this request, for the same reasons as in SendUsageReportAsync.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RulesTimeout);

        try
        {
            using var response = await httpClient.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new FetchRulesException($"{name} request failed with status {(int)response.StatusCode}")
                {
                    StatusCode = response.StatusCode,
                };
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            return await JsonSerializer.DeserializeAsync(stream, Serialization.JsonOptions.TypeInfo<T>(), timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"{name} request took longer than {RulesTimeout.TotalSeconds} seconds", exception);
        }
    }

    // These are set per request, not as default headers, because the same HttpClient downloads the
    // rules file from the CDN. It has no use for them, and a browser would ask it first if it may send
    // them (a CORS preflight), which it refuses.
    private HttpRequestMessage CreateApiRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-ZEN-API-KEY", environmentToken);
        request.Headers.Add("X-ZEN-CLIENT-AGENT", clientAgent);
        return request;
    }

    // Request paths are relative to the base address, so it needs a trailing slash to keep a path
    // on the endpoint, such as a proxy prefix. A query or fragment means nothing on a base address.
    private static Uri BaseAddressFor(string apiEndpoint)
        => new(new Uri(apiEndpoint, UriKind.Absolute).GetLeftPart(UriPartial.Path).TrimEnd('/') + "/");

    private static bool IsRejection(HttpStatusCode? status)
        => status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound;

    private static bool ShouldSendContext(Context context)
        => !(context.Type == "anonymous"
            && context.Name is null
            && context.Identifier is null
            && context.GetAttributes().Count == 0);
}