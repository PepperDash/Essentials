using System;
using System.Collections.Generic;
using System.Linq;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// The named shadows Essentials writes, as a fixed list. A state or desired feature names the one it uses from this
/// list in its own class; nothing outside this assembly can name, pass or create a shadow. A new shadow is added here,
/// with the feature that needs it and its entry in the Essentials IoT MQTT API spec, in the same PR.
/// </summary>
internal sealed class IotShadow
{
    /// <summary>
    /// <c>essentials-push</c>: device comm status and identity (spec 0.1.0).
    /// </summary>
    public static readonly IotShadow EssentialsPush = new IotShadow("essentials-push");

    /// <summary>
    /// Every shadow the framework may build a topic for.
    /// </summary>
    public static IReadOnlyList<IotShadow> All { get; } = new[] { EssentialsPush };

    /// <summary>
    /// The shadow name, the topic segment after <c>shadow/name/</c>.
    /// </summary>
    public string Name { get; }

    private IotShadow(string name)
    {
        IotLimits.RequireName(name, nameof(name));
        Name = name;
    }

    /// <summary>
    /// Whether <paramref name="shadow"/> is one of <see cref="All"/>.
    /// </summary>
    public static bool IsKnown(IotShadow shadow) => shadow != null && All.Contains(shadow);

    /// <inheritdoc />
    public override string ToString() => Name;
}

/// <summary>
/// The AWS shadow topics the framework uses for each shadow. The processor publishes <see cref="Update"/> and
/// <see cref="Get"/> and subscribes to the rest.
/// </summary>
internal enum IotShadowTopic
{
    /// <summary><c>update</c>: the processor writes <c>reported</c>.</summary>
    Update,

    /// <summary><c>update/accepted</c>: AWS accepted an update, the processor's or Portal's.</summary>
    UpdateAccepted,

    /// <summary><c>update/rejected</c>: AWS refused the processor's update.</summary>
    UpdateRejected,

    /// <summary><c>update/delta</c>: <c>desired</c> differs from <c>reported</c>.</summary>
    UpdateDelta,

    /// <summary><c>get</c>: the processor asks for the whole document (empty payload).</summary>
    Get,

    /// <summary><c>get/accepted</c>: the whole document.</summary>
    GetAccepted,

    /// <summary><c>get/rejected</c>: no document (404 for a shadow never written) or an error.</summary>
    GetRejected,
}

/// <summary>
/// Builds and checks the topics the framework publishes and subscribes to, against <see cref="IotShadow.All"/>.
/// </summary>
internal static class IotTopics
{
    /// <summary>
    /// The topics the processor subscribes to for each shadow in use.
    /// </summary>
    public static readonly IReadOnlyList<IotShadowTopic> Inbound = new[]
    {
        IotShadowTopic.UpdateDelta,
        IotShadowTopic.GetAccepted,
        IotShadowTopic.GetRejected,
        IotShadowTopic.UpdateAccepted,
        IotShadowTopic.UpdateRejected,
    };

    /// <summary>
    /// <c>$aws/things/{thing}/shadow/name/{shadow}/{suffix}</c>. Throws for a shadow that is not on the list or a
    /// thing name that cannot go in a topic.
    /// </summary>
    public static string Shadow(string thingName, IotShadow shadow, IotShadowTopic which)
    {
        if (!IotShadow.IsKnown(shadow))
            throw new ArgumentException($"shadow '{shadow?.Name}' is not one of the framework's shadows", nameof(shadow));
        if (!IotLimits.IsValidThingName(thingName))
            throw new ArgumentException($"thing name '{thingName}' cannot be used in a topic", nameof(thingName));

        return $"$aws/things/{thingName}/shadow/name/{shadow.Name}/{Suffix(which)}";
    }

    /// <summary>
    /// <c>essentials/v1/{thing}/evt/{feature}/{event}</c>.
    /// </summary>
    public static string Event(string thingName, string feature, string eventName) =>
        $"essentials/v1/{thingName}/evt/{feature}/{eventName}";

    /// <summary>
    /// Whether the processor may publish to <paramref name="topic"/>: <c>update</c> or <c>get</c> of a listed shadow,
    /// or an event of one of <paramref name="eventFeatureKeys"/>.
    /// </summary>
    public static bool IsPublishAllowed(string thingName, string topic, ICollection<string> eventFeatureKeys)
    {
        if (topic == null || !IotLimits.IsValidThingName(thingName)) return false;

        foreach (var shadow in IotShadow.All)
        {
            if (topic == Shadow(thingName, shadow, IotShadowTopic.Update) ||
                topic == Shadow(thingName, shadow, IotShadowTopic.Get))
                return true;
        }

        var prefix = $"essentials/v1/{thingName}/evt/";
        if (!topic.StartsWith(prefix, StringComparison.Ordinal)) return false;

        var parts = topic.Substring(prefix.Length).Split('/');
        return parts.Length == 2
            && eventFeatureKeys != null && eventFeatureKeys.Contains(parts[0])
            && IotLimits.IsValidName(parts[1]);
    }

    /// <summary>
    /// Whether the processor may subscribe to <paramref name="topic"/>: one of <see cref="Inbound"/> of a listed shadow.
    /// </summary>
    public static bool IsSubscribeAllowed(string thingName, string topic)
    {
        if (topic == null || !IotLimits.IsValidThingName(thingName)) return false;

        return IotShadow.All.Any(shadow => Inbound.Any(which => topic == Shadow(thingName, shadow, which)));
    }

    private static string Suffix(IotShadowTopic which)
    {
        switch (which)
        {
            case IotShadowTopic.Update: return "update";
            case IotShadowTopic.UpdateAccepted: return "update/accepted";
            case IotShadowTopic.UpdateRejected: return "update/rejected";
            case IotShadowTopic.UpdateDelta: return "update/delta";
            case IotShadowTopic.Get: return "get";
            case IotShadowTopic.GetAccepted: return "get/accepted";
            case IotShadowTopic.GetRejected: return "get/rejected";
            default: throw new ArgumentOutOfRangeException(nameof(which), which, "not a shadow topic");
        }
    }
}
