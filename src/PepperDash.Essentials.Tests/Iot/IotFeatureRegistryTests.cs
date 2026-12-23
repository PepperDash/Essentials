using System.Collections.Concurrent;
using FluentAssertions;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Iot;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;
using Debug = PepperDash.Core.Debug;

namespace PepperDash.Essentials.Tests.Iot;

/// <summary>
/// The iotnative config's <c>features</c> is the one place that says what is reported. Nothing is on by default: a
/// feature not named is off, a device-level feature reports only the device keys its <c>devices</c> lists, and a
/// processor-level feature is on when its key is there.
/// </summary>
// Serialized with the other tests that replace the global logger.
[Collection(GlobalRoutingStateCollection.Name)]
public sealed class IotFeatureRegistryTests : IDisposable
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private readonly CaptureSink _log = new();

    public IotFeatureRegistryTests()
    {
        Debug.UpdateLoggerConfiguration(new LoggerConfiguration().MinimumLevel.Verbose().Enrich.FromLogContext()
            .WriteTo.Sink(_log));
    }

    public void Dispose() => Debug.UpdateLoggerConfiguration(new LoggerConfiguration().MinimumLevel.Verbose());

    private List<string> Warnings() => _log.Events
        .Where(e => e.Level == LogEventLevel.Warning && e.MessageTemplate.Text.StartsWith("IoT"))
        .Select(e => e.RenderMessage())
        .ToList();

    /// <summary>A processor-level test feature: on for every qualifying device when its key is named.</summary>
    private static readonly IotFeatureFactoryEntry ProcessorReadingEntry = new(typeof(ITestReading), "proc-reading",
        d => new ReadingStateFeature(d, "proc-reading", "proc-readings"),
        shadow: IotShadow.NativeDevice, sectionKey: "proc-readings", deviceScoped: false);

    private static IotNativeConfig Config(params (string feature, string[]? devices)[] features) => new()
    {
        Features = features.ToDictionary(f => f.feature, f => new IotFeatureSettings { Devices = f.devices?.ToList() }),
    };

    private static IotFeatureController Controller(IotNativeConfig config, params EssentialsDevice[] devices)
    {
        var controller = IotTest.Controller(new FakeSink(), devices.Select(d => IotTest.Config(d.Key, null)),
            new[] { IotTest.ReadingEntry, IotTest.ButtonEntry, ProcessorReadingEntry }, config: config);
        foreach (var device in devices) controller.AddFeaturesForDevice(device);
        controller.AllDevicesAdded();
        return controller;
    }

    private static (IotFeatureController controller, ReadingDevice device) Create(params string[] features)
    {
        var device = new ReadingDevice("dev1");
        var controller = IotTest.Controller(new FakeSink(), new[] { IotTest.Config("dev1", null) }, features: features);
        controller.AddFeaturesForDevice(device);
        return (controller, device);
    }

    [Fact]
    public void ADeviceListedForAFeature_GetsIt_AndOnlyTheListedFeatures()
    {
        var both = new ReadingDevice("both");
        var readingOnly = new ReadingDevice("reading-only");

        var controller = Controller(Config(("reading", new[] { "both", "reading-only" }), ("button", new[] { "both" })),
            both, readingOnly);

        controller.Features.Select(f => (f.Device.Key, f.FeatureKey)).Should().BeEquivalentTo(new[]
        {
            ("both", "reading"), ("both", "button"), ("reading-only", "reading"),
        });
        Warnings().Should().BeEmpty();
    }

    [Fact]
    public void ADeviceNotListed_GetsNothing_EvenWhenItQualifies()
    {
        var controller = Controller(Config(("reading", new[] { "dev1" })), new ReadingDevice("dev1"),
            new ReadingDevice("dev2"));

        controller.Features.Should().ContainSingle().Which.Device.Key.Should().Be("dev1");
    }

    [Fact]
    public void DeviceKeys_AreMatchedWithCaseIgnored()
    {
        Controller(Config(("reading", new[] { "DEV1" })), new ReadingDevice("dev1")).Features.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADeviceLevelFeatureWithNoDevicesList_ReportsNothing_AndLogsOneWarning(bool emptyList)
    {
        var controller = Controller(Config(("reading", emptyList ? Array.Empty<string>() : null)), new ReadingDevice("dev1"));

        controller.EnabledFeatureKeys.Should().Equal("reading");
        controller.Features.Should().BeEmpty();
        Warnings().Should().ContainSingle().Which.Should()
            .Contain("\"reading\" is on, but features.\"reading\".devices in the iotnative config lists no device");
    }

    [Fact]
    public void AListedKeyWithNoSuchDevice_IsLogged_AndTheOthersAreStillReported()
    {
        var controller = Controller(Config(("reading", new[] { "dev1", "no-such-device" })), new ReadingDevice("dev1"));

        controller.Features.Should().ContainSingle().Which.Device.Key.Should().Be("dev1");
        Warnings().Should().ContainSingle().Which.Should()
            .Contain("\"no-such-device\" is listed but not reported: \"no Essentials device with that key");
    }

    [Fact]
    public void AListedDeviceWithoutTheFeaturesInterface_IsLogged_AndSkipped()
    {
        var controller = Controller(Config(("button", new[] { "dev1" })), new PlainDevice("dev1"));

        controller.Features.Should().BeEmpty();
        Warnings().Should().ContainSingle().Which.Should()
            .Contain("\"dev1\" is listed but not reported: \"it does not qualify for button\"");
    }

    [Fact]
    public void AFeatureNotNamed_IsOff_ForEveryDevice()
    {
        var controller = Controller(Config(("button", new[] { "dev1" })), new ReadingDevice("dev1"));

        controller.EnabledFeatureKeys.Should().Equal("button");
        controller.Features.Should().ContainSingle().Which.FeatureKey.Should().Be("button");
    }

    [Fact]
    public void NoFeatures_CreatesNothing()
    {
        var controller = Controller(new IotNativeConfig(), new ReadingDevice("dev1"));

        controller.EnabledFeatureKeys.Should().BeEmpty();
        controller.Features.Should().BeEmpty();
        Warnings().Should().BeEmpty();
    }

    [Fact]
    public void AProcessorLevelFeature_IsOnWhenNamed_WithoutADevicesList()
    {
        var controller = Controller(Config(("proc-reading", null)), new ReadingDevice("dev1"));

        controller.Features.Should().ContainSingle().Which.FeatureKey.Should().Be("proc-reading");
        Warnings().Should().BeEmpty();
    }

    [Fact]
    public void AProcessorLevelFeature_IgnoresADevicesList_AndSaysSo()
    {
        var controller = Controller(Config(("proc-reading", new[] { "other" })), new ReadingDevice("dev1"));

        controller.Features.Should().ContainSingle().Which.Device.Key.Should().Be("dev1");
        Warnings().Should().ContainSingle().Which.Should().Contain("processor-level feature; its devices list is ignored");
    }

    [Fact]
    public void AnUnknownFeatureName_IsIgnored_AndLogged()
    {
        var controller = Controller(Config(("no-such-feature", new[] { "dev1" }), ("reading", new[] { "dev1" })),
            new ReadingDevice("dev1"));

        controller.EnabledFeatureKeys.Should().Equal("reading");
        controller.Features.Should().ContainSingle();
        Warnings().Should().ContainSingle().Which.Should().Contain("\"no-such-feature\" in the iotnative features does not exist");
    }

    [Fact]
    public void TheShippedRegistry_OnlyDebugLevelAndIdentityAreProcessorLevel()
    {
        IotFeatureFactoryRegistry.Entries.Where(e => !e.DeviceScoped).Select(e => e.FeatureKey)
            .Should().Equal(DebugLevelFeature.FeatureName, IdentityFeature.FeatureName);
    }

    [Fact]
    public void AFeatureTheDeviceDoesNotQualifyFor_IsSkipped()
    {
        var controller = IotTest.Controller(new FakeSink(), new[] { IotTest.Config("plain", null) });

        controller.AddFeaturesForDevice(new PlainDevice("plain"));

        controller.Features.Should().BeEmpty();
    }

    [Fact]
    public void AddingTheSameDeviceTwice_CreatesEachFeatureOnce()
    {
        var (controller, device) = Create("reading");

        controller.AddFeaturesForDevice(device);

        controller.Features.Should().ContainSingle();
    }

    [Fact]
    public void AFeatureKeyRegisteredTwice_IsRefused()
    {
        var act = () => IotTest.Controller(new FakeSink(), Array.Empty<Core.Config.DeviceConfig>(),
            new[] { IotTest.ReadingEntry, IotTest.ReadingEntry });

        act.Should().Throw<ArgumentException>().WithMessage("*reading*more than once*");
    }

    [Fact]
    public void TwoFeaturesClaimingTheSameSectionOfAShadow_OnlyTheFirstIsAdded()
    {
        var rival = new IotFeatureFactoryEntry(typeof(ITestReading), "rival", d => new ReadingStateFeature(d, "rival", "readings"),
            shadow: IotShadow.NativeDevice, sectionKey: "readings");
        var controller = IotTest.Controller(new FakeSink(), new[] { IotTest.Config("dev1", null) },
            new[] { IotTest.ReadingEntry, rival });

        controller.AddFeaturesForDevice(new ReadingDevice("dev1"));

        controller.Features.Should().ContainSingle().Which.FeatureKey.Should().Be("reading");
    }

    [Fact]
    public void AFactoryWhoseFeatureKeyDoesNotMatchItsEntry_IsNotAdded()
    {
        var mislabelled = new IotFeatureFactoryEntry(typeof(ITestReading), "other", d => new ReadingStateFeature(d),
            shadow: IotShadow.NativeDevice, sectionKey: "readings");
        var controller = IotTest.Controller(new FakeSink(), new[] { IotTest.Config("dev1", null) },
            new[] { mislabelled });

        controller.AddFeaturesForDevice(new ReadingDevice("dev1"));

        controller.Features.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Reading")]
    [InlineData("my feature")]
    [InlineData("a/b")]
    [InlineData("")]
    public void FeatureKeysMustBeLowerCaseTopicSafeNames(string key)
    {
        var act = () => new IotFeatureFactoryEntry(typeof(ITestReading), key, d => new ReadingStateFeature(d));

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void TheShippedRegistry_HasValidUniqueKeys()
    {
        var keys = IotFeatureFactoryRegistry.Entries.Select(e => e.FeatureKey).ToList();

        keys.Should().OnlyHaveUniqueItems();
        keys.Where(k => !IotLimits.IsValidName(k)).Should().BeEmpty();
    }
}
