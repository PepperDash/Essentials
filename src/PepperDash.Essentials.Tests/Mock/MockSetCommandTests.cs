using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using FluentAssertions;
using PepperDash.Core;
using PepperDash.Core.Abstractions;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.Mock;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;
using Debug = PepperDash.Core.Debug;

namespace PepperDash.Essentials.Tests.Mock;

/// <summary>
/// #1620: setting a mocked device's feedback values by interface member, and clearing them when mock
/// mode ends. Uses real feedbacks, a real lease manager and devices in <see cref="DeviceManager"/>.
/// </summary>
// Serialized with the other tests that replace the global logger to read what it logs.
[Collection(GlobalRoutingStateCollection.Name)]
public sealed class MockSetCommandTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "pd-mockset-" + Guid.NewGuid().ToString("N"));
    private readonly MockLeaseManager _leases;
    private readonly MockSetCommand _command;
    private readonly TestDisplay _display;
    private readonly List<IKeyed> _added = new();

    public MockSetCommandTests()
    {
        _leases = new MockLeaseManager(Path.Combine(_folder, MockLeaseManager.FileName));
        _leases.LeaseEnded += MockMode.ClearMockedValues;
        _command = new MockSetCommand(_leases, DeviceManager.GetDeviceForKey);

        _display = Add(new TestDisplay("display-" + Guid.NewGuid().ToString("N")[..8]));
    }

    private T Add<T>(T device) where T : IKeyed
    {
        DeviceManager.Initialize(null!);
        DeviceManager.AddDevice(device);
        _added.Add(device);
        return device;
    }

    public void Dispose()
    {
        foreach (var device in _added)
            DeviceManager.RemoveDevice(device);
        _leases.Dispose();
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    // ---- finding members ----

    [Fact]
    public void Find_ListsEveryInterfaceFeedback_OnceEach()
    {
        var names = MockFeedbackMembers.Find(_display).Select(m => m.Name);

        // MuteFeedback is declared by IBasicVolumeWithFeedback and IHasMuteControlWithFeedback: listed once.
        names.Should().Equal("IsCoolingDownFeedback", "IsWarmingUpFeedback", "MuteFeedback", "PowerIsOnFeedback", "VolumeLevelFeedback");
    }

    [Theory]
    [InlineData("power")]
    [InlineData("POWER")]
    [InlineData("PowerIsOnFeedback")]
    [InlineData("PowerIsOn")]
    [InlineData("IHasPowerControlWithFeedback.PowerIsOnFeedback")]
    [InlineData("ihaspowercontrolwithfeedback.powerison")]
    public void Resolve_AcceptsNameAliasShortAndQualifiedForms(string name)
    {
        var member = MockFeedbackMembers.Resolve(_display, name, out _);

        member!.Name.Should().Be("PowerIsOnFeedback");
        member.Interface.Should().Be(typeof(IHasPowerControlWithFeedback));
        member.Feedback.Should().BeSameAs(_display.PowerIsOnFeedback);
    }

    [Fact]
    public void Resolve_AnUnknownName_ListsTheMembers()
    {
        MockFeedbackMembers.Resolve(_display, "poweron_typo", out var error).Should().BeNull();

        error.Should().Be("has no member 'poweron_typo'. Members: IsCoolingDownFeedback, IsWarmingUpFeedback, MuteFeedback, PowerIsOnFeedback, VolumeLevelFeedback");
    }

    [Fact]
    public void Resolve_AnUnknownName_OnABigDevice_PointsToTheListInstead()
    {
        // Found on an NVX: 65 member names made one unreadable line.
        var device = new BigDevice("nvx-1", MockFeedbackMembers.MaxMembersInError + 1);

        MockFeedbackMembers.Resolve(device, "nope", out var error).Should().BeNull();

        error.Should().Be($"has no member 'nope' among its {MockFeedbackMembers.MaxMembersInError + 1} (mockset nvx-1 lists them)");
    }

    [Fact]
    public void Find_ReachesExplicitInterfaceImplementations()
    {
        var device = new ExplicitPowerDevice("explicit-1");

        MockFeedbackMembers.Resolve(device, "power", out _)!.Feedback.Should().BeSameAs(device.Power);
    }

    [Fact]
    public void Resolve_TwoDifferentFeedbacksWithOneName_AsksForTheFullName()
    {
        var device = new TwoMutesDevice("two-mutes-1");

        MockFeedbackMembers.Resolve(device, "mute", out var error).Should().BeNull();
        error.Should().Contain("IBasicVolumeWithFeedback.MuteFeedback").And.Contain("IHasMuteControlWithFeedback.MuteFeedback");

        MockFeedbackMembers.Resolve(device, "IHasMuteControlWithFeedback.MuteFeedback", out _)!
            .Feedback.Should().BeSameAs(device.PrivacyMute);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("ON", true)]
    [InlineData("yes", true)]
    [InlineData("1", true)]
    [InlineData("false", false)]
    [InlineData("off", false)]
    [InlineData("no", false)]
    [InlineData("0", false)]
    public void TryParseValue_Bool(string text, bool expected)
    {
        MockFeedbackMembers.TryParseValue(MockValueKind.Bool, text, out var value).Should().BeTrue();
        value.Should().Be(expected);
    }

    [Theory]
    [InlineData(MockValueKind.Bool, "maybe")]
    [InlineData(MockValueKind.Bool, "2")]
    [InlineData(MockValueKind.Int, "loud")]
    [InlineData(MockValueKind.Int, "50%")]
    [InlineData(MockValueKind.Int, "1.5")]
    public void TryParseValue_RejectsValuesOfTheWrongKind(MockValueKind kind, string text)
    {
        MockFeedbackMembers.TryParseValue(kind, text, out _).Should().BeFalse();
    }

    // ---- mockset ----

    [Fact]
    public void MockSet_SetsTheTestValue_ThatConsumersSee()
    {
        _leases.Enable(_display.Key, null, MockSource.Console);
        var seen = new List<bool>();
        _display.PowerIsOnFeedback.OutputChange += (_, e) => seen.Add(e.BoolValue);

        var answer = _command.MockSet($"{_display.Key} power true");

        answer.Should().Be($"{_display.Key}: PowerIsOnFeedback = true (mocked)");
        _display.PowerIsOnFeedback.InTestMode.Should().BeTrue();
        _display.PowerIsOnFeedback.BoolValue.Should().BeTrue();
        seen.Should().Equal(true);
    }

    [Fact]
    public void MockSet_LogsTheLineThePlanGives()
    {
        var sink = new CaptureSink();
        Debug.UpdateLoggerConfiguration(new LoggerConfiguration().MinimumLevel.Verbose().Enrich.FromLogContext().WriteTo.Sink(sink));
        try
        {
            _leases.Enable(_display.Key, null, MockSource.Console);
            _command.MockSet($"{_display.Key} power true");
        }
        finally
        {
            // A logger with no sinks; Serilog refuses to build the default configuration twice.
            Debug.UpdateLoggerConfiguration(new LoggerConfiguration().MinimumLevel.Verbose());
        }

        // The text names the command, as #1620 asks. The Source property is where the change came from.
        var entry = sink.Events.Should().ContainSingle(e => e.RenderMessage(null).Contains($"{_display.Key}: mocking")).Subject;
        entry.RenderMessage(null).Should().Be($"[MOCK] {_display.Key}: mocking PowerIsOnFeedback = true (source: mockset)");
        entry.Level.Should().Be(LogEventLevel.Information);
        entry.Properties["Source"].Should().Be(new ScalarValue("console"));
        entry.Properties["Member"].Should().Be(new ScalarValue("PowerIsOnFeedback"));
        entry.Properties["Value"].Should().Be(new ScalarValue(true));
        entry.Properties["Mock"].Should().Be(new ScalarValue(true));
    }

    [Fact]
    public void MockMode_LogsWhereEachLeaseChangeCameFrom()
    {
        // The program's own lease manager, wired to the log as at startup. It can only be created once per process.
        MockMode.Initialize(_folder);
        var leases = MockMode.Leases;
        var sink = new CaptureSink();
        Debug.UpdateLoggerConfiguration(new LoggerConfiguration().MinimumLevel.Verbose().Enrich.FromLogContext().WriteTo.Sink(sink));
        try
        {
            leases.Enable(_display.Key, TimeSpan.FromHours(1), MockSource.WebApi);
            new MockSetCommand(leases, DeviceManager.GetDeviceForKey).MockSet($"{_display.Key} power true");
            leases.Extend(_display.Key, TimeSpan.FromHours(1), MockSource.Console);
            leases.Disable(_display.Key, MockSource.Console);
        }
        finally
        {
            Debug.UpdateLoggerConfiguration(new LoggerConfiguration().MinimumLevel.Verbose());
        }

        string? SourceOf(string text) => sink.Events
            .Where(e => e.RenderMessage(null).StartsWith($"[MOCK] {_display.Key}: {text}"))
            .Select(e => ((ScalarValue)e.Properties["Source"]).Value as string)
            .Should().ContainSingle(text).Subject;

        SourceOf("mock mode on").Should().Be("webapi");
        SourceOf("mock mode extended").Should().Be("console");
        SourceOf("mock mode off (turned off)").Should().Be("console");
        SourceOf("mocked values cleared").Should().Be("console");
    }

    [Fact]
    public void MockSet_TestValueWinsOverTheDevicesLiveValue()
    {
        _leases.Enable(_display.Key, null, MockSource.Console);
        _command.MockSet($"{_display.Key} power on");

        // The real device reports power off and fires an update.
        _display.PowerIsOn = false;
        _display.PowerIsOnFeedback.FireUpdate();

        _display.PowerIsOnFeedback.BoolValue.Should().BeTrue();
    }

    [Fact]
    public void MockSet_IntMember()
    {
        _leases.Enable(_display.Key, null, MockSource.Console);

        _command.MockSet($"{_display.Key} volume 32767").Should().EndWith("VolumeLevelFeedback = 32767 (mocked)");
        _display.VolumeLevelFeedback.IntValue.Should().Be(32767);
    }

    [Fact]
    public void MockSet_RefusesADeviceNotInMockMode()
    {
        _command.MockSet($"{_display.Key} power true").Should().Contain("isn't in mock mode").And.Contain("mockon");

        _display.PowerIsOnFeedback.InTestMode.Should().BeFalse();
    }

    [Fact]
    public void MockSet_RefusesAnUnknownDevice()
    {
        _command.MockSet("no-such-device power true").Should().Contain("No device with key 'no-such-device'");
    }

    [Theory]
    [InlineData("power maybe", "isn't a value for PowerIsOnFeedback")]
    [InlineData("volume loud", "isn't a value for VolumeLevelFeedback")]
    [InlineData("power", "needs a value")]
    [InlineData("brightness 5", "has no member 'brightness'")]
    public void MockSet_ExplainsBadInput(string rest, string expected)
    {
        _leases.Enable(_display.Key, null, MockSource.Console);

        _command.MockSet($"{_display.Key} {rest}").Should().Contain(expected);
        _display.PowerIsOnFeedback.InTestMode.Should().BeFalse();
    }

    [Fact]
    public void MockSet_WithOnlyADevice_ListsItsMembersAndValues()
    {
        _leases.Enable(_display.Key, null, MockSource.Console);
        _command.MockSet($"{_display.Key} mute true");

        var answer = _command.MockSet(_display.Key);

        answer.Should().Contain("PowerIsOnFeedback").And.Contain("IHasPowerControlWithFeedback")
            .And.Contain("true (mocked)")
            .And.Contain("power = PowerIsOnFeedback");
    }

    [Theory]
    [InlineData("")]
    [InlineData("?")]
    public void MockSet_Usage(string args)
    {
        _command.MockSet(args).Should().StartWith("Usage: mockset <deviceKey> [member] [value]");
    }

    [Fact]
    public void MockOnAgain_KeepsTheValuesAlreadySet()
    {
        _leases.Enable(_display.Key, null, MockSource.Console);
        _command.MockSet($"{_display.Key} power true");

        // mockon on a device already mocked replaces its lease; mock mode never turned off.
        _leases.Enable(_display.Key, TimeSpan.FromHours(1), MockSource.Console);

        _display.PowerIsOnFeedback.InTestMode.Should().BeTrue();
        _display.PowerIsOnFeedback.BoolValue.Should().BeTrue();
    }

    // ---- clearing when mock mode ends ----

    [Fact]
    public void MockOff_ClearsEveryTestValue_BackToLive()
    {
        _leases.Enable(_display.Key, null, MockSource.Console);
        _command.MockSet($"{_display.Key} power true");
        _command.MockSet($"{_display.Key} volume 100");

        _leases.Disable(_display.Key, MockSource.Console);

        _display.PowerIsOnFeedback.InTestMode.Should().BeFalse();
        _display.PowerIsOnFeedback.BoolValue.Should().BeFalse("the live value is off");
        _display.VolumeLevelFeedback.InTestMode.Should().BeFalse();
        _display.VolumeLevelFeedback.IntValue.Should().Be(_display.Volume);
    }

    [Fact]
    public void LeaseExpiry_ClearsTestValuesToo()
    {
        var now = new DateTime(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc);
        using var leases = new MockLeaseManager(Path.Combine(_folder, "expiry-" + MockLeaseManager.FileName), utcNow: () => now);
        leases.LeaseEnded += MockMode.ClearMockedValues;
        var command = new MockSetCommand(leases, DeviceManager.GetDeviceForKey);
        leases.Enable(_display.Key, TimeSpan.FromHours(1), MockSource.Console);
        command.MockSet($"{_display.Key} power true");

        now = now.AddHours(1);
        leases.CheckExpiry();

        _display.PowerIsOnFeedback.InTestMode.Should().BeFalse();
    }

    [Fact]
    public void ClearTestValues_AlsoCoversTheFeedbacksCollection_AndSurvivesAThrowingValue()
    {
        var device = Add(new CollectionDevice("collection-" + Guid.NewGuid().ToString("N")[..8]));
        device.Healthy.SetTestValue(true);
        device.Broken.SetTestValue(5);
        var errors = new List<string>();

        var cleared = MockFeedbackMembers.ClearTestValues(device, (name, _) => errors.Add(name));

        cleared.Should().BeEquivalentTo("Healthy", "Broken");
        errors.Should().Equal("Broken");
        device.Healthy.InTestMode.Should().BeFalse();
        device.Broken.InTestMode.Should().BeFalse("test mode is off even though the live value couldn't be read");
    }

    // ---- plugin-style devices: class members and the Feedbacks collection ----

    [Fact]
    public void Find_AlsoListsClassPropertiesFieldsAndKeyedFeedbacks_WithWhereEachCameFrom()
    {
        var device = new PluginStyleProjector("projector-1");

        var members = MockFeedbackMembers.Find(device).ToDictionary(m => m.Name);

        members.Keys.Should().BeEquivalentTo(
            "PowerIsOnFeedback", "LampHoursFeedback", "VideoMuteIsOn", "SerialNumber", "output-1-sync", "output-2-sync");

        members["PowerIsOnFeedback"].Source.Should().Be(MockMemberSource.Interface, "an interface wins over the class property for the same feedback");
        members["LampHoursFeedback"].Source.Should().Be(MockMemberSource.Class);
        members["LampHoursFeedback"].Origin.Should().Be(nameof(PluginStyleProjector));
        members["SerialNumber"].Source.Should().Be(MockMemberSource.Class, "public fields count too");
        members["SerialNumber"].Kind.Should().Be(MockValueKind.String);
        members["output-1-sync"].Source.Should().Be(MockMemberSource.FeedbacksCollection);
        members["output-1-sync"].QualifiedName.Should().Be("Feedbacks.output-1-sync");
    }

    [Fact]
    public void Find_SkipsFeedbacksCollectionEntriesWithNoKey_AndGettersThatThrow()
    {
        var device = new PluginStyleProjector("projector-2");

        MockFeedbackMembers.Find(device).Select(m => m.Feedback).Should().NotContain(device.Unkeyed);
        MockFeedbackMembers.Find(device).Select(m => m.Name).Should().NotContain("Broken");
    }

    [Theory]
    [InlineData("LampHours")]
    [InlineData("lamphoursfeedback")]
    [InlineData("PluginStyleProjector.LampHoursFeedback")]
    public void Resolve_FindsAClassProperty(string name)
    {
        var device = new PluginStyleProjector("projector-3");

        MockFeedbackMembers.Resolve(device, name, out _)!.Feedback.Should().BeSameAs(device.LampHoursFeedback);
    }

    [Fact]
    public void Resolve_AcceptsTheDevfbKey_WhenItDiffersFromThePropertyName()
    {
        var device = new PluginStyleProjector("projector-4");

        // devfb shows the power feedback by its key, "PowerOnFeedback".
        MockFeedbackMembers.Resolve(device, "PowerOnFeedback", out _)!.Name.Should().Be("PowerIsOnFeedback");
    }

    [Fact]
    public void MockSet_SetsAndClearsAPerChannelFeedback_KeptInADictionary()
    {
        var device = Add(new PluginStyleProjector("projector-" + Guid.NewGuid().ToString("N")[..8]));
        _leases.Enable(device.Key, null, MockSource.Console);

        _command.MockSet($"{device.Key} output-2-sync true").Should().EndWith("output-2-sync = true (mocked)");
        _command.MockSet($"{device.Key} LampHours 1200").Should().EndWith("LampHoursFeedback = 1200 (mocked)");
        device.OutputSync[2].BoolValue.Should().BeTrue();
        device.OutputSync[1].BoolValue.Should().BeFalse();

        _leases.Disable(device.Key, MockSource.Console);

        device.OutputSync[2].InTestMode.Should().BeFalse();
        device.LampHoursFeedback.InTestMode.Should().BeFalse();
        device.LampHoursFeedback.IntValue.Should().Be(350);
    }

    [Fact]
    public void MockSet_List_ShowsWhereEachMemberCameFrom()
    {
        var device = Add(new PluginStyleProjector("projector-" + Guid.NewGuid().ToString("N")[..8]));
        _leases.Enable(device.Key, null, MockSource.Console);

        var answer = _command.MockSet(device.Key);

        answer.Should().Contain("IHasPowerControlWithFeedback")
            .And.Contain(nameof(PluginStyleProjector))
            .And.Contain("Feedbacks");
    }

    // ---- public dictionaries of feedbacks that never reach Feedbacks (found on the VISCA camera plugin) ----

    [Fact]
    public void Find_ListsPublicDictionaryEntries_ThatNoOtherPlaceReaches()
    {
        var camera = new PresetCamera("visca-1");

        var members = MockFeedbackMembers.Find(camera).ToDictionary(m => m.Name);

        members.Keys.Should().Contain(new[] { "PresetNamesFeedbacks[1]", "PresetNamesFeedbacks[2]", "TallyFeedbacks[front]", "ReadOnlyLevels[3]" });
        members["PresetNamesFeedbacks[2]"].Feedback.Should().BeSameAs(camera.PresetNamesFeedbacks[2]);
        members["PresetNamesFeedbacks[2]"].Source.Should().Be(MockMemberSource.Class);
        members["PresetNamesFeedbacks[2]"].Origin.Should().Be(nameof(PresetCamera));
        members["TallyFeedbacks[front]"].Kind.Should().Be(MockValueKind.Bool, "public fields holding dictionaries count too");
        members["ReadOnlyLevels[3]"].Kind.Should().Be(MockValueKind.Int);
    }

    [Fact]
    public void Find_DictionaryEntriesAlreadyInFeedbacks_KeepTheirKeyName()
    {
        // PluginStyleProjector adds its OutputSync entries to Feedbacks, as the Tesira router does.
        var device = new PluginStyleProjector("projector-5");

        var names = MockFeedbackMembers.Find(device).Select(m => m.Name).ToList();

        names.Should().Contain("output-1-sync").And.NotContain(n => n.StartsWith("OutputSync["));
    }

    [Fact]
    public void Find_SkipsADictionaryThatIsNull()
    {
        var camera = new PresetCamera("visca-2") { PresetNamesFeedbacks = null! };

        MockFeedbackMembers.Find(camera).Select(m => m.Name).Should().NotContain(n => n.StartsWith("PresetNamesFeedbacks"));
    }

    [Fact]
    public void MockSet_SetsAndClearsADictionaryEntry()
    {
        var camera = Add(new PresetCamera("visca-" + Guid.NewGuid().ToString("N")[..8]));
        _leases.Enable(camera.Key, null, MockSource.Console);

        _command.MockSet($"{camera.Key} PresetNamesFeedbacks[2] Lectern wide").Should().EndWith("PresetNamesFeedbacks[2] = \"Lectern wide\" (mocked)");
        camera.PresetNamesFeedbacks[2].StringValue.Should().Be("Lectern wide");
        camera.PresetNamesFeedbacks[1].StringValue.Should().Be("Preset 1");

        _leases.Disable(camera.Key, MockSource.Console);

        camera.PresetNamesFeedbacks[2].InTestMode.Should().BeFalse();
        camera.PresetNamesFeedbacks[2].StringValue.Should().Be("Preset 2");
    }

    // ---- registration ----

    [Fact]
    public void Register_AddsMockSet_AtTheMockAccessLevel_WithShortHelp()
    {
        var console = new RecordingConsole();

        _command.Register(console);

        console.Added.Should().ContainSingle();
        var (name, help, level) = console.Added[0];
        name.Should().Be("mockset");
        level.Should().Be(MockConsoleCommands.AccessLevel);
        System.Text.Encoding.UTF8.GetByteCount(help).Should().BeLessThanOrEqualTo(79);
    }

    // ---- fakes ----

    private sealed class TestDisplay : IKeyName, IHasPowerControlWithFeedback, IBasicVolumeWithFeedback, IHasMuteControlWithFeedback, IWarmingCooling
    {
        public TestDisplay(string key)
        {
            Key = key;
            PowerIsOnFeedback = new BoolFeedback(() => PowerIsOn);
            VolumeLevelFeedback = new IntFeedback(() => Volume);
            MuteFeedback = new BoolFeedback(() => false);
            IsWarmingUpFeedback = new BoolFeedback(() => false);
            IsCoolingDownFeedback = new BoolFeedback(() => false);
            PowerIsOnFeedback.FireUpdate();
            VolumeLevelFeedback.FireUpdate();
        }

        public string Key { get; }
        public string Name => "Test display";
        public bool PowerIsOn { get; set; }
        public int Volume { get; set; } = 20000;

        public BoolFeedback PowerIsOnFeedback { get; }
        public IntFeedback VolumeLevelFeedback { get; }
        public BoolFeedback MuteFeedback { get; }
        public BoolFeedback IsWarmingUpFeedback { get; }
        public BoolFeedback IsCoolingDownFeedback { get; }

        public void PowerOn() { }
        public void PowerOff() { }
        public void PowerToggle() { }
        public void VolumeUp(bool pressRelease) { }
        public void VolumeDown(bool pressRelease) { }
        public void MuteToggle() { }
        public void MuteOn() { }
        public void MuteOff() { }
        public void SetVolume(ushort level) { }
    }

    private sealed class ExplicitPowerDevice : IKeyed, IHasPowerControlWithFeedback
    {
        public ExplicitPowerDevice(string key) => Key = key;
        public string Key { get; }
        public BoolFeedback Power { get; } = new(() => false);
        BoolFeedback IHasPowerControlWithFeedback.PowerIsOnFeedback => Power;
        public void PowerOn() { }
        public void PowerOff() { }
        public void PowerToggle() { }
    }

    private sealed class TwoMutesDevice : IKeyName, IBasicVolumeWithFeedback, IHasMuteControlWithFeedback
    {
        public TwoMutesDevice(string key) => Key = key;
        public string Key { get; }
        public string Name => "Two mutes";
        public BoolFeedback ProgramMute { get; } = new(() => false);
        public BoolFeedback PrivacyMute { get; } = new(() => false);
        public IntFeedback VolumeLevelFeedback { get; } = new(() => 0);
        BoolFeedback IBasicVolumeWithFeedback.MuteFeedback => ProgramMute;
        BoolFeedback IHasMuteControlWithFeedback.MuteFeedback => PrivacyMute;
        public void VolumeUp(bool pressRelease) { }
        public void VolumeDown(bool pressRelease) { }
        public void MuteToggle() { }
        public void MuteOn() { }
        public void MuteOff() { }
        public void SetVolume(ushort level) { }
    }

    private sealed class CollectionDevice : IHasFeedback
    {
        public CollectionDevice(string key)
        {
            Key = key;
            Feedbacks.Add(Healthy);
            Feedbacks.Add(Broken);
        }

        public string Key { get; }
        public BoolFeedback Healthy { get; } = new("healthy", () => false);
        public IntFeedback Broken { get; } = new("broken", () => throw new InvalidOperationException("device gone"));
        public FeedbackCollection<Feedback> Feedbacks { get; } = new();
    }

    /// <summary>Shaped like our EPIs: an interface feedback, class-only feedbacks, a public field and per-output feedbacks in a dictionary.</summary>
    private sealed class PluginStyleProjector : IHasPowerControlWithFeedback, IHasFeedback
    {
        public PluginStyleProjector(string key)
        {
            Key = key;
            PowerIsOnFeedback = new BoolFeedback("PowerOnFeedback", () => false);
            LampHoursFeedback = new IntFeedback("LampHours", () => 350);
            VideoMuteIsOn = new BoolFeedback(() => false);
            for (var output = 1; output <= 2; output++)
            {
                OutputSync[output] = new BoolFeedback($"output-{output}-sync", () => false);
                Feedbacks.Add(OutputSync[output]);
            }

            Feedbacks.Add(PowerIsOnFeedback);
            Feedbacks.Add(LampHoursFeedback);
            Feedbacks.Add(Unkeyed);
            foreach (var feedback in Feedbacks)
                feedback.FireUpdate();
        }

        public string Key { get; }
        public BoolFeedback PowerIsOnFeedback { get; }
        public IntFeedback LampHoursFeedback { get; }
        public BoolFeedback VideoMuteIsOn { get; }
        public StringFeedback SerialNumber = new(() => "SN-1");
        // Not public, so only the Feedbacks collection reaches it, and with no key it has no name.
        internal BoolFeedback Unkeyed { get; } = new(() => false);
        public BoolFeedback Broken => throw new InvalidOperationException("not connected");
        public Dictionary<int, BoolFeedback> OutputSync { get; } = new();
        public FeedbackCollection<Feedback> Feedbacks { get; } = new();
        public void PowerOn() { }
        public void PowerOff() { }
        public void PowerToggle() { }
    }

    /// <summary>Shaped like the VISCA camera plugin: per-preset feedbacks in a public dictionary that never reaches Feedbacks.</summary>
    private sealed class PresetCamera : IKeyed
    {
        public PresetCamera(string key)
        {
            Key = key;
            foreach (var id in new uint[] { 1, 2 })
            {
                var name = $"Preset {id}";
                PresetNamesFeedbacks[id] = new StringFeedback("preset" + id, () => name);
                PresetNamesFeedbacks[id].FireUpdate();
            }
        }

        public string Key { get; }
        public Dictionary<uint, StringFeedback> PresetNamesFeedbacks { get; set; } = new();
        public Dictionary<string, BoolFeedback> TallyFeedbacks = new() { ["front"] = new BoolFeedback(() => false) };
        public IReadOnlyDictionary<int, IntFeedback> ReadOnlyLevels { get; } = new Dictionary<int, IntFeedback> { [3] = new IntFeedback(() => 0) };
    }

    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private sealed class BigDevice : IKeyed
    {
        public BigDevice(string key, int count)
        {
            Key = key;
            for (var i = 0; i < count; i++)
                Levels[i] = new IntFeedback(() => 0);
        }

        public string Key { get; }
        public Dictionary<int, IntFeedback> Levels { get; } = new();
    }

    private sealed class RecordingConsole : ICrestronConsole
    {
        public List<(string Name, string Help, ConsoleAccessLevel Level)> Added { get; } = new();
        public void PrintLine(string message) { }
        public void Print(string message) { }
        public void ConsoleCommandResponse(string message) { }
        public void AddNewConsoleCommand(Action<string> callback, string command, string helpText, ConsoleAccessLevel accessLevel) =>
            Added.Add((command, helpText, accessLevel));
    }
}
