using System.Threading;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// Counts what the framework sent, dropped and received since the program started, for the <c>iotstatus</c> console
/// command. Thread-safe.
/// </summary>
internal sealed class IotCounters
{
    private long _eventsSent;
    private long _eventsDroppedOffline;
    private long _shadowUpdatesSent;
    private long _shadowUpdatesRejected;
    private long _desiredApplied;
    private long _desiredRejected;
    private long _inboundIgnored;
    private long _commandsAccepted;
    private long _commandsRejected;

    /// <summary>Commands a feature applied and the processor answered <c>accepted</c>.</summary>
    public long CommandsAccepted => Interlocked.Read(ref _commandsAccepted);

    /// <summary>Commands the processor answered <c>rejected</c>: unreadable, wrong envelope, unknown device, invalid
    /// data, or the feature refused or failed.</summary>
    public long CommandsRejected => Interlocked.Read(ref _commandsRejected);

    public void CommandAccepted() => Interlocked.Increment(ref _commandsAccepted);

    public void CommandRejected() => Interlocked.Increment(ref _commandsRejected);

    /// <summary>Events handed to the connection.</summary>
    public long EventsSent => Interlocked.Read(ref _eventsSent);

    /// <summary>Events dropped because the connection was down. Events are never queued while offline.</summary>
    public long EventsDroppedOffline => Interlocked.Read(ref _eventsDroppedOffline);

    /// <summary>Shadow updates (<c>reported</c>) handed to the connection.</summary>
    public long ShadowUpdatesSent => Interlocked.Read(ref _shadowUpdatesSent);

    /// <summary>Shadow updates AWS refused (<c>update/rejected</c>).</summary>
    public long ShadowUpdatesRejected => Interlocked.Read(ref _shadowUpdatesRejected);

    /// <summary>Desired entries a feature applied.</summary>
    public long DesiredApplied => Interlocked.Read(ref _desiredApplied);

    /// <summary>Desired entries refused: wrong shape or type, too large, failed validation, or the feature failed.</summary>
    public long DesiredRejected => Interlocked.Read(ref _desiredRejected);

    /// <summary>Inbound messages, sections or entries ignored: unreadable, or nothing uses them.</summary>
    public long InboundIgnored => Interlocked.Read(ref _inboundIgnored);

    public void EventSent() => Interlocked.Increment(ref _eventsSent);

    public void EventDroppedOffline() => Interlocked.Increment(ref _eventsDroppedOffline);

    public void ShadowUpdateSent() => Interlocked.Increment(ref _shadowUpdatesSent);

    public void ShadowUpdateRejected() => Interlocked.Increment(ref _shadowUpdatesRejected);

    public void Applied() => Interlocked.Increment(ref _desiredApplied);

    public void Rejected() => Interlocked.Increment(ref _desiredRejected);

    public void Ignored() => Interlocked.Increment(ref _inboundIgnored);
}
