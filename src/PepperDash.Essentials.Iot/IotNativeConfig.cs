using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// Properties of the <c>iotnative</c> device: whether IoT is on for this processor, which features it reports, and
/// where the MQTT connection goes.
/// </summary>
/// <remarks>
/// <para>
/// No certificate, key or root CA is in config, as a value or a reference: the key is read only from the encrypted
/// secret store, the certificate and root CA from the program's <c>iot</c> folder or the store
/// (<see cref="IotCredentials"/>). The only certificate-related setting is <see cref="CoreCaFile"/>, the public CA of
/// the site core's broker in <c>core</c> mode. A <c>certificate</c>, <c>privateKey</c> or <c>rootCa</c> property, or any
/// value that looks like PEM, is a config error (<see cref="Validate"/>): nothing connects until it is removed.
/// </para>
/// <para>Key names are provisional until the team settles the config shape.</para>
/// </remarks>
public class IotNativeConfig
{
    /// <summary>
    /// <see cref="Mode"/> value: straight to the AWS IoT Core data endpoint.
    /// </summary>
    public const string DirectMode = "direct";

    /// <summary>
    /// <see cref="Mode"/> value: through the site Greengrass core's MQTT broker, at the fixed <see cref="CoreHost"/>
    /// and <see cref="CorePort"/>, trusting the saved CA file <see cref="CoreCaFile"/>. For a processor that cannot
    /// reach the internet, or the bench: when the core's CA changes, the file must be replaced by hand. Where the
    /// processor can reach the internet, use <see cref="DiscoveryMode"/>, the normal setting when there is a core.
    /// </summary>
    public const string CoreMode = "core";

    /// <summary>
    /// <see cref="Mode"/> value: through the site Greengrass core's MQTT broker, found with Greengrass discovery. The
    /// core's address(es) and CA come from AWS at program start and again after a failed connection, so a new core CA
    /// or address is picked up without a config change. The normal setting for a processor with a core.
    /// </summary>
    public const string DiscoveryMode = "discovery";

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
    /// nothing else in the config needs to be valid. Default true: adding the <c>iotnative</c> device is the opt-in, and
    /// what it reports is only what <see cref="Features"/> names.
    /// </summary>
    [JsonProperty("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The one place that says what this processor reports, by feature key. Nothing is reported unless it is named
    /// here: a feature that is not a key here is off, and a device-level feature reports only the device keys its
    /// <see cref="IotFeatureSettings.Devices"/> lists. A device-level feature with no devices reports nothing (logged).
    /// A processor-level feature (such as <c>debug-level</c>) is on when its key is here, with <c>{}</c>. An unknown
    /// key is logged and ignored. Keys are matched exactly; device keys with case ignored, as Essentials matches them.
    /// </summary>
    /// <example>
    /// <code>
    /// "features": {
    ///     "comm-status": { "devices": ["display-1", "codec-1"] },
    ///     "rating": { "devices": ["room-1"] },
    ///     "debug-level": {}
    /// }
    /// </code>
    /// </example>
    [JsonProperty("features")]
    public Dictionary<string, IotFeatureSettings> Features { get; set; } =
        new Dictionary<string, IotFeatureSettings>(StringComparer.Ordinal);

    /// <summary>
    /// The features <see cref="Features"/> names, by key. Empty when there are none.
    /// </summary>
    public IReadOnlyList<string> FeatureNames() =>
        Features == null ? new List<string>() : Features.Keys.Where(k => k != null).ToList();

    /// <summary>
    /// The device keys <see cref="Features"/> lists for <paramref name="featureKey"/>, in order. Empty when the feature
    /// is not named or lists no devices.
    /// </summary>
    public IReadOnlyList<string> DevicesFor(string featureKey)
    {
        if (featureKey == null || Features == null || !Features.TryGetValue(featureKey, out var settings))
            return new List<string>();

        return settings?.Devices?.Where(d => d != null).ToList() ?? new List<string>();
    }

    /// <summary>
    /// Whether <see cref="Features"/> lists <paramref name="deviceKey"/> for <paramref name="featureKey"/> (case
    /// ignored).
    /// </summary>
    public bool ListsDevice(string featureKey, string deviceKey) =>
        !string.IsNullOrEmpty(deviceKey)
        && DevicesFor(featureKey).Any(d => string.Equals(d, deviceKey, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The processor's AWS IoT thing name, <c>{env}-ggv2-{companyId}-{deviceId}</c>. Always the MQTT client ID too:
    /// the device's IoT policy allows a connection only with the thing name as client ID.
    /// </summary>
    [JsonProperty("thingName")]
    public string ThingName { get; set; }

    /// <summary>
    /// <c>direct</c> (AWS IoT Core), <c>discovery</c> (the site Greengrass core, found with Greengrass discovery) or
    /// <c>core</c> (the site Greengrass core at a fixed address with a CA file; for a processor without internet
    /// access, or the bench). Default <c>direct</c>.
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
    /// discovery: the AWS region of the account the thing is in, e.g. <c>us-east-1</c>. Discovery asks
    /// <c>greengrass-ats.iot.&lt;region&gt;.amazonaws.com</c>.
    /// </summary>
    [JsonProperty("region")]
    public string Region { get; set; }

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
    /// Property names that would hold a certificate or key. Never allowed in the config, at any depth, case ignored.
    /// </summary>
    internal static readonly IReadOnlyList<string> CredentialPropertyNames = new[] { "certificate", "privateKey", "rootCa" };

    /// <summary>
    /// An AWS region name: <c>us-east-1</c>, <c>eu-west-2</c>, <c>us-gov-west-1</c>.
    /// </summary>
    private static readonly Regex RegionPattern = new Regex(@"^[a-z]{2}(-[a-z]+)+-\d{1,2}$", RegexOptions.CultureInvariant);

    /// <summary>
    /// What marks a value as PEM.
    /// </summary>
    private const string PemMarker = "-----BEGIN";

    /// <summary>
    /// Every property in the config that no other member reads, kept so <see cref="Validate"/> can refuse a certificate
    /// or key put there.
    /// </summary>
    [JsonExtensionData]
    private IDictionary<string, JToken> _otherProperties = new Dictionary<string, JToken>();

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
    /// Whether <see cref="Mode"/> is <c>discovery</c>. Case is ignored.
    /// </summary>
    [JsonIgnore]
    public bool IsDiscoveryMode => string.Equals(Mode?.Trim(), DiscoveryMode, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The mode name in lower case, or null when <see cref="Mode"/> is not one of them.
    /// </summary>
    [JsonIgnore]
    public string ModeName => IsDirectMode ? DirectMode : IsDiscoveryMode ? DiscoveryMode : IsCoreMode ? CoreMode : null;

    /// <summary>
    /// What is wrong with the config, one message per problem; empty when it can be used.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        // First, and alone: the other checks quote values, and a value that holds a key must never reach the log.
        var credentials = CredentialProblems();
        if (credentials.Count > 0) return credentials;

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
        else if (IsDiscoveryMode)
        {
            if (string.IsNullOrWhiteSpace(Region) || !RegionPattern.IsMatch(Region))
                problems.Add("mode discovery needs region: the AWS region of the account the thing is in, e.g. us-east-1");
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
            problems.Add($"mode '{Mode}' is not '{DirectMode}', '{DiscoveryMode}' or '{CoreMode}'");
        }

        return problems;
    }

    /// <summary>
    /// Whether any property holds, or is named for, a certificate or key. Such a config's values are never shown.
    /// </summary>
    internal bool HoldsCredentials => CredentialProblems().Count > 0;

    /// <summary>
    /// One message per property that holds, or is named for, a certificate or key. Names the property, never its value.
    /// </summary>
    private IReadOnlyList<string> CredentialProblems()
    {
        var found = new List<string>();

        var known = new (string Name, string Value)[]
        {
            ("thingName", ThingName), ("mode", Mode), ("endpoint", Endpoint), ("region", Region), ("coreHost", CoreHost), ("coreCaFile", CoreCaFile),
        };
        foreach (var (name, value) in known)
            if (LooksLikePem(value)) found.Add(name);

        if (Features != null)
        {
            foreach (var feature in Features)
            {
                // The key itself is never quoted: it may be the PEM.
                if (LooksLikePem(feature.Key))
                {
                    found.Add("features");
                    continue;
                }

                var devices = feature.Value?.Devices;
                if (devices != null)
                {
                    for (var i = 0; i < devices.Count; i++)
                        if (LooksLikePem(devices[i])) found.Add($"features.{feature.Key}.devices[{i}]");
                }

                var other = feature.Value?.OtherProperties;
                if (other == null) continue;
                foreach (var property in other)
                    FindCredentials(property.Key, property.Value, $"features.{feature.Key}.{property.Key}", found);
            }
        }

        if (_otherProperties != null)
        {
            foreach (var property in _otherProperties)
                FindCredentials(property.Key, property.Value, property.Key, found);
        }

        return found
            .Distinct(StringComparer.Ordinal)
            .Select(path => $"{path} holds a certificate or key, or is named for one: the device certificate, its key " +
                $"and the root CA are read only from the {IotCredentials.ProviderKey} store; remove {path} from the iotnative config")
            .ToList();
    }

    private static void FindCredentials(string name, JToken value, string path, List<string> found)
    {
        if (name != null && CredentialPropertyNames.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)))
        {
            found.Add(path);
            return;
        }

        switch (value)
        {
            case JObject json:
                foreach (var property in json.Properties())
                    FindCredentials(property.Name, property.Value, $"{path}.{property.Name}", found);
                break;
            case JArray array:
                for (var i = 0; i < array.Count; i++)
                    FindCredentials(null, array[i], $"{path}[{i}]", found);
                break;
            case JValue scalar when scalar.Type == JTokenType.String:
                if (LooksLikePem((string)scalar)) found.Add(path);
                break;
        }
    }

    private static bool LooksLikePem(string value) =>
        value != null && value.IndexOf(PemMarker, StringComparison.Ordinal) >= 0;

    private static bool IsHostOnly(string host) =>
        !string.IsNullOrWhiteSpace(host) && host.Trim() == host && host.IndexOfAny(new[] { ':', '/', ' ' }) < 0;
}

/// <summary>
/// One feature's entry in <see cref="IotNativeConfig.Features"/>.
/// </summary>
public class IotFeatureSettings
{
    /// <summary>
    /// A device-level feature: the device keys it reports, in order (for <c>comm-status</c> the order is the slot,
    /// <c>d1</c> first). A device not listed is not reported; none listed reports nothing. A processor-level feature
    /// ignores it.
    /// </summary>
    [JsonProperty("devices")]
    public List<string> Devices { get; set; }

    /// <summary>
    /// Every other property, kept so <see cref="IotNativeConfig.Validate"/> can refuse a certificate or key put there.
    /// </summary>
    [JsonExtensionData]
    internal IDictionary<string, JToken> OtherProperties { get; set; } = new Dictionary<string, JToken>();
}
