using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PepperDash.Essentials.Core.Config;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// A device's IoT opt-in, read from <c>properties.iot</c> of its config. Nothing is reported unless the device is
/// enabled and lists the feature.
/// </summary>
/// <example>
/// <code>
/// "properties": {
///     "iot": { "enabled": true, "features": [ "comm-status" ] }
/// }
/// </code>
/// </example>
/// <remarks>Key names are provisional until the team settles the config shape.</remarks>
internal sealed class IotDeviceConfig
{
    /// <summary>
    /// The key under the device's <c>properties</c>.
    /// </summary>
    public const string PropertyName = "iot";

    /// <summary>
    /// Per-device opt-in. Default false.
    /// </summary>
    [JsonProperty("enabled")]
    public bool Enabled { get; set; }

    /// <summary>
    /// Per-feature opt-in: the feature keys to report for this device.
    /// </summary>
    [JsonProperty("features")]
    public List<string> Features { get; set; } = new List<string>();

    /// <summary>
    /// Reads the opt-in from a device's config. Not enabled when the config or the section is missing.
    /// </summary>
    public static IotDeviceConfig From(DeviceConfig config)
    {
        if (!(config?.Properties is JObject properties) || !(properties[PropertyName] is JObject section))
            return new IotDeviceConfig();

        return section.ToObject<IotDeviceConfig>() ?? new IotDeviceConfig();
    }

    /// <summary>
    /// Whether the device opted in to the feature.
    /// </summary>
    public bool Includes(string featureKey) =>
        Enabled && Features != null && Features.Exists(f => string.Equals(f, featureKey, StringComparison.Ordinal));
}
