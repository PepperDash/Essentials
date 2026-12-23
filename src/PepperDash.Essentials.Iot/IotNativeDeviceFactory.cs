using System;
using System.Collections.Generic;
using PepperDash.Core;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.Config;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// Builds the <see cref="IotNativeDevice"/> from an <c>iotnative</c> device in config.
/// </summary>
public class IotNativeDeviceFactory : EssentialsDeviceFactory<IotNativeDevice>
{
    /// <summary>
    /// Constructor
    /// </summary>
    public IotNativeDeviceFactory()
    {
        TypeNames = new List<string> { "iotnative" };
    }

    /// <inheritdoc />
    public override EssentialsDevice BuildDevice(DeviceConfig dc)
    {
        try
        {
            var props = dc.Properties?.ToObject<IotNativeConfig>() ?? new IotNativeConfig();
            return new IotNativeDevice(dc.Key, dc.Name, props);
        }
        catch (Exception e)
        {
            Debug.LogError(e, "Error building IoT native device {key}", dc?.Key);
            return null;
        }
    }
}
