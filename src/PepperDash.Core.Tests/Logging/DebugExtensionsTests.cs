using FluentAssertions;
using PepperDash.Core.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace PepperDash.Core.Tests.Logging;

/// <summary>
/// Tests for the <see cref="IKeyed"/> logging extensions that take an exception.
/// </summary>
public class DebugExtensionsTests
{
    private sealed class Keyed : IKeyed
    {
        public string Key => "dev1";
    }

    private sealed class ListSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = new();

        public void Emit(LogEvent logEvent)
        {
            lock (Events)
                Events.Add(logEvent);
        }
    }

    [Fact]
    public void ExceptionOverloads_KeepTheDeviceKeyAndTheCallersArguments()
    {
        var sink = new ListSink();
        var device = new Keyed();
        var ex = new InvalidOperationException("boom");

        Debug.UpdateLoggerConfiguration(
            new LoggerConfiguration()
                .MinimumLevel.Verbose()
                .Enrich.FromLogContext()
                .WriteTo.Sink(sink)
        );

        try
        {
            device.LogVerbose(ex, "test {Path}", "a.cplz");
            device.LogDebug(ex, "test {Path}", "a.cplz");
            device.LogInformation(ex, "test {Path}", "a.cplz");
            device.LogWarning(ex, "test {Path}", "a.cplz");
            device.LogError(ex, "test {Path}", "a.cplz");
            device.LogFatal(ex, "test {Path}", "a.cplz");
        }
        finally
        {
            // ResetLoggerConfiguration() cannot run: a LoggerConfiguration builds one logger only.
            Debug.UpdateLoggerConfiguration(new LoggerConfiguration().MinimumLevel.Fatal());
        }

        // Other tests may log while the sink is attached.
        var events = sink.Events.Where(e => e.MessageTemplate.Text == "test {Path}").ToList();

        events.Select(e => e.Level).Should().Equal(Enum.GetValues<LogEventLevel>());
        events
            .Should()
            .OnlyContain(e =>
                e.Exception == ex
                && e.Properties["Path"].ToString() == "\"a.cplz\""
                && e.Properties["Key"].ToString() == "\"dev1\""
            );
    }
}
