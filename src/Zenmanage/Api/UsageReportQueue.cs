using System.Collections.Concurrent;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace Zenmanage.Api;

/// <summary>
/// Keeps track of the usage reports being sent in the background, so no evaluation waits for one
/// and they can still be waited for when the client is disposed or the process exits.
/// </summary>
internal sealed class UsageReportQueue
{
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(5);

    // The queues with something left to send, each as the task that ends once it is sent. It holds
    // no queue, so a client with nothing to send isn't kept alive.
    private static readonly ConcurrentDictionary<Task, byte> Unfinished = new();

    private readonly object gate = new();
    private readonly CancellationTokenSource abandoned = new();
    private readonly ILogger logger;
    private TaskCompletionSource drained = new();
    private readonly HashSet<Task> unsent = new();
    private bool closed;

    // One handler for every client: with one each, they would wait one after another.
    static UsageReportQueue()
    {
        // A browser can't block its only thread.
        if (!OperatingSystem.IsBrowser())
        {
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        }
    }

    public UsageReportQueue(ILogger logger) => this.logger = logger;

    /// <summary>
    /// The most reports waiting or being sent. One more is dropped, so a stalled API can't use up
    /// the application's memory.
    /// </summary>
    internal int Capacity { get; set; } = 10_000;

    /// <summary>
    /// Waits for the reports of every client, 5 seconds in all. A program that exits without
    /// disposing its clients would otherwise lose its last reports.
    /// </summary>
    [UnsupportedOSPlatform("browser")]
    internal static void WaitAtExit() => Task.WaitAll(Unfinished.Keys.ToArray(), ExitTimeout);

    [UnsupportedOSPlatform("browser")]
    private static void OnProcessExit(object? sender, EventArgs arguments) => WaitAtExit();

    /// <summary>
    /// Starts <paramref name="send"/> and returns without waiting for it. It runs on the calling
    /// thread up to its first await.
    /// </summary>
    public void Add(string key, Func<CancellationToken, Task> send)
    {
        var report = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            if (closed || unsent.Count >= Capacity)
            {
                logger.LogDebug("Dropped the usage report for {Key}", key);
                return;
            }

            if (unsent.Count == 0)
            {
                drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Unfinished.TryAdd(drained.Task, 0);
            }

            unsent.Add(report.Task);
        }

        _ = SendAsync(key, send, report);
    }

    /// <summary>
    /// Takes no more reports and waits up to <paramref name="timeout"/> for those already queued.
    /// Any still unsent after that are abandoned.
    /// </summary>
    [UnsupportedOSPlatform("browser")]
    public void Close(TimeSpan timeout)
    {
        if (!StopTaking().Wait(timeout))
        {
            Abandon(timeout);
        }
    }

    /// <summary>Like <see cref="Close"/>, without blocking the thread.</summary>
    public async Task CloseAsync(TimeSpan timeout)
    {
        try
        {
            await StopTaking().WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Abandon(timeout);
        }
    }

    /// <summary>Waits up to <paramref name="timeout"/> for the reports queued now, not for later ones, and goes on taking new ones.</summary>
    public async Task FlushAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        Task sent;
        lock (gate)
        {
            sent = Task.WhenAll(unsent);
        }

        try
        {
            await sent.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogDebug("Usage reports are still being sent after {Seconds} seconds", timeout.TotalSeconds);
        }
    }

    /// <summary>Takes no more reports. The task ends once those already queued are sent.</summary>
    private Task StopTaking()
    {
        lock (gate)
        {
            closed = true;
            return unsent.Count == 0 ? Task.CompletedTask : drained.Task;
        }
    }

    private void Abandon(TimeSpan timeout)
    {
        logger.LogWarning("Gave up on unsent usage reports after {Seconds} seconds", timeout.TotalSeconds);
        abandoned.Cancel();
    }

    private async Task SendAsync(string key, Func<CancellationToken, Task> send, TaskCompletionSource report)
    {
        try
        {
            await send(abandoned.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // A report must never fail the evaluation that caused it.
            logger.LogDebug(exception, "Failed to report flag usage for {Key}", key);
        }
        finally
        {
            lock (gate)
            {
                unsent.Remove(report.Task);
                if (unsent.Count == 0)
                {
                    Unfinished.TryRemove(drained.Task, out _);
                    drained.SetResult();
                }
            }

            report.SetResult();
        }
    }
}
