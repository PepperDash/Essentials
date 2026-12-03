using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using PepperDash.Core;
using PepperDash.Essentials.Iot;

namespace PepperDash.Essentials.Tests.Iot;

/// <summary>
/// Stands in for the broker: decides how each connection attempt ends and records what each client did.
/// </summary>
internal sealed class FakeBroker
{
    /// <summary>
    /// One entry per attempt, in order: null succeeds, an exception fails it. With none left, an attempt waits until
    /// it is cancelled.
    /// </summary>
    public ConcurrentQueue<Exception?> Outcomes { get; } = new();

    public ConcurrentQueue<FakeMqttClient> Clients { get; } = new();

    public ConcurrentQueue<IotConnectOptions> Attempts { get; } = new();

    /// <summary>Every publish the broker acknowledged, across clients, in order.</summary>
    public ConcurrentQueue<(string Topic, string Payload, int Qos)> Published { get; } = new();

    /// <summary>Every subscribe request, across clients, in order: one entry per call with its topics.</summary>
    public ConcurrentQueue<IReadOnlyCollection<string>> Subscribed { get; } = new();

    /// <summary>When set, the next subscribe request fails with it.</summary>
    public Exception? SubscribeFailure { get; set; }

    /// <summary>When set, each publish waits for it before it is acknowledged.</summary>
    public TaskCompletionSource? PublishGate { get; set; }

    public FakeBroker Succeed(int times = 1)
    {
        for (var i = 0; i < times; i++) Outcomes.Enqueue(null);
        return this;
    }

    public FakeBroker Fail(int times = 1)
    {
        for (var i = 0; i < times; i++) Outcomes.Enqueue(new IOException("connection refused"));
        return this;
    }

    public IIotMqttClient Create()
    {
        var client = new FakeMqttClient(this);
        Clients.Enqueue(client);
        return client;
    }

    public FakeMqttClient Latest => Clients.Last();
}

internal sealed class FakeMqttClient : IIotMqttClient
{
    private readonly FakeBroker _broker;

    public FakeMqttClient(FakeBroker broker) => _broker = broker;

    public event EventHandler<string>? ConnectionLost;
    public event EventHandler<IotInboundMessage>? MessageReceived;

    public bool DisconnectCalled { get; private set; }

    public bool Disposed { get; private set; }

    public async Task ConnectAsync(IotConnectOptions options, CancellationToken cancellationToken)
    {
        _broker.Attempts.Enqueue(options);

        if (_broker.Outcomes.TryDequeue(out var outcome))
        {
            if (outcome != null) throw outcome;
            return;
        }

        await Task.Delay(Timeout.Infinite, cancellationToken);
    }

    public async Task PublishAsync(string topic, string payload, int qos, CancellationToken cancellationToken)
    {
        var gate = _broker.PublishGate;
        if (gate != null) await gate.Task.WaitAsync(cancellationToken);
        _broker.Published.Enqueue((topic, payload, qos));
    }

    public Task SubscribeAsync(IReadOnlyCollection<string> topics, int qos, CancellationToken cancellationToken)
    {
        _broker.Subscribed.Enqueue(topics.ToList());
        var failure = _broker.SubscribeFailure;
        _broker.SubscribeFailure = null;
        return failure == null ? Task.CompletedTask : Task.FromException(failure);
    }

    /// <summary>The broker delivers a message to this client.</summary>
    public void Deliver(string topic, string payload) => MessageReceived?.Invoke(this, new IotInboundMessage(topic, payload));

    public Task DisconnectAsync()
    {
        DisconnectCalled = true;
        return Task.CompletedTask;
    }

    /// <summary>The broker drops the connection.</summary>
    public void Drop(string reason = "keep-alive timeout") => ConnectionLost?.Invoke(this, reason);

    public void Dispose() => Disposed = true;
}

internal sealed class LogOwner : IKeyed
{
    public string Key => "iot-test";
}

internal static class IotConnectionTest
{
    public const string ThingName = "dev-e01-ggv2-company-device";
    public const string Endpoint = "a1b2c3d4e5f6g7-ats.iot.us-east-1.amazonaws.com";
    public const string CoreHost = "core.site.example";

    private static readonly Lazy<(string Cert, string Key)> DeviceCert = new(() => MakeCertificate("device"));
    private static readonly Lazy<(string Cert, string Key)> CaCert = new(() => MakeCertificate("test ca"));

    public static string CertificatePem => DeviceCert.Value.Cert;
    public static string PrivateKeyPem => DeviceCert.Value.Key;
    public static string CaPem => CaCert.Value.Cert;

    public static IotPushConfig Direct() => new()
    {
        ThingName = ThingName,
        Mode = "direct",
        Endpoint = Endpoint,
    };

    /// <summary>The device certificate and key, and optionally a root CA, as read from the secret store.</summary>
    public static IotCredentials Credentials(string? rootCa = null) => new(CertificatePem, PrivateKeyPem, rootCa);

    /// <summary>
    /// A stand-in secret store holding the device certificate and key, and the root CA when given. Set a value to
    /// null to leave it out.
    /// </summary>
    public sealed class Secrets
    {
        public Dictionary<string, string?> Values { get; } = new()
        {
            ["iot.device.cert"] = CertificatePem,
            ["iot.device.key"] = PrivateKeyPem,
        };

        public ConcurrentQueue<string> Reads { get; } = new();

        public Secrets(string? rootCa = null)
        {
            if (rootCa != null) Values["iot.rootca"] = rootCa;
        }

        public string? Read(string key)
        {
            Reads.Enqueue(key);
            return Values.TryGetValue(key, out var value) ? value : null;
        }
    }

    public static IotPushConfig ViaCore(string coreCaFile, int port = 443) => new()
    {
        ThingName = ThingName,
        Mode = "core",
        CoreHost = CoreHost,
        CorePort = port,
        CoreCaFile = coreCaFile,
    };

    /// <summary>A self-signed certificate and its RSA key, both PEM, the key in the PKCS#1 form AWS issues.</summary>
    public static (string Cert, string Key) MakeCertificate(string commonName)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={commonName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return (cert.ExportCertificatePem(), rsa.ExportRSAPrivateKeyPem());
    }

    /// <summary>Polls until the condition holds; fails after five seconds.</summary>
    public static void WaitUntil(Func<bool> condition, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"timed out waiting for {what}");
            Thread.Sleep(10);
        }
    }

    /// <summary>A temporary folder, deleted on dispose.</summary>
    public sealed class TempFolder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "iot-test-" + Guid.NewGuid().ToString("N"));

        public TempFolder() => Directory.CreateDirectory(Path);

        public string Write(string relative, string content)
        {
            var full = System.IO.Path.Combine(Path, relative);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
            return full;
        }

        public void Dispose()
        {
            try { Directory.Delete(Path, true); } catch (IOException) { }
        }
    }
}
