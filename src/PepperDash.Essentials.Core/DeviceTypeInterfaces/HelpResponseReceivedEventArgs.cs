using System;

namespace PepperDash.Essentials.Core.DeviceTypeInterfaces;

/// <summary>
/// One answer to a help request: the text, when it arrived, which request it answers and who sent it.
/// </summary>
public class HelpResponseReceivedEventArgs : EventArgs
{
    /// <summary>
    /// The answer. Never blank.
    /// </summary>
    public string Message { get; }

    /// <summary>
    /// When the device received the answer, UTC.
    /// </summary>
    public DateTime ReceivedAt { get; }

    /// <summary>
    /// The <see cref="HelpRequestedEventArgs.RequestId"/> of the request it answers, or null when it answers none in
    /// particular.
    /// </summary>
    public string RequestId { get; }

    /// <summary>
    /// Who answered, or null.
    /// </summary>
    public string From { get; }

    /// <summary>
    /// Creates the args.
    /// </summary>
    /// <param name="message">The answer.</param>
    /// <param name="receivedAt">When the device received it, UTC.</param>
    /// <param name="requestId">The request it answers. Blank means none.</param>
    /// <param name="from">Who answered. Blank means unknown.</param>
    public HelpResponseReceivedEventArgs(string message, DateTime receivedAt, string requestId = null, string from = null)
    {
        if (string.IsNullOrWhiteSpace(message)) throw new ArgumentException("a help response needs a message", nameof(message));

        Message = message;
        ReceivedAt = receivedAt;
        RequestId = string.IsNullOrWhiteSpace(requestId) ? null : requestId;
        From = string.IsNullOrWhiteSpace(from) ? null : from;
    }
}
