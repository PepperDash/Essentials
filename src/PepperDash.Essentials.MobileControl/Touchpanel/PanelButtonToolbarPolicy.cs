namespace PepperDash.Essentials.Touchpanel;

/// <summary>
/// Which button toolbar behavior a panel's configuration asks for.
/// </summary>
public enum PanelButtonToolbarMode
{
    /// <summary>No states are configured and Essentials' built-in behavior applies.</summary>
    Default,

    /// <summary>Essentials sends no button toolbar signals.</summary>
    Unmanaged,

    /// <summary>At least one state is configured.</summary>
    Configured
}

/// <summary>
/// The complete button toolbar state to send to a panel.
/// </summary>
public record ResolvedButtonToolbarState(
    bool Visible, bool Button1, bool Button2, bool Button3, bool Button4, bool Button5, bool Button6);

/// <summary>
/// Turns the optional <see cref="PanelButtonToolbarConfig"/> into the behavior to apply.
/// </summary>
public static class PanelButtonToolbarPolicy
{
    /// <summary>
    /// Gets the behavior the configuration asks for.
    /// </summary>
    /// <param name="config">The panel's toolbar configuration, or null if it has none.</param>
    /// <param name="managedByDefault">
    /// Whether this panel family's toolbar is managed when the configuration doesn't say.
    /// </param>
    public static PanelButtonToolbarMode GetMode(PanelButtonToolbarConfig config, bool managedByDefault)
    {
        if (config?.OverridePanelSettings == false) return PanelButtonToolbarMode.Unmanaged;

        if (config?.AppOpen != null || config?.AppHidden != null) return PanelButtonToolbarMode.Configured;

        return config?.OverridePanelSettings ?? managedByDefault
            ? PanelButtonToolbarMode.Default
            : PanelButtonToolbarMode.Unmanaged;
    }

    /// <summary>
    /// Merges the configured state over the default for that state. By default the toolbar and
    /// button 2 are on while an application is open, and everything else is off.
    /// </summary>
    public static ResolvedButtonToolbarState Resolve(PanelButtonToolbarConfig config, bool appOpen)
    {
        var state = appOpen ? config?.AppOpen : config?.AppHidden;

        return new ResolvedButtonToolbarState(
            state?.Visible ?? appOpen,
            state?.Button1 ?? false,
            state?.Button2 ?? appOpen,
            state?.Button3 ?? false,
            state?.Button4 ?? false,
            state?.Button5 ?? false,
            state?.Button6 ?? false);
    }
}
