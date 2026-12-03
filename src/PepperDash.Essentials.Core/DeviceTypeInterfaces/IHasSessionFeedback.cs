using System;

namespace PepperDash.Essentials.Core.DeviceTypeInterfaces;

/// <summary>
/// Defines the contract for a device, usually a room, that collects session ratings from the people using it and
/// raises each one as it arrives.
/// </summary>
/// <remarks>
/// The device decides how a rating is asked for and taken (a panel action, a button, a SIMPL join); this interface
/// only carries the result onward, so a consumer can report it without knowing where it came from.
/// </remarks>
public interface IHasSessionFeedback
{
    /// <summary>
    /// Raised once for every rating the device receives, including a session that ended without an answer.
    /// </summary>
    event EventHandler<SessionFeedbackEventArgs> SessionFeedbackReceived;
}

/// <summary>
/// One session rating: what was rated, how, by whom and when.
/// </summary>
public class SessionFeedbackEventArgs : EventArgs
{
    /// <summary>
    /// The context used when none is given: the session itself.
    /// </summary>
    public const string DefaultContext = "session";

    /// <summary>
    /// How the session was rated.
    /// </summary>
    public eSessionRating Rating { get; }

    /// <summary>
    /// When the device received the rating.
    /// </summary>
    public DateTime ReceivedAt { get; }

    /// <summary>
    /// What was rated, for example <c>session</c> or <c>tutorial</c>. Ratings that answer different questions must
    /// carry different contexts, so a consumer never averages them together. Never empty.
    /// </summary>
    public string Context { get; }

    /// <summary>
    /// Who was signed in when the rating was given, or null when nobody was. Captured at the moment of the rating,
    /// because the room may be handed to somebody else before anyone reads it.
    /// </summary>
    public string User { get; }

    /// <summary>
    /// Creates the args.
    /// </summary>
    /// <param name="rating">How the session was rated.</param>
    /// <param name="receivedAt">When the device received the rating.</param>
    /// <param name="context">What was rated. Blank means <see cref="DefaultContext"/>.</param>
    /// <param name="user">Who was signed in. Blank means nobody.</param>
    public SessionFeedbackEventArgs(eSessionRating rating, DateTime receivedAt, string context = DefaultContext, string user = null)
    {
        Rating = rating;
        ReceivedAt = receivedAt;
        Context = string.IsNullOrWhiteSpace(context) ? DefaultContext : context;
        User = string.IsNullOrWhiteSpace(user) ? null : user;
    }
}
