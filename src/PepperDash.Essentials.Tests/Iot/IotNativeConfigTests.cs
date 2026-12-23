using FluentAssertions;
using Newtonsoft.Json.Linq;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.Config;
using PepperDash.Essentials.Iot;
using Xunit;
using static PepperDash.Essentials.Tests.Iot.IotConnectionTest;

namespace PepperDash.Essentials.Tests.Iot;

public class IotNativeConfigTests
{
    [Fact]
    public void Defaults_are_enabled_no_features_direct_mode_and_port_443()
    {
        var config = new JObject { ["thingName"] = ThingName }.ToObject<IotNativeConfig>()!;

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
        }}").ToObject<IotNativeConfig>()!;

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
        }}").ToObject<IotNativeConfig>()!;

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
    public void Unknown_mode_is_refused_naming_the_three_modes()
    {
        var config = Direct();
        config.Mode = "not-a-mode";

        config.Validate().Should().ContainSingle(p => p == "mode 'not-a-mode' is not 'direct', 'discovery' or 'core'");
        config.ModeName.Should().BeNull();
    }

    [Fact]
    public void Parses_a_discovery_config()
    {
        var config = JObject.Parse($@"{{
            ""thingName"": ""{ThingName}"",
            ""mode"": ""Discovery"",
            ""region"": ""us-east-1""
        }}").ToObject<IotNativeConfig>()!;

        config.IsDiscoveryMode.Should().BeTrue();
        config.IsDirectMode.Should().BeFalse();
        config.IsCoreMode.Should().BeFalse();
        config.ModeName.Should().Be("discovery");
        config.Region.Should().Be("us-east-1");
        config.Validate().Should().BeEmpty("discovery needs no endpoint, coreHost or coreCaFile");
    }

    [Theory]
    [InlineData("us-east-1")]
    [InlineData("eu-west-2")]
    [InlineData("ap-southeast-2")]
    [InlineData("us-gov-west-1")]
    public void Discovery_takes_an_aws_region(string region)
    {
        var config = ViaDiscovery();
        config.Region = region;

        config.Validate().Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("us-east")]
    [InlineData("US-EAST-1")]
    [InlineData(" us-east-1")]
    [InlineData("greengrass-ats.iot.us-east-1.amazonaws.com")]
    public void Discovery_needs_a_region(string? region)
    {
        var config = ViaDiscovery();
        config.Region = region!;

        config.Validate().Should().ContainSingle(p =>
            p == "mode discovery needs region: the AWS region of the account the thing is in, e.g. us-east-1");
    }

    [Fact]
    public void Each_mode_name_is_reported_in_lower_case()
    {
        Direct().ModeName.Should().Be("direct");
        ViaDiscovery().ModeName.Should().Be("discovery");
        ViaCore("core-ca.pem").ModeName.Should().Be("core");
    }

    [Fact]
    public void A_discovery_config_has_no_fixed_endpoint()
    {
        var act = () => IotEndpoint.From(ViaDiscovery());

        act.Should().Throw<InvalidOperationException>().WithMessage("mode discovery has no fixed endpoint*");
    }

    [Fact]
    public void Config_has_no_certificate_key_or_root_ca_setting()
    {
        var names = typeof(IotNativeConfig).GetProperties()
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

        var device = new IotNativeDevice("iot", "AWS IoT", properties.ToObject<IotNativeConfig>()!, () => null!,
            broker.Create, (d, t) => Task.CompletedTask, emptyStore.Read);

        device.StartConnection().Should().BeFalse();
        Thread.Sleep(50);
        broker.Attempts.Should().BeEmpty();
        emptyStore.Reads.Should().BeEquivalentTo("iot.device.cert", "iot.device.key", "iot.rootca");
    }

    [Fact]
    public void Parses_enabled_and_the_features_with_their_devices()
    {
        var config = JObject.Parse(@"{ ""enabled"": false, ""features"": {
            ""comm-status"": { ""devices"": [ ""display-1"", ""codec-1"" ] },
            ""rating"": { ""devices"": [ ""room-1"" ] },
            ""debug-level"": {} } }").ToObject<IotNativeConfig>()!;

        config.Enabled.Should().BeFalse();
        config.FeatureNames().Should().Equal("comm-status", "rating", "debug-level");
        config.DevicesFor("comm-status").Should().Equal("display-1", "codec-1");
        config.DevicesFor("rating").Should().Equal("room-1");
        config.DevicesFor("debug-level").Should().BeEmpty();
        config.DevicesFor("help").Should().BeEmpty();
        config.ListsDevice("comm-status", "DISPLAY-1").Should().BeTrue("device keys are matched with case ignored");
        config.ListsDevice("rating", "display-1").Should().BeFalse();
    }

    [Fact]
    public void Factory_builds_a_disabled_iotnative_device_from_enabled_false_alone()
    {
        var device = new IotNativeDeviceFactory().BuildDevice(new DeviceConfig
        {
            Key = "iot",
            Name = "AWS IoT",
            Type = "iotnative",
            Properties = JObject.Parse(@"{ ""enabled"": false }"),
        });

        device.Should().BeOfType<IotNativeDevice>().Which.Enabled.Should().BeFalse();
    }

    [Fact]
    public void Factory_builds_the_iotnative_device_from_properties()
    {
        var factory = new IotNativeDeviceFactory();
        factory.TypeNames.Should().Equal("iotnative");

        var device = factory.BuildDevice(new DeviceConfig
        {
            Key = "iot",
            Name = "AWS IoT",
            Type = "iotnative",
            Properties = JObject.FromObject(Direct()),
        });

        device.Should().BeOfType<IotNativeDevice>();
        var iot = (IotNativeDevice)device;
        iot.Key.Should().Be("iot");
        iot.ThingName.Should().Be(ThingName);
        iot.IsConnected.Should().BeFalse();
        iot.Should().BeAssignableTo<Core.DeviceTypeInterfaces.IIotNativeController>();
    }

    private const string PemBody = "c2VjcmV0LWtleS1ib2R5";
    private const string Pem = "-----BEGIN RSA PRIVATE KEY-----\n" + PemBody + "\n-----END RSA PRIVATE KEY-----";

    private static IotNativeConfig Parse(JObject properties) => properties.ToObject<IotNativeConfig>()!;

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
        json["features"] = new JObject { ["comm-status"] = new JObject { ["devices"] = new JArray("display-1", Pem) } };
        json["extra"] = new JObject { ["nested"] = new JArray(new JObject { ["pem"] = Pem }) };
        json["settings"] = new JObject { ["rootCA"] = new JObject { ["file"] = "ca.pem" } };

        var problems = Parse(json).Validate();

        problems.Select(p => p.Split(' ')[0]).Should().BeEquivalentTo("features.comm-status.devices[1]", "extra.nested[0].pem", "settings.rootCA");
        problems.Should().AllSatisfy(p => p.Should().NotContain(PemBody));
    }

    [Fact]
    public void A_pem_value_or_credential_property_under_a_feature_is_a_config_error_naming_its_path()
    {
        var json = DirectJson();
        json["features"] = new JObject
        {
            ["rating"] = new JObject { ["devices"] = new JArray("room-1"), ["privateKey"] = "x" },
            [Pem] = new JObject(),
        };

        var problems = Parse(json).Validate();

        problems.Select(p => p.Split(' ')[0]).Should().BeEquivalentTo("features.rating.privateKey", "features");
        problems.Should().AllSatisfy(p => p.Should().NotContain(PemBody));
    }

    [Fact]
    public void The_comm_status_devices_are_read_in_order()
    {
        var json = DirectJson();
        json["features"] = new JObject { ["comm-status"] = new JObject { ["devices"] = new JArray("display-1", "codec-1") } };

        var config = Parse(json);

        config.DevicesFor("comm-status").Should().Equal("display-1", "codec-1");
        config.Validate().Should().BeEmpty();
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
/// A certificate or key left in the iotnative config stops the connection until it is removed, and is never logged.
/// </summary>
public class IotConfigCertificateTests : IDisposable
{
    private readonly FakeBroker _broker = new();
    private readonly List<IotNativeDevice> _devices = new();

    public void Dispose()
    {
        foreach (var device in _devices) device.StopConnection();
    }

    private IotNativeDevice Build(JObject properties)
    {
        var device = new IotNativeDevice("iot", "AWS IoT", properties.ToObject<IotNativeConfig>()!, () => null!,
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
        status.Should().Contain("Thing:       not shown: the iotnative config holds a certificate or key")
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
/// A key pasted into the iotnative config never reaches the log, even from the subscriptions made before any connection.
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
    private IotNativeDevice? _device;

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
        properties["features"] = new JObject { ["rating"] = new JObject { ["devices"] = new JArray("room-1") } };

        _device = new IotNativeDevice("iot", "AWS IoT", properties.ToObject<IotNativeConfig>()!, () => null!,
            new FakeBroker().Create, (d, t) => Task.CompletedTask, new Secrets(rootCa: CaPem).Read);
        _device.StartConnection().Should().BeFalse();
        _device.Status();

        var body = PrivateKeyPem.Split('\n')[1];
        var rendered = _log.Events.Select(e => e.RenderMessage() + " " + e.Exception).ToList();
        rendered.Should().Contain(line => line.Contains("thingName holds a certificate or key"));
        rendered.Should().AllSatisfy(line => line.Should().NotContain(body).And.NotContain("BEGIN"));
    }
}
