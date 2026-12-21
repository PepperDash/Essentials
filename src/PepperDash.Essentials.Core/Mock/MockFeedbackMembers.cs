using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;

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

/// <summary>
/// One feedback a mocked device exposes through an interface, such as
/// <c>IHasPowerControlWithFeedback.PowerIsOnFeedback</c>.
/// </summary>
public sealed class MockFeedbackMember
{
    internal MockFeedbackMember(string name, Type declaringInterface, Feedback feedback, MockValueKind kind)
    {
        Name = name;
        Interface = declaringInterface;
        Feedback = feedback;
        Kind = kind;
    }

    /// <summary>The interface property's name, such as <c>PowerIsOnFeedback</c>.</summary>
    public string Name { get; }

    /// <summary>The interface the property is declared on.</summary>
    public Type Interface { get; }

    /// <summary>The name with its interface, such as <c>IHasPowerControlWithFeedback.PowerIsOnFeedback</c>.</summary>
    public string QualifiedName => Interface.Name + "." + Name;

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
/// Finds a device's feedbacks through the interfaces it implements, sets their test values and clears them.
/// </summary>
/// <remarks>
/// <para>Feedbacks are found through interface properties, not by feedback key: many devices create
/// feedbacks with no key, or never add them to their <c>Feedbacks</c> collection. Any interface counts,
/// including ones a plugin defines, so a device gets mocking for every interface it implements.</para>
/// <para>A test value is the feedback's own <c>SetTestValue</c> state: every consumer (bridges, Mobile
/// Control, the debug app) sees it, and it wins over the device's live value until cleared.</para>
/// </remarks>
public static class MockFeedbackMembers
{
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
    /// Every feedback the device exposes through an interface property, sorted by name. A feedback
    /// exposed by more than one interface under the same name is listed once.
    /// </summary>
    public static IReadOnlyList<MockFeedbackMember> Find(object device)
    {
        var members = new List<MockFeedbackMember>();
        if (device == null)
            return members;

        foreach (var iface in device.GetType().GetInterfaces().OrderBy(i => i.Name, StringComparer.Ordinal))
        {
            foreach (var property in iface.GetProperties())
            {
                if (!typeof(Feedback).IsAssignableFrom(property.PropertyType) || !property.CanRead || property.GetIndexParameters().Length > 0)
                    continue;

                var feedback = ReadFeedback(property, device);
                if (feedback == null || !TryGetKind(feedback, out var kind))
                    continue;

                // The same feedback under the same name on two interfaces (IBasicVolumeWithFeedback and
                // IHasMuteControlWithFeedback both declare MuteFeedback) is one member.
                if (members.Any(m => m.Name == property.Name && ReferenceEquals(m.Feedback, feedback)))
                    continue;

                members.Add(new MockFeedbackMember(property.Name, iface, feedback, kind));
            }
        }

        return members.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.Interface.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Finds the member a name refers to. Accepts the property name (<c>PowerIsOnFeedback</c>), the
    /// name without "Feedback" (<c>PowerIsOn</c>), the name with its interface
    /// (<c>IHasPowerControlWithFeedback.PowerIsOnFeedback</c>) or an alias (<c>power</c>). Case is ignored.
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

        if (matches.Count == 1)
            return matches[0];

        if (matches.Count > 1)
        {
            error = $"has more than one '{name}': {string.Join(", ", matches.Select(m => m.QualifiedName))}. Use the full name";
            return null;
        }

        error = $"has no member '{name}'. Members: {string.Join(", ", members.Select(m => m.Name).Distinct())}";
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

    private static Feedback ReadFeedback(PropertyInfo property, object device)
    {
        try
        {
            // Through the interface's property, so explicit implementations are found too.
            return property.GetValue(device) as Feedback;
        }
        catch (Exception)
        {
            // A getter that throws isn't mockable; skip it rather than fail the whole device.
            return null;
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
