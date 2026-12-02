using System;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// Everything one connection attempt needs.
/// </summary>
internal sealed class IotConnectOptions
{
    public IotEndpoint Endpoint { get; set; }

    /// <summary>
    /// Always the thing name: the IoT policy allows <c>iot:Connect</c> only on <c>client/{thingName}</c>.
    /// </summary>
    public string ClientId { get; set; }

    /// <summary>
    /// The device certificate with its private key.
    /// </summary>
    public X509Certificate2 ClientCertificate { get; set; }

    /// <summary>
    /// The CA that signs the server's certificate, as PEM, or null for the processor's trust store.
    /// </summary>
    public string ServerCaPem { get; set; }
}

/// <summary>
/// One MQTT client session: connect once, publish, report when the connection is lost. A new client is made for every
/// attempt. Lets the reconnect logic be tested without a broker.
/// </summary>
internal interface IIotMqttClient : IDisposable
{
    /// <summary>
    /// Raised once when an established connection is lost, with the reason. Not raised for a failed connect.
    /// </summary>
    event EventHandler<string> ConnectionLost;

    Task ConnectAsync(IotConnectOptions options, CancellationToken cancellationToken);

    /// <summary>
    /// Publishes one message and completes when the broker has acknowledged it (QoS 1).
    /// </summary>
    Task PublishAsync(string topic, string payload, int qos, CancellationToken cancellationToken);

    Task DisconnectAsync();
}
