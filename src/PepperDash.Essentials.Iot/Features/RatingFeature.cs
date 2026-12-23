using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// The <c>data</c> of a <c>rating.feedback-received</c> event (spec 0.3.0, <c>rating-feedback-received.json</c>). Null
/// properties are left out.
/// </summary>
internal sealed class FeedbackReceivedData
{
    /// <summary>
    /// The Essentials key of the device that took the rating. The event topic names the processor, not the device.
    /// </summary>
    [JsonProperty("deviceKey")]
    public string DeviceKey { get; set; }

    /// <summary>
    /// The device's <c>Name</c> in Essentials, as people see it. Left out when the device has none.
    /// </summary>
    [JsonProperty("deviceName")]
    public string DeviceName { get; set; }

    /// <summary>
    /// 0 none, 1 up, 2 down (<see cref="eSessionRating"/>).
    /// </summary>
    [JsonProperty("rating")]
    public int Rating { get; set; }

    /// <summary>
    /// What was rated, for example <c>session</c>.
    /// </summary>
    [JsonProperty("context")]
    public string Context { get; set; }

    /// <summary>
    /// Who was signed in. Left out when nobody was.
    /// </summary>
    [JsonProperty("user")]
    public FeedbackUser User { get; set; }

    /// <summary>
    /// When the device received the rating, UTC, ISO 8601.
    /// </summary>
    [JsonProperty("receivedAt")]
    public string ReceivedAt { get; set; }
}

/// <summary>
/// The person behind a rating (spec <c>common.json</c> <c>user</c>). A touchpanel sign-in gives a name only.
/// </summary>
internal sealed class FeedbackUser
{
    [JsonProperty("name")]
    public string Name { get; set; }
}

/// <summary>
/// Event feature <c>rating</c>: sends <c>rating.feedback-received</c> once for every session rating a device with
/// <see cref="IHasSessionFeedback"/> raises, on <c>native-device/v1/{thing}/evt/rating/feedback-received</c>.
/// </summary>
/// <remarks>
/// Every rating is sent as the device raised it, including <see cref="eSessionRating.None"/> and one with nobody
/// signed in. A rating raised while IoT is disconnected is dropped and counted, never sent later.
/// </remarks>
internal sealed class RatingFeature : IotEventFeature
{
    public const string FeatureName = "rating";

    public static readonly IotEventDefinition<FeedbackReceivedData> FeedbackReceived =
        new IotEventDefinition<FeedbackReceivedData>("feedback-received", "1.0", Validate);

    private readonly IHasSessionFeedback _device;

    /// <param name="device">A device with <see cref="IHasSessionFeedback"/>.</param>
    public RatingFeature(EssentialsDevice device)
        : base(FeatureName, device)
    {
        _device = device as IHasSessionFeedback
            ?? throw new ArgumentException($"{device.Key} does not have IHasSessionFeedback", nameof(device));
    }

    protected override void Start()
    {
        _device.SessionFeedbackReceived += (s, e) => PublishEvent(FeedbackReceived, ToData(Device.Key, Device.Name, e));
    }

    /// <summary>
    /// The event's data for one rating. Null when there is none.
    /// </summary>
    internal static FeedbackReceivedData ToData(string deviceKey, string deviceName, SessionFeedbackEventArgs feedback)
    {
        if (feedback == null) return null;

        return new FeedbackReceivedData
        {
            DeviceKey = deviceKey,
            DeviceName = string.IsNullOrWhiteSpace(deviceName) ? null : deviceName,
            Rating = (int)feedback.Rating,
            Context = feedback.Context,
            User = feedback.User == null ? null : new FeedbackUser { Name = feedback.User },
            ReceivedAt = IotTime.ToSeconds(feedback.ReceivedAt),
        };
    }

    private static IEnumerable<string> Validate(FeedbackReceivedData data)
    {
        if (string.IsNullOrWhiteSpace(data.DeviceKey)) yield return "deviceKey is required";
        if (!Enum.IsDefined(typeof(eSessionRating), data.Rating)) yield return $"rating {data.Rating} is not 0, 1 or 2";
        if (string.IsNullOrWhiteSpace(data.Context)) yield return "context is required";
        if (data.User != null && string.IsNullOrWhiteSpace(data.User.Name)) yield return "user has no name";
        if (string.IsNullOrEmpty(data.ReceivedAt)) yield return "receivedAt is required";
    }
}
