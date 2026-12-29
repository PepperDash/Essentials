using System;
using System.Collections.Generic;
using System.Linq;
using PepperDash.Core;

namespace PepperDash.Essentials.Core.Mock;

/// <summary>
/// The behaviors running on one mocked device, from when its lease starts until it ends. Each call into
/// a behavior is caught on its own, so one that throws doesn't affect the others.
/// </summary>
internal sealed class MockBehaviorSet
{
    private readonly object _lock = new object();
    private readonly List<MockBehavior> _behaviors = new List<MockBehavior>();
    // Replaced, never changed, so a command can read it while behaviors start and stop.
    private volatile MockBehavior[] _started = Array.Empty<MockBehavior>();
    private bool _starting;
    private bool _stopping;

    /// <summary>Creates the device's behaviors without starting them, so each can find the others.</summary>
    public MockBehaviorSet(IKeyed device, IReadOnlyCollection<MockBehaviorDefinition> definitions, TimeProvider time)
    {
        Device = device;
        Time = time;

        var matches = device.GetType().GetInterfaces()
            .Select(i => (Interface: i, Definition: MockBehaviorDefinition.Choose(definitions, i)))
            .Where(m => m.Definition != null)
            .OrderBy(m => m.Definition.BehaviorType.FullName, StringComparer.Ordinal)
            .ThenBy(m => m.Interface.ToString(), StringComparer.Ordinal);

        foreach (var (deviceInterface, definition) in matches)
        {
            try
            {
                var behavior = definition.CreateFor(deviceInterface);
                behavior.Attach(this);
                _behaviors.Add(behavior);
            }
            catch (Exception e)
            {
                MockBehaviorLog.Failure(DeviceKey, $"{definition.BehaviorType.Name} couldn't be created", e);
            }
        }
    }

    public IKeyed Device { get; }

    public string DeviceKey => Device.Key;

    public TimeProvider Time { get; }

    public T Find<T>() where T : class => _behaviors.FirstOrDefault(b => b is T && !b.IsHalted) as T;

    /// <summary>Starts each behavior in turn. One that throws is stopped and dropped.</summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_starting || _stopping)
                return;
            _starting = true;
        }

        foreach (var behavior in _behaviors)
        {
            lock (_lock)
            {
                if (_stopping)
                    break;
            }

            try
            {
                behavior.InvokeStart();
                _started = _started.Append(behavior).ToArray();
            }
            catch (Exception e)
            {
                MockBehaviorLog.Failure(DeviceKey, $"{behavior.GetType().Name} failed to start", e);
                behavior.Halt();
                StopOne(behavior);
            }
        }

        bool stop;
        lock (_lock)
        {
            _starting = false;
            stop = _stopping;
        }

        if (stop)
            StopStarted();
    }

    /// <summary>
    /// Stops every behavior, last started first. When this returns no behavior can set a value, even if
    /// one is still starting on another thread; that thread then stops the ones it started.
    /// </summary>
    public void Stop()
    {
        bool startIsRunning;
        lock (_lock)
        {
            if (_stopping)
                return;
            _stopping = true;
            startIsRunning = _starting;
        }

        // All of them first, so a behavior being stopped can't set a value through another.
        foreach (var behavior in _behaviors)
            behavior.Halt();

        if (!startIsRunning)
            StopStarted();
    }

    /// <summary>Offers a command to each behavior until one handles it.</summary>
    public MockCommandResult SendCommand(string command, string source, object[] args)
    {
        var failed = false;

        foreach (var behavior in _started)
        {
            try
            {
                if (!behavior.IsHalted && behavior.InvokeCommand(command, args))
                    return MockCommandResult.Handled;
            }
            catch (Exception e)
            {
                failed = true;
                MockBehaviorLog.Failure(DeviceKey, $"{behavior.GetType().Name} failed on {command} (from {source})", e);
            }
        }

        return failed ? MockCommandResult.Failed : MockCommandResult.NotHandled;
    }

    private void StopStarted()
    {
        foreach (var behavior in _started.Reverse())
            StopOne(behavior);
    }

    private void StopOne(MockBehavior behavior)
    {
        try
        {
            behavior.InvokeStop();
        }
        catch (Exception e)
        {
            MockBehaviorLog.Failure(DeviceKey, $"{behavior.GetType().Name} failed to stop", e);
        }
    }
}
