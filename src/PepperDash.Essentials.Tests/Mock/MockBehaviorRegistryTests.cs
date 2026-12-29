using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using PepperDash.Core;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;
using PepperDash.Essentials.Core.Mock;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;
using Debug = PepperDash.Core.Debug;

namespace PepperDash.Essentials.Tests.Mock;

/// <summary>
/// #1624: finding mock behaviors by reflection, and starting, stopping and commanding them with a
/// device's lease. Uses small fake behaviors, a real lease manager and real feedbacks.
/// </summary>
// Serialized with the other tests that replace the global logger or use DeviceManager.
[Collection(GlobalRoutingStateCollection.Name)]
public sealed class MockBehaviorRegistryTests : IDisposable
{
    private static readonly TimeSpan WarmTime = TimeSpan.FromSeconds(10);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "pd-mockbehavior-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, IKeyed> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly ManualTimeProvider _time = new();
    private readonly MockLeaseManager _leases;

    public MockBehaviorRegistryTests() => _leases = new MockLeaseManager(LeaseFile);

    private string LeaseFile => Path.Combine(_folder, MockLeaseManager.FileName);

    public void Dispose()
    {
        _leases.Dispose();
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    private T Add<T>(T device) where T : IKeyed
    {
        _devices[device.Key] = device;
        return device;
    }

    private MockBehaviorRegistry Registry(params Type[] behaviors) =>
        new(behaviors, _leases, key => _devices.GetValueOrDefault(key), _time);

    /// <summary>A registry past startup, with the device mocked and its behaviors running.</summary>
    private MockBehaviorRegistry Running(IKeyed device, params Type[] behaviors)
    {
        var registry = Registry(behaviors);
        registry.DevicesReady();
        Mock(device);
        registry.Start(device.Key);
        return registry;
    }

    /// <summary>Mocks another device in the same registry.</summary>
    private void AlsoRun(MockBehaviorRegistry registry, IKeyed device)
    {
        Mock(device);
        registry.Start(device.Key);
    }

    private void Mock(IKeyed device) => _leases.Enable(device.Key, null, MockSource.Console);

    private static List<LogEvent> Capture(Action action)
    {
        var sink = new CaptureSink();
        Debug.UpdateLoggerConfiguration(new LoggerConfiguration().MinimumLevel.Verbose().Enrich.FromLogContext().WriteTo.Sink(sink));
        try
        {
            action();
        }
        finally
        {
            Debug.UpdateLoggerConfiguration(new LoggerConfiguration().MinimumLevel.Verbose());
        }
        return sink.Events.ToList();
    }

    private static void ShouldWarn(IEnumerable<LogEvent> events, params string[] parts)
    {
        var entry = events.Should().ContainSingle(e => e.Level == LogEventLevel.Warning && parts.All(p => e.RenderMessage(null).Contains(p))).Subject;
        entry.Properties["Source"].Should().Be(new ScalarValue(MockSource.Behavior));
        entry.Properties["Mock"].Should().Be(new ScalarValue(true));
    }

    // ---- discovery ----

    [Fact]
    public void Discovery_FindsBehaviorsInTheAssembly_KeyedByInterface()
    {
        var registry = new MockBehaviorRegistry(new[] { typeof(PowerFake).Assembly }, _leases, _ => null);

        registry.Interfaces.Should().Contain(new[] { typeof(IHasPowerControlWithFeedback), typeof(IWarmingCooling), typeof(IHasInputs<>) })
            .And.OnlyHaveUniqueItems();
    }

    [Fact]
    public void Discovery_KeepsTheTypesThatLoaded_WhenOthersInTheAssemblyDidNot()
    {
        MockBehaviorRegistry registry = null!;

        var log = Capture(() => registry = new MockBehaviorRegistry(
            new Assembly[] { new FakeAssembly(() => throw new ReflectionTypeLoadException(new[] { typeof(PowerFake), null }, new Exception?[] { new FileNotFoundException("missing.dll") })) },
            _leases, _ => null));

        registry.Interfaces.Should().Equal(typeof(IHasPowerControlWithFeedback));
        ShouldWarn(log, "missing.dll");
    }

    [Fact]
    public void Discovery_AnAssemblyThatCannotBeRead_DoesNotStopTheNext()
    {
        MockBehaviorRegistry registry = null!;

        var log = Capture(() => registry = new MockBehaviorRegistry(
            new Assembly[] { new FakeAssembly(() => throw new BadImageFormatException("unreadable")), new FakeAssembly(() => new[] { typeof(PowerFake) }) },
            _leases, _ => null));

        registry.Interfaces.Should().Equal(typeof(IHasPowerControlWithFeedback));
        ShouldWarn(log, "unreadable");
    }

    [Theory]
    [InlineData(typeof(NoParameterlessConstructor))]
    [InlineData(typeof(ForAClass))]
    [InlineData(typeof(UnmatchedTypeParameter<>))]
    public void Discovery_SkipsAndLogsABehaviorThatCannotBeUsed(Type unusable)
    {
        MockBehaviorRegistry registry = null!;

        var log = Capture(() => registry = Registry(unusable, typeof(PowerFake)));

        registry.Interfaces.Should().Equal(typeof(IHasPowerControlWithFeedback));
        ShouldWarn(log, unusable.Name);
    }

    [Fact]
    public void Discovery_TwoBehaviorsForOneInterface_UsesTheFirstByName_AndLogsTheOther()
    {
        var device = Add(new Display("display-1"));

        var log = Capture(() => Running(device, typeof(PowerFakeDuplicate), typeof(PowerFake)));

        device.Journal.Should().Equal("start power");
        ShouldWarn(log, nameof(PowerFakeDuplicate), nameof(PowerFake), nameof(IHasPowerControlWithFeedback));
    }

    // ---- matching ----

    [Fact]
    public void Start_GivesADeviceTheBehaviorForEveryInterfaceItImplements_AndNoOthers()
    {
        var display = Add(new Display("display-1"));
        var powerOnly = Add(new PowerOnlyDevice("outlet-1"));
        var types = new[] { typeof(PowerFake), typeof(WarmingFake), typeof(InputsFake<>) };

        AlsoRun(Running(display, types), powerOnly);

        display.Journal.Should().BeEquivalentTo("start power", "start warming", "start inputs of String");
        powerOnly.Journal.Should().Equal("start power");
    }

    [Fact]
    public void Start_OneOpenGenericBehavior_CoversEveryT()
    {
        var byString = Add(new InputDevice<string>("switcher-1"));
        var byNumber = Add(new InputDevice<uint>("switcher-2"));

        AlsoRun(Running(byString, typeof(InputsFake<>)), byNumber);

        byString.Journal.Should().Equal("start inputs of String");
        byNumber.Journal.Should().Equal("start inputs of UInt32");
    }

    [Fact]
    public void Start_ADeviceWithTheInterfaceForTwoTypes_GetsABehaviorForEach()
    {
        var device = Add(new TwoInputListsDevice("switcher-3"));

        Running(device, typeof(InputsFake<>));

        device.Journal.Should().BeEquivalentTo("start inputs of String", "start inputs of Int32");
    }

    [Fact]
    public void Start_ABehaviorForOneT_WinsOverTheOpenGenericOne()
    {
        var byString = Add(new InputDevice<string>("switcher-1"));
        var byNumber = Add(new InputDevice<uint>("switcher-2"));
        var types = new[] { typeof(InputsFake<>), typeof(StringInputsFake) };

        AlsoRun(Running(byString, types), byNumber);

        byString.Journal.Should().Equal("start string inputs");
        byNumber.Journal.Should().Equal("start inputs of UInt32");
    }

    [Fact]
    public void Start_ATypeTheGenericBehaviorDoesNotAllow_IsLogged_AndTheOthersStart()
    {
        var device = Add(new Display("display-1"));

        var log = Capture(() => Running(device, typeof(StructInputsFake<>), typeof(PowerFake)));

        device.Journal.Should().Equal("start power");
        ShouldWarn(log, device.Key, "StructInputsFake");
    }

    // ---- working together ----

    [Fact]
    public void Behaviors_WorkTogether_PowerRunsTheWarmingTimer()
    {
        var display = Add(new Display("display-1"));
        var registry = Running(display, typeof(PowerFake), typeof(WarmingFake));

        registry.SendCommand(display.Key, "PowerOn", MockSource.MobileControl).Should().Be(MockCommandResult.Handled);

        display.PowerIsOnFeedback.BoolValue.Should().BeTrue();
        display.IsWarmingUpFeedback.BoolValue.Should().BeTrue();

        _time.Advance(WarmTime);

        display.IsWarmingUpFeedback.BoolValue.Should().BeFalse();
        display.IsWarmingUpFeedback.InTestMode.Should().BeTrue("the device is still mocked");
    }

    [Fact]
    public void Find_ReturnsNull_WhenTheDeviceDoesNotHaveTheOtherInterface()
    {
        var device = Add(new PowerOnlyDevice("outlet-1"));
        var registry = Running(device, typeof(PowerFake), typeof(WarmingFake));

        registry.SendCommand(device.Key, "PowerOn", MockSource.DevJson).Should().Be(MockCommandResult.Handled);

        device.PowerIsOnFeedback.BoolValue.Should().BeTrue();
    }

    [Fact]
    public void Find_WorksDuringStart_WhicheverStartsFirst()
    {
        var device = Add(new Display("display-1"));

        Running(device, typeof(AFindsZFake), typeof(ZFindsAFake));

        device.Journal.Should().BeEquivalentTo("A found Z", "Z found A");
    }

    [Fact]
    public void Behaviors_OnTwoDevices_DoNotShareState()
    {
        var one = Add(new Display("display-1"));
        var two = Add(new Display("display-2"));
        var registry = Running(one, typeof(PowerFake), typeof(WarmingFake));
        AlsoRun(registry, two);

        registry.SendCommand(one.Key, "PowerOn", MockSource.Bridge);

        two.PowerIsOnFeedback.BoolValue.Should().BeFalse();
        two.IsWarmingUpFeedback.BoolValue.Should().BeFalse();
    }

    // ---- timers ----

    [Fact]
    public void Schedule_ACancelledTimer_DoesNotRun()
    {
        var device = Add(new Display("display-1"));
        var registry = Running(device, typeof(TimerFake));

        registry.SendCommand(device.Key, "Schedule", MockSource.Console);
        registry.SendCommand(device.Key, "Cancel", MockSource.Console);
        _time.Advance(TimeSpan.FromMinutes(1));

        device.Journal.Should().BeEmpty();
        _time.Pending.Should().Be(0);
    }

    [Fact]
    public void Schedule_AnActionCanScheduleTheNext()
    {
        var device = Add(new Display("display-1"));
        var registry = Running(device, typeof(TimerFake));

        registry.SendCommand(device.Key, "Ramp", MockSource.Console);
        _time.Advance(TimeSpan.FromSeconds(3));

        device.Journal.Should().Equal("step 1", "step 2", "step 3");
    }

    [Fact]
    public void Schedule_AnActionThatThrows_IsLogged_AndTheBehaviorKeepsWorking()
    {
        var device = Add(new Display("display-1"));
        var registry = Running(device, typeof(TimerFake));

        registry.SendCommand(device.Key, "ScheduleThrow", MockSource.Console);
        var log = Capture(() => _time.Advance(TimeSpan.FromSeconds(1)));

        ShouldWarn(log, device.Key, nameof(TimerFake), "timer broke");
        registry.SendCommand(device.Key, "Ramp", MockSource.Console).Should().Be(MockCommandResult.Handled);
    }

    [Fact]
    public void Schedule_RunsOnTheSystemClock_WhenNoneIsGiven()
    {
        var device = Add(new Display("display-1"));
        using var fired = new System.Threading.ManualResetEventSlim();
        device.OnJournal = _ => fired.Set();
        var registry = new MockBehaviorRegistry(new[] { typeof(TimerFake) }, _leases, key => _devices.GetValueOrDefault(key));
        registry.DevicesReady();
        AlsoRun(registry, device);

        registry.SendCommand(device.Key, "Schedule", MockSource.Console);

        fired.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
    }

    [Fact]
    public void Stop_CancelsPendingTimers()
    {
        var device = Add(new Display("display-1"));
        var registry = Running(device, typeof(PowerFake), typeof(WarmingFake));
        registry.SendCommand(device.Key, "PowerOn", MockSource.Bridge);
        _time.Pending.Should().Be(1);

        registry.Stop(device.Key);

        _time.Pending.Should().Be(0);
    }

    [Fact]
    public void Schedule_AfterStop_DoesNothing()
    {
        var device = Add(new Display("display-1"));
        var registry = Running(device, typeof(KeepsItselfFake));
        registry.Stop(device.Key);

        device.Behavior!.ScheduleLate();

        _time.Pending.Should().Be(0);
    }

    // ---- setting values ----

    [Fact]
    public void SetValue_SetsTheTestValue_AndLogsTheLineThePlanGives()
    {
        var device = Add(new Display("display-1"));
        var registry = Running(device, typeof(PowerFake));

        var log = Capture(() => registry.SendCommand(device.Key, "PowerOn", MockSource.MobileControl));

        var entry = log.Should().ContainSingle(e => e.RenderMessage(null).Contains("mocking")).Subject;
        entry.RenderMessage(null).Should().Be("[MOCK] display-1: mocking PowerIsOnFeedback = true (behavior)");
        entry.Level.Should().Be(LogEventLevel.Information);
        entry.Properties["Source"].Should().Be(new ScalarValue("behavior"));
        entry.Properties["Member"].Should().Be(new ScalarValue("PowerIsOnFeedback"));
        entry.Properties["Value"].Should().Be(new ScalarValue(true));
    }

    [Fact]
    public void SetValue_SetsIntAndStringFeedbacks_AndCanSkipTheLog()
    {
        var device = Add(new Display("display-1"));
        Running(device, typeof(KeepsItselfFake));

        var log = Capture(() =>
        {
            device.Behavior!.SetLevel(300, log: false).Should().BeTrue();
            device.Behavior!.SetLabel("Lectern").Should().BeTrue();
        });

        device.Level.IntValue.Should().Be(300);
        device.Label.StringValue.Should().Be("Lectern");
        log.Select(e => e.RenderMessage(null)).Should().Equal("[MOCK] display-1: mocking Label = Lectern (behavior)");
    }

    [Fact]
    public void SetValue_AFeedbackTheDeviceLeftNull_IsLogged_AndReturnsFalse()
    {
        var device = Add(new Display("display-1") { Level = null! });
        Running(device, typeof(KeepsItselfFake));

        var log = Capture(() => device.Behavior!.SetLevel(1).Should().BeFalse());

        ShouldWarn(log, device.Key, "Level");
    }

    [Fact]
    public void SetValue_AfterStop_DoesNothing()
    {
        var device = Add(new Display("display-1"));
        var registry = Running(device, typeof(KeepsItselfFake));
        registry.Stop(device.Key);
        var updates = 0;
        device.Level.OutputChange += (_, _) => updates++;

        device.Behavior!.SetLevel(5).Should().BeFalse();

        device.Level.InTestMode.Should().BeFalse();
        updates.Should().Be(0, "consumers must not see the value even briefly");
    }

    [Fact]
    public void SetValue_StoppedWhileTheValueIsBeingSet_TakesTheValueBack()
    {
        // The window ClearMockedValues can't cover: stop and clear both run while the set is in progress.
        var device = Add(new Display("display-1"));
        var registry = Running(device, typeof(KeepsItselfFake));
        var stopped = false;
        device.Level.OutputChange += (_, _) =>
        {
            if (stopped) return;
            stopped = true;
            registry.Stop(device.Key);
        };

        device.Behavior!.SetLevel(5).Should().BeFalse();

        device.Level.InTestMode.Should().BeFalse();
    }

    // ---- start and stop ----

    [Fact]
    public void Start_ADeviceWithNoLease_DoesNothing()
    {
        var device = Add(new Display("display-1"));
        var registry = Registry(typeof(PowerFake));
        registry.DevicesReady();

        registry.Start(device.Key);

        device.Journal.Should().BeEmpty();
    }

    [Fact]
    public void Start_AgainDuringALease_KeepsTheRunningBehaviors()
    {
        var device = Add(new Display("display-1"));
        var registry = Running(device, typeof(PowerFake));
        registry.SendCommand(device.Key, "PowerOn", MockSource.Bridge);

        Mock(device);
        registry.Start(device.Key.ToUpperInvariant());

        device.Journal.Should().Equal("start power");
        device.PowerIsOnFeedback.BoolValue.Should().BeTrue();
    }

    [Fact]
    public void Stop_StopsInReverseOrder_Once()
    {
        var device = Add(new Display("display-1"));
        var registry = Running(device, typeof(PowerFake), typeof(WarmingFake));

        registry.Stop(device.Key);
        registry.Stop(device.Key);

        device.Journal.Should().Equal("start power", "start warming", "stop warming", "stop power");
    }

    [Fact]
    public void Stop_DuringStart_StopsWhatStarted_AndStartsNoMore()
    {
        var device = Add(new Display("display-1"));
        var registry = Registry(typeof(PowerFake), typeof(WarmingFake));
        registry.DevicesReady();
        Mock(device);
        device.OnJournal = entry =>
        {
            if (entry == "start power")
                registry.Stop(device.Key);
        };

        registry.Start(device.Key);

        device.Journal.Should().Equal("start power", "stop power");
    }

    [Fact]
    public void Start_ALeaseThatEndsWhileStarting_LeavesNothingRunning()
    {
        // The lease's end was announced before the behaviors were there to stop.
        var device = Add(new Display("display-1"));
        var registry = Registry(typeof(PowerFake));
        registry.DevicesReady();
        Mock(device);
        device.OnJournal = entry =>
        {
            if (entry == "start power")
                _leases.Disable(device.Key, MockSource.Console);
        };

        registry.Start(device.Key);

        device.Journal.Should().Equal("start power", "stop power");
    }

    // ---- restored leases ----

    [Fact]
    public void DevicesReady_StartsBehaviorsForLeasesLoadedBeforeTheDevicesExisted()
    {
        _leases.Enable("display-1", null, MockSource.Console);
        using var restored = new MockLeaseManager(LeaseFile);
        var registry = new MockBehaviorRegistry(new[] { typeof(PowerFake) }, restored, key => _devices.GetValueOrDefault(key), _time);
        restored.LeaseStarted += (_, e) => registry.Start(e.DeviceKey);
        var log = Capture(() => restored.Load());
        log.Should().BeEmpty("a device that isn't built yet is not a missing device");

        var device = Add(new Display("display-1"));
        registry.DevicesReady();

        device.Journal.Should().Equal("start power");
    }

    [Fact]
    public void Start_BeforeDevicesAreReady_WaitsForThem()
    {
        var device = Add(new Display("display-1"));
        var registry = Registry(typeof(PowerFake));
        Mock(device);

        registry.Start(device.Key);
        device.Journal.Should().BeEmpty();

        registry.DevicesReady();
        device.Journal.Should().Equal("start power");
    }

    [Fact]
    public void DevicesReady_ALeaseWithNoDevice_IsLogged_AndTheOthersStart()
    {
        _leases.Enable("gone-1", null, MockSource.Console);
        var device = Add(new Display("display-1"));
        Mock(device);
        var registry = Registry(typeof(PowerFake));

        var log = Capture(registry.DevicesReady);

        device.Journal.Should().Equal("start power");
        ShouldWarn(log, "gone-1", "no device");
    }

    [Fact]
    public void DevicesReady_AfterAReloadReplacedTheDevice_MovesToTheNewOne()
    {
        var old = Add(new Display("display-1"));
        var registry = Running(old, typeof(PowerFake));

        var replacement = Add(new Display("display-1"));
        registry.DevicesReady();

        old.Journal.Should().Equal("start power", "stop power");
        replacement.Journal.Should().Equal("start power");
    }

    // ---- commands ----

    [Fact]
    public void SendCommand_PassesTheArguments()
    {
        var device = Add(new Display("display-1"));
        var registry = Running(device, typeof(KeepsItselfFake));

        registry.SendCommand(device.Key, "SetLevel", MockSource.DevJson, 42).Should().Be(MockCommandResult.Handled);

        device.Level.IntValue.Should().Be(42);
    }

    [Fact]
    public void SendCommand_IsOfferedToEachBehavior_UntilOneHandlesIt()
    {
        var device = Add(new Display("display-1"));
        var registry = Running(device, typeof(PowerFake), typeof(WarmingFake), typeof(TimerFake));

        registry.SendCommand(device.Key, "WarmUp", MockSource.Bridge).Should().Be(MockCommandResult.Handled);

        device.IsWarmingUpFeedback.BoolValue.Should().BeTrue();
    }

    [Fact]
    public void SendCommand_ReportsWhyNothingHappened()
    {
        var device = Add(new Display("display-1"));
        var registry = Running(device, typeof(PowerFake));

        registry.SendCommand(device.Key, "NoSuchCommand", MockSource.Bridge).Should().Be(MockCommandResult.NotHandled);
        registry.SendCommand("other-1", "PowerOn", MockSource.Bridge).Should().Be(MockCommandResult.NotMocked);

        _leases.Disable(device.Key, MockSource.Console);
        registry.SendCommand(device.Key, "PowerOn", MockSource.Bridge).Should().Be(MockCommandResult.NotMocked);
    }

    [Fact]
    public void SendCommand_AMockedDeviceWithNoBehaviors_IsNotHandled()
    {
        var device = Add(new Display("display-1"));
        var registry = Running(device);

        registry.SendCommand(device.Key, "PowerOn", MockSource.Bridge).Should().Be(MockCommandResult.NotHandled);
    }

    // ---- error isolation ----

    [Theory]
    [InlineData("constructor")]
    [InlineData("start")]
    public void ABehaviorThatCannotStart_IsLogged_AndTheOthersStart(string where)
    {
        var device = Add(new Display("display-1") { ThrowIn = where });

        MockBehaviorRegistry registry = null!;
        BadFake.ThrowInConstructor = where == "constructor";
        List<LogEvent> log;
        try
        {
            log = Capture(() => registry = Running(device, typeof(BadFake), typeof(PowerFake)));
        }
        finally
        {
            BadFake.ThrowInConstructor = false;
        }

        device.Journal.Should().Contain("start power");
        ShouldWarn(log, device.Key, nameof(BadFake), where + " broke");
        registry.SendCommand(device.Key, "Bad", MockSource.Bridge).Should().Be(MockCommandResult.NotHandled, "it was dropped");
    }

    [Fact]
    public void ABehaviorWhoseStartThrows_IsStopped()
    {
        var device = Add(new Display("display-1") { ThrowIn = "start" });

        Running(device, typeof(BadFake));

        device.Journal.Should().Equal("stop bad");
        _time.Pending.Should().Be(0, "the timer it set before failing is cancelled");
    }

    [Fact]
    public void ABehaviorWhoseStopThrows_IsLogged_AndTheOthersStop()
    {
        var device = Add(new Display("display-1") { ThrowIn = "stop" });
        var registry = Running(device, typeof(PowerFake), typeof(BadFake), typeof(WarmingFake));

        var log = Capture(() => registry.Stop(device.Key));

        device.Journal.Should().Contain(new[] { "stop power", "stop warming" });
        ShouldWarn(log, device.Key, nameof(BadFake), "stop broke");
    }

    [Fact]
    public void ABehaviorWhoseCommandThrows_IsLogged_AndTheOthersAreStillOffered()
    {
        var device = Add(new Display("display-1") { ThrowIn = "command" });
        var registry = Running(device, typeof(BadFake), typeof(PowerFake));

        var log = Capture(() =>
        {
            registry.SendCommand(device.Key, "PowerOn", MockSource.WebApi).Should().Be(MockCommandResult.Handled);
        });
        ShouldWarn(log, device.Key, nameof(BadFake), "PowerOn", MockSource.WebApi, "command broke");
        device.PowerIsOnFeedback.BoolValue.Should().BeTrue();

        registry.SendCommand(device.Key, "NoSuchCommand", MockSource.WebApi).Should().Be(MockCommandResult.Failed);
    }

    [Fact]
    public void DevicesReady_ADeviceLookupThatThrows_IsLogged_AndTheOthersStart()
    {
        // DevicesReady runs inside DeviceManager.ActivateAll, so nothing may escape it.
        _leases.Enable("bad-1", null, MockSource.Console);
        var device = Add(new Display("display-1"));
        Mock(device);
        var registry = new MockBehaviorRegistry(new[] { typeof(PowerFake) }, _leases,
            key => key == "bad-1" ? throw new InvalidOperationException("lookup broke") : _devices.GetValueOrDefault(key), _time);

        var log = Capture(registry.DevicesReady);

        device.Journal.Should().Equal("start power");
        ShouldWarn(log, "bad-1", "lookup broke");
    }

    // ---- MockMode wiring, with the real DeviceManager ----

    [Fact]
    public void MockMode_StartsOnActivation_AndStopsBehaviorsBeforeClearingValues()
    {
        var device = new Display("display-" + Guid.NewGuid().ToString("N")[..8]);
        DeviceManager.Initialize(null!);
        DeviceManager.AddDevice(device);
        try
        {
            var registry = new MockBehaviorRegistry(new[] { typeof(PowerFake), typeof(WarmingFake) }, _leases, DeviceManager.GetDeviceForKey, _time);
            MockMode.ConnectBehaviors(_leases, registry);
            Mock(device);
            device.Journal.Should().BeEmpty("devices aren't activated yet");

            DeviceManager.ActivateAll();
            device.Journal.Should().Equal("start power", "start warming");

            registry.SendCommand(device.Key, "PowerOn", MockSource.Bridge);
            bool? mockedAtStop = null;
            device.OnJournal = entry =>
            {
                if (entry == "stop power")
                    mockedAtStop = device.PowerIsOnFeedback.InTestMode;
            };

            _leases.Disable(device.Key, MockSource.Console);
            _time.Advance(TimeSpan.FromMinutes(1));

            mockedAtStop.Should().BeTrue("values are cleared after the behaviors stop");
            device.PowerIsOnFeedback.InTestMode.Should().BeFalse();
            device.IsWarmingUpFeedback.InTestMode.Should().BeFalse("the warming timer was cancelled");

            Mock(device);
            device.Journal.TakeLast(2).Should().Equal("start power", "start warming");
        }
        finally
        {
            _leases.ClearAll(MockSource.Console);
            DeviceManager.RemoveDevice(device);
        }
    }

    [Fact]
    public void MockMode_ADeviceMockedAgainWhileItsLeaseEnds_GetsFreshBehaviors()
    {
        var device = new Display("display-" + Guid.NewGuid().ToString("N")[..8]);
        DeviceManager.Initialize(null!);
        DeviceManager.AddDevice(device);
        try
        {
            var registry = new MockBehaviorRegistry(new[] { typeof(PowerFake), typeof(KeepsItselfFake) }, _leases, DeviceManager.GetDeviceForKey, _time);
            MockMode.ConnectBehaviors(_leases, registry);
            registry.DevicesReady();
            Mock(device);
            var again = true;
            device.OnJournal = entry =>
            {
                if (entry != "stop power" || !again) return;
                again = false;
                // Announced while the old lease's end is still being handled.
                Mock(device);
            };

            _leases.Disable(device.Key, MockSource.Console);

            registry.SendCommand(device.Key, "PowerOn", MockSource.Bridge).Should().Be(MockCommandResult.Handled);
            device.PowerIsOnFeedback.BoolValue.Should().BeTrue();
            device.Label.StringValue.Should().Be("default", "clearing the old lease's values must not wipe the new defaults");
        }
        finally
        {
            _leases.ClearAll(MockSource.Console);
            DeviceManager.RemoveDevice(device);
        }
    }

    [Fact]
    public void MockMode_Initialize_CreatesTheRegistry()
    {
        // Runs once per process; another test may have done it already.
        MockMode.Initialize(_folder);

        MockMode.Behaviors.Should().NotBeNull();
        MockMode.SendCommand("not-mocked-1", "PowerOn", MockSource.Bridge).Should().Be(MockCommandResult.NotMocked);
    }

    // ---- fake devices ----

    private interface IJournal
    {
        void Write(string entry);
    }

    private abstract class JournalDevice(string key) : IKeyName, IJournal
    {
        public string Key { get; } = key;
        public string Name => Key;
        public List<string> Journal { get; } = new();
        public Action<string>? OnJournal { get; set; }

        public void Write(string entry)
        {
            Journal.Add(entry);
            OnJournal?.Invoke(entry);
        }
    }

    private class PowerOnlyDevice(string key) : JournalDevice(key), IHasPowerControlWithFeedback
    {
        public BoolFeedback PowerIsOnFeedback { get; } = new(() => false);
        public void PowerOn() { }
        public void PowerOff() { }
        public void PowerToggle() { }
    }

    private interface IBad { string? ThrowIn { get; } }
    private interface ITimed { }
    private interface IKeeper { KeepsItselfFake? Behavior { get; set; } IntFeedback Level { get; } StringFeedback Label { get; } }
    private interface IFirst { }
    private interface ILast { }

    private sealed class Display(string key) : PowerOnlyDevice(key), IWarmingCooling, IHasInputs<string>, IBad, ITimed, IKeeper, IFirst, ILast
    {
        public BoolFeedback IsWarmingUpFeedback { get; } = new(() => false);
        public BoolFeedback IsCoolingDownFeedback { get; } = new(() => false);
        public ISelectableItems<string> Inputs => null!;
        public string? ThrowIn { get; init; }
        public KeepsItselfFake? Behavior { get; set; }
        public IntFeedback Level { get; init; } = new(() => 0);
        public StringFeedback Label { get; } = new(() => "");
    }

    private sealed class InputDevice<T>(string key) : JournalDevice(key), IHasInputs<T>
    {
        public ISelectableItems<T> Inputs => null!;
    }

    private sealed class TwoInputListsDevice(string key) : JournalDevice(key), IHasInputs<string>, IHasInputs<int>
    {
        ISelectableItems<string> IHasInputs<string>.Inputs => null!;
        ISelectableItems<int> IHasInputs<int>.Inputs => null!;
    }

    // ---- fake behaviors ----

    private sealed class PowerFake : MockBehavior<IHasPowerControlWithFeedback>
    {
        protected override void Start() => ((IJournal)Device).Write("start power");
        protected override void Stop() => ((IJournal)Device).Write("stop power");

        protected override bool HandleCommand(string command, object[] args)
        {
            if (command != "PowerOn")
                return false;
            SetValue(nameof(Device.PowerIsOnFeedback), Device.PowerIsOnFeedback, true);
            Find<WarmingFake>()?.WarmUp();
            return true;
        }
    }

    private sealed class PowerFakeDuplicate : MockBehavior<IHasPowerControlWithFeedback>
    {
        protected override void Start() => ((IJournal)Device).Write("start duplicate");
    }

    private sealed class WarmingFake : MockBehavior<IWarmingCooling>
    {
        protected override void Start() => ((IJournal)Device).Write("start warming");
        protected override void Stop() => ((IJournal)Device).Write("stop warming");

        public void WarmUp()
        {
            SetValue(nameof(Device.IsWarmingUpFeedback), Device.IsWarmingUpFeedback, true);
            Schedule(WarmTime, () => SetValue(nameof(Device.IsWarmingUpFeedback), Device.IsWarmingUpFeedback, false));
        }

        protected override bool HandleCommand(string command, object[] args)
        {
            if (command != "WarmUp")
                return false;
            WarmUp();
            return true;
        }
    }

    private sealed class InputsFake<T> : MockBehavior<IHasInputs<T>>
    {
        protected override void Start() => ((IJournal)Device).Write("start inputs of " + typeof(T).Name);
    }

    private sealed class StringInputsFake : MockBehavior<IHasInputs<string>>
    {
        protected override void Start() => ((IJournal)Device).Write("start string inputs");
    }

    private sealed class StructInputsFake<T> : MockBehavior<IHasInputs<T>> where T : struct
    {
        protected override void Start() => ((IJournal)Device).Write("start struct inputs");
    }

    private sealed class AFindsZFake : MockBehavior<IFirst>
    {
        protected override void Start() => ((IJournal)Device).Write(Find<ZFindsAFake>() != null ? "A found Z" : "A found nothing");
    }

    private sealed class ZFindsAFake : MockBehavior<ILast>
    {
        protected override void Start() => ((IJournal)Device).Write(Find<AFindsZFake>() != null ? "Z found A" : "Z found nothing");
    }

    private sealed class TimerFake : MockBehavior<ITimed>
    {
        private IDisposable? _timer;
        private int _step;

        protected override bool HandleCommand(string command, object[] args)
        {
            switch (command)
            {
                case "Schedule": _timer = Schedule(TimeSpan.FromSeconds(1), () => ((IJournal)Device).Write("fired")); return true;
                case "Cancel": _timer?.Dispose(); return true;
                case "Ramp": Schedule(TimeSpan.FromSeconds(1), Step); return true;
                case "ScheduleThrow": Schedule(TimeSpan.FromSeconds(1), () => throw new InvalidOperationException("timer broke")); return true;
                default: return false;
            }
        }

        private void Step()
        {
            ((IJournal)Device).Write("step " + ++_step);
            if (_step < 3)
                Schedule(TimeSpan.FromSeconds(1), Step);
        }
    }

    /// <summary>Gives the test a way to act as a behavior's own code, including after it was stopped.</summary>
    private sealed class KeepsItselfFake : MockBehavior<IKeeper>
    {
        protected override void Start()
        {
            Device.Behavior = this;
            SetLabel("default");
        }

        public bool SetLevel(int level, bool log = true) => SetValue("Level", Device.Level, level, log);
        public bool SetLabel(string label) => SetValue("Label", Device.Label, label);
        public void ScheduleLate() => Schedule(TimeSpan.FromSeconds(1), () => { });

        protected override bool HandleCommand(string command, object[] args) => command == "SetLevel" && SetLevel((int)args[0]);
    }

    private sealed class BadFake : MockBehavior<IBad>
    {
        public static bool ThrowInConstructor;

        public BadFake()
        {
            if (ThrowInConstructor)
                throw new InvalidOperationException("constructor broke");
        }

        protected override void Start()
        {
            if (Device.ThrowIn != "start")
                return;
            Schedule(TimeSpan.FromSeconds(1), () => { });
            throw new InvalidOperationException("start broke");
        }

        protected override void Stop()
        {
            if (Device.ThrowIn == "stop")
                throw new InvalidOperationException("stop broke");
            ((IJournal)Device).Write("stop bad");
        }

        protected override bool HandleCommand(string command, object[] args) =>
            Device.ThrowIn == "command" ? throw new InvalidOperationException("command broke") : command == "Bad";
    }

    private sealed class NoParameterlessConstructor(string text) : MockBehavior<ITimed>
    {
        public string Text { get; } = text;
    }

    private sealed class ForAClass : MockBehavior<Display> { }

    private sealed class UnmatchedTypeParameter<T> : MockBehavior<ITimed> { }

    private sealed class FakeAssembly(Func<Type[]> getTypes) : Assembly
    {
        public override Type[] GetTypes() => getTypes();
        public override AssemblyName GetName() => new("FakeAssembly");
        public override string FullName => "FakeAssembly";
    }

    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }
}
