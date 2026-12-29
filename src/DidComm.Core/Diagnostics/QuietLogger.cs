using Microsoft.Extensions.Logging;

namespace DidComm.Diagnostics;

/// <summary>
/// A host's logger that cannot change what the library does: whatever a logging provider throws is
/// swallowed, and that line is lost. The Microsoft logger passes a provider's exception on (inside an
/// <see cref="AggregateException"/>), so a log call on a failure path would otherwise replace the failure.
/// For code that logs through <see cref="LoggerMessageAttribute"/> methods; the other packages guard
/// their own calls (<c>SafeLog</c>, <c>MediatorLog</c>), which Core cannot reference.
/// </summary>
/// <param name="inner">The host's logger.</param>
internal sealed class QuietLogger(ILogger inner) : ILogger
{
    /// <inheritdoc />
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        try
        {
            inner.Log(logLevel, eventId, state, exception, formatter);
        }
        catch
        {
            // Logging providers are host code.
        }
    }

    /// <inheritdoc />
    public bool IsEnabled(LogLevel logLevel)
    {
        try
        {
            return inner.IsEnabled(logLevel);
        }
        catch
        {
            return false;
        }
    }

    /// <inheritdoc />
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);
}
