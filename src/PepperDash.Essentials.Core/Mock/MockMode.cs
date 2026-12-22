using System;
using System.IO;
using PepperDash.Core;
using Serilog.Events;

namespace PepperDash.Essentials.Core.Mock;

/// <summary>
/// The program's single <see cref="MockLeaseManager"/>, with its events written to the log.
/// </summary>
/// <remarks>
/// <see cref="Initialize"/> runs at startup, before devices activate, so an expired lease never takes
/// effect. Console commands, the web API and mock behaviors use <see cref="Leases"/>. Code that must
/// react when a device enters or leaves mock mode (clearing test values, pausing communications)
/// subscribes to the manager's <c>LeaseStarted</c> and <c>LeaseEnded</c> events.
/// </remarks>
public static class MockMode
{
    private static readonly object InitLock = new object();

    /// <summary>The lease manager. Null until <see cref="Initialize"/> has run.</summary>
    public static MockLeaseManager Leases { get; private set; }

    /// <summary>
    /// True if the device is in mock mode now. False before <see cref="Initialize"/> has run.
    /// </summary>
    public static bool IsMocked(string deviceKey)
    {
        var leases = Leases;
        return leases != null && leases.IsMocked(deviceKey);
    }

    /// <summary>
    /// Creates the lease manager for the program's user folder, loads the lease file (dropping
    /// expired entries) and starts the expiry timer. Runs once; later calls only check for expiry.
    /// </summary>
    /// <param name="filePathPrefix">The program's file path prefix, <c>Global.FilePathPrefix</c>.</param>
    /// <param name="options">Lease length and ceiling. Null uses the defaults.</param>
    public static void Initialize(string filePathPrefix, MockLeaseOptions options = null)
    {
        lock (InitLock)
        {
            if (Leases != null)
            {
                Leases.CheckExpiry();
                return;
            }

            if (string.IsNullOrWhiteSpace(filePathPrefix))
            {
                Debug.LogMessage(LogEventLevel.Warning, "[MOCK] No file path prefix; mock mode is unavailable");
                return;
            }

            var manager = new MockLeaseManager(Path.Combine(filePathPrefix, MockLeaseManager.FileName), options);
            manager.LeaseStarted += OnLeaseStarted;
            manager.LeaseExtended += OnLeaseExtended;
            manager.LeaseEnded += OnLeaseEnded;
            manager.LeaseEnded += ClearMockedValues;
            manager.FileError += OnFileError;
            manager.HandlerError += OnHandlerError;

            var result = manager.Load();
            foreach (var dropped in result.Dropped)
                MockLog.Write(dropped.Key, "mock lease dropped at startup (" + MockLeaseRules.Describe(dropped.Value) + ")", MockSource.Lease);
            foreach (var key in result.Capped)
                MockLog.Warning(key, "mock lease cut down to the " + manager.Options.MaxDuration.TotalHours + " h ceiling", MockSource.Lease);

            manager.Start();
            Leases = manager;

            RegisterConsoleCommands(manager);
        }
    }

    private static void RegisterConsoleCommands(MockLeaseManager manager)
    {
        var console = PepperDash.Core.Abstractions.DebugServiceRegistration.Console;
        if (console == null)
        {
            Debug.LogMessage(LogEventLevel.Warning, "[MOCK] No console registered; the mock console commands are unavailable");
            return;
        }

        // Resolves to the device's own key, so a lease is saved with the key as config spells it.
        var commands = new MockConsoleCommands(manager, key => DeviceManager.GetDeviceForKey(key)?.Key);
        commands.Register(console);

        new MockSetCommand(manager, DeviceManager.GetDeviceForKey).Register(console);
    }

    private static void OnLeaseStarted(object sender, MockLeaseEventArgs e)
    {
        var until = MockLeaseRules.FormatExpiry(e.Lease.ExpiresAtUtc, DateTime.UtcNow);
        var text = e.Restored
            ? $"mock mode on until {until}, restored from lease file (source: {e.Lease.Source})"
            : $"mock mode on until {until} (source: {e.Lease.Source})";
        if (!string.IsNullOrEmpty(e.Lease.Note))
            text += $", note: {e.Lease.Note}";

        // Restored leases are a warning: a device mocked across a restart must not go unnoticed.
        if (e.Restored)
            MockLog.Warning(e.DeviceKey, text, e.Lease.Source);
        else
            MockLog.Write(e.DeviceKey, text, e.Lease.Source);
    }

    private static void OnLeaseExtended(object sender, MockLeaseEventArgs e) =>
        MockLog.Write(e.DeviceKey, $"mock mode extended until {MockLeaseRules.FormatExpiry(e.Lease.ExpiresAtUtc, DateTime.UtcNow)}", e.Source);

    private static void OnLeaseEnded(object sender, MockLeaseEventArgs e)
    {
        var text = $"mock mode off ({MockLeaseRules.Describe(e.EndReason ?? MockLeaseEndReason.TurnedOff)})";
        var expired = e.EndReason == MockLeaseEndReason.Expired || e.EndReason == MockLeaseEndReason.ClockWentBackwards;

        if (expired)
            MockLog.Warning(e.DeviceKey, text, e.Source ?? MockSource.Lease);
        else
            MockLog.Write(e.DeviceKey, text, e.Source ?? MockSource.Lease);
    }

    private static void OnHandlerError(object sender, MockLeaseHandlerErrorEventArgs e)
    {
        // Logged as an error, not a [MOCK] line: it is a bug in the handling code, not mock activity.
        Debug.LogMessage(LogEventLevel.Error, e.Exception,
            "[MOCK] Error handling {eventName:l} for {deviceKey:l}: {error:l}. Other handlers still ran.",
            e.EventName, e.DeviceKey ?? "(no device)", e.Exception?.Message ?? "(no message)");
    }

    /// <summary>
    /// Returns every mocked value on the device to its live value when its lease ends, so a test value
    /// can never outlive mock mode.
    /// </summary>
    internal static void ClearMockedValues(object sender, MockLeaseEventArgs e)
    {
        var device = DeviceManager.GetDeviceForKey(e.DeviceKey);
        if (device == null)
            return;

        var cleared = MockFeedbackMembers.ClearTestValues(device, (member, ex) =>
            MockLog.Warning(e.DeviceKey, $"{member} left mock mode but its live value couldn't be read: {ex.Message}", e.Source ?? MockSource.Lease, member));

        if (cleared.Count > 0)
            MockLog.Write(e.DeviceKey, $"mocked values cleared: {string.Join(", ", cleared)}", e.Source ?? MockSource.Lease);
    }

    private static void OnFileError(object sender, MockLeaseFileErrorEventArgs e)
    {
        if (e.Exception != null)
            Debug.LogMessage(LogEventLevel.Warning, e.Exception, "[MOCK] {message:l}", e.Message);
        else
            Debug.LogMessage(LogEventLevel.Warning, "[MOCK] {message:l}", e.Message);
    }
}
