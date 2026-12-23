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
/// IoT is opt-in per processor. With the iotnative device's enabled false, or no iotnative device at all, nothing
/// connects and no feature is created, even for devices its features name, and nothing throws.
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

    [Fact]
    public void IotnativeDisabled_WithFeaturesAndDevicesListed_NothingConnects_NoFeatures_OneInformationLine()
    {
        var broker = new FakeBroker().Succeed();
        var store = new Secrets(rootCa: CaPem);
        var config = new JObject
        {
            ["enabled"] = false,
            ["features"] = new JObject
            {
                ["comm-status"] = new JObject { ["devices"] = new JArray("iot-off-test-dev", "iot-off-test-dev2") },
                ["debug-level"] = new JObject(),
            },
            ["mode"] = "not-a-mode",
        }.ToObject<IotNativeConfig>()!;
        DeviceManager.Initialize(null!);

        var iot = new IotNativeDevice("iot-off-test", "AWS IoT", config, () => null!, broker.Create,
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
    public void NoIotnativeDevice_ActivatingADevice_CreatesNothingAndDoesNotThrow()
    {
        DeviceManager.Initialize(null!);
        DeviceManager.AllDevices.OfType<IIotNativeController>().Should().BeEmpty();
        var device = new ReadingDevice("iot-none-activate");

        var act = () => device.Activate();

        act.Should().NotThrow();
    }
}
