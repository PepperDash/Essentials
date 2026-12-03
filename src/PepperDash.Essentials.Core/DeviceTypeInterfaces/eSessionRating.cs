namespace PepperDash.Essentials.Core.DeviceTypeInterfaces;

/// <summary>
/// How a person rated a session, for example with a thumbs up or down on a touchpanel as the room shuts down.
/// </summary>
/// <remarks>
/// The numbers are fixed: 0 none, 1 up, 2 down are the values systems that already collect ratings write and
/// whatever reads them expects. Never renumber them.
/// </remarks>
public enum eSessionRating
{
    /// <summary>No answer, for example because the shutdown prompt timed out. Still worth reporting: that a session
    /// ended without an answer is itself information.</summary>
    None = 0,

    /// <summary>Thumbs up.</summary>
    Up = 1,

    /// <summary>Thumbs down.</summary>
    Down = 2,
}
