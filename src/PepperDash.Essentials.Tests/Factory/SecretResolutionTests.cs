using FluentAssertions;
using Newtonsoft.Json.Linq;
using PepperDash.Core;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.Config;
using Xunit;
using CoreDeviceFactory = PepperDash.Essentials.Core.DeviceFactory;

namespace PepperDash.Essentials.Tests.Factory;

/// <summary>
/// Secret references in device properties are replaced before the factory method runs.
/// References nested in arrays must resolve the same way as references on objects.
/// </summary>
public class SecretResolutionTests
{
    private const string ProviderKey = "secret-resolution-tests";
    private const string SecretKey = "test-key";
    private const string SecretValue = "resolved-secret";

    static SecretResolutionTests()
    {
        SecretsManager.AddSecretProvider(ProviderKey, new MemorySecretProvider(ProviderKey), overwrite: true);
    }

    [Fact]
    public void DeviceFactory_resolves_a_secret_directly_under_properties()
    {
        var properties = ResolveWithDeviceFactory("""
            {
              "password": { "secret": { "provider": "secret-resolution-tests", "key": "test-key" } }
            }
            """);

        properties["password"]!.Value<string>().Should().Be(SecretValue);
    }

    [Fact]
    public void DeviceFactory_resolves_a_secret_in_a_nested_object()
    {
        var properties = ResolveWithDeviceFactory("""
            {
              "login": {
                "password": { "secret": { "provider": "secret-resolution-tests", "key": "test-key" } }
              }
            }
            """);

        properties["login"]!["password"]!.Value<string>().Should().Be(SecretValue);
    }

    [Fact]
    public void DeviceFactory_resolves_a_secret_inside_an_array()
    {
        var properties = ResolveWithDeviceFactory("""
            {
              "accounts": [
                { "username": "user", "password": { "secret": { "provider": "secret-resolution-tests", "key": "test-key" } } }
              ]
            }
            """);

        properties["accounts"]![0]!["password"]!.Value<string>().Should().Be(SecretValue);
    }

    [Fact]
    public void ProcessorExtensionDeviceFactory_resolves_a_secret_inside_an_array()
    {
        var type = UniqueType();
        JToken? seen = null;
        ProcessorExtensionDeviceFactory.AddFactoryForType(type, dc =>
        {
            seen = dc.Properties;
            return new Keyed(dc.Key);
        });

        var device = ProcessorExtensionDeviceFactory.GetExtensionDevice(Config(type, """
            {
              "accounts": [
                { "username": "user", "password": { "secret": { "provider": "secret-resolution-tests", "key": "test-key" } } }
              ]
            }
            """));

        device.Should().NotBeNull();
        seen.Should().NotBeNull();
        seen!["accounts"]![0]!["password"]!.Value<string>().Should().Be(SecretValue);
    }

    private static JObject ResolveWithDeviceFactory(string propertiesJson)
    {
        var type = UniqueType();
        JToken? seen = null;
        CoreDeviceFactory.AddFactoryForType(type, "secret resolution test", typeof(Keyed), dc =>
        {
            seen = dc.Properties;
            return new Keyed(dc.Key);
        });

        var device = CoreDeviceFactory.GetDevice(Config(type, propertiesJson));
        device.Should().NotBeNull();
        seen.Should().NotBeNull();
        return (JObject)seen!;
    }

    private static DeviceConfig Config(string type, string propertiesJson) => new()
    {
        Key = type,
        Name = type,
        Type = type,
        Properties = JObject.Parse(propertiesJson)
    };

    private static string UniqueType() => $"secret-resolution-{Guid.NewGuid():N}";

    private sealed class Keyed : IKeyed
    {
        public Keyed(string key) => Key = key;
        public string Key { get; }
    }

    private sealed class MemorySecretProvider : ISecretProvider
    {
        public MemorySecretProvider(string key) => Key = key;
        public string Key { get; }
        public string Description => "in-memory secrets for tests";
        public bool SetSecret(string key, object value) => true;
        public bool TestSecret(string key) => key == SecretKey;
        public ISecret GetSecret(string key) =>
            key == SecretKey ? new MemorySecret(this, key, SecretValue) : null!;
    }

    private sealed class MemorySecret : ISecret
    {
        public MemorySecret(ISecretProvider provider, string key, object value)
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
