using System;
using PepperDash.Essentials.Core;

namespace PepperDash.Essentials.Touchpanel;

/// <summary>
/// One of a touchpanel's own levels, such as its screen brightness or speaker volume.
/// </summary>
public class PanelLevelControl : IBasicVolumeWithFeedback
{
    private readonly Action<ushort> _setLevel;
    private readonly Action<bool> _raise;
    private readonly Action<bool> _lower;
    private readonly Action<bool> _setMute;
    private readonly Func<bool> _isMuted;

    /// <inheritdoc />
    public string Key { get; }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public IntFeedback VolumeLevelFeedback { get; }

    /// <inheritdoc />
    public BoolFeedback MuteFeedback { get; }

    /// <summary>
    /// Create a level. Omit <paramref name="isMuted"/> and <paramref name="setMute"/> for a level that
    /// can't be muted; it then always reports unmuted.
    /// </summary>
    /// <param name="key">The key for this level</param>
    /// <param name="name">The name for this level</param>
    /// <param name="getLevel">Reads the level the panel reports</param>
    /// <param name="setLevel">Sends a new level to the panel</param>
    /// <param name="raise">Presses (true) or releases (false) the panel's level up signal</param>
    /// <param name="lower">Presses (true) or releases (false) the panel's level down signal</param>
    /// <param name="isMuted">Reads whether the panel reports the level muted</param>
    /// <param name="setMute">Mutes (true) or unmutes (false)</param>
    public PanelLevelControl(string key, string name, Func<ushort> getLevel, Action<ushort> setLevel,
        Action<bool> raise, Action<bool> lower, Func<bool> isMuted = null, Action<bool> setMute = null)
    {
        Key = key;
        Name = name;
        _setLevel = setLevel;
        _raise = raise;
        _lower = lower;
        _isMuted = isMuted;
        _setMute = setMute;

        VolumeLevelFeedback = new IntFeedback($"{key}-level", () => getLevel());
        MuteFeedback = new BoolFeedback($"{key}-mute", () => _isMuted?.Invoke() ?? false);
    }

    /// <summary>
    /// Publish the values the panel currently reports
    /// </summary>
    public void Update()
    {
        VolumeLevelFeedback.FireUpdate();
        MuteFeedback.FireUpdate();
    }

    /// <inheritdoc />
    public void SetVolume(ushort level) => _setLevel(level);

    /// <inheritdoc />
    public void VolumeUp(bool pressRelease) => _raise(pressRelease);

    /// <inheritdoc />
    public void VolumeDown(bool pressRelease) => _lower(pressRelease);

    /// <inheritdoc />
    public void MuteOn() => _setMute?.Invoke(true);

    /// <inheritdoc />
    public void MuteOff() => _setMute?.Invoke(false);

    /// <inheritdoc />
    public void MuteToggle() => _setMute?.Invoke(!(_isMuted?.Invoke() ?? false));
}
