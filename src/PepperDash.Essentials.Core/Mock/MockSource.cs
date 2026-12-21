// This file is also compiled into PepperDash.Essentials.Core.Tests, which enables nullable
// reference types. Core does not, so disabling explicitly keeps the behaviour identical in both.
#nullable disable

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
