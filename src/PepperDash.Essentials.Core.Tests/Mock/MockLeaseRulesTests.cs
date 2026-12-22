using System;
using FluentAssertions;
using PepperDash.Essentials.Core.Mock;
using Xunit;

namespace PepperDash.Essentials.Core.Tests.Mock;

/// <summary>
/// The lease rules from #1618: absolute expiry, the ceiling, the clock-backwards guard and reading
/// the lease file.
/// </summary>
public class MockLeaseRulesTests
{
    private static readonly DateTime Now = new DateTime(2026, 12, 8, 15, 0, 0, DateTimeKind.Utc);
    private static readonly MockLeaseOptions Options = new MockLeaseOptions();

    private static MockLease Lease(DateTime enabled, DateTime expires) =>
        new MockLease { EnabledAtUtc = enabled, ExpiresAtUtc = expires, Source = "console" };

    [Fact]
    public void CreateLease_WithoutDuration_UsesTheEightHourDefault()
    {
        var lease = MockLeaseRules.CreateLease(Now, null, Options, "console", "bench test");

        lease.EnabledAtUtc.Should().Be(Now);
        lease.ExpiresAtUtc.Should().Be(Now.AddHours(8));
        lease.Source.Should().Be("console");
        lease.Note.Should().Be("bench test");
    }

    [Fact]
    public void CreateLease_OverTheCeiling_IsCutDownToIt()
    {
        var lease = MockLeaseRules.CreateLease(Now, TimeSpan.FromDays(30), Options, "webapi", null);

        lease.ExpiresAtUtc.Should().Be(Now.AddHours(72));
    }

    [Fact]
    public void CreateLease_StoresWholeSeconds_SoTheFileMatchesMemory()
    {
        var lease = MockLeaseRules.CreateLease(Now.AddMilliseconds(750), TimeSpan.FromHours(1), Options, "console", null);

        lease.EnabledAtUtc.Should().Be(Now);
    }

    [Fact]
    public void Lease_IsInForceUntilItsExpiry_ThenExpired()
    {
        var lease = Lease(Now, Now.AddHours(8));

        MockLeaseRules.GetEndReason(lease, Now.AddHours(8).AddSeconds(-1)).Should().BeNull();
        MockLeaseRules.GetEndReason(lease, Now.AddHours(8)).Should().Be(MockLeaseEndReason.Expired);
    }

    [Fact]
    public void Lease_IsExpired_WhenTheClockIsEarlierThanItsStart()
    {
        var lease = Lease(Now, Now.AddHours(8));

        MockLeaseRules.GetEndReason(lease, Now.AddSeconds(-1)).Should().Be(MockLeaseEndReason.ClockWentBackwards);
        // A processor clock reset to its epoch after losing NTP and its RTC.
        MockLeaseRules.IsExpired(lease, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)).Should().BeTrue();
    }

    [Fact]
    public void Extend_AddsToTheCurrentExpiry()
    {
        var lease = Lease(Now, Now.AddHours(8));

        MockLeaseRules.Extend(lease, Now.AddHours(1), TimeSpan.FromHours(4), Options);

        lease.ExpiresAtUtc.Should().Be(Now.AddHours(12));
        lease.EnabledAtUtc.Should().Be(Now, "extending must not move the start the ceiling is measured from");
    }

    [Fact]
    public void Extend_CannotPassTheCeiling_MeasuredFromWhenTheLeaseWasTurnedOn()
    {
        var lease = Lease(Now, Now.AddHours(70));

        MockLeaseRules.Extend(lease, Now.AddHours(69), TimeSpan.FromHours(8), Options);

        lease.ExpiresAtUtc.Should().Be(Now.AddHours(72));
    }

    [Fact]
    public void Extend_RejectsAZeroOrNegativeDuration()
    {
        var lease = Lease(Now, Now.AddHours(8));

        var act = () => MockLeaseRules.Extend(lease, Now, TimeSpan.Zero, Options);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Read_KeepsLeasesInForce()
    {
        const string json = """
        {
          "display-1": {
            "enabledAtUtc": "2026-12-08T15:00:00Z",
            "expiresAtUtc": "2026-12-08T23:00:00Z",
            "source": "devtools",
            "note": "bench test, no projector on site"
          }
        }
        """;

        var result = MockLeaseRules.Read(json, Now.AddHours(1), Options);

        result.Error.Should().BeNull();
        result.Leases.Should().ContainKey("DISPLAY-1", "device keys are matched without regard to case");
        var lease = result.Leases["display-1"];
        lease.ExpiresAtUtc.Should().Be(new DateTime(2026, 12, 8, 23, 0, 0, DateTimeKind.Utc));
        lease.ExpiresAtUtc.Kind.Should().Be(DateTimeKind.Utc);
        lease.Source.Should().Be("devtools");
        lease.Note.Should().Be("bench test, no projector on site");
    }

    [Fact]
    public void Read_DropsExpiredLeases_SoAMockFromFridayIsGoneOnMonday()
    {
        const string json = """
        { "display-1": { "enabledAtUtc": "2026-12-04T15:00:00Z", "expiresAtUtc": "2026-12-04T23:00:00Z", "source": "console" } }
        """;

        var result = MockLeaseRules.Read(json, Now, Options);

        result.Leases.Should().BeEmpty();
        result.Dropped.Should().ContainSingle()
            .Which.Should().Be(new System.Collections.Generic.KeyValuePair<string, MockLeaseEndReason>("display-1", MockLeaseEndReason.Expired));
    }

    [Fact]
    public void Read_DropsLeases_WhenTheClockIsEarlierThanTheirStart()
    {
        const string json = """
        { "display-1": { "enabledAtUtc": "2026-12-08T15:00:00Z", "expiresAtUtc": "2026-12-08T23:00:00Z" } }
        """;

        var result = MockLeaseRules.Read(json, Now.AddDays(-1), Options);

        result.Leases.Should().BeEmpty();
        result.Dropped.Should().ContainSingle().Which.Value.Should().Be(MockLeaseEndReason.ClockWentBackwards);
    }

    [Fact]
    public void Read_CapsAnExpiryEditedPastTheCeiling()
    {
        const string json = """
        { "display-1": { "enabledAtUtc": "2026-12-08T15:00:00Z", "expiresAtUtc": "2027-12-08T15:00:00Z" } }
        """;

        var result = MockLeaseRules.Read(json, Now.AddHours(1), Options);

        result.Leases["display-1"].ExpiresAtUtc.Should().Be(Now.AddHours(72));
        result.Capped.Should().Equal("display-1");
    }

    [Fact]
    public void Read_CapsBeforeCheckingExpiry_SoAnOldHandEditedLeaseIsDropped()
    {
        // Turned on five days ago and edited to last a year: the ceiling ended it two days ago.
        const string json = """
        { "display-1": { "enabledAtUtc": "2026-12-03T15:00:00Z", "expiresAtUtc": "2027-12-03T15:00:00Z" } }
        """;

        var result = MockLeaseRules.Read(json, Now, Options);

        result.Leases.Should().BeEmpty();
        result.Dropped.Should().ContainSingle().Which.Value.Should().Be(MockLeaseEndReason.Expired);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[]")]
    [InlineData("\"display-1\"")]
    public void Read_FileThatCannotBeParsed_MocksNothing(string json)
    {
        var result = MockLeaseRules.Read(json, Now, Options);

        result.Error.Should().NotBeNull();
        result.Leases.Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{ "display-1": { "expiresAtUtc": "2026-12-08T23:00:00Z" } }""")]
    [InlineData("""{ "display-1": { "enabledAtUtc": "yesterday", "expiresAtUtc": "2026-12-08T23:00:00Z" } }""")]
    [InlineData("""{ "display-1": { "enabledAtUtc": 5, "expiresAtUtc": "2026-12-08T23:00:00Z" } }""")]
    [InlineData("""{ "display-1": true }""")]
    public void Read_DropsAnEntryThatCannotBeRead_AndKeepsTheRest(string badEntry)
    {
        var json = badEntry.TrimEnd().TrimEnd('}') +
            """, "display-2": { "enabledAtUtc": "2026-12-08T15:00:00Z", "expiresAtUtc": "2026-12-08T23:00:00Z" } }""";

        var result = MockLeaseRules.Read(json, Now, Options);

        result.Error.Should().BeNull();
        result.Leases.Keys.Should().Equal("display-2");
        result.Dropped.Should().ContainSingle().Which.Value.Should().Be(MockLeaseEndReason.Invalid);
    }

    [Fact]
    public void Read_EmptyFile_MocksNothing_WithoutAnError()
    {
        var result = MockLeaseRules.Read("", Now, Options);

        result.Error.Should().BeNull();
        result.Leases.Should().BeEmpty();
    }

    [Fact]
    public void Write_ThenRead_RoundTrips()
    {
        var leases = new System.Collections.Generic.Dictionary<string, MockLease>
        {
            ["display-1"] = new MockLease { EnabledAtUtc = Now, ExpiresAtUtc = Now.AddHours(8), Source = "console", Note = "n" },
        };

        var json = MockLeaseRules.Write(leases);
        var result = MockLeaseRules.Read(json, Now, Options);

        json.Should().Contain("\"expiresAtUtc\": \"2026-12-08T23:00:00Z\"");
        result.Leases["display-1"].Should().BeEquivalentTo(leases["display-1"]);
    }

    [Fact]
    public void FormatExpiry_ShowsTheDate_OnlyWhenNotToday()
    {
        MockLeaseRules.FormatExpiry(Now.AddHours(8), Now).Should().Be("23:00 UTC");
        MockLeaseRules.FormatExpiry(Now.AddHours(30), Now).Should().Be("2026-12-09 21:00 UTC");
    }
}
