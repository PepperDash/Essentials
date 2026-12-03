using System;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;
using PepperDash.Core;
using PepperDash.Core.Logging;
using PepperDash.Essentials.Core.Config;

namespace PepperDash.Essentials.Core.DeviceTypeInterfaces;

/// <summary>
/// Reports Essentials devices to AWS IoT. The implementation lives in the PepperDash.Essentials.Iot project and
/// owns the connection, the shadow, the topics and every check. Devices are reported through the interfaces they
/// implement; there is no way to send arbitrary data through this contract.
/// </summary>
public interface IIotPushController : IKeyed
{
    /// <summary>
    /// Creates the IoT features the processor switches on that the device qualifies for by the interfaces it
    /// implements, unless the device's config drops it from IoT. Called for every <see cref="EssentialsDevice"/>
    /// during activation.
    /// </summary>
    /// <param name="device">The device to add features for.</param>
    void AddFeaturesForDevice(EssentialsDevice device);
}

/// <summary>
/// The device-level IoT setting, <c>properties.iot</c>, as far as Essentials.Core needs it: to say once, when the
/// program has no IoT controller, that devices set up for IoT are not reported.
/// </summary>
public static class IotDeviceSettings
{
    /// <summary>
    /// The key under a device's <c>properties</c>.
    /// </summary>
    public const string PropertyName = "iot";

    private static int _offLogged;

    /// <summary>
    /// Whether the device's config has an <c>iot</c> section that does not set <c>enabled</c> to false.
    /// </summary>
    public static bool HasIotEnabled(DeviceConfig config)
    {
        if (!(config?.Properties is JObject properties) || !(properties[PropertyName] is JObject section))
            return false;

        var enabled = section["enabled"];
        return enabled == null || enabled.Type == JTokenType.Null || enabled.ToObject<bool>();
    }

    /// <summary>
    /// Called for a device when the program has no IoT controller. Logs once per program, at information, when the
    /// device has IoT enabled in its config. Never throws.
    /// </summary>
    internal static void NoteNoController(EssentialsDevice device)
    {
        try
        {
            NoteNoController(device, ConfigReader.ConfigObject?.Devices?.FirstOrDefault(d =>
                d.Key != null && d.Key.Equals(device.Key, StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception ex)
        {
            device.LogDebug("IoT: could not read the config of {device}: {message}", device.Key, ex.Message);
        }
    }

    /// <summary>
    /// <see cref="NoteNoController(EssentialsDevice)"/> with the device's config already found. Internal for tests.
    /// </summary>
    internal static void NoteNoController(EssentialsDevice device, DeviceConfig config)
    {
        try
        {
            if (!HasIotEnabled(config)) return;
            if (Interlocked.Exchange(ref _offLogged, 1) == 1) return;

            device.LogInformation(
                "IoT is off: there is no iotpush device, so {device} and every other device with IoT enabled is not reported",
                device.Key);
        }
        catch (Exception ex)
        {
            device.LogDebug("IoT: could not read the iot settings of {device}: {message}", device.Key, ex.Message);
        }
    }

    /// <summary>
    /// For tests: allows the once-per-program log again.
    /// </summary>
    internal static void ResetOffLogged() => Interlocked.Exchange(ref _offLogged, 0);
}
