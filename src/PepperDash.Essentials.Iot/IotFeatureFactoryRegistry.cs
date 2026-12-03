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

    /// <summary>
    /// For a state or desired feature: the shadow it writes, the same as the feature's own
    /// <see cref="IotStateFeature.Shadow"/>. Null for an event feature. Lets the framework delete the feature's
    /// section when the processor switches the feature off, when no instance of it exists.
    /// </summary>
    public IotShadow Shadow { get; }

    /// <summary>
    /// For a state or desired feature: its section of <see cref="Shadow"/>, the same as the feature's own
    /// <see cref="IotStateFeature.SectionKey"/>. Null for an event feature.
    /// </summary>
    public string SectionKey { get; }

    /// <param name="interfaceType">The interface a device must implement.</param>
    /// <param name="featureKey">The feature's key.</param>
    /// <param name="factory">Creates the feature for a device.</param>
    /// <param name="predicate">Optional additional condition.</param>
    /// <param name="shadow">State and desired features: the shadow the feature writes. Give it with
    /// <paramref name="sectionKey"/>, or neither.</param>
    /// <param name="sectionKey">State and desired features: the feature's section of <paramref name="shadow"/>.</param>
    public IotFeatureFactoryEntry(
        Type interfaceType,
        string featureKey,
        Func<EssentialsDevice, IotFeature> factory,
        Func<EssentialsDevice, bool> predicate = null,
        IotShadow shadow = null,
        string sectionKey = null)
    {
        IotLimits.RequireName(featureKey, nameof(featureKey));
        InterfaceType = interfaceType ?? throw new ArgumentNullException(nameof(interfaceType));
        FeatureKey = featureKey;
        Factory = factory ?? throw new ArgumentNullException(nameof(factory));
        Predicate = predicate;

        if ((shadow == null) != (sectionKey == null))
            throw new ArgumentException($"IoT feature '{featureKey}': give both shadow and sectionKey, or neither");
        if (shadow != null)
        {
            if (!IotShadow.IsKnown(shadow))
                throw new ArgumentException($"shadow '{shadow.Name}' is not one of the framework's shadows", nameof(shadow));
            IotLimits.RequireName(sectionKey, nameof(sectionKey));
        }

        Shadow = shadow;
        SectionKey = sectionKey;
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
/// Adding a feature: write the feature class, add its entry here (a state or desired feature names its shadow and
/// section here too), and add its message to the Essentials IoT MQTT API spec (<c>docs/asyncapi/</c>) in the same PR.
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
                predicate: CommStatusFeature.Qualifies,
                shadow: CommStatusFeature.FeatureShadow,
                sectionKey: CommStatusFeature.Section
            ),

            // ── Program settings (desired) ───────────────────────────────────────────
            new IotFeatureFactoryEntry(
                typeof(IotPushDevice),
                DebugLevelFeature.FeatureName,
                d => new DebugLevelFeature(d),
                predicate: DebugLevelFeature.Qualifies,
                shadow: DebugLevelFeature.FeatureShadow,
                sectionKey: DebugLevelFeature.Section
            ),

            // ── Room events ──────────────────────────────────────────────────────────
            new IotFeatureFactoryEntry(
                typeof(IHasSessionFeedback),
                RatingFeature.FeatureName,
                d => new RatingFeature(d)
            ),
        };
}
