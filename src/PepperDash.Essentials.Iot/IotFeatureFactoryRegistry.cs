using System;
using System.Collections.Generic;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// Describes a single entry in <see cref="IotFeatureFactoryRegistry"/>.
/// </summary>
internal sealed class IotFeatureFactoryEntry
{
    /// <summary>
    /// The interface a device must implement to get this feature.
    /// </summary>
    public Type InterfaceType { get; }

    /// <summary>
    /// The feature's name. The processor switches the feature on by listing this key in the <c>iotpush</c> device's
    /// <c>features</c>.
    /// </summary>
    public string FeatureKey { get; }

    /// <summary>
    /// Optional additional condition. When <c>null</c> the entry matches any device
    /// whose runtime type satisfies <see cref="InterfaceType"/>.
    /// </summary>
    public Func<EssentialsDevice, bool> Predicate { get; }

    /// <summary>
    /// Factory that creates the feature for a device.
    /// </summary>
    public Func<EssentialsDevice, IotFeature> Factory { get; }

    public IotFeatureFactoryEntry(
        Type interfaceType,
        string featureKey,
        Func<EssentialsDevice, IotFeature> factory,
        Func<EssentialsDevice, bool> predicate = null)
    {
        IotLimits.RequireName(featureKey, nameof(featureKey));
        InterfaceType = interfaceType ?? throw new ArgumentNullException(nameof(interfaceType));
        FeatureKey = featureKey;
        Factory = factory ?? throw new ArgumentNullException(nameof(factory));
        Predicate = predicate;
    }

    /// <summary>
    /// Returns <c>true</c> when this entry should produce a feature for <paramref name="device"/>.
    /// </summary>
    public bool Matches(EssentialsDevice device)
    {
        return Predicate != null
            ? Predicate(device)
            : InterfaceType.IsAssignableFrom(device.GetType());
    }
}

/// <summary>
/// Maps device interfaces to IoT features, as <c>MessengerFactoryRegistry</c> does for Mobile Control messengers.
/// Adding a feature: write the feature class, add its entry here, and add its message to the Essentials IoT MQTT
/// API spec in the same PR.
/// </summary>
internal static class IotFeatureFactoryRegistry
{
    public static IReadOnlyList<IotFeatureFactoryEntry> Entries { get; } =
        new List<IotFeatureFactoryEntry>
        {
            // ── Device status ────────────────────────────────────────────────────────
            new IotFeatureFactoryEntry(
                typeof(ICommunicationMonitor),
                CommStatusFeature.FeatureName,
                d => new CommStatusFeature(d, IotDeviceConfig.FindLoaded(d.Key)?.Type),
                predicate: CommStatusFeature.Qualifies
            ),

            // ── Room events ──────────────────────────────────────────────────────────
            new IotFeatureFactoryEntry(
                typeof(IHasSessionFeedback),
                RatingFeature.FeatureName,
                d => new RatingFeature(d)
            ),
        };
}
