using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace PepperDash.Essentials.Core.Mock;

/// <summary>
/// Makes a mocked device react to commands through one interface. Derive from
/// <see cref="MockBehavior{TInterface}"/>, which names the interface.
/// </summary>
/// <remarks>
/// <para><see cref="MockBehaviorRegistry"/> finds behaviors by reflection in Essentials' own assemblies
/// and creates one instance per mocked device, so a behavior can keep the device's mocked state in its
/// fields. A behavior needs a parameterless constructor; it may be internal.</para>
/// <para>Commands and timers can run at the same time on different threads. No lock is held while a
/// behavior runs, because setting a feedback calls other code that could deadlock with one. A behavior
/// with state that both use must protect it, without holding a lock while it sets a value.</para>
/// </remarks>
public abstract class MockBehavior
{
    private readonly object _timerLock = new object();
    private readonly HashSet<ScheduledAction> _timers = new HashSet<ScheduledAction>();
    private MockBehaviorSet _set;
    private volatile bool _halted;

    // Only MockBehavior<TInterface> derives from this, so every behavior names its interface.
    private protected MockBehavior()
    {
    }

    /// <summary>The key of the mocked device.</summary>
    public string DeviceKey => _set?.DeviceKey;

    /// <summary>True once the behavior has been stopped: it sets no more values and runs no more timers.</summary>
    internal bool IsHalted => _halted;

    /// <summary>
    /// Mock mode started for the device: set the default values here. Every behavior on the device has
    /// been created, but the ones after this one haven't started.
    /// </summary>
    protected virtual void Start()
    {
    }

    /// <summary>
    /// Mock mode ended for the device, or <see cref="Start"/> threw. Timers are already cancelled and
    /// <c>SetValue</c> no longer does anything. Feedback values are cleared for you; put back anything
    /// else the behavior changed.
    /// </summary>
    protected virtual void Stop()
    {
    }

    /// <summary>Runs a command sent to the mocked device.</summary>
    /// <param name="command">The interface method's name, such as <c>PowerOn</c>.</param>
    /// <param name="args">The method's arguments. Never null.</param>
    /// <returns>True if this behavior handled it. False to offer it to the device's other behaviors.</returns>
    protected virtual bool HandleCommand(string command, object[] args) => false;

    /// <summary>
    /// Another behavior on the same device, such as the warming timers a power behavior runs. Look it up
    /// each time it is needed: a behavior that failed to start is dropped.
    /// </summary>
    /// <returns>The behavior, or null if the device has none of this type.</returns>
    protected T Find<T>() where T : class => _set?.Find<T>();

    /// <summary>
    /// Runs an action once after a delay, unless the behavior is stopped first. An action that throws is
    /// logged. For a repeating action, such as a volume ramp, schedule the next step from the action.
    /// </summary>
    /// <returns>Dispose it to cancel the action.</returns>
    protected IDisposable Schedule(TimeSpan delay, Action action)
    {
        if (action == null)
            throw new ArgumentNullException(nameof(action));

        var scheduled = new ScheduledAction(this, action);
        lock (_timerLock)
        {
            // Checked under the lock Halt takes, so no timer is added after Halt has cancelled them.
            if (_halted || _set == null)
                return scheduled;

            scheduled.Begin(_set.Time, delay);
            _timers.Add(scheduled);
        }
        return scheduled;
    }

    /// <summary>Sets a mocked feedback value and logs it. Does nothing once the behavior is stopped.</summary>
    /// <param name="member">The feedback's name on the interface, for the log.</param>
    /// <param name="feedback">The device's feedback.</param>
    /// <param name="value">The value.</param>
    /// <param name="log">False to leave out the log line, such as for the steps of a volume ramp.</param>
    /// <returns>True if the value was set. False if the behavior is stopped or the device left the feedback null.</returns>
    protected bool SetValue(string member, BoolFeedback feedback, bool value, bool log = true) =>
        SetValue(member, feedback, () => feedback.SetTestValue(value), value, value ? "true" : "false", log);

    /// <inheritdoc cref="SetValue(string, BoolFeedback, bool, bool)"/>
    protected bool SetValue(string member, IntFeedback feedback, int value, bool log = true) =>
        SetValue(member, feedback, () => feedback.SetTestValue(value), value, value.ToString(CultureInfo.InvariantCulture), log);

    /// <inheritdoc cref="SetValue(string, BoolFeedback, bool, bool)"/>
    protected bool SetValue(string member, StringFeedback feedback, string value, bool log = true) =>
        SetValue(member, feedback, () => feedback.SetTestValue(value), value, value, log);

    private bool SetValue(string member, Feedback feedback, Action set, object value, string text, bool log)
    {
        if (_halted)
            return false;

        if (feedback == null)
        {
            MockLog.Warning(DeviceKey, $"{member} can't be mocked: the device has no feedback for it", MockSource.Behavior, member);
            return false;
        }

        set();

        // Stopped while setting it, and the mocked values may already have been cleared: take it back.
        // The barriers here and in Halt mean one side always sees the other's write.
        Interlocked.MemoryBarrier();
        if (_halted)
        {
            feedback.ClearTestValue();
            return false;
        }

        if (log)
            MockLog.Write(DeviceKey, $"mocking {member} = {text} (behavior)", MockSource.Behavior, member, value);
        return true;
    }

    internal virtual void Attach(MockBehaviorSet set) => _set = set;

    internal void InvokeStart() => Start();

    internal void InvokeStop() => Stop();

    internal bool InvokeCommand(string command, object[] args) => HandleCommand(command, args);

    /// <summary>Cancels the timers and turns off <c>SetValue</c>, before <see cref="Stop"/> runs.</summary>
    internal void Halt()
    {
        ScheduledAction[] timers;
        lock (_timerLock)
        {
            _halted = true;
            timers = new ScheduledAction[_timers.Count];
            _timers.CopyTo(timers);
            _timers.Clear();
        }
        Interlocked.MemoryBarrier();

        foreach (var timer in timers)
            timer.Dispose();
    }

    private void Forget(ScheduledAction timer)
    {
        lock (_timerLock)
            _timers.Remove(timer);
    }

    /// <summary>A one-shot timer that runs its action or is cancelled, never both.</summary>
    private sealed class ScheduledAction : IDisposable
    {
        private readonly MockBehavior _behavior;
        private readonly Action _action;
        private ITimer _timer;
        private int _done;

        public ScheduledAction(MockBehavior behavior, Action action)
        {
            _behavior = behavior;
            _action = action;
        }

        public void Begin(TimeProvider time, TimeSpan delay) =>
            _timer = time.CreateTimer(_ => Run(), null, delay, Timeout.InfiniteTimeSpan);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
                Release();
        }

        private void Run()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0)
                return;

            // This is a timer thread: an exception escaping it would end the program.
            try
            {
                Release();
                if (!_behavior._halted)
                    _action();
            }
            catch (Exception e)
            {
                MockBehaviorLog.Failure(_behavior.DeviceKey, $"{_behavior.GetType().Name} timer failed", e);
            }
        }

        private void Release()
        {
            // Also waits for Schedule to finish, so _timer is set even if the timer fires at once.
            _behavior.Forget(this);
            _timer?.Dispose();
        }
    }
}

/// <summary>
/// A mock behavior for the devices that implement <typeparamref name="TInterface"/>.
/// </summary>
/// <remarks>
/// To cover an open generic interface, make the behavior generic with the same type parameters:
/// <c>class InputsMock&lt;T&gt; : MockBehavior&lt;IHasInputs&lt;T&gt;&gt;</c> covers every <c>T</c>.
/// A behavior for one <c>T</c> is used ahead of it.
/// </remarks>
/// <typeparam name="TInterface">The interface the behavior mocks.</typeparam>
public abstract class MockBehavior<TInterface> : MockBehavior where TInterface : class
{
    /// <summary>The mocked device. Read its feedbacks here; calling its methods would run the real command.</summary>
    protected TInterface Device { get; private set; }

    internal override void Attach(MockBehaviorSet set)
    {
        base.Attach(set);
        Device = (TInterface)set.Device;
    }
}
