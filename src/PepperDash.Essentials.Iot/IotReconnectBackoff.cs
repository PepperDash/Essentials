using System;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// How long to wait before the next connection attempt: 5 s, doubling to 60 s (as the POC). The delay goes back to
/// 5 s only after a connection has stayed up for <see cref="StableAfter"/>, so a connection the broker drops at once
/// (a policy refusal, say) keeps backing off instead of retrying every 5 s.
/// </summary>
internal sealed class IotReconnectBackoff
{
    public static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long a connection must last before the delay resets.
    /// </summary>
    public static readonly TimeSpan StableAfter = MaxDelay;

    private TimeSpan _next = FirstDelay;

    /// <summary>
    /// The delay to wait now; the one after it doubles, up to <see cref="MaxDelay"/>.
    /// </summary>
    public TimeSpan NextDelay()
    {
        var delay = _next;
        _next = TimeSpan.FromTicks(Math.Min(_next.Ticks * 2, MaxDelay.Ticks));
        return delay;
    }

    /// <summary>
    /// Call when a connection ends, with how long it was up. Resets the delay when it lasted long enough.
    /// </summary>
    public void ConnectionEnded(TimeSpan upFor)
    {
        if (upFor >= StableAfter) _next = FirstDelay;
    }
}
