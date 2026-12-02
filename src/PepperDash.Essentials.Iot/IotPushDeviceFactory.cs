using System;
using System.Collections.Generic;
using PepperDash.Core;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.Config;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// Builds the <see cref="IotPushDevice"/> from an <c>iotpush</c> device in config. Essentials' device factory has
/// already replaced each secret reference in the properties with its value.
/// </summary>
public class IotPushDeviceFactory : EssentialsDeviceFactory<IotPushDevice>
{
    /// <summary>
    /// Constructor
    /// </summary>
    public IotPushDeviceFactory()
    {
        TypeNames = new List<string> { "iotpush" };
    }

    /// <inheritdoc />
    public override EssentialsDevice BuildDevice(DeviceConfig dc)
    {
        try
        {
            var props = dc.Properties?.ToObject<IotPushConfig>() ?? new IotPushConfig();
            return new IotPushDevice(dc.Key, dc.Name, props);
        }
        catch (Exception e)
        {
            // The exception, not the properties: they hold the private key.
            Debug.LogError(e, "Error building IoT push device {key}", dc?.Key);
            return null;
        }
    }
}
