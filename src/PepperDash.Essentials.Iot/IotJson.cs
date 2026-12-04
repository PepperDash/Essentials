using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// JSON handling shared by the framework: typed data to and from JSON, inbound parsing, and the shadow merge rules (objects merge, a
/// <c>null</c> deletes a key, anything else replaces).
/// </summary>
internal static class IotJson
{
    /// <summary>
    /// Null properties are left out, so a field that becomes null is absent and the diff deletes it in the shadow.
    /// </summary>
    private static readonly JsonSerializer Serializer = JsonSerializer.Create(new JsonSerializerSettings
    {
        NullValueHandling = NullValueHandling.Ignore,
        DateTimeZoneHandling = DateTimeZoneHandling.Utc,
    });

    /// <summary>
    /// Serializes typed data. Null when it does not serialize to a JSON object.
    /// </summary>
    public static JObject ToObject(object data)
    {
        if (data == null) return null;
        return JToken.FromObject(data, Serializer) as JObject;
    }

    /// <summary>
    /// The update that turns <paramref name="previous"/> into <paramref name="current"/> under shadow merge rules:
    /// changed fields, nested objects diffed recursively, and null for fields that are gone.
    /// </summary>
    public static JObject Diff(JObject previous, JObject current)
    {
        if (previous == null) return (JObject)current.DeepClone();

        var partial = new JObject();
        foreach (var field in current.Properties())
        {
            var before = previous[field.Name];
            if (before is JObject beforeObject && field.Value is JObject currentObject)
            {
                var nested = Diff(beforeObject, currentObject);
                if (nested.HasValues) partial[field.Name] = nested;
            }
            else if (!JToken.DeepEquals(before, field.Value))
            {
                partial[field.Name] = field.Value.DeepClone();
            }
        }

        foreach (var field in previous.Properties())
        {
            if (current[field.Name] == null)
                partial[field.Name] = JValue.CreateNull();
        }

        return partial;
    }

    /// <summary>
    /// Only the deletions of <see cref="Diff"/>: a null for each field of <paramref name="previous"/> that
    /// <paramref name="current"/> no longer has, nested objects followed. Empty when nothing is gone.
    /// </summary>
    public static JObject Removed(JObject previous, JObject current)
    {
        var removed = new JObject();
        if (previous == null || current == null) return removed;

        foreach (var field in previous.Properties())
        {
            var now = current[field.Name];
            if (now == null)
            {
                removed[field.Name] = JValue.CreateNull();
            }
            else if (field.Value is JObject before && now is JObject after)
            {
                var nested = Removed(before, after);
                if (nested.HasValues) removed[field.Name] = nested;
            }
        }

        return removed;
    }

    /// <summary>
    /// Applies an update to a document the way AWS applies one to a shadow.
    /// </summary>
    public static void Merge(JObject target, JObject update)
    {
        foreach (var field in update.Properties())
        {
            if (field.Value.Type == JTokenType.Null)
            {
                target.Remove(field.Name);
            }
            else if (field.Value is JObject updateObject)
            {
                if (!(target[field.Name] is JObject targetObject))
                {
                    targetObject = new JObject();
                    target[field.Name] = targetObject;
                }
                Merge(targetObject, updateObject);
            }
            else
            {
                target[field.Name] = field.Value.DeepClone();
            }
        }
    }

    /// <summary>
    /// Reads typed data from JSON that arrived from the cloud. Unknown fields are ignored; a value of the wrong type
    /// throws <see cref="JsonException"/>.
    /// </summary>
    public static T FromObject<T>(JObject json) where T : class => json?.ToObject<T>(Serializer);

    /// <summary>
    /// Parses an inbound payload as one JSON object, no deeper than <see cref="IotLimits.MaxInboundJsonDepth"/>. Null,
    /// with the reason, when it is not one. Strings are kept as strings (no date parsing).
    /// </summary>
    public static JObject ParseInbound(string payload, out string problem)
    {
        problem = null;
        if (string.IsNullOrWhiteSpace(payload))
        {
            problem = "empty payload";
            return null;
        }

        try
        {
            using (var reader = new JsonTextReader(new StringReader(payload))
            {
                MaxDepth = IotLimits.MaxInboundJsonDepth,
                DateParseHandling = DateParseHandling.None,
            })
            {
                var token = JToken.ReadFrom(reader);
                if (!(token is JObject json))
                {
                    problem = $"payload is a JSON {token.Type}, not an object";
                    return null;
                }

                if (reader.Read())
                {
                    problem = "payload has content after the JSON object";
                    return null;
                }

                return json;
            }
        }
        catch (JsonException ex)
        {
            problem = $"payload is not valid JSON or is nested deeper than {IotLimits.MaxInboundJsonDepth}: {ex.Message}";
            return null;
        }
    }

    public static string Compact(JToken token) => token.ToString(Formatting.None);
}
