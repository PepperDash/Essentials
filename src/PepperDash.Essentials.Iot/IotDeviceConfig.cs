using System;
using System.Linq;
using PepperDash.Essentials.Core.Config;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// Reads a device's own config entry, for what a feature reports about it (its <c>type</c>). Devices have no IoT
/// setting of their own: what is reported, and for which devices, is set only in the <c>iotnative</c> device's
/// <c>features</c>.
/// </summary>
internal static class IotDeviceConfig
{
    /// <summary>
    /// A device's config in the loaded Essentials config, by key (case-insensitive). Null when there is none.
    /// </summary>
    public static DeviceConfig FindLoaded(string deviceKey) =>
        ConfigReader.ConfigObject?.Devices?.FirstOrDefault(d =>
            d.Key != null && d.Key.Equals(deviceKey, StringComparison.OrdinalIgnoreCase));
}
