using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// Properties of the <c>iotpush</c> device: whether IoT is on for this processor, which features it reports, and
/// where the MQTT connection goes.
/// </summary>
/// <remarks>
/// <para>
/// No certificate, key or root CA is in config, as a value or a reference: they are read only from the encrypted
/// secret store (<see cref="IotCredentials"/>). The only certificate-related setting is <see cref="CoreCaFile"/>, the
/// public CA of the site core's broker.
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
    /// The other Greengrass broker port <see cref="CorePort"/> may be.
    /// </summary>
    public const int MqttTlsPort = 8883;

    /// <summary>
    /// IoT for the whole processor. False: nothing connects, no feature is created and no device is reported, and
    /// nothing else in the config needs to be valid. Default true.
    /// </summary>
    [JsonProperty("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The features this processor reports, by feature key. Every device that qualifies for a listed feature is
    /// reported by it, unless the device sets <c>iot.enabled</c> to false. An unknown key is logged and ignored.
    /// </summary>
    [JsonProperty("features")]
    public List<string> Features { get; set; } = new List<string>();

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
    /// core: the core broker's port, 443 (default) or 8883, the two ports a Greengrass broker listens on. Anything
    /// else is a config error.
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
    /// What is wrong with the config, one message per problem; empty when it can be used.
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
            if (CorePort != DefaultPort && CorePort != MqttTlsPort)
                problems.Add($"corePort {CorePort} is not {DefaultPort} or {MqttTlsPort}");
            if (string.IsNullOrWhiteSpace(CoreCaFile))
                problems.Add("mode core needs coreCaFile: the PEM file of the CA that signed the core broker's certificate");
        }
        else
        {
            problems.Add($"mode '{Mode}' is not '{DirectMode}' or '{CoreMode}'");
        }

        return problems;
    }

    private static bool IsHostOnly(string host) =>
        !string.IsNullOrWhiteSpace(host) && host.Trim() == host && host.IndexOfAny(new[] { ':', '/', ' ' }) < 0;
}
