using FluentAssertions;
using Newtonsoft.Json.Linq;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;
using PepperDash.Essentials.Iot;
using Xunit;

namespace PepperDash.Essentials.Tests.Iot;

/// <summary>A room where people ask for help, as a room program would implement it.</summary>
internal sealed class HelpRoom : EssentialsDevice, IHasHelpRequests
{
    public HelpRoom(string key, string name = "Room", HelpRequestChannel? channel = null) : base(key, name)
    {
        HelpRequests = channel!;
    }

    public HelpRequestChannel HelpRequests { get; }
}

/// <summary>
/// The <c>help</c> feature: each request goes once to <c>evt/help/requested</c>; a <c>help.respond</c> command on
/// <c>cmd/help/respond</c> reaches the room's <see cref="HelpRequestChannel.ResponseReceived"/> and is answered accepted.
/// </summary>
public class HelpFeatureTests
{
    private const string Thing = "test-ggv2-company-device";
    private const string EventTopic = "native-device/v1/" + Thing + "/evt/help/requested";
    private const string CommandTopic = "native-device/v1/" + Thing + "/cmd/help/respond";

    private static readonly IotFeatureFactoryEntry Entry =
        new(typeof(IHasHelpRequests), HelpFeature.FeatureName, d => new HelpFeature(d), predicate: HelpFeature.Qualifies);

    private static (FakeSink sink, HelpRoom room, IotFeatureController controller) Create(bool connected = true)
    {
        var sink = new FakeSink();
        var room = new HelpRoom("room-1", "Room 1", new HelpRequestChannel(() => IotTest.Now));
        var controller = IotTest.Controller(sink, new[] { IotTest.Config("room-1", null) }, new[] { Entry });
        controller.AddFeaturesForDevice(room);
        if (connected) sink.Connect();
        return (sink, room, controller);
    }

    private static string Respond(object data, string? messageId = null) => new JObject
    {
        ["type"] = "help.respond",
        ["schemaVersion"] = "1.0",
        ["messageId"] = messageId ?? Guid.NewGuid().ToString(),
        ["timestamp"] = "2026-12-02T15:05:00.000Z",
        ["data"] = JObject.FromObject(data),
    }.ToString();

    [Fact]
    public void ARequest_IsSentOnceAsHelpRequested()
    {
        var (sink, room, _) = Create();

        var request = room.HelpRequests.SendRequest("The display will not turn on", "Example User");

        var sent = sink.Sent.Should().ContainSingle().Subject;
        sent.Topic.Should().Be(EventTopic);
        sent.Payload["type"]!.Value<string>().Should().Be("help.requested");
        var expected = Newtonsoft.Json.JsonConvert.DeserializeObject<JObject>($$"""
            {"deviceKey":"room-1","deviceName":"Room 1","requestId":"{{request.RequestId}}",
             "message":"The display will not turn on","user":{"name":"Example User"},"requestedAt":"2026-12-02T15:04:05Z"}
            """, new Newtonsoft.Json.JsonSerializerSettings { DateParseHandling = Newtonsoft.Json.DateParseHandling.None });
        JToken.DeepEquals(sent.Payload["data"], expected).Should().BeTrue(sent.Payload["data"]!.ToString());
    }

    [Fact]
    public void ARequestWithNothingWritten_LeavesOutMessageAndUser()
    {
        var (sink, room, _) = Create();

        room.HelpRequests.SendRequest();

        var data = (JObject)sink.Sent.Should().ContainSingle().Subject.Payload["data"]!;
        data.Should().NotContainKeys("message", "user");
    }

    [Fact]
    public void ARequestWhileDisconnected_IsDropped()
    {
        var (sink, room, controller) = Create(connected: false);

        room.HelpRequests.SendRequest("help");
        sink.Connect();

        sink.Sent.Should().BeEmpty();
        controller.Counters.EventsDroppedOffline.Should().Be(1);
    }

    [Fact]
    public void ARespondCommand_RaisesResponseReceived_AndIsAccepted()
    {
        var (sink, room, _) = Create();
        HelpResponseReceivedEventArgs? received = null;
        room.HelpRequests.ResponseReceived += (s, e) => received = e;
        var request = room.HelpRequests.SendRequest("help");
        var id = Guid.NewGuid().ToString();

        sink.Receive(CommandTopic, Respond(new
        {
            deviceKey = "room-1",
            message = "A technician is on the way",
            requestId = request.RequestId,
            from = new { id = "u-1", name = "Support Desk" },
        }, id));

        received.Should().NotBeNull();
        received!.Message.Should().Be("A technician is on the way");
        received.RequestId.Should().Be(request.RequestId);
        received.From.Should().Be("Support Desk");
        received.ReceivedAt.Should().Be(IotTest.Now);
        var reply = sink.Sent.Last();
        reply.Topic.Should().Be(CommandTopic + "/accepted");
        reply.Payload["correlationId"]!.Value<string>().Should().Be(id);
    }

    [Fact]
    public void ARespondWithOnlyAMessage_IsAccepted()
    {
        var (sink, room, _) = Create();
        HelpResponseReceivedEventArgs? received = null;
        room.HelpRequests.ResponseReceived += (s, e) => received = e;

        sink.Receive(CommandTopic, Respond(new { deviceKey = "room-1", message = "Hello" }));

        received!.RequestId.Should().BeNull();
        received.From.Should().BeNull();
        sink.Sent.Should().ContainSingle().Which.Topic.Should().EndWith("/accepted");
    }

    [Theory]
    [InlineData("""{"deviceKey":"room-1"}""", "message is required")]
    [InlineData("""{"deviceKey":"room-1","message":"  "}""", "message is required")]
    [InlineData("""{"deviceKey":"room-1","message":"hi","requestId":"not-a-uuid"}""", "requestId must be a UUID")]
    public void AnInvalidRespond_IsRejected_AndNotRaised(string data, string reason)
    {
        var (sink, room, _) = Create();
        var raised = false;
        room.HelpRequests.ResponseReceived += (s, e) => raised = true;

        sink.Receive(CommandTopic, Respond(JObject.Parse(data)));

        raised.Should().BeFalse();
        var reply = sink.Sent.Should().ContainSingle().Subject;
        reply.Topic.Should().Be(CommandTopic + "/rejected");
        reply.Payload["data"]!["reason"]!.Value<string>().Should().Be(reason);
    }

    [Fact]
    public void ADeviceWithoutAChannel_DoesNotGetTheFeature()
    {
        var sink = new FakeSink();
        var controller = IotTest.Controller(sink, new[] { IotTest.Config("room-1", null) }, new[] { Entry });

        controller.AddFeaturesForDevice(new HelpRoom("room-1"));

        controller.Features.Should().BeEmpty();
    }

    [Fact]
    public void TheRegistry_HasTheHelpFeature()
    {
        IotFeatureFactoryRegistry.Entries.Should().Contain(e => e.FeatureKey == "help" && e.Shadow == null);
    }

    [Fact]
    public void TheChannel_RefusesABlankResponse()
    {
        var channel = new HelpRequestChannel();

        var act = () => channel.ReceiveResponse(" ");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void EachRequest_GetsItsOwnId()
    {
        var channel = new HelpRequestChannel();

        channel.SendRequest().RequestId.Should().NotBe(channel.SendRequest().RequestId);
    }
}
