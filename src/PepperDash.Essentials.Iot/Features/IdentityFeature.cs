using System;
using Crestron.SimplSharp;
using PepperDash.Core.Logging;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.DeviceInfo;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// State feature <c>identity</c>: what the processor running the program reports about itself (serial number, MAC
/// address, host name, IP address of its LAN adapter), at <c>reported.identity</c> of the <c>native-device</c> shadow
/// (spec <c>common.json</c> <c>deviceIdentity</c>). Lets Portal show the processor's address and identifiers for a device
/// that is only native, with no polling.
/// </summary>
/// <remarks>
/// <para>
/// Read in full at every connect. A new IP address breaks the MQTT connection, and the reconnect reports the new one, so
/// the feature needs no network event of its own.
/// </para>
/// <para>
/// One fixed path on every processor (<see cref="EntryKey"/> is null), created only for the <c>iotnative</c> device.
/// Self-contained: removing this file and its registry entry removes the feature.
/// </para>
/// </remarks>
internal sealed class IdentityFeature : IotStateFeature<CommStatusIdentity>
{
    public const string FeatureName = "identity";

    public const string Section = "identity";

    /// <summary>
    /// The shadow the feature writes.
    /// </summary>
    public static readonly IotShadow FeatureShadow = IotShadow.NativeDevice;

    private readonly Func<DeviceInfo> _read;

    /// <param name="device">The iotnative device.</param>
    /// <param name="read">Reads the processor's identity. Defaults to the processor's LAN adapter and serial number.</param>
    public IdentityFeature(EssentialsDevice device, Func<DeviceInfo> read = null)
        : base(FeatureName, FeatureShadow, Section, device)
    {
        _read = read ?? ReadProcessor;
    }

    /// <summary>
    /// Null: the entry is the whole <c>identity</c> section.
    /// </summary>
    public override string EntryKey => null;

    /// <summary>
    /// Only the iotnative device: the identity is the processor's.
    /// </summary>
    public static bool Qualifies(EssentialsDevice device) => device is IotNativeDevice;

    protected override void Start()
    {
    }

    protected override CommStatusIdentity GetCurrentState()
    {
        DeviceInfo info;
        try
        {
            info = _read();
        }
        catch (Exception ex)
        {
            this.LogWarning("IoT identity: could not read the processor's identity: {message}", ex.Message);
            return null;
        }

        return CommStatusFeature.ReadIdentity(info);
    }

    private static DeviceInfo ReadProcessor()
    {
        var adapter = CrestronEthernetHelper.GetAdapterdIdForSpecifiedAdapterType(EthernetAdapterType.EthernetLANAdapter);
        string Get(CrestronEthernetHelper.ETHERNET_PARAMETER_TO_GET parameter) =>
            CrestronEthernetHelper.GetEthernetParameter(parameter, adapter);

        return new DeviceInfo
        {
            SerialNumber = CrestronEnvironment.SystemInfo.SerialNumber,
            MacAddress = Get(CrestronEthernetHelper.ETHERNET_PARAMETER_TO_GET.GET_MAC_ADDRESS),
            HostName = Get(CrestronEthernetHelper.ETHERNET_PARAMETER_TO_GET.GET_HOSTNAME),
            IpAddress = Get(CrestronEthernetHelper.ETHERNET_PARAMETER_TO_GET.GET_CURRENT_IP_ADDRESS),
        };
    }
}
