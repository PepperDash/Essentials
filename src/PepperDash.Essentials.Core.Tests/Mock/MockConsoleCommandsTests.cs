using System;
using System.Collections.Generic;
using System.IO;
using FluentAssertions;
using PepperDash.Core.Abstractions;
using PepperDash.Essentials.Core.Mock;
using Xunit;

namespace PepperDash.Essentials.Core.Tests.Mock;

/// <summary>
/// The mock console commands from #1619, against a real lease manager and a clock moved by hand.
/// </summary>
public sealed class MockConsoleCommandsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "pd-mock-cmd-" + Guid.NewGuid().ToString("N"));
    private readonly HashSet<string> _devices = new(StringComparer.OrdinalIgnoreCase) { "display-1", "Codec-1" };
    private readonly MockLeaseManager _leases;
    private readonly MockConsoleCommands _commands;
    private DateTime _now = new DateTime(2026, 12, 21, 15, 0, 0, DateTimeKind.Utc);

    public MockConsoleCommandsTests()
    {
        _leases = new MockLeaseManager(Path.Combine(_folder, MockLeaseManager.FileName), utcNow: () => _now);
        _commands = new MockConsoleCommands(_leases, ResolveKey, () => _now);
    }

    // Like DeviceManager: case ignored, the device's own spelling returned.
    private string? ResolveKey(string key)
    {
        foreach (var device in _devices)
            if (device.Equals(key, StringComparison.OrdinalIgnoreCase))
                return device;
        return null;
    }

    public void Dispose()
    {
        _leases.Dispose();
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    // ---- mockon ----

    [Fact]
    public void MockOn_WithoutDuration_UsesTheDefault()
    {
        var answer = _commands.MockOn("display-1");

        answer.Should().Be("display-1: mock mode on until 2026-12-21 23:00 UTC (8h from now).");
        _leases.IsMocked("display-1").Should().BeTrue();
        _leases.TryGetLease("display-1", out var lease).Should().BeTrue();
        lease!.Source.Should().Be(MockSource.Console);
    }

    [Fact]
    public void MockOn_WithDurationAndNote()
    {
        var answer = _commands.MockOn("display-1 4h no projector on site");

        answer.Should().StartWith("display-1: mock mode on until 2026-12-21 19:00 UTC");
        _leases.TryGetLease("display-1", out var lease);
        lease!.Note.Should().Be("no projector on site");
    }

    [Fact]
    public void MockOn_OverTheCeiling_IsCutDown_AndSaysSo()
    {
        var answer = _commands.MockOn("display-1 100h");

        answer.Should().Contain("2026-12-24 15:00 UTC").And.Contain("4d 4h was cut down to the 72 h ceiling");
        _leases.TryGetLease("display-1", out var lease);
        lease!.ExpiresAtUtc.Should().Be(_now.AddHours(72));
    }

    [Fact]
    public void MockOn_SavesTheDevicesOwnKey_NotTheTypedCase()
    {
        _commands.MockOn("codec-1 1h").Should().StartWith("Codec-1: mock mode on");

        _leases.Snapshot().Keys.Should().Equal("Codec-1");
    }

    [Fact]
    public void MockOn_UnknownDevice_IsRefused()
    {
        _commands.MockOn("dispaly-1 4h").Should().Contain("No device with key 'dispaly-1'");

        _leases.IsAnyActive.Should().BeFalse();
    }

    [Fact]
    public void MockOn_BadDuration_IsRefused()
    {
        _commands.MockOn("display-1 4").Should().Contain("'4' isn't a duration");

        _leases.IsAnyActive.Should().BeFalse();
    }

    [Fact]
    public void MockOn_OnAMockedDevice_StartsANewLease()
    {
        _commands.MockOn("display-1 1h");
        _now = _now.AddMinutes(30);

        var answer = _commands.MockOn("display-1 2h");

        answer.Should().Contain("replaces its previous lease");
        _leases.TryGetLease("display-1", out var lease);
        lease!.EnabledAtUtc.Should().Be(_now);
        lease.ExpiresAtUtc.Should().Be(_now.AddHours(2));
    }

    [Theory]
    [InlineData("")]
    [InlineData("?")]
    [InlineData("help")]
    public void MockOn_WithNoArguments_ShowsUsage(string args)
    {
        _commands.MockOn(args).Should().StartWith("Usage: mockon <deviceKey> [duration] [note]")
            .And.Contain("8 h").And.Contain("72 h");
    }

    // ---- mockoff ----

    [Fact]
    public void MockOff_EndsTheLease()
    {
        _commands.MockOn("display-1");

        _commands.MockOff("DISPLAY-1").Should().Be("display-1: mock mode off.");

        _leases.IsMocked("display-1").Should().BeFalse();
    }

    [Fact]
    public void MockOff_DeviceNotMocked_SaysSo()
    {
        _commands.MockOff("display-1").Should().Be("display-1 isn't in mock mode.");
    }

    [Fact]
    public void MockOff_WorksForALeaseWhoseDeviceIsGone()
    {
        _commands.MockOn("display-1");
        _devices.Remove("display-1");

        _commands.MockOff("display-1").Should().Be("display-1: mock mode off.");
    }

    // ---- mockextend ----

    [Fact]
    public void MockExtend_AddsToTheCurrentExpiry()
    {
        _commands.MockOn("display-1 4h");

        _commands.MockExtend("display-1 2h").Should().Be("display-1: mock mode extended until 2026-12-21 21:00 UTC (6h from now).");
    }

    [Fact]
    public void MockExtend_PastTheCeiling_SaysHowMuchWasAdded()
    {
        _commands.MockOn("display-1 70h");

        var answer = _commands.MockExtend("display-1 8h");

        answer.Should().Contain("until 2026-12-24 15:00 UTC")
            .And.Contain("Only 2h was added")
            .And.Contain("72 h after mockon");
    }

    [Fact]
    public void MockExtend_AtTheCeiling_SaysNothingWasAdded()
    {
        _commands.MockOn("display-1 72h");

        var extended = 0;
        _leases.LeaseExtended += (_, _) => extended++;

        _commands.MockExtend("display-1 4h").Should()
            .Be("display-1: nothing added. Mock mode already ends at its ceiling, 2026-12-24 15:00 UTC, 72 h after mockon. Use mockon to start a new lease.");
        extended.Should().Be(0, "nothing changed, so nothing is logged as an extension");
    }

    [Fact]
    public void MockExtend_DeviceNotMocked_SaysSo()
    {
        _commands.MockExtend("display-1 4h").Should().Contain("isn't in mock mode");
    }

    [Fact]
    public void MockExtend_ExpiredLease_IsNotRevived()
    {
        _commands.MockOn("display-1 1h");
        _now = _now.AddHours(2);

        _commands.MockExtend("display-1 4h").Should().Contain("isn't in mock mode");
        _leases.IsMocked("display-1").Should().BeFalse();
    }

    [Theory]
    [InlineData("display-1")]
    [InlineData("display-1 soon")]
    public void MockExtend_NeedsAValidDuration(string args)
    {
        _commands.MockOn("display-1 4h");

        _commands.MockExtend(args).Should().Match(a => a.StartsWith("Usage:") || a.Contains("isn't a duration"));
    }

    // ---- mocklist ----

    [Fact]
    public void MockList_Empty()
    {
        _commands.MockList("").Should().Be("No devices are in mock mode (default 8 h, ceiling 72 h).");
    }

    [Fact]
    public void MockList_ShowsEachDeviceAndItsTimeLeft_SoonestFirst()
    {
        _commands.MockOn("display-1 4h bench test");
        _commands.MockOn("codec-1 30m");
        _now = _now.AddMinutes(10);

        var lines = _commands.MockList("").Split(Environment.NewLine);

        lines[0].Should().Be("2 devices in mock mode (default 8 h, ceiling 72 h):");
        lines[1].Should().Contain("Device").And.Contain("Expires").And.Contain("Left");
        // Columns line up: each value starts where its header does.
        lines[2].IndexOf("2026").Should().Be(lines[1].IndexOf("Expires"));
        lines[3].IndexOf("3h 50m").Should().Be(lines[1].IndexOf("Left"));
        lines[2].Should().Contain("Codec-1").And.Contain("2026-12-21 15:30 UTC").And.Contain("20m");
        lines[3].Should().Contain("display-1").And.Contain("3h 50m").And.Contain("console").And.EndWith("bench test");
    }

    [Fact]
    public void TimeLeft_IsRoundedUpToTheMinute()
    {
        _commands.MockOn("display-1 2h");
        _now = _now.AddSeconds(5);

        _commands.MockList("").Should().Contain(" 2h ");
        _now = _now.AddHours(2).AddSeconds(-30);
        _commands.MockList("").Should().Contain(" 1m ");
    }

    [Fact]
    public void MockList_LeavesOutLeasesPastTheirExpiry()
    {
        _commands.MockOn("display-1 1h");
        _now = _now.AddHours(1);

        _commands.MockList("").Should().StartWith("No devices are in mock mode");
    }

    // ---- mockclearall ----

    [Fact]
    public void EveryChange_NamesTheConsoleAsItsSource_WhoeverTurnedMockModeOn()
    {
        var changes = new List<string>();
        _leases.LeaseExtended += (_, e) => changes.Add($"extended {e.DeviceKey} {e.Source}");
        _leases.LeaseEnded += (_, e) => changes.Add($"ended {e.DeviceKey} {e.Source}");
        _leases.Enable("display-1", null, MockSource.WebApi);
        _leases.Enable("Codec-1", null, MockSource.WebApi);

        _commands.MockExtend("display-1 1h");
        _commands.MockOff("display-1");
        _commands.MockClearAll("");

        changes.Should().Equal("extended display-1 console", "ended display-1 console", "ended Codec-1 console");
    }

    [Fact]
    public void MockClearAll_EndsEveryLease()
    {
        _commands.MockOn("display-1");
        _commands.MockOn("codec-1");

        _commands.MockClearAll("").Should().Be("Mock mode off for 2 devices.");
        _leases.IsAnyActive.Should().BeFalse();
        _commands.MockClearAll("").Should().Be("No devices were in mock mode.");
    }

    // ---- registration ----

    [Fact]
    public void Register_AddsAllFiveCommands_AtProgrammerLevel_AnsweringOnTheConsole()
    {
        var console = new RecordingConsole();

        _commands.Register(console);

        console.Commands.Keys.Should().BeEquivalentTo("mockon", "mockoff", "mockextend", "mocklist", "mockclearall");
        console.Levels.Should().AllSatisfy(l => l.Should().Be(ConsoleAccessLevel.AccessProgrammer));

        console.Commands["mockon"]("display-1 2h");
        console.Responses.Should().ContainSingle().Which.Should().StartWith("display-1: mock mode on");
    }

    [Fact]
    public void Register_HelpText_FitsCrestronsLimit()
    {
        var console = new RecordingConsole();

        _commands.Register(console);

        // Crestron rejects help text over 79 bytes, so Essentials cuts it short; keep it whole.
        console.HelpTexts.Should().HaveCount(5)
            .And.AllSatisfy(h => System.Text.Encoding.UTF8.GetByteCount(h).Should().BeLessThanOrEqualTo(79, h));
    }

    [Fact]
    public void Register_AFailingCommand_AnswersWithTheError_InsteadOfThrowing()
    {
        var throwing = new MockConsoleCommands(_leases, _ => throw new InvalidOperationException("lookup broke"), () => _now);
        var console = new RecordingConsole();
        throwing.Register(console);

        var act = () => console.Commands["mockon"]("display-1");

        act.Should().NotThrow();
        console.Responses.Should().ContainSingle().Which.Should().Be("Mock command failed: lookup broke");
    }

    private sealed class RecordingConsole : ICrestronConsole
    {
        public Dictionary<string, Action<string>> Commands { get; } = new();
        public List<ConsoleAccessLevel> Levels { get; } = new();
        public List<string> HelpTexts { get; } = new();
        public List<string> Responses { get; } = new();

        public void PrintLine(string message) { }
        public void Print(string message) { }
        public void ConsoleCommandResponse(string message) => Responses.Add(message);

        public void AddNewConsoleCommand(Action<string> callback, string command, string helpText, ConsoleAccessLevel accessLevel)
        {
            Commands[command] = callback;
            Levels.Add(accessLevel);
            HelpTexts.Add(helpText);
        }
    }
}
