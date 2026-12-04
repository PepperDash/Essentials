using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using PepperDash.Core;
using PepperDash.Core.Logging;
using PepperDash.Essentials.Core;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// What a feature hands its data to. Implemented by <see cref="IotFeatureController"/>.
/// </summary>
internal interface IIotFeatureHost
{
    void ReportState(IotStateFeature feature, JObject entry);

    void PublishEvent(IotEventFeature feature, string eventName, string schemaVersion, JObject data, string correlationId);
}

/// <summary>
/// One IoT feature for one device: watches the device through an interface it implements and reports what it
/// sees. A feature is state (<see cref="IotStateFeature{TState}"/>, processor to cloud through <c>reported</c>),
/// desired (<see cref="IotDesiredFeature{TDesired}"/>, cloud to processor through <c>desired</c>) or an event
/// (<see cref="IotEventFeature"/>). Features are added in Essentials only, one class per interface, registered in
/// <see cref="IotFeatureFactoryRegistry"/>. A state feature names its shadow from the fixed list in
/// <see cref="IotShadow"/>; the framework builds every topic.
/// </summary>
internal abstract class IotFeature : IKeyed
{
    /// <summary>
    /// The feature's name: the key that switches it on in the <c>iotpush</c> device's <c>features</c> list and, for
    /// events, the topic segment <c>evt/{feature}</c>.
    /// </summary>
    public string FeatureKey { get; }

    /// <summary>
    /// The device this feature reports.
    /// </summary>
    public EssentialsDevice Device { get; }

    /// <inheritdoc />
    public string Key => $"{Device.Key}-iot-{FeatureKey}";

    internal IIotFeatureHost Host { get; private set; }

    protected IotFeature(string featureKey, EssentialsDevice device)
    {
        IotLimits.RequireName(featureKey, nameof(featureKey));
        FeatureKey = featureKey;
        Device = device ?? throw new ArgumentNullException(nameof(device));
    }

    /// <summary>
    /// Connects the feature to the framework, then lets it subscribe to its device.
    /// </summary>
    internal void Attach(IIotFeatureHost host)
    {
        Host = host ?? throw new ArgumentNullException(nameof(host));
        Start();
    }

    /// <summary>
    /// Subscribe to the device's events here. Called once, when the feature is added.
    /// </summary>
    protected abstract void Start();

    /// <summary>
    /// Serializes typed data and runs its validation. Null, with an error logged, when the data is rejected.
    /// </summary>
    internal JObject Prepare<T>(T data, Func<T, IEnumerable<string>> validate, string what) where T : class
    {
        if (data == null)
        {
            this.LogError("IoT {what} rejected: no data", what);
            return null;
        }

        var errors = (validate?.Invoke(data) ?? Enumerable.Empty<string>()).Where(e => !string.IsNullOrEmpty(e)).ToList();
        if (errors.Count > 0)
        {
            this.LogError("IoT {what} rejected: {errors}", what, string.Join("; ", errors));
            return null;
        }

        var json = IotJson.ToObject(data);
        if (json == null)
        {
            this.LogError("IoT {what} rejected: {type} does not serialize to a JSON object", what, typeof(T).Name);
            return null;
        }

        return json;
    }
}

/// <summary>
/// The untyped side of a state feature, for the framework.
/// </summary>
internal abstract class IotStateFeature : IotFeature
{
    /// <summary>
    /// The shadow the feature writes, one of <see cref="IotShadow.All"/>, chosen in the feature's own class.
    /// </summary>
    public IotShadow Shadow { get; }

    /// <summary>
    /// The feature's top-level key in <c>reported</c> (and, for a desired feature, <c>desired</c>) of its shadow.
    /// Each device is an entry under it, keyed by <see cref="EntryKey"/> (spec: collections are objects keyed by id).
    /// One feature owns a section of a shadow.
    /// </summary>
    public string SectionKey { get; }

    /// <summary>
    /// The device's entry key under <see cref="SectionKey"/>: <c>reported.{section}.{entryKey}</c>. The device key
    /// unless the feature says otherwise; a feature that names a fixed slot (such as <c>d1</c>) overrides it, so every
    /// processor writes the same paths. Null: the feature's entry is the whole section (<c>reported.{section}</c>), and
    /// only one device can have the feature. Must not change once the feature is added.
    /// </summary>
    public virtual string EntryKey => Device.Key;

    protected IotStateFeature(string featureKey, IotShadow shadow, string sectionKey, EssentialsDevice device)
        : base(featureKey, device)
    {
        if (!IotShadow.IsKnown(shadow))
            throw new ArgumentException($"shadow '{shadow?.Name}' is not one of the framework's shadows", nameof(shadow));
        IotLimits.RequireName(sectionKey, nameof(sectionKey));
        Shadow = shadow;
        SectionKey = sectionKey;
    }

    /// <summary>
    /// The device's whole entry now, validated. Null when it is rejected. Used for the full report at connect.
    /// </summary>
    internal abstract JObject BuildCurrentEntry();
}

/// <summary>
/// A state feature: keeps the device's entry in its shadow's <c>reported</c> current. Call
/// <see cref="ReportState"/> whenever the device changes; the framework sends only what changed, coalesces rapid
/// changes, and checks the document size. At every connect it sends <see cref="GetCurrentState"/> in full.
/// </summary>
/// <typeparam name="TState">The entry's shape. Null properties are left out, which deletes them in the shadow.</typeparam>
internal abstract class IotStateFeature<TState> : IotStateFeature where TState : class
{
    protected IotStateFeature(string featureKey, IotShadow shadow, string sectionKey, EssentialsDevice device)
        : base(featureKey, shadow, sectionKey, device)
    {
    }

    /// <summary>
    /// The device's state now. Read at every connect.
    /// </summary>
    protected abstract TState GetCurrentState();

    /// <summary>
    /// Checks the state before it is sent. Return one message per problem; any message rejects the state.
    /// </summary>
    protected virtual IEnumerable<string> Validate(TState state) => Enumerable.Empty<string>();

    /// <summary>
    /// Reports the device's state. Send the whole entry; the framework works out what changed.
    /// </summary>
    protected void ReportState(TState state)
    {
        var entry = Prepare(state, Validate, "state");
        if (entry != null) Host?.ReportState(this, entry);
    }

    internal override JObject BuildCurrentEntry() => Prepare(GetCurrentState(), Validate, "state");
}

/// <summary>
/// The untyped side of a desired feature, for the framework.
/// </summary>
internal interface IIotDesiredTarget
{
    /// <summary>
    /// Reads the device's entry from its section of <c>desired</c> (or of a delta) as typed data, validates it, and
    /// applies it. Null when applied; otherwise why it was not.
    /// </summary>
    string ApplyDesired(JObject entry);
}

/// <summary>
/// A desired feature: Portal writes the device's entry under <c>desired.{section}.{entryKey}</c> (or, when
/// <see cref="IotStateFeature.EntryKey"/> is null, <c>desired.{section}</c>) of the feature's shadow; the framework
/// hands the feature only that entry, as validated <typeparamref name="TDesired"/>, and the
/// feature applies it in <see cref="Apply"/>. The framework then reports <see cref="IotStateFeature{TState}.GetCurrentState"/>
/// under <c>reported</c>, so the delta clears. Like a state feature, it reports its state in full at every connect
/// and should call <see cref="IotStateFeature{TState}.ReportState"/> when the device changes on its own.
/// </summary>
/// <remarks>
/// Entries arrive from the <c>get</c> reply at every connect (the whole desired entry) and from each
/// <c>update/delta</c> (only the fields that differ from <c>reported</c>). A field Portal did not set is null in
/// <typeparamref name="TDesired"/>: leave that part of the device as it is. Unknown fields are ignored (spec: minor
/// versions are additive). <see cref="Apply"/> runs on the framework's inbound thread, one entry at a time.
/// </remarks>
/// <typeparam name="TDesired">The entry's shape, the same for <c>desired</c> and <c>reported</c>.</typeparam>
internal abstract class IotDesiredFeature<TDesired> : IotStateFeature<TDesired>, IIotDesiredTarget where TDesired : class
{
    protected IotDesiredFeature(string featureKey, IotShadow shadow, string sectionKey, EssentialsDevice device)
        : base(featureKey, shadow, sectionKey, device)
    {
    }

    /// <summary>
    /// Applies what Portal asked for. Only called with data that passed <see cref="IotStateFeature{TState}.Validate"/>.
    /// </summary>
    protected abstract void Apply(TDesired desired);

    string IIotDesiredTarget.ApplyDesired(JObject entry)
    {
        TDesired desired;
        try
        {
            desired = IotJson.FromObject<TDesired>(entry);
        }
        catch (Newtonsoft.Json.JsonException ex)
        {
            return $"does not match {typeof(TDesired).Name}: {ex.Message}";
        }

        if (desired == null) return "no data";

        var errors = (Validate(desired) ?? Enumerable.Empty<string>()).Where(e => !string.IsNullOrEmpty(e)).ToList();
        if (errors.Count > 0) return string.Join("; ", errors);

        Apply(desired);
        return null;
    }
}

/// <summary>
/// One event a feature sends: its name (the last topic segment and the second half of the envelope
/// <c>type</c>), the version of its data schema, and the data's validation.
/// </summary>
/// <typeparam name="TData">The envelope's <c>data</c> shape. Must serialize to a JSON object.</typeparam>
internal sealed class IotEventDefinition<TData> where TData : class
{
    public string Name { get; }

    public string SchemaVersion { get; }

    public Func<TData, IEnumerable<string>> Validate { get; }

    public IotEventDefinition(string name, string schemaVersion, Func<TData, IEnumerable<string>> validate = null)
    {
        IotLimits.RequireName(name, nameof(name));
        if (!IotLimits.IsValidVersion(schemaVersion))
            throw new ArgumentException($"schemaVersion '{schemaVersion}' must be major.minor", nameof(schemaVersion));

        Name = name;
        SchemaVersion = schemaVersion;
        Validate = validate;
    }
}

/// <summary>
/// An event feature: sends each event once on <c>essentials/v1/{thing}/evt/{feature}/{event}</c> in the spec
/// envelope, QoS 1. Declare each event as an <see cref="IotEventDefinition{TData}"/> and call
/// <see cref="PublishEvent{TData}"/>.
/// </summary>
internal abstract class IotEventFeature : IotFeature
{
    protected IotEventFeature(string featureKey, EssentialsDevice device)
        : base(featureKey, device)
    {
    }

    /// <summary>
    /// Sends one event.
    /// </summary>
    /// <param name="definition">Which event.</param>
    /// <param name="data">The event's data.</param>
    /// <param name="correlationId">Only on a response: the <c>messageId</c> it answers.</param>
    protected void PublishEvent<TData>(IotEventDefinition<TData> definition, TData data, string correlationId = null)
        where TData : class
    {
        if (definition == null) throw new ArgumentNullException(nameof(definition));

        if (correlationId != null && !Guid.TryParse(correlationId, out _))
        {
            this.LogError("IoT event {event} rejected: correlationId '{correlationId}' is not a UUID", definition.Name, correlationId);
            return;
        }

        var json = Prepare(data, definition.Validate, $"event {definition.Name}");
        if (json != null) Host?.PublishEvent(this, definition.Name, definition.SchemaVersion, json, correlationId);
    }
}
