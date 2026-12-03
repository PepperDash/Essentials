using FluentAssertions;
using PepperDash.Essentials.Iot;
using Xunit;

namespace PepperDash.Essentials.Tests.Iot;

/// <summary>
/// The processor switches features on with the iotpush <c>features</c> list. A device gets every switched-on feature
/// whose interface it implements, unless its own <c>iot.enabled</c> is false.
/// </summary>
public class IotFeatureRegistryTests
{
    private static (IotFeatureController controller, ReadingDevice device) Create(object? iot, params string[] features)
    {
        var device = new ReadingDevice("dev1");
        var controller = IotTest.Controller(new FakeSink(), new[] { IotTest.Config("dev1", iot) }, features: features);
        controller.AddFeaturesForDevice(device);
        return (controller, device);
    }

    [Fact]
    public void ADeviceWithNoIotSettings_GetsEverySwitchedOnFeatureItQualifiesFor()
    {
        var features = Create(iot: null, "reading", "button").controller.Features;

        features.Select(f => f.FeatureKey).Should().BeEquivalentTo("reading", "button");
        features.Should().OnlyContain(f => f.Key.StartsWith("dev1-iot-"));
    }

    [Fact]
    public void ADeviceWithIotEnabledFalse_GetsNoFeatures()
    {
        Create(IotTest.Off, "reading", "button").controller.Features.Should().BeEmpty();
    }

    [Fact]
    public void ADeviceWithIotEnabledTrue_GetsItsFeatures()
    {
        Create(new { enabled = true }, "reading").controller.Features.Should().ContainSingle();
    }

    [Fact]
    public void OnlyTheFeaturesTheProcessorSwitchesOn_AreCreated()
    {
        var features = Create(iot: null, "reading").controller.Features;

        features.Should().ContainSingle().Which.Should().BeOfType<ReadingStateFeature>();
    }

    [Fact]
    public void AnEmptyFeaturesList_CreatesNothing()
    {
        Create(iot: null).controller.Features.Should().BeEmpty();
    }

    [Fact]
    public void AFeatureTheDeviceDoesNotQualifyFor_IsSkipped()
    {
        var controller = IotTest.Controller(new FakeSink(), new[] { IotTest.Config("plain", null) });

        controller.AddFeaturesForDevice(new PlainDevice("plain"));

        controller.Features.Should().BeEmpty();
    }

    [Fact]
    public void AnUnknownFeatureNameInTheProcessorList_IsIgnored()
    {
        var (controller, _) = Create(iot: null, "no-such-feature", "reading");

        controller.EnabledFeatureKeys.Should().Equal("reading");
        controller.Features.Should().ContainSingle();
    }

    [Fact]
    public void ADevicesOldPerDeviceFeaturesList_IsIgnored()
    {
        Create(new { enabled = true, features = new[] { "button" } }, "reading").controller.Features
            .Should().ContainSingle().Which.FeatureKey.Should().Be("reading");
    }

    [Fact]
    public void AddingTheSameDeviceTwice_CreatesEachFeatureOnce()
    {
        var (controller, device) = Create(iot: null, "reading");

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
            shadow: IotShadow.EssentialsPush, sectionKey: "readings");
        var controller = IotTest.Controller(new FakeSink(), new[] { IotTest.Config("dev1", null) },
            new[] { IotTest.ReadingEntry, rival });

        controller.AddFeaturesForDevice(new ReadingDevice("dev1"));

        controller.Features.Should().ContainSingle().Which.FeatureKey.Should().Be("reading");
    }

    [Fact]
    public void AFactoryWhoseFeatureKeyDoesNotMatchItsEntry_IsNotAdded()
    {
        var mislabelled = new IotFeatureFactoryEntry(typeof(ITestReading), "other", d => new ReadingStateFeature(d),
            shadow: IotShadow.EssentialsPush, sectionKey: "readings");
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
