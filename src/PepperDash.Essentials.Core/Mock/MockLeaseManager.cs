// This file is also compiled into PepperDash.Essentials.Core.Tests, which enables nullable
// reference types. Core does not, so disabling explicitly keeps the behaviour identical in both.
#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace PepperDash.Essentials.Core.Mock;

/// <summary>Raised when a device's lease starts, is extended or ends.</summary>
public class MockLeaseEventArgs : EventArgs
{
    /// <summary>Creates the event args.</summary>
    public MockLeaseEventArgs(string deviceKey, MockLease lease, string source, MockLeaseEndReason? endReason = null, bool restored = false)
    {
        Source = source;
        DeviceKey = deviceKey;
        Lease = lease;
        EndReason = endReason;
        Restored = restored;
    }

    /// <summary>True when the lease was read back from the lease file at startup, not newly turned on.</summary>
    public bool Restored { get; }

    /// <summary>The device the lease is for.</summary>
    public string DeviceKey { get; }

    /// <summary>A copy of the lease. For an ended lease, the lease as it was.</summary>
    public MockLease Lease { get; }

    /// <summary>
    /// Where this change came from, such as <c>console</c>; it can differ from the lease's own source,
    /// which is where mock mode was turned on. Null when the lease ended by itself, such as on expiry.
    /// </summary>
    public string Source { get; }

    /// <summary>Why the lease ended. Null when it started or was extended.</summary>
    public MockLeaseEndReason? EndReason { get; }
}

/// <summary>Raised when the lease file can't be read or saved.</summary>
public class MockLeaseFileErrorEventArgs : EventArgs
{
    /// <summary>Creates the event args.</summary>
    public MockLeaseFileErrorEventArgs(string message, Exception exception = null)
    {
        Message = message;
        Exception = exception;
    }

    /// <summary>What went wrong.</summary>
    public string Message { get; }

    /// <summary>The exception, if there was one.</summary>
    public Exception Exception { get; }
}

/// <summary>Raised when code handling a lease event throws, or the expiry check fails.</summary>
public class MockLeaseHandlerErrorEventArgs : EventArgs
{
    /// <summary>Creates the event args.</summary>
    public MockLeaseHandlerErrorEventArgs(string eventName, string deviceKey, Exception exception)
    {
        EventName = eventName;
        DeviceKey = deviceKey;
        Exception = exception;
    }

    /// <summary>The event being handled, such as <c>LeaseEnded</c>, or <c>CheckExpiry</c>.</summary>
    public string EventName { get; }

    /// <summary>The device the event was for, if any.</summary>
    public string DeviceKey { get; }

    /// <summary>What was thrown.</summary>
    public Exception Exception { get; }
}

/// <summary>
/// Holds which devices are in mock mode and until when, saves that to the lease file, and ends
/// leases when they expire.
/// </summary>
/// <remarks>
/// <para>Call <see cref="Load"/> at startup, before devices activate, so an expired lease never takes
/// effect even briefly. Then call <see cref="Start"/> to begin checking for expiry.</para>
/// <para>This class has no Crestron references so the lease rules can be tested off-target. Logging is
/// left to whoever handles its events; see <c>MockMode</c>.</para>
/// </remarks>
public sealed class MockLeaseManager : IDisposable
{
    /// <summary>The lease file's name, in the program's user folder.</summary>
    public const string FileName = "mockLeases.json";

    // Checked at least this often, so a clock change is noticed without waiting for the next expiry.
    private static readonly TimeSpan MaxCheckInterval = TimeSpan.FromMinutes(1);

    private readonly object _lock = new object();
    private readonly Dictionary<string, MockLease> _leases = new Dictionary<string, MockLease>(StringComparer.OrdinalIgnoreCase);
    private readonly Func<DateTime> _utcNow;
    private Timer _timer;
    private bool _disposed;

    /// <summary>
    /// Creates a manager for the lease file at <paramref name="filePath"/>.
    /// </summary>
    /// <param name="filePath">Full path of the lease file.</param>
    /// <param name="options">Default lease length and ceiling. Null uses the defaults.</param>
    /// <param name="utcNow">The clock. Null uses <see cref="DateTime.UtcNow"/>. Tests pass their own.</param>
    public MockLeaseManager(string filePath, MockLeaseOptions options = null, Func<DateTime> utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("A lease file path is required.", nameof(filePath));

        FilePath = filePath;
        Options = options ?? new MockLeaseOptions();
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>Full path of the lease file.</summary>
    public string FilePath { get; }

    /// <summary>Default lease length and ceiling.</summary>
    public MockLeaseOptions Options { get; }

    /// <summary>A device's lease started.</summary>
    public event EventHandler<MockLeaseEventArgs> LeaseStarted;

    /// <summary>A device's lease was extended.</summary>
    public event EventHandler<MockLeaseEventArgs> LeaseExtended;

    /// <summary>A device's lease ended. Its device must leave mock mode.</summary>
    public event EventHandler<MockLeaseEventArgs> LeaseEnded;

    /// <summary>The lease file couldn't be read or saved.</summary>
    public event EventHandler<MockLeaseFileErrorEventArgs> FileError;

    /// <summary>
    /// Code handling a lease event threw, or the expiry check failed. The exception is caught so it
    /// can't stop the program: lease events can be raised on a timer thread, where an uncaught
    /// exception ends the process. Every other handler still runs, and the lease change still stands.
    /// </summary>
    public event EventHandler<MockLeaseHandlerErrorEventArgs> HandlerError;

    /// <summary>True while any device has a lease. One cheap check for the hot path.</summary>
    public bool IsAnyActive { get; private set; }

    /// <summary>
    /// Reads the lease file, drops expired and unreadable entries, and saves the file back if anything
    /// was dropped or capped. If the file can't be read, nothing is mocked.
    /// </summary>
    /// <remarks>Raises <see cref="LeaseStarted"/> for each lease that is still in force.</remarks>
    public MockLeaseFileReadResult Load()
    {
        MockLeaseFileReadResult result;
        string json = null;

        try
        {
            if (File.Exists(FilePath))
                json = File.ReadAllText(FilePath);
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            result = new MockLeaseFileReadResult { Error = e.Message };
            OnFileError($"Unable to read lease file {FilePath}. No devices are mocked.", e);
            ReplaceAll(result);
            return result;
        }

        result = MockLeaseRules.Read(json, _utcNow(), Options);
        if (result.Error != null)
            OnFileError($"Unable to parse lease file {FilePath}: {result.Error}. No devices are mocked.");

        ReplaceAll(result);

        // A bad file is left alone so it can be looked at; the next change overwrites it.
        if (result.Error == null && (result.Dropped.Count > 0 || result.Capped.Count > 0))
            Save();

        foreach (var pair in Snapshot())
            Raise(LeaseStarted, nameof(LeaseStarted), new MockLeaseEventArgs(pair.Key, pair.Value, pair.Value.Source, restored: true));

        return result;
    }

    /// <summary>Starts the timer that ends leases when they expire.</summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_disposed || _timer != null)
                return;
            _timer = new Timer(_ => OnTimer(), null, Timeout.Infinite, Timeout.Infinite);
        }
        Reschedule();
    }

    /// <summary>
    /// Turns mock mode on for a device, replacing any lease it already has.
    /// </summary>
    /// <param name="deviceKey">The device.</param>
    /// <param name="duration">How long. Null uses the default; over the ceiling is cut down to it.</param>
    /// <param name="source">Where the request came from, such as <c>console</c>.</param>
    /// <param name="note">Optional reason.</param>
    /// <returns>A copy of the new lease.</returns>
    public MockLease Enable(string deviceKey, TimeSpan? duration, string source, string note = null)
    {
        RequireKey(deviceKey);
        var lease = MockLeaseRules.CreateLease(_utcNow(), duration, Options, source, note);

        lock (_lock)
        {
            _leases[deviceKey] = lease;
            UpdateActive();
        }

        Save();
        Reschedule();
        Raise(LeaseStarted, nameof(LeaseStarted), new MockLeaseEventArgs(deviceKey, lease.Clone(), source));
        return lease.Clone();
    }

    /// <summary>
    /// Extends a device's lease. The ceiling, measured from when the lease was turned on, still applies.
    /// </summary>
    /// <param name="deviceKey">The device.</param>
    /// <param name="by">How much time to add.</param>
    /// <param name="source">Where the extension came from. The lease keeps the source that turned it on.</param>
    /// <returns>
    /// A copy of the extended lease, or null if the device isn't mocked. If the lease is already at the
    /// ceiling it is returned unchanged, and <see cref="LeaseExtended"/> is not raised.
    /// </returns>
    public MockLease Extend(string deviceKey, TimeSpan by, string source)
    {
        RequireKey(deviceKey);
        MockLease copy;

        lock (_lock)
        {
            if (!_leases.TryGetValue(deviceKey, out var lease) || MockLeaseRules.IsExpired(lease, _utcNow()))
                return null;

            var before = lease.ExpiresAtUtc;
            MockLeaseRules.Extend(lease, _utcNow(), by, Options);
            copy = lease.Clone();

            // Already at the ceiling: nothing changed, so nothing to save or announce.
            if (lease.ExpiresAtUtc == before)
                return copy;
        }

        Save();
        Reschedule();
        Raise(LeaseExtended, nameof(LeaseExtended), new MockLeaseEventArgs(deviceKey, copy, source));
        return copy;
    }

    /// <summary>Turns mock mode off for a device.</summary>
    /// <param name="deviceKey">The device.</param>
    /// <param name="source">Where the change came from.</param>
    /// <returns>True if the device was mocked.</returns>
    public bool Disable(string deviceKey, string source) => End(new[] { deviceKey }, MockLeaseEndReason.TurnedOff, source) > 0;

    /// <summary>Turns mock mode off for every device.</summary>
    /// <param name="source">Where the change came from.</param>
    /// <returns>How many leases were cleared.</returns>
    public int ClearAll(string source)
    {
        string[] keys;
        lock (_lock)
            keys = _leases.Keys.ToArray();

        // Saved even when empty, so a file that couldn't be read is replaced.
        var count = End(keys, MockLeaseEndReason.ClearedAll, source);
        if (count == 0)
            Save();
        return count;
    }

    /// <summary>
    /// True if the device has a lease in force now. A lease past its expiry reads as not mocked,
    /// even before the timer has ended it.
    /// </summary>
    public bool IsMocked(string deviceKey)
    {
        if (!IsAnyActive || string.IsNullOrEmpty(deviceKey))
            return false;

        lock (_lock)
            return _leases.TryGetValue(deviceKey, out var lease) && !MockLeaseRules.IsExpired(lease, _utcNow());
    }

    /// <summary>Gets a copy of a device's lease, if it has one.</summary>
    public bool TryGetLease(string deviceKey, out MockLease lease)
    {
        lease = null;
        if (string.IsNullOrEmpty(deviceKey))
            return false;

        lock (_lock)
        {
            if (!_leases.TryGetValue(deviceKey, out var held))
                return false;
            lease = held.Clone();
            return true;
        }
    }

    /// <summary>Copies of every lease, keyed by device key.</summary>
    public IReadOnlyDictionary<string, MockLease> Snapshot()
    {
        lock (_lock)
            return _leases.ToDictionary(p => p.Key, p => p.Value.Clone(), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Ends every lease that has expired, or whose start is later than the clock. The timer calls
    /// this; tests can call it directly.
    /// </summary>
    /// <returns>How many leases ended.</returns>
    public int CheckExpiry()
    {
        var now = _utcNow();
        var ended = new List<KeyValuePair<string, MockLeaseEndReason>>();

        lock (_lock)
        {
            foreach (var pair in _leases)
            {
                var reason = MockLeaseRules.GetEndReason(pair.Value, now);
                if (reason != null)
                    ended.Add(new KeyValuePair<string, MockLeaseEndReason>(pair.Key, reason.Value));
            }
        }

        var count = 0;
        foreach (var group in ended.GroupBy(e => e.Value))
            count += End(group.Select(e => e.Key), group.Key, source: null);
        return count;
    }

    /// <summary>Stops the timer. Leases stay in the file.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
    }

    private int End(IEnumerable<string> keys, MockLeaseEndReason reason, string source)
    {
        var ended = new List<MockLeaseEventArgs>();

        lock (_lock)
        {
            foreach (var key in keys)
            {
                if (string.IsNullOrEmpty(key) || !_leases.TryGetValue(key, out var lease))
                    continue;
                _leases.Remove(key);
                ended.Add(new MockLeaseEventArgs(key, lease.Clone(), source, reason));
            }
            UpdateActive();
        }

        if (ended.Count == 0)
            return 0;

        Save();
        Reschedule();
        foreach (var args in ended)
            Raise(LeaseEnded, nameof(LeaseEnded), args);
        return ended.Count;
    }

    private void ReplaceAll(MockLeaseFileReadResult result)
    {
        lock (_lock)
        {
            _leases.Clear();
            foreach (var pair in result.Leases)
                _leases[pair.Key] = pair.Value;
            UpdateActive();
        }
    }

    private void Save()
    {
        string json;
        lock (_lock)
            json = MockLeaseRules.Write(_leases);

        try
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            // Written to a temp file then moved over, so a power cut can't leave half a file.
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            OnFileError($"Unable to save lease file {FilePath}. Mock state will not survive a restart.", e);
        }
    }

    private void OnTimer()
    {
        try
        {
            CheckExpiry();
        }
        catch (Exception e)
        {
            // This runs on a timer thread: an exception escaping it would end the program.
            ReportHandlerError(nameof(CheckExpiry), null, e);
        }
        finally
        {
            Reschedule();
        }
    }

    private void Reschedule()
    {
        lock (_lock)
        {
            if (_timer == null)
                return;

            if (_leases.Count == 0)
            {
                _timer.Change(Timeout.Infinite, Timeout.Infinite);
                return;
            }

            var untilNext = _leases.Values.Min(l => l.ExpiresAtUtc) - _utcNow();
            if (untilNext < TimeSpan.Zero)
                untilNext = TimeSpan.Zero;
            if (untilNext > MaxCheckInterval)
                untilNext = MaxCheckInterval;

            _timer.Change(untilNext, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Calls each handler on its own, so one that throws can't stop the others or escape to the caller.
    /// </summary>
    private void Raise(EventHandler<MockLeaseEventArgs> handlers, string eventName, MockLeaseEventArgs args)
    {
        if (handlers == null)
            return;

        foreach (EventHandler<MockLeaseEventArgs> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, args);
            }
            catch (Exception e)
            {
                ReportHandlerError(eventName, args.DeviceKey, e);
            }
        }
    }

    private void ReportHandlerError(string eventName, string deviceKey, Exception e)
    {
        try
        {
            HandlerError?.Invoke(this, new MockLeaseHandlerErrorEventArgs(eventName, deviceKey, e));
        }
        catch
        {
            // The error report itself failed. Nothing else can be done without risking the program.
        }
    }

    private void UpdateActive() => IsAnyActive = _leases.Count > 0;

    private void OnFileError(string message, Exception e = null)
    {
        var handlers = FileError;
        if (handlers == null)
            return;

        foreach (EventHandler<MockLeaseFileErrorEventArgs> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, new MockLeaseFileErrorEventArgs(message, e));
            }
            catch (Exception handlerException)
            {
                ReportHandlerError(nameof(FileError), null, handlerException);
            }
        }
    }

    private static void RequireKey(string deviceKey)
    {
        if (string.IsNullOrWhiteSpace(deviceKey))
            throw new ArgumentException("A device key is required.", nameof(deviceKey));
    }
}
