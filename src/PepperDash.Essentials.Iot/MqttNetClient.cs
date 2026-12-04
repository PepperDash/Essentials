using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// <see cref="IIotMqttClient"/> on MQTTnet, set up as the POC proved on the processor: MQTT 3.1.1, TLS 1.2 with the
/// device certificate, client ID = thing name, persistent session and a 60-second keep-alive (spec 0.1.0 server
/// bindings).
/// </summary>
internal sealed class MqttNetClient : IIotMqttClient
{
    /// <summary>
    /// Spec 0.1.0: <c>keepAlive: 60</c>.
    /// </summary>
    public static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Spec 0.1.0: <c>cleanSession: false</c>.
    /// </summary>
    public const bool CleanSession = false;

    private readonly IMqttClient _client = new MqttClientFactory().CreateMqttClient();
    private int _connected;

    public event EventHandler<string> ConnectionLost;

    public event EventHandler<IotInboundMessage> MessageReceived;

    public MqttNetClient()
    {
        _client.DisconnectedAsync += e =>
        {
            // Only a connection that was up counts as lost; a failed connect throws from ConnectAsync instead.
            if (Interlocked.Exchange(ref _connected, 0) == 1)
                ConnectionLost?.Invoke(this, e.Exception?.Message ?? e.Reason.ToString());
            return Task.CompletedTask;
        };

        _client.ApplicationMessageReceivedAsync += e =>
        {
            MessageReceived?.Invoke(this,
                new IotInboundMessage(e.ApplicationMessage.Topic, e.ApplicationMessage.ConvertPayloadToString()));
            return Task.CompletedTask;
        };
    }

    public async Task ConnectAsync(IotConnectOptions options, CancellationToken cancellationToken)
    {
        await _client.ConnectAsync(BuildOptions(options), cancellationToken).ConfigureAwait(false);
        Interlocked.Exchange(ref _connected, 1);
    }

    public async Task PublishAsync(string topic, string payload, int qos, CancellationToken cancellationToken)
    {
        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithQualityOfServiceLevel(ToQos(qos))
            .Build();

        var result = await _client.PublishAsync(message, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
            throw new InvalidOperationException($"publish refused: {result.ReasonCode} {result.ReasonString}");
    }

    public async Task SubscribeAsync(IReadOnlyCollection<string> topics, int qos, CancellationToken cancellationToken)
    {
        var builder = new MqttClientSubscribeOptionsBuilder();
        foreach (var topic in topics) builder.WithTopicFilter(topic, ToQos(qos));

        var result = await _client.SubscribeAsync(builder.Build(), cancellationToken).ConfigureAwait(false);
        var refused = result.Items
            .Where(i => i.ResultCode > MqttClientSubscribeResultCode.GrantedQoS2)
            .Select(i => $"{i.TopicFilter.Topic} ({i.ResultCode})")
            .ToList();
        if (refused.Count > 0)
            throw new InvalidOperationException($"subscribe refused: {string.Join(", ", refused)}");
    }

    public async Task DisconnectAsync()
    {
        Interlocked.Exchange(ref _connected, 0);
        if (!_client.IsConnected) return;
        await _client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().Build(), CancellationToken.None)
            .ConfigureAwait(false);
    }

    public void Dispose() => _client.Dispose();

    /// <summary>
    /// The MQTTnet options for one attempt. Internal so the client ID, protocol, TLS and ALPN rules are tested.
    /// </summary>
    internal static MqttClientOptions BuildOptions(IotConnectOptions options)
    {
        if (options == null) throw new ArgumentNullException(nameof(options));
        if (options.Endpoint == null) throw new ArgumentException("no endpoint", nameof(options));
        if (string.IsNullOrEmpty(options.ClientId)) throw new ArgumentException("no client ID", nameof(options));
        if (options.ClientCertificate == null) throw new ArgumentException("no client certificate", nameof(options));

        var endpoint = options.Endpoint;

        return new MqttClientOptionsBuilder()
            .WithTcpServer(endpoint.Host, endpoint.Port)
            .WithProtocolVersion(MqttProtocolVersion.V311)
            .WithClientId(options.ClientId)
            .WithCleanSession(CleanSession)
            .WithKeepAlivePeriod(KeepAlive)
            .WithTlsOptions(tls =>
            {
                tls.UseTls()
                    .WithSslProtocols(SslProtocols.Tls12)
                    .WithClientCertificates(new List<X509Certificate2> { options.ClientCertificate });

                if (endpoint.Alpn != null)
                    tls.WithApplicationProtocols(new List<SslApplicationProtocol> { new SslApplicationProtocol(endpoint.Alpn) });

                if (!string.IsNullOrWhiteSpace(options.ServerCaPem))
                {
                    // Every certificate in the PEM: discovery can give a core group more than one CA.
                    var chain = new X509Certificate2Collection();
                    chain.ImportFromPem(options.ServerCaPem);
                    tls.WithTrustChain(chain);
                }
            })
            .Build();
    }

    private static MqttQualityOfServiceLevel ToQos(int qos)
    {
        switch (qos)
        {
            case 0: return MqttQualityOfServiceLevel.AtMostOnce;
            case 1: return MqttQualityOfServiceLevel.AtLeastOnce;
            default: throw new ArgumentOutOfRangeException(nameof(qos), qos, "only QoS 0 and 1 are used");
        }
    }
}
