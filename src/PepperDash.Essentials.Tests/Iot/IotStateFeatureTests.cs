using FluentAssertions;
using Newtonsoft.Json.Linq;
using PepperDash.Essentials.Iot;
using Xunit;

namespace PepperDash.Essentials.Tests.Iot;

/// <summary>
/// State goes to the essentials-push shadow under the feature's key, keyed by device: in full at every connect,
/// then only what changed, with rapid changes coalesced into one update and anything over 8 KB refused.
/// </summary>
public class IotStateFeatureTests
{
    private static (FakeSink sink, IotFeatureController controller, ReadingDevice device, ReadingStateFeature feature) Create(
        TimeSpan? coalesceWindow = null)
    {
        var sink = new FakeSink();
        var device = new ReadingDevice("dev1");
        var controller = IotTest.Controller(sink, new[] { IotTest.Config("dev1", null) },
            coalesceWindow: coalesceWindow, features: new[] { "reading" });
        controller.AddFeaturesForDevice(device);
        return (sink, controller, device, (ReadingStateFeature)controller.Features.Single());
    }

    [Fact]
    public void AtConnect_EveryEntryIsSentInFullWithTheSchemaVersion_AtQos1()
    {
        var (sink, _, device, _) = Create();
        device.Set(5);

        sink.Connect();

        var update = sink.ShadowUpdates.Should().ContainSingle().Subject;
        update.Topic.Should().Be("$aws/things/test-ggv2-company-device/shadow/name/essentials-push/update");
        update.Qos.Should().Be(1);
        JToken.DeepEquals(update.Payload, JObject.Parse(
            """{"state":{"reported":{"schemaVersion":"1.0","readings":{"dev1":{"reading":5,"label":"label"}}}}}"""))
            .Should().BeTrue(update.Payload.ToString());
    }

    [Fact]
    public void AfterConnect_OnlyTheFieldsThatChangedAreSent()
    {
        var (sink, controller, device, _) = Create();
        device.Set(5);
        sink.Connect();
        sink.Sent.Clear();

        device.Set(6);
        controller.FlushState();

        JToken.DeepEquals(sink.SingleReported, JObject.Parse("""{"readings":{"dev1":{"reading":6}}}""")).Should().BeTrue();
    }

    [Fact]
    public void AFieldThatBecomesNull_IsDeletedWithANull()
    {
        var (sink, controller, device, _) = Create();
        device.Set(5);
        sink.Connect();
        sink.Sent.Clear();

        device.Set(5, label: null);
        controller.FlushState();

        JToken.DeepEquals(sink.SingleReported, JObject.Parse("""{"readings":{"dev1":{"label":null}}}""")).Should().BeTrue();
    }

    [Fact]
    public void NestedObjects_AreDiffedFieldByField()
    {
        var (sink, controller, _, feature) = Create();
        sink.Connect();
        feature.Report(new ReadingState { Reading = 1, Detail = new ReadingDetail { Unit = "C", Source = "a" } });
        controller.FlushState();
        sink.Sent.Clear();

        feature.Report(new ReadingState { Reading = 1, Detail = new ReadingDetail { Unit = "F", Source = "a" } });
        controller.FlushState();

        JToken.DeepEquals(sink.SingleReported, JObject.Parse("""{"readings":{"dev1":{"detail":{"unit":"F"}}}}""")).Should().BeTrue();
    }

    [Fact]
    public void AnUnchangedReport_SendsNothing()
    {
        var (sink, controller, device, _) = Create();
        device.Set(5);
        sink.Connect();
        sink.Sent.Clear();

        device.Set(5);
        controller.FlushState();

        sink.Sent.Should().BeEmpty();
    }

    [Fact]
    public void RapidChanges_AreSentAsOneUpdateWithTheLatestValue()
    {
        var (sink, controller, device, _) = Create();
        device.Set(0);
        sink.Connect();
        sink.Sent.Clear();

        for (var i = 1; i <= 10; i++) device.Set(i);
        controller.FlushState();

        JToken.DeepEquals(sink.SingleReported, JObject.Parse("""{"readings":{"dev1":{"reading":10}}}""")).Should().BeTrue();
    }

    [Fact]
    public async Task TheCoalesceWindow_SendsOneUpdateOnItsOwn()
    {
        var (sink, _, device, _) = Create(TimeSpan.FromMilliseconds(100));
        device.Set(0);
        sink.Connect();
        sink.Sent.Clear();

        device.Set(1);
        device.Set(2);
        device.Set(3);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (sink.Sent.IsEmpty && DateTime.UtcNow < deadline) await Task.Delay(20);
        await Task.Delay(300);

        JToken.DeepEquals(sink.SingleReported, JObject.Parse("""{"readings":{"dev1":{"reading":3}}}""")).Should().BeTrue();
    }

    [Fact]
    public void WhileDisconnected_NothingIsSent_AndTheNextConnectSendsTheLatestState()
    {
        var (sink, controller, device, _) = Create();

        device.Set(7);
        controller.FlushState();
        sink.Sent.Should().BeEmpty();

        sink.Connect();

        sink.SingleReported["readings"]!["dev1"]!["reading"]!.Value<int>().Should().Be(7);
    }

    [Fact]
    public void AtReconnect_AFieldNoLongerPresent_IsDeleted()
    {
        var (sink, _, device, _) = Create();
        device.Set(5, label: "old");
        sink.Connect();
        sink.Sent.Clear();
        sink.IsConnected = false;

        device.Set(5, label: null);
        sink.Connect();

        JToken.DeepEquals(sink.SingleReported, JObject.Parse(
            """{"schemaVersion":"1.0","readings":{"dev1":{"reading":5,"label":null}}}""")).Should().BeTrue();
    }

    [Fact]
    public void InvalidState_IsNotSent()
    {
        var (sink, controller, _, feature) = Create();
        sink.Connect();
        sink.Sent.Clear();

        feature.Report(new ReadingState { Reading = -1 });
        controller.FlushState();

        sink.Sent.Should().BeEmpty();
    }

    [Fact]
    public void InvalidStateAtConnect_LeavesThatEntryOut()
    {
        var (sink, _, _, feature) = Create();
        feature.Override = () => new ReadingState { Reading = -1 };

        sink.Connect();

        sink.ShadowUpdates.Should().BeEmpty();
        sink.Gets.Should().ContainSingle("the get at connect is still sent");
    }

    [Fact]
    public void AnUpdateThatWouldTakeTheShadowOver8KB_IsNotSent()
    {
        var (sink, controller, _, feature) = Create();
        sink.Connect();
        sink.Sent.Clear();

        feature.Report(new ReadingState { Reading = 1, Label = new string('x', 8 * 1024) });
        controller.FlushState();

        sink.Sent.Should().BeEmpty();
    }

    [Fact]
    public void AfterARefusedUpdate_TheNextChangeIsDiffedAgainstWhatWasActuallySent()
    {
        var (sink, controller, device, feature) = Create();
        device.Set(1, "small");
        sink.Connect();
        feature.Report(new ReadingState { Reading = 2, Label = new string('x', 8 * 1024) });
        controller.FlushState();
        sink.Sent.Clear();

        feature.Report(new ReadingState { Reading = 2, Label = "small" });
        controller.FlushState();

        JToken.DeepEquals(sink.SingleReported, JObject.Parse("""{"readings":{"dev1":{"reading":2}}}""")).Should().BeTrue();
    }

    [Fact]
    public void ManyDevices_ShareOneShadowKeyedByDevice()
    {
        var sink = new FakeSink();
        var keys = new[] { "dev1", "dev2", "dev3" };
        var controller = IotTest.Controller(sink, keys.Select(k => IotTest.Config(k, null)), features: new[] { "reading" });
        foreach (var key in keys)
        {
            var device = new ReadingDevice(key);
            device.Set(key.Length);
            controller.AddFeaturesForDevice(device);
        }

        sink.Connect();

        ((JObject)sink.SingleReported["readings"]!).Properties().Select(p => p.Name).Should().BeEquivalentTo(keys);
    }

    [Fact]
    public void AFeatureAddedWhileConnected_SendsItsStateWithoutWaitingForTheNextConnect()
    {
        var sink = new FakeSink();
        var controller = IotTest.Controller(sink, new[] { IotTest.Config("dev1", null) }, features: new[] { "reading" });
        sink.Connect();
        var device = new ReadingDevice("dev1");
        device.Set(4);

        controller.AddFeaturesForDevice(device);
        controller.FlushState();

        JToken.DeepEquals(sink.SingleReported, JObject.Parse("""{"readings":{"dev1":{"reading":4,"label":"label"}}}""")).Should().BeTrue();
    }

    [Fact]
    public void AtConnect_EntriesInTheCloudThatNoFeatureReports_AreDeleted_OnlyInSectionsAFeatureOwns()
    {
        var (sink, _, device, _) = Create();
        device.Set(5);
        sink.Connect();
        sink.Sent.Clear();

        sink.ReceiveShadow("get/accepted", new
        {
            state = new
            {
                reported = new
                {
                    schemaVersion = "1.0",
                    readings = new { dev1 = new { reading = 5 }, gone = new { reading = 1 } },
                    unowned = new { gone = new { } },
                },
            },
        });

        JToken.DeepEquals(sink.SingleReported, JObject.Parse("""{"readings":{"gone":null}}""")).Should().BeTrue();
    }

    [Fact]
    public void AThingNameThatBreaksTheTopic_SendsNothing()
    {
        var (sink, _, device, _) = Create();
        sink.ThingName = "bad/thing";
        device.Set(1);

        sink.Connect();

        sink.Sent.Should().BeEmpty();
    }
}
