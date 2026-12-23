using FluentAssertions;
using Newtonsoft.Json.Linq;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Iot;
using Xunit;

namespace PepperDash.Essentials.Tests.Iot;

/// <summary>A device interface a test command feature controls.</summary>
internal interface ITestNotes
{
    List<string> Notes { get; }
}

internal sealed class NoteDevice : EssentialsDevice, ITestNotes
{
    public NoteDevice(string key) : base(key, key) { }

    public List<string> Notes { get; } = new();
}

internal sealed class NoteData
{
    [Newtonsoft.Json.JsonProperty("deviceKey")]
    public string? DeviceKey { get; set; }

    [Newtonsoft.Json.JsonProperty("text")]
    public string? Text { get; set; }
}

/// <summary>
/// Test command feature <c>note</c>: command <c>add</c> appends the text to the device's notes. Empty text is invalid;
/// the text "refuse" is valid but the feature refuses it; the text "throw" makes the handler fail.
/// </summary>
internal sealed class NoteCommandFeature : IotCommandFeature
{
    public const string FeatureName = "note";

    public static readonly IotCommandDefinition<NoteData> Add = new(
        "add", "1.2", d => string.IsNullOrEmpty(d.Text) ? new[] { "text is required" } : Array.Empty<string>());

    private readonly ITestNotes _device;

    public NoteCommandFeature(EssentialsDevice device) : base(FeatureName, device)
    {
        _device = (ITestNotes)device;
        AddCommand(Add, data =>
        {
            if (data.Text == "throw") throw new InvalidOperationException("boom");
            if (data.Text == "refuse") return "the device refuses this note";
            _device.Notes.Add(data.Text!);
            return null;
        });
    }

    protected override void Start() { }
}

/// <summary>
/// Commands arrive on native-device/v1/{thing}/cmd/{feature}/{command}; the framework checks the envelope, hands the data
/// to the feature of the device named by deviceKey, and answers on .../accepted or .../rejected with
/// correlationId = the command's messageId.
/// </summary>
public class IotCommandFeatureTests
{
    private const string Thing = "test-ggv2-company-device";
    private const string Topic = "native-device/v1/" + Thing + "/cmd/note/add";

    private static readonly IotFeatureFactoryEntry Entry =
        new(typeof(ITestNotes), NoteCommandFeature.FeatureName, d => new NoteCommandFeature(d));

    private static (FakeSink sink, IotFeatureController controller, NoteDevice a, NoteDevice b) Create()
    {
        var sink = new FakeSink();
        var a = new NoteDevice("room-a");
        var b = new NoteDevice("room-b");
        var controller = IotTest.Controller(sink, new[] { IotTest.Config("room-a", null), IotTest.Config("room-b", null) },
            new[] { Entry });
        controller.AddFeaturesForDevice(a);
        controller.AddFeaturesForDevice(b);
        sink.Connect();
        return (sink, controller, a, b);
    }

    private static string Command(object data, string type = "note.add", string schemaVersion = "1.0", string? messageId = null) =>
        new JObject
        {
            ["type"] = type,
            ["schemaVersion"] = schemaVersion,
            ["messageId"] = messageId ?? Guid.NewGuid().ToString(),
            ["timestamp"] = "2026-12-02T15:04:05.000Z",
            ["data"] = JObject.FromObject(data),
        }.ToString();

    private static Published SingleReply(FakeSink sink) => sink.Sent.Should().ContainSingle().Subject;

    [Fact]
    public void EachCommandTopic_IsSubscribedOnce_ForEveryDeviceWithTheFeature()
    {
        var (sink, _, _, _) = Create();

        sink.Subscriptions.Where(t => t.Contains("/cmd/")).Should().Equal(Topic);
    }

    [Fact]
    public void AValidCommand_IsAppliedToTheNamedDevice_AndAnsweredAccepted()
    {
        var (sink, controller, a, b) = Create();
        var id = Guid.NewGuid().ToString();

        sink.Receive(Topic, Command(new { deviceKey = "room-b", text = "hello" }, messageId: id));

        b.Notes.Should().Equal("hello");
        a.Notes.Should().BeEmpty();
        var reply = SingleReply(sink);
        reply.Topic.Should().Be(Topic + "/accepted");
        reply.Qos.Should().Be(1);
        reply.Payload["type"]!.Value<string>().Should().Be("command.accepted");
        reply.Payload["schemaVersion"]!.Value<string>().Should().Be("1.0");
        reply.Payload["correlationId"]!.Value<string>().Should().Be(id);
        reply.Payload["messageId"]!.Value<string>().Should().NotBe(id);
        reply.Payload["timestamp"]!.ToString().Should().Be("2026-12-02T15:04:05.678Z");
        JToken.DeepEquals(reply.Payload["data"], JObject.Parse("""{"command":"note.add","deviceKey":"room-b"}""")).Should().BeTrue();
        controller.Counters.CommandsAccepted.Should().Be(1);
    }

    [Fact]
    public void TheDeviceKey_IsMatchedIgnoringCase()
    {
        var (sink, _, a, _) = Create();

        sink.Receive(Topic, Command(new { deviceKey = "ROOM-A", text = "hi" }));

        a.Notes.Should().Equal("hi");
        SingleReply(sink).Topic.Should().EndWith("/accepted");
    }

    [Fact]
    public void ANewerMinorVersion_IsAccepted()
    {
        var (sink, _, a, _) = Create();

        sink.Receive(Topic, Command(new { deviceKey = "room-a", text = "hi", extra = 1 }, schemaVersion: "1.7"));

        a.Notes.Should().Equal("hi");
    }

    [Theory]
    [InlineData("""{"deviceKey":"room-a","text":""}""", "text is required")]
    [InlineData("""{"deviceKey":"room-a","text":"refuse"}""", "the device refuses this note")]
    [InlineData("""{"deviceKey":"room-a","text":"throw"}""", "the processor failed to apply it")]
    [InlineData("""{"deviceKey":"room-z","text":"hi"}""", "no device 'room-z' has feature note")]
    [InlineData("""{"text":"hi"}""", "data.deviceKey is required")]
    public void AnInvalidOrRefusedCommand_IsAnsweredRejectedWithTheReason(string data, string reason)
    {
        var (sink, controller, a, _) = Create();
        var id = Guid.NewGuid().ToString();

        sink.Receive(Topic, Command(JObject.Parse(data), messageId: id));

        a.Notes.Should().BeEmpty();
        var reply = SingleReply(sink);
        reply.Topic.Should().Be(Topic + "/rejected");
        reply.Payload["type"]!.Value<string>().Should().Be("command.rejected");
        reply.Payload["correlationId"]!.Value<string>().Should().Be(id);
        reply.Payload["data"]!["reason"]!.Value<string>().Should().Be(reason);
        controller.Counters.CommandsRejected.Should().Be(1);
    }

    [Fact]
    public void TheWrongType_IsRejected()
    {
        var (sink, _, a, _) = Create();

        sink.Receive(Topic, Command(new { deviceKey = "room-a", text = "hi" }, type: "note.remove"));

        a.Notes.Should().BeEmpty();
        SingleReply(sink).Payload["data"]!["reason"]!.Value<string>().Should().Be("type must be note.add");
    }

    [Fact]
    public void AnotherMajorVersion_IsRejected()
    {
        var (sink, _, a, _) = Create();

        sink.Receive(Topic, Command(new { deviceKey = "room-a", text = "hi" }, schemaVersion: "2.0"));

        a.Notes.Should().BeEmpty();
        SingleReply(sink).Topic.Should().EndWith("/rejected");
    }

    [Fact]
    public void AMessageIdThatIsNotAUuid_IsRejectedWithoutACorrelationId()
    {
        var (sink, _, a, _) = Create();

        sink.Receive(Topic, Command(new { deviceKey = "room-a", text = "hi" }, messageId: "not-a-uuid"));

        a.Notes.Should().BeEmpty();
        var reply = SingleReply(sink);
        reply.Topic.Should().EndWith("/rejected");
        reply.Payload.Should().NotContainKey("correlationId");
    }

    [Fact]
    public void AnUnreadablePayload_IsRejected()
    {
        var (sink, _, _, _) = Create();

        sink.Receive(Topic, "not json");

        SingleReply(sink).Topic.Should().Be(Topic + "/rejected");
    }

    [Fact]
    public void ARepeatedMessageId_IsAppliedOnce_AndAnsweredOnce()
    {
        var (sink, _, a, _) = Create();
        var command = Command(new { deviceKey = "room-a", text = "hi" });

        sink.Receive(Topic, command);
        sink.Receive(Topic, command);

        a.Notes.Should().Equal("hi");
        SingleReply(sink);
    }

    [Fact]
    public void ACommandOnATopicNotSubscribed_IsIgnored()
    {
        var (sink, _, a, _) = Create();

        sink.Receive($"native-device/v1/{Thing}/cmd/note/remove", Command(new { deviceKey = "room-a", text = "hi" }, type: "note.remove"));

        a.Notes.Should().BeEmpty();
        sink.Sent.Should().BeEmpty();
    }

    [Fact]
    public void ACommandFeatureSwitchedOff_SubscribesToNothing()
    {
        var sink = new FakeSink();
        var controller = IotTest.Controller(sink, new[] { IotTest.Config("room-a", null) }, new[] { Entry },
            features: Array.Empty<string>());
        controller.AddFeaturesForDevice(new NoteDevice("room-a"));
        sink.Connect();

        sink.Subscriptions.Should().BeEmpty();
    }

    [Fact]
    public void DeclaringACommandTwice_Throws()
    {
        var act = () => new TwiceDeclared(new NoteDevice("x"));

        act.Should().Throw<ArgumentException>();
    }

    private sealed class TwiceDeclared : IotCommandFeature
    {
        public TwiceDeclared(EssentialsDevice device) : base("twice", device)
        {
            AddCommand(NoteCommandFeature.Add, _ => null);
            AddCommand(NoteCommandFeature.Add, _ => null);
        }

        protected override void Start() { }
    }
}
