using System.Collections.Concurrent;
using FluentAssertions;
using PepperDash.Core.PasswordManagement;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;
using Debug = PepperDash.Core.Debug;

namespace PepperDash.Essentials.Tests.Logging;

/// <summary>
/// The static Debug.LogXxx(Exception, string, params object[]) overloads (#1580): each one must write
/// an entry with the caller's message, arguments and exception. They passed a null message template,
/// and Serilog drops those events.
/// </summary>
// Serialized with the other tests that replace the global logger to read what it logs.
[Collection(GlobalRoutingStateCollection.Name)]
public sealed class StaticExceptionOverloadTests : IDisposable
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();

        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private readonly CaptureSink _sink = new();
    private readonly Exception _exception = new InvalidOperationException("boom");

    public StaticExceptionOverloadTests()
    {
        Debug.UpdateLoggerConfiguration(new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(_sink));
    }

    // Not Debug.ResetLoggerConfiguration, for the reason given in LogExceptionTests.
    public void Dispose() => Debug.UpdateLoggerConfiguration(new LoggerConfiguration().MinimumLevel.Verbose());

    private static void Log(LogEventLevel level, Exception ex, string message, params object[] args)
    {
        switch (level)
        {
            case LogEventLevel.Verbose: Debug.LogVerbose(ex, message, args); break;
            case LogEventLevel.Debug: Debug.LogDebug(ex, message, args); break;
            case LogEventLevel.Information: Debug.LogInformation(ex, message, args); break;
            case LogEventLevel.Warning: Debug.LogWarning(ex, message, args); break;
            case LogEventLevel.Error: Debug.LogError(ex, message, args); break;
            case LogEventLevel.Fatal: Debug.LogFatal(ex, message, args); break;
        }
    }

    [Theory]
    [InlineData(LogEventLevel.Verbose)]
    [InlineData(LogEventLevel.Debug)]
    [InlineData(LogEventLevel.Information)]
    [InlineData(LogEventLevel.Warning)]
    [InlineData(LogEventLevel.Error)]
    [InlineData(LogEventLevel.Fatal)]
    public void WritesTheMessageTheArgumentsAndTheException(LogEventLevel level)
    {
        Log(level, _exception, "Error creating {deviceKey}: {message}", "dev1", "bad config");

        // Other tests' background work may be logging at the same time.
        var entry = _sink.Events.Should().ContainSingle(e => e.Exception == _exception).Subject;
        entry.Level.Should().Be(level);
        entry.MessageTemplate.Text.Should().Be("Error creating {deviceKey}: {message}");
        entry.RenderMessage().Should().Be("Error creating \"dev1\": \"bad config\"");
    }

    // This entry was dropped before, so the password in it never reached the log.
    [Fact]
    public void AFailedPasswordUpdateIsLoggedWithoutThePassword()
    {
        var manager = new PasswordManager();
        manager.BoolChange += (_, _) => throw _exception;

        manager.UpdatePassword(7, "s3cret");

        var entry = _sink.Events.Should().ContainSingle(e => e.Exception == _exception).Subject;
        entry.Level.Should().Be(LogEventLevel.Error);
        entry.RenderMessage().Should().Contain("key 7").And.NotContain("s3cret");
    }
}
