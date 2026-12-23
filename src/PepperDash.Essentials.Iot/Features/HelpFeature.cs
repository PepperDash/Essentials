using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// The <c>data</c> of a <c>help.requested</c> event (spec 0.5.0, <c>help-requested.json</c>). Null properties are left
/// out.
/// </summary>
internal sealed class HelpRequestedData
{
    /// <summary>
    /// The Essentials key of the device (usually the room) where help was asked for. A <c>help.respond</c> command
    /// names the same key to answer it.
    /// </summary>
    [JsonProperty("deviceKey")]
    public string DeviceKey { get; set; }

    /// <summary>
    /// The device's <c>Name</c> in Essentials. Left out when it has none.
    /// </summary>
    [JsonProperty("deviceName")]
    public string DeviceName { get; set; }

    /// <summary>
    /// The request's id, a UUID. An answer quotes it as <c>requestId</c>.
    /// </summary>
    [JsonProperty("requestId")]
    public string RequestId { get; set; }

    /// <summary>
    /// What the person wrote or chose. Left out when nothing.
    /// </summary>
    [JsonProperty("message")]
    public string Message { get; set; }

    /// <summary>
    /// Who was signed in. Left out when nobody was.
    /// </summary>
    [JsonProperty("user")]
    public HelpUser User { get; set; }

    /// <summary>
    /// When the request was made, UTC, ISO 8601, whole seconds.
    /// </summary>
    [JsonProperty("requestedAt")]
    public string RequestedAt { get; set; }
}

/// <summary>
/// The <c>data</c> of a <c>help.respond</c> command (spec 0.5.0, <c>help-respond.json</c>): an answer for a device.
/// </summary>
internal sealed class HelpRespondData
{
    /// <summary>
    /// The device the answer is for. Required (every command names its device).
    /// </summary>
    [JsonProperty("deviceKey")]
    public string DeviceKey { get; set; }

    /// <summary>
    /// The answer. Required.
    /// </summary>
    [JsonProperty("message")]
    public string Message { get; set; }

    /// <summary>
    /// The <c>requestId</c> of the request it answers. Optional: an answer may answer none in particular.
    /// </summary>
    [JsonProperty("requestId")]
    public string RequestId { get; set; }

    /// <summary>
    /// Who answered. Optional.
    /// </summary>
    [JsonProperty("from")]
    public HelpUser From { get; set; }
}

/// <summary>
/// A person (spec <c>common.json</c> <c>user</c>): an id when the person came from Portal, a name for display.
/// </summary>
internal sealed class HelpUser
{
    [JsonProperty("id")]
    public string Id { get; set; }

    [JsonProperty("name")]
    public string Name { get; set; }
}

/// <summary>
/// Command feature <c>help</c>, both directions, for any device with <see cref="IHasHelpRequests"/>:
/// <list type="bullet">
/// <item>Out: each request the device's <see cref="HelpRequestChannel.Requested"/> raises is sent once as
/// <c>help.requested</c> on <c>native-device/v1/{thing}/evt/help/requested</c>.</item>
/// <item>In: a <c>help.respond</c> command on <c>native-device/v1/{thing}/cmd/help/respond</c> is checked and handed to the
/// device with <see cref="HelpRequestChannel.ReceiveResponse"/>, which raises
/// <see cref="HelpRequestChannel.ResponseReceived"/>; the processor answers <c>accepted</c>.</item>
/// </list>
/// </summary>
/// <remarks>
/// This feature only carries messages. Showing the answer to people is the device program's job: it subscribes to
/// <see cref="HelpRequestChannel.ResponseReceived"/>. A request raised while IoT is disconnected is dropped and counted,
/// never sent later.
/// </remarks>
internal sealed class HelpFeature : IotCommandFeature
{
    public const string FeatureName = "help";

    public static readonly IotEventDefinition<HelpRequestedData> Requested =
        new IotEventDefinition<HelpRequestedData>("requested", "1.0", ValidateRequest);

    public static readonly IotCommandDefinition<HelpRespondData> Respond =
        new IotCommandDefinition<HelpRespondData>("respond", "1.0", ValidateRespond);

    private readonly HelpRequestChannel _channel;

    /// <param name="device">A device with <see cref="IHasHelpRequests"/> and a channel.</param>
    public HelpFeature(EssentialsDevice device)
        : base(FeatureName, device)
    {
        _channel = (device as IHasHelpRequests)?.HelpRequests
            ?? throw new ArgumentException($"{device.Key} does not have IHasHelpRequests with a channel", nameof(device));

        AddCommand(Respond, ApplyResponse);
    }

    /// <summary>
    /// Whether the device can have this feature: it has <see cref="IHasHelpRequests"/> and its channel is set.
    /// </summary>
    public static bool Qualifies(EssentialsDevice device) => (device as IHasHelpRequests)?.HelpRequests != null;

    protected override void Start()
    {
        _channel.Requested += (s, e) => PublishEvent(Requested, ToData(Device.Key, Device.Name, e));
    }

    private string ApplyResponse(HelpRespondData data)
    {
        _channel.ReceiveResponse(data.Message, data.RequestId, string.IsNullOrWhiteSpace(data.From?.Name) ? data.From?.Id : data.From.Name);
        return null;
    }

    /// <summary>
    /// The event's data for one request. Null when there is none.
    /// </summary>
    internal static HelpRequestedData ToData(string deviceKey, string deviceName, HelpRequestedEventArgs request)
    {
        if (request == null) return null;

        return new HelpRequestedData
        {
            DeviceKey = deviceKey,
            DeviceName = string.IsNullOrWhiteSpace(deviceName) ? null : deviceName,
            RequestId = request.RequestId,
            Message = request.Message,
            User = request.User == null ? null : new HelpUser { Name = request.User },
            RequestedAt = IotTime.ToSeconds(request.RequestedAt),
        };
    }

    private static IEnumerable<string> ValidateRequest(HelpRequestedData data)
    {
        if (string.IsNullOrWhiteSpace(data.DeviceKey)) yield return "deviceKey is required";
        if (!Guid.TryParse(data.RequestId, out _)) yield return "requestId must be a UUID";
        if (string.IsNullOrEmpty(data.RequestedAt)) yield return "requestedAt is required";
    }

    private static IEnumerable<string> ValidateRespond(HelpRespondData data)
    {
        if (string.IsNullOrWhiteSpace(data.Message)) yield return "message is required";
        if (data.RequestId != null && !Guid.TryParse(data.RequestId, out _)) yield return "requestId must be a UUID";
    }
}
