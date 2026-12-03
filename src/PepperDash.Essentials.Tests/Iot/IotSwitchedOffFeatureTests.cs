using FluentAssertions;
using Newtonsoft.Json.Linq;
using PepperDash.Essentials.Iot;
using Xunit;
using static PepperDash.Essentials.Tests.Iot.IotConnectionTest;

namespace PepperDash.Essentials.Tests.Iot;

/// <summary>
/// A state or desired feature the processor no longer lists in <c>iotpush.features</c>: at the next connect its section
/// is deleted from <c>reported</c> of its shadow, if the cloud copy still has it. Nothing else is touched. With the
/// iotpush device itself disabled nothing is sent at all.
/// </summary>
public class IotSwitchedOffFeatureTests
{
    private const string Shadow = "$aws/things/test-ggv2-company-device/shadow/name/essentials-push";

    private static (FakeSink sink, IotFeatureController controller) Create(
        IEnumerable<string> features, IEnumerable<IotFeatureFactoryEntry>? entries = null)
    {
        var sink = new FakeSink();
        var controller = IotTest.Controller(sink,
            new[] { IotTest.Config("dev1", null), IotTest.Config("dev2", null) },
            entries ?? new[] { IotTest.ReadingEntry, IotTest.LevelEntry, IotTest.ButtonEntry },
            features: features);
        controller.AddFeaturesForDevice(new ReadingDevice("dev1"));
        controller.AddFeaturesForDevice(new LevelDevice("dev2"));
        return (sink, controller);
    }

    private static void ShouldEqual(JToken actual, string expected) =>
        JToken.DeepEquals(actual, JObject.Parse(expected)).Should().BeTrue(actual.ToString());

    private static void ReceiveDocument(FakeSink sink, object state) =>
        sink.ReceiveShadow("get/accepted", new { state, version = 7 });

    [Fact]
    public void WithEveryFeatureOff_TheShadowIsStillWatched_AndAGetIsSentAtConnect()
    {
        var (sink, controller) = Create(Array.Empty<string>());

        controller.Features.Should().BeEmpty();
        sink.Subscriptions.Should().BeEquivalentTo(
            $"{Shadow}/update/delta", $"{Shadow}/get/accepted", $"{Shadow}/get/rejected",
            $"{Shadow}/update/accepted", $"{Shadow}/update/rejected");

        sink.Connect();

        sink.Gets.Should().ContainSingle();
        sink.ShadowUpdates.Should().BeEmpty();
    }

    [Fact]
    public void ASectionStillInTheCloud_IsDeletedWithANull()
    {
        var (sink, _) = Create(new[] { "button" });
        sink.Connect();

        ReceiveDocument(sink, new { reported = new { schemaVersion = "1.0", readings = new { dev1 = new { reading = 5 } } } });

        ShouldEqual(sink.SingleReported, """{"readings":null}""");
    }

    [Fact]
    public void BothSwitchedOffSections_GoInOneUpdate()
    {
        var (sink, _) = Create(new[] { "button" });
        sink.Connect();

        ReceiveDocument(sink, new
        {
            reported = new { readings = new { dev1 = new { reading = 5 } }, levels = new { dev2 = new { level = 10 } } },
        });

        ShouldEqual(sink.SingleReported, """{"readings":null,"levels":null}""");
    }

    [Fact]
    public void ACloudCopyWithoutTheSection_SendsNothing_SoLaterConnectsSendNothing()
    {
        var (sink, _) = Create(new[] { "button" });
        sink.Connect();

        ReceiveDocument(sink, new { reported = new { schemaVersion = "1.0" } });
        sink.ReceiveShadow("get/rejected", new { code = 404, message = "No shadow exists with name: 'essentials-push'" });

        sink.ShadowUpdates.Should().BeEmpty();
    }

    [Fact]
    public void OnlyTheSwitchedOffSectionIsDeleted_NotAnEnabledOne_NorOneNoFeatureOwns_NorDesired()
    {
        var (sink, _) = Create(new[] { "reading" });
        sink.Connect();
        sink.Sent.Clear();

        ReceiveDocument(sink, new
        {
            desired = new { levels = new { dev2 = new { level = 50 } } },
            reported = new
            {
                readings = new { dev1 = new { reading = 0, label = "label" } },
                levels = new { dev2 = new { level = 10 } },
                other = new { x = new { y = 1 } },
            },
        });

        var update = sink.ShadowUpdates.Should().ContainSingle().Subject.Payload;
        ShouldEqual(update, """{"state":{"reported":{"levels":null}}}""");
    }

    [Fact]
    public void ASectionAnEnabledFeatureAlsoDeclares_IsNeverDeleted()
    {
        var twin = new IotFeatureFactoryEntry(typeof(ITestReading), "reading-twin",
            d => new ReadingStateFeature(d, "reading-twin", "readings"),
            shadow: IotShadow.EssentialsPush, sectionKey: "readings");
        var (sink, _) = Create(new[] { "reading" }, new[] { IotTest.ReadingEntry, twin });
        sink.Connect();
        sink.Sent.Clear();

        ReceiveDocument(sink, new { reported = new { readings = new { dev1 = new { reading = 0, label = "label" } } } });

        sink.ShadowUpdates.Should().BeEmpty();
    }

    [Fact]
    public void AnEventFeatureSwitchedOff_WatchesNoShadow()
    {
        var (sink, _) = Create(Array.Empty<string>(), new[] { IotTest.ButtonEntry });

        sink.Connect();

        sink.Subscriptions.Should().BeEmpty();
        sink.Sent.Should().BeEmpty();
    }

    [Fact]
    public void AFeatureThatWritesSomewhereElseThanItsRegistryEntrySays_IsNotAdded()
    {
        var wrong = new IotFeatureFactoryEntry(typeof(ITestReading), ReadingStateFeature.FeatureName,
            d => new ReadingStateFeature(d), shadow: IotShadow.EssentialsPush, sectionKey: "elsewhere");
        var (_, controller) = Create(new[] { "reading" }, new[] { wrong });

        controller.Features.Should().BeEmpty();
    }

    [Fact]
    public void AStateFeatureWhoseEntryDeclaresNoShadow_IsNotAdded()
    {
        var undeclared = new IotFeatureFactoryEntry(typeof(ITestReading), ReadingStateFeature.FeatureName,
            d => new ReadingStateFeature(d));
        var (_, controller) = Create(new[] { "reading" }, new[] { undeclared });

        controller.Features.Should().BeEmpty();
    }

    [Fact]
    public void AnEntryWithAShadowButNoSection_OrASectionButNoShadow_IsRefused()
    {
        var noSection = () => new IotFeatureFactoryEntry(typeof(ITestReading), "reading", d => new ReadingStateFeature(d),
            shadow: IotShadow.EssentialsPush);
        var noShadow = () => new IotFeatureFactoryEntry(typeof(ITestReading), "reading", d => new ReadingStateFeature(d),
            sectionKey: "readings");

        noSection.Should().Throw<ArgumentException>();
        noShadow.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void TheShippedStateFeatures_DeclareTheirShadowAndSection()
    {
        var commStatus = IotFeatureFactoryRegistry.Entries.Single(e => e.FeatureKey == CommStatusFeature.FeatureName);

        commStatus.Shadow.Should().BeSameAs(IotShadow.EssentialsPush);
        commStatus.SectionKey.Should().Be("devices");
        IotFeatureFactoryRegistry.Entries.Single(e => e.FeatureKey == RatingFeature.FeatureName).Shadow.Should().BeNull();
    }

    [Fact]
    public void WithTheIotpushDeviceDisabled_NothingIsSentAndTheCloudDataIsLeftAsItIs()
    {
        var broker = new FakeBroker().Succeed();
        var config = Direct();
        config.Enabled = false;
        var device = new IotPushDevice("iot", "AWS IoT", config, () => null!, broker.Create,
            (d, t) => Task.CompletedTask, new Secrets(rootCa: CaPem).Read);

        device.StartConnection().Should().BeFalse();

        Thread.Sleep(50);
        device.Features.Should().BeNull();
        broker.Attempts.Should().BeEmpty();
        broker.Subscribed.Should().BeEmpty();
        broker.Published.Should().BeEmpty();
    }
}
