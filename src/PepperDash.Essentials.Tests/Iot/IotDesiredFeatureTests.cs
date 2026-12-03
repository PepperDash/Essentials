using FluentAssertions;
using Newtonsoft.Json.Linq;
using PepperDash.Essentials.Iot;
using Xunit;

namespace PepperDash.Essentials.Tests.Iot;

/// <summary>
/// Desired features: Portal writes <c>desired.{section}.{deviceKey}</c> of the feature's shadow. The processor
/// subscribes to the shadow's replies and deltas, asks for the document at every connect, hands each feature only its
/// own entry as typed data, and reports what the feature applied so the delta clears.
/// </summary>
public class IotDesiredFeatureTests
{
    private const string Shadow = "$aws/things/test-ggv2-company-device/shadow/name/essentials-push";

    private readonly FakeSink _sink = new();

    private (IotFeatureController Controller, LevelDevice Device, LevelDesiredFeature Feature) Create(string key = "dev1")
    {
        var controller = IotTest.Controller(_sink, new[] { IotTest.Config(key, null) },
            new[] { IotTest.LevelEntry, IotTest.ReadingEntry });
        var device = new LevelDevice(key);
        controller.AddFeaturesForDevice(device);
        return (controller, device, (LevelDesiredFeature)controller.Features.Single());
    }

    private static object Delta(object state) => new { state, version = 7, timestamp = 1764700000 };

    [Fact]
    public void NoFeatureOnAShadow_NoSubscriptions()
    {
        var controller = IotTest.Controller(_sink, new[] { IotTest.Config("dev1", null) },
            new[] { IotTest.LevelEntry });

        controller.AddFeaturesForDevice(new ReadingDevice("dev1"));

        _sink.Subscriptions.Should().BeEmpty();
    }

    [Fact]
    public void TheFirstFeatureOnAShadow_SubscribesToItsFiveInboundTopicsOnce()
    {
        var controller = IotTest.Controller(_sink,
            new[] { IotTest.Config("dev1", null), IotTest.Config("dev2", null) },
            new[] { IotTest.LevelEntry });

        controller.AddFeaturesForDevice(new LevelDevice("dev1"));
        controller.AddFeaturesForDevice(new LevelDevice("dev2"));

        _sink.Subscriptions.Should().BeEquivalentTo(
            $"{Shadow}/update/delta", $"{Shadow}/get/accepted", $"{Shadow}/get/rejected",
            $"{Shadow}/update/accepted", $"{Shadow}/update/rejected");
    }

    [Fact]
    public void AtEveryConnect_TheFullReportThenAnEmptyGetAreSent()
    {
        Create();

        _sink.Connect();
        _sink.Connect();

        _sink.Sent.Select(p => p.Topic).Should().Equal(
            $"{Shadow}/update", $"{Shadow}/get", $"{Shadow}/update", $"{Shadow}/get");
        _sink.Gets.Should().OnlyContain(p => !p.Payload.HasValues && p.Qos == 1);
    }

    [Fact]
    public void AFeatureOnANewShadowAddedWhileConnected_AsksForTheDocumentAtOnce()
    {
        _sink.IsConnected = true;

        Create();

        _sink.Gets.Should().ContainSingle();
    }

    [Fact]
    public void ADelta_IsAppliedAndTheAppliedValueReportedBack()
    {
        var (controller, device, feature) = Create();
        _sink.Connect();
        _sink.Sent.Clear();

        _sink.ReceiveShadow("update/delta", Delta(new { levels = new { dev1 = new { level = 70 } } }));
        controller.FlushState();

        feature.Received.Should().ContainSingle().Which.Level.Should().Be(70);
        feature.Received[0].Mode.Should().BeNull("Portal did not set it");
        device.Level.Should().Be(70);
        device.Mode.Should().Be("auto");
        _sink.SingleReported.Should().BeEquivalentTo(JObject.Parse("{\"levels\":{\"dev1\":{\"level\":70}}}"));
    }

    [Fact]
    public void TheGetReply_AppliesTheWholeDesiredEntry()
    {
        var (_, device, _) = Create();
        _sink.Connect();

        _sink.ReceiveShadow("get/accepted", new
        {
            state = new
            {
                desired = new { levels = new { dev1 = new { level = 40, mode = "manual" } } },
                reported = new { levels = new { dev1 = new { level = 10, mode = "auto" } } },
            },
            version = 3,
        });

        device.Level.Should().Be(40);
        device.Mode.Should().Be("manual");
    }

    [Fact]
    public void EachFeature_GetsOnlyItsOwnDevicesEntry()
    {
        var controller = IotTest.Controller(_sink,
            new[] { IotTest.Config("dev1", null), IotTest.Config("dev2", null) },
            new[] { IotTest.LevelEntry });
        var dev1 = new LevelDevice("dev1");
        var dev2 = new LevelDevice("dev2");
        controller.AddFeaturesForDevice(dev1);
        controller.AddFeaturesForDevice(dev2);
        _sink.Connect();

        _sink.ReceiveShadow("update/delta", Delta(new { levels = new { dev2 = new { level = 55 }, other = new { level = 1 } } }));

        dev1.Applied.Should().Be(0);
        dev2.Level.Should().Be(55);
    }

    [Fact]
    public void UnknownSectionsAndSchemaVersion_AreIgnored()
    {
        var (_, device, _) = Create();
        _sink.Connect();

        _sink.ReceiveShadow("update/delta", Delta(new { schemaVersion = "1.0", nobody = new { dev1 = new { level = 5 } } }));

        device.Applied.Should().Be(0);
    }

    [Fact]
    public void ASectionOwnedByAStateFeature_IsIgnored()
    {
        var controller = IotTest.Controller(_sink, new[] { IotTest.Config("dev1", null) },
            new[] { IotTest.ReadingEntry });
        var device = new ReadingDevice("dev1");
        controller.AddFeaturesForDevice(device);
        _sink.Connect();
        _sink.Sent.Clear();

        _sink.ReceiveShadow("update/delta", Delta(new { readings = new { dev1 = new { reading = 5 } } }));
        controller.FlushState();

        device.Reading.Should().Be(0);
        _sink.Sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData("{\"state\":{\"levels\":{\"dev1\":{\"level\":\"loud\"}}}}")]
    [InlineData("{\"state\":{\"levels\":{\"dev1\":{\"level\":101}}}}")]
    [InlineData("{\"state\":{\"levels\":{\"dev1\":[1,2]}}}")]
    [InlineData("{\"state\":{\"levels\":{\"dev1\":7}}}")]
    [InlineData("{\"state\":{\"levels\":[{\"dev1\":{\"level\":5}}]}}")]
    [InlineData("{\"state\":[]}")]
    [InlineData("[{\"state\":{}}]")]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("{\"state\":{\"levels\":{\"dev1\":{\"level\":5}}}} trailing")]
    public void BadInboundData_IsNotApplied_AndNothingIsReported(string payload)
    {
        var (controller, device, _) = Create();
        _sink.Connect();
        _sink.Sent.Clear();

        _sink.ReceiveShadow("update/delta", payload);
        controller.FlushState();

        device.Applied.Should().Be(0);
        _sink.Sent.Should().BeEmpty();
    }

    [Fact]
    public void InboundJsonNestedTooDeep_IsNotParsed()
    {
        var (_, device, _) = Create();
        _sink.Connect();
        var deep = string.Concat(Enumerable.Repeat("{\"a\":", IotLimits.MaxInboundJsonDepth + 1)) + "1"
            + new string('}', IotLimits.MaxInboundJsonDepth + 1);

        _sink.ReceiveShadow("update/delta", deep);

        device.Applied.Should().Be(0);
    }

    [Fact]
    public void AnEntryOver8KB_IsNotApplied()
    {
        var (_, device, _) = Create();
        _sink.Connect();

        _sink.ReceiveShadow("update/delta", Delta(new { levels = new { dev1 = new { level = 5, mode = new string('m', IotLimits.MaxShadowDocumentBytes) } } }));

        device.Applied.Should().Be(0);
    }

    [Fact]
    public void AFeatureThatThrowsWhileApplying_DoesNotStopTheNextMessage()
    {
        var throwing = new IotFeatureFactoryEntry(typeof(ITestLevel), "level", d => new ThrowingLevelFeature(d),
            shadow: IotShadow.EssentialsPush, sectionKey: "levels");
        var controller = IotTest.Controller(_sink, new[] { IotTest.Config("dev1", null) }, new[] { throwing });
        controller.AddFeaturesForDevice(new LevelDevice("dev1"));
        _sink.Connect();

        var act = () =>
        {
            _sink.ReceiveShadow("update/delta", Delta(new { levels = new { dev1 = new { level = 5 } } }));
            _sink.ReceiveShadow("update/rejected", new { code = 400, message = "bad" });
        };

        act.Should().NotThrow();
    }

    [Fact]
    public void MessagesOnOtherTopics_AreIgnored()
    {
        var (_, device, _) = Create();
        _sink.Connect();

        _sink.Receive("$aws/things/test-ggv2-company-device/shadow/name/other/update/delta",
            "{\"state\":{\"levels\":{\"dev1\":{\"level\":5}}}}");

        device.Applied.Should().Be(0);
    }

    [Fact]
    public void RejectedReplies_AreHandledWithoutApplyingAnything()
    {
        var (_, device, _) = Create();
        _sink.Connect();

        _sink.ReceiveShadow("get/rejected", new { code = 404, message = "No shadow exists with name: 'essentials-push'" });
        _sink.ReceiveShadow("update/rejected", new { code = 400, message = "Payload contains invalid json" });
        _sink.ReceiveShadow("update/accepted", new { state = new { reported = new { levels = new { dev1 = new { level = 10 } } } }, version = 9 });

        device.Applied.Should().Be(0);
    }

    [Fact]
    public void TheSizeCheck_CountsDesiredAsLastSeenFromTheCloud()
    {
        var controller = IotTest.Controller(_sink, new[] { IotTest.Config("dev1", null) },
            new[] { IotTest.ReadingEntry, IotTest.LevelEntry });
        var device = new ReadingDevice("dev1");
        controller.AddFeaturesForDevice(device);
        _sink.Connect();
        _sink.Sent.Clear();
        var portalData = new string('p', 7 * 1024);

        _sink.ReceiveShadow("get/accepted", new { state = new { desired = new { portal = portalData } }, version = 2 });
        device.Set(1, new string('l', 1024));
        controller.FlushState();

        _sink.ShadowUpdates.Should().BeEmpty("7 KB of desired plus 1 KB of reported is over 8 KB");

        _sink.ReceiveShadow("update/accepted", new { state = new { desired = new { portal = (string?)null } }, version = 3 });
        device.Set(2, new string('l', 1024));
        controller.FlushState();

        _sink.ShadowUpdates.Should().ContainSingle("Portal cleared its desired data");
    }

    [Fact]
    public void ByDefault_InboundIsHandledOffTheReceiveThread_InArrivalOrder()
    {
        var configs = new[] { IotTest.Config("dev1", null) };
        var controller = new IotFeatureController("iot", _sink, new[] { "level" }, new[] { IotTest.LevelEntry },
            key => configs.FirstOrDefault(c => c.Key == key)!, TimeSpan.FromHours(1), () => IotTest.Now);
        var device = new LevelDevice("dev1");
        controller.AddFeaturesForDevice(device);
        var feature = (LevelDesiredFeature)controller.Features.Single();
        _sink.Connect();

        for (var level = 1; level <= 20; level++)
            _sink.ReceiveShadow("update/delta", Delta(new { levels = new { dev1 = new { level } } }));
        controller.WaitForInbound(TimeSpan.FromSeconds(5));

        feature.Received.Select(r => r.Level).Should().Equal(Enumerable.Range(1, 20).Cast<int?>());
        device.Level.Should().Be(20);
    }

    [Fact]
    public void TheCounters_CountWhatWasAppliedRejectedIgnoredAndRefused()
    {
        var (controller, _, _) = Create();
        _sink.Connect();

        _sink.ReceiveShadow("update/delta", Delta(new { levels = new { dev1 = new { level = 70 } } }));
        _sink.ReceiveShadow("update/delta", Delta(new { levels = new { dev1 = new { level = 700 } } }));
        _sink.ReceiveShadow("update/delta", Delta(new { nobody = new { dev1 = new { level = 1 } } }));
        _sink.ReceiveShadow("update/delta", "not json");
        _sink.ReceiveShadow("update/rejected", new { code = 400, message = "bad" });
        controller.FlushState();

        controller.Counters.DesiredApplied.Should().Be(1);
        controller.Counters.DesiredRejected.Should().Be(1);
        controller.Counters.InboundIgnored.Should().Be(2);
        controller.Counters.ShadowUpdatesRejected.Should().Be(1);
        controller.Counters.ShadowUpdatesSent.Should().Be(2, "the full report at connect and the applied level");
    }

    private sealed class ThrowingLevelFeature : IotDesiredFeature<LevelEntry>
    {
        public ThrowingLevelFeature(PepperDash.Essentials.Core.EssentialsDevice device)
            : base("level", IotShadow.EssentialsPush, "levels", device) { }

        protected override void Start() { }
        protected override LevelEntry GetCurrentState() => new() { Level = 1 };
        protected override void Apply(LevelEntry desired) => throw new InvalidOperationException("device bug");
    }
}
