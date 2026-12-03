using FluentAssertions;
using Newtonsoft.Json.Linq;
using PepperDash.Core;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.DeviceInfo;
using PepperDash.Essentials.Iot;
using Xunit;

namespace PepperDash.Essentials.Tests.Iot;

/// <summary>A communication monitor a test drives directly.</summary>
internal sealed class TestMonitor : StatusMonitorBase
{
    public TestMonitor(IKeyed parent) : base(parent, 5000, 10000) { }

    public void Set(MonitorStatus status) => Status = status;

    public override void Start() { }

    public override void Stop() { }
}

/// <summary>A device with a communication monitor and device info.</summary>
internal sealed class MonitoredDevice : EssentialsDevice, ICommunicationMonitor, IDeviceInfoProvider
{
    private readonly TestMonitor _monitor;

    public MonitoredDevice(string key, string name = "Main Display") : base(key, name)
    {
        _monitor = new TestMonitor(this);
    }

    public StatusMonitorBase CommunicationMonitor => _monitor;

    public DeviceInfo DeviceInfo { get; private set; } = new();

    public event DeviceInfoChangeHandler? DeviceInfoChanged;

    public void UpdateDeviceInfo() { }

    public void SetStatus(MonitorStatus status, string? message = null)
    {
        _monitor.Set(status);
        if (message != null) _monitor.Message = message;
    }

    public void SetInfo(DeviceInfo info)
    {
        DeviceInfo = info;
        DeviceInfoChanged?.Invoke(this, new DeviceInfoEventArgs(info));
    }
}

/// <summary>A device with only <see cref="IOnline"/>.</summary>
internal sealed class OnlineOnlyDevice : EssentialsDevice, IOnline
{
    private bool _online;

    public OnlineOnlyDevice(string key) : base(key, "Room Codec")
    {
        IsOnline = new BoolFeedback(() => _online);
    }

    public BoolFeedback IsOnline { get; }

    public void SetOnline(bool online)
    {
        _online = online;
        IsOnline.FireUpdate();
    }
}

/// <summary>
/// The <c>comm-status</c> feature: each device's communication status and identity under <c>devices.{deviceKey}</c> of
/// the essentials-push shadow, changes only, and a device no longer reported deleted with a null at connect.
/// </summary>
public class CommStatusFeatureTests
{
    private DateTime _now = IotTest.Now;

    private IotFeatureFactoryEntry Entry() => new(
        typeof(ICommunicationMonitor),
        CommStatusFeature.FeatureName,
        d => new CommStatusFeature(d, "testtype", () => _now),
        predicate: CommStatusFeature.Qualifies,
        shadow: CommStatusFeature.FeatureShadow,
        sectionKey: CommStatusFeature.Section);

    private (FakeSink sink, IotFeatureController controller) Create(
        IEnumerable<EssentialsDevice> devices, object? iot = null, IEnumerable<string>? features = null)
    {
        var list = devices.ToList();
        var sink = new FakeSink();
        var controller = IotTest.Controller(sink, list.Select(d => IotTest.Config(d.Key, iot)), new[] { Entry() },
            features: features);
        foreach (var device in list) controller.AddFeaturesForDevice(device);
        return (sink, controller);
    }

    private (FakeSink sink, IotFeatureController controller) Create(EssentialsDevice device) => Create(new[] { device });

    /// <summary>Compares with <paramref name="expected"/> read as sent: dates stay strings.</summary>
    private static void ShouldEqual(JToken actual, string expected)
    {
        var parsed = Newtonsoft.Json.JsonConvert.DeserializeObject<JObject>(expected,
            new Newtonsoft.Json.JsonSerializerSettings { DateParseHandling = Newtonsoft.Json.DateParseHandling.None });
        JToken.DeepEquals(actual, parsed).Should().BeTrue(actual.ToString());
    }

    private static void ReceiveReported(FakeSink sink, object reported) =>
        sink.ReceiveShadow("get/accepted", new { state = new { reported } });

    [Fact]
    public void AtConnect_ADeviceIsReportedUnderDevices_WithStatusOnlineMessageSinceAndIdentity()
    {
        var device = new MonitoredDevice("display-1");
        device.SetStatus(MonitorStatus.IsOk, "OK");
        device.SetInfo(new DeviceInfo
        {
            SerialNumber = "SN-0001",
            MacAddress = "00-11-22-AA-BB-CC",
            HostName = "display-host",
            IpAddress = "192.0.2.10",
            FirmwareVersion = "1.2.3",
        });
        var (sink, _) = Create(device);

        sink.Connect();

        ShouldEqual(sink.SingleReported, """
            {"schemaVersion":"1.0","devices":{"display-1":{
              "name":"Main Display","type":"testtype","status":"ok","online":true,"message":"OK","since":"2026-12-02T15:04:05Z",
              "identity":{"serialNumber":"SN-0001","macAddress":"00:11:22:aa:bb:cc","hostName":"display-host",
                          "ipAddress":"192.0.2.10","firmwareVersion":"1.2.3"}}}}
            """);
    }

    [Theory]
    [InlineData(MonitorStatus.IsOk, "ok", true)]
    [InlineData(MonitorStatus.InWarning, "warning", false)]
    [InlineData(MonitorStatus.InError, "error", false)]
    [InlineData(MonitorStatus.StatusUnknown, "unknown", false)]
    public void TheMonitorStatus_MapsToTheSpecStatus(MonitorStatus status, string expected, bool online)
    {
        var device = new MonitoredDevice("dev1");
        device.SetStatus(status);
        var (sink, _) = Create(device);

        sink.Connect();

        var entry = sink.SingleReported["devices"]!["dev1"]!;
        entry["status"]!.Value<string>().Should().Be(expected);
        entry["online"]!.Value<bool>().Should().Be(online);
    }

    [Fact]
    public void AStatusChange_SendsOnlyStatusOnlineAndSince()
    {
        var device = new MonitoredDevice("dev1");
        device.SetStatus(MonitorStatus.IsOk, "OK");
        var (sink, controller) = Create(device);
        sink.Connect();
        sink.Sent.Clear();

        _now = _now.AddMinutes(5);
        device.SetStatus(MonitorStatus.InError);
        controller.FlushState();

        ShouldEqual(sink.SingleReported,
            """{"devices":{"dev1":{"status":"error","online":false,"since":"2026-12-02T15:09:05Z"}}}""");
    }

    [Fact]
    public void AMessageChange_KeepsSince()
    {
        var device = new MonitoredDevice("dev1");
        device.SetStatus(MonitorStatus.InError, "Connection refused");
        var (sink, controller) = Create(device);
        sink.Connect();
        sink.Sent.Clear();

        _now = _now.AddMinutes(5);
        device.SetStatus(MonitorStatus.InError, "Timed out");
        controller.FlushState();

        ShouldEqual(sink.SingleReported, """{"devices":{"dev1":{"message":"Timed out"}}}""");
    }

    [Theory]
    [InlineData(true, "ok")]
    [InlineData(false, "error")]
    public void ADeviceWithOnlyIOnline_IsOkWhenOnlineAndErrorWhenOffline(bool online, string status)
    {
        var device = new OnlineOnlyDevice("codec-1");
        device.SetOnline(online);
        var (sink, _) = Create(device);

        sink.Connect();

        ShouldEqual(sink.SingleReported, """
            {"schemaVersion":"1.0","devices":{"codec-1":{
              "name":"Room Codec","type":"testtype","status":"STATUS","online":ONLINE,"since":"2026-12-02T15:04:05Z"}}}
            """.Replace("STATUS", status).Replace("ONLINE", online ? "true" : "false"));
    }

    [Fact]
    public void ADeviceWithOnlyIOnline_GoingOffline_SendsTheChange()
    {
        var device = new OnlineOnlyDevice("codec-1");
        device.SetOnline(true);
        var (sink, controller) = Create(device);
        sink.Connect();
        sink.Sent.Clear();

        device.SetOnline(false);
        controller.FlushState();

        ShouldEqual(sink.SingleReported, """{"devices":{"codec-1":{"status":"error","online":false}}}""");
    }

    [Fact]
    public void ADeviceWithoutDeviceInfo_HasNoIdentity()
    {
        var (sink, _) = Create(new OnlineOnlyDevice("codec-1"));

        sink.Connect();

        sink.SingleReported["devices"]!["codec-1"]!["identity"].Should().BeNull();
    }

    [Fact]
    public void DeviceInfoThatIsAllEmpty_HasNoIdentity()
    {
        var device = new MonitoredDevice("dev1");
        device.SetInfo(new DeviceInfo { SerialNumber = "", HostName = " " });
        var (sink, _) = Create(device);

        sink.Connect();

        sink.SingleReported["devices"]!["dev1"]!["identity"].Should().BeNull();
    }

    [Fact]
    public void ADeviceInfoChange_SendsOnlyTheIdentityFieldsThatChanged()
    {
        var device = new MonitoredDevice("dev1");
        device.SetInfo(new DeviceInfo { SerialNumber = "SN-0001", FirmwareVersion = "1.0" });
        var (sink, controller) = Create(device);
        sink.Connect();
        sink.Sent.Clear();

        device.SetInfo(new DeviceInfo { SerialNumber = "SN-0001", FirmwareVersion = "2.0", IpAddress = "192.0.2.10" });
        controller.FlushState();

        ShouldEqual(sink.SingleReported,
            """{"devices":{"dev1":{"identity":{"firmwareVersion":"2.0","ipAddress":"192.0.2.10"}}}}""");
    }

    [Fact]
    public void IdentityTheDeviceNoLongerProvides_IsDeletedWithANull()
    {
        var device = new MonitoredDevice("dev1");
        device.SetInfo(new DeviceInfo { SerialNumber = "SN-0001" });
        var (sink, controller) = Create(device);
        sink.Connect();
        sink.Sent.Clear();

        device.SetInfo(new DeviceInfo());
        controller.FlushState();

        ShouldEqual(sink.SingleReported, """{"devices":{"dev1":{"identity":null}}}""");
    }

    [Theory]
    [InlineData("00:11:22:AA:BB:CC", "00:11:22:aa:bb:cc")]
    [InlineData("00-11-22-aa-bb-cc", "00:11:22:aa:bb:cc")]
    [InlineData("0011.22aa.bbcc", "00:11:22:aa:bb:cc")]
    [InlineData("001122AABBCC", "00:11:22:aa:bb:cc")]
    [InlineData("00:11:22:AA:BB", null)]
    [InlineData("not-a-mac-address", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void MacAddresses_AreSentLowerCaseAndColonSeparated_OrLeftOut(string? mac, string? expected)
    {
        CommStatusFeature.NormalizeMac(mac!).Should().Be(expected);
    }

    [Fact]
    public void AtConnect_ADeviceInTheCloudThatIsNoLongerReported_IsDeletedWithANull_OtherSectionsAreLeftAlone()
    {
        var (sink, _) = Create(new MonitoredDevice("dev1"));
        sink.Connect();
        sink.Sent.Clear();

        ReceiveReported(sink, new
        {
            schemaVersion = "1.0",
            devices = new { dev1 = new { status = "ok" }, removed1 = new { status = "error" } },
            other = new { removed1 = new { } },
        });

        ShouldEqual(sink.SingleReported, """{"devices":{"removed1":null}}""");
    }

    [Fact]
    public void AtConnect_ACloudCopyWithNothingStale_SendsNothing()
    {
        var (sink, _) = Create(new MonitoredDevice("dev1"));
        sink.Connect();
        sink.Sent.Clear();

        ReceiveReported(sink, new { devices = new { dev1 = new { status = "ok" } } });

        sink.Sent.Should().BeEmpty();
    }

    [Fact]
    public void ADeviceOptedOut_IsNotReported_AndItsOldEntryIsDeleted()
    {
        var reported = new MonitoredDevice("dev1");
        var optedOut = new MonitoredDevice("dev2");
        var sink = new FakeSink();
        var controller = IotTest.Controller(sink,
            new[] { IotTest.Config("dev1", null), IotTest.Config("dev2", IotTest.Off) }, new[] { Entry() });
        controller.AddFeaturesForDevice(reported);
        controller.AddFeaturesForDevice(optedOut);

        sink.Connect();
        ((JObject)sink.SingleReported["devices"]!).Properties().Select(p => p.Name).Should().Equal("dev1");
        sink.Sent.Clear();

        ReceiveReported(sink, new { devices = new { dev1 = new { }, dev2 = new { } } });

        ShouldEqual(sink.SingleReported, """{"devices":{"dev2":null}}""");
    }

    [Fact]
    public void TheFeatureNotSwitchedOnForTheProcessor_ReportsNothing_AndDeletesItsSectionAtConnect()
    {
        var device = new MonitoredDevice("dev1");
        var (sink, controller) = Create(new[] { device }, features: Array.Empty<string>());

        sink.Connect();
        device.SetStatus(MonitorStatus.InError);
        controller.FlushState();
        sink.Gets.Should().ContainSingle();
        sink.ShadowUpdates.Should().BeEmpty();

        ReceiveReported(sink, new { devices = new { dev1 = new { } } });

        controller.Features.Should().BeEmpty();
        ShouldEqual(sink.SingleReported, """{"devices":null}""");
    }

    [Fact]
    public void ADeviceWithNeitherInterface_GetsNoFeature()
    {
        var (_, controller) = Create(new EssentialsDevice[] { new PlainDevice("plain"), new ReadingDevice("reading") });

        controller.Features.Should().BeEmpty();
    }

    [Fact]
    public void NothingIsEverWrittenAtTheTopOfReported_ExceptTheSchemaVersionAndDevices()
    {
        var monitored = new MonitoredDevice("dev1");
        var online = new OnlineOnlyDevice("dev2");
        var (sink, controller) = Create(new EssentialsDevice[] { monitored, online });

        sink.Connect();
        monitored.SetStatus(MonitorStatus.IsOk, "OK");
        online.SetOnline(true);
        controller.FlushState();
        ReceiveReported(sink, new { devices = new { gone = new { } } });

        sink.ShadowUpdates.Should().HaveCountGreaterThan(2);
        foreach (var update in sink.ShadowUpdates)
        {
            var top = ((JObject)update.Payload["state"]!["reported"]!).Properties().Select(p => p.Name);
            top.Should().BeSubsetOf(new[] { "schemaVersion", "devices" });
            top.Should().NotContain(new[] { "online", "network" }, "Portal reads those as polled liveness");
        }
    }

    [Fact]
    public void TheShippedRegistry_HasCommStatus_ForDevicesWithACommMonitorOrIOnline()
    {
        var entry = IotFeatureFactoryRegistry.Entries.Should()
            .ContainSingle(e => e.FeatureKey == "comm-status").Subject;

        entry.Matches(new MonitoredDevice("a")).Should().BeTrue();
        entry.Matches(new OnlineOnlyDevice("b")).Should().BeTrue();
        entry.Matches(new PlainDevice("c")).Should().BeFalse();

        var feature = entry.Factory(new OnlineOnlyDevice("d")).Should().BeOfType<CommStatusFeature>().Subject;
        feature.Shadow.Should().Be(IotShadow.EssentialsPush);
        feature.SectionKey.Should().Be("devices");
    }
}
