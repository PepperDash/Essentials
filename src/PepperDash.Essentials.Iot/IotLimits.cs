using System;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// Names, topics and limits from the Essentials IoT MQTT API (spec 0.1.0) and the AWS IoT Core quotas it cites.
/// Only the framework uses these; features cannot choose a shadow or a topic.
/// </summary>
internal static class IotLimits
{
    /// <summary>
    /// The named shadow every state feature writes to.
    /// </summary>
    public const string PushShadowName = "essentials-push";

    /// <summary>
    /// <c>reported.schemaVersion</c> of the <c>essentials-push</c> document, sent with every full report.
    /// </summary>
    public const string PushShadowSchemaVersion = "1.0";

    /// <summary>
    /// QoS of every publish (spec: QoS 1 everywhere).
    /// </summary>
    public const int Qos = 1;

    /// <summary>
    /// AWS: each shadow document must be 8 KB or less; metadata does not count.
    /// </summary>
    public const int MaxShadowDocumentBytes = 8 * 1024;

    /// <summary>
    /// AWS: a publish payload can be no larger than 128 KB.
    /// </summary>
    public const int MaxPayloadBytes = 128 * 1024;

    /// <summary>
    /// AWS: a topic can be no larger than 256 bytes of UTF-8.
    /// </summary>
    public const int MaxTopicBytes = 256;

    /// <summary>
    /// AWS: a topic can have no more than 7 forward slashes.
    /// </summary>
    public const int MaxTopicSlashes = 7;

    /// <summary>
    /// A feature key, event name or shadow key: lower case, starts with a letter, then letters, digits or dashes.
    /// Matches one segment of the envelope <c>type</c> pattern.
    /// </summary>
    private static readonly Regex NamePattern = new Regex("^[a-z][a-z0-9-]*$", RegexOptions.Compiled);

    /// <summary>
    /// The envelope's <c>schemaVersion</c> pattern, <c>major.minor</c>.
    /// </summary>
    private static readonly Regex VersionPattern = new Regex("^[0-9]+\\.[0-9]+$", RegexOptions.Compiled);

    public static bool IsValidName(string name) => name != null && NamePattern.IsMatch(name);

    public static bool IsValidVersion(string version) => version != null && VersionPattern.IsMatch(version);

    /// <summary>
    /// A thing name can go in a topic: non-empty and no topic separators or wildcards.
    /// </summary>
    public static bool IsValidThingName(string thingName) =>
        !string.IsNullOrEmpty(thingName) && thingName.IndexOfAny(new[] { '/', '+', '#' }) < 0;

    public static string PushShadowUpdateTopic(string thingName) =>
        $"$aws/things/{thingName}/shadow/name/{PushShadowName}/update";

    public static string EventTopic(string thingName, string feature, string eventName) =>
        $"essentials/v1/{thingName}/evt/{feature}/{eventName}";

    public static int Utf8Bytes(string value) => Encoding.UTF8.GetByteCount(value);

    /// <summary>
    /// Why the topic breaks an AWS limit, or null when it does not.
    /// </summary>
    public static string CheckTopic(string topic)
    {
        var bytes = Utf8Bytes(topic);
        if (bytes > MaxTopicBytes)
            return $"topic is {bytes} bytes, over the {MaxTopicBytes}-byte limit";

        var slashes = topic.Count(c => c == '/');
        if (slashes > MaxTopicSlashes)
            return $"topic has {slashes} slashes, over the limit of {MaxTopicSlashes}";

        return null;
    }

    public static void RequireName(string value, string what)
    {
        if (!IsValidName(value))
            throw new ArgumentException($"{what} '{value}' must match ^[a-z][a-z0-9-]*$", what);
    }
}
