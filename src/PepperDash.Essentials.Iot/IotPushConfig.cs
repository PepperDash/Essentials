using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// Properties of the <c>iotpush</c> device: where the processor's MQTT connection goes and which certificate it uses.
/// </summary>
/// <remarks>
/// <para>
/// The certificate, its private key and the root CA are Essentials secret references
/// (<c>{ "secret": { "provider": "CrestronSecureSecrets", "key": "..." } }</c>). Essentials' device factory replaces
/// each reference with the stored value before the device is built, so this class only ever sees the PEM text, and
/// config holds no secret. The values are loaded into the encrypted store with essentials-devtools.
/// </para>
/// <para>Key names are provisional until the team settles the config shape.</para>
/// </remarks>
public class IotPushConfig
{
    /// <summary>
    /// <see cref="Mode"/> value: straight to the AWS IoT Core data endpoint.
    /// </summary>
    public const string DirectMode = "direct";

    /// <summary>
    /// <see cref="Mode"/> value: through the site Greengrass core's MQTT broker.
    /// </summary>
    public const string CoreMode = "core";

    /// <summary>
    /// The port every connection uses unless <see cref="CorePort"/> says otherwise (spec 0.1.0: 443 everywhere).
    /// </summary>
    public const int DefaultPort = 443;

    /// <summary>
    /// The processor's AWS IoT thing name, <c>{env}-ggv2-{companyId}-{deviceId}</c>. Always the MQTT client ID too:
    /// the device's IoT policy allows a connection only with the thing name as client ID.
    /// </summary>
    [JsonProperty("thingName")]
    public string ThingName { get; set; }

    /// <summary>
    /// <c>direct</c> (AWS IoT Core) or <c>core</c> (the site Greengrass core). Default <c>direct</c>.
    /// </summary>
    [JsonProperty("mode")]
    public string Mode { get; set; } = DirectMode;

    /// <summary>
    /// direct: the account's ATS data endpoint host, e.g. <c>a1b2c3d4e5f6g7-ats.iot.us-east-1.amazonaws.com</c>.
    /// Always port 443 with ALPN <c>x-amzn-mqtt-ca</c>.
    /// </summary>
    [JsonProperty("endpoint")]
    public string Endpoint { get; set; }

    /// <summary>
    /// core: the core broker's host. It must be a name the core's server certificate carries (its connectivity info).
    /// </summary>
    [JsonProperty("coreHost")]
    public string CoreHost { get; set; }

    /// <summary>
    /// core: the core broker's port. Default 443.
    /// </summary>
    [JsonProperty("corePort")]
    public int CorePort { get; set; } = DefaultPort;

    /// <summary>
    /// core: PEM file of the CA that signed the core broker's certificate, relative to the program's file folder
    /// unless rooted. Not a secret. Read at every connection attempt.
    /// </summary>
    [JsonProperty("coreCaFile")]
    public string CoreCaFile { get; set; }

    /// <summary>
    /// The device certificate (PEM), from an Essentials secret reference.
    /// </summary>
    [JsonProperty("certificate")]
    public string Certificate { get; set; }

    /// <summary>
    /// The device certificate's private key (PEM), from an Essentials secret reference.
    /// </summary>
    [JsonProperty("privateKey")]
    public string PrivateKey { get; set; }

    /// <summary>
    /// direct, optional: the root CA (PEM, Amazon Root CA 1) from an Essentials secret reference. When absent, the
    /// processor's own trust store is used.
    /// </summary>
    [JsonProperty("rootCa")]
    public string RootCa { get; set; }

    /// <summary>
    /// Whether <see cref="Mode"/> is <c>core</c>. Case is ignored.
    /// </summary>
    [JsonIgnore]
    public bool IsCoreMode => string.Equals(Mode?.Trim(), CoreMode, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <see cref="Mode"/> is <c>direct</c>. Case is ignored.
    /// </summary>
    [JsonIgnore]
    public bool IsDirectMode => string.Equals(Mode?.Trim(), DirectMode, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What is wrong with the config, one message per problem; empty when it can be used. Messages never contain a
    /// secret value.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();

        if (string.IsNullOrWhiteSpace(ThingName))
            problems.Add("thingName is required (it is also the MQTT client ID)");
        else if (!IotLimits.IsValidThingName(ThingName) || ThingName.Trim() != ThingName)
            problems.Add($"thingName '{ThingName}' cannot be used: no spaces at the ends and no '/', '+' or '#'");

        if (IsDirectMode)
        {
            if (!IsHostOnly(Endpoint))
                problems.Add("mode direct needs endpoint: the ATS data endpoint host only, no scheme, port or path");
        }
        else if (IsCoreMode)
        {
            if (!IsHostOnly(CoreHost))
                problems.Add("mode core needs coreHost: the core broker's host only, no scheme, port or path");
            if (CorePort < 1 || CorePort > 65535)
                problems.Add($"corePort {CorePort} is not a TCP port");
            if (string.IsNullOrWhiteSpace(CoreCaFile))
                problems.Add("mode core needs coreCaFile: the PEM file of the CA that signed the core broker's certificate");
        }
        else
        {
            problems.Add($"mode '{Mode}' is not '{DirectMode}' or '{CoreMode}'");
        }

        if (string.IsNullOrWhiteSpace(Certificate))
            problems.Add("certificate is empty: check its secret reference and that the secret is in the store");
        if (string.IsNullOrWhiteSpace(PrivateKey))
            problems.Add("privateKey is empty: check its secret reference and that the secret is in the store");

        return problems;
    }

    private static bool IsHostOnly(string host) =>
        !string.IsNullOrWhiteSpace(host) && host.Trim() == host && host.IndexOfAny(new[] { ':', '/', ' ' }) < 0;
}
