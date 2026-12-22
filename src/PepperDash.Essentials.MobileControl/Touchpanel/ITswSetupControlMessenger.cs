using Newtonsoft.Json;
using PepperDash.Core;
using PepperDash.Core.Logging;
using PepperDash.Essentials.AppServer.Messengers;

namespace PepperDash.Essentials.Touchpanel;

/// <summary>
/// Messenger for opening a touchpanel's setup screen
/// </summary>
public class ITswSetupControlMessenger : MessengerBase
{
    private readonly ITswSetupControl _setupControl;

    /// <summary>
    /// Create an instance of the <see cref="ITswSetupControlMessenger"/> class.
    /// </summary>
    /// <param name="key">The key for this messenger</param>
    /// <param name="messagePath">The message path for this messenger</param>
    /// <param name="device">The device for this messenger</param>
    public ITswSetupControlMessenger(string key, string messagePath, Device device) : base(key, messagePath, device)
    {
        _setupControl = device as ITswSetupControl;
    }

    /// <inheritdoc />
    protected override void RegisterActions()
    {
        if (_setupControl == null)
        {
            this.LogInformation("{deviceKey} does not implement ITswSetupControl", _device.Key);
            return;
        }

        AddAction("/fullStatus", (id, context) => SendFullStatus(id));

        AddAction("/enterSetup", (id, context) => _setupControl.EnterSetup());
    }

    private void SendFullStatus(string id = null)
    {
        PostStatusMessage(new TswSetupStateMessage
        {
            EnterSetupSupported = _setupControl.EnterSetupSupported
        }, id);
    }
}

/// <summary>
/// The setup state of a touchpanel
/// </summary>
public class TswSetupStateMessage : DeviceStateMessageBase
{
    /// <summary>
    /// True if the panel can open its setup screen
    /// </summary>
    [JsonProperty("enterSetupSupported")]
    public bool EnterSetupSupported { get; set; }
}
