using System;
using System.Threading;
using System.Threading.Tasks;
using PepperDash.Core.Logging;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// The <c>iotpush</c> device: the program's one connection to AWS IoT, as the processor's thing, straight to AWS IoT
/// Core (<c>direct</c>) or through the site Greengrass core (<c>core</c>). MQTT 3.1.1, TLS 1.2 with the device
/// certificate, client ID = thing name, QoS 1, reconnects with backoff. Devices opted in through
/// <c>properties.iot</c> are reported through the features they qualify for; nothing else can publish.
/// </summary>
[Description("Connects Essentials to AWS IoT, directly or through a site Greengrass core, and reports opted-in devices")]
[ConfigSnippet(@"{
    ""key"": ""iot"",
    ""name"": ""AWS IoT"",
    ""type"": ""iotpush"",
    ""group"": ""iot"",
    ""properties"": {
        ""thingName"": ""<env>-ggv2-<companyId>-<deviceId>"",
        ""mode"": ""direct"",
        ""endpoint"": ""<prefix>-ats.iot.<region>.amazonaws.com"",
        ""certificate"": { ""secret"": { ""provider"": ""CrestronSecureSecrets"", ""key"": ""iot.device.cert"" } },
        ""privateKey"": { ""secret"": { ""provider"": ""CrestronSecureSecrets"", ""key"": ""iot.device.key"" } },
        ""rootCa"": { ""secret"": { ""provider"": ""CrestronSecureSecrets"", ""key"": ""iot.rootca"" } }
    }
}")]
public class IotPushDevice : EssentialsDevice, IIotPushController, IIotSink
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private readonly IotMqttConnection _connection;
    private readonly IotFeatureController _features;

    /// <summary>
    /// The processor's AWS IoT thing name; also the MQTT client ID.
    /// </summary>
    public string ThingName => _connection.ThingName;

    /// <summary>
    /// Whether the connection to AWS IoT (direct or through the core) is up.
    /// </summary>
    public bool IsConnected => _connection.IsConnected;

    /// <summary>
    /// Whether the connection to AWS IoT is up, as a feedback.
    /// </summary>
    public BoolFeedback IsConnectedFeedback { get; }

    /// <summary>
    /// Raised each time the connection comes up. Every opted-in state is sent in full at this point.
    /// </summary>
    public event EventHandler Connected;

    /// <summary>
    /// Raised each time an established connection goes down, including when the program stops.
    /// </summary>
    public event EventHandler Disconnected;

    /// <param name="key">Device key.</param>
    /// <param name="name">Device name.</param>
    /// <param name="config">Device properties, with secret references already replaced by their values.</param>
    public IotPushDevice(string key, string name, IotPushConfig config)
        : this(key, name, config, () => Global.FilePathPrefix, null, null)
    {
    }

    /// <summary>
    /// For tests: a stand-in MQTT client and delay.
    /// </summary>
    internal IotPushDevice(
        string key,
        string name,
        IotPushConfig config,
        Func<string> fileFolder,
        Func<IIotMqttClient> createClient,
        Func<TimeSpan, CancellationToken, Task> delay)
        : base(key, name)
    {
        _connection = new IotMqttConnection(this, config ?? new IotPushConfig(), fileFolder, createClient, delay);
        IsConnectedFeedback = new BoolFeedback("isConnected", () => _connection.IsConnected);

        _connection.Connected += (s, e) =>
        {
            IsConnectedFeedback.FireUpdate();
            Connected?.Invoke(this, EventArgs.Empty);
        };
        _connection.Disconnected += (s, e) =>
        {
            IsConnectedFeedback.FireUpdate();
            Disconnected?.Invoke(this, EventArgs.Empty);
        };

        // Subscribed after the handlers above, so the feedback is current before the full report goes out.
        _features = new IotFeatureController(key, this);

        IotProgramStop.Subscribe(() => _connection.Stop(StopTimeout));
    }

    /// <inheritdoc />
    public void AddFeaturesForDevice(EssentialsDevice device) => _features.AddFeaturesForDevice(device);

    /// <summary>
    /// Starts connecting once every device has been activated and has had its features added.
    /// </summary>
    protected override void Initialize()
    {
        if (_connection.Start())
            this.LogInformation("IoT starting: thing {thing}, {endpoint}", ThingName, _connection.Endpoint.Description);
    }

    /// <summary>
    /// For tests: start without waiting for every device to activate.
    /// </summary>
    internal bool StartConnection() => _connection.Start();

    /// <summary>
    /// For tests: stop and wait for the disconnect.
    /// </summary>
    internal void StopConnection() => _connection.Stop(StopTimeout);

    void IIotSink.Publish(string topic, string payload, int qos) => _connection.Publish(topic, payload, qos);

    void IIotSink.Subscribe(string topic) => _connection.Subscribe(topic);

    event EventHandler<IotInboundMessage> IIotSink.MessageReceived
    {
        add => _connection.MessageReceived += value;
        remove => _connection.MessageReceived -= value;
    }
}
