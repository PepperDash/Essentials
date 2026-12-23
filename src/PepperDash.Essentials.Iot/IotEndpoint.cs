using System;
using System.IO;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// Where the connection goes. Only host, port, ALPN and the server CA differ between direct, discovery and core.
/// </summary>
internal sealed class IotEndpoint
{
    /// <summary>
    /// ALPN that lets AWS IoT Core take MQTT with a client certificate on port 443.
    /// </summary>
    public const string DirectAlpn = "x-amzn-mqtt-ca";

    /// <summary>
    /// The <see cref="IotNativeConfig.Mode"/> this endpoint is for, in lower case.
    /// </summary>
    public string Mode { get; }

    public string Host { get; }

    public int Port { get; }

    /// <summary>
    /// The TLS ALPN protocol, or null for none (the core broker).
    /// </summary>
    public string Alpn { get; }

    /// <summary>
    /// discovery: the core CA(s) discovery returned for this endpoint, as PEM. Null for direct and core, whose server
    /// CA comes from <see cref="ServerCaPem(IotNativeConfig, string, string)"/>.
    /// </summary>
    public string DiscoveredCaPem { get; }

    /// <summary>
    /// discovery: how many CAs <see cref="DiscoveredCaPem"/> holds. 0 otherwise.
    /// </summary>
    public int DiscoveredCaCount { get; }

    /// <summary>
    /// For log lines: mode, host and port. Never a secret.
    /// </summary>
    public string Description => $"{Mode} {Host}:{Port}";

    private IotEndpoint(string mode, string host, int port, string alpn, string discoveredCaPem = null, int discoveredCaCount = 0)
    {
        Mode = mode;
        Host = host;
        Port = port;
        Alpn = alpn;
        DiscoveredCaPem = discoveredCaPem;
        DiscoveredCaCount = discoveredCaCount;
    }

    /// <summary>
    /// One core broker endpoint from Greengrass discovery, with the CA(s) of its core's group. No ALPN.
    /// </summary>
    public static IotEndpoint Discovered(string host, int port, string caPem, int caCount) =>
        new IotEndpoint(IotNativeConfig.DiscoveryMode, host, port, null, caPem, caCount);

    /// <summary>
    /// The endpoint for a direct or core config that passed <see cref="IotNativeConfig.Validate"/>. A discovery config
    /// has none until discovery answers (<see cref="IotDiscovery"/>).
    /// </summary>
    public static IotEndpoint From(IotNativeConfig config)
    {
        if (config == null) throw new ArgumentNullException(nameof(config));

        if (config.IsDirectMode) return new IotEndpoint(IotNativeConfig.DirectMode, config.Endpoint, IotNativeConfig.DefaultPort, DirectAlpn);
        if (config.IsCoreMode) return new IotEndpoint(IotNativeConfig.CoreMode, config.CoreHost, config.CorePort, null);
        if (config.IsDiscoveryMode)
            throw new InvalidOperationException("mode discovery has no fixed endpoint: it comes from Greengrass discovery");

        throw new InvalidOperationException(
            $"mode '{config.Mode}' is not '{IotNativeConfig.DirectMode}', '{IotNativeConfig.DiscoveryMode}' or '{IotNativeConfig.CoreMode}'");
    }

    /// <summary>
    /// The CA that signs the server's certificate, as PEM, or null to use the processor's trust store. direct: the
    /// root CA from the secret store, if it holds one. core: the core CA file, read now so a replaced file is picked
    /// up at the next attempt.
    /// </summary>
    /// <param name="config">The device config.</param>
    /// <param name="rootCaPem">The root CA from the secret store, or null.</param>
    /// <param name="fileFolder">The program's file folder, for a relative <see cref="IotNativeConfig.CoreCaFile"/>.</param>
    public static string ServerCaPem(IotNativeConfig config, string rootCaPem, string fileFolder)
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
