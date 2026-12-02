using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// JSON handling shared by the framework: typed data to JSON, and the shadow merge rules (objects merge, a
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

    public static string Compact(JToken token) => token.ToString(Formatting.None);
}
