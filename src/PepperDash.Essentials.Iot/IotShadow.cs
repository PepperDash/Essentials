using System;
using System.Collections.Generic;
using System.Linq;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// The named shadows Essentials writes, as a fixed list. A state or desired feature names the one it uses from this
/// list in its own class; nothing outside this assembly can name, pass or create a shadow. A new shadow is added here,
/// with the feature that needs it and its entry in the Essentials IoT MQTT API spec, in the same PR.
/// </summary>
/// <remarks>
/// Naming rule: a feature's shadow is <c>native-device-{feature}</c>. When one feature's data can outgrow the 8 KB
/// shadow limit, the feature is declared as paged and its extra pages are <c>native-device-{feature}-2</c>,
/// <c>native-device-{feature}-3</c> and so on, each listed here; no other feature writes them. (Paging is not built yet:
/// no feature needs it.) Portal keeps a matching list, so adding a shadow is a change on both sides.
/// <c>native-device</c>, the first shadow, keeps its name: it holds <c>comm-status</c> and
/// <c>debug-level</c>.
/// </remarks>
internal sealed class IotShadow
{
    /// <summary>
    /// <c>native-device</c>: device comm status and identity (see the MQTT API spec).
    /// </summary>
    public static readonly IotShadow NativeDevice = new IotShadow("native-device");

    /// <summary>
    /// Every shadow the framework may build a topic for.
    /// </summary>
    public static IReadOnlyList<IotShadow> All { get; } = new[] { NativeDevice };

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
    /// <c>native-device/v1/{thing}/evt/{feature}/{event}</c>.
    /// </summary>
    public static string Event(string thingName, string feature, string eventName) =>
        $"native-device/v1/{thingName}/evt/{feature}/{eventName}";

    /// <summary>
    /// <c>native-device/v1/{thing}/cmd/{feature}/{command}</c>: where the cloud sends a command. The processor subscribes.
    /// </summary>
    public static string Command(string thingName, string feature, string command) =>
        $"native-device/v1/{thingName}/cmd/{feature}/{command}";

    /// <summary>
    /// <c>native-device/v1/{thing}/cmd/{feature}/{command}/accepted</c> or <c>.../rejected</c>: where the processor
    /// answers a command.
    /// </summary>
    public static string CommandReply(string thingName, string feature, string command, bool accepted) =>
        $"{Command(thingName, feature, command)}/{(accepted ? "accepted" : "rejected")}";

    /// <summary>
    /// Whether the processor may publish to <paramref name="topic"/>: <c>update</c> or <c>get</c> of a listed shadow,
    /// an event of one of <paramref name="featureKeys"/>, or the <c>accepted</c> or <c>rejected</c> reply to a command
    /// of one of them. Never a command itself.
    /// </summary>
    public static bool IsPublishAllowed(string thingName, string topic, ICollection<string> featureKeys)
    {
        if (topic == null || !IotLimits.IsValidThingName(thingName)) return false;

        foreach (var shadow in IotShadow.All)
        {
            if (topic == Shadow(thingName, shadow, IotShadowTopic.Update) ||
                topic == Shadow(thingName, shadow, IotShadowTopic.Get))
                return true;
        }

        var evt = FeatureTopicParts(thingName, topic, "evt", featureKeys);
        if (evt != null) return evt.Length == 2;

        var cmd = FeatureTopicParts(thingName, topic, "cmd", featureKeys);
        return cmd != null && cmd.Length == 3 && (cmd[2] == "accepted" || cmd[2] == "rejected");
    }

    /// <summary>
    /// Whether the processor may subscribe to <paramref name="topic"/>: one of <see cref="Inbound"/> of a listed
    /// shadow, or a command of one of <paramref name="featureKeys"/> (one exact topic per command, never a wildcard).
    /// </summary>
    public static bool IsSubscribeAllowed(string thingName, string topic, ICollection<string> featureKeys = null)
    {
        if (topic == null || !IotLimits.IsValidThingName(thingName)) return false;

        if (IotShadow.All.Any(shadow => Inbound.Any(which => topic == Shadow(thingName, shadow, which)))) return true;

        var cmd = FeatureTopicParts(thingName, topic, "cmd", featureKeys);
        return cmd != null && cmd.Length == 2;
    }

    /// <summary>
    /// The segments after <c>native-device/v1/{thing}/{kind}/</c> when the first is one of <paramref name="featureKeys"/>
    /// and every one is a valid name (so no wildcard); otherwise null.
    /// </summary>
    private static string[] FeatureTopicParts(string thingName, string topic, string kind, ICollection<string> featureKeys)
    {
        var prefix = $"native-device/v1/{thingName}/{kind}/";
        if (featureKeys == null || !topic.StartsWith(prefix, StringComparison.Ordinal)) return null;

        var parts = topic.Substring(prefix.Length).Split('/');
        if (!featureKeys.Contains(parts[0]) || !parts.All(IotLimits.IsValidName)) return null;
        return parts;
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
