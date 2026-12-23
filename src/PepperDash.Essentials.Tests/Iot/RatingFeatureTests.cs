using FluentAssertions;
using Newtonsoft.Json.Linq;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;
using PepperDash.Essentials.Iot;
using Xunit;

namespace PepperDash.Essentials.Tests.Iot;

/// <summary>A room that collects session ratings, raised by the test.</summary>
internal sealed class RatedRoom : EssentialsDevice, IHasSessionFeedback
{
    public RatedRoom(string key, string name = "Room") : base(key, name) { }

    public event EventHandler<SessionFeedbackEventArgs>? SessionFeedbackReceived;

    public void Rate(eSessionRating rating, string? user = "Test User", string? context = "session", DateTime? at = null) =>
        Raise(new SessionFeedbackEventArgs(rating, at ?? IotTest.Now, context!, user));

    public void Raise(SessionFeedbackEventArgs args) => SessionFeedbackReceived?.Invoke(this, args);
}

/// <summary>
/// The <c>rating</c> feature: every session rating goes once to <c>evt/rating/feedback-received</c> in the spec
/// envelope, with the device key, the rating as 0/1/2, the context, the signed-in user and when it was received.
/// </summary>
public class RatingFeatureTests
{
    private const string Topic = "native-device/v1/test-ggv2-company-device/evt/rating/feedback-received";

    private static readonly IotFeatureFactoryEntry Entry =
        new(typeof(IHasSessionFeedback), RatingFeature.FeatureName, d => new RatingFeature(d));

    private static (FakeSink sink, IotFeatureController controller) Create(
        IEnumerable<EssentialsDevice> devices, bool connected = true, IEnumerable<string>? features = null)
    {
        var list = devices.ToList();
        var sink = new FakeSink();
        var controller = IotTest.Controller(sink, list.Select(d => IotTest.Config(d.Key, null)), new[] { Entry },
            features: features);
        foreach (var device in list) controller.AddFeaturesForDevice(device);
        if (connected) sink.Connect();
        return (sink, controller);
    }

    private static (FakeSink sink, IotFeatureController controller) Create(EssentialsDevice device, bool connected = true) =>
        Create(new[] { device }, connected);

    /// <summary>Compares with <paramref name="expected"/> read as sent: dates stay strings.</summary>
    private static void ShouldEqual(JToken actual, string expected)
    {
        var parsed = Newtonsoft.Json.JsonConvert.DeserializeObject<JObject>(expected,
            new Newtonsoft.Json.JsonSerializerSettings { DateParseHandling = Newtonsoft.Json.DateParseHandling.None });
        JToken.DeepEquals(actual, parsed).Should().BeTrue(actual.ToString());
    }

    private static JObject SingleData(FakeSink sink) =>
        (JObject)sink.Sent.Should().ContainSingle().Subject.Payload["data"]!;

    [Fact]
    public void ARating_GoesToItsTopicInTheSpecEnvelope_WithDeviceRatingContextUserAndTime()
    {
        var room = new RatedRoom("room-1");
        var (sink, _) = Create(room);

        room.Rate(eSessionRating.Up, "Test User", "session", new DateTime(2026, 12, 2, 15, 0, 0, DateTimeKind.Utc));

        var sent = sink.Sent.Should().ContainSingle().Subject;
        sent.Topic.Should().Be(Topic);
        sent.Qos.Should().Be(1);
        sent.Payload["type"]!.Value<string>().Should().Be("rating.feedback-received");
        sent.Payload["schemaVersion"]!.Value<string>().Should().Be("1.0");
        Guid.TryParse(sent.Payload["messageId"]!.Value<string>(), out _).Should().BeTrue();
        sent.Payload["timestamp"]!.ToString().Should().Be("2026-12-02T15:04:05.678Z");
        ShouldEqual(sent.Payload["data"]!, """
            {"deviceKey":"room-1","deviceName":"Room","rating":1,"context":"session","user":{"name":"Test User"},
             "receivedAt":"2026-12-02T15:00:00Z"}
            """);
    }

    [Theory]
    [InlineData(eSessionRating.None, 0)]
    [InlineData(eSessionRating.Up, 1)]
    [InlineData(eSessionRating.Down, 2)]
    public void TheRating_IsSentAsItsFixedNumber(eSessionRating rating, int expected)
    {
        var room = new RatedRoom("room-1");
        var (sink, _) = Create(room);

        room.Rate(rating);

        SingleData(sink)["rating"]!.Value<int>().Should().Be(expected);
    }

    [Fact]
    public void TheRatingNumbers_NeverChange()
    {
        ((int)eSessionRating.None).Should().Be(0);
        ((int)eSessionRating.Up).Should().Be(1);
        ((int)eSessionRating.Down).Should().Be(2);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void ARatingWithNobodySignedIn_IsSent_WithoutAUser(string? user)
    {
        var room = new RatedRoom("room-1");
        var (sink, _) = Create(room);

        room.Rate(eSessionRating.Down, user);

        var data = SingleData(sink);
        data.Should().NotContainKey("user");
        data["rating"]!.Value<int>().Should().Be(2);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void ARatingWithNoContext_IsAboutTheSession(string? context)
    {
        var room = new RatedRoom("room-1");
        var (sink, _) = Create(room);

        room.Rate(eSessionRating.Up, context: context);

        SingleData(sink)["context"]!.Value<string>().Should().Be("session");
    }

    [Fact]
    public void AnotherContext_IsKept()
    {
        var room = new RatedRoom("room-1");
        var (sink, _) = Create(room);

        room.Rate(eSessionRating.Up, context: "tutorial");

        SingleData(sink)["context"]!.Value<string>().Should().Be("tutorial");
    }

    [Fact]
    public void ALocalReceivedTime_IsSentInUtc()
    {
        var room = new RatedRoom("room-1");
        var (sink, _) = Create(room);
        var local = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Local);

        room.Rate(eSessionRating.Up, at: local);

        SingleData(sink)["receivedAt"]!.Value<string>().Should()
            .Be(local.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ARatingOutsideZeroToTwo_IsNotSent()
    {
        var room = new RatedRoom("room-1");
        var (sink, _) = Create(room);

        room.Rate((eSessionRating)3);

        sink.Sent.Should().BeEmpty();
    }

    [Fact]
    public void NoArgs_IsNotSent()
    {
        var room = new RatedRoom("room-1");
        var (sink, _) = Create(room);

        room.Raise(null!);

        sink.Sent.Should().BeEmpty();
    }

    [Fact]
    public void EveryRating_IsSentOnce_WithItsOwnMessageId()
    {
        var room = new RatedRoom("room-1");
        var (sink, _) = Create(room);

        room.Rate(eSessionRating.Up);
        room.Rate(eSessionRating.Up);

        sink.Sent.Should().HaveCount(2);
        sink.Sent.Select(p => p.Payload["messageId"]!.Value<string>()).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void TwoRooms_EachSendTheirOwnDeviceKeyAndName()
    {
        var first = new RatedRoom("room-1", "Boardroom");
        var second = new RatedRoom("room-2", "Huddle 2");
        var (sink, _) = Create(new EssentialsDevice[] { first, second });

        first.Rate(eSessionRating.Up);
        second.Rate(eSessionRating.Down);

        sink.Sent.Select(p => p.Payload["data"]!["deviceKey"]!.Value<string>()).Should().Equal("room-1", "room-2");
        sink.Sent.Select(p => p.Payload["data"]!["deviceName"]!.Value<string>()).Should().Equal("Boardroom", "Huddle 2");
        sink.Sent.Select(p => p.Topic).Should().AllBe(Topic);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void ADeviceWithNoName_LeavesDeviceNameOut(string name)
    {
        var room = new RatedRoom("room-1", name);
        var (sink, _) = Create(room);

        room.Rate(eSessionRating.Up);

        var data = SingleData(sink);
        data["deviceKey"]!.Value<string>().Should().Be("room-1");
        data.ContainsKey("deviceName").Should().BeFalse();
    }

    [Fact]
    public void ARatingWhileDisconnected_IsDroppedAndCounted_AndNotSentLater()
    {
        var room = new RatedRoom("room-1");
        var (sink, controller) = Create(room, connected: false);

        room.Rate(eSessionRating.Up);
        sink.Connect();

        sink.Sent.Should().BeEmpty();
        controller.Counters.EventsDroppedOffline.Should().Be(1);
        controller.Counters.EventsSent.Should().Be(0);
    }

    [Fact]
    public void TheFeatureNotSwitchedOnForTheProcessor_SendsNothing()
    {
        var room = new RatedRoom("room-1");
        var (sink, controller) = Create(new[] { room }, features: Array.Empty<string>());

        room.Rate(eSessionRating.Up);

        controller.Features.Should().BeEmpty();
        sink.Sent.Should().BeEmpty();
    }

    [Fact]
    public void ADeviceWithoutTheInterface_GetsNoFeature()
    {
        var (_, controller) = Create(new EssentialsDevice[] { new PlainDevice("plain"), new ReadingDevice("reading") });

        controller.Features.Should().BeEmpty();
    }

    [Fact]
    public void TheShippedRegistry_HasRating_ForDevicesWithSessionFeedback()
    {
        var entry = IotFeatureFactoryRegistry.Entries.Should()
            .ContainSingle(e => e.FeatureKey == "rating").Subject;

        entry.Matches(new RatedRoom("a")).Should().BeTrue();
        entry.Matches(new PlainDevice("b")).Should().BeFalse();

        entry.Factory(new RatedRoom("c"), new IotNativeConfig()).Should().BeOfType<RatingFeature>();
        RatingFeature.FeedbackReceived.Name.Should().Be("feedback-received");
        RatingFeature.FeedbackReceived.SchemaVersion.Should().Be("1.0");
    }
}
