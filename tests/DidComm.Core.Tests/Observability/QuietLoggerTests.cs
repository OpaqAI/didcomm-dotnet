using AwesomeAssertions;
using DidComm.Diagnostics;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DidComm.Tests.Observability;

/// <summary>The facade's logger (#132): passes every line on, and nothing a logging provider throws.</summary>
public sealed class QuietLoggerTests
{
    [Fact]
    public void A_line_is_passed_on_as_it_is()
    {
        var host = new HostLogger();
        var error = new InvalidOperationException("why");

        new QuietLogger(host).Log(LogLevel.Warning, new EventId(4), error, "Send failed with {ErrorType}.", "IOException");

        host.Lines.Should().ContainSingle().Which.Should().Be((LogLevel.Warning, 4, "Send failed with IOException.", (Exception?)error));
    }

    [Theory]
    [InlineData(LogLevel.Debug, false)]
    [InlineData(LogLevel.Warning, true)]
    public void The_hosts_levels_apply(LogLevel level, bool enabled) =>
        new QuietLogger(new HostLogger()).IsEnabled(level).Should().Be(enabled);

    [Fact]
    public void What_a_provider_throws_is_lost_with_its_line()
    {
        var logger = new QuietLogger(new HostLogger { Fails = true });
        var enabled = true;

        var asking = Record.Exception(() => enabled = logger.IsEnabled(LogLevel.Error));
        var logging = Record.Exception(() => logger.LogError("a line"));

        asking.Should().BeNull();
        enabled.Should().BeFalse();
        logging.Should().BeNull();
    }

    private sealed class HostLogger : ILogger
    {
        public bool Fails { get; init; }

        public List<(LogLevel Level, int Id, string Text, Exception? Error)> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => Fails ? throw new IOException("the log disk is full") : logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (Fails)
                throw new IOException("the log disk is full");
            Lines.Add((logLevel, eventId.Id, formatter(state, exception), exception));
        }
    }
}
