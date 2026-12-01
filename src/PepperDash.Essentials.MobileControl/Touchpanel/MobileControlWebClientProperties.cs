using Newtonsoft.Json;

namespace PepperDash.Essentials.Touchpanel;

/// <summary>
/// The config properties of a Mobile Control web client: a UI client that only runs in a browser, with no
/// Crestron panel or IP-ID behind it.
/// </summary>
public class MobileControlWebClientProperties
{
    /// <summary>
    /// The key of the room the client controls. Required.
    /// </summary>
    [JsonProperty("defaultRoomKey")]
    public string DefaultRoomKey { get; set; }

    /// <summary>
    /// Get the client's token from the Mobile Control server running on the processor instead of from the
    /// Mobile Control cloud server. The processor keeps the token in its secret file, so the client's URL stays
    /// the same across restarts until the token is removed with <c>MobileRemoveUiClient</c>.
    /// </summary>
    [JsonProperty("useDirectServer")]
    public bool UseDirectServer { get; set; } = false;

    /// <summary>
    /// An app route added to the client's URL, so it opens on that page, for example <c>/techPin</c> gives
    /// <c>http://[ip]:[port]/mc/app/techPin?token=[token]</c>. Optional; without it the URL opens the app's root.
    /// The path must not contain its own query string or a <c>.</c>, and must not repeat part of <c>/mc/app</c>
    /// (such as <c>/app</c>): the processor's app server can't serve those routes.
    /// </summary>
    [JsonProperty("defaultPath", NullValueHandling = NullValueHandling.Ignore)]
    public string DefaultPath { get; set; }
}
