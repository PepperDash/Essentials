namespace PepperDash.Essentials.Core.DeviceTypeInterfaces;

/// <summary>
/// Defines the contract for a device, usually a room, where people can ask for help and receive an answer.
/// </summary>
/// <remarks>
/// The device exposes one <see cref="HelpRequestChannel"/>; everything goes through it:
/// <list type="bullet">
/// <item>A user interface (a touchpanel page, a button) calls <see cref="HelpRequestChannel.SendRequest"/> when someone
/// asks for help.</item>
/// <item>Whatever carries requests onward (for example the Essentials IoT <c>help</c> feature) subscribes to
/// <see cref="HelpRequestChannel.Requested"/>.</item>
/// <item>When an answer comes back, that carrier calls <see cref="HelpRequestChannel.ReceiveResponse"/>.</item>
/// <item>The user interface subscribes to <see cref="HelpRequestChannel.ResponseReceived"/> and shows the answer.</item>
/// </list>
/// A device implements this interface with one line: <c>public HelpRequestChannel HelpRequests { get; } = new HelpRequestChannel();</c>.
/// This is separate from Fusion's help request (<c>IFusionHelpRequest</c>), which belongs to that service.
/// </remarks>
public interface IHasHelpRequests
{
    /// <summary>
    /// The device's help requests and the answers to them.
    /// </summary>
    HelpRequestChannel HelpRequests { get; }
}
