using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace PepperDash.Essentials.Tests.Mock;

/// <summary>A clock that moves only when a test advances it, so timer tests don't wait or race.</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly List<ManualTimer> _timers = new();
    private DateTimeOffset _now = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Timers created and not disposed or fired.</summary>
    public int Pending => _timers.Count;

    public override DateTimeOffset GetUtcNow() => _now;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state, _now + dueTime);
        _timers.Add(timer);
        return timer;
    }

    /// <summary>Moves the clock, firing due timers in order. A timer set by a callback fires too if it is due.</summary>
    public void Advance(TimeSpan by)
    {
        var end = _now + by;
        while (_timers.Where(t => t.Due <= end).OrderBy(t => t.Due).FirstOrDefault() is { } next)
        {
            _timers.Remove(next);
            _now = next.Due;
            next.Fire();
        }
        _now = end;
    }

    private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state, DateTimeOffset due) : ITimer
    {
        public DateTimeOffset Due { get; } = due;
        public void Fire() => callback(state);
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException("The tests use one-shot timers.");
        public void Dispose() => owner._timers.Remove(this);
        public System.Threading.Tasks.ValueTask DisposeAsync() { Dispose(); return default; }
    }
}
