using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PepperDash.Essentials.Core.Config;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// A device's one IoT switch, read from <c>properties.iot.enabled</c> of its config. A device is reported by every
/// feature the processor switches on (the <c>iotpush</c> device's <c>features</c>) that it qualifies for, unless this
/// is false.
/// </summary>
/// <example>
/// <code>
/// "properties": {
///     "iot": { "enabled": false }
/// }
/// </code>
/// </example>
/// <remarks>Key names are provisional until the team settles the config shape.</remarks>
internal sealed class IotDeviceConfig
{
    /// <summary>
    /// False drops the device from IoT. Default true.
    /// </summary>
    [JsonProperty("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Reads the switch from a device's config. Enabled when the config or the section is missing.
    /// </summary>
    public static IotDeviceConfig From(DeviceConfig config)
    {
        if (!(config?.Properties is JObject properties) || !(properties[IotDeviceSettings.PropertyName] is JObject section))
            return new IotDeviceConfig();

        return section.ToObject<IotDeviceConfig>() ?? new IotDeviceConfig();
    }
}
