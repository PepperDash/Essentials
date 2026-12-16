using System;

namespace PepperDash.Essentials.Core.DeviceTypeInterfaces;

/// <summary>
/// One help request: its id, when it was made, what was asked and by whom.
/// </summary>
public class HelpRequestedEventArgs : EventArgs
{
    /// <summary>
    /// The request's id, a UUID. An answer to this request carries it as its <see cref="HelpResponseReceivedEventArgs.RequestId"/>.
    /// </summary>
    public string RequestId { get; }

    /// <summary>
    /// When the request was made, UTC.
    /// </summary>
    public DateTime RequestedAt { get; }

    /// <summary>
    /// What the person wrote or chose, or null.
    /// </summary>
    public string Message { get; }

    /// <summary>
    /// Who was signed in, or null when nobody was.
    /// </summary>
    public string User { get; }

    /// <summary>
    /// Creates the args.
    /// </summary>
    /// <param name="requestId">The request's id.</param>
    /// <param name="requestedAt">When the request was made, UTC.</param>
    /// <param name="message">What was asked. Blank means none.</param>
    /// <param name="user">Who was signed in. Blank means nobody.</param>
    public HelpRequestedEventArgs(string requestId, DateTime requestedAt, string message = null, string user = null)
    {
        if (string.IsNullOrWhiteSpace(requestId)) throw new ArgumentException("a help request needs an id", nameof(requestId));

        RequestId = requestId;
        RequestedAt = requestedAt;
        Message = string.IsNullOrWhiteSpace(message) ? null : message;
        User = string.IsNullOrWhiteSpace(user) ? null : user;
    }
}
