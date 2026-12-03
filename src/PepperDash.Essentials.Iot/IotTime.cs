using System;
using System.Globalization;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// Formats every timestamp the framework or a feature creates: ISO 8601 in UTC with a <c>Z</c>, always with the
/// invariant culture, so the processor's culture cannot change the separators or the calendar. Values a device reports
/// about itself are passed through as the device gave them and never go through here.
/// </summary>
internal static class IotTime
{
    /// <summary>
    /// Whole seconds: <c>2026-12-02T15:04:05Z</c>. Used for state (<c>since</c>) and event data (<c>receivedAt</c>).
    /// </summary>
    public const string SecondsFormat = "yyyy'-'MM'-'dd'T'HH':'mm':'ss'Z'";

    /// <summary>
    /// Milliseconds: <c>2026-12-02T15:04:05.678Z</c>. Used for the envelope <c>timestamp</c>.
    /// </summary>
    public const string MillisecondsFormat = "yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fff'Z'";

    /// <summary>
    /// <paramref name="time"/> in UTC, whole seconds. A time of kind <see cref="DateTimeKind.Local"/> or
    /// <see cref="DateTimeKind.Unspecified"/> is taken as the processor's local time and converted.
    /// </summary>
    public static string ToSeconds(DateTime time) =>
        time.ToUniversalTime().ToString(SecondsFormat, CultureInfo.InvariantCulture);

    /// <summary>
    /// <paramref name="time"/> in UTC, with milliseconds. Same conversion as <see cref="ToSeconds"/>.
    /// </summary>
    public static string ToMilliseconds(DateTime time) =>
        time.ToUniversalTime().ToString(MillisecondsFormat, CultureInfo.InvariantCulture);
}
