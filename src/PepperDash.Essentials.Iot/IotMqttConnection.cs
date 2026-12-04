using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using PepperDash.Core;
using PepperDash.Core.Logging;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// The processor's MQTT connection to AWS IoT, as its thing: connects, keeps reconnecting with backoff, subscribes
/// to what the framework asks for at every connect, sends what the framework publishes in the order it was published
/// without blocking the caller, and hands on what arrives on a subscribed topic.
/// </summary>
/// <remarks>
/// A message published while the connection is down is dropped: the framework sends every state feature in full at
/// each connect (on <see cref="Connected"/>), and it drops events itself while <see cref="IsConnected"/> is false.
/// Messages still queued when a connection is lost are dropped too, and counted in the log. An inbound message over
/// <see cref="IotLimits.MaxInboundPayloadBytes"/>, or on a topic not subscribed to, is dropped and logged.
/// </remarks>
internal sealed class IotMqttConnection : IIotSink, IDisposable
{
    /// <summary>
    /// How long one connection attempt may take, TLS included (as the POC).
    /// </summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);

    private readonly IKeyed _log;
    private readonly IotPushConfig _config;
    private readonly Func<string> _fileFolder;
    private readonly Func<IIotMqttClient> _createClient;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<DateTime> _utcNow;
    private readonly IotReconnectBackoff _backoff = new IotReconnectBackoff();
    private CancellationTokenSource _stop = new CancellationTokenSource();
    private readonly ConcurrentQueue<Outgoing> _queue = new ConcurrentQueue<Outgoing>();
    private readonly SemaphoreSlim _queued = new SemaphoreSlim(0);
    private readonly object _startLock = new object();

    /// <summary>
    /// Topics to subscribe to at every connect. Guards <see cref="_isConnected"/> changes against
    /// <see cref="Subscribe"/>, so a topic added while a connection comes up is never missed.
    /// </summary>
    private readonly HashSet<string> _subscriptions = new HashSet<string>(StringComparer.Ordinal);
    private readonly object _subscriptionsLock = new object();

    private Task _run;
    private volatile bool _isConnected;
    private volatile IotCredentials _credentials;
    private long _connections;
    private long _messagesDropped;

    /// <summary>
    /// Connections made since the program started.
    /// </summary>
    public long Connections => Interlocked.Read(ref _connections);

    /// <summary>
    /// Messages dropped because the connection was down when they were published, or was lost before they were sent.
    /// </summary>
    public long MessagesDropped => Interlocked.Read(ref _messagesDropped);

    /// <inheritdoc />
    public string ThingName => _config.ThingName;

    /// <inheritdoc />
    public bool IsConnected => _isConnected;

    /// <inheritdoc />
    public event EventHandler Connected;

    /// <summary>
    /// Raised each time an established connection goes down, including when the program stops.
    /// </summary>
    public event EventHandler Disconnected;

    /// <inheritdoc />
    public event EventHandler<IotInboundMessage> MessageReceived;

    /// <summary>
    /// The endpoint in use, for log lines and status. Null until the config is checked.
    /// </summary>
    public IotEndpoint Endpoint { get; private set; }

    /// <summary>
    /// What the connection goes to, for log lines and console answers: the endpoint's description.
    /// </summary>
    public string TargetDescription => Endpoint?.Description ?? "no endpoint";

    /// <param name="log">Owner of the log lines, the <c>iotpush</c> device.</param>
    /// <param name="config">The device config.</param>
    /// <param name="fileFolder">The program's file folder, for a relative core CA file.</param>
    /// <param name="createClient">Makes the MQTT client for one attempt. Defaults to MQTTnet.</param>
    /// <param name="delay">Waits between attempts. Defaults to <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.</param>
    /// <param name="utcNow">Clock, to time how long a connection lasted. Defaults to <see cref="DateTime.UtcNow"/>.</param>
    public IotMqttConnection(
        IKeyed log,
        IotPushConfig config,
        Func<string> fileFolder,
        Func<IIotMqttClient> createClient = null,
        Func<TimeSpan, CancellationToken, Task> delay = null,
        Func<DateTime> utcNow = null)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _fileFolder = fileFolder ?? (() => null);
        _createClient = createClient ?? (() => new MqttNetClient());
        _delay = delay ?? Task.Delay;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>
    /// Whether the connection is running: connected, or trying to connect.
    /// </summary>
    public bool IsRunning
    {
        get { lock (_startLock) return _run != null; }
    }

    /// <summary>
    /// Checks the config and starts connecting in the background with <paramref name="credentials"/>. False, with
    /// each problem logged, when the config cannot be used or there are no credentials; nothing connects then. Does
    /// nothing when already running.
    /// </summary>
    public bool Start(IotCredentials credentials)
    {
        lock (_startLock)
        {
            if (_run != null) return true;

            if (credentials == null)
            {
                _log.LogError("IoT not connecting: no device certificate and key");
                return false;
            }

            var problems = _config.Validate();
            if (problems.Count > 0)
            {
                foreach (var problem in problems)
                    _log.LogError("IoT config: {problem}", problem);
                _log.LogError("IoT not connecting: fix the iotpush config and restart the program");
                return false;
            }

            Endpoint = IotEndpoint.From(_config);
            _credentials = credentials;
            var stop = _stop.Token;
            _run = Task.Run(() => RunAsync(stop));
            return true;
        }
    }

    /// <summary>
    /// Disconnects and stops reconnecting. Waits up to <paramref name="timeout"/> for the disconnect. <see cref="Start"/>
    /// can be called again afterwards.
    /// </summary>
    public void Stop(TimeSpan timeout)
    {
        Task run;
        CancellationTokenSource stop;
        lock (_startLock)
        {
            run = _run;
            stop = _stop;
            if (!stop.IsCancellationRequested) stop.Cancel();
        }

        try
        {
            run?.Wait(timeout);
        }
        catch (AggregateException)
        {
            // RunAsync logs its own failures.
        }

        lock (_startLock)
        {
            if (_run != run) return;
            _run = null;
            _stop = new CancellationTokenSource();
        }
    }

    /// <summary>
    /// Queues one message and returns. Sent in order by the connection's sender; dropped when not connected.
    /// </summary>
    public void Publish(string topic, string payload, int qos)
    {
        if (!_isConnected)
        {
            Interlocked.Increment(ref _messagesDropped);
            _log.LogDebug("IoT not connected; publish to {topic} dropped", topic);
            return;
        }

        _queue.Enqueue(new Outgoing(topic, payload, qos));
        _queued.Release();
    }

    /// <summary>
    /// Adds a topic to subscribe to at every connect, and subscribes now if connected. Returns at once.
    /// </summary>
    public void Subscribe(string topic)
    {
        if (string.IsNullOrEmpty(topic)) return;

        lock (_subscriptionsLock)
        {
            if (!_subscriptions.Add(topic) || !_isConnected) return;
        }

        _queue.Enqueue(Outgoing.ForSubscribe(topic));
        _queued.Release();
    }

    private async Task RunAsync(CancellationToken stop)
    {
        _log.LogInformation("IoT connecting to {endpoint} as {thing}", Endpoint.Description, _config.ThingName);

        while (!stop.IsCancellationRequested)
        {
            try
            {
                await RunOneConnectionAsync(stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogError("IoT connection to {endpoint} failed: {message}",
                    Endpoint.Description, (ex.InnerException ?? ex).Message);
            }

            if (stop.IsCancellationRequested) break;

            var delay = _backoff.NextDelay();
            _log.LogInformation("IoT reconnecting in {seconds} s", delay.TotalSeconds);

            try
            {
                await _delay(delay, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        _log.LogInformation("IoT connection stopped");
    }

    /// <summary>
    /// Connects once and runs until the connection is lost or the program stops.
    /// </summary>
    private async Task RunOneConnectionAsync(CancellationToken stop)
    {
        var credentials = _credentials;
        using var client = _createClient();
        using var certificate = LoadClientCertificate(credentials.CertificatePem, credentials.PrivateKeyPem);

        var lost = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionLost += (s, reason) => lost.TrySetResult(reason);
        client.MessageReceived += (s, message) => OnMessage(message);

        var options = new IotConnectOptions
        {
            Endpoint = Endpoint,
            ClientId = _config.ThingName,
            ClientCertificate = certificate,
            ServerCaPem = IotEndpoint.ServerCaPem(_config, credentials.RootCaPem, _fileFolder()),
        };

        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            timeout.CancelAfter(ConnectTimeout);
            try
            {
                await client.ConnectAsync(options, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested)
            {
                throw new TimeoutException($"no connection within {ConnectTimeout.TotalSeconds} s");
            }
        }

        // Subscribed before Connected is raised, so replies to what the framework sends from that event arrive.
        List<string> subscribed;
        lock (_subscriptionsLock) subscribed = _subscriptions.ToList();
        if (subscribed.Count > 0) await SubscribeAtConnectAsync(client, subscribed, stop).ConfigureAwait(false);

        var connectedAt = _utcNow();
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stop);

        // Up before Connected is raised: the full report the framework sends from that event goes straight out.
        DropQueued();
        List<string> addedSince;
        lock (_subscriptionsLock)
        {
            _isConnected = true;
            addedSince = _subscriptions.Except(subscribed).ToList();
        }
        foreach (var topic in addedSince) _queue.Enqueue(Outgoing.ForSubscribe(topic));
        if (addedSince.Count > 0) _queued.Release(addedSince.Count);
        Interlocked.Increment(ref _connections);
        var sender = Task.Run(() => SendAsync(client, session.Token));
        _log.LogInformation("IoT connected to {endpoint} as {thing}", Endpoint.Description, _config.ThingName);
        Raise(Connected, nameof(Connected));

        string reason;
        try
        {
            reason = await lost.Task.WaitAsync(stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            reason = "program stopping";
            try
            {
                await client.DisconnectAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.LogDebug("IoT disconnect on stop failed: {message}", ex.Message);
            }
        }

        _isConnected = false;
        session.Cancel();
        try
        {
            await sender.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        var dropped = DropQueued();
        Interlocked.Add(ref _messagesDropped, dropped);
        var upFor = _utcNow() - connectedAt;
        _backoff.ConnectionEnded(upFor);

        _log.LogWarning("IoT disconnected from {endpoint} after {seconds:0} s: {reason}{dropped}",
            Endpoint.Description, upFor.TotalSeconds, reason,
            dropped > 0 ? $"; {dropped} queued message(s) dropped" : "");
        Raise(Disconnected, nameof(Disconnected));
    }

    /// <summary>
    /// Subscribes to every topic at connect. A refusal is logged and the connection carries on: publishing still works.
    /// </summary>
    private async Task SubscribeAtConnectAsync(IIotMqttClient client, IReadOnlyCollection<string> topics, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(ConnectTimeout);
        try
        {
            await client.SubscribeAsync(topics, IotLimits.Qos, timeout.Token).ConfigureAwait(false);
            _log.LogDebug("IoT subscribed to {count} topic(s)", topics.Count);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.LogError("IoT subscribe failed: {message}", ex.Message);
        }
    }

    /// <summary>
    /// Checks an inbound message and hands it on. Runs on the client's receive thread.
    /// </summary>
    private void OnMessage(IotInboundMessage message)
    {
        if (message == null) return;

        bool subscribed;
        lock (_subscriptionsLock) subscribed = _subscriptions.Contains(message.Topic ?? "");
        if (!subscribed)
        {
            _log.LogDebug("IoT message on {topic} ignored: not subscribed", message.Topic);
            return;
        }

        var bytes = IotLimits.Utf8Bytes(message.Payload);
        if (bytes > IotLimits.MaxInboundPayloadBytes)
        {
            _log.LogWarning("IoT message on {topic} dropped: {bytes} bytes, over the {limit}-byte inbound limit",
                message.Topic, bytes, IotLimits.MaxInboundPayloadBytes);
            return;
        }

        try
        {
            MessageReceived?.Invoke(this, message);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "IoT message handler failed for {topic}", message.Topic);
        }
    }

    /// <summary>
    /// Sends queued messages one at a time, in order, until the session ends.
    /// </summary>
    private async Task SendAsync(IIotMqttClient client, CancellationToken session)
    {
        while (!session.IsCancellationRequested)
        {
            await _queued.WaitAsync(session).ConfigureAwait(false);

            while (!session.IsCancellationRequested && _queue.TryDequeue(out var message))
            {
                try
                {
                    if (message.IsSubscribe)
                    {
                        await client.SubscribeAsync(new[] { message.Topic }, IotLimits.Qos, session).ConfigureAwait(false);
                        _log.LogDebug("IoT subscribed to {topic}", message.Topic);
                        continue;
                    }

                    await client.PublishAsync(message.Topic, message.Payload, message.Qos, session).ConfigureAwait(false);
                    _log.LogVerbose("IoT published to {topic}", message.Topic);
                }
                catch (OperationCanceledException) when (session.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _log.LogWarning("IoT {action} {topic} failed: {message}",
                        message.IsSubscribe ? "subscribe to" : "publish to", message.Topic, ex.Message);
                }
            }
        }
    }

    private int DropQueued()
    {
        var dropped = 0;
        while (_queue.TryDequeue(out _)) dropped++;
        while (_queued.CurrentCount > 0 && _queued.Wait(0)) { }
        return dropped;
    }

    private void Raise(EventHandler handler, string name)
    {
        try
        {
            handler?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "IoT {event} handler failed", name);
        }
    }

    /// <summary>
    /// The device certificate and key as one certificate, re-imported as PKCS#12 so TLS can use the key on the
    /// processor's Linux (as the POC). Never logs the values.
    /// </summary>
    internal static X509Certificate2 LoadClientCertificate(string certificatePem, string privateKeyPem)
    {
        if (string.IsNullOrWhiteSpace(certificatePem) || string.IsNullOrWhiteSpace(privateKeyPem))
            throw new InvalidOperationException("device certificate or private key is empty");

        X509Certificate2 pem;
        try
        {
            pem = X509Certificate2.CreateFromPem(certificatePem, privateKeyPem);
        }
        catch (Exception ex)
        {
            // The exception text is about the format, not the value.
            throw new InvalidOperationException($"device certificate or private key cannot be read as PEM: {ex.Message}");
        }

        using (pem)
        {
            return new X509Certificate2(pem.Export(X509ContentType.Pkcs12));
        }
    }

    public void Dispose()
    {
        Stop(TimeSpan.FromSeconds(5));
        _queued.Dispose();
    }

    private readonly struct Outgoing
    {
        public readonly string Topic;
        public readonly string Payload;
        public readonly int Qos;

        /// <summary>
        /// A subscription added while connected, sent in order with the publishes.
        /// </summary>
        public readonly bool IsSubscribe;

        public Outgoing(string topic, string payload, int qos, bool isSubscribe = false)
        {
            Topic = topic;
            Payload = payload;
            Qos = qos;
            IsSubscribe = isSubscribe;
        }

        public static Outgoing ForSubscribe(string topic) => new Outgoing(topic, null, IotLimits.Qos, true);
    }
}
