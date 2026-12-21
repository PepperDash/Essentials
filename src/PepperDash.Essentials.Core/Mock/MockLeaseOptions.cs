// This file is also compiled into PepperDash.Essentials.Core.Tests, which enables nullable
// reference types. Core does not, so disabling explicitly keeps the behaviour identical in both.
#nullable disable

using System;

namespace PepperDash.Essentials.Core.Mock;

/// <summary>
/// How long a mock lease lasts when no duration is given, and the most it can ever last.
/// </summary>
public class MockLeaseOptions
{
    /// <summary>Lease length used when mock mode is turned on without a duration.</summary>
    public static readonly TimeSpan DefaultLeaseDuration = TimeSpan.FromHours(8);

    /// <summary>The ceiling. No lease lasts longer than this from when it was turned on.</summary>
    public static readonly TimeSpan DefaultMaxLeaseDuration = TimeSpan.FromHours(72);

    /// <summary>Lease length used when none is given. Cut down to <see cref="MaxDuration"/> if longer.</summary>
    public TimeSpan DefaultDuration { get; set; } = DefaultLeaseDuration;

    /// <summary>
    /// The ceiling: the longest a lease can last, measured from <see cref="MockLease.EnabledAtUtc"/>.
    /// Extensions can't push a lease past it, and neither can values edited into the file by hand.
    /// </summary>
    public TimeSpan MaxDuration { get; set; } = DefaultMaxLeaseDuration;
}
