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
    public void Defaults_are_direct_mode_and_port_443()
    {
        var config = new JObject { ["thingName"] = ThingName }.ToObject<IotPushConfig>()!;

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
            ""endpoint"": ""{Endpoint}"",
            ""certificate"": ""cert"",
            ""privateKey"": ""key"",
            ""rootCa"": ""ca""
        }}").ToObject<IotPushConfig>()!;

        config.ThingName.Should().Be(ThingName);
        config.IsDirectMode.Should().BeTrue();
        config.Endpoint.Should().Be(Endpoint);
        config.Certificate.Should().Be("cert");
        config.PrivateKey.Should().Be("key");
        config.RootCa.Should().Be("ca");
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
            ""coreCaFile"": ""iot/core-ca.pem"",
            ""certificate"": ""cert"",
            ""privateKey"": ""key""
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
    [InlineData(0)]
    [InlineData(65536)]
    public void Core_port_must_be_a_tcp_port(int port)
    {
        ViaCore("core-ca.pem", port).Validate().Should().ContainSingle(p => p.StartsWith($"corePort {port}"));
    }

    [Fact]
    public void Unknown_mode_is_refused()
    {
        var config = Direct();
        config.Mode = "discovery";

        config.Validate().Should().ContainSingle(p => p == "mode 'discovery' is not 'direct' or 'core'");
    }

    [Fact]
    public void Certificate_and_key_are_required_and_never_echoed()
    {
        var config = Direct();
        config.Certificate = "";
        config.PrivateKey = " ";

        var problems = config.Validate();

        problems.Should().HaveCount(2);
        problems.Should().Contain(p => p.StartsWith("certificate is empty"));
        problems.Should().Contain(p => p.StartsWith("privateKey is empty"));
    }

    [Fact]
    public void Problems_never_contain_secret_values()
    {
        var config = Direct(rootCa: CaPem);
        config.ThingName = "bad/thing";
        config.Endpoint = null!;

        foreach (var problem in config.Validate())
        {
            problem.Should().NotContain("BEGIN");
            problem.Should().NotContain(PrivateKeyPem.Split('\n')[1]);
        }
    }

    [Fact]
    public void Root_ca_is_optional_for_direct()
    {
        Direct(rootCa: null).Validate().Should().BeEmpty();
    }

    /// <summary>
    /// The device takes its certificate, key and root CA through Essentials' existing secret references: the device
    /// factory replaces each one with the stored value before the iotpush factory sees the properties.
    /// </summary>
    [Fact]
    public void Secret_references_are_replaced_by_the_store_values_before_the_device_is_built()
    {
        var provider = new MemorySecretProvider("iot-test-secrets");
        provider.SetSecret("iot.device.cert", CertificatePem);
        provider.SetSecret("iot.device.key", PrivateKeyPem);
        provider.SetSecret("iot.rootca", CaPem);
        SecretsManager.AddSecretProvider(provider.Key, provider);

        IotPushConfig? built = null;
        Core.DeviceFactory.AddFactoryForType("iotpush-secrets-test", "test", typeof(IotPushDevice), dc =>
        {
            built = dc.Properties.ToObject<IotPushConfig>();
            return null!;
        });

        JObject Ref(string key) => new() { ["secret"] = new JObject { ["provider"] = provider.Key, ["key"] = key } };
        var properties = new JObject
        {
            ["thingName"] = ThingName,
            ["mode"] = "direct",
            ["endpoint"] = Endpoint,
            ["certificate"] = Ref("iot.device.cert"),
            ["privateKey"] = Ref("iot.device.key"),
            ["rootCa"] = Ref("iot.rootca"),
        };
        var deviceConfig = new DeviceConfig { Key = "iot", Name = "AWS IoT", Type = "iotpush-secrets-test", Properties = properties };

        Core.DeviceFactory.GetDevice(deviceConfig);

        built.Should().NotBeNull();
        built!.Certificate.Should().Be(CertificatePem);
        built.PrivateKey.Should().Be(PrivateKeyPem);
        built.RootCa.Should().Be(CaPem);
        built.Validate().Should().BeEmpty();

        // The loaded config keeps the references, not the values.
        properties["privateKey"]!["secret"]!["key"]!.Value<string>().Should().Be("iot.device.key");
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

    private sealed class MemorySecretProvider : ISecretProvider
    {
        private readonly Dictionary<string, string> _values = new();

        public MemorySecretProvider(string key) => Key = key;

        public string Key { get; }
        public string Description => "test";

        public bool SetSecret(string key, object value)
        {
            _values[key] = (string)value;
            return true;
        }

        public ISecret GetSecret(string key) => _values.TryGetValue(key, out var v) ? new Secret(this, key, v) : null!;

        public bool TestSecret(string key) => _values.ContainsKey(key);

        private sealed class Secret : ISecret
        {
            public Secret(ISecretProvider provider, string key, object value)
            {
                Provider = provider;
                Key = key;
                Value = value;
            }

            public ISecretProvider Provider { get; }
            public string Key { get; }
            public object Value { get; }
        }
    }
}
