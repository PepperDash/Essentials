using System.Collections.Concurrent;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using PepperDash.Essentials.Iot;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;
using static PepperDash.Essentials.Tests.Iot.IotConnectionTest;
using Debug = PepperDash.Core.Debug;

namespace PepperDash.Essentials.Tests.Iot;

/// <summary>
/// The <c>debug-level</c> desired feature: Portal writes <c>desired.debug.level</c> in the native-device shadow, one
/// fixed path on every processor; the processor applies only an Essentials debug level, by its exact name, logs the
/// change and reports the level it now has at <c>reported.debug.level</c>.
/// </summary>
// Serialized with the other tests that replace the global logger.
[Collection(GlobalRoutingStateCollection.Name)]
public sealed class DebugLevelFeatureTests : IDisposable
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private readonly CaptureSink _log = new();
    private readonly FakeSink _sink = new();
    private readonly IotNativeDevice _iot;
    private readonly IotFeatureController _controller;
    private readonly List<LogEventLevel> _set = new();
    private LogEventLevel _level = LogEventLevel.Information;

    public DebugLevelFeatureTests()
    {
        Debug.UpdateLoggerConfiguration(new LoggerConfiguration().MinimumLevel.Verbose().Enrich.FromLogContext()
            .WriteTo.Sink(_log));

        _iot = new IotNativeDevice("iot", "AWS IoT", Direct(), () => null!, new FakeBroker().Create,
            (d, t) => Task.CompletedTask, new Secrets().Read);
        _controller = IotTest.Controller(_sink, new[] { IotTest.Config("iot", null) }, new[] { Entry() });
        _controller.AddFeaturesForDevice(_iot);
    }

    public void Dispose()
    {
        _controller.Dispose();
        Debug.UpdateLoggerConfiguration(new LoggerConfiguration().MinimumLevel.Verbose());
    }

    private IotFeatureFactoryEntry Entry() => new(
        typeof(IotNativeDevice),
        DebugLevelFeature.FeatureName,
        d => new DebugLevelFeature(d, () => _level, level =>
        {
            _level = level;
            _set.Add(level);
        }),
        predicate: DebugLevelFeature.Qualifies,
        shadow: DebugLevelFeature.FeatureShadow,
        sectionKey: DebugLevelFeature.Section);

    private static void ShouldEqual(JToken actual, string expected) =>
        JToken.DeepEquals(actual, JObject.Parse(expected)).Should().BeTrue(actual.ToString());

    private void ConnectAndClear()
    {
        _sink.Connect();
        _sink.Sent.Clear();
    }

    private void Delta(object debug) => _sink.ReceiveShadow("update/delta", new { state = new { debug }, version = 3 });

    [Fact]
    public void AtConnect_TheLevelIsReportedAtTheFixedPathDebugLevel()
    {
        _sink.Connect();

        ShouldEqual(_sink.SingleReported, """{"schemaVersion":"1.0","debug":{"level":"Information"}}""");
    }

    [Fact]
    public void ThePath_DoesNotDependOnTheIotnativeDevicesKey()
    {
        var iot = new IotNativeDevice("processor-iot", "AWS IoT", Direct(), () => null!, new FakeBroker().Create,
            (d, t) => Task.CompletedTask, new Secrets().Read);
        var sink = new FakeSink();
        var controller = IotTest.Controller(sink, new[] { IotTest.Config("processor-iot", null) }, new[] { Entry() });
        controller.AddFeaturesForDevice(iot);

        sink.Connect();
        sink.ReceiveShadow("update/delta", new { state = new { debug = new { level = "Debug" } }, version = 3 });
        controller.FlushState();

        _set.Should().Equal(LogEventLevel.Debug);
        sink.ShadowUpdates.Select(u => u.Payload["state"]!["reported"]!["debug"]!.ToString(Newtonsoft.Json.Formatting.None))
            .Should().Equal("{\"level\":\"Information\"}", "{\"level\":\"Debug\"}");
        controller.Dispose();
    }

    [Fact]
    public void AtConnect_AnEntryInTheOldShape_KeyedByTheIotnativeDevice_IsDeletedWithANull()
    {
        ConnectAndClear();

        _sink.ReceiveShadow("get/accepted", new
        {
            state = new { reported = new { debug = new { level = "Information", iot = new { level = "Debug" } } } },
            version = 4,
        });

        ShouldEqual(_sink.SingleReported, """{"debug":{"iot":null}}""");
        _set.Should().BeEmpty();
    }

    [Fact]
    public void ADesiredLevelAtConnect_IsAppliedAndReportedBack()
    {
        ConnectAndClear();

        _sink.ReceiveShadow("get/accepted", new
        {
            state = new
            {
                desired = new { debug = new { level = "Debug" } },
                reported = new { debug = new { level = "Information" } },
            },
            version = 4,
        });
        _controller.FlushState();

        _set.Should().Equal(LogEventLevel.Debug);
        ShouldEqual(_sink.SingleReported, """{"debug":{"level":"Debug"}}""");
        _controller.Counters.DesiredApplied.Should().Be(1);
    }

    [Theory]
    [InlineData("Verbose", LogEventLevel.Verbose)]
    [InlineData("Debug", LogEventLevel.Debug)]
    [InlineData("Warning", LogEventLevel.Warning)]
    [InlineData("Error", LogEventLevel.Error)]
    [InlineData("Fatal", LogEventLevel.Fatal)]
    public void EachEssentialsDebugLevel_IsAppliedFromADelta(string name, LogEventLevel expected)
    {
        ConnectAndClear();

        Delta(new { level = name });
        _controller.FlushState();

        _set.Should().Equal(expected);
        _sink.SingleReported["debug"]!["level"]!.Value<string>().Should().Be(name);
    }

    [Theory]
    [InlineData("\"debug\"")]
    [InlineData("\"INFORMATION\"")]
    [InlineData("\"Trace\"")]
    [InlineData("\"1\"")]
    [InlineData("1")]
    [InlineData("\"\"")]
    [InlineData("true")]
    [InlineData("{\"name\":\"Debug\"}")]
    public void AnythingButAnExactLevelName_IsRejected_AndNothingChanges(string level)
    {
        ConnectAndClear();

        _sink.ReceiveShadow("update/delta", "{\"state\":{\"debug\":{\"level\":" + level + "}},\"version\":3}");
        _controller.FlushState();

        _set.Should().BeEmpty();
        _level.Should().Be(LogEventLevel.Information);
        _sink.ShadowUpdates.Should().BeEmpty();
        _controller.Counters.DesiredRejected.Should().Be(1);
    }

    [Fact]
    public void ADeltaWithoutALevel_ChangesNothing()
    {
        ConnectAndClear();

        Delta(new { other = 5 });
        _controller.FlushState();

        _set.Should().BeEmpty();
        _sink.ShadowUpdates.Should().BeEmpty();
    }

    [Fact]
    public void TheLevelItAlreadyHas_IsNotSetAgain()
    {
        ConnectAndClear();

        Delta(new { level = "Information" });
        _controller.FlushState();

        _set.Should().BeEmpty();
    }

    [Fact]
    public void ADesiredLevelInTheOldShape_KeyedByTheIotnativeDevice_ChangesNothing()
    {
        ConnectAndClear();

        Delta(new { iot = new { level = "Debug" } });
        _controller.FlushState();

        _set.Should().BeEmpty();
        _level.Should().Be(LogEventLevel.Information);
    }

    [Fact]
    public void ADebugSectionThatIsNotAnObject_IsRejected()
    {
        ConnectAndClear();

        _sink.ReceiveShadow("update/delta", "{\"state\":{\"debug\":\"Debug\"},\"version\":3}");
        _controller.FlushState();

        _set.Should().BeEmpty();
        _sink.ShadowUpdates.Should().BeEmpty();
        _controller.Counters.DesiredRejected.Should().Be(1);
    }

    [Fact]
    public void TheFeature_WritesTheWholeDebugSection()
    {
        new DebugLevelFeature(_iot).EntryKey.Should().BeNull();
    }

    [Fact]
    public void EveryAppliedChange_IsLogged_WithTheOldAndNewLevel()
    {
        ConnectAndClear();

        Delta(new { level = "Debug" });
        Delta(new { level = "Warning" });

        var lines = _log.Events
            .Where(e => e.Level == LogEventLevel.Information && e.MessageTemplate.Text.StartsWith("IoT debug-level"))
            .Select(e => e.RenderMessage())
            .ToList();
        lines.Should().Equal(
            "IoT debug-level: the cloud changes the console debug level from Information to Debug",
            "IoT debug-level: the cloud changes the console debug level from Debug to Warning");
    }

    [Fact]
    public void OnlyTheIotnativeDevice_GetsTheFeature()
    {
        var entry = Entry();

        entry.Matches(_iot).Should().BeTrue();
        entry.Matches(new PlainDevice("display-1")).Should().BeFalse();
        entry.Matches(new ReadingDevice("dev1")).Should().BeFalse();
    }

    [Fact]
    public void WithoutStandIns_ItReportsTheProgramsConsoleLevel()
    {
        var feature = new DebugLevelFeature(_iot);
        var sink = new FakeSink();
        var controller = IotTest.Controller(sink, new[] { IotTest.Config("iot", null) },
            new[] { new IotFeatureFactoryEntry(typeof(IotNativeDevice), DebugLevelFeature.FeatureName, d => feature,
                shadow: DebugLevelFeature.FeatureShadow, sectionKey: DebugLevelFeature.Section) });
        controller.AddFeaturesForDevice(_iot);

        sink.Connect();

        sink.SingleReported["debug"]!["level"]!.Value<string>().Should().Be(Debug.ConsoleMinimumLogLevel.ToString());
        controller.Dispose();
    }

    [Fact]
    public void TheShippedRegistry_HasDebugLevel_ForTheIotnativeDevice_InNativeDeviceDebug()
    {
        var entry = IotFeatureFactoryRegistry.Entries.Should()
            .ContainSingle(e => e.FeatureKey == "debug-level").Subject;

        entry.Shadow.Should().BeSameAs(IotShadow.NativeDevice);
        entry.SectionKey.Should().Be("debug");
        entry.Matches(_iot).Should().BeTrue();
        entry.Matches(new PlainDevice("display-1")).Should().BeFalse();
    }

    [Fact]
    public void SwitchedOff_ItsSectionIsDeletedAtConnect()
    {
        var sink = new FakeSink();
        var controller = IotTest.Controller(sink, new[] { IotTest.Config("iot", null) }, new[] { Entry() },
            features: Array.Empty<string>());
        controller.AddFeaturesForDevice(_iot);
        sink.Connect();

        sink.ReceiveShadow("get/accepted", new { state = new { reported = new { debug = new { level = "Debug" } } } });

        controller.Features.Should().BeEmpty();
        ShouldEqual(sink.SingleReported, """{"debug":null}""");
        controller.Dispose();
    }
}
