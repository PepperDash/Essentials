using PepperDash.Core;

namespace PepperDash.Essentials.Touchpanel;

/// <summary>
/// A touchpanel whose setup screen can be opened from its user interface.
/// </summary>
public interface ITswSetupControl : IKeyed
{
    /// <summary>
    /// True if this panel can open its setup screen
    /// </summary>
    bool EnterSetupSupported { get; }

    /// <summary>
    /// Open the panel's setup screen
    /// </summary>
    void EnterSetup();
}
