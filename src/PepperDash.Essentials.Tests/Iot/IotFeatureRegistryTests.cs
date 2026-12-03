using FluentAssertions;
using PepperDash.Essentials.Iot;
using Xunit;

namespace PepperDash.Essentials.Tests.Iot;

/// <summary>
/// A device gets a feature only when its config enables IoT, lists that feature, and the device implements the
/// feature's interface. Nothing is reported by default.
/// </summary>
public class IotFeatureRegistryTests
{
    private static (IotFeatureController controller, ReadingDevice device) Create(object? iot)
    {
        var device = new ReadingDevice("dev1");
        var controller = IotTest.Controller(new FakeSink(), new[] { IotTest.Config("dev1", iot) });
        controller.AddFeaturesForDevice(device);
        return (controller, device);
    }

    [Fact]
    public void ADeviceWithNoIotConfig_GetsNoFeatures()
    {
        Create(iot: null).controller.Features.Should().BeEmpty();
    }

    [Fact]
    public void ADeviceThatListsFeaturesButIsNotEnabled_GetsNoFeatures()
    {
        Create(new { enabled = false, features = new[] { "reading", "button" } }).controller.Features.Should().BeEmpty();
    }

    [Fact]
    public void AnEnabledDevice_GetsOnlyTheFeaturesItLists()
    {
        var features = Create(IotTest.OptIn("reading")).controller.Features;

        features.Should().ContainSingle().Which.Should().BeOfType<ReadingStateFeature>();
    }

    [Fact]
    public void AnEnabledDevice_GetsEveryListedFeatureItQualifiesFor()
    {
        var features = Create(IotTest.OptIn("reading", "button")).controller.Features;

        features.Select(f => f.FeatureKey).Should().BeEquivalentTo("reading", "button");
        features.Should().OnlyContain(f => f.Key.StartsWith("dev1-iot-"));
    }

    [Fact]
    public void AListedFeature_IsSkippedWhenTheDeviceDoesNotImplementItsInterface()
    {
        var controller = IotTest.Controller(new FakeSink(), new[] { IotTest.Config("plain", IotTest.OptIn("reading")) });

        controller.AddFeaturesForDevice(new PlainDevice("plain"));

        controller.Features.Should().BeEmpty();
    }

    [Fact]
    public void AnUnknownFeatureName_IsIgnored()
    {
        Create(IotTest.OptIn("no-such-feature")).controller.Features.Should().BeEmpty();
    }

    [Fact]
    public void AddingTheSameDeviceTwice_CreatesEachFeatureOnce()
    {
        var (controller, device) = Create(IotTest.OptIn("reading"));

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
        var rival = new IotFeatureFactoryEntry(typeof(ITestReading), "rival", d => new ReadingStateFeature(d, "rival", "readings"));
        var controller = IotTest.Controller(new FakeSink(), new[] { IotTest.Config("dev1", IotTest.OptIn("reading", "rival")) },
            new[] { IotTest.ReadingEntry, rival });

        controller.AddFeaturesForDevice(new ReadingDevice("dev1"));

        controller.Features.Should().ContainSingle().Which.FeatureKey.Should().Be("reading");
    }

    [Fact]
    public void AFactoryWhoseFeatureKeyDoesNotMatchItsEntry_IsNotAdded()
    {
        var mislabelled = new IotFeatureFactoryEntry(typeof(ITestReading), "other", d => new ReadingStateFeature(d));
        var controller = IotTest.Controller(new FakeSink(), new[] { IotTest.Config("dev1", IotTest.OptIn("other")) },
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
