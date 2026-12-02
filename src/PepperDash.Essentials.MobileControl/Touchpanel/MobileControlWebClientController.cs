using System;
using System.Collections.Generic;
using PepperDash.Core.Logging;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.Config;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;
using Feedback = PepperDash.Essentials.Core.Feedback;

namespace PepperDash.Essentials.Touchpanel;

/// <summary>
/// A Mobile Control UI client that only runs in a browser, with no Crestron panel or IP-ID behind it.
/// </summary>
/// <remarks>
/// Mobile Control gives every <see cref="IMobileControlTouchpanelController"/> its own token, keyed by the
/// device key, and pushes the client's app URL with <see cref="SetAppUrl"/>. With <c>useDirectServer</c> the
/// processor creates the token once and keeps it in its secret file, so the URL can be bookmarked. The app
/// receives the device key as the client's touchpanel key, so app-side config can single the client out.
/// </remarks>
[Description("Mobile Control client that runs only in a browser, with no Crestron panel or IP-ID")]
public class MobileControlWebClientController : EssentialsDevice, IMobileControlTouchpanelController, IHasFeedback
{
    private readonly MobileControlWebClientProperties _config;

    private string _appUrl = string.Empty;

    /// <summary>
    /// The client's app URL with its token and the configured default path. Empty until Mobile Control sets it.
    /// </summary>
    public StringFeedback AppUrlFeedback { get; }

    /// <inheritdoc />
    public FeedbackCollection<Feedback> Feedbacks { get; }

    /// <inheritdoc />
    public string DefaultRoomKey => _config.DefaultRoomKey;

    /// <inheritdoc />
    public bool UseDirectServer => _config.UseDirectServer;

    /// <summary>
    /// Always false: a browser client isn't a Zoom Rooms controller.
    /// </summary>
    public bool ZoomRoomController => false;

    /// <summary>
    /// Initializes a new instance of the MobileControlWebClientController class.
    /// </summary>
    /// <param name="key">The device key, which is also the client's touchpanel key.</param>
    /// <param name="name">The device name.</param>
    /// <param name="config">The client's config properties.</param>
    public MobileControlWebClientController(string key, string name, MobileControlWebClientProperties config)
        : base(key, name)
    {
        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        // The room bridge and the direct server look the room up by this key for every touchpanel device.
        if (string.IsNullOrEmpty(config.DefaultRoomKey))
        {
            throw new ArgumentException($"Mobile Control web client '{key}' needs a defaultRoomKey", nameof(config));
        }

        _config = config;

        AppUrlFeedback = new StringFeedback($"{Key}-appUrl", () => _appUrl);

        Feedbacks = new FeedbackCollection<Feedback> { AppUrlFeedback };
    }

    /// <summary>
    /// Sets the client's app URL, adding the configured default path. Unlike a panel's URL it carries no cache
    /// buster, so it stays the same and can be bookmarked.
    /// </summary>
    /// <param name="url">The app URL with the client's token, from Mobile Control.</param>
    public void SetAppUrl(string url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return;
        }

        var appUrl = AppUrlPath.Insert(url, _config.DefaultPath);

        if (appUrl == _appUrl)
        {
            return;
        }

        _appUrl = appUrl;

        AppUrlFeedback.FireUpdate();

        // The URL carries the client's token, so it is only logged at Verbose, as for panels.
        this.LogVerbose("App URL: {appUrl}", _appUrl);
    }
}

/// <summary>
/// Builds <see cref="MobileControlWebClientController"/> devices (type <c>mcwebclient</c>).
/// </summary>
public class MobileControlWebClientControllerFactory : EssentialsDeviceFactory<MobileControlWebClientController>
{
    /// <summary>
    /// Initializes a new instance of the MobileControlWebClientControllerFactory class.
    /// </summary>
    public MobileControlWebClientControllerFactory()
    {
        TypeNames = new List<string> { "mcwebclient" };
    }

    /// <inheritdoc />
    public override EssentialsDevice BuildDevice(DeviceConfig dc)
    {
        var props = dc.Properties?.ToObject<MobileControlWebClientProperties>();

        return new MobileControlWebClientController(dc.Key, dc.Name, props);
    }
}
