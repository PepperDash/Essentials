using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using PepperDash.Core;
using PepperDash.Core.Logging;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.Config;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// Creates the IoT features each device opted in to, from <see cref="IotFeatureFactoryRegistry"/>, and carries
/// their data to the sink: state through one <see cref="IotShadowWriter"/> per shadow in use, events in the spec
/// envelope. Every topic passes <see cref="IotTopicGuard"/>. Features
/// reach it only through <see cref="IIotFeatureHost"/>; nothing outside this assembly can publish.
/// </summary>
/// <remarks>
/// The <c>iotpush</c> device (<see cref="IotPushDevice"/>) owns one of these and is its sink.
/// </remarks>
internal sealed class IotFeatureController : IIotPushController, IIotFeatureHost, IDisposable
{
    /// <summary>
    /// How long changes are collected before one shadow update is sent.
    /// </summary>
    public static readonly TimeSpan DefaultCoalesceWindow = TimeSpan.FromSeconds(1);

    private readonly IIotSink _sink;
    private readonly IReadOnlyList<IotFeatureFactoryEntry> _entries;
    private readonly Func<string, DeviceConfig> _getDeviceConfig;
    private readonly Func<DateTime> _utcNow;
    private readonly TimeSpan _coalesceWindow;
    private readonly object _lock = new object();
    private readonly List<IotFeature> _features = new List<IotFeature>();

    /// <summary>
    /// One writer per shadow that at least one feature uses, created with the first such feature.
    /// </summary>
    private readonly Dictionary<IotShadow, IotShadowWriter> _writers = new Dictionary<IotShadow, IotShadowWriter>();

    /// <summary>
    /// Which feature owns each section of each shadow, so two features never overwrite each other's entries.
    /// </summary>
    private readonly Dictionary<(string Shadow, string Section), string> _sectionOwners =
        new Dictionary<(string, string), string>();

    /// <inheritdoc />
    public string Key { get; }

    /// <summary>
    /// The features created so far.
    /// </summary>
    public IReadOnlyList<IotFeature> Features
    {
        get { lock (_lock) return _features.ToList(); }
    }

    /// <param name="key">Key used in log lines, normally the <c>iotpush</c> device's key.</param>
    /// <param name="sink">The connection.</param>
    /// <param name="entries">The feature registry. Defaults to <see cref="IotFeatureFactoryRegistry.Entries"/>.</param>
    /// <param name="getDeviceConfig">Finds a device's config by key. Defaults to the loaded Essentials config.</param>
    /// <param name="coalesceWindow">Defaults to <see cref="DefaultCoalesceWindow"/>.</param>
    /// <param name="utcNow">Clock for event timestamps. Defaults to <see cref="DateTime.UtcNow"/>.</param>
    public IotFeatureController(
        string key,
        IIotSink sink,
        IEnumerable<IotFeatureFactoryEntry> entries = null,
        Func<string, DeviceConfig> getDeviceConfig = null,
        TimeSpan? coalesceWindow = null,
        Func<DateTime> utcNow = null)
    {
        Key = key;
        if (sink == null) throw new ArgumentNullException(nameof(sink));
        _entries = (entries ?? IotFeatureFactoryRegistry.Entries).ToList();
        _sink = new IotTopicGuard(sink, this, _entries.Select(e => e.FeatureKey));
        _getDeviceConfig = getDeviceConfig ?? FindLoadedDeviceConfig;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _coalesceWindow = coalesceWindow ?? DefaultCoalesceWindow;

        var duplicate = _entries.GroupBy(e => e.FeatureKey).FirstOrDefault(g => g.Count() > 1);
        if (duplicate != null)
            throw new ArgumentException($"IoT feature key '{duplicate.Key}' is registered more than once", nameof(entries));

        _sink.Connected += (s, e) => ReportAllState();
    }

    /// <inheritdoc />
    public void AddFeaturesForDevice(EssentialsDevice device)
    {
        if (device == null) return;

        IotDeviceConfig optIn;
        try
        {
            optIn = IotDeviceConfig.From(_getDeviceConfig(device.Key));
        }
        catch (Exception ex)
        {
            this.LogError(ex, "IoT config for {device} could not be read; nothing reported for it", device.Key);
            return;
        }

        if (!optIn.Enabled) return;

        foreach (var unknown in optIn.Features.Where(f => _entries.All(e => e.FeatureKey != f)))
            this.LogWarning("IoT feature {feature} in the config of {device} does not exist", unknown, device.Key);

        foreach (var entry in _entries)
        {
            if (!optIn.Includes(entry.FeatureKey)) continue;

            if (!entry.Matches(device))
            {
                this.LogWarning("IoT feature {feature} is listed for {device}, which does not implement {interface}",
                    entry.FeatureKey, device.Key, entry.InterfaceType.Name);
                continue;
            }

            AddFeature(entry, device);
        }
    }

    private void AddFeature(IotFeatureFactoryEntry entry, EssentialsDevice device)
    {
        IotFeature feature;
        lock (_lock)
        {
            if (_features.Any(f => f.Device == device && f.FeatureKey == entry.FeatureKey)) return;

            try
            {
                feature = entry.Factory(device);
            }
            catch (Exception ex)
            {
                this.LogError(ex, "IoT feature {feature} could not be created for {device}", entry.FeatureKey, device.Key);
                return;
            }

            if (feature == null) return;

            if (feature.FeatureKey != entry.FeatureKey)
            {
                this.LogError("IoT feature for {device} has key {actual}, but its registry entry is {expected}; not added",
                    device.Key, feature.FeatureKey, entry.FeatureKey);
                return;
            }

            if (feature is IotStateFeature state)
            {
                if (!IotShadow.IsKnown(state.Shadow))
                {
                    this.LogError("IoT feature {feature} names shadow {shadow}, which is not on the framework's list; not added",
                        state.FeatureKey, state.Shadow?.Name);
                    return;
                }

                var section = (state.Shadow.Name, state.SectionKey);
                if (_sectionOwners.TryGetValue(section, out var owner) && owner != state.FeatureKey)
                {
                    this.LogError("IoT feature {feature} wants section {section} of {shadow}, which {owner} already owns; not added",
                        state.FeatureKey, state.SectionKey, state.Shadow.Name, owner);
                    return;
                }
                _sectionOwners[section] = state.FeatureKey;

                if (!_writers.ContainsKey(state.Shadow))
                    _writers[state.Shadow] = new IotShadowWriter(this, _sink, state.Shadow, _coalesceWindow);
            }

            _features.Add(feature);
        }

        try
        {
            feature.Attach(this);
        }
        catch (Exception ex)
        {
            this.LogError(ex, "IoT feature {feature} failed to start for {device}", entry.FeatureKey, device.Key);
            lock (_lock) _features.Remove(feature);
            return;
        }

        this.LogInformation("IoT feature {feature} added for {device}", entry.FeatureKey, device.Key);

        // Added after the connection came up: send its state now rather than at the next connect.
        if (feature is IotStateFeature added && _sink.IsConnected)
        {
            var current = SafeBuild(added);
            if (current != null) WriterFor(added).Report(added.SectionKey, added.Device.Key, current);
        }
    }

    /// <summary>
    /// Sends every state feature's entry in full, one update per shadow. Runs at each connect.
    /// </summary>
    private void ReportAllState()
    {
        foreach (var shadow in Features.OfType<IotStateFeature>().GroupBy(f => f.Shadow))
        {
            var entries = new List<(string, string, JObject)>();
            foreach (var feature in shadow)
            {
                var current = SafeBuild(feature);
                if (current != null) entries.Add((feature.SectionKey, feature.Device.Key, current));
            }

            if (entries.Count > 0) WriterFor(shadow.First()).ReportFull(entries);
        }
    }

    private IotShadowWriter WriterFor(IotStateFeature feature)
    {
        lock (_lock) return _writers[feature.Shadow];
    }

    private JObject SafeBuild(IotStateFeature feature)
    {
        try
        {
            return feature.BuildCurrentEntry();
        }
        catch (Exception ex)
        {
            this.LogError(ex, "IoT feature {key} failed to read its state", feature.Key);
            return null;
        }
    }

    void IIotFeatureHost.ReportState(IotStateFeature feature, JObject entry)
    {
        WriterFor(feature).Report(feature.SectionKey, feature.Device.Key, entry);
    }

    void IIotFeatureHost.PublishEvent(IotEventFeature feature, string eventName, string schemaVersion, JObject data, string correlationId)
    {
        if (!_sink.IsConnected)
        {
            this.LogWarning("IoT not connected; event {feature}.{event} from {device} dropped",
                feature.FeatureKey, eventName, feature.Device.Key);
            return;
        }

        if (!IotLimits.IsValidThingName(_sink.ThingName))
        {
            this.LogError("IoT thing name '{thingName}' cannot be used in a topic; event {feature}.{event} not sent",
                _sink.ThingName, feature.FeatureKey, eventName);
            return;
        }

        var topic = IotTopics.Event(_sink.ThingName, feature.FeatureKey, eventName);
        var topicProblem = IotLimits.CheckTopic(topic);
        if (topicProblem != null)
        {
            this.LogError("IoT event {feature}.{event} not sent: {problem}", feature.FeatureKey, eventName, topicProblem);
            return;
        }

        var envelope = new JObject
        {
            ["type"] = $"{feature.FeatureKey}.{eventName}",
            ["schemaVersion"] = schemaVersion,
            ["messageId"] = Guid.NewGuid().ToString(),
            ["timestamp"] = _utcNow().ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
        };
        if (correlationId != null) envelope["correlationId"] = correlationId;
        envelope["data"] = data;

        var payload = IotJson.Compact(envelope);
        var bytes = IotLimits.Utf8Bytes(payload);
        if (bytes > IotLimits.MaxPayloadBytes)
        {
            this.LogError("IoT event {feature}.{event} not sent: {bytes} bytes, over the {limit}-byte payload limit",
                feature.FeatureKey, eventName, bytes, IotLimits.MaxPayloadBytes);
            return;
        }

        try
        {
            _sink.Publish(topic, payload, IotLimits.Qos);
        }
        catch (Exception ex)
        {
            this.LogError(ex, "IoT event {feature}.{event} failed to publish", feature.FeatureKey, eventName);
        }
    }

    /// <summary>
    /// Sends pending state now instead of at the end of the coalesce window. For tests.
    /// </summary>
    internal void FlushState()
    {
        List<IotShadowWriter> writers;
        lock (_lock) writers = _writers.Values.ToList();
        foreach (var writer in writers) writer.Flush();
    }

    private static DeviceConfig FindLoadedDeviceConfig(string deviceKey) =>
        ConfigReader.ConfigObject?.Devices?.FirstOrDefault(d =>
            d.Key != null && d.Key.Equals(deviceKey, StringComparison.OrdinalIgnoreCase));

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var writer in _writers.Values) writer.Dispose();
        }
    }
}
