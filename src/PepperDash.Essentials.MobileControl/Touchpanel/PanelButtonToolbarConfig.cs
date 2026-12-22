using Newtonsoft.Json;

namespace PepperDash.Essentials.Touchpanel;

/// <summary>
/// Controls how Essentials drives the panel's button toolbar (virtual keys). Applies to x70
/// (TswXX70Base) and 1080 (TsxBase) panels. This is separate from <c>buttonToolbarTimeoutInS</c>, which Essentials doesn't read.
/// </summary>
public class PanelButtonToolbarConfig
{
    /// <summary>
    /// Whether to override the panel's own button toolbar settings. When false, no button toolbar
    /// signals are sent to the panel. When omitted, x70 panels are overridden and 1080 panels are
    /// overridden only if a state is configured.
    /// </summary>
    [JsonProperty("overridePanelSettings", NullValueHandling = NullValueHandling.Ignore)]
    public bool? OverridePanelSettings { get; set; }

    /// <summary>
    /// The toolbar state to apply while an application, such as Zoom Room Controls, is open.
    /// </summary>
    [JsonProperty("appOpen", NullValueHandling = NullValueHandling.Ignore)]
    public PanelButtonToolbarState AppOpen { get; set; }

    /// <summary>
    /// The toolbar state to apply while the application is hidden and the panel's own UI is showing.
    /// </summary>
    [JsonProperty("appHidden", NullValueHandling = NullValueHandling.Ignore)]
    public PanelButtonToolbarState AppHidden { get; set; }
}

/// <summary>
/// The button toolbar settings for one application state. A setting left out keeps its default.
/// </summary>
public class PanelButtonToolbarState
{
    /// <summary>Show or hide the button toolbar.</summary>
    [JsonProperty("visible", NullValueHandling = NullValueHandling.Ignore)]
    public bool? Visible { get; set; }

    /// <summary>Turn button 1 on or off.</summary>
    [JsonProperty("button1", NullValueHandling = NullValueHandling.Ignore)]
    public bool? Button1 { get; set; }

    /// <summary>Turn button 2 on or off.</summary>
    [JsonProperty("button2", NullValueHandling = NullValueHandling.Ignore)]
    public bool? Button2 { get; set; }

    /// <summary>Turn button 3 on or off.</summary>
    [JsonProperty("button3", NullValueHandling = NullValueHandling.Ignore)]
    public bool? Button3 { get; set; }

    /// <summary>Turn button 4 on or off.</summary>
    [JsonProperty("button4", NullValueHandling = NullValueHandling.Ignore)]
    public bool? Button4 { get; set; }

    /// <summary>Turn button 5 on or off.</summary>
    [JsonProperty("button5", NullValueHandling = NullValueHandling.Ignore)]
    public bool? Button5 { get; set; }

    /// <summary>Turn button 6 on or off.</summary>
    [JsonProperty("button6", NullValueHandling = NullValueHandling.Ignore)]
    public bool? Button6 { get; set; }
}
