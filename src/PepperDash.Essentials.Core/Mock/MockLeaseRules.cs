// This file is also compiled into PepperDash.Essentials.Core.Tests, which enables nullable
// reference types. Core does not, so disabling explicitly keeps the behaviour identical in both.
#nullable disable

using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PepperDash.Essentials.Core.Mock;

/// <summary>
/// Why a lease ended, or why it was dropped when the lease file was loaded.
/// </summary>
public enum MockLeaseEndReason
{
    /// <summary>Its expiry time passed.</summary>
    Expired,
    /// <summary>The clock is earlier than when the lease was turned on, so the clock can't be trusted.</summary>
    ClockWentBackwards,
    /// <summary>The entry in the lease file was missing a value or had one that couldn't be read.</summary>
    Invalid,
    /// <summary>Mock mode was turned off for the device.</summary>
    TurnedOff,
    /// <summary>Every lease was cleared at once.</summary>
    ClearedAll,
}

/// <summary>
/// The result of reading the lease file.
/// </summary>
public class MockLeaseFileReadResult
{
    /// <summary>Leases still in force, keyed by device key (case ignored).</summary>
    public Dictionary<string, MockLease> Leases { get; } = new Dictionary<string, MockLease>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Entries that were dropped, and why.</summary>
    public List<KeyValuePair<string, MockLeaseEndReason>> Dropped { get; } = new List<KeyValuePair<string, MockLeaseEndReason>>();

    /// <summary>Entries whose expiry was cut down to the ceiling.</summary>
    public List<string> Capped { get; } = new List<string>();

    /// <summary>Set when the whole file couldn't be read. Nothing is mocked then.</summary>
    public string Error { get; set; }
}

/// <summary>
/// The lease rules, with no file access or timers, so they can be tested on their own.
/// </summary>
/// <remarks>All times are UTC. Callers pass the current time in, so tests control the clock.</remarks>
public static class MockLeaseRules
{
    private static readonly JsonSerializerSettings SerializerSettings = new JsonSerializerSettings
    {
        DateTimeZoneHandling = DateTimeZoneHandling.Utc,
        DateFormatString = "yyyy-MM-ddTHH:mm:ssZ",
        Formatting = Formatting.Indented,
    };

    /// <summary>
    /// Returns why the lease is no longer in force at <paramref name="nowUtc"/>, or null if it is.
    /// </summary>
    public static MockLeaseEndReason? GetEndReason(MockLease lease, DateTime nowUtc)
    {
        if (lease == null)
            return MockLeaseEndReason.Invalid;

        // A clock earlier than the enable time means it was reset, for example after the processor
        // lost NTP and its RTC. The expiry can't be trusted, so the lease is over.
        if (nowUtc < lease.EnabledAtUtc)
            return MockLeaseEndReason.ClockWentBackwards;

        if (nowUtc >= lease.ExpiresAtUtc)
            return MockLeaseEndReason.Expired;

        return null;
    }

    /// <summary>True if the lease is no longer in force at <paramref name="nowUtc"/>.</summary>
    public static bool IsExpired(MockLease lease, DateTime nowUtc) => GetEndReason(lease, nowUtc) != null;

    /// <summary>The latest expiry the ceiling allows for a lease turned on at <paramref name="enabledAtUtc"/>.</summary>
    public static DateTime GetLatestExpiry(DateTime enabledAtUtc, MockLeaseOptions options)
    {
        var max = options.MaxDuration;
        return max >= DateTime.MaxValue - enabledAtUtc ? DateTime.MaxValue : enabledAtUtc + max;
    }

    /// <summary>
    /// Cuts the lease's expiry down to the ceiling. Returns true if it was changed.
    /// </summary>
    public static bool ApplyCeiling(MockLease lease, MockLeaseOptions options)
    {
        var latest = GetLatestExpiry(lease.EnabledAtUtc, options);
        if (lease.ExpiresAtUtc <= latest)
            return false;

        lease.ExpiresAtUtc = latest;
        return true;
    }

    /// <summary>
    /// Creates a lease starting at <paramref name="nowUtc"/>. A null or non-positive duration uses
    /// the default; anything over the ceiling is cut down to it.
    /// </summary>
    public static MockLease CreateLease(DateTime nowUtc, TimeSpan? duration, MockLeaseOptions options, string source, string note)
    {
        var length = duration.HasValue && duration.Value > TimeSpan.Zero ? duration.Value : options.DefaultDuration;
        if (length > options.MaxDuration)
            length = options.MaxDuration;

        return new MockLease
        {
            EnabledAtUtc = Truncate(nowUtc),
            ExpiresAtUtc = Truncate(nowUtc) + length,
            Source = source,
            Note = string.IsNullOrWhiteSpace(note) ? null : note,
        };
    }

    /// <summary>
    /// Extends the lease by <paramref name="by"/> from its current expiry, or from now if that has
    /// passed. The ceiling still applies, measured from when the lease was first turned on.
    /// </summary>
    public static void Extend(MockLease lease, DateTime nowUtc, TimeSpan by, MockLeaseOptions options)
    {
        if (by <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(by), "An extension must be longer than zero.");

        var from = lease.ExpiresAtUtc > nowUtc ? lease.ExpiresAtUtc : Truncate(nowUtc);
        var latest = GetLatestExpiry(lease.EnabledAtUtc, options);
        lease.ExpiresAtUtc = by >= latest - from ? latest : from + by;
    }

    /// <summary>
    /// Reads the lease file's text. Expired, clock-reset and unreadable entries are dropped, and
    /// expiries over the ceiling are cut down. If the text can't be parsed at all, no leases are
    /// returned and <see cref="MockLeaseFileReadResult.Error"/> is set.
    /// </summary>
    public static MockLeaseFileReadResult Read(string json, DateTime nowUtc, MockLeaseOptions options)
    {
        var result = new MockLeaseFileReadResult();

        if (string.IsNullOrWhiteSpace(json))
            return result;

        JObject root;
        try
        {
            using var reader = new JsonTextReader(new System.IO.StringReader(json))
            {
                DateParseHandling = DateParseHandling.None,
            };
            root = JObject.Load(reader);
        }
        catch (Exception e) when (e is JsonException || e is InvalidCastException)
        {
            result.Error = e.Message;
            return result;
        }

        foreach (var property in root.Properties())
        {
            var key = property.Name;
            var lease = ReadEntry(property.Value);

            if (string.IsNullOrWhiteSpace(key) || lease == null)
            {
                result.Dropped.Add(new KeyValuePair<string, MockLeaseEndReason>(key, MockLeaseEndReason.Invalid));
                continue;
            }

            if (ApplyCeiling(lease, options))
                result.Capped.Add(key);

            var endReason = GetEndReason(lease, nowUtc);
            if (endReason != null)
            {
                result.Dropped.Add(new KeyValuePair<string, MockLeaseEndReason>(key, endReason.Value));
                continue;
            }

            result.Leases[key] = lease;
        }

        return result;
    }

    /// <summary>Writes leases as the lease file's text.</summary>
    public static string Write(IDictionary<string, MockLease> leases)
    {
        var ordered = new SortedDictionary<string, MockLease>(leases, StringComparer.OrdinalIgnoreCase);
        return JsonConvert.SerializeObject(ordered, SerializerSettings);
    }

    /// <summary>
    /// Formats an expiry for a log line: the time alone if it is today (UTC), else the date as well.
    /// </summary>
    public static string FormatExpiry(DateTime expiresAtUtc, DateTime nowUtc)
    {
        return expiresAtUtc.Date == nowUtc.Date
            ? expiresAtUtc.ToString("HH:mm") + " UTC"
            : expiresAtUtc.ToString("yyyy-MM-dd HH:mm") + " UTC";
    }

    /// <summary>The text that follows "off" in a log line, such as "lease expired".</summary>
    public static string Describe(MockLeaseEndReason reason)
    {
        switch (reason)
        {
            case MockLeaseEndReason.Expired: return "lease expired";
            case MockLeaseEndReason.ClockWentBackwards: return "clock is earlier than the lease start";
            case MockLeaseEndReason.Invalid: return "lease entry could not be read";
            case MockLeaseEndReason.TurnedOff: return "turned off";
            case MockLeaseEndReason.ClearedAll: return "all leases cleared";
            default: return reason.ToString();
        }
    }

    private static MockLease ReadEntry(JToken token)
    {
        if (!(token is JObject entry))
            return null;

        if (!TryReadUtc(entry["enabledAtUtc"], out var enabled) || !TryReadUtc(entry["expiresAtUtc"], out var expires))
            return null;

        return new MockLease
        {
            EnabledAtUtc = enabled,
            ExpiresAtUtc = expires,
            Source = entry["source"]?.Type == JTokenType.String ? (string)entry["source"] : null,
            Note = entry["note"]?.Type == JTokenType.String ? (string)entry["note"] : null,
        };
    }

    private static bool TryReadUtc(JToken token, out DateTime value)
    {
        value = default;
        if (token == null || token.Type != JTokenType.String)
            return false;

        // A time with no offset is read as UTC, the same as the file's own format.
        if (!DateTimeOffset.TryParse((string)token, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
            return false;

        value = parsed.UtcDateTime;
        return true;
    }

    // Whole seconds, so what is saved to the file is exactly what is held in memory.
    private static DateTime Truncate(DateTime utc) =>
        new DateTime(utc.Ticks - utc.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
}
