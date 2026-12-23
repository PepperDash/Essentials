using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using PepperDash.Core;
using PepperDash.Core.Logging;
using PepperDash.Essentials.Core;
using Serilog.Events;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// The program's entry: the whole <c>debug</c> section of the <c>native-device</c> shadow, the same shape in
/// <c>desired</c> and <c>reported</c> (spec 0.4.0, <c>debug-level.json</c>).
/// </summary>
internal sealed class DebugLevelEntry
{
    /// <summary>
    /// The console debug level: one of the Essentials debug levels by name, exactly as
    /// <see cref="DebugLevelFeature.Levels"/> lists them.
    /// </summary>
    [JsonProperty("level")]
    public string Level { get; set; }
}

/// <summary>
/// Desired feature <c>debug-level</c>, the worked example of a desired feature: Portal sets the program's console debug
/// level (the level <c>appdebug</c> sets) by writing <c>desired.debug.level</c> in the <c>native-device</c> shadow;
/// the processor applies it and reports the level it now has at <c>reported.debug.level</c>.
/// </summary>
/// <remarks>
/// <para>
/// The debug level belongs to the program, and the <c>iotnative</c> device is the program's one IoT device, so the
/// feature is created only for that device. Its entry is the whole <c>debug</c> section (<see cref="EntryKey"/> is
/// null): one fixed path on every processor, which Portal can define as one property.
/// </para>
/// <para>
/// Only the six Essentials debug levels are accepted, by name and exactly as written (<see cref="Levels"/>; the same
/// levels <c>appdebug</c> takes, PepperDash.Core <c>Debug</c>). A name in another case is refused: the value Portal
/// wrote must equal the one reported, or the shadow's delta would never clear. Applied with
/// <see cref="Debug.SetDebugLevel(LogEventLevel, int)"/>, exactly as <c>appdebug</c> does: the level is stored and kept
/// after a restart, and a level more verbose than Information goes back to Information after the console timeout.
/// </para>
/// <para>
/// Self-contained: removing this file and its registry entry removes the feature.
/// </para>
/// </remarks>
internal sealed class DebugLevelFeature : IotDesiredFeature<DebugLevelEntry>
{
    public const string FeatureName = "debug-level";

    public const string Section = "debug";

    /// <summary>
    /// The shadow the feature writes.
    /// </summary>
    public static readonly IotShadow FeatureShadow = IotShadow.NativeDevice;

    /// <summary>
    /// The level names accepted, most verbose first: the Essentials debug levels.
    /// </summary>
    public static readonly IReadOnlyList<string> Levels = Enum.GetNames(typeof(LogEventLevel));

    private readonly Func<LogEventLevel> _readLevel;
    private readonly Action<LogEventLevel> _setLevel;

    /// <param name="device">The iotnative device.</param>
    /// <param name="readLevel">Reads the console level. Defaults to <see cref="Debug.ConsoleMinimumLogLevel"/>.</param>
    /// <param name="setLevel">Sets it. Defaults to <see cref="Debug.SetDebugLevel(LogEventLevel, int)"/>.</param>
    public DebugLevelFeature(EssentialsDevice device, Func<LogEventLevel> readLevel = null, Action<LogEventLevel> setLevel = null)
        : base(FeatureName, FeatureShadow, Section, device)
    {
        _readLevel = readLevel ?? (() => Debug.ConsoleMinimumLogLevel);
        _setLevel = setLevel ?? (level => Debug.SetDebugLevel(level));
    }

    /// <summary>
    /// Null: the entry is the whole <c>debug</c> section, so the level is always at <c>debug.level</c>.
    /// </summary>
    public override string EntryKey => null;

    /// <summary>
    /// Only the iotnative device: the debug level is the program's.
    /// </summary>
    public static bool Qualifies(EssentialsDevice device) => device is IotNativeDevice;

    protected override void Start()
    {
    }

    protected override DebugLevelEntry GetCurrentState() => new DebugLevelEntry { Level = _readLevel().ToString() };

    protected override IEnumerable<string> Validate(DebugLevelEntry entry)
    {
        if (entry.Level != null && !Levels.Contains(entry.Level, StringComparer.Ordinal))
            yield return $"level '{entry.Level}' is not one of {string.Join(", ", Levels)}";
    }

    protected override void Apply(DebugLevelEntry desired)
    {
        // A delta without level changes nothing here.
        if (desired.Level == null) return;

        var level = (LogEventLevel)Enum.Parse(typeof(LogEventLevel), desired.Level);
        var before = _readLevel();
        if (level == before)
        {
            this.LogInformation("IoT debug-level: console debug level is already {level}; nothing to change", level);
            return;
        }

        // Logged before the change, at the old level: after it, a new level of Warning or higher would hide the line
        // on the console. The file log keeps it either way.
        this.LogInformation("IoT debug-level: the cloud changes the console debug level from {before} to {level}", before, level);
        _setLevel(level);
    }
}
