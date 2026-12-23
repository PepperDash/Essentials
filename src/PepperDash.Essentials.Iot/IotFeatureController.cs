using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using PepperDash.Core;
using PepperDash.Core.Logging;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.Config;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// Creates, for each device, the features the <c>iotnative</c> config's <c>features</c> switches on for it (a
/// device-level feature only for the device keys it lists) that the device qualifies for, from
/// <see cref="IotFeatureFactoryRegistry"/>, and carries
/// their data to the sink: state through one <see cref="IotShadowWriter"/> per shadow in use, events in the spec
/// envelope. For each shadow in use it subscribes to the shadow's replies and deltas, sends an empty <c>get</c> at
/// every connect, and hands each desired feature only its own entry. Every topic passes <see cref="IotTopicGuard"/>.
/// Features reach it only through <see cref="IIotFeatureHost"/>; nothing outside this assembly can publish.
/// A shadow is in use when a feature here writes it, or when a state feature the processor has switched off wrote
/// it: at each connect the section of a switched-off feature is deleted if the cloud copy still has it.
/// </summary>
/// <remarks>
/// The <c>iotnative</c> device (<see cref="IotNativeDevice"/>) owns one of these and is its sink.
/// </remarks>
internal sealed class IotFeatureController : IIotNativeController, IIotFeatureHost, IDisposable
{
    /// <summary>
    /// How long changes are collected before one shadow update is sent.
    /// </summary>
    public static readonly TimeSpan DefaultCoalesceWindow = TimeSpan.FromSeconds(1);

    private readonly IIotSink _sink;
    private readonly IReadOnlyList<IotFeatureFactoryEntry> _entries;

    /// <summary>
    /// The registry entries the processor switches on in its <c>features</c>.
    /// </summary>
    private readonly IReadOnlyList<IotFeatureFactoryEntry> _enabled;

    /// <summary>
    /// The state and desired features in the registry that the processor does not switch on. Their sections are
    /// deleted from the cloud copy at connect.
    /// </summary>
    private readonly IReadOnlyList<IotFeatureFactoryEntry> _switchedOff;
    private readonly IotNativeConfig _config;

    /// <summary>
    /// Every device handed to <see cref="AddFeaturesForDevice"/>, by key (case ignored). For
    /// <see cref="AllDevicesAdded"/>.
    /// </summary>
    private readonly Dictionary<string, EssentialsDevice> _seen =
        new Dictionary<string, EssentialsDevice>(StringComparer.OrdinalIgnoreCase);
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

    /// <summary>
    /// The inbound topics of each shadow in use, to tell what a message is.
    /// </summary>
    private readonly Dictionary<string, (IotShadow Shadow, IotShadowTopic Which)> _inboundTopics =
        new Dictionary<string, (IotShadow, IotShadowTopic)>(StringComparer.Ordinal);

    /// <summary>
    /// The command topics subscribed to, to tell which feature and command a message is for.
    /// </summary>
    private readonly Dictionary<string, (string Feature, string Command)> _commandTopics =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal);

    /// <summary>
    /// The <c>messageId</c>s of the most recent commands handled, oldest first, so a QoS 1 duplicate is not applied
    /// twice.
    /// </summary>
    private readonly LinkedList<string> _recentCommandIds = new LinkedList<string>();
    private readonly HashSet<string> _recentCommandIdSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private const int RecentCommandIdCount = 100;

    private readonly Action<Action> _dispatchInbound;
    private readonly object _inboundLock = new object();
    private Task _inboundTail = Task.CompletedTask;

    /// <inheritdoc />
    public string Key { get; }

    /// <summary>
    /// What was sent, dropped and received, for <c>iotstatus</c>.
    /// </summary>
    public IotCounters Counters { get; } = new IotCounters();

    /// <summary>
    /// The feature keys the processor switches on that exist in the registry, in registry order.
    /// </summary>
    public IReadOnlyList<string> EnabledFeatureKeys => _enabled.Select(e => e.FeatureKey).ToList();

    /// <summary>
    /// The features created so far.
    /// </summary>
    public IReadOnlyList<IotFeature> Features
    {
        get { lock (_lock) return _features.ToList(); }
    }

    /// <param name="key">Key used in log lines, normally the <c>iotnative</c> device's key.</param>
    /// <param name="sink">The connection.</param>
    /// <param name="config">The <c>iotnative</c> device's config: its <c>features</c> say which features are on and, for
    /// a device-level feature, for which devices. It is also handed to each feature factory. Null: nothing is on.</param>
    /// <param name="entries">The feature registry. Defaults to <see cref="IotFeatureFactoryRegistry.Entries"/>.</param>
    /// <param name="coalesceWindow">Defaults to <see cref="DefaultCoalesceWindow"/>.</param>
    /// <param name="utcNow">Clock for event timestamps. Defaults to <see cref="DateTime.UtcNow"/>.</param>
    /// <param name="dispatchInbound">Runs the handling of each inbound message. Defaults to one at a time, in order,
    /// off the connection's receive thread. Tests pass one that runs it at once.</param>
    public IotFeatureController(
        string key,
        IIotSink sink,
        IotNativeConfig config,
        IEnumerable<IotFeatureFactoryEntry> entries = null,
        TimeSpan? coalesceWindow = null,
        Func<DateTime> utcNow = null,
        Action<Action> dispatchInbound = null)
    {
        Key = key;
        _config = config ?? new IotNativeConfig();
        if (sink == null) throw new ArgumentNullException(nameof(sink));
        _entries = (entries ?? IotFeatureFactoryRegistry.Entries).ToList();
        _sink = new IotTopicGuard(sink, this, _entries.Select(e => e.FeatureKey));
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _coalesceWindow = coalesceWindow ?? DefaultCoalesceWindow;
        _dispatchInbound = dispatchInbound ?? InOrder;

        var duplicate = _entries.GroupBy(e => e.FeatureKey).FirstOrDefault(g => g.Count() > 1);
        if (duplicate != null)
            throw new ArgumentException($"IoT feature key '{duplicate.Key}' is registered more than once", nameof(entries));

        var listed = new HashSet<string>(_config.FeatureNames(), StringComparer.Ordinal);
        _enabled = _entries.Where(e => listed.Contains(e.FeatureKey)).ToList();
        foreach (var unknown in listed.Where(f => _entries.All(e => e.FeatureKey != f)))
            this.LogWarning("IoT feature {feature} in the iotnative features does not exist; ignored", unknown);

        foreach (var entry in _enabled)
        {
            var devices = _config.DevicesFor(entry.FeatureKey);
            if (entry.DeviceScoped && devices.Count == 0)
                this.LogWarning("IoT feature {feature} is on, but features.{feature}.devices in the iotnative config lists " +
                    "no device; no device is reported", entry.FeatureKey, entry.FeatureKey);
            else if (!entry.DeviceScoped && devices.Count > 0)
                this.LogWarning("IoT feature {feature} is a processor-level feature; its devices list is ignored",
                    entry.FeatureKey);
        }

        // A section an enabled feature also declares is that feature's: never deleted for the one switched off.
        _switchedOff = _entries
            .Where(e => e.Shadow != null && !listed.Contains(e.FeatureKey))
            .Where(e => !_enabled.Any(on => on.Shadow == e.Shadow && on.SectionKey == e.SectionKey))
            .ToList();

        _sink.Connected += (s, e) => OnConnected();
        _sink.MessageReceived += (s, message) => _dispatchInbound(() => HandleInbound(message));

        // Watch the shadows switched-off features wrote, so the get reply at each connect shows what to delete.
        foreach (var shadow in _switchedOff.Select(e => e.Shadow).Distinct())
        {
            bool added;
            lock (_lock)
            {
                added = !_writers.ContainsKey(shadow);
                if (added) _writers[shadow] = new IotShadowWriter(this, _sink, shadow, _coalesceWindow, Counters);
            }
            if (added) UseShadow(shadow);
        }
    }

    /// <inheritdoc />
    public void AddFeaturesForDevice(EssentialsDevice device)
    {
        if (device == null) return;

        if (_enabled.Count == 0) return;

        lock (_lock) _seen[device.Key] = device;

        foreach (var entry in _enabled)
        {
            // Only the devices the config names; the ones it names that are not reported are logged after all devices.
            if (entry.DeviceScoped && !_config.ListsDevice(entry.FeatureKey, device.Key)) continue;

            // Most devices don't implement most interfaces: not qualifying is normal, not worth a log line.
            if (entry.Matches(device)) AddFeature(entry, device);
        }
    }

    private void AddFeature(IotFeatureFactoryEntry entry, EssentialsDevice device)
    {
        IotFeature feature;
        IotShadow newShadow = null;
        lock (_lock)
        {
            if (_features.Any(f => f.Device == device && f.FeatureKey == entry.FeatureKey)) return;

            try
            {
                feature = entry.Factory(device, _config);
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

            var writes = feature as IotStateFeature;
            if (writes?.Shadow != entry.Shadow || writes?.SectionKey != entry.SectionKey)
            {
                this.LogError("IoT feature {feature} for {device} writes {actual}, but its registry entry says {expected}; not added",
                    entry.FeatureKey, device.Key,
                    writes == null ? "no shadow" : $"{writes.Shadow?.Name}.{writes.SectionKey}",
                    entry.Shadow == null ? "no shadow" : $"{entry.Shadow.Name}.{entry.SectionKey}");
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

                // One entry per path: a feature whose entry is the whole section has it alone, and no two devices
                // share an entry key.
                var entryKey = state.EntryKey;
                var clash = _features.OfType<IotStateFeature>().FirstOrDefault(f =>
                    f.Shadow == state.Shadow && f.SectionKey == state.SectionKey
                    && (entryKey == null || f.EntryKey == null || f.EntryKey == entryKey));
                if (clash != null)
                {
                    this.LogError("IoT feature {feature} for {device} would write {path} of {shadow}, which {other} already writes; not added",
                        state.FeatureKey, device.Key, PathOf(state), state.Shadow.Name, clash.Device.Key);
                    return;
                }
                _sectionOwners[section] = state.FeatureKey;

                if (!_writers.ContainsKey(state.Shadow))
                {
                    _writers[state.Shadow] = new IotShadowWriter(this, _sink, state.Shadow, _coalesceWindow, Counters);
                    newShadow = state.Shadow;
                }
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

        // The first feature on a shadow: subscribe to its replies and deltas, now and at every connect.
        if (newShadow != null) UseShadow(newShadow);

        // A command feature: subscribe to each of its command topics, once per topic, now and at every connect.
        if (feature is IotCommandFeature commands) UseCommands(commands);

        // Added after the connection came up: send its state now rather than at the next connect.
        if (feature is IotStateFeature added && _sink.IsConnected)
        {
            var current = SafeBuild(added);
            if (current != null) WriterFor(added).Report(added.SectionKey, added.EntryKey, current);
        }
    }

    /// <summary>
    /// Subscribes to a shadow's inbound topics. When already connected, also asks for its document now.
    /// </summary>
    private void UseShadow(IotShadow shadow)
    {
        // Checked here so the log line never quotes the thing name: a config error may have put a key in it.
        if (!IotLimits.IsValidThingName(_sink.ThingName))
        {
            this.LogError("IoT cannot subscribe to {shadow}: the iotnative thingName cannot be used in a topic", shadow.Name);
            return;
        }

        foreach (var which in IotTopics.Inbound)
        {
            string topic;
            try
            {
                topic = IotTopics.Shadow(_sink.ThingName, shadow, which);
            }
            catch (ArgumentException ex)
            {
                this.LogError("IoT cannot subscribe to {shadow}: {problem}", shadow.Name, ex.Message);
                return;
            }

            lock (_lock) _inboundTopics[topic] = (shadow, which);
            _sink.Subscribe(topic);
        }

        if (_sink.IsConnected) SendGet(shadow);
    }

    /// <summary>
    /// Subscribes to the topic of each command <paramref name="feature"/> declares, unless already subscribed for
    /// another device with the same feature.
    /// </summary>
    private void UseCommands(IotCommandFeature feature)
    {
        if (!IotLimits.IsValidThingName(_sink.ThingName))
        {
            this.LogError("IoT cannot subscribe to the commands of {feature}: the iotnative thingName cannot be used in a topic",
                feature.FeatureKey);
            return;
        }

        foreach (var command in feature.CommandNames)
        {
            var topic = IotTopics.Command(_sink.ThingName, feature.FeatureKey, command);
            var problem = IotLimits.CheckTopic(IotTopics.CommandReply(_sink.ThingName, feature.FeatureKey, command, false));
            if (problem != null)
            {
                this.LogError("IoT command {feature}.{command} not subscribed: {problem}", feature.FeatureKey, command, problem);
                continue;
            }

            lock (_lock)
            {
                if (_commandTopics.ContainsKey(topic)) continue;
                _commandTopics[topic] = (feature.FeatureKey, command);
            }
            _sink.Subscribe(topic);
        }
    }

    private IReadOnlyList<IotShadow> ShadowsInUse()
    {
        lock (_lock) return _writers.Keys.ToList();
    }

    /// <summary>
    /// At every connect: each state entry in full, then an empty <c>get</c> per shadow in use, so desired features
    /// receive what Portal set while the processor was away and entries no longer reported are deleted.
    /// </summary>
    private void OnConnected()
    {
        ReportAllState();
        foreach (var shadow in ShadowsInUse()) SendGet(shadow);
    }

    private void SendGet(IotShadow shadow)
    {
        try
        {
            _sink.Publish(IotTopics.Shadow(_sink.ThingName, shadow, IotShadowTopic.Get), "", IotLimits.Qos);
        }
        catch (Exception ex)
        {
            this.LogError("IoT {shadow} get not sent: {problem}", shadow.Name, ex.Message);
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
                if (current != null) entries.Add((feature.SectionKey, feature.EntryKey, current));
            }

            if (entries.Count > 0) WriterFor(shadow.First()).ReportFull(entries);
        }
    }

    private IotShadowWriter WriterFor(IotStateFeature feature)
    {
        lock (_lock) return _writers[feature.Shadow];
    }

    private IotShadowWriter WriterFor(IotShadow shadow)
    {
        lock (_lock) return _writers.TryGetValue(shadow, out var writer) ? writer : null;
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
        WriterFor(feature).Report(feature.SectionKey, feature.EntryKey, entry);
    }

    /// <summary>
    /// Runs once every device has had its features added (from the <c>iotnative</c> device's initialization, which comes
    /// after every device's activation): for each enabled device-level feature, a warning for each device its list
    /// names that is not reported, and why (no such device, or it does not qualify). A feature with its own
    /// <see cref="IotFeatureFactoryEntry.AfterAllDevices"/> check runs that instead.
    /// </summary>
    public void AllDevicesAdded()
    {
        foreach (var entry in _enabled)
        {
            try
            {
                if (entry.AfterAllDevices != null)
                {
                    entry.AfterAllDevices(new IotFeatureReview(_config, this, key => WhyNotReported(entry, key)));
                    continue;
                }

                if (!entry.DeviceScoped) continue;

                foreach (var key in _config.DevicesFor(entry.FeatureKey).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var why = WhyNotReported(entry, key);
                    if (why != null)
                        this.LogWarning("IoT {feature}: {device} is listed but not reported: {reason}",
                            entry.FeatureKey, key, why);
                }
            }
            catch (Exception ex)
            {
                this.LogError(ex, "IoT feature {feature} failed its check after all devices were added", entry.FeatureKey);
            }
        }
    }

    /// <summary>
    /// Null when <paramref name="entry"/>'s feature exists for the device with this key; otherwise why not.
    /// </summary>
    private string WhyNotReported(IotFeatureFactoryEntry entry, string deviceKey)
    {
        if (string.IsNullOrWhiteSpace(deviceKey)) return "the key is blank";

        lock (_lock)
        {
            if (_features.Any(f => f.FeatureKey == entry.FeatureKey
                && string.Equals(f.Device.Key, deviceKey, StringComparison.OrdinalIgnoreCase)))
                return null;

            if (!_seen.TryGetValue(deviceKey, out var seen))
                return "no Essentials device with that key reached IoT (no such device in the config, or it failed to activate)";
            if (!entry.Matches(seen))
                return $"it does not qualify for {entry.FeatureKey}";
            return "its feature could not be created (see the log)";
        }
    }

    /// <summary>
    /// <c>{section}.{entryKey}</c>, or <c>{section}</c> when the entry is the whole section. For log lines.
    /// </summary>
    private static string PathOf(IotStateFeature feature) =>
        feature.EntryKey == null ? feature.SectionKey : $"{feature.SectionKey}.{feature.EntryKey}";

    void IIotFeatureHost.PublishEvent(IotEventFeature feature, string eventName, string schemaVersion, JObject data, string correlationId)
    {
        if (!_sink.IsConnected)
        {
            // Not queued: the processor has no store for events while offline (decided 2026-12-02).
            this.LogWarning("IoT not connected; event {feature}.{event} from {device} dropped",
                feature.FeatureKey, eventName, feature.Device.Key);
            Counters.EventDroppedOffline();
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
            ["timestamp"] = IotTime.ToMilliseconds(_utcNow()),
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
            Counters.EventSent();
        }
        catch (Exception ex)
        {
            this.LogError(ex, "IoT event {feature}.{event} failed to publish", feature.FeatureKey, eventName);
        }
    }

    /// <summary>
    /// Runs inbound handling one message at a time, in arrival order, off the connection's receive thread.
    /// </summary>
    private void InOrder(Action handle)
    {
        lock (_inboundLock)
        {
            _inboundTail = _inboundTail.ContinueWith(_ => handle(), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Handles one message on a shadow's inbound topic or a command topic.
    /// </summary>
    internal void HandleInbound(IotInboundMessage message)
    {
        try
        {
            (string Feature, string Command) command;
            bool isCommand;
            lock (_lock) isCommand = _commandTopics.TryGetValue(message.Topic ?? "", out command);
            if (isCommand)
            {
                HandleCommand(command.Feature, command.Command, message.Payload);
                return;
            }

            (IotShadow Shadow, IotShadowTopic Which) target;
            lock (_lock)
            {
                if (!_inboundTopics.TryGetValue(message.Topic ?? "", out target))
                {
                    this.LogDebug("IoT message on {topic} ignored: not a topic of a shadow in use", message.Topic);
                    Counters.Ignored();
                    return;
                }
            }

            var shadow = target.Shadow;
            var document = IotJson.ParseInbound(message.Payload, out var problem);
            if (document == null)
            {
                this.LogWarning("IoT {shadow} {which} ignored: {problem}", shadow.Name, target.Which, problem);
                Counters.Ignored();
                return;
            }

            switch (target.Which)
            {
                case IotShadowTopic.UpdateDelta:
                    ApplyDesired(shadow, document["state"] as JObject, "delta");
                    break;

                case IotShadowTopic.GetAccepted:
                    var desired = document["state"]?["desired"] as JObject;
                    WriterFor(shadow)?.SetDesired(desired);
                    RemoveStaleEntries(shadow, document["state"]?["reported"] as JObject);
                    RemoveSwitchedOffSections(shadow, document["state"]?["reported"] as JObject);
                    ApplyDesired(shadow, desired, "desired");
                    break;

                case IotShadowTopic.GetRejected:
                    if (document.Value<int?>("code") == 404)
                        this.LogInformation("IoT {shadow} has no document in the cloud yet", shadow.Name);
                    else
                        this.LogWarning("IoT {shadow} get rejected: {code} {message}",
                            shadow.Name, document["code"], document["message"]);
                    break;

                case IotShadowTopic.UpdateAccepted:
                    WriterFor(shadow)?.MergeDesired(document["state"]?["desired"] as JObject);
                    break;

                case IotShadowTopic.UpdateRejected:
                    this.LogError("IoT {shadow} update rejected by AWS: {code} {message}",
                        shadow.Name, document["code"], document["message"]);
                    Counters.ShadowUpdateRejected();
                    break;
            }
        }
        catch (Exception ex)
        {
            this.LogError(ex, "IoT message on {topic} could not be handled", message?.Topic);
        }
    }

    /// <summary>
    /// Handles one command: checks the envelope, finds the feature for the device the data's <c>deviceKey</c> names,
    /// lets it validate and apply the data, and answers on <c>accepted</c> or <c>rejected</c> with
    /// <c>correlationId</c> = the command's <c>messageId</c>. A repeat of a recent <c>messageId</c> (a QoS 1
    /// duplicate) is ignored and not answered again.
    /// </summary>
    private void HandleCommand(string featureKey, string command, string payload)
    {
        var name = $"{featureKey}.{command}";
        var envelope = IotJson.ParseInbound(payload, out var problem);
        if (envelope == null)
        {
            RejectCommand(featureKey, command, null, null, $"not a readable message: {problem}");
            return;
        }

        var messageId = (envelope["messageId"] as JValue)?.Value as string;
        if (messageId == null || !Guid.TryParse(messageId, out _))
        {
            RejectCommand(featureKey, command, null, null, "messageId must be a UUID");
            return;
        }

        if (!RememberCommandId(messageId))
        {
            this.LogDebug("IoT command {command} {messageId} ignored: already handled", name, messageId);
            Counters.Ignored();
            return;
        }

        var type = (envelope["type"] as JValue)?.Value as string;
        if (type != name)
        {
            RejectCommand(featureKey, command, messageId, null, $"type must be {name}");
            return;
        }

        var data = envelope["data"] as JObject;
        if (data == null)
        {
            RejectCommand(featureKey, command, messageId, null, "data must be an object");
            return;
        }

        var deviceKey = (data["deviceKey"] as JValue)?.Value as string;
        if (string.IsNullOrWhiteSpace(deviceKey))
        {
            RejectCommand(featureKey, command, messageId, null, "data.deviceKey is required");
            return;
        }

        var feature = Features.OfType<IotCommandFeature>().FirstOrDefault(f => f.FeatureKey == featureKey
            && string.Equals(f.Device.Key, deviceKey, StringComparison.OrdinalIgnoreCase));
        if (feature == null)
        {
            RejectCommand(featureKey, command, messageId, deviceKey, $"no device '{deviceKey}' has feature {featureKey}");
            return;
        }

        var declared = feature.SchemaVersionOf(command);
        var schemaVersion = (envelope["schemaVersion"] as JValue)?.Value as string;
        if (!IotLimits.IsValidVersion(schemaVersion) || Major(schemaVersion) != Major(declared))
        {
            RejectCommand(featureKey, command, messageId, deviceKey,
                $"schemaVersion '{schemaVersion}' is not supported; this processor understands {declared}");
            return;
        }

        string refused;
        try
        {
            refused = feature.HandleCommand(command, data);
        }
        catch (Exception ex)
        {
            this.LogError(ex, "IoT feature {key} failed to apply command {command}", feature.Key, name);
            RejectCommand(featureKey, command, messageId, deviceKey, "the processor failed to apply it");
            return;
        }

        if (refused != null)
        {
            RejectCommand(featureKey, command, messageId, deviceKey, refused);
            return;
        }

        this.LogInformation("IoT command {command} {messageId} applied for {device}", name, messageId, feature.Device.Key);
        Counters.CommandAccepted();
        ReplyToCommand(featureKey, command, true, messageId, deviceKey, null);
    }

    private void RejectCommand(string featureKey, string command, string messageId, string deviceKey, string reason)
    {
        this.LogWarning("IoT command {feature}.{command} {messageId} rejected: {reason}", featureKey, command,
            messageId ?? "(no messageId)", reason);
        Counters.CommandRejected();
        ReplyToCommand(featureKey, command, false, messageId, deviceKey, reason);
    }

    /// <summary>
    /// Publishes <c>command.accepted</c> or <c>command.rejected</c> in the envelope on the command's reply topic.
    /// </summary>
    private void ReplyToCommand(string featureKey, string command, bool accepted, string messageId, string deviceKey,
        string reason)
    {
        var data = new JObject { ["command"] = $"{featureKey}.{command}" };
        if (deviceKey != null) data["deviceKey"] = deviceKey;
        if (reason != null) data["reason"] = reason;

        var envelope = new JObject
        {
            ["type"] = accepted ? "command.accepted" : "command.rejected",
            ["schemaVersion"] = CommandReplySchemaVersion,
            ["messageId"] = Guid.NewGuid().ToString(),
            ["timestamp"] = IotTime.ToMilliseconds(_utcNow()),
        };
        if (messageId != null) envelope["correlationId"] = messageId;
        envelope["data"] = data;

        try
        {
            _sink.Publish(IotTopics.CommandReply(_sink.ThingName, featureKey, command, accepted),
                IotJson.Compact(envelope), IotLimits.Qos);
        }
        catch (Exception ex)
        {
            this.LogError(ex, "IoT reply to command {feature}.{command} failed to publish", featureKey, command);
        }
    }

    /// <summary>
    /// <c>schemaVersion</c> of the <c>command.accepted</c> and <c>command.rejected</c> replies.
    /// </summary>
    internal const string CommandReplySchemaVersion = "1.0";

    private static string Major(string version) => version?.Split('.')[0];

    /// <summary>
    /// Adds <paramref name="messageId"/> to the recent command ids. False when it was already there.
    /// </summary>
    private bool RememberCommandId(string messageId)
    {
        lock (_lock)
        {
            if (!_recentCommandIdSet.Add(messageId)) return false;

            _recentCommandIds.AddLast(messageId);
            if (_recentCommandIds.Count > RecentCommandIdCount)
            {
                _recentCommandIdSet.Remove(_recentCommandIds.First.Value);
                _recentCommandIds.RemoveFirst();
            }
            return true;
        }
    }

    /// <summary>
    /// Deletes, with a null, from <paramref name="reported"/> (from the <c>get</c> reply at each connect), in the
    /// sections the state features here own: every entry no feature here reports (a device removed from the config,
    /// dropped from IoT, no longer qualifying or no longer listed), and every field of an entry still reported that the
    /// entry no longer has (left by a device that held the same slot before, or by an older version). Sections no
    /// feature here owns are left alone.
    /// </summary>
    private void RemoveStaleEntries(IotShadow shadow, JObject reported)
    {
        if (reported == null) return;

        var features = Features.OfType<IotStateFeature>().Where(f => f.Shadow == shadow).ToList();
        var stale = new List<(string SectionKey, string EntryKey)>();
        var staleFields = new List<(string SectionKey, string EntryKey, JObject Nulls)>();
        foreach (var sectionKey in features.Select(f => f.SectionKey).Distinct())
        {
            if (!(reported[sectionKey] is JObject entries)) continue;

            var owners = features.Where(f => f.SectionKey == sectionKey).ToList();
            var whole = owners.FirstOrDefault(f => f.EntryKey == null);
            if (whole != null)
            {
                AddStaleFields(whole, entries, staleFields);
                continue;
            }

            foreach (var entry in entries.Properties())
            {
                var feature = owners.FirstOrDefault(f => f.EntryKey == entry.Name);
                if (feature == null)
                    stale.Add((sectionKey, entry.Name));
                else if (entry.Value is JObject cloudEntry)
                    AddStaleFields(feature, cloudEntry, staleFields);
            }
        }

        if (stale.Count == 0 && staleFields.Count == 0) return;

        if (stale.Count > 0)
            this.LogInformation("IoT {shadow}: removing entries no longer reported: {entries}",
                shadow.Name, string.Join(", ", stale.Select(e => $"{e.SectionKey}.{e.EntryKey}")));
        if (staleFields.Count > 0)
            this.LogInformation("IoT {shadow}: removing fields no longer reported from {entries}",
                shadow.Name, string.Join(", ", staleFields.Select(e => e.EntryKey == null ? e.SectionKey : $"{e.SectionKey}.{e.EntryKey}")));
        WriterFor(shadow)?.Remove(stale, staleFields);
    }

    /// <summary>
    /// Adds the fields of <paramref name="cloudEntry"/> that <paramref name="feature"/>'s entry no longer has.
    /// </summary>
    private void AddStaleFields(IotStateFeature feature, JObject cloudEntry,
        List<(string SectionKey, string EntryKey, JObject Nulls)> staleFields)
    {
        var current = SafeBuild(feature);
        if (current == null) return;

        var removed = IotJson.Removed(cloudEntry, current);
        if (removed.HasValues) staleFields.Add((feature.SectionKey, feature.EntryKey, removed));
    }

    /// <summary>
    /// Deletes, with a null, each section of <paramref name="reported"/> (from the <c>get</c> reply at each connect)
    /// that belongs to a state or desired feature the processor has switched off. Only <c>reported</c>: what Portal
    /// wrote in <c>desired</c> is Portal's.
    /// </summary>
    private void RemoveSwitchedOffSections(IotShadow shadow, JObject reported)
    {
        if (reported == null) return;

        var off = _switchedOff.Where(e => e.Shadow == shadow && reported[e.SectionKey] != null).ToList();
        if (off.Count == 0) return;

        this.LogInformation("IoT {shadow}: removing the sections of features switched off: {sections}",
            shadow.Name, string.Join(", ", off.Select(e => $"{e.SectionKey} ({e.FeatureKey})")));
        WriterFor(shadow)?.RemoveSections(off.Select(e => e.SectionKey).Distinct());
    }

    /// <summary>
    /// Hands each desired feature on <paramref name="shadow"/> its own entry of <paramref name="sections"/>
    /// (<c>{section}.{entryKey}</c>, or the whole section for a feature whose <see cref="IotStateFeature.EntryKey"/> is
    /// null), then reports what it applied. Anything no desired feature owns is logged and ignored.
    /// </summary>
    private void ApplyDesired(IotShadow shadow, JObject sections, string source)
    {
        if (sections == null) return;

        var features = Features.OfType<IotStateFeature>().Where(f => f.Shadow == shadow).ToList();

        foreach (var section in sections.Properties())
        {
            if (section.Name == "schemaVersion") continue;

            var owners = features.Where(f => f.SectionKey == section.Name).ToList();
            if (owners.Count == 0)
            {
                this.LogWarning("IoT {source} section {section} of {shadow} ignored: no feature uses it",
                    source, section.Name, shadow.Name);
                Counters.Ignored();
                continue;
            }

            if (!(owners[0] is IIotDesiredTarget))
            {
                this.LogWarning("IoT {source} section {section} of {shadow} ignored: feature {feature} only reports",
                    source, section.Name, shadow.Name, owners[0].FeatureKey);
                Counters.Ignored();
                continue;
            }

            var whole = owners.FirstOrDefault(f => f.EntryKey == null);
            if (whole != null)
            {
                ApplyEntry(whole, (IIotDesiredTarget)whole, section.Value, source);
                continue;
            }

            if (!(section.Value is JObject entries))
            {
                this.LogWarning("IoT {source} section {section} of {shadow} ignored: not an object keyed by device",
                    source, section.Name, shadow.Name);
                Counters.Ignored();
                continue;
            }

            foreach (var entry in entries.Properties())
            {
                var feature = owners.FirstOrDefault(f => f.EntryKey == entry.Name);
                if (feature == null)
                {
                    this.LogWarning("IoT {source} {section}.{device} of {shadow} ignored: no such device uses the feature",
                        source, section.Name, entry.Name, shadow.Name);
                    Counters.Ignored();
                    continue;
                }

                ApplyEntry(feature, (IIotDesiredTarget)feature, entry.Value, source);
            }
        }
    }

    private void ApplyEntry(IotStateFeature feature, IIotDesiredTarget target, JToken value, string source)
    {
        if (!(value is JObject entry))
        {
            this.LogWarning("IoT {source} for {key} ignored: not an object", source, feature.Key);
            Counters.Rejected();
            return;
        }

        var bytes = IotLimits.Utf8Bytes(IotJson.Compact(entry));
        if (bytes > IotLimits.MaxShadowDocumentBytes)
        {
            this.LogWarning("IoT {source} for {key} ignored: {bytes} bytes, over the {limit}-byte shadow limit",
                source, feature.Key, bytes, IotLimits.MaxShadowDocumentBytes);
            Counters.Rejected();
            return;
        }

        string problem;
        try
        {
            problem = target.ApplyDesired(entry);
        }
        catch (Exception ex)
        {
            this.LogError(ex, "IoT feature {key} failed to apply its {source}", feature.Key, source);
            Counters.Rejected();
            return;
        }

        if (problem != null)
        {
            this.LogError("IoT {source} for {key} rejected: {problem}", source, feature.Key, problem);
            Counters.Rejected();
            return;
        }

        this.LogInformation("IoT {source} applied for {key}", source, feature.Key);
        Counters.Applied();

        // Report what the device now holds, so the delta clears.
        var current = SafeBuild(feature);
        if (current != null) WriterFor(feature).Report(feature.SectionKey, feature.EntryKey, current);
    }

    /// <summary>
    /// Waits until every inbound message received so far has been handled. For tests.
    /// </summary>
    internal void WaitForInbound(TimeSpan timeout)
    {
        Task tail;
        lock (_inboundLock) tail = _inboundTail;
        tail.Wait(timeout);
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

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var writer in _writers.Values) writer.Dispose();
        }
    }
}
