using System.Collections.Concurrent;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using PepperDash.Core;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.DeviceInfo;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;
using PepperDash.Essentials.Iot;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;
using Debug = PepperDash.Core.Debug;
using static PepperDash.Essentials.Tests.Iot.IotConnectionTest;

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

/// <summary>A room with a communication monitor that also takes session ratings.</summary>
internal sealed class MonitoredRatedRoom : EssentialsDevice, ICommunicationMonitor, IHasSessionFeedback
{
    public MonitoredRatedRoom(string key) : base(key, "Room")
    {
        CommunicationMonitor = new TestMonitor(this);
    }

    public StatusMonitorBase CommunicationMonitor { get; }

    public event EventHandler<SessionFeedbackEventArgs>? SessionFeedbackReceived;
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
/// The <c>comm-status</c> feature: the devices the iotnative config's <c>features.comm-status.devices</c> lists, each under
/// <c>devices.d{n}</c> of the native-device shadow by its position, changes only, and a slot no longer held deleted
/// with a null at connect.
/// </summary>
// Serialized with the other tests that replace the global logger.
[Collection(GlobalRoutingStateCollection.Name)]
public sealed class CommStatusFeatureTests : IDisposable
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private readonly CaptureSink _log = new();
    private DateTime _now = IotTest.Now;

    public CommStatusFeatureTests()
    {
        Debug.UpdateLoggerConfiguration(new LoggerConfiguration().MinimumLevel.Verbose().Enrich.FromLogContext()
            .WriteTo.Sink(_log));
    }

    public void Dispose() => Debug.UpdateLoggerConfiguration(new LoggerConfiguration().MinimumLevel.Verbose());

    private IotFeatureFactoryEntry Entry() => new(
        typeof(ICommunicationMonitor),
        CommStatusFeature.FeatureName,
        (d, config) => CommStatusFeature.Create(d, config, "testtype", () => _now),
        predicate: CommStatusFeature.Qualifies,
        shadow: CommStatusFeature.FeatureShadow,
        sectionKey: CommStatusFeature.Section,
        afterAllDevices: CommStatusFeature.Review);

    private static IotNativeConfig Listing(IEnumerable<string> keys) =>
        IotTest.Features(new[] { CommStatusFeature.FeatureName }, keys);

    /// <summary>
    /// A controller with every device added. <paramref name="listed"/> is <c>features.comm-status.devices</c>; by
    /// default the devices' keys in order. <paramref name="features"/> empty: comm-status is not switched on.
    /// </summary>
    private (FakeSink sink, IotFeatureController controller) Create(
        IEnumerable<EssentialsDevice> devices, object? iot = null, IEnumerable<string>? features = null,
        IEnumerable<string>? listed = null)
    {
        var list = devices.ToList();
        var sink = new FakeSink();
        var config = features != null && !features.Any()
            ? new IotNativeConfig()
            : Listing(listed ?? list.Select(d => d.Key));
        var controller = IotTest.Controller(sink, list.Select(d => IotTest.Config(d.Key, iot)), new[] { Entry() },
            config: config);
        foreach (var device in list) controller.AddFeaturesForDevice(device);
        controller.AllDevicesAdded();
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

    private List<string> Warnings() => _log.Events
        .Where(e => e.Level == LogEventLevel.Warning && (e.MessageTemplate.Text.StartsWith("IoT comm-status")
            || e.RenderMessage().StartsWith("IoT feature \"comm-status\"")))
        .Select(e => e.RenderMessage())
        .ToList();

    private static IEnumerable<string> Slots(JObject reported) =>
        ((JObject)reported["devices"]!).Properties().Select(p => p.Name);

    [Fact]
    public void AtConnect_ADeviceIsReportedInSlotD1_WithKeyStatusOnlineMessageSinceAndIdentity()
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
            {"schemaVersion":"1.0","devices":{"d1":{
              "key":"display-1","name":"Main Display","type":"testtype","status":"ok","online":true,"message":"OK",
              "since":"2026-12-02T15:04:05Z",
              "identity":{"serialNumber":"SN-0001","macAddress":"00:11:22:aa:bb:cc","hostName":"display-host",
                          "ipAddress":"192.0.2.10","firmwareVersion":"1.2.3"}}}}
            """);
    }

    [Fact]
    public void EachListedDevice_IsReportedInTheSlotOfItsPosition_NotInTheOrderDevicesAreAdded()
    {
        var a = new MonitoredDevice("display-1");
        var b = new OnlineOnlyDevice("codec-1");
        var c = new MonitoredDevice("display-2");
        var (sink, _) = Create(new EssentialsDevice[] { a, b, c }, listed: new[] { "codec-1", "display-2", "display-1" });

        sink.Connect();

        var devices = sink.SingleReported["devices"]!;
        devices["d1"]!["key"]!.Value<string>().Should().Be("codec-1");
        devices["d2"]!["key"]!.Value<string>().Should().Be("display-2");
        devices["d3"]!["key"]!.Value<string>().Should().Be("display-1");
        Slots(sink.SingleReported).Should().BeEquivalentTo("d1", "d2", "d3");
        Warnings().Should().BeEmpty();
    }

    [Fact]
    public void ListedKeys_MatchDeviceKeysWithCaseIgnored_AndTheEntryKeepsTheDevicesOwnKey()
    {
        var (sink, _) = Create(new[] { new MonitoredDevice("Display-1") }, listed: new[] { "display-1" });

        sink.Connect();

        sink.SingleReported["devices"]!["d1"]!["key"]!.Value<string>().Should().Be("Display-1");
    }

    [Fact]
    public void ADeviceThatIsNotListed_IsNotReported_AndNothingIsLoggedForIt()
    {
        var listed = new MonitoredDevice("display-1");
        var unlisted = new MonitoredDevice("display-2");
        var (sink, controller) = Create(new[] { listed, unlisted }, listed: new[] { "display-1" });

        sink.Connect();

        controller.Features.Select(f => f.Device).Should().Equal(listed);
        Slots(sink.SingleReported).Should().Equal("d1");
        Warnings().Should().BeEmpty();
    }

    [Fact]
    public void AListedKeyWithNoDevice_LeavesItsSlotEmpty_TheOthersKeepTheirPositions_AndIsLogged()
    {
        var (sink, _) = Create(new[] { new MonitoredDevice("display-1") }, listed: new[] { "missing-1", "display-1" });

        sink.Connect();

        Slots(sink.SingleReported).Should().Equal("d2");
        Warnings().Should().ContainSingle().Which.Should()
            .Contain("\"missing-1\" is not reported and slot \"d1\" stays empty: \"no Essentials device with that key");
    }

    [Fact]
    public void AListedDeviceThatDoesNotQualify_LeavesItsSlotEmpty_AndIsLogged()
    {
        var (sink, _) = Create(new EssentialsDevice[] { new PlainDevice("plain"), new MonitoredDevice("display-1") },
            listed: new[] { "plain", "display-1" });

        sink.Connect();

        Slots(sink.SingleReported).Should().Equal("d2");
        Warnings().Should().ContainSingle().Which.Should()
            .Contain("\"plain\" is not reported and slot \"d1\" stays empty: \"it does not qualify for comm-status");
    }

    [Fact]
    public void AListedKeyWithNoSuchDevice_LeavesItsSlotEmpty_AndIsLogged()
    {
        var (sink, _) = Create(new[] { new MonitoredDevice("display-1") }, listed: new[] { "no-such-device", "display-1" });

        sink.Connect();

        Slots(sink.SingleReported).Should().Equal("d2");
        Warnings().Should().ContainSingle().Which.Should()
            .Contain("\"no-such-device\" is not reported and slot \"d1\" stays empty: \"no Essentials device with that key");
    }

    [Fact]
    public void MoreThanSixteenKeys_TheFirstSixteenAreReported_TheRestIgnored_AndItIsLogged()
    {
        var devices = Enumerable.Range(1, 18).Select(i => new MonitoredDevice($"dev{i}")).ToList();
        var (sink, controller) = Create(devices);

        sink.Connect();

        Slots(sink.SingleReported).Should().BeEquivalentTo(Enumerable.Range(1, 16).Select(i => $"d{i}"));
        sink.SingleReported["devices"]!["d16"]!["key"]!.Value<string>().Should().Be("dev16");
        controller.Features.Should().HaveCount(16);
        Warnings().Should().ContainSingle().Which.Should()
            .Contain("lists 18 devices; only the first 16 are reported").And.Contain("dev17, dev18");
    }

    [Fact]
    public void AKeyListedTwice_IsReportedOnlyInItsFirstSlot_AndTheOtherStaysEmpty()
    {
        var (sink, _) = Create(new[] { new MonitoredDevice("display-1"), new MonitoredDevice("display-2") },
            listed: new[] { "display-1", "display-1", "display-2" });

        sink.Connect();

        Slots(sink.SingleReported).Should().BeEquivalentTo("d1", "d3");
        Warnings().Should().ContainSingle().Which.Should().Contain("\"display-1\" is listed again for slot \"d2\"");
    }

    [Fact]
    public void AnEmptyList_ReportsNoDevice_AndIsLogged()
    {
        var (sink, controller) = Create(new[] { new MonitoredDevice("display-1") }, listed: Array.Empty<string>());

        sink.Connect();

        controller.Features.Should().BeEmpty();
        sink.ShadowUpdates.Should().BeEmpty();
        Warnings().Should().ContainSingle().Which.Should().Contain("lists no device");
    }

    [Theory]
    [InlineData(new[] { "a", "b" }, "b", "d2")]
    [InlineData(new[] { "a", "b" }, "B", "d2")]
    [InlineData(new[] { "a", "b", "a" }, "a", "d1")]
    [InlineData(new[] { "a" }, "c", null)]
    [InlineData(new string[0], "a", null)]
    public void SlotFor_IsTheFirstPosition_CaseIgnored(string[] listed, string key, string? expected)
    {
        CommStatusFeature.SlotFor(listed, key).Should().Be(expected);
    }

    [Fact]
    public void SlotFor_StopsAtSixteen()
    {
        var listed = Enumerable.Range(1, 17).Select(i => $"dev{i}").ToList();

        CommStatusFeature.SlotFor(listed, "dev16").Should().Be("d16");
        CommStatusFeature.SlotFor(listed, "dev17").Should().BeNull();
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

        var entry = sink.SingleReported["devices"]!["d1"]!;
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
            """{"devices":{"d1":{"status":"error","online":false,"since":"2026-12-02T15:09:05Z"}}}""");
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

        ShouldEqual(sink.SingleReported, """{"devices":{"d1":{"message":"Timed out"}}}""");
    }

    [Fact]
    public void ChangesWithinTheWindow_AreSentAsOneUpdate()
    {
        var first = new MonitoredDevice("dev1");
        var second = new MonitoredDevice("dev2");
        var (sink, controller) = Create(new[] { first, second });
        sink.Connect();
        sink.Sent.Clear();

        first.SetStatus(MonitorStatus.InError, "Timed out");
        second.SetStatus(MonitorStatus.InWarning);
        first.SetStatus(MonitorStatus.InError, "Connection refused");
        controller.FlushState();

        var devices = sink.SingleReported["devices"]!;
        devices["d1"]!["message"]!.Value<string>().Should().Be("Connection refused");
        devices["d2"]!["status"]!.Value<string>().Should().Be("warning");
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
            {"schemaVersion":"1.0","devices":{"d1":{
              "key":"codec-1","name":"Room Codec","type":"testtype","status":"STATUS","online":ONLINE,
              "since":"2026-12-02T15:04:05Z"}}}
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

        ShouldEqual(sink.SingleReported, """{"devices":{"d1":{"status":"error","online":false}}}""");
    }

    [Fact]
    public void ADeviceWithoutDeviceInfo_HasNoIdentity()
    {
        var (sink, _) = Create(new OnlineOnlyDevice("codec-1"));

        sink.Connect();

        sink.SingleReported["devices"]!["d1"]!["identity"].Should().BeNull();
    }

    [Fact]
    public void DeviceInfoThatIsAllEmpty_HasNoIdentity()
    {
        var device = new MonitoredDevice("dev1");
        device.SetInfo(new DeviceInfo { SerialNumber = "", HostName = " " });
        var (sink, _) = Create(device);

        sink.Connect();

        sink.SingleReported["devices"]!["d1"]!["identity"].Should().BeNull();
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
            """{"devices":{"d1":{"identity":{"firmwareVersion":"2.0","ipAddress":"192.0.2.10"}}}}""");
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

        ShouldEqual(sink.SingleReported, """{"devices":{"d1":{"identity":null}}}""");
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
    public void AtConnect_ASlotInTheCloudThatNoDeviceHolds_IsDeletedWithANull_OtherSectionsAreLeftAlone()
    {
        var (sink, _) = Create(new MonitoredDevice("dev1"));
        sink.Connect();
        sink.Sent.Clear();

        ReceiveReported(sink, new
        {
            schemaVersion = "1.0",
            devices = new { d1 = new { key = "dev1", status = "ok" }, d2 = new { key = "gone", status = "error" } },
            other = new { d2 = new { } },
        });

        ShouldEqual(sink.SingleReported, """{"devices":{"d2":null}}""");
    }

    [Fact]
    public void AtConnect_AnOldEntryKeyedByDeviceKey_IsDeletedWithANull()
    {
        var (sink, _) = Create(new MonitoredDevice("dev1"));
        sink.Connect();
        sink.Sent.Clear();

        ReceiveReported(sink, new { devices = new { d1 = new { key = "dev1" }, dev1 = new { status = "ok" } } });

        ShouldEqual(sink.SingleReported, """{"devices":{"dev1":null}}""");
    }

    [Fact]
    public void AtConnect_FieldsASlotsEarlierDeviceLeft_ThatItsDeviceNowLacks_AreDeletedWithANull()
    {
        var (sink, _) = Create(new OnlineOnlyDevice("codec-1"));
        sink.Connect();
        sink.Sent.Clear();

        ReceiveReported(sink, new
        {
            devices = new
            {
                d1 = new
                {
                    key = "codec-1", name = "Room Codec", type = "testtype", status = "error", online = false,
                    since = "2026-12-02T15:04:05Z", message = "Timed out",
                    identity = new { serialNumber = "SN-OLD" },
                },
            },
        });

        ShouldEqual(sink.SingleReported, """{"devices":{"d1":{"message":null,"identity":null}}}""");
    }

    [Fact]
    public void AtConnect_ACloudCopyWithNothingStale_SendsNothing()
    {
        var (sink, _) = Create(new MonitoredDevice("dev1"));
        sink.Connect();
        sink.Sent.Clear();

        ReceiveReported(sink, new { devices = new { d1 = new { status = "ok" } } });

        sink.Sent.Should().BeEmpty();
    }

    [Fact]
    public void ADeviceTakenOffTheList_IsNotReported_AndItsOldSlotIsDeleted()
    {
        var reported = new MonitoredDevice("dev1");
        var optedOut = new MonitoredDevice("dev2");
        var sink = new FakeSink();
        var controller = IotTest.Controller(sink,
            new[] { IotTest.Config("dev1", null), IotTest.Config("dev2", null) }, new[] { Entry() },
            config: Listing(new[] { "dev1" }));
        controller.AddFeaturesForDevice(reported);
        controller.AddFeaturesForDevice(optedOut);

        sink.Connect();
        Slots(sink.SingleReported).Should().Equal("d1");
        sink.Sent.Clear();

        ReceiveReported(sink, new { devices = new { d1 = new { }, d2 = new { } } });

        ShouldEqual(sink.SingleReported, """{"devices":{"d2":null}}""");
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

        ReceiveReported(sink, new { devices = new { d1 = new { } } });

        controller.Features.Should().BeEmpty();
        ShouldEqual(sink.SingleReported, """{"devices":null}""");
        Warnings().Should().BeEmpty("the list is checked only when the feature is on");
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
    public void TheIotnativeDevice_HandsItsCommStatusDevicesToTheShippedFeature()
    {
        var config = Direct();
        config.Features = new Dictionary<string, IotFeatureSettings>
        {
            [CommStatusFeature.FeatureName] = new() { Devices = new List<string> { "codec-1", "display-1" } },
        };
        var iot = new IotNativeDevice("iot", "AWS IoT", config, () => null!, new FakeBroker().Create,
            (d, t) => Task.CompletedTask, new Secrets().Read);

        iot.AddFeaturesForDevice(new MonitoredDevice("display-1"));
        iot.AddFeaturesForDevice(new MonitoredDevice("display-2"));

        iot.Features!.Features.OfType<CommStatusFeature>().Select(f => (f.Device.Key, f.EntryKey))
            .Should().Equal(("display-1", "d2"));
        iot.Features.Dispose();
    }

    [Fact]
    public void TheIotnativeDevice_GivesEachDeviceOnlyTheShippedFeaturesItIsListedFor()
    {
        var config = Direct();
        config.Features = new Dictionary<string, IotFeatureSettings>
        {
            [CommStatusFeature.FeatureName] = new() { Devices = new List<string> { "room-1", "room-2" } },
            [RatingFeature.FeatureName] = new() { Devices = new List<string> { "room-2" } },
        };
        var iot = new IotNativeDevice("iot", "AWS IoT", config, () => null!, new FakeBroker().Create,
            (d, t) => Task.CompletedTask, new Secrets().Read);

        iot.AddFeaturesForDevice(new MonitoredRatedRoom("room-1"));
        iot.AddFeaturesForDevice(new MonitoredRatedRoom("room-2"));
        iot.AddFeaturesForDevice(new MonitoredRatedRoom("room-3"));

        iot.Features!.Features.Select(f => (f.Device.Key, f.FeatureKey)).Should().BeEquivalentTo(new[]
        {
            ("room-1", CommStatusFeature.FeatureName),
            ("room-2", CommStatusFeature.FeatureName),
            ("room-2", RatingFeature.FeatureName),
        });
        iot.Features.Dispose();
    }

    [Fact]
    public void TheShippedRegistry_HasCommStatus_ForListedDevicesWithACommMonitorOrIOnline()
    {
        var entry = IotFeatureFactoryRegistry.Entries.Should()
            .ContainSingle(e => e.FeatureKey == "comm-status").Subject;

        entry.Matches(new MonitoredDevice("a")).Should().BeTrue();
        entry.Matches(new OnlineOnlyDevice("b")).Should().BeTrue();
        entry.Matches(new PlainDevice("c")).Should().BeFalse();
        entry.AfterAllDevices.Should().NotBeNull();

        var config = Listing(new[] { "x", "d" });
        var feature = entry.Factory(new OnlineOnlyDevice("d"), config).Should().BeOfType<CommStatusFeature>().Subject;
        feature.Shadow.Should().Be(IotShadow.NativeDevice);
        feature.SectionKey.Should().Be("devices");
        feature.EntryKey.Should().Be("d2");

        entry.Factory(new OnlineOnlyDevice("unlisted"), config).Should().BeNull();
    }
}
