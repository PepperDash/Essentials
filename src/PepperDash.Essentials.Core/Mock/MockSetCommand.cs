using System;
using System.Linq;
using System.Text;
using PepperDash.Core;
using PepperDash.Core.Abstractions;

namespace PepperDash.Essentials.Core.Mock;

/// <summary>
/// The <c>mockset</c> console command: sets a mocked device's feedback value by interface member,
/// such as <c>mockset display-1 power true</c>.
/// </summary>
/// <remarks>
/// The device must be in mock mode, so a test value can never outlive a lease. When the lease ends,
/// <c>MockMode</c> clears every test value on the device.
/// </remarks>
public class MockSetCommand
{
    /// <summary>The text that names this entry point in <c>[MOCK]</c> log lines.</summary>
    public const string LogSource = "mockset";

    private readonly MockLeaseManager _leases;
    private readonly Func<string, IKeyed> _findDevice;

    /// <summary>Creates the command.</summary>
    /// <param name="leases">The lease manager, to check the device is mocked.</param>
    /// <param name="findDevice">Returns the device for a key (case ignored), or null if there is none. Its <c>Key</c> is used as config spells it.</param>
    public MockSetCommand(MockLeaseManager leases, Func<string, IKeyed> findDevice)
    {
        _leases = leases ?? throw new ArgumentNullException(nameof(leases));
        _findDevice = findDevice ?? throw new ArgumentNullException(nameof(findDevice));
    }

    /// <summary>Adds <c>mockset</c> to a console, at the same access level as the other mock commands.</summary>
    public void Register(ICrestronConsole console)
    {
        if (console == null)
            throw new ArgumentNullException(nameof(console));

        // Crestron allows 79 bytes of help text. "mockset ?" gives the details.
        console.AddNewConsoleCommand(args => console.ConsoleCommandResponse(Run(args)), "mockset",
            "Sets a mocked device's value: mockset <deviceKey> <member> <value>", MockConsoleCommands.AccessLevel);
    }

    /// <summary>
    /// <c>mockset &lt;deviceKey&gt; [member] [value]</c>. With only a device key, lists the device's
    /// members and their values.
    /// </summary>
    public string MockSet(string args)
    {
        var parts = (args ?? "").Trim().Split((char[])null, 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || IsHelp(parts[0]))
            return Usage();

        var found = _findDevice(parts[0]);
        if (found == null)
            return $"No device with key '{parts[0]}'. Use devlist to see the device keys.";

        if (!_leases.IsMocked(found.Key))
            return $"{found.Key} isn't in mock mode. Turn it on first with: mockon {found.Key}";

        if (parts.Length == 1 || IsHelp(parts[1]))
            return ListMembers(found);

        var member = MockFeedbackMembers.Resolve(found, parts[1], out var error);
        if (member == null)
            return $"{found.Key} {error}.";

        if (parts.Length < 3)
            return $"{found.Key}: {member.Name} needs a value. It is {member.Kind.ToString().ToLowerInvariant()}: {Expected(member.Kind)}.";

        if (!MockFeedbackMembers.TryParseValue(member.Kind, parts[2], out var value))
            return $"'{parts[2]}' isn't a value for {member.Name}. Use {Expected(member.Kind)}.";

        MockFeedbackMembers.SetTestValue(member, value);

        var valueText = member.Kind == MockValueKind.Bool ? ((bool)value ? "true" : "false") : value.ToString();
        MockLog.Write(found.Key, $"mocking {member.Name} = {valueText} (source: {LogSource})", MockSource.Console, member.Name, value);

        return $"{found.Key}: {member.Name} = {member.DescribeValue()}";
    }

    private string Run(string args)
    {
        try
        {
            return MockSet(args);
        }
        catch (Exception e)
        {
            return "Mock command failed: " + e.Message;
        }
    }

    private static string ListMembers(IKeyed found)
    {
        var members = MockFeedbackMembers.Find(found);
        if (members.Count == 0)
            return $"{found.Key} has no feedbacks that can be mocked.";

        var nameWidth = members.Max(m => m.Name.Length);
        var kindWidth = members.Max(m => m.Kind.ToString().Length);
        var answer = new StringBuilder();
        answer.AppendLine($"{found.Key} members (mockset {found.Key} <member> <value>):");
        foreach (var m in members)
            answer.AppendLine($"  {m.Name.PadRight(nameWidth)}  {m.Kind.ToString().ToLowerInvariant().PadRight(kindWidth)}  {m.DescribeValue(),-18}  {m.Interface.Name}".TrimEnd());

        var aliases = MockFeedbackMembers.Aliases.Where(a => members.Any(m => m.Name == a.Value)).Select(a => $"{a.Key} = {a.Value}").ToList();
        if (aliases.Count > 0)
            answer.AppendLine("  Short names: " + string.Join(", ", aliases));

        return answer.ToString().TrimEnd();
    }

    private static string Expected(MockValueKind kind)
    {
        switch (kind)
        {
            case MockValueKind.Bool: return "true or false (on/off, yes/no and 1/0 also work)";
            case MockValueKind.Int: return "a whole number, such as 32767 (volume runs 0 to 65535)";
            default: return "any text";
        }
    }

    private static bool IsHelp(string arg) => arg == "?" || arg.Equals("help", StringComparison.OrdinalIgnoreCase);

    private static string Usage() => string.Join(Environment.NewLine,
        "Usage: mockset <deviceKey> [member] [value]",
        "  Sets a value on a device in mock mode, such as: mockset display-1 power true",
        "  The member is an interface feedback, by name (PowerIsOnFeedback), without",
        "  \"Feedback\" (PowerIsOn), or a short name: " + string.Join(", ", MockFeedbackMembers.Aliases.Keys) + ".",
        "  mockset <deviceKey> lists the device's members and their values.",
        "  Values stay until mock mode turns off for the device.");
}
