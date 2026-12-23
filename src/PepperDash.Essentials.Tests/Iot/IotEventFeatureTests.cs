using FluentAssertions;
using Newtonsoft.Json.Linq;
using PepperDash.Essentials.Iot;
using Xunit;

namespace PepperDash.Essentials.Tests.Iot;

/// <summary>
/// Events go once to native-device/v1/{thing}/evt/{feature}/{event} in the spec envelope at QoS 1; invalid data and
/// events raised while disconnected are not sent.
/// </summary>
public class IotEventFeatureTests
{
    private static (FakeSink sink, ReadingDevice device, ButtonEventFeature feature) Create(bool connected = true)
    {
        var sink = new FakeSink();
        var device = new ReadingDevice("dev1");
        var controller = IotTest.Controller(sink, new[] { IotTest.Config("dev1", null) }, new[] { IotTest.ButtonEntry });
        controller.AddFeaturesForDevice(device);
        if (connected) sink.Connect();
        return (sink, device, (ButtonEventFeature)controller.Features.Single());
    }

    [Fact]
    public void AnEvent_GoesToItsTopicInTheSpecEnvelope_AtQos1()
    {
        var (sink, device, _) = Create();

        device.Press("help");

        var sent = sink.Sent.Should().ContainSingle().Subject;
        sent.Topic.Should().Be("native-device/v1/test-ggv2-company-device/evt/button/pressed");
        sent.Qos.Should().Be(1);
        sent.Payload["type"]!.Value<string>().Should().Be("button.pressed");
        sent.Payload["schemaVersion"]!.Value<string>().Should().Be("1.0");
        Guid.TryParse(sent.Payload["messageId"]!.Value<string>(), out _).Should().BeTrue();
        sent.Payload["timestamp"]!.Type.Should().Be(JTokenType.String);
        sent.Payload["timestamp"]!.ToString().Should().Be("2026-12-02T15:04:05.678Z");
        sent.Payload.Should().NotContainKey("correlationId");
        JToken.DeepEquals(sent.Payload["data"], JObject.Parse("""{"button":"help"}""")).Should().BeTrue();
    }

    [Fact]
    public void EveryEvent_HasItsOwnMessageId()
    {
        var (sink, device, _) = Create();

        device.Press("a");
        device.Press("a");

        sink.Sent.Select(p => p.Payload["messageId"]!.Value<string>()).Should().OnlyHaveUniqueItems().And.HaveCount(2);
    }

    [Fact]
    public void ACorrelationId_IsCarriedWhenGiven()
    {
        var (sink, _, feature) = Create();
        var request = Guid.NewGuid().ToString();

        feature.Publish(new PressedData { Button = "a" }, request);

        sink.Sent.Should().ContainSingle().Which.Payload["correlationId"]!.Value<string>().Should().Be(request);
    }

    [Fact]
    public void ACorrelationIdThatIsNotAUuid_IsNotSent()
    {
        var (sink, _, feature) = Create();

        feature.Publish(new PressedData { Button = "a" }, "not-a-uuid");

        sink.Sent.Should().BeEmpty();
    }

    [Fact]
    public void InvalidData_IsNotSent()
    {
        var (sink, device, _) = Create();

        device.Press("");

        sink.Sent.Should().BeEmpty();
    }

    [Fact]
    public void AnEventWhileDisconnected_IsDropped_AndNotSentLater()
    {
        var (sink, device, _) = Create(connected: false);

        device.Press("a");
        sink.Connect();

        sink.Sent.Should().BeEmpty();
    }

    [Fact]
    public void DroppedAndSentEvents_AreCounted()
    {
        var sink = new FakeSink();
        var device = new ReadingDevice("dev1");
        var controller = IotTest.Controller(sink, new[] { IotTest.Config("dev1", null) }, new[] { IotTest.ButtonEntry });
        controller.AddFeaturesForDevice(device);

        device.Press("a");
        device.Press("b");
        sink.Connect();
        device.Press("c");

        controller.Counters.EventsDroppedOffline.Should().Be(2);
        controller.Counters.EventsSent.Should().Be(1);
    }

    [Fact]
    public void APayloadOver128KB_IsNotSent()
    {
        var (sink, _, feature) = Create();

        feature.Publish(new PressedData { Button = new string('x', 128 * 1024) });

        sink.Sent.Should().BeEmpty();
    }

    [Fact]
    public void ATopicOver256Bytes_IsNotSent()
    {
        var (sink, device, _) = Create(connected: false);
        sink.ThingName = new string('t', 240);
        sink.Connect();

        device.Press("a");

        sink.Sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Pressed", "1.0")]
    [InlineData("pressed/now", "1.0")]
    [InlineData("pressed", "1")]
    [InlineData("pressed", "v1.0")]
    public void EventNamesAndVersionsMustMatchTheSpec(string name, string version)
    {
        var act = () => new IotEventDefinition<PressedData>(name, version);

        act.Should().Throw<ArgumentException>();
    }
}
