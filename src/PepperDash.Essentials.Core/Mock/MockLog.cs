using PepperDash.Core;
using Serilog.Context;
using Serilog.Events;

namespace PepperDash.Essentials.Core.Mock;

/// <summary>
/// Where a mock change came from. Used as the <c>Source</c> log property and saved on leases.
/// </summary>
public static class MockSource
{
    /// <summary>A console command.</summary>
    public const string Console = "console";
    /// <summary>The Essentials web API, including Dev Tools.</summary>
    public const string WebApi = "webapi";
    /// <summary>A Mobile Control messenger.</summary>
    public const string MobileControl = "mobilecontrol";
    /// <summary>An EISC bridge.</summary>
    public const string Bridge = "bridge";
    /// <summary>The devjson console command.</summary>
    public const string DevJson = "devjson";
    /// <summary>A mock behavior reacting to a command.</summary>
    public const string Behavior = "behavior";
    /// <summary>The lease manager itself, such as on expiry.</summary>
    public const string Lease = "lease";
}

/// <summary>
/// Writes every mock-mode log line, so a test log shows which results came from a mocked device.
/// </summary>
/// <remarks>
/// Each line reads <c>[MOCK] {key}: {text}</c> and is written at Information level, so it shows at the
/// default level. Each also carries the Serilog properties <c>Mock</c> (true), <c>Key</c>,
/// <c>Member</c>, <c>Value</c> and <c>Source</c>, so a sink can filter to mock activity alone.
/// </remarks>
public static class MockLog
{
    private const string Template = "[MOCK] {Key:l}: {MockText:l}";

    /// <summary>Writes a mock log line at Information level.</summary>
    /// <param name="deviceKey">The mocked device.</param>
    /// <param name="text">What happened, as literal text (not a template).</param>
    /// <param name="source">Where the change came from; see <see cref="MockSource"/>.</param>
    /// <param name="member">The interface member involved, such as <c>PowerIsOnFeedback</c>, if any.</param>
    /// <param name="value">The value set, if any.</param>
    public static void Write(string deviceKey, string text, string source = null, string member = null, object value = null) =>
        Write(LogEventLevel.Information, deviceKey, text, source, member, value);

    /// <summary>Writes a mock log line at Warning level, for things a tester must notice.</summary>
    public static void Warning(string deviceKey, string text, string source = null, string member = null, object value = null) =>
        Write(LogEventLevel.Warning, deviceKey, text, source, member, value);

    /// <summary>Writes a mock log line at the given level.</summary>
    public static void Write(LogEventLevel level, string deviceKey, string text, string source, string member, object value)
    {
        using (LogContext.PushProperty("Mock", true))
        using (LogContext.PushProperty("Member", member))
        using (LogContext.PushProperty("Value", value))
        using (LogContext.PushProperty("Source", source))
        using (LogContext.PushProperty("Key", deviceKey))
        {
            Debug.LogMessage(level, Template, deviceKey, text);
        }
    }
}
