using Microsoft.Extensions.Logging;

namespace Zenmanage.Api;

/// <summary>
/// Keeps track of the usage reports being sent in the background, so no evaluation waits for one
/// and they can still be waited for when the client is disposed or the process exits.
/// </summary>
internal sealed class UsageReportQueue
{
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(5);

    private readonly object gate = new();
    private readonly CancellationTokenSource abandoned = new();
    private readonly ILogger logger;
    private TaskCompletionSource drained = new();
    private int unsent;
    private bool closed;

    public UsageReportQueue(ILogger logger) => this.logger = logger;

    /// <summary>
    /// The most reports waiting or being sent. One more is dropped, so a stalled API can't use up
    /// the application's memory.
    /// </summary>
    internal int Capacity { get; set; } = 10_000;

    /// <summary>
    /// Starts <paramref name="send"/> and returns without waiting for it. It runs on the calling
    /// thread up to its first await.
    /// </summary>
    public void Add(string key, Func<CancellationToken, Task> send)
    {
        lock (gate)
        {
            if (closed || unsent >= Capacity)
            {
                logger.LogDebug("Dropped the usage report for {Key}", key);
                return;
            }

            if (unsent++ == 0)
            {
                drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                // Only subscribed while there is something to send, so an idle client isn't kept alive.
                AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            }
        }

        _ = SendAsync(key, send);
    }

    /// <summary>
    /// Takes no more reports and waits up to <paramref name="timeout"/> for those already queued.
    /// Any still unsent after that are abandoned.
    /// </summary>
    public void Close(TimeSpan timeout)
    {
        lock (gate)
        {
            closed = true;
        }

        if (!Wait(timeout))
        {
            logger.LogWarning("Gave up on unsent usage reports after {Seconds} seconds", timeout.TotalSeconds);
            abandoned.Cancel();
        }
    }

    private bool Wait(TimeSpan timeout)
    {
        Task sent;
        lock (gate)
        {
            if (unsent == 0)
            {
                return true;
            }

            sent = drained.Task;
        }

        return sent.Wait(timeout);
    }

    private async Task SendAsync(string key, Func<CancellationToken, Task> send)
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
                if (--unsent == 0)
                {
                    AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
                    drained.SetResult();
                }
            }
        }
    }

    // A program that exits without disposing the client would otherwise lose its last reports.
    private void OnProcessExit(object? sender, EventArgs e) => Wait(ExitTimeout);
}
