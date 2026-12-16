using FluentAssertions;
using System.Collections.Concurrent;
using Newtonsoft.Json.Linq;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.Config;
using PepperDash.Essentials.Iot;

namespace PepperDash.Essentials.Tests.Iot;

/// <summary>A published message as the sink received it.</summary>
internal sealed record Published(string Topic, JObject Payload, int Qos);

/// <summary>Stands in for the MQTT connection: records every publish.</summary>
internal sealed class FakeSink : IIotSink
{
    public string ThingName { get; set; } = "test-ggv2-company-device";
    public bool IsConnected { get; set; }
    public ConcurrentQueue<Published> Sent { get; } = new();

    public ConcurrentQueue<string> Subscriptions { get; } = new();

    public event EventHandler? Connected;
    public event EventHandler<IotInboundMessage>? MessageReceived;

    public void Publish(string topic, string payload, int qos) => Sent.Enqueue(new Published(topic, Parse(payload), qos));

    public void Subscribe(string topic) => Subscriptions.Enqueue(topic);

    /// <summary>Delivers a message as if it arrived on a subscribed topic.</summary>
    public void Receive(string topic, string payload) => MessageReceived?.Invoke(this, new IotInboundMessage(topic, payload));

    /// <summary>Delivers a message on one of the essentials-push shadow topics, e.g. <c>update/delta</c>.</summary>
    public void ReceiveShadow(string suffix, object payload) =>
        Receive($"$aws/things/{ThingName}/shadow/name/essentials-push/{suffix}",
            payload as string ?? Newtonsoft.Json.JsonConvert.SerializeObject(payload));

    /// <summary>Publishes to the essentials-push get topic.</summary>
    public IReadOnlyList<Published> Gets =>
        Sent.Where(p => p.Topic == $"$aws/things/{ThingName}/shadow/name/essentials-push/get").ToList();

    /// <summary>Parses without turning ISO strings into dates, so tests see the payload as sent.</summary>
    private static JObject Parse(string payload) => payload.Length == 0
        ? new JObject()
        : Newtonsoft.Json.JsonConvert.DeserializeObject<JObject>(payload, new Newtonsoft.Json.JsonSerializerSettings { DateParseHandling = Newtonsoft.Json.DateParseHandling.None })!;

    public void Connect()
    {
        IsConnected = true;
        Connected?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<Published> ShadowUpdates =>
        Sent.Where(p => p.Topic == $"$aws/things/{ThingName}/shadow/name/essentials-push/update").ToList();

    /// <summary><c>state.reported</c> of the only shadow update sent.</summary>
    public JObject SingleReported => (JObject)ShadowUpdates.Should().ContainSingle().Subject.Payload["state"]!["reported"]!;
}

/// <summary>A device interface a test feature reports.</summary>
internal interface ITestReading
{
    int Reading { get; }
    string? Label { get; }
    event EventHandler ReadingChanged;
}

/// <summary>A device interface a test event feature reports.</summary>
internal interface ITestButton
{
    event EventHandler<string> Pressed;
}

internal sealed class ReadingDevice : EssentialsDevice, ITestReading, ITestButton
{
    public ReadingDevice(string key) : base(key, key) { }

    public int Reading { get; private set; }
    public string? Label { get; private set; }
    public event EventHandler? ReadingChanged;
    public event EventHandler<string>? Pressed;

    public void Set(int reading, string? label = "label")
    {
        Reading = reading;
        Label = label;
        ReadingChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Press(string button) => Pressed?.Invoke(this, button);
}

/// <summary>A device with none of the test interfaces.</summary>
internal sealed class PlainDevice : EssentialsDevice
{
    public PlainDevice(string key) : base(key, key) { }
}

internal sealed class ReadingState
{
    [Newtonsoft.Json.JsonProperty("reading")]
    public int Reading { get; set; }

    [Newtonsoft.Json.JsonProperty("label")]
    public string? Label { get; set; }

    [Newtonsoft.Json.JsonProperty("detail")]
    public ReadingDetail? Detail { get; set; }
}

internal sealed class ReadingDetail
{
    [Newtonsoft.Json.JsonProperty("unit")]
    public string? Unit { get; set; }

    [Newtonsoft.Json.JsonProperty("source")]
    public string? Source { get; set; }
}

/// <summary>Test state feature: the device's reading under <c>readings.{deviceKey}</c>. Negative readings are invalid.</summary>
internal sealed class ReadingStateFeature : IotStateFeature<ReadingState>
{
    public const string FeatureName = "reading";
    private readonly ITestReading _device;

    /// <summary>Lets a test report a state directly, including one the device could not produce.</summary>
    public Func<ReadingState>? Override { get; set; }

    public ReadingStateFeature(EssentialsDevice device, string featureKey = FeatureName, string sectionKey = "readings")
        : base(featureKey, IotShadow.EssentialsPush, sectionKey, device)
    {
        _device = (ITestReading)device;
    }

    protected override void Start() => _device.ReadingChanged += (s, e) => ReportState(GetCurrentState());

    protected override ReadingState GetCurrentState() =>
        Override?.Invoke() ?? new ReadingState { Reading = _device.Reading, Label = _device.Label };

    protected override IEnumerable<string> Validate(ReadingState state)
    {
        if (state.Reading < 0) yield return "reading must not be negative";
    }

    public void Report(ReadingState state) => ReportState(state);
}

internal sealed class PressedData
{
    [Newtonsoft.Json.JsonProperty("button")]
    public string? Button { get; set; }
}

/// <summary>Test event feature: <c>button.pressed</c>. An empty button name is invalid.</summary>
internal sealed class ButtonEventFeature : IotEventFeature
{
    public const string FeatureName = "button";

    public static readonly IotEventDefinition<PressedData> PressedEvent = new(
        "pressed", "1.0", d => string.IsNullOrEmpty(d.Button) ? new[] { "button is required" } : Array.Empty<string>());

    private readonly ITestButton _device;

    public ButtonEventFeature(EssentialsDevice device) : base(FeatureName, device)
    {
        _device = (ITestButton)device;
    }

    protected override void Start() => _device.Pressed += (s, button) => PublishEvent(PressedEvent, new PressedData { Button = button });

    public void Publish(PressedData data, string? correlationId = null) => PublishEvent(PressedEvent, data, correlationId);
}

/// <summary>A device interface a test desired feature controls.</summary>
internal interface ITestLevel
{
    int Level { get; }
    string? Mode { get; }
    void SetLevel(int level, string? mode);
}

internal sealed class LevelDevice : EssentialsDevice, ITestLevel
{
    public LevelDevice(string key) : base(key, key) { }

    public int Level { get; private set; } = 10;
    public string? Mode { get; private set; } = "auto";
    public int Applied { get; private set; }

    public void SetLevel(int level, string? mode)
    {
        Level = level;
        Mode = mode;
        Applied++;
    }
}

internal sealed class LevelEntry
{
    [Newtonsoft.Json.JsonProperty("level")]
    public int? Level { get; set; }

    [Newtonsoft.Json.JsonProperty("mode")]
    public string? Mode { get; set; }
}

/// <summary>
/// Test desired feature: Portal sets <c>levels.{deviceKey}</c>; levels outside 0-100 are invalid. Fields Portal did
/// not set stay as they are.
/// </summary>
internal sealed class LevelDesiredFeature : IotDesiredFeature<LevelEntry>
{
    public const string FeatureName = "level";
    private readonly ITestLevel _device;

    public List<LevelEntry> Received { get; } = new();

    public LevelDesiredFeature(EssentialsDevice device) : base(FeatureName, IotShadow.EssentialsPush, "levels", device)
    {
        _device = (ITestLevel)device;
    }

    protected override void Start() { }

    protected override LevelEntry GetCurrentState() => new() { Level = _device.Level, Mode = _device.Mode };

    protected override IEnumerable<string> Validate(LevelEntry entry)
    {
        if (entry.Level is < 0 or > 100) yield return "level must be 0 to 100";
    }

    protected override void Apply(LevelEntry desired)
    {
        Received.Add(desired);
        _device.SetLevel(desired.Level ?? _device.Level, desired.Mode ?? _device.Mode);
    }
}

internal static class IotTest
{
    public static readonly IotFeatureFactoryEntry LevelEntry =
        new(typeof(ITestLevel), LevelDesiredFeature.FeatureName, d => new LevelDesiredFeature(d),
            shadow: IotShadow.EssentialsPush, sectionKey: "levels");

    public static readonly IotFeatureFactoryEntry ReadingEntry =
        new(typeof(ITestReading), ReadingStateFeature.FeatureName, d => new ReadingStateFeature(d),
            shadow: IotShadow.EssentialsPush, sectionKey: "readings");

    public static readonly IotFeatureFactoryEntry ButtonEntry =
        new(typeof(ITestButton), ButtonEventFeature.FeatureName, d => new ButtonEventFeature(d));

    public static readonly DateTime Now = new(2026, 12, 2, 15, 4, 5, 678, DateTimeKind.Utc);

    /// <summary>
    /// A device's config entry. <paramref name="iot"/> is ignored: devices have no IoT setting of their own; what is
    /// reported is set only in the iotpush config's <c>features</c>.
    /// </summary>
    public static DeviceConfig Config(string key, object? iot) => new()
    {
        Key = key,
        Name = key,
        Type = "test",
        Properties = new JObject(),
    };

    /// <summary>
    /// An iotpush config that switches on <paramref name="features"/>; each device-level one lists
    /// <paramref name="devices"/>.
    /// </summary>
    public static IotPushConfig Features(IEnumerable<string> features, IEnumerable<string> devices) => new()
    {
        Features = features.ToDictionary(f => f, f => new IotFeatureSettings { Devices = devices.ToList() }),
    };

    /// <summary>
    /// A controller over a fake sink. With no <paramref name="config"/>, every feature in <paramref name="features"/>
    /// (by default every one in <paramref name="entries"/>) is switched on, and each device-level one lists every
    /// device in <paramref name="configs"/>. A <paramref name="config"/> given is used as it is.
    /// </summary>
    public static IotFeatureController Controller(
        FakeSink sink,
        IEnumerable<DeviceConfig> configs,
        IEnumerable<IotFeatureFactoryEntry>? entries = null,
        TimeSpan? coalesceWindow = null,
        IEnumerable<string>? features = null,
        IotPushConfig? config = null)
    {
        var keys = configs.Select(c => c.Key).ToList();
        var registry = (entries ?? new[] { ReadingEntry, ButtonEntry }).ToList();
        if (config == null)
        {
            config = new IotPushConfig();
            config.Features = (features ?? registry.Select(e => e.FeatureKey)).Distinct().ToDictionary(
                f => f,
                f => new IotFeatureSettings
                {
                    Devices = registry.Any(e => e.FeatureKey == f && !e.DeviceScoped) ? null : keys.ToList(),
                });
        }

        return new IotFeatureController(
            "iot",
            sink,
            config,
            registry,
            coalesceWindow ?? TimeSpan.FromHours(1),
            () => Now,
            handle => handle());
    }
}
