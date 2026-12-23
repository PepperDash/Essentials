using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using PepperDash.Core.Logging;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.DeviceInfo;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// One device's entry under <c>devices.d{n}</c> of the <c>native-device</c> shadow, <c>n</c> being the device's
/// position in the <c>iotnative</c> config's <c>features.comm-status.devices</c> (spec 0.4.0, <c>devices-state.json</c>). Null
/// properties are left out.
/// </summary>
internal sealed class CommStatusEntry
{
    /// <summary>
    /// The device's key in the Essentials config.
    /// </summary>
    [JsonProperty("key")]
    public string Key { get; set; }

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
/// State feature <c>comm-status</c>: a device's communication status and identity, under <c>devices.d{n}</c> of the
/// <c>native-device</c> shadow. Only the devices the <c>iotnative</c> config's <c>features.comm-status.devices</c> lists, in
/// order: the first under <c>devices.d1</c>, up to <see cref="MaxDevices"/>. Each must have
/// <see cref="ICommunicationMonitor"/> or <see cref="IOnline"/>; identity comes from <see cref="IDeviceInfoProvider"/>
/// when the device has it.
/// </summary>
/// <remarks>
/// <para>
/// Fixed slots instead of device keys so every processor writes the same paths: Portal defines one property per path
/// (as it does for numbered channels, <c>channels.ch16.name</c>). The entry's <c>key</c> says which device holds the slot.
/// </para>
/// <para>
/// Status comes from the communication monitor when the device has one; a device with only <see cref="IOnline"/> is
/// <c>ok</c> when online and <c>error</c> when offline. The framework sends only what changed. At connect, a slot no
/// device holds any more is deleted, and so is any field a slot's earlier device left that its device now lacks.
/// </para>
/// </remarks>
internal sealed class CommStatusFeature : IotStateFeature<CommStatusEntry>
{
    public const string FeatureName = "comm-status";

    public const string Section = "devices";

    /// <summary>
    /// The most devices reported, slots <c>d1</c> to <c>d16</c>. A decided limit.
    /// </summary>
    public const int MaxDevices = 16;

    /// <summary>
    /// The shadow the feature writes.
    /// </summary>
    public static readonly IotShadow FeatureShadow = IotShadow.NativeDevice;

    private readonly string _slot;
    private readonly string _deviceType;
    private readonly Func<DateTime> _utcNow;
    private readonly object _lock = new object();

    private string _status;
    private string _since;

    /// <param name="device">A device with <see cref="ICommunicationMonitor"/> or <see cref="IOnline"/>.</param>
    /// <param name="slot">Its slot, <c>d1</c> to <c>d16</c> (<see cref="SlotFor"/>).</param>
    /// <param name="deviceType">The device's <c>type</c> in the config; left out when null.</param>
    /// <param name="utcNow">Clock for <c>since</c>. Defaults to <see cref="DateTime.UtcNow"/>.</param>
    public CommStatusFeature(EssentialsDevice device, string slot, string deviceType, Func<DateTime> utcNow = null)
        : base(FeatureName, FeatureShadow, Section, device)
    {
        if (!(device is ICommunicationMonitor) && !(device is IOnline))
            throw new ArgumentException($"{device.Key} has neither ICommunicationMonitor nor IOnline", nameof(device));
        if (!IsSlot(slot))
            throw new ArgumentException($"slot '{slot}' is not d1 to d{MaxDevices}", nameof(slot));

        _slot = slot;
        _deviceType = deviceType;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>
    /// The device's slot, <c>d1</c> to <c>d16</c>: its entry is <c>devices.{slot}</c>.
    /// </summary>
    public override string EntryKey => _slot;

    /// <summary>
    /// Whether a device qualifies: it has <see cref="ICommunicationMonitor"/> or <see cref="IOnline"/>.
    /// </summary>
    public static bool Qualifies(EssentialsDevice device) => device is ICommunicationMonitor || device is IOnline;

    /// <summary>
    /// The registry's factory: the feature for a device <c>features.comm-status.devices</c> lists, in its slot; null for any other
    /// device, which is then not reported.
    /// </summary>
    public static CommStatusFeature Create(EssentialsDevice device, IotNativeConfig config, string deviceType,
        Func<DateTime> utcNow = null)
    {
        var slot = SlotFor(config?.DevicesFor(FeatureName), device.Key);
        return slot == null ? null : new CommStatusFeature(device, slot, deviceType, utcNow);
    }

    /// <summary>
    /// The slot of the device with <paramref name="deviceKey"/>: <c>d{n}</c> for its first position <c>n</c> in
    /// <paramref name="listed"/> (case ignored), within the first <see cref="MaxDevices"/>. Null when it is not there.
    /// </summary>
    public static string SlotFor(IReadOnlyList<string> listed, string deviceKey)
    {
        if (listed == null || string.IsNullOrEmpty(deviceKey)) return null;

        var count = Math.Min(listed.Count, MaxDevices);
        for (var i = 0; i < count; i++)
        {
            if (string.Equals(listed[i], deviceKey, StringComparison.OrdinalIgnoreCase))
                return $"d{i + 1}";
        }

        return null;
    }

    private static bool IsSlot(string slot) =>
        slot != null && slot.Length > 1 && slot[0] == 'd' && int.TryParse(slot.Substring(1), out var n)
        && n >= 1 && n <= MaxDevices && slot == $"d{n}";

    /// <summary>
    /// The registry's check once every device has had its features added: a warning for each problem in
    /// <c>features.comm-status.devices</c> (more than <see cref="MaxDevices"/> keys, a key listed twice, a listed device not
    /// reported and why). Every slot it names but cannot fill stays empty.
    /// </summary>
    public static void Review(IotFeatureReview review)
    {
        var listed = review.Config.DevicesFor(FeatureName);
        var log = review.Log;

        if (listed.Count == 0)
        {
            // The controller already warned that features.comm-status.devices lists no device.
            return;
        }

        if (listed.Count > MaxDevices)
            log.LogWarning("IoT comm-status: features.comm-status.devices lists {count} devices; only the first {max} are reported, the rest are ignored: {ignored}",
                listed.Count, MaxDevices, string.Join(", ", listed.Skip(MaxDevices)));

        for (var i = 0; i < Math.Min(listed.Count, MaxDevices); i++)
        {
            var key = listed[i];
            var slot = $"d{i + 1}";

            var first = SlotFor(listed, key);
            if (first != null && first != slot)
            {
                log.LogWarning("IoT comm-status: {device} is listed again for slot {slot}, which stays empty; it is reported only in {first}",
                    key, slot, first);
                continue;
            }

            var why = review.WhyNotReported(key);
            if (why != null)
                log.LogWarning("IoT comm-status: {device} is not reported and slot {slot} stays empty: {reason}",
                    key, slot, why);
        }
    }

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
                Key = Device.Key,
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
