// This file is also compiled into PepperDash.Essentials.Core.Tests, which enables nullable
// reference types. Core does not, so disabling explicitly keeps the behaviour identical in both.
#nullable disable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace PepperDash.Essentials.Core.Mock;

/// <summary>
/// Reads and writes the durations the mock commands take, such as <c>4h</c>, <c>90m</c> or <c>1d12h</c>.
/// </summary>
public static class MockDuration
{
    // Days, hours and minutes, each optional but in that order. A unit is always required, so "4"
    // can't be taken as hours by one person and minutes by another.
    private static readonly Regex Pattern = new Regex(
        @"^(?:(?<d>\d{1,4})d)?(?:(?<h>\d{1,5})h)?(?:(?<m>\d{1,6})m)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The formats accepted, for help and error text.</summary>
    public const string Examples = "such as 30m, 4h, 1d or 1h30m";

    /// <summary>
    /// Reads a duration. Returns false for anything without a unit, or that adds up to zero.
    /// </summary>
    public static bool TryParse(string text, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var match = Pattern.Match(text.Trim());
        if (!match.Success || match.Length == 0)
            return false;

        var total = Read(match, "d") * TimeSpan.TicksPerDay
            + Read(match, "h") * TimeSpan.TicksPerHour
            + Read(match, "m") * TimeSpan.TicksPerMinute;

        if (total <= 0)
            return false;

        duration = TimeSpan.FromTicks(total);
        return true;
    }

    /// <summary>
    /// Writes a duration for people, such as <c>3h 59m</c> or <c>2d 4h</c>. Under a minute reads <c>&lt;1m</c>.
    /// </summary>
    public static string Format(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
            return "0m";
        if (duration < TimeSpan.FromMinutes(1))
            return "<1m";

        var parts = new List<string>();
        if (duration.Days > 0)
            parts.Add(duration.Days.ToString(CultureInfo.InvariantCulture) + "d");
        if (duration.Hours > 0)
            parts.Add(duration.Hours.ToString(CultureInfo.InvariantCulture) + "h");
        if (duration.Minutes > 0)
            parts.Add(duration.Minutes.ToString(CultureInfo.InvariantCulture) + "m");
        return string.Join(" ", parts);
    }

    private static long Read(Match match, string group) =>
        match.Groups[group].Success ? long.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture) : 0;
}
