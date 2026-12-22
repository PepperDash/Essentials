// This file is also compiled into PepperDash.Essentials.Core.Tests, which enables nullable
// reference types. Core does not, so disabling explicitly keeps the behaviour identical in both.
#nullable disable

using System;
using System.Linq;
using System.Text;
using PepperDash.Core.Abstractions;

namespace PepperDash.Essentials.Core.Mock;

/// <summary>
/// The mock mode console commands: <c>mockon</c>, <c>mockoff</c>, <c>mockextend</c>, <c>mocklist</c>
/// and <c>mockclearall</c>.
/// </summary>
/// <remarks>
/// <para>Each command returns its answer as text, so the commands can be tested without a console.
/// <see cref="Register"/> wires them to a console. Lease changes are logged by <c>MockMode</c>, from the
/// lease manager's events, so these commands only answer the person who typed them.</para>
/// <para>This class has no Crestron references so it can be tested off-target.</para>
/// </remarks>
public class MockConsoleCommands
{
    /// <summary>
    /// The access level the commands need. Programmer, one level above Operator: mock mode changes what
    /// a device reports to the whole system, so it is a development tool, not an operator one.
    /// </summary>
    public const ConsoleAccessLevel AccessLevel = ConsoleAccessLevel.AccessProgrammer;

    private readonly MockLeaseManager _leases;
    private readonly Func<string, string> _resolveDeviceKey;
    private readonly Func<DateTime> _utcNow;

    /// <summary>Creates the commands.</summary>
    /// <param name="leases">The lease manager the commands change.</param>
    /// <param name="resolveDeviceKey">
    /// Returns the device's key as the program knows it (its exact case), or null if there is no such
    /// device. <c>mockon</c> refuses a key that doesn't resolve, so a typo can't create a lease.
    /// </param>
    /// <param name="utcNow">The clock. Null uses <see cref="DateTime.UtcNow"/>.</param>
    public MockConsoleCommands(MockLeaseManager leases, Func<string, string> resolveDeviceKey, Func<DateTime> utcNow = null)
    {
        _leases = leases ?? throw new ArgumentNullException(nameof(leases));
        _resolveDeviceKey = resolveDeviceKey ?? throw new ArgumentNullException(nameof(resolveDeviceKey));
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>Adds the commands to a console. Each answers on the console it was typed on.</summary>
    public void Register(ICrestronConsole console)
    {
        if (console == null)
            throw new ArgumentNullException(nameof(console));

        void Add(Func<string, string> command, string name, string help) =>
            console.AddNewConsoleCommand(args => console.ConsoleCommandResponse(Run(command, args)), name, help, AccessLevel);

        // Crestron allows 79 bytes of help text; longer text is cut short. "mockon ?" gives the details.
        Add(MockOn, "mockon", "Puts a device in mock mode: mockon <deviceKey> [duration] [note]");
        Add(MockOff, "mockoff", "Takes a device out of mock mode: mockoff <deviceKey>");
        Add(MockExtend, "mockextend", "Extends a device's mock mode: mockextend <deviceKey> <duration>");
        Add(MockList, "mocklist", "Lists the devices in mock mode and the time each has left");
        Add(MockClearAll, "mockclearall", "Takes every device out of mock mode");
    }

    /// <summary><c>mockon &lt;deviceKey&gt; [duration] [note]</c></summary>
    public string MockOn(string args)
    {
        var parts = Split(args, 3);
        if (parts.Length == 0 || IsHelp(parts[0]))
            return Usage("mockon <deviceKey> [duration] [note]",
                $"Puts a device in mock mode for the duration given, or {Hours(_leases.Options.DefaultDuration)} if none.",
                $"Durations {MockDuration.Examples}. Anything over {Hours(_leases.Options.MaxDuration)} is cut down to it.",
                "Running mockon on a device already in mock mode starts a new lease.");

        var deviceKey = _resolveDeviceKey(parts[0]);
        if (deviceKey == null)
            return $"No device with key '{parts[0]}'. Use devlist to see the device keys.";

        TimeSpan? duration = null;
        if (parts.Length > 1)
        {
            if (!MockDuration.TryParse(parts[1], out var parsed))
                return $"'{parts[1]}' isn't a duration. Use one {MockDuration.Examples}.";
            duration = parsed;
        }

        var note = parts.Length > 2 ? parts[2] : null;
        var wasMocked = _leases.IsMocked(deviceKey);
        var lease = _leases.Enable(deviceKey, duration, MockSource.Console, note);

        var answer = new StringBuilder();
        answer.Append($"{deviceKey}: mock mode on until {Until(lease)}.");
        if (duration.HasValue && duration.Value > _leases.Options.MaxDuration)
            answer.Append($" {MockDuration.Format(duration.Value)} was cut down to the {Hours(_leases.Options.MaxDuration)} ceiling.");
        if (wasMocked)
            answer.Append(" This replaces its previous lease.");
        return answer.ToString();
    }

    /// <summary><c>mockoff &lt;deviceKey&gt;</c></summary>
    public string MockOff(string args)
    {
        var parts = Split(args, 2);
        if (parts.Length == 0 || IsHelp(parts[0]))
            return Usage("mockoff <deviceKey>", "Takes a device out of mock mode.");

        var deviceKey = ResolveLeaseKey(parts[0]);
        return _leases.Disable(deviceKey, MockSource.Console)
            ? $"{deviceKey}: mock mode off."
            : $"{parts[0]} isn't in mock mode.";
    }

    /// <summary><c>mockextend &lt;deviceKey&gt; &lt;duration&gt;</c></summary>
    public string MockExtend(string args)
    {
        var parts = Split(args, 3);
        if (parts.Length < 2 || IsHelp(parts[0]))
            return Usage("mockextend <deviceKey> <duration>",
                "Adds time to a device's mock mode.",
                $"Durations {MockDuration.Examples}. A lease can't run past {Hours(_leases.Options.MaxDuration)} from when mockon turned it on.");

        if (!MockDuration.TryParse(parts[1], out var by))
            return $"'{parts[1]}' isn't a duration. Use one {MockDuration.Examples}.";

        var deviceKey = ResolveLeaseKey(parts[0]);
        if (!_leases.TryGetLease(deviceKey, out var before) || !_leases.IsMocked(deviceKey))
            return $"{parts[0]} isn't in mock mode. Use mockon to turn it on.";

        var after = _leases.Extend(deviceKey, by, MockSource.Console);
        if (after == null)
            return $"{parts[0]} isn't in mock mode. Use mockon to turn it on.";

        // How much was actually added: from the old expiry, or from now if that had passed.
        var from = before.ExpiresAtUtc > _utcNow() ? before.ExpiresAtUtc : _utcNow();
        var added = after.ExpiresAtUtc - from;

        var ceiling = MockLeaseRules.GetLatestExpiry(after.EnabledAtUtc, _leases.Options);
        var ceilingText = $"{Format(ceiling)}, {Hours(_leases.Options.MaxDuration)} after mockon";

        if (added <= TimeSpan.Zero)
            return $"{deviceKey}: nothing added. Mock mode already ends at its ceiling, {ceilingText}. Use mockon to start a new lease.";

        var answer = $"{deviceKey}: mock mode extended until {Until(after)}.";
        if (added < by)
            answer += $" Only {MockDuration.Format(added)} was added: the lease can't run past {ceilingText}.";
        return answer;
    }

    /// <summary><c>mocklist</c></summary>
    public string MockList(string args)
    {
        var now = _utcNow();
        var leases = _leases.Snapshot()
            .Where(p => !MockLeaseRules.IsExpired(p.Value, now))
            .OrderBy(p => p.Value.ExpiresAtUtc)
            .ToList();

        var limits = $"default {Hours(_leases.Options.DefaultDuration)}, ceiling {Hours(_leases.Options.MaxDuration)}";
        if (leases.Count == 0)
            return $"No devices are in mock mode ({limits}).";

        var rows = leases
            .Select(p => new[] { p.Key, Format(p.Value.ExpiresAtUtc), Left(p.Value.ExpiresAtUtc - now), p.Value.Source ?? "", p.Value.Note ?? "" })
            .ToList();
        var header = new[] { "Device", "Expires", "Left", "Source", "Note" };

        // Each column as wide as its widest value, so the table lines up whatever the keys are.
        var widths = Enumerable.Range(0, header.Length - 1)
            .Select(i => rows.Select(r => r[i].Length).Concat(new[] { header[i].Length }).Max())
            .ToArray();

        string Row(string[] cells) =>
            ("  " + string.Join("  ", cells.Take(widths.Length).Select((c, i) => c.PadRight(widths[i]))) + "  " + cells[widths.Length]).TrimEnd();

        var answer = new StringBuilder();
        answer.AppendLine($"{leases.Count} {(leases.Count == 1 ? "device" : "devices")} in mock mode ({limits}):");
        answer.AppendLine(Row(header));
        foreach (var row in rows)
            answer.AppendLine(Row(row));

        return answer.ToString().TrimEnd();
    }

    /// <summary><c>mockclearall</c></summary>
    public string MockClearAll(string args)
    {
        var count = _leases.ClearAll(MockSource.Console);
        return count == 0
            ? "No devices were in mock mode."
            : $"Mock mode off for {count} {(count == 1 ? "device" : "devices")}.";
    }

    // Answers with the error rather than throwing, since an exception escaping a console command is
    // only shown as a generic failure.
    private static string Run(Func<string, string> command, string args)
    {
        try
        {
            return command(args);
        }
        catch (Exception e)
        {
            return "Mock command failed: " + e.Message;
        }
    }

    // A lease can outlive its device (it was removed from config), so mockoff and mockextend use the
    // key as typed when no device resolves. Leases match keys without regard to case.
    private string ResolveLeaseKey(string typed) => _resolveDeviceKey(typed) ?? typed;

    private string Until(MockLease lease) =>
        $"{Format(lease.ExpiresAtUtc)} ({Left(lease.ExpiresAtUtc - _utcNow())} from now)";

    // Time left, rounded up to the whole minute: a 2 h lease read back a moment later shows 2h, not
    // 1h 59m, and a lease with seconds left still shows 1m until it ends.
    private static string Left(TimeSpan left)
    {
        if (left <= TimeSpan.Zero)
            return MockDuration.Format(TimeSpan.Zero);
        var minutes = (long)Math.Ceiling(left.TotalMinutes);
        return MockDuration.Format(TimeSpan.FromMinutes(minutes));
    }

    private static string Format(DateTime utc) => utc.ToString("yyyy-MM-dd HH:mm") + " UTC";

    // Lease limits read in hours, as the plan and the warnings state them: "72 h", not "3d".
    private static string Hours(TimeSpan duration) =>
        duration.TotalHours.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " h";

    private static bool IsHelp(string arg) => arg == "?" || arg.Equals("help", StringComparison.OrdinalIgnoreCase);

    private static string Usage(string syntax, params string[] lines) =>
        "Usage: " + syntax + Environment.NewLine + string.Join(Environment.NewLine, lines.Select(l => "  " + l));

    // Splits into at most `count` parts on whitespace; the last part keeps its spaces (for a note).
    private static string[] Split(string args, int count) =>
        (args ?? string.Empty).Trim().Split((char[])null, count, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim()).ToArray();
}
