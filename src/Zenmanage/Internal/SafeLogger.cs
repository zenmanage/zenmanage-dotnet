using Microsoft.Extensions.Logging;

namespace Zenmanage.Internal;

/// <summary>The application's logger, without the exceptions it may throw: logging must never fail an evaluation or a load.</summary>
internal sealed class SafeLogger : ILogger
{
    private readonly ILogger logger;

    private SafeLogger(ILogger logger) => this.logger = logger;

    public static ILogger Wrap(ILogger logger) => logger as SafeLogger ?? new SafeLogger(logger);

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
    {
        try
        {
            return logger.BeginScope(state);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public bool IsEnabled(LogLevel logLevel)
    {
        try
        {
            return logger.IsEnabled(logLevel);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        try
        {
            logger.Log(logLevel, eventId, state, exception, formatter);
        }
        catch (Exception)
        {
            // Nowhere left to report it.
        }
    }
}
