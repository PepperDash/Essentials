using FluentAssertions;
using Newtonsoft.Json.Linq;
using PepperDash.Essentials.Core.DeviceInfo;
using PepperDash.Essentials.Iot;
using Xunit;
using static PepperDash.Essentials.Tests.Iot.IotConnectionTest;

namespace PepperDash.Essentials.Tests.Iot;

/// <summary>
/// The <c>identity</c> state feature: the processor's own serial number, MAC address, host name and IP address at
/// <c>reported.identity</c> of the native-device shadow, one fixed path on every processor, reported at every connect.
/// </summary>
public sealed class IdentityFeatureTests : IDisposable
{
    private readonly FakeSink _sink = new();
    private readonly IotFeatureController _controller;
    private DeviceInfo _info = new()
    {
        SerialNumber = "1234ABCD",
        MacAddress = "C4.42.68.1A.F9.CB",
        HostName = "RMC4-BENCH",
        IpAddress = "192.0.2.10",
    };

    public IdentityFeatureTests()
    {
        var iot = new IotNativeDevice("iot", "AWS IoT", Direct(), () => null!, new FakeBroker().Create,
            (d, t) => Task.CompletedTask, new Secrets().Read);
        _controller = IotTest.Controller(_sink, new[] { IotTest.Config("iot", null) }, new[] { Entry() });
        _controller.AddFeaturesForDevice(iot);
    }

    public void Dispose() => _controller.Dispose();

    private IotFeatureFactoryEntry Entry() => new(
        typeof(IotNativeDevice),
        IdentityFeature.FeatureName,
        d => new IdentityFeature(d, () => _info),
        predicate: IdentityFeature.Qualifies,
        shadow: IdentityFeature.FeatureShadow,
        sectionKey: IdentityFeature.Section);

    [Fact]
    public void AtConnect_TheProcessorsIdentityIsReportedAtTheFixedPath_WithTheMacNormalized()
    {
        _sink.Connect();

        JToken.DeepEquals(_sink.SingleReported, JObject.Parse(
            """{"schemaVersion":"1.0","identity":{"serialNumber":"1234ABCD","macAddress":"c4:42:68:1a:f9:cb","hostName":"RMC4-BENCH","ipAddress":"192.0.2.10"}}"""))
            .Should().BeTrue(_sink.SingleReported.ToString());
    }

    [Fact]
    public void BlankFields_AreLeftOut()
    {
        _info = new DeviceInfo { IpAddress = "192.0.2.10", SerialNumber = " " };

        _sink.Connect();

        _sink.SingleReported["identity"]!.ToString(Newtonsoft.Json.Formatting.None)
            .Should().Be("""{"ipAddress":"192.0.2.10"}""");
    }

    [Fact]
    public void OnlyTheIotnativeDeviceQualifies()
    {
        IdentityFeature.Qualifies(new IotNativeDevice("iot2", "AWS IoT", Direct(), () => null!, new FakeBroker().Create,
            (d, t) => Task.CompletedTask, new Secrets().Read)).Should().BeTrue();
        new IdentityFeature(new IotNativeDevice("iot3", "AWS IoT", Direct(), () => null!, new FakeBroker().Create,
            (d, t) => Task.CompletedTask, new Secrets().Read)).EntryKey.Should().BeNull();
    }
}
