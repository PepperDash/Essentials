using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// Greengrass discovery: asks AWS, as the thing, which core(s) it is a client device of, where their brokers are and
/// which CA signed their server certificates. Used by <see cref="IotPushConfig.DiscoveryMode"/>.
/// </summary>
/// <remarks>
/// The request is <c>GET /greengrass/discover/thing/&lt;thingName&gt;</c> on
/// <c>greengrass-ats.iot.&lt;region&gt;.amazonaws.com:443</c> with ALPN <c>x-amzn-http-ca</c>, mutual TLS with the
/// device certificate, trusting the root CA (as the proof of concept did). The thing's IoT policy must allow
/// <c>greengrass:Discover</c>, and the thing must be associated with a core that has connectivity info.
/// </remarks>
internal static class IotDiscovery
{
    /// <summary>
    /// ALPN that lets the discovery API take HTTPS with a client certificate on port 443.
    /// </summary>
    public const string Alpn = "x-amzn-http-ca";

    public const int Port = 443;

    /// <summary>
    /// The discovery API host for <paramref name="region"/>.
    /// </summary>
    public static string Host(string region) => $"greengrass-ats.iot.{region}.amazonaws.com";

    /// <summary>
    /// The request path for <paramref name="thingName"/>.
    /// </summary>
    public static string Path(string thingName) => "/greengrass/discover/thing/" + Uri.EscapeDataString(thingName);

    /// <summary>
    /// The core broker endpoints in a discovery response, in the order AWS gives them: each group, each core, each
    /// connectivity entry. Each endpoint carries the CA(s) of its group. An entry with no usable host or port, or in
    /// a group with no usable CA, is left out with a note in <paramref name="skipped"/>. Throws
    /// <see cref="InvalidOperationException"/> when the response is not JSON or holds no usable endpoint.
    /// </summary>
    public static IReadOnlyList<IotEndpoint> Parse(string json, out IReadOnlyList<string> skipped)
    {
        var notes = new List<string>();
        skipped = notes;

        JObject root;
        try
        {
            root = JObject.Parse(json ?? "");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"discovery response is not JSON: {ex.Message}");
        }

        var endpoints = new List<IotEndpoint>();
        var groups = root["GGGroups"] as JArray ?? new JArray();

        foreach (var group in groups.OfType<JObject>())
        {
            var groupId = (string)group["GGGroupId"] ?? "(no group id)";
            var cas = (group["CAs"] as JArray ?? new JArray())
                .Where(c => c.Type == JTokenType.String)
                .Select(c => (string)c)
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Where(c => IsCertificate(c, groupId, notes))
                .ToList();

            var cores = (group["Cores"] as JArray ?? new JArray()).OfType<JObject>().ToList();
            if (cas.Count == 0)
            {
                if (cores.Count > 0) notes.Add($"group {groupId}: no usable CA; its core endpoints are not used");
                continue;
            }

            var caPem = string.Join("\n", cas.Select(c => c.Trim()));

            foreach (var core in cores)
            {
                var coreArn = (string)core["thingArn"] ?? "(no core arn)";
                foreach (var entry in (core["Connectivity"] as JArray ?? new JArray()).OfType<JObject>())
                {
                    var host = (string)entry["HostAddress"];
                    var port = PortOf(entry["PortNumber"]);
                    if (string.IsNullOrWhiteSpace(host) || host.Trim() != host || host.IndexOfAny(new[] { '/', ' ' }) >= 0 || port == null)
                    {
                        notes.Add($"core {coreArn}: connectivity entry '{host}:{entry["PortNumber"]}' is not a usable host and port");
                        continue;
                    }

                    endpoints.Add(IotEndpoint.Discovered(host, port.Value, caPem, cas.Count));
                }
            }
        }

        if (endpoints.Count == 0)
            throw new InvalidOperationException("discovery returned no core endpoint with a CA: is the thing associated " +
                "with a core as a client device, and does the core have connectivity info?");

        return endpoints;
    }

    private static int? PortOf(JToken token)
    {
        if (token == null) return null;

        int port;
        switch (token.Type)
        {
            case JTokenType.Integer:
                port = (int)token;
                break;
            case JTokenType.String when int.TryParse((string)token, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed):
                port = parsed;
                break;
            default:
                return null;
        }

        return port >= 1 && port <= 65535 ? port : (int?)null;
    }

    private static bool IsCertificate(string pem, string groupId, List<string> notes)
    {
        try
        {
            using (X509Certificate2.CreateFromPem(pem)) { }
            return true;
        }
        catch (Exception ex)
        {
            notes.Add($"group {groupId}: a CA cannot be read as a PEM certificate: {ex.Message}");
            return false;
        }
    }
}

/// <summary>
/// When discovery last ran and what it gave, for <c>iotstatus</c>. Never a CA or other certificate.
/// </summary>
internal sealed class IotDiscoveryStatus
{
    public DateTime AtUtc { get; }

    public bool Succeeded { get; }

    /// <summary>
    /// The endpoints and CA count when it succeeded; why it failed otherwise.
    /// </summary>
    public string Summary { get; }

    public IotDiscoveryStatus(DateTime atUtc, bool succeeded, string summary)
    {
        AtUtc = atUtc;
        Succeeded = succeeded;
        Summary = summary;
    }

    /// <summary>
    /// For the console: the time (<see cref="IotTime.ToSeconds"/>), then the outcome.
    /// </summary>
    public override string ToString() => $"{IotTime.ToSeconds(AtUtc)} {(Succeeded ? "ok" : "failed")}: {Summary}";
}

/// <summary>
/// One discovery request. Lets the discovery flow be tested without AWS.
/// </summary>
internal interface IIotDiscoveryClient
{
    /// <summary>
    /// GETs <paramref name="path"/> on <paramref name="host"/>:<see cref="IotDiscovery.Port"/> with ALPN
    /// <see cref="IotDiscovery.Alpn"/> and mutual TLS, and returns the body of a 200 answer. Throws for any other
    /// answer, naming the status, and when the TLS handshake or the connection fails.
    /// </summary>
    /// <param name="host">The discovery API host.</param>
    /// <param name="path">The request path.</param>
    /// <param name="clientCertificate">The device certificate with its private key.</param>
    /// <param name="rootCaPem">The root CA that signs the API's certificate, as PEM, or null for the processor's trust store.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    Task<string> GetAsync(string host, string path, X509Certificate2 clientCertificate, string rootCaPem,
        CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IIotDiscoveryClient"/> on an <see cref="SslStream"/>: HTTP/1.1 written by hand, because HttpClient sets
/// its own ALPN (as the proof of concept found).
/// </summary>
internal sealed class IotDiscoveryHttpClient : IIotDiscoveryClient
{
    /// <summary>
    /// The largest answer read. A discovery answer is a few kilobytes: one or two CAs and a few addresses.
    /// </summary>
    public const int MaxResponseBytes = 256 * 1024;

    public async Task<string> GetAsync(string host, string path, X509Certificate2 clientCertificate, string rootCaPem,
        CancellationToken cancellationToken)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host, IotDiscovery.Port, cancellationToken).ConfigureAwait(false);
        using var ssl = new SslStream(tcp.GetStream());

        var options = new SslClientAuthenticationOptions
        {
            TargetHost = host,
            ClientCertificates = new X509CertificateCollection { clientCertificate },
            ApplicationProtocols = new List<SslApplicationProtocol> { new SslApplicationProtocol(IotDiscovery.Alpn) },
        };
        if (!string.IsNullOrWhiteSpace(rootCaPem))
        {
            options.CertificateChainPolicy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust };
            options.CertificateChainPolicy.CustomTrustStore.ImportFromPem(rootCaPem);
        }

        await ssl.AuthenticateAsClientAsync(options, cancellationToken).ConfigureAwait(false);

        var request = $"GET {path} HTTP/1.1\r\nHost: {host}\r\nAccept: application/json\r\nConnection: close\r\n\r\n";
        await ssl.WriteAsync(Encoding.ASCII.GetBytes(request), cancellationToken).ConfigureAwait(false);

        var raw = await ReadAllAsync(ssl, cancellationToken).ConfigureAwait(false);
        return Body(raw);
    }

    private static async Task<string> ReadAllAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
                throw new InvalidOperationException($"discovery answer is over {MaxResponseBytes} bytes");
            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>
    /// The body of a raw HTTP/1.1 answer, de-chunked. Throws for a status other than 200, with the status line and
    /// the start of the body (an AWS error message; never a secret).
    /// </summary>
    internal static string Body(string raw)
    {
        var split = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var head = split < 0 ? raw : raw.Substring(0, split);
        var body = split < 0 ? "" : raw.Substring(split + 4);
        var status = head.Split(new[] { "\r\n" }, StringSplitOptions.None)[0];

        if (head.IndexOf("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase) >= 0) body = Unchunk(body);

        var parts = status.Split(' ');
        if (parts.Length < 2 || parts[1] != "200")
        {
            var start = body.Length > 200 ? body.Substring(0, 200) + "..." : body;
            throw new InvalidOperationException($"discovery answered '{status}': {start}");
        }

        return body;
    }

    private static string Unchunk(string body)
    {
        var text = new StringBuilder();
        var i = 0;
        while (i < body.Length)
        {
            var eol = body.IndexOf("\r\n", i, StringComparison.Ordinal);
            if (eol < 0) break;
            var size = Convert.ToInt32(body.Substring(i, eol - i).Split(';')[0].Trim(), 16);
            if (size == 0) break;
            text.Append(body, eol + 2, size);
            i = eol + 2 + size + 2;
        }

        return text.ToString();
    }
}
