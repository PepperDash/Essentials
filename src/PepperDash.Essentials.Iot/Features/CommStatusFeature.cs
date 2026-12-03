using System;
using System.Linq;
using Newtonsoft.Json;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.DeviceInfo;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// One device's entry under <c>devices.{deviceKey}</c> of the <c>essentials-push</c> shadow (spec 0.1.0,
/// <c>devices-state.json</c>). Null properties are left out.
/// </summary>
internal sealed class CommStatusEntry
{
    [JsonProperty("name")]
    public string Name { get; set; }

    /// <summary>
    /// The device's <c>type</c> in the Essentials config.
    /// </summary>
    [JsonProperty("type")]
    public string Type { get; set; }

    /// <summary>
    /// <c>ok</c>, <c>warning</c>, <c>error</c> or <c>unknown</c>.
    /// </summary>
    [JsonProperty("status")]
    public string Status { get; set; }

    /// <remarks>
    /// Nested under the device, never at the top of <c>reported</c>: Portal reads a top-level <c>online</c> as
    /// polled liveness.
    /// </remarks>
    [JsonProperty("online")]
    public bool? Online { get; set; }

    [JsonProperty("message")]
    public string Message { get; set; }

    /// <summary>
    /// When <see cref="Status"/> last changed, UTC, ISO 8601.
    /// </summary>
    [JsonProperty("since")]
    public string Since { get; set; }

    [JsonProperty("identity")]
    public CommStatusIdentity Identity { get; set; }
}

/// <summary>
/// What the device reports about itself (spec <c>common.json</c> <c>deviceIdentity</c>). Fields the device does not
/// provide are left out.
/// </summary>
internal sealed class CommStatusIdentity
{
    [JsonProperty("serialNumber")]
    public string SerialNumber { get; set; }

    /// <summary>
    /// Lower case, colon separated.
    /// </summary>
    [JsonProperty("macAddress")]
    public string MacAddress { get; set; }

    [JsonProperty("hostName")]
    public string HostName { get; set; }

    [JsonProperty("ipAddress")]
    public string IpAddress { get; set; }

    [JsonProperty("firmwareVersion")]
    public string FirmwareVersion { get; set; }
}

/// <summary>
/// State feature <c>comm-status</c>: a device's communication status and identity, under <c>devices.{deviceKey}</c> of
/// the <c>essentials-push</c> shadow. For any device with <see cref="ICommunicationMonitor"/> or <see cref="IOnline"/>;
/// identity comes from <see cref="IDeviceInfoProvider"/> when the device has it.
/// </summary>
/// <remarks>
/// Status comes from the communication monitor when the device has one; a device with only <see cref="IOnline"/> is
/// <c>ok</c> when online and <c>error</c> when offline. The framework sends only what changed.
/// </remarks>
internal sealed class CommStatusFeature : IotStateFeature<CommStatusEntry>
{
    public const string FeatureName = "comm-status";

    public const string Section = "devices";

    /// <summary>
    /// The shadow the feature writes.
    /// </summary>
    public static readonly IotShadow FeatureShadow = IotShadow.EssentialsPush;

    private readonly string _deviceType;
    private readonly Func<DateTime> _utcNow;
    private readonly object _lock = new object();

    private string _status;
    private string _since;

    /// <param name="device">A device with <see cref="ICommunicationMonitor"/> or <see cref="IOnline"/>.</param>
    /// <param name="deviceType">The device's <c>type</c> in the config; left out when null.</param>
    /// <param name="utcNow">Clock for <c>since</c>. Defaults to <see cref="DateTime.UtcNow"/>.</param>
    public CommStatusFeature(EssentialsDevice device, string deviceType, Func<DateTime> utcNow = null)
        : base(FeatureName, FeatureShadow, Section, device)
    {
        if (!(device is ICommunicationMonitor) && !(device is IOnline))
            throw new ArgumentException($"{device.Key} has neither ICommunicationMonitor nor IOnline", nameof(device));

        _deviceType = deviceType;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>
    /// Whether a device qualifies: it has <see cref="ICommunicationMonitor"/> or <see cref="IOnline"/>.
    /// </summary>
    public static bool Qualifies(EssentialsDevice device) => device is ICommunicationMonitor || device is IOnline;

    protected override void Start()
    {
        var monitor = (Device as ICommunicationMonitor)?.CommunicationMonitor;
        if (monitor != null)
            monitor.StatusChange += (s, e) => ReportState(GetCurrentState());
        else if (Device is IOnline online && online.IsOnline != null)
            online.IsOnline.OutputChange += (s, e) => ReportState(GetCurrentState());

        if (Device is IDeviceInfoProvider info)
            info.DeviceInfoChanged += (s, e) => ReportState(GetCurrentState());
    }

    protected override CommStatusEntry GetCurrentState()
    {
        var (status, online, message) = ReadStatus();

        lock (_lock)
        {
            if (status != _status)
            {
                _status = status;
                _since = IotTime.ToSeconds(_utcNow());
            }

            return new CommStatusEntry
            {
                Name = Device.Name,
                Type = Blank(_deviceType),
                Status = status,
                Online = online,
                Message = Blank(message),
                Since = _since,
                Identity = ReadIdentity((Device as IDeviceInfoProvider)?.DeviceInfo),
            };
        }
    }

    /// <summary>
    /// Status, online and message from the communication monitor when there is one, otherwise from
    /// <see cref="IOnline"/>.
    /// </summary>
    private (string Status, bool? Online, string Message) ReadStatus()
    {
        var monitor = (Device as ICommunicationMonitor)?.CommunicationMonitor;
        if (monitor != null)
            return (ToStatus(monitor.Status), monitor.IsOnlineFeedback?.BoolValue, monitor.Message);

        if (Device is IOnline online && online.IsOnline != null)
            return (online.IsOnline.BoolValue ? "ok" : "error", online.IsOnline.BoolValue, null);

        return ("unknown", null, null);
    }

    internal static string ToStatus(MonitorStatus status)
    {
        switch (status)
        {
            case MonitorStatus.IsOk: return "ok";
            case MonitorStatus.InWarning: return "warning";
            case MonitorStatus.InError: return "error";
            default: return "unknown";
        }
    }

    /// <summary>
    /// Null when the device provides nothing.
    /// </summary>
    internal static CommStatusIdentity ReadIdentity(DeviceInfo info)
    {
        if (info == null) return null;

        var identity = new CommStatusIdentity
        {
            SerialNumber = Blank(info.SerialNumber),
            MacAddress = NormalizeMac(info.MacAddress),
            HostName = Blank(info.HostName),
            IpAddress = Blank(info.IpAddress),
            FirmwareVersion = Blank(info.FirmwareVersion),
        };

        return identity.SerialNumber == null && identity.MacAddress == null && identity.HostName == null
            && identity.IpAddress == null && identity.FirmwareVersion == null
            ? null
            : identity;
    }

    /// <summary>
    /// Twelve hex digits in any common layout (<c>AA-BB-…</c>, <c>aabb.ccdd.eeff</c>, <c>AABBCCDDEEFF</c>) as
    /// <c>aa:bb:cc:dd:ee:ff</c>. Null for anything else.
    /// </summary>
    internal static string NormalizeMac(string mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return null;

        var hex = new string(mac.Where(c => c != ':' && c != '-' && c != '.' && !char.IsWhiteSpace(c)).ToArray())
            .ToLowerInvariant();
        if (hex.Length != 12 || !hex.All(Uri.IsHexDigit)) return null;

        return string.Join(":", Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2)));
    }

    private static string Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
