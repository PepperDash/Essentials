using System;
using System.Collections.Generic;
using PepperDash.Core;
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
    /// The feature's name. The processor switches the feature on by naming this key in the <c>iotnative</c> device's
    /// <c>features</c>.
    /// </summary>
    public string FeatureKey { get; }

    /// <summary>
    /// True (the default): a device-level feature, created only for the device keys the <c>iotnative</c> config's
    /// <c>features.{key}.devices</c> lists; none listed reports nothing. False: a processor-level feature, on when its
    /// key is in <c>features</c>, for every device that qualifies (normally just the <c>iotnative</c> device).
    /// </summary>
    public bool DeviceScoped { get; }

    /// <summary>
    /// Optional additional condition. When <c>null</c> the entry matches any device
    /// whose runtime type satisfies <see cref="InterfaceType"/>.
    /// </summary>
    public Func<EssentialsDevice, bool> Predicate { get; }

    /// <summary>
    /// Factory that creates the feature for a device, given the <c>iotnative</c> device's config (never null). Returning
    /// null means the device is not reported by this feature.
    /// </summary>
    public Func<EssentialsDevice, IotNativeConfig, IotFeature> Factory { get; }

    /// <summary>
    /// Optional check run once, after every device has had its features added (<see cref="IotFeatureController.AllDevicesAdded"/>),
    /// in place of the framework's own check of the listed devices: for a feature with rules of its own about its list
    /// (comm-status's slots).
    /// </summary>
    public Action<IotFeatureReview> AfterAllDevices { get; }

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
    /// <param name="deviceScoped">False for a processor-level feature; see <see cref="DeviceScoped"/>.</param>
    public IotFeatureFactoryEntry(
        Type interfaceType,
        string featureKey,
        Func<EssentialsDevice, IotFeature> factory,
        Func<EssentialsDevice, bool> predicate = null,
        IotShadow shadow = null,
        string sectionKey = null,
        bool deviceScoped = true)
        : this(interfaceType, featureKey, Wrap(factory), predicate, shadow, sectionKey, deviceScoped: deviceScoped)
    {
    }

    /// <param name="interfaceType">The interface a device must implement.</param>
    /// <param name="featureKey">The feature's key.</param>
    /// <param name="factory">Creates the feature for a device from the <c>iotnative</c> config; null to leave it out.</param>
    /// <param name="predicate">Optional additional condition.</param>
    /// <param name="shadow">State and desired features: the shadow the feature writes. Give it with
    /// <paramref name="sectionKey"/>, or neither.</param>
    /// <param name="sectionKey">State and desired features: the feature's section of <paramref name="shadow"/>.</param>
    /// <param name="afterAllDevices">Optional check run once after every device has had its features added.</param>
    /// <param name="deviceScoped">False for a processor-level feature; see <see cref="DeviceScoped"/>.</param>
    public IotFeatureFactoryEntry(
        Type interfaceType,
        string featureKey,
        Func<EssentialsDevice, IotNativeConfig, IotFeature> factory,
        Func<EssentialsDevice, bool> predicate = null,
        IotShadow shadow = null,
        string sectionKey = null,
        Action<IotFeatureReview> afterAllDevices = null,
        bool deviceScoped = true)
    {
        IotLimits.RequireName(featureKey, nameof(featureKey));
        InterfaceType = interfaceType ?? throw new ArgumentNullException(nameof(interfaceType));
        FeatureKey = featureKey;
        Factory = factory ?? throw new ArgumentNullException(nameof(factory));
        Predicate = predicate;
        AfterAllDevices = afterAllDevices;
        DeviceScoped = deviceScoped;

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

    private static Func<EssentialsDevice, IotNativeConfig, IotFeature> Wrap(Func<EssentialsDevice, IotFeature> factory)
    {
        if (factory == null) throw new ArgumentNullException(nameof(factory));
        return (device, config) => factory(device);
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
/// section here too; a processor-level feature sets <c>deviceScoped: false</c>), and add its messages to the Essentials
/// IoT MQTT API spec (<c>docs/mqtt-api/</c> in this project) in the same PR. The project's README walks through each kind.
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
                (d, config) => CommStatusFeature.Create(d, config, IotDeviceConfig.FindLoaded(d.Key)?.Type),
                predicate: CommStatusFeature.Qualifies,
                shadow: CommStatusFeature.FeatureShadow,
                sectionKey: CommStatusFeature.Section,
                afterAllDevices: CommStatusFeature.Review
            ),

            // ── Program settings (desired) ───────────────────────────────────────────
            new IotFeatureFactoryEntry(
                typeof(IotNativeDevice),
                DebugLevelFeature.FeatureName,
                d => new DebugLevelFeature(d),
                predicate: DebugLevelFeature.Qualifies,
                shadow: DebugLevelFeature.FeatureShadow,
                sectionKey: DebugLevelFeature.Section,
                deviceScoped: false
            ),

            // ── Processor identity ───────────────────────────────────────────────────
            new IotFeatureFactoryEntry(
                typeof(IotNativeDevice),
                IdentityFeature.FeatureName,
                d => new IdentityFeature(d),
                predicate: IdentityFeature.Qualifies,
                shadow: IdentityFeature.FeatureShadow,
                sectionKey: IdentityFeature.Section,
                deviceScoped: false
            ),

            // ── Room events ──────────────────────────────────────────────────────────
            new IotFeatureFactoryEntry(
                typeof(IHasSessionFeedback),
                RatingFeature.FeatureName,
                d => new RatingFeature(d)
            ),

            // ── Room help (event out, command in) ────────────────────────────────────
            new IotFeatureFactoryEntry(
                typeof(IHasHelpRequests),
                HelpFeature.FeatureName,
                d => new HelpFeature(d),
                predicate: HelpFeature.Qualifies
            ),
        };
}

/// <summary>
/// What a registry entry's <see cref="IotFeatureFactoryEntry.AfterAllDevices"/> check gets: the <c>iotnative</c> config,
/// where to log, and why a device the config names was not reported by the feature.
/// </summary>
internal sealed class IotFeatureReview
{
    private readonly Func<string, string> _whyNotReported;

    /// <summary>
    /// The <c>iotnative</c> device's config. Never null.
    /// </summary>
    public IotNativeConfig Config { get; }

    /// <summary>
    /// Log as this (the iotnative device's feature controller).
    /// </summary>
    public IKeyed Log { get; }

    public IotFeatureReview(IotNativeConfig config, IKeyed log, Func<string, string> whyNotReported)
    {
        Config = config ?? throw new ArgumentNullException(nameof(config));
        Log = log ?? throw new ArgumentNullException(nameof(log));
        _whyNotReported = whyNotReported ?? throw new ArgumentNullException(nameof(whyNotReported));
    }

    /// <summary>
    /// Null when the feature reports the device with this key (case ignored); otherwise why not, as a phrase for a log
    /// line.
    /// </summary>
    public string WhyNotReported(string deviceKey) => _whyNotReported(deviceKey);
}
