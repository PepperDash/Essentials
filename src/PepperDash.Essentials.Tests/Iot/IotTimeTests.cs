using System.Globalization;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;
using PepperDash.Essentials.Iot;
using Xunit;

namespace PepperDash.Essentials.Tests.Iot;

/// <summary>
/// Every timestamp the framework or a feature makes is UTC, ISO 8601, and the same whatever culture the processor
/// runs in: the separators and the calendar never come from the culture.
/// </summary>
public class IotTimeTests
{
    /// <summary>
    /// A culture that breaks culture-sensitive formatting three ways: the Thai Buddhist calendar (2026 is 2569), a
    /// <c>.</c> time separator and a <c>/</c> date separator.
    /// </summary>
    private static CultureInfo Hostile()
    {
        var culture = (CultureInfo)CultureInfo.GetCultureInfo("th-TH").Clone();
        culture.DateTimeFormat.TimeSeparator = ".";
        culture.DateTimeFormat.DateSeparator = "/";
        return culture;
    }

    /// <summary>Runs <paramref name="action"/> with <see cref="Hostile"/> as the current culture.</summary>
    private static void InHostileCulture(Action action)
    {
        var before = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        var culture = Hostile();
        culture.Calendar.Should().BeOfType<ThaiBuddhistCalendar>("the test needs a culture with another calendar");
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        try
        {
            action();
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = before;
        }
    }

    [Fact]
    public void Formats_InUtc_WithTheInvariantCulture_WhateverTheCurrentCulture()
    {
        InHostileCulture(() =>
        {
            IotTime.ToSeconds(IotTest.Now).Should().Be("2026-12-02T15:04:05Z");
            IotTime.ToMilliseconds(IotTest.Now).Should().Be("2026-12-02T15:04:05.678Z");
        });
    }

    [Fact]
    public void ALocalTime_IsConvertedToUtc()
    {
        var local = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Local);
        var utc = local.ToUniversalTime();

        IotTime.ToSeconds(local).Should().Be(
            $"{utc.Year:0000}-{utc.Month:00}-{utc.Day:00}T{utc.Hour:00}:{utc.Minute:00}:{utc.Second:00}Z");
    }

    [Fact]
    public void TheEnvelopeTimestamp_IsInvariantUtc_InAnotherCulture()
    {
        InHostileCulture(() =>
        {
            var sink = new FakeSink();
            var device = new ReadingDevice("dev1");
            var controller = IotTest.Controller(sink, new[] { IotTest.Config("dev1", null) },
                features: new[] { ButtonEventFeature.FeatureName });
            controller.AddFeaturesForDevice(device);
            sink.Connect();
            sink.Sent.Clear();

            device.Press("one");

            sink.Sent.Should().ContainSingle().Subject.Payload["timestamp"]!.Value<string>()
                .Should().Be("2026-12-02T15:04:05.678Z");
        });
    }

    [Fact]
    public void CommStatusSince_IsInvariantUtcInWholeSeconds_InAnotherCulture()
    {
        InHostileCulture(() =>
        {
            var sink = new FakeSink();
            var device = new MonitoredDevice("dev1");
            device.SetStatus(MonitorStatus.IsOk);
            var entry = new IotFeatureFactoryEntry(typeof(ICommunicationMonitor), CommStatusFeature.FeatureName,
                d => new CommStatusFeature(d, "d1", null, () => IotTest.Now), predicate: CommStatusFeature.Qualifies,
                shadow: CommStatusFeature.FeatureShadow, sectionKey: CommStatusFeature.Section);
            var controller = IotTest.Controller(sink, new[] { IotTest.Config("dev1", null) }, new[] { entry });
            controller.AddFeaturesForDevice(device);

            sink.Connect();

            sink.SingleReported["devices"]!["d1"]!["since"]!.Value<string>().Should().Be("2026-12-02T15:04:05Z");
        });
    }

    [Fact]
    public void RatingReceivedAt_IsInvariantUtc_InAnotherCulture()
    {
        InHostileCulture(() =>
        {
            var sink = new FakeSink();
            var room = new RatedRoom("room-1");
            var entry = new IotFeatureFactoryEntry(typeof(IHasSessionFeedback), RatingFeature.FeatureName,
                d => new RatingFeature(d));
            var controller = IotTest.Controller(sink, new[] { IotTest.Config("room-1", null) }, new[] { entry });
            controller.AddFeaturesForDevice(room);
            sink.Connect();

            room.Rate(eSessionRating.Up, at: new DateTime(2026, 12, 2, 15, 0, 0, DateTimeKind.Utc));

            var data = (JObject)sink.Sent.Should().ContainSingle().Subject.Payload["data"]!;
            data["receivedAt"]!.Value<string>().Should().Be("2026-12-02T15:00:00Z");
        });
    }
}
