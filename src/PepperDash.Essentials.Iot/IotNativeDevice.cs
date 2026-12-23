using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PepperDash.Core.Logging;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;
using PdCore = PepperDash.Core.Abstractions;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// The <c>iotnative</c> device: the program's one connection to AWS IoT, as the processor's thing, straight to AWS IoT
/// Core (<c>direct</c>) or through the site Greengrass core, found with Greengrass discovery (<c>discovery</c>) or at a
/// fixed address with a CA file (<c>core</c>, for a processor without internet access, or the bench). MQTT 3.1.1,
/// TLS 1.2 with the device certificate, client ID = thing name, QoS 1, reconnects with backoff. Devices are reported
/// only through the features <c>features</c> names, and a device-level feature only for the device keys it lists;
/// nothing else can publish.
/// </summary>
/// <remarks>
/// With <c>enabled</c> false the device does nothing: no secret is read, nothing connects and no feature is created
/// for any device, whatever the rest of the config holds. Nothing is reported by default: <c>features</c> is the one
/// place that switches a feature on, and for a device-level feature names its devices (no device config changes).
/// The private key is read only from the encrypted secret store; the device certificate and the optional root CA from
/// their files in the program's <c>iot</c> folder first, then the store (<see cref="IotCredentials"/>), at program
/// start and by the <c>iotreload</c> console command. When the certificate or key is missing nothing connects.
/// </remarks>
[Description("Connects Essentials to AWS IoT, directly or through a site Greengrass core, and reports devices through the features switched on")]
[ConfigSnippet(@"{
    ""key"": ""iot"",
    ""name"": ""AWS IoT"",
    ""type"": ""iotnative"",
    ""group"": ""iot"",
    ""properties"": {
        ""enabled"": true,
        ""features"": {
            ""comm-status"": { ""devices"": [] },
            ""debug-level"": {}
        },
        ""thingName"": ""<env>-ggv2-<companyId>-<deviceId>"",
        ""mode"": ""direct"",
        ""endpoint"": ""<prefix>-ats.iot.<region>.amazonaws.com""
    }
}")]
public class IotNativeDevice : EssentialsDevice, IIotNativeController, IIotSink
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private readonly IotMqttConnection _connection;
    private readonly IotFeatureController _features;
    private readonly Func<string, string> _readSecret;
    private readonly Func<string> _fileFolder;
    private readonly bool _enabled;
    private readonly IotNativeConfig _config;
    private volatile bool _programStopping;

    /// <summary>
    /// Whether the last read of the secret store gave a certificate and key that can be used. For <c>iotstatus</c>.
    /// </summary>
    private volatile bool _credentialsLoaded;

    /// <summary>
    /// The credentials last read, for where each came from in <c>iotstatus</c>. Null when they could not be used.
    /// </summary>
    private volatile IotCredentials _credentials;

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
    /// Raised each time the connection comes up. Every state entry is sent in full at this point.
    /// </summary>
    public event EventHandler Connected;

    /// <summary>
    /// Raised each time an established connection goes down, including when the program stops.
    /// </summary>
    public event EventHandler Disconnected;

    /// <param name="key">Device key.</param>
    /// <param name="name">Device name.</param>
    /// <param name="config">Device properties.</param>
    public IotNativeDevice(string key, string name, IotNativeConfig config)
        : this(key, name, config, () => Global.FilePathPrefix, null, null, IotCredentials.ReadFromSecureStore)
    {
    }

    /// <summary>
    /// For tests: a stand-in MQTT client, delay, secret store and discovery.
    /// </summary>
    internal IotNativeDevice(
        string key,
        string name,
        IotNativeConfig config,
        Func<string> fileFolder,
        Func<IIotMqttClient> createClient,
        Func<TimeSpan, CancellationToken, Task> delay,
        Func<string, string> readSecret,
        IIotDiscoveryClient discovery = null)
        : base(key, name)
    {
        _readSecret = readSecret ?? throw new ArgumentNullException(nameof(readSecret));
        _fileFolder = fileFolder ?? (() => null);
        config ??= new IotNativeConfig();
        _enabled = config.Enabled;
        Enabled = _enabled;
        _config = config;
        _connection = new IotMqttConnection(this, config, _fileFolder, createClient, delay, discovery: discovery);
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

        if (_enabled)
        {
            // Subscribed after the handlers above, so the feedback is current before the full report goes out.
            _features = new IotFeatureController(key, this, config);
        }
        else
        {
            this.LogInformation("IoT is off for this processor ({key} has enabled false): nothing connects and no device is reported", key);
        }

        IotProgramStop.Subscribe(() =>
        {
            _programStopping = true;
            _connection.Stop(StopTimeout);
        });

        // iotreload drops and remakes the connection: administrator only. iotstatus only reads: operator.
        IotConsole.AddCommand(s => IotConsole.Respond(Reload()), "iotreload",
            "Re-reads the IoT certificate, key and root CA and reconnects",
            PdCore.ConsoleAccessLevel.AccessAdministrator);
        IotConsole.AddCommand(s => IotConsole.Respond(Status()), "iotstatus",
            "Shows IoT mode, connection, endpoint, credentials, features, counters",
            PdCore.ConsoleAccessLevel.AccessOperator);
    }

    /// <inheritdoc />
    public void AddFeaturesForDevice(EssentialsDevice device) => _features?.AddFeaturesForDevice(device);

    /// <summary>
    /// For tests: the feature controller, null when IoT is off.
    /// </summary>
    internal IotFeatureController Features => _features;

    /// <summary>
    /// Starts connecting once every device has been activated and has had its features added. First runs each
    /// feature's check over the whole program, such as the warnings for listed devices that are not reported.
    /// </summary>
    protected override void Initialize()
    {
        _features?.AllDevicesAdded();
        StartConnection();
    }

    /// <summary>
    /// Reads the credentials from the secret store and starts connecting. False, with each problem logged, when they
    /// or the config cannot be used; nothing connects then.
    /// </summary>
    internal bool StartConnection() => StartConnection(out _);

    private bool StartConnection(out IReadOnlyList<string> problems)
    {
        if (!_enabled)
        {
            problems = new[] { $"IoT is off: {Key} has enabled false" };
            return false;
        }

        var folder = IotCredentials.CertificateFolder(_fileFolder());
        var credentials = IotCredentials.Read(_readSecret, folder, out problems);
        _credentialsLoaded = credentials != null;
        _credentials = credentials;
        if (credentials == null)
        {
            foreach (var problem in problems) this.LogError("IoT credentials: {problem}", problem);
            this.LogError("IoT not connecting: the private key comes only from the {store} store; the device " +
                "certificate and root CA from {folder} first, then the store", IotCredentials.ProviderKey,
                folder ?? "the program's iot folder");
            return false;
        }

        if (!_connection.Start(credentials))
        {
            problems = new[] { "the iotnative config cannot be used; the problems are in the log" };
            return false;
        }

        this.LogInformation("IoT starting: thing {thing}, {endpoint}", ThingName, _connection.TargetDescription);
        return true;
    }

    /// <summary>
    /// The <c>iotreload</c> console command (administrator only): re-reads the credentials, drops the connection and
    /// connects again with them. When they cannot be used it stays disconnected. The answer never holds a secret value.
    /// </summary>
    internal string Reload()
    {
        if (_programStopping) return "IoT: the program is stopping; nothing reloaded";
        if (!_enabled) return $"IoT is off: {Key} has enabled false; nothing reloaded";

        this.LogInformation("IoT reload: re-reading the certificate and key");
        _connection.Stop(StopTimeout);

        if (!StartConnection(out var problems))
            return "IoT: not connecting." + string.Concat(problems.Select(p => Environment.NewLine + "  " + p));

        return $"IoT: certificate and key re-read ({CredentialSources()}); connecting to {_connection.TargetDescription}";
    }

    /// <summary>
    /// The <c>iotstatus</c> console command: mode, connection state, in discovery mode when discovery last ran and what
    /// it gave, the endpoint host and port in use, thing name, whether the certificate and key loaded (yes or no) and
    /// where from, enabled features and counters. Never a secret.
    /// </summary>
    internal string Status()
    {
        var nl = Environment.NewLine;
        if (!_enabled)
            return $"IoT status ({Key}){nl}  IoT is off: enabled is false; nothing connects and no device is reported";

        var state = _connection.IsConnected ? "connected" : _connection.IsRunning ? "connecting" : "not connecting (see the log)";
        var features = _features.EnabledFeatureKeys;
        var counters = _features.Counters;

        // A config that holds a certificate or key shows none of its values: one of them may be the key.
        const string hidden = "not shown: the iotnative config holds a certificate or key (see the log)";
        var holdsCredentials = _config.HoldsCredentials;

        return $"IoT status ({Key}){nl}"
            + $"  Mode:        {_config.ModeName ?? "not valid (see the log)"}{nl}"
            + $"  Connection:  {state}{nl}"
            + (_config.IsDiscoveryMode ? $"  Discovery:   {(holdsCredentials ? hidden : DiscoveryForStatus())}{nl}" : "")
            + $"  Endpoint:    {(holdsCredentials ? hidden : EndpointForStatus())}{nl}"
            + $"  Thing:       {(holdsCredentials ? hidden : ThingName)}{nl}"
            + $"  Credentials: {(_credentialsLoaded ? "yes" : "no")} ({CredentialSources()}){nl}"
            + $"  Features:    {(features.Count == 0 ? "none" : string.Join(", ", features))}{nl}"
            + $"  Connections made:          {_connection.Connections}{nl}"
            + $"  Messages dropped:          {_connection.MessagesDropped} (not connected, or lost with the connection){nl}"
            + $"  Events sent:               {counters.EventsSent}{nl}"
            + $"  Events dropped offline:    {counters.EventsDroppedOffline}{nl}"
            + $"  Shadow updates sent:       {counters.ShadowUpdatesSent}{nl}"
            + $"  Shadow updates rejected:   {counters.ShadowUpdatesRejected}{nl}"
            + $"  Desired applied:           {counters.DesiredApplied}{nl}"
            + $"  Desired rejected:          {counters.DesiredRejected}{nl}"
            + $"  Commands accepted:         {counters.CommandsAccepted}{nl}"
            + $"  Commands rejected:         {counters.CommandsRejected}{nl}"
            + $"  Inbound ignored:           {counters.InboundIgnored}";
    }


    /// <summary>
    /// <c>host:port</c> of the endpoint in use, or the one the config names before the first connection. Says so when
    /// the config cannot be used.
    /// </summary>
    private string EndpointForStatus()
    {
        var endpoint = _connection.Endpoint;
        if (endpoint != null) return $"{endpoint.Host}:{endpoint.Port}";

        if (_config.Validate().Count > 0) return "not set: the iotnative config cannot be used (see the log)";
        if (_config.IsDiscoveryMode) return "none yet: discovery has not given one";

        endpoint = IotEndpoint.From(_config);
        return $"{endpoint.Host}:{endpoint.Port}";
    }

    /// <summary>
    /// Discovery mode: when discovery last ran and what it gave (endpoints and CA count, or why it failed).
    /// </summary>
    private string DiscoveryForStatus()
    {
        var last = _connection.LastDiscovery;
        var api = _config.Validate().Count == 0 ? $" ({IotDiscovery.Host(_config.Region)})" : "";
        return last == null ? $"not run yet{api}" : last + api;
    }

    /// <summary>
    /// Where the key, certificate and root CA came from, or where they are looked for when not loaded. Paths and key
    /// names only.
    /// </summary>
    private string CredentialSources()
    {
        var credentials = _credentials;
        if (credentials == null)
        {
            var folder = IotCredentials.CertificateFolder(_fileFolder()) ?? "the program's iot folder";
            return $"key from the {IotCredentials.ProviderKey} store; certificate and root CA from {folder}, then the store";
        }

        return $"key from the {IotCredentials.ProviderKey} store; certificate from {credentials.CertificateSource}; " +
            $"root CA from {credentials.RootCaSource}";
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
