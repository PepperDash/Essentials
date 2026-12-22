using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using PepperDash.Core;

namespace PepperDash.Essentials.Core.Mock;

/// <summary>The kind of value a mockable feedback holds.</summary>
public enum MockValueKind
{
    /// <summary>A <see cref="BoolFeedback"/>.</summary>
    Bool,
    /// <summary>An <see cref="IntFeedback"/>.</summary>
    Int,
    /// <summary>A <see cref="StringFeedback"/> or <see cref="SerialFeedback"/>.</summary>
    String,
}

/// <summary>Where on a device a mockable feedback was found.</summary>
public enum MockMemberSource
{
    /// <summary>A property of an interface the device implements, such as <c>IHasPowerControlWithFeedback.PowerIsOnFeedback</c>.</summary>
    Interface,
    /// <summary>
    /// A public property or field on the device's class that no interface declares, or an entry of a
    /// public dictionary of feedbacks on it (named like <c>PresetNamesFeedbacks[2]</c>).
    /// </summary>
    Class,
    /// <summary>A keyed entry in the device's <c>Feedbacks</c> collection that no property exposes.</summary>
    FeedbacksCollection,
}

/// <summary>
/// One feedback a mocked device exposes: through an interface, as a public property or field on its
/// class, or as a keyed entry in its <c>Feedbacks</c> collection.
/// </summary>
public sealed class MockFeedbackMember
{
    internal MockFeedbackMember(string name, MockMemberSource source, string origin, Type declaringInterface, Feedback feedback, MockValueKind kind)
    {
        Name = name;
        Source = source;
        Origin = origin;
        Interface = declaringInterface;
        Feedback = feedback;
        Kind = kind;
    }

    /// <summary>
    /// The member's name: the property or field name (<c>PowerIsOnFeedback</c>), or for a
    /// <c>Feedbacks</c> collection entry its feedback key.
    /// </summary>
    public string Name { get; }

    /// <summary>Where the member was found.</summary>
    public MockMemberSource Source { get; }

    /// <summary>
    /// What declares it: the interface's name, the device class's name, or <c>Feedbacks</c>.
    /// </summary>
    public string Origin { get; }

    /// <summary>The interface the property is declared on, or null when it isn't from an interface.</summary>
    public Type Interface { get; }

    /// <summary>The name with what declares it, such as <c>IHasPowerControlWithFeedback.PowerIsOnFeedback</c>.</summary>
    public string QualifiedName => Origin + "." + Name;

    /// <summary>The device's feedback object behind the property.</summary>
    public Feedback Feedback { get; }

    /// <summary>The kind of value the feedback holds.</summary>
    public MockValueKind Kind { get; }

    /// <summary>The value consumers see now, with whether it is a mocked (test) value.</summary>
    public string DescribeValue()
    {
        string value;
        switch (Kind)
        {
            case MockValueKind.Bool: value = Feedback.BoolValue ? "true" : "false"; break;
            case MockValueKind.Int: value = Feedback.IntValue.ToString(CultureInfo.InvariantCulture); break;
            default:
                var text = Feedback is SerialFeedback ? Feedback.SerialValue : Feedback.StringValue;
                value = "\"" + (text ?? "") + "\"";
                break;
        }

        return Feedback.InTestMode ? value + " (mocked)" : value;
    }
}

/// <summary>
/// Finds a device's feedbacks, sets their test values and clears them.
/// </summary>
/// <remarks>
/// <para>Feedbacks are looked for in four places, in this order: properties of every interface the
/// device implements (including ones a plugin defines), public properties and fields on the device's
/// class, keyed entries in its <c>Feedbacks</c> collection, and entries of public dictionaries of
/// feedbacks on its class. Many plugins declare feedbacks on the class with no interface, and keep
/// per-channel feedbacks in dictionaries; most add those to <c>Feedbacks</c> with a key, and the last
/// place reaches the ones that don't. A feedback found in more than one place is listed once, under
/// the first.</para>
/// <para>A test value is the feedback's own <c>SetTestValue</c> state: every consumer (bridges, Mobile
/// Control, the debug app) sees it, and it wins over the device's live value until cleared.</para>
/// </remarks>
public static class MockFeedbackMembers
{
    /// <summary>A device with more members than this gets a pointer to the list, not the list, when a name doesn't match.</summary>
    public const int MaxMembersInError = 12;

    /// <summary>Short names for the most-used members.</summary>
    public static readonly IReadOnlyDictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["power"] = "PowerIsOnFeedback",
        ["volume"] = "VolumeLevelFeedback",
        ["mute"] = "MuteFeedback",
        ["warming"] = "IsWarmingUpFeedback",
        ["cooling"] = "IsCoolingDownFeedback",
    };

    /// <summary>
    /// Every feedback the device exposes, sorted by name: interface properties first, then public
    /// properties and fields on its class, then keyed <c>Feedbacks</c> entries, then entries of public
    /// dictionaries of feedbacks on its class (<c>PresetNamesFeedbacks[2]</c>). Each feedback object is
    /// listed once, except that two interfaces giving one feedback different names list it under both.
    /// </summary>
    public static IReadOnlyList<MockFeedbackMember> Find(object device)
    {
        var members = new List<MockFeedbackMember>();
        if (device == null)
            return members;

        var type = device.GetType();

        foreach (var iface in type.GetInterfaces().OrderBy(i => i.Name, StringComparer.Ordinal))
        {
            foreach (var property in iface.GetProperties())
            {
                if (!IsFeedbackProperty(property))
                    continue;

                // Through the interface's property, so explicit implementations are found too.
                var feedback = ReadFeedback(() => property.GetValue(device));
                if (feedback == null || !TryGetKind(feedback, out var kind))
                    continue;

                // The same feedback under the same name on two interfaces (IBasicVolumeWithFeedback and
                // IHasMuteControlWithFeedback both declare MuteFeedback) is one member.
                if (members.Any(m => m.Name == property.Name && ReferenceEquals(m.Feedback, feedback)))
                    continue;

                members.Add(new MockFeedbackMember(property.Name, MockMemberSource.Interface, iface.Name, iface, feedback, kind));
            }
        }

        const BindingFlags publicInstance = BindingFlags.Public | BindingFlags.Instance;

        foreach (var property in type.GetProperties(publicInstance).Where(IsFeedbackProperty).OrderBy(p => p.Name, StringComparer.Ordinal))
            AddClassMember(members, property.Name, ReadFeedback(() => property.GetValue(device)), type);

        foreach (var field in type.GetFields(publicInstance).Where(f => typeof(Feedback).IsAssignableFrom(f.FieldType)).OrderBy(f => f.Name, StringComparer.Ordinal))
            AddClassMember(members, field.Name, ReadFeedback(() => field.GetValue(device)), type);

        if (device is IHasFeedback hasFeedback)
        {
            List<Feedback> collection = null;
            try
            {
                collection = hasFeedback.Feedbacks?.ToList();
            }
            catch (Exception)
            {
                // Leave the collection out; the members found so far still work.
            }

            if (collection != null)
            {
                foreach (var feedback in collection)
                {
                    // An entry with no key has no name to set it by.
                    if (feedback == null || string.IsNullOrWhiteSpace(feedback.Key) || !TryGetKind(feedback, out var kind))
                        continue;

                    if (members.Any(m => ReferenceEquals(m.Feedback, feedback)))
                        continue;

                    members.Add(new MockFeedbackMember(feedback.Key, MockMemberSource.FeedbacksCollection, "Feedbacks", null, feedback, kind));
                }
            }
        }

        // Last, so an entry the plugin also put in Feedbacks keeps the key devfb shows. A VISCA camera's
        // PresetNamesFeedbacks never reaches Feedbacks: this is the only way to its entries.
        foreach (var property in type.GetProperties(publicInstance).Where(p => p.CanRead && p.GetIndexParameters().Length == 0 && IsFeedbackDictionary(p.PropertyType)).OrderBy(p => p.Name, StringComparer.Ordinal))
            AddDictionaryMembers(members, property.Name, ReadValue(() => property.GetValue(device)), type);

        foreach (var field in type.GetFields(publicInstance).Where(f => IsFeedbackDictionary(f.FieldType)).OrderBy(f => f.Name, StringComparer.Ordinal))
            AddDictionaryMembers(members, field.Name, ReadValue(() => field.GetValue(device)), type);

        return members
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Source)
            .ThenBy(m => m.Origin, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Finds the member a name refers to. Accepts the member's name (<c>PowerIsOnFeedback</c>), the
    /// name without "Feedback" (<c>PowerIsOn</c>), the name with what declares it
    /// (<c>IHasPowerControlWithFeedback.PowerIsOnFeedback</c>), an alias (<c>power</c>) or the feedback's
    /// key, the name <c>devfb</c> shows. Case is ignored.
    /// </summary>
    /// <returns>The member, or null with <paramref name="error"/> saying why.</returns>
    public static MockFeedbackMember Resolve(object device, string name, out string error)
    {
        error = null;
        var members = Find(device);

        if (members.Count == 0)
        {
            error = "has no feedbacks that can be mocked";
            return null;
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            error = "needs a member name";
            return null;
        }

        name = name.Trim();
        var target = Aliases.TryGetValue(name, out var aliased) ? aliased : name;

        var matches = members.Where(m =>
                m.Name.Equals(target, StringComparison.OrdinalIgnoreCase)
                || m.Name.Equals(target + "Feedback", StringComparison.OrdinalIgnoreCase)
                || m.QualifiedName.Equals(target, StringComparison.OrdinalIgnoreCase)
                || m.QualifiedName.Equals(target + "Feedback", StringComparison.OrdinalIgnoreCase))
            .ToList();

        // The key devfb shows, such as a mock display's PowerOnFeedback for PowerIsOnFeedback.
        if (matches.Count == 0)
            matches = members.Where(m => !string.IsNullOrEmpty(m.Feedback.Key) && m.Feedback.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();

        if (matches.Count == 1)
            return matches[0];

        if (matches.Count > 1)
        {
            error = $"has more than one '{name}': {string.Join(", ", matches.Select(m => m.QualifiedName))}. Use the full name";
            return null;
        }

        // A big device (an NVX has 65 members) would make the full list one unreadable line.
        error = members.Count <= MaxMembersInError
            ? $"has no member '{name}'. Members: {string.Join(", ", members.Select(m => m.Name).Distinct())}"
            : $"has no member '{name}' among its {members.Count} (mockset {(device as IKeyed)?.Key ?? "<deviceKey>"} lists them)";
        return null;
    }

    /// <summary>
    /// Reads a value for a member of the given kind. Bool accepts true/false, on/off, yes/no or 1/0;
    /// Int a whole number; String any text.
    /// </summary>
    public static bool TryParseValue(MockValueKind kind, string text, out object value)
    {
        value = null;
        text = text?.Trim() ?? "";

        switch (kind)
        {
            case MockValueKind.Bool:
                switch (text.ToLowerInvariant())
                {
                    case "true": case "on": case "yes": case "1": value = true; return true;
                    case "false": case "off": case "no": case "0": value = false; return true;
                    default: return false;
                }

            case MockValueKind.Int:
                if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
                    return false;
                value = number;
                return true;

            default:
                value = text;
                return true;
        }
    }

    /// <summary>Puts the member's feedback in test mode with this value and fires an update.</summary>
    public static void SetTestValue(MockFeedbackMember member, object value)
    {
        switch (member.Feedback)
        {
            case BoolFeedback b: b.SetTestValue((bool)value); break;
            case IntFeedback i: i.SetTestValue((int)value); break;
            case StringFeedback s: s.SetTestValue((string)value); break;
            case SerialFeedback s: s.SetTestValue((string)value); break;
            default: throw new InvalidOperationException($"{member.Name} can't be mocked");
        }
    }

    /// <summary>
    /// Returns every feedback on the device that is in test mode to its live value: those found through
    /// interfaces and any in its <c>Feedbacks</c> collection.
    /// </summary>
    /// <param name="device">The device.</param>
    /// <param name="onError">Called for a feedback whose live value couldn't be read back. The rest are still cleared.</param>
    /// <returns>The names of the feedbacks cleared.</returns>
    public static IReadOnlyList<string> ClearTestValues(object device, Action<string, Exception> onError = null)
    {
        var feedbacks = new List<KeyValuePair<string, Feedback>>();

        foreach (var member in Find(device))
            feedbacks.Add(new KeyValuePair<string, Feedback>(member.Name, member.Feedback));

        if (device is IHasFeedback hasFeedback && hasFeedback.Feedbacks != null)
        {
            foreach (var feedback in hasFeedback.Feedbacks)
            {
                if (feedback != null)
                    feedbacks.Add(new KeyValuePair<string, Feedback>(string.IsNullOrEmpty(feedback.Key) ? feedback.GetType().Name : feedback.Key, feedback));
            }
        }

        var cleared = new List<string>();
        var seen = new HashSet<Feedback>();

        foreach (var pair in feedbacks)
        {
            if (!seen.Add(pair.Value) || !pair.Value.InTestMode)
                continue;

            try
            {
                // Leaves test mode and fires an update with the device's live value.
                pair.Value.ClearTestValue();
                cleared.Add(pair.Key);
            }
            catch (Exception e)
            {
                // The device's value function threw. Test mode is already off, so the next update
                // from the device shows its live value.
                cleared.Add(pair.Key);
                onError?.Invoke(pair.Key, e);
            }
        }

        return cleared;
    }

    private static void AddClassMember(List<MockFeedbackMember> members, string name, Feedback feedback, Type deviceType)
    {
        if (feedback == null || !TryGetKind(feedback, out var kind))
            return;

        // Already found through an interface, or under another class member's name.
        if (members.Any(m => ReferenceEquals(m.Feedback, feedback)))
            return;

        members.Add(new MockFeedbackMember(name, MockMemberSource.Class, deviceType.Name, null, feedback, kind));
    }

    private static bool IsFeedbackProperty(PropertyInfo property) =>
        typeof(Feedback).IsAssignableFrom(property.PropertyType) && property.CanRead && property.GetIndexParameters().Length == 0;

    private static Feedback ReadFeedback(Func<object> read) => ReadValue(read) as Feedback;

    private static object ReadValue(Func<object> read)
    {
        try
        {
            return read();
        }
        catch (Exception)
        {
            // A getter that throws isn't mockable; skip it rather than fail the whole device.
            return null;
        }
    }

    // A dictionary (or read-only dictionary) whose values are feedbacks, such as Dictionary<uint, StringFeedback>.
    private static bool IsFeedbackDictionary(Type type)
    {
        var interfaces = type.IsInterface ? type.GetInterfaces().Append(type) : type.GetInterfaces();
        return interfaces.Any(i =>
            i.IsGenericType
            && i.GetGenericTypeDefinition() == typeof(IEnumerable<>)
            && i.GetGenericArguments()[0] is var item
            && item.IsGenericType
            && item.GetGenericTypeDefinition() == typeof(KeyValuePair<,>)
            && typeof(Feedback).IsAssignableFrom(item.GetGenericArguments()[1]));
    }

    private static void AddDictionaryMembers(List<MockFeedbackMember> members, string name, object dictionary, Type deviceType)
    {
        if (!(dictionary is IEnumerable entries))
            return;

        List<object> snapshot;
        try
        {
            // A copy, so the plugin adding an entry meanwhile can't break the enumeration.
            snapshot = entries.Cast<object>().ToList();
        }
        catch (Exception)
        {
            return;
        }

        foreach (var entry in snapshot)
        {
            var entryType = entry.GetType();
            var key = entryType.GetProperty("Key")?.GetValue(entry);
            var feedback = entryType.GetProperty("Value")?.GetValue(entry) as Feedback;
            if (key == null)
                continue;

            AddClassMember(members, $"{name}[{Convert.ToString(key, CultureInfo.InvariantCulture)}]", feedback, deviceType);
        }
    }

    private static bool TryGetKind(Feedback feedback, out MockValueKind kind)
    {
        switch (feedback)
        {
            case BoolFeedback _: kind = MockValueKind.Bool; return true;
            case IntFeedback _: kind = MockValueKind.Int; return true;
            case StringFeedback _:
            case SerialFeedback _: kind = MockValueKind.String; return true;
            default: kind = default; return false;
        }
    }
}
