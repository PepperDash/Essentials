using System;
using System.Collections.Generic;
using System.IO;
using FluentAssertions;
using PepperDash.Essentials.Core.Mock;
using Xunit;

namespace PepperDash.Essentials.Core.Tests.Mock;

/// <summary>
/// The lease manager against a real file in a temp folder, with a clock the tests move by hand.
/// </summary>
public sealed class MockLeaseManagerTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "pd-mock-lease-" + Guid.NewGuid().ToString("N"));
    private DateTime _now = new DateTime(2026, 12, 8, 15, 0, 0, DateTimeKind.Utc);

    private string FilePath => Path.Combine(_folder, MockLeaseManager.FileName);

    private MockLeaseManager CreateManager() => new MockLeaseManager(FilePath, utcNow: () => _now);

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void Enable_MocksTheDevice_AndSavesTheLease()
    {
        using var manager = CreateManager();

        var lease = manager.Enable("display-1", TimeSpan.FromHours(2), "console", "bench");

        manager.IsMocked("display-1").Should().BeTrue();
        manager.IsMocked("Display-1").Should().BeTrue();
        manager.IsAnyActive.Should().BeTrue();
        lease.ExpiresAtUtc.Should().Be(_now.AddHours(2));
        File.ReadAllText(FilePath).Should().Contain("display-1").And.Contain("bench");
    }

    [Fact]
    public void Lease_SurvivesARestart_WhileStillValid()
    {
        using (var first = CreateManager())
            first.Enable("display-1", null, "console");

        _now = _now.AddHours(3);
        using var second = CreateManager();
        var started = new List<MockLeaseEventArgs>();
        second.LeaseStarted += (_, e) => started.Add(e);

        second.Load();

        second.IsMocked("display-1").Should().BeTrue();
        started.Should().ContainSingle().Which.Restored.Should().BeTrue();
    }

    [Fact]
    public void Load_DropsExpiredLeases_AndRewritesTheFile()
    {
        using (var first = CreateManager())
        {
            first.Enable("display-1", TimeSpan.FromHours(1), "console");
            first.Enable("display-2", TimeSpan.FromHours(8), "console");
        }

        _now = _now.AddHours(2);
        using var second = CreateManager();
        var result = second.Load();

        second.IsMocked("display-1").Should().BeFalse();
        second.IsMocked("display-2").Should().BeTrue();
        result.Dropped.Should().ContainSingle().Which.Key.Should().Be("display-1");
        File.ReadAllText(FilePath).Should().NotContain("display-1");
    }

    [Fact]
    public void Load_WithAnUnreadableFile_MocksNothing_AndReportsIt()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(FilePath, "{ \"display-1\": { broken");
        using var manager = CreateManager();
        var errors = new List<string>();
        manager.FileError += (_, e) => errors.Add(e.Message);

        var result = manager.Load();

        result.Error.Should().NotBeNull();
        manager.IsAnyActive.Should().BeFalse();
        manager.IsMocked("display-1").Should().BeFalse();
        errors.Should().ContainSingle();
        File.ReadAllText(FilePath).Should().Contain("broken", "the bad file is left alone to be looked at");
    }

    [Fact]
    public void Load_WithNoFile_MocksNothing()
    {
        using var manager = CreateManager();

        var result = manager.Load();

        result.Error.Should().BeNull();
        manager.IsAnyActive.Should().BeFalse();
    }

    [Fact]
    public void CheckExpiry_EndsTheLease_AtItsExpiry()
    {
        using var manager = CreateManager();
        manager.Enable("display-1", TimeSpan.FromHours(1), "console");
        var ended = new List<MockLeaseEventArgs>();
        manager.LeaseEnded += (_, e) => ended.Add(e);

        _now = _now.AddMinutes(59);
        manager.CheckExpiry().Should().Be(0);

        _now = _now.AddMinutes(1);
        manager.CheckExpiry().Should().Be(1);

        manager.IsMocked("display-1").Should().BeFalse();
        manager.IsAnyActive.Should().BeFalse();
        ended.Should().ContainSingle().Which.EndReason.Should().Be(MockLeaseEndReason.Expired);
        File.ReadAllText(FilePath).Should().NotContain("display-1");
    }

    [Fact]
    public void IsMocked_IsFalse_OnceExpired_EvenBeforeTheTimerRuns()
    {
        using var manager = CreateManager();
        manager.Enable("display-1", TimeSpan.FromHours(1), "console");

        _now = _now.AddHours(1);

        manager.IsMocked("display-1").Should().BeFalse();
    }

    [Fact]
    public void CheckExpiry_EndsTheLease_WhenTheClockGoesBackwards()
    {
        using var manager = CreateManager();
        manager.Enable("display-1", TimeSpan.FromHours(8), "console");
        var ended = new List<MockLeaseEventArgs>();
        manager.LeaseEnded += (_, e) => ended.Add(e);

        _now = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        manager.CheckExpiry();

        manager.IsMocked("display-1").Should().BeFalse();
        ended.Should().ContainSingle().Which.EndReason.Should().Be(MockLeaseEndReason.ClockWentBackwards);
    }

    [Fact]
    public void Extend_MovesTheExpiry_WithinTheCeiling()
    {
        using var manager = CreateManager();
        manager.Enable("display-1", TimeSpan.FromHours(8), "console");

        manager.Extend("display-1", TimeSpan.FromHours(4), "console")!.ExpiresAtUtc.Should().Be(_now.AddHours(12));
        manager.Extend("display-1", TimeSpan.FromDays(10), "console")!.ExpiresAtUtc.Should().Be(_now.AddHours(72));
    }

    [Fact]
    public void Extend_DoesNothing_ForADeviceThatIsNotMocked()
    {
        using var manager = CreateManager();

        manager.Extend("display-1", TimeSpan.FromHours(4), "console").Should().BeNull();
    }

    [Fact]
    public void Disable_And_ClearAll_EndLeases_WithTheirReason()
    {
        using var manager = CreateManager();
        manager.Enable("display-1", null, "console");
        manager.Enable("display-2", null, "console");
        manager.Enable("display-3", null, "console");
        var ended = new List<MockLeaseEventArgs>();
        manager.LeaseEnded += (_, e) => ended.Add(e);

        manager.Disable("display-1", "console").Should().BeTrue();
        manager.Disable("display-1", "console").Should().BeFalse();
        manager.ClearAll("console").Should().Be(2);

        manager.Snapshot().Should().BeEmpty();
        ended.Should().HaveCount(3);
        ended[0].EndReason.Should().Be(MockLeaseEndReason.TurnedOff);
        ended[1].EndReason.Should().Be(MockLeaseEndReason.ClearedAll);
    }

    [Fact]
    public void Events_NameWhereEachChangeCameFrom_NotWhereTheLeaseDid()
    {
        using var manager = CreateManager();
        var changes = new List<string>();
        manager.LeaseStarted += (_, e) => changes.Add($"started {e.DeviceKey} {e.Source}");
        manager.LeaseExtended += (_, e) => changes.Add($"extended {e.DeviceKey} {e.Source}");
        manager.LeaseEnded += (_, e) => changes.Add($"ended {e.DeviceKey} {e.Source ?? "(itself)"}");

        manager.Enable("display-1", null, "webapi");
        manager.Extend("display-1", TimeSpan.FromHours(1), "console");
        manager.TryGetLease("display-1", out var lease);
        manager.Disable("display-1", "console");
        manager.Enable("display-2", null, "webapi");
        manager.ClearAll("console");
        manager.Enable("display-3", TimeSpan.FromHours(1), "webapi");
        _now = _now.AddHours(1);
        manager.CheckExpiry();

        lease!.Source.Should().Be("webapi", "the lease keeps the source that turned it on");
        changes.Should().Equal(
            "started display-1 webapi", "extended display-1 console", "ended display-1 console",
            "started display-2 webapi", "ended display-2 console",
            "started display-3 webapi", "ended display-3 (itself)");
    }

    [Fact]
    public void ClearAll_ReplacesAnUnreadableFile()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(FilePath, "garbage");
        using var manager = CreateManager();
        manager.Load();

        manager.ClearAll("console");

        File.ReadAllText(FilePath).Trim().Should().Be("{}");
    }

    [Fact]
    public void CheckExpiry_AThrowingHandler_DoesNotEscape_AndTheOthersStillRun()
    {
        using var manager = CreateManager();
        manager.Enable("display-1", TimeSpan.FromHours(1), "console");
        var errors = new List<MockLeaseHandlerErrorEventArgs>();
        var laterHandlerRan = false;
        manager.LeaseEnded += (_, _) => throw new InvalidOperationException("cleanup failed");
        manager.LeaseEnded += (_, _) => laterHandlerRan = true;
        manager.HandlerError += (_, e) => errors.Add(e);

        _now = _now.AddHours(1);
        var act = () => manager.CheckExpiry();

        act.Should().NotThrow();
        laterHandlerRan.Should().BeTrue();
        manager.IsMocked("display-1").Should().BeFalse("the lease still ends when a handler fails");
        File.ReadAllText(FilePath).Should().NotContain("display-1");
        errors.Should().ContainSingle();
        errors[0].EventName.Should().Be(nameof(MockLeaseManager.LeaseEnded));
        errors[0].DeviceKey.Should().Be("display-1");
        errors[0].Exception.Should().BeOfType<InvalidOperationException>();
    }

    [Fact]
    public void Load_AThrowingStartedHandler_DoesNotStopStartup()
    {
        using (var first = CreateManager())
        {
            first.Enable("display-1", null, "console");
            first.Enable("display-2", null, "console");
        }

        using var second = CreateManager();
        var started = new List<string>();
        second.LeaseStarted += (_, e) =>
        {
            if (e.DeviceKey == "display-1")
                throw new InvalidOperationException("boom");
            started.Add(e.DeviceKey);
        };
        var errors = 0;
        second.HandlerError += (_, _) => errors++;

        var act = () => second.Load();

        act.Should().NotThrow();
        started.Should().Equal("display-2");
        errors.Should().Be(1);
        second.IsMocked("display-1").Should().BeTrue();
    }

    [Fact]
    public void AThrowingErrorReporter_IsSwallowed_Too()
    {
        using var manager = CreateManager();
        manager.Enable("display-1", null, "console");
        manager.LeaseEnded += (_, _) => throw new InvalidOperationException("cleanup failed");
        manager.HandlerError += (_, _) => throw new InvalidOperationException("logging failed");

        var act = () => manager.Disable("display-1", "console");

        act.Should().NotThrow();
        manager.IsMocked("display-1").Should().BeFalse();
    }

    [Fact]
    public void Snapshot_ReturnsCopies_ThatCannotChangeTheManager()
    {
        using var manager = CreateManager();
        manager.Enable("display-1", TimeSpan.FromHours(1), "console");

        manager.Snapshot()["display-1"].ExpiresAtUtc = _now.AddYears(1);
        manager.TryGetLease("display-1", out var lease).Should().BeTrue();

        lease!.ExpiresAtUtc.Should().Be(_now.AddHours(1));
    }
}
