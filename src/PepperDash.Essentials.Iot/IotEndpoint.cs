using System;
using System.IO;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// Where the connection goes. Only host, port, ALPN and the server CA differ between direct and core.
/// </summary>
internal sealed class IotEndpoint
{
    /// <summary>
    /// ALPN that lets AWS IoT Core take MQTT with a client certificate on port 443.
    /// </summary>
    public const string DirectAlpn = "x-amzn-mqtt-ca";

    public string Host { get; }

    public int Port { get; }

    /// <summary>
    /// The TLS ALPN protocol, or null for none (the core broker).
    /// </summary>
    public string Alpn { get; }

    /// <summary>
    /// For log lines: mode, host and port. Never a secret.
    /// </summary>
    public string Description => $"{(Alpn != null ? IotPushConfig.DirectMode : IotPushConfig.CoreMode)} {Host}:{Port}";

    private IotEndpoint(string host, int port, string alpn)
    {
        Host = host;
        Port = port;
        Alpn = alpn;
    }

    /// <summary>
    /// The endpoint for a config that passed <see cref="IotPushConfig.Validate"/>.
    /// </summary>
    public static IotEndpoint From(IotPushConfig config)
    {
        if (config == null) throw new ArgumentNullException(nameof(config));

        if (config.IsDirectMode) return new IotEndpoint(config.Endpoint, IotPushConfig.DefaultPort, DirectAlpn);
        if (config.IsCoreMode) return new IotEndpoint(config.CoreHost, config.CorePort, null);

        throw new InvalidOperationException($"mode '{config.Mode}' is not '{IotPushConfig.DirectMode}' or '{IotPushConfig.CoreMode}'");
    }

    /// <summary>
    /// The CA that signs the server's certificate, as PEM, or null to use the processor's trust store. direct: the
    /// root CA from the secret store, if it holds one. core: the core CA file, read now so a replaced file is picked
    /// up at the next attempt.
    /// </summary>
    /// <param name="config">The device config.</param>
    /// <param name="rootCaPem">The root CA from the secret store, or null.</param>
    /// <param name="fileFolder">The program's file folder, for a relative <see cref="IotPushConfig.CoreCaFile"/>.</param>
    public static string ServerCaPem(IotPushConfig config, string rootCaPem, string fileFolder)
    {
        if (config.IsDirectMode)
            return string.IsNullOrWhiteSpace(rootCaPem) ? null : rootCaPem;

        var path = CoreCaPath(config.CoreCaFile, fileFolder);
        if (!File.Exists(path))
            throw new InvalidOperationException($"core CA file not found: {path}");

        var pem = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(pem))
            throw new InvalidOperationException($"core CA file is empty: {path}");

        return pem;
    }

    /// <summary>
    /// <paramref name="coreCaFile"/> as is when rooted, else under <paramref name="fileFolder"/>.
    /// </summary>
    public static string CoreCaPath(string coreCaFile, string fileFolder) =>
        Path.IsPathRooted(coreCaFile) ? coreCaFile : Path.Combine(fileFolder ?? "", coreCaFile);
}
