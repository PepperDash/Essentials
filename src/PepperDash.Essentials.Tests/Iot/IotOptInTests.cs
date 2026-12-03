using System.Collections.Concurrent;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using PepperDash.Core;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.Config;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;
using PepperDash.Essentials.Iot;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;
using static PepperDash.Essentials.Tests.Iot.IotConnectionTest;
using Debug = PepperDash.Core.Debug;

namespace PepperDash.Essentials.Tests.Iot;

/// <summary>
/// IoT is opt-in per processor. With the iotpush device's enabled false, or no iotpush device at all, nothing
/// connects and no feature is created, devices that have IoT enabled are skipped with one information line, and
/// nothing throws.
/// </summary>
// Serialized with the other tests that replace the global logger or use DeviceManager.
[Collection(GlobalRoutingStateCollection.Name)]
public sealed class IotOptInTests : IDisposable
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private readonly CaptureSink _log = new();
    private readonly List<IKeyed> _added = new();

    public IotOptInTests()
    {
        Debug.UpdateLoggerConfiguration(new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .Enrich.FromLogContext()
            .WriteTo.Sink(_log));
    }

    public void Dispose()
    {
        foreach (var device in _added) DeviceManager.RemoveDevice(device);
        DeviceManager.Initialize(null!);
        Debug.UpdateLoggerConfiguration(new LoggerConfiguration().MinimumLevel.Verbose());
    }

    private List<LogEvent> Information(string key) =>
        _log.Events
            .Where(e => e.Level == LogEventLevel.Information
                && e.Properties.TryGetValue("Key", out var k) && k.ToString().Trim('"') == key)
            .ToList();

    private void Add(IKeyed device)
    {
        DeviceManager.AddDevice(device);
        _added.Add(device);
    }

    private static DeviceConfig WithIot(string key, object? iot) => IotTest.Config(key, iot);

    [Fact]
    public void IotpushDisabled_WithDevicesThatHaveIotEnabled_NothingConnects_NoFeatures_OneInformationLine()
    {
        var broker = new FakeBroker().Succeed();
        var store = new Secrets(rootCa: CaPem);
        var config = new JObject
        {
            ["enabled"] = false,
            ["features"] = new JArray("reading"),
            ["mode"] = "not-a-mode",
        }.ToObject<IotPushConfig>()!;
        DeviceManager.Initialize(null!);

        var iot = new IotPushDevice("iot-off-test", "AWS IoT", config, () => null!, broker.Create,
            (d, t) => Task.CompletedTask, store.Read);
        var device = new ReadingDevice("iot-off-test-dev");
        Add(iot);
        Add(device);

        var act = () =>
        {
            device.Activate();
            iot.AddFeaturesForDevice(new ReadingDevice("iot-off-test-dev2"));
            iot.StartConnection().Should().BeFalse();
        };

        act.Should().NotThrow();
        iot.Enabled.Should().BeFalse();
        iot.Features.Should().BeNull("no feature controller exists while IoT is off");
        Thread.Sleep(50);
        broker.Attempts.Should().BeEmpty();
        store.Reads.Should().BeEmpty("no secret is read while IoT is off");
        iot.Reload().Should().Be("IoT is off: iot-off-test has enabled false; nothing reloaded");
        Information("iot-off-test").Should().ContainSingle()
            .Which.RenderMessage().Should().Contain("IoT is off for this processor");
    }

    [Fact]
    public void NoIotpushDevice_DevicesThatHaveIotEnabled_AreSkippedWithOneInformationLine()
    {
        IotDeviceSettings.ResetOffLogged();
        var dev1 = new ReadingDevice("iot-none-dev1");
        var dev2 = new ReadingDevice("iot-none-dev2");
        var dev3 = new ReadingDevice("iot-none-dev3");

        var act = () =>
        {
            IotDeviceSettings.NoteNoController(dev3, WithIot("iot-none-dev3", IotTest.Off));
            IotDeviceSettings.NoteNoController(dev1, WithIot("iot-none-dev1", new { enabled = true }));
            IotDeviceSettings.NoteNoController(dev2, WithIot("iot-none-dev2", new { }));
        };

        act.Should().NotThrow();
        var lines = new[] { "iot-none-dev1", "iot-none-dev2", "iot-none-dev3" }.SelectMany(Information).ToList();
        lines.Should().ContainSingle().Which.RenderMessage().Should().Contain("there is no iotpush device");
    }

    [Fact]
    public void NoIotpushDevice_ActivatingADevice_CreatesNothingAndDoesNotThrow()
    {
        DeviceManager.Initialize(null!);
        DeviceManager.AllDevices.OfType<IIotPushController>().Should().BeEmpty();
        var device = new ReadingDevice("iot-none-activate");

        var act = () => device.Activate();

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("{}", true)]
    [InlineData("{\"enabled\":true}", true)]
    [InlineData("{\"enabled\":null}", true)]
    [InlineData("{\"enabled\":false}", false)]
    public void HasIotEnabled_ReadsTheDevicesIotSection(string? iot, bool expected)
    {
        var config = new DeviceConfig
        {
            Key = "d",
            Properties = iot == null ? new JObject() : new JObject { ["iot"] = JObject.Parse(iot) },
        };

        IotDeviceSettings.HasIotEnabled(config).Should().Be(expected);
    }
}
