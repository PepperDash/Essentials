using FluentAssertions;
using Newtonsoft.Json.Linq;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.Config;
using PepperDash.Essentials.Iot;
using Xunit;
using static PepperDash.Essentials.Tests.Iot.IotConnectionTest;

namespace PepperDash.Essentials.Tests.Iot;

public class IotPushConfigTests
{
    [Fact]
    public void Defaults_are_enabled_no_features_direct_mode_and_port_443()
    {
        var config = new JObject { ["thingName"] = ThingName }.ToObject<IotPushConfig>()!;

        config.Enabled.Should().BeTrue();
        config.Features.Should().BeEmpty();
        config.Mode.Should().Be("direct");
        config.IsDirectMode.Should().BeTrue();
        config.CorePort.Should().Be(443);
    }

    [Fact]
    public void Parses_a_direct_config()
    {
        var config = JObject.Parse($@"{{
            ""thingName"": ""{ThingName}"",
            ""mode"": ""direct"",
            ""endpoint"": ""{Endpoint}""
        }}").ToObject<IotPushConfig>()!;

        config.ThingName.Should().Be(ThingName);
        config.IsDirectMode.Should().BeTrue();
        config.Endpoint.Should().Be(Endpoint);
        config.Validate().Should().BeEmpty();
    }

    [Fact]
    public void Parses_a_core_config()
    {
        var config = JObject.Parse($@"{{
            ""thingName"": ""{ThingName}"",
            ""mode"": ""Core"",
            ""coreHost"": ""{CoreHost}"",
            ""corePort"": 8883,
            ""coreCaFile"": ""iot/core-ca.pem""
        }}").ToObject<IotPushConfig>()!;

        config.IsCoreMode.Should().BeTrue();
        config.CoreHost.Should().Be(CoreHost);
        config.CorePort.Should().Be(8883);
        config.CoreCaFile.Should().Be("iot/core-ca.pem");
        config.Validate().Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Thing_name_is_required(string? thingName)
    {
        var config = Direct();
        config.ThingName = thingName!;

        config.Validate().Should().ContainSingle(p => p.StartsWith("thingName is required"));
    }

    [Theory]
    [InlineData("dev/thing")]
    [InlineData("dev+thing")]
    [InlineData("dev#thing")]
    [InlineData(" dev-thing")]
    public void Thing_name_must_work_as_a_topic_segment(string thingName)
    {
        var config = Direct();
        config.ThingName = thingName;

        config.Validate().Should().ContainSingle(p => p.Contains("cannot be used"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://a1b2-ats.iot.us-east-1.amazonaws.com")]
    [InlineData("a1b2-ats.iot.us-east-1.amazonaws.com:443")]
    [InlineData("a1b2-ats.iot.us-east-1.amazonaws.com/mqtt")]
    public void Direct_needs_a_bare_endpoint_host(string? endpoint)
    {
        var config = Direct();
        config.Endpoint = endpoint!;

        config.Validate().Should().ContainSingle(p => p.StartsWith("mode direct needs endpoint"));
    }

    [Fact]
    public void Core_needs_host_and_ca_file_but_not_endpoint()
    {
        var config = ViaCore("core-ca.pem");
        config.CoreHost = null!;
        config.CoreCaFile = null!;

        config.Validate().Should().BeEquivalentTo(
            "mode core needs coreHost: the core broker's host only, no scheme, port or path",
            "mode core needs coreCaFile: the PEM file of the CA that signed the core broker's certificate");
    }

    [Theory]
    [InlineData(443)]
    [InlineData(8883)]
    public void Core_port_may_be_443_or_8883(int port)
    {
        ViaCore("core-ca.pem", port).Validate().Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1883)]
    [InlineData(8443)]
    [InlineData(65536)]
    public void Any_other_core_port_is_a_config_error(int port)
    {
        ViaCore("core-ca.pem", port).Validate().Should().ContainSingle(p => p == $"corePort {port} is not 443 or 8883");
    }

    [Fact]
    public void Core_port_is_not_checked_in_direct_mode()
    {
        var config = Direct();
        config.CorePort = 1234;

        config.Validate().Should().BeEmpty();
    }

    [Fact]
    public void Unknown_mode_is_refused()
    {
        var config = Direct();
        config.Mode = "discovery";

        config.Validate().Should().ContainSingle(p => p == "mode 'discovery' is not 'direct' or 'core'");
    }

    [Fact]
    public void Config_has_no_certificate_key_or_root_ca_setting()
    {
        var names = typeof(IotPushConfig).GetProperties()
            .Select(p => p.GetCustomAttributes(typeof(Newtonsoft.Json.JsonPropertyAttribute), false)
                .Cast<Newtonsoft.Json.JsonPropertyAttribute>().FirstOrDefault()?.PropertyName ?? p.Name)
            .ToList();

        names.Should().NotContain(new[] { "certificate", "privateKey", "rootCa" });
        names.Where(n => n.Contains("cert", StringComparison.OrdinalIgnoreCase) || n.Contains("key", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("the only certificate-related setting is coreCaFile");
    }

    /// <summary>
    /// A certificate left in config, as a value or a secret reference, is never used: the device reads only the
    /// secret store, and with nothing there it does not connect.
    /// </summary>
    [Fact]
    public void A_certificate_in_config_is_never_used()
    {
        var broker = new FakeBroker().Succeed();
        var properties = JObject.FromObject(Direct());
        properties["certificate"] = CertificatePem;
        properties["privateKey"] = PrivateKeyPem;
        properties["rootCa"] = new JObject { ["secret"] = new JObject { ["provider"] = "CrestronSecureSecrets", ["key"] = "iot.rootca" } };
        var emptyStore = new Secrets();
        emptyStore.Values.Clear();

        var device = new IotPushDevice("iot", "AWS IoT", properties.ToObject<IotPushConfig>()!, () => null!,
            broker.Create, (d, t) => Task.CompletedTask, emptyStore.Read);

        device.StartConnection().Should().BeFalse();
        Thread.Sleep(50);
        broker.Attempts.Should().BeEmpty();
        emptyStore.Reads.Should().BeEquivalentTo("iot.device.cert", "iot.device.key", "iot.rootca");
    }

    [Fact]
    public void Parses_enabled_and_the_features_list()
    {
        var config = JObject.Parse(@"{ ""enabled"": false, ""features"": [ ""comm-status"", ""rating"" ] }").ToObject<IotPushConfig>()!;

        config.Enabled.Should().BeFalse();
        config.Features.Should().Equal("comm-status", "rating");
    }

    [Fact]
    public void Factory_builds_a_disabled_iotpush_device_from_enabled_false_alone()
    {
        var device = new IotPushDeviceFactory().BuildDevice(new DeviceConfig
        {
            Key = "iot",
            Name = "AWS IoT",
            Type = "iotpush",
            Properties = JObject.Parse(@"{ ""enabled"": false }"),
        });

        device.Should().BeOfType<IotPushDevice>().Which.Enabled.Should().BeFalse();
    }

    [Fact]
    public void Factory_builds_the_iotpush_device_from_properties()
    {
        var factory = new IotPushDeviceFactory();
        factory.TypeNames.Should().Equal("iotpush");

        var device = factory.BuildDevice(new DeviceConfig
        {
            Key = "iot",
            Name = "AWS IoT",
            Type = "iotpush",
            Properties = JObject.FromObject(Direct()),
        });

        device.Should().BeOfType<IotPushDevice>();
        var iot = (IotPushDevice)device;
        iot.Key.Should().Be("iot");
        iot.ThingName.Should().Be(ThingName);
        iot.IsConnected.Should().BeFalse();
        iot.Should().BeAssignableTo<Core.DeviceTypeInterfaces.IIotPushController>();
    }

    private const string PemBody = "c2VjcmV0LWtleS1ib2R5";
    private const string Pem = "-----BEGIN RSA PRIVATE KEY-----\n" + PemBody + "\n-----END RSA PRIVATE KEY-----";

    private static IotPushConfig Parse(JObject properties) => properties.ToObject<IotPushConfig>()!;

    private static JObject DirectJson() => JObject.Parse($@"{{
        ""thingName"": ""{ThingName}"",
        ""mode"": ""direct"",
        ""endpoint"": ""{Endpoint}""
    }}");

    [Theory]
    [InlineData("certificate")]
    [InlineData("privateKey")]
    [InlineData("rootCa")]
    [InlineData("PrivateKey")]
    public void A_certificate_or_key_property_is_a_config_error_naming_it_without_its_value(string name)
    {
        var json = DirectJson();
        json[name] = "not-even-pem-" + PemBody;

        var problems = Parse(json).Validate();

        problems.Should().ContainSingle().Which.Should().StartWith($"{name} holds a certificate or key")
            .And.Contain("CrestronSecureSecrets store").And.NotContain(PemBody);
    }

    [Fact]
    public void A_pem_value_in_a_known_property_is_a_config_error_and_its_value_is_never_quoted()
    {
        var json = DirectJson();
        json["thingName"] = Pem;
        json["endpoint"] = Pem;

        var problems = Parse(json).Validate();

        problems.Should().HaveCount(2);
        problems.Should().Contain(p => p.StartsWith("thingName holds a certificate or key"));
        problems.Should().Contain(p => p.StartsWith("endpoint holds a certificate or key"));
        problems.Should().AllSatisfy(p => p.Should().NotContain(PemBody).And.NotContain("BEGIN"));
    }

    [Fact]
    public void A_pem_value_anywhere_else_is_a_config_error_naming_its_path()
    {
        var json = DirectJson();
        json["features"] = new JArray("comm-status", Pem);
        json["extra"] = new JObject { ["nested"] = new JArray(new JObject { ["pem"] = Pem }) };
        json["settings"] = new JObject { ["rootCA"] = new JObject { ["file"] = "ca.pem" } };

        var problems = Parse(json).Validate();

        problems.Select(p => p.Split(' ')[0]).Should().BeEquivalentTo("features[1]", "extra.nested[0].pem", "settings.rootCA");
        problems.Should().AllSatisfy(p => p.Should().NotContain(PemBody));
    }

    [Fact]
    public void A_core_ca_file_path_is_still_allowed()
    {
        var config = Parse(JObject.Parse($@"{{
            ""thingName"": ""{ThingName}"",
            ""mode"": ""core"",
            ""coreHost"": ""{CoreHost}"",
            ""coreCaFile"": ""iot/core-ca.pem"",
            ""note"": ""the core CA is a file; the device certificate is in the secret store""
        }}"));

        config.Validate().Should().BeEmpty();
    }
}

/// <summary>
/// A certificate or key left in the iotpush config stops the connection until it is removed, and is never logged.
/// </summary>
public class IotConfigCertificateTests : IDisposable
{
    private readonly FakeBroker _broker = new();
    private readonly List<IotPushDevice> _devices = new();

    public void Dispose()
    {
        foreach (var device in _devices) device.StopConnection();
    }

    private IotPushDevice Build(JObject properties)
    {
        var device = new IotPushDevice("iot", "AWS IoT", properties.ToObject<IotPushConfig>()!, () => null!,
            _broker.Create, (d, t) => Task.CompletedTask, new Secrets(rootCa: CaPem).Read);
        _devices.Add(device);
        return device;
    }

    [Fact]
    public void With_a_certificate_in_the_config_nothing_connects()
    {
        var properties = JObject.FromObject(Direct());
        properties["certificate"] = CertificatePem;

        var device = Build(properties);

        device.StartConnection().Should().BeFalse();
        Thread.Sleep(50);
        _broker.Attempts.Should().BeEmpty();
        device.Status().Should().NotContain("BEGIN").And.NotContain(CertificatePem.Split('\n')[1]);
    }

    [Fact]
    public void With_a_key_in_the_thing_name_iotstatus_shows_no_config_value()
    {
        var properties = JObject.FromObject(Direct());
        properties["thingName"] = PrivateKeyPem;
        properties["mode"] = PrivateKeyPem;

        var device = Build(properties);
        device.StartConnection().Should().BeFalse();

        var status = device.Status();
        status.Should().Contain("Thing:       not shown: the iotpush config holds a certificate or key")
            .And.Contain("Mode:        not valid").And.NotContain("BEGIN").And.NotContain(PrivateKeyPem.Split('\n')[1]);
    }

    [Fact]
    public void Once_it_is_removed_the_device_connects()
    {
        _broker.Succeed();
        var device = Build(JObject.FromObject(Direct()));

        device.StartConnection().Should().BeTrue();
        WaitUntil(() => device.IsConnected, "connect");
    }
}

/// <summary>
/// A key pasted into the iotpush config never reaches the log, even from the subscriptions made before any connection.
/// </summary>
// Serialized with the other tests that replace the global logger.
[Collection(GlobalRoutingStateCollection.Name)]
public sealed class IotConfigCertificateLogTests : IDisposable
{
    private sealed class CaptureSink : Serilog.Core.ILogEventSink
    {
        public System.Collections.Concurrent.ConcurrentQueue<Serilog.Events.LogEvent> Events { get; } = new();
        public void Emit(Serilog.Events.LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private readonly CaptureSink _log = new();
    private IotPushDevice? _device;

    public IotConfigCertificateLogTests()
    {
        PepperDash.Core.Debug.UpdateLoggerConfiguration(new Serilog.LoggerConfiguration().MinimumLevel.Verbose()
            .Enrich.FromLogContext().WriteTo.Sink(_log));
    }

    public void Dispose()
    {
        _device?.StopConnection();
        PepperDash.Core.Debug.UpdateLoggerConfiguration(new Serilog.LoggerConfiguration().MinimumLevel.Verbose());
    }

    [Fact]
    public void A_key_in_the_thing_name_is_never_logged()
    {
        var properties = JObject.FromObject(Direct());
        properties["thingName"] = PrivateKeyPem;
        properties["features"] = new JArray("rating");

        _device = new IotPushDevice("iot", "AWS IoT", properties.ToObject<IotPushConfig>()!, () => null!,
            new FakeBroker().Create, (d, t) => Task.CompletedTask, new Secrets(rootCa: CaPem).Read);
        _device.StartConnection().Should().BeFalse();
        _device.Status();

        var body = PrivateKeyPem.Split('\n')[1];
        var rendered = _log.Events.Select(e => e.RenderMessage() + " " + e.Exception).ToList();
        rendered.Should().Contain(line => line.Contains("thingName holds a certificate or key"));
        rendered.Should().AllSatisfy(line => line.Should().NotContain(body).And.NotContain("BEGIN"));
    }
}
