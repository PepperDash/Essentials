using PepperDash.Core;

namespace PepperDash.Essentials.Core.DeviceTypeInterfaces;

/// <summary>
/// Reports Essentials devices to AWS IoT. The implementation lives in the PepperDash.Essentials.Iot project and
/// owns the connection, the shadow, the topics and every check. Devices are reported through the interfaces they
/// implement; there is no way to send arbitrary data through this contract.
/// </summary>
public interface IIotNativeController : IKeyed
{
    /// <summary>
    /// Creates the IoT features the processor's IoT config switches on for this device (by its key) that it qualifies
    /// for by the interfaces it implements. Called for every <see cref="EssentialsDevice"/> during activation.
    /// </summary>
    /// <param name="device">The device to add features for.</param>
    void AddFeaturesForDevice(EssentialsDevice device);
}
