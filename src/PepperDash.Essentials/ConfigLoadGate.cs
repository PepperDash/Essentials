using System;
using PepperDash.Core;

namespace PepperDash.Essentials;

/// <summary>
/// Lets the configuration load into the running program once. A later request (the go command,
/// the web API's loadConfig) restarts the program instead, so the configuration loads from a clean
/// start.
/// </summary>
/// <remarks>
/// <para>Loading again in place doesn't work: the device manager refuses devices once it has
/// activated, so a new configuration isn't applied, while every device already built (including
/// the refused ones) activates and initializes again, adding its console commands, routes and
/// connections a second time. Taking every device down cleanly would need every plugin to release
/// its hardware and connections, so a restart is the reliable way to load again.</para>
/// <para>A load that stops before building devices (the first start of a new program slot, which
/// only creates the folders) doesn't count: the next request loads in place.</para>
/// </remarks>
internal sealed class ConfigLoadGate
{
    private readonly object _lock = new();
    private readonly Func<bool> _canRestartProgram;
    private readonly Action _restartProgram;
    private bool _loaded;
    private bool _restartRequested;

    /// <param name="canRestartProgram">Whether the program can restart itself (a processor can; a VC-4 room can't).</param>
    /// <param name="restartProgram">Restarts the program.</param>
    public ConfigLoadGate(Func<bool> canRestartProgram, Action restartProgram)
    {
        _canRestartProgram = canRestartProgram ?? throw new ArgumentNullException(nameof(canRestartProgram));
        _restartProgram = restartProgram ?? throw new ArgumentNullException(nameof(restartProgram));
    }

    /// <summary>Whether a load has got as far as building devices.</summary>
    public bool IsLoaded
    {
        get { lock (_lock) return _loaded; }
    }

    /// <summary>
    /// Runs <paramref name="load"/> if nothing has loaded yet; otherwise restarts the program.
    /// Requests are handled one at a time, so a request during a load waits for it to finish.
    /// </summary>
    /// <param name="load">Loads the configuration; returns true once it has started building devices,
    /// even if it failed after that.</param>
    public void Run(Func<bool> load)
    {
        if (load == null) throw new ArgumentNullException(nameof(load));

        lock (_lock)
        {
            if (!_loaded)
            {
                _loaded = load();
                return;
            }

            if (_restartRequested)
            {
                Debug.LogInformation("Configuration is already loaded and a program restart has been requested");
                return;
            }

            // Load the configuration when the program starts again.
            Debug.SetDoNotLoadConfigOnNextBoot(false);

            if (!_canRestartProgram())
            {
                Debug.LogWarning("Configuration is already loaded. Restart the program to load it again");
                return;
            }

            _restartRequested = true;
        }

        Debug.LogInformation("Configuration is already loaded. Restarting the program to load it again");
        _restartProgram();
    }
}
