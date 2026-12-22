// This file is also compiled into PepperDash.Essentials.Core.Tests, which enables nullable
// reference types. Core does not, so disabling explicitly keeps the behaviour identical in both.
#nullable disable

using System;
using Newtonsoft.Json;

namespace PepperDash.Essentials.Core.Mock;

/// <summary>
/// One device's permission to be in mock mode, until an absolute UTC time.
/// </summary>
/// <remarks>
/// Leases are saved to the lease file in the program's user folder, keyed by device key. They are
/// never stored in the config file: a config is deployed to client systems and has no expiry.
/// </remarks>
public class MockLease
{
    /// <summary>
    /// When mock mode was turned on, in UTC. Extending a lease doesn't change it. The lease ceiling
    /// is measured from this time, and a clock earlier than it means the clock went backwards.
    /// </summary>
    [JsonProperty("enabledAtUtc")]
    public DateTime EnabledAtUtc { get; set; }

    /// <summary>
    /// When mock mode turns off on its own, in UTC. An absolute time, so a restart doesn't reset it.
    /// </summary>
    [JsonProperty("expiresAtUtc")]
    public DateTime ExpiresAtUtc { get; set; }

    /// <summary>
    /// Where mock mode was turned on from, such as <c>console</c> or <c>webapi</c>.
    /// </summary>
    [JsonProperty("source")]
    public string Source { get; set; }

    /// <summary>
    /// Optional free text from whoever turned mock mode on, such as why.
    /// </summary>
    [JsonProperty("note", NullValueHandling = NullValueHandling.Ignore)]
    public string Note { get; set; }

    /// <summary>
    /// Returns a copy, so callers can't change a lease the manager holds.
    /// </summary>
    public MockLease Clone() => (MockLease)MemberwiseClone();
}
