using FluentAssertions;
using Serilog.Events;
using Xunit;

namespace PepperDash.Core.Tests.Logging;

/// <summary>
/// <see cref="Debug.ConsoleMinimumLogLevel"/> reads back the console level <see cref="Debug.SetDebugLevel(LogEventLevel, int)"/> set.
/// </summary>
public class DebugConsoleLevelTests
{
    [Theory]
    [InlineData(LogEventLevel.Warning)]
    [InlineData(LogEventLevel.Debug)]
    [InlineData(LogEventLevel.Information)]
    public void ConsoleMinimumLogLevel_ReadsTheLevelSet(LogEventLevel level)
    {
        var before = Debug.ConsoleMinimumLogLevel;
        try
        {
            Debug.SetDebugLevel(level);

            Debug.ConsoleMinimumLogLevel.Should().Be(level);
        }
        finally
        {
            Debug.SetDebugLevel(before);
        }
    }
}
