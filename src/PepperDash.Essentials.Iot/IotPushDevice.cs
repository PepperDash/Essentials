using System;
using System.Collections.Generic;
using System.Linq;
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
/// <remarks>
/// The device certificate, its key and the optional root CA are read only from the encrypted secret store
/// (<see cref="IotCredentials"/>), at program start and by the <c>iotreload</c> console command. When the certificate
/// or key is missing nothing connects.
/// </remarks>
[Description("Connects Essentials to AWS IoT, directly or through a site Greengrass core, and reports opted-in devices")]
[ConfigSnippet(@"{
    ""key"": ""iot"",
    ""name"": ""AWS IoT"",
    ""type"": ""iotpush"",
    ""group"": ""iot"",
    ""properties"": {
        ""thingName"": ""<env>-ggv2-<companyId>-<deviceId>"",
        ""mode"": ""direct"",
        ""endpoint"": ""<prefix>-ats.iot.<region>.amazonaws.com""
    }
}")]
public class IotPushDevice : EssentialsDevice, IIotPushController, IIotSink
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private readonly IotMqttConnection _connection;
    private readonly IotFeatureController _features;
    private readonly Func<string, string> _readSecret;
    private volatile bool _programStopping;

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
    /// <param name="config">Device properties.</param>
    public IotPushDevice(string key, string name, IotPushConfig config)
        : this(key, name, config, () => Global.FilePathPrefix, null, null, IotCredentials.ReadFromSecureStore)
    {
    }

    /// <summary>
    /// For tests: a stand-in MQTT client, delay and secret store.
    /// </summary>
    internal IotPushDevice(
        string key,
        string name,
        IotPushConfig config,
        Func<string> fileFolder,
        Func<IIotMqttClient> createClient,
        Func<TimeSpan, CancellationToken, Task> delay,
        Func<string, string> readSecret)
        : base(key, name)
    {
        _readSecret = readSecret ?? throw new ArgumentNullException(nameof(readSecret));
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

        IotProgramStop.Subscribe(() =>
        {
            _programStopping = true;
            _connection.Stop(StopTimeout);
        });

        IotConsole.AddCommand(s => IotConsole.Respond(Reload()), "iotreload",
            "Re-reads the IoT certificate and key from the secret store and reconnects");
    }

    /// <inheritdoc />
    public void AddFeaturesForDevice(EssentialsDevice device) => _features.AddFeaturesForDevice(device);

    /// <summary>
    /// Starts connecting once every device has been activated and has had its features added.
    /// </summary>
    protected override void Initialize() => StartConnection();

    /// <summary>
    /// Reads the credentials from the secret store and starts connecting. False, with each problem logged, when they
    /// or the config cannot be used; nothing connects then.
    /// </summary>
    internal bool StartConnection() => StartConnection(out _);

    private bool StartConnection(out IReadOnlyList<string> problems)
    {
        var credentials = IotCredentials.Read(_readSecret, out problems);
        if (credentials == null)
        {
            foreach (var problem in problems) this.LogError("IoT credentials: {problem}", problem);
            this.LogError("IoT not connecting: the device certificate and key come only from the {store} store",
                IotCredentials.ProviderKey);
            return false;
        }

        if (!_connection.Start(credentials))
        {
            problems = new[] { "the iotpush config cannot be used; the problems are in the log" };
            return false;
        }

        this.LogInformation("IoT starting: thing {thing}, {endpoint}", ThingName, _connection.Endpoint.Description);
        return true;
    }

    /// <summary>
    /// The <c>iotreload</c> console command: re-reads the credentials from the secret store, drops the connection and
    /// connects again with them. When they cannot be used it stays disconnected. The answer never holds a secret value.
    /// </summary>
    internal string Reload()
    {
        if (_programStopping) return "IoT: the program is stopping; nothing reloaded";

        this.LogInformation("IoT reload: re-reading the certificate and key from the {store} store", IotCredentials.ProviderKey);
        _connection.Stop(StopTimeout);

        if (!StartConnection(out var problems))
            return "IoT: not connecting." + string.Concat(problems.Select(p => Environment.NewLine + "  " + p));

        return $"IoT: certificate and key re-read from the {IotCredentials.ProviderKey} store; connecting to {_connection.Endpoint.Description}";
    }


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
