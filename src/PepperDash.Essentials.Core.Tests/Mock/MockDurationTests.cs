using System;
using FluentAssertions;
using PepperDash.Essentials.Core.Mock;
using Xunit;

namespace PepperDash.Essentials.Core.Tests.Mock;

public class MockDurationTests
{
    [Theory]
    [InlineData("30m", 0, 30)]
    [InlineData("4h", 4, 0)]
    [InlineData("4H", 4, 0)]
    [InlineData("1d", 24, 0)]
    [InlineData("1h30m", 1, 30)]
    [InlineData("1d12h", 36, 0)]
    [InlineData("90m", 1, 30)]
    [InlineData(" 8h ", 8, 0)]
    [InlineData("100h", 100, 0)]
    public void TryParse_ReadsDaysHoursAndMinutes(string text, int hours, int minutes)
    {
        MockDuration.TryParse(text, out var duration).Should().BeTrue();
        duration.Should().Be(new TimeSpan(hours, minutes, 0));
    }

    [Theory]
    [InlineData("4")]          // no unit: hours to one person, minutes to another
    [InlineData("")]
    [InlineData(null)]
    [InlineData("0h")]
    [InlineData("h")]
    [InlineData("-4h")]
    [InlineData("4.5h")]
    [InlineData("30m4h")]      // units out of order
    [InlineData("4 h")]
    [InlineData("forever")]
    [InlineData("99999999d")]
    public void TryParse_RejectsAnythingElse(string? text)
    {
        MockDuration.TryParse(text!, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData(0, 0, 0, 30, "<1m")]
    [InlineData(0, 0, 45, 0, "45m")]
    [InlineData(0, 3, 59, 59, "3h 59m")]
    [InlineData(2, 4, 0, 0, "2d 4h")]
    [InlineData(0, 0, 0, 0, "0m")]
    public void Format_WritesForPeople(int days, int hours, int minutes, int seconds, string expected)
    {
        MockDuration.Format(new TimeSpan(days, hours, minutes, seconds)).Should().Be(expected);
    }
}
