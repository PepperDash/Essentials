using System;

namespace PepperDash.Essentials.Core.DeviceTypeInterfaces;

/// <summary>
/// Carries a device's help requests out and the answers back in, as two events. It holds no history and decides
/// nothing about how a request is shown or answered: the program that uses it does that.
/// </summary>
/// <example>
/// A room program's user interface:
/// <code>
/// room.HelpRequests.ResponseReceived += (s, e) => ShowMessage(e.Message);   // show the answer
/// room.HelpRequests.SendRequest("The display will not turn on", "Example User"); // when someone asks for help
/// </code>
/// </example>
public class HelpRequestChannel
{
    private readonly Func<DateTime> _utcNow;

    /// <summary>
    /// Raised once for each request <see cref="SendRequest"/> makes. Subscribe to carry requests onward (the Essentials
    /// IoT <c>help</c> feature does).
    /// </summary>
    public event EventHandler<HelpRequestedEventArgs> Requested;

    /// <summary>
    /// Raised once for each answer <see cref="ReceiveResponse"/> is given. Subscribe to show answers to people.
    /// </summary>
    public event EventHandler<HelpResponseReceivedEventArgs> ResponseReceived;

    /// <summary>
    /// Creates a channel.
    /// </summary>
    public HelpRequestChannel()
        : this(null)
    {
    }

    /// <summary>
    /// Creates a channel with its own clock, for tests.
    /// </summary>
    /// <param name="utcNow">Returns the current UTC time. Null means <see cref="DateTime.UtcNow"/>.</param>
    public HelpRequestChannel(Func<DateTime> utcNow)
    {
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>
    /// Asks for help: gives the request a new id and raises <see cref="Requested"/>. Call it from the user interface.
    /// </summary>
    /// <param name="message">What the person wrote or chose, or null.</param>
    /// <param name="user">Who was signed in, or null when nobody was.</param>
    /// <returns>The request, with the id an answer will carry.</returns>
    public HelpRequestedEventArgs SendRequest(string message = null, string user = null)
    {
        var request = new HelpRequestedEventArgs(Guid.NewGuid().ToString(), _utcNow(), message, user);
        Requested?.Invoke(this, request);
        return request;
    }

    /// <summary>
    /// Hands in an answer and raises <see cref="ResponseReceived"/>. Called by whatever carries answers back (the
    /// Essentials IoT <c>help</c> feature does), not by the user interface.
    /// </summary>
    /// <param name="message">The answer. Required.</param>
    /// <param name="requestId">The id of the request it answers, or null when it answers none in particular.</param>
    /// <param name="from">Who answered, or null.</param>
    /// <exception cref="ArgumentException">When <paramref name="message"/> is blank.</exception>
    public HelpResponseReceivedEventArgs ReceiveResponse(string message, string requestId = null, string from = null)
    {
        if (string.IsNullOrWhiteSpace(message))
            throw new ArgumentException("a help response needs a message", nameof(message));

        var response = new HelpResponseReceivedEventArgs(message, _utcNow(), requestId, from);
        ResponseReceived?.Invoke(this, response);
        return response;
    }
}
