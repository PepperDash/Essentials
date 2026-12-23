using System.Collections.Concurrent;
using FluentAssertions;
using PepperDash.Core.Abstractions;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Iot;
using Xunit;
using static PepperDash.Essentials.Tests.Iot.IotConnectionTest;

namespace PepperDash.Essentials.Tests.Iot;

/// <summary>
/// The key comes only from the encrypted secret store; the certificate and root CA from their files in the program's
/// iot folder first, then the store, under fixed names. When the certificate or key is missing or unreadable, nothing
/// connects, and no message carries a secret value.
/// </summary>
public class IotCredentialsTests
{
    private static string KeyLine => PrivateKeyPem.Split('\n')[1];
    private static string CertLine => CertificatePem.Split('\n')[1];

    [Fact]
    public void TheKeysAreFixed_InTheEncryptedStore()
    {
        IotCredentials.ProviderKey.Should().Be("CrestronSecureSecrets");
        IotCredentials.CertificateKey.Should().Be("iot.device.cert");
        IotCredentials.PrivateKeyKey.Should().Be("iot.device.key");
        IotCredentials.RootCaKey.Should().Be("iot.rootca");
    }

    [Fact]
    public void ReadsTheCertificateKeyAndRootCa()
    {
        var credentials = IotCredentials.Read(new Secrets(rootCa: CaPem).Read, out var problems);

        problems.Should().BeEmpty();
        credentials!.CertificatePem.Should().Be(CertificatePem);
        credentials.PrivateKeyPem.Should().Be(PrivateKeyPem);
        credentials.RootCaPem.Should().Be(CaPem);
    }

    [Fact]
    public void WithNoRootCa_TheTrustStoreIsUsed()
    {
        var credentials = IotCredentials.Read(new Secrets().Read, out var problems);

        problems.Should().BeEmpty();
        credentials!.RootCaPem.Should().BeNull();
    }

    [Theory]
    [InlineData("iot.device.cert")]
    [InlineData("iot.device.key")]
    public void AMissingCertificateOrKey_IsAProblemNamingTheKey(string missing)
    {
        var store = new Secrets(rootCa: CaPem);
        store.Values[missing] = null;

        var credentials = IotCredentials.Read(store.Read, out var problems);

        credentials.Should().BeNull();
        problems.Should().ContainSingle().Which.Should().StartWith($"{missing} is not in the CrestronSecureSecrets store");
    }

    [Fact]
    public void AStoreThatIsNotAvailable_IsAProblem()
    {
        var credentials = IotCredentials.Read(
            key => throw new InvalidOperationException("the CrestronSecureSecrets store is not available on this processor"),
            out var problems);

        credentials.Should().BeNull();
        problems.Should().Contain(p => p.Contains("not available"));
    }

    [Fact]
    public void AnUnreadableCertificateOrRootCa_IsAProblemThatDoesNotEchoIt()
    {
        var store = new Secrets(rootCa: "-----BEGIN CERTIFICATE-----\nnot base64\n-----END CERTIFICATE-----");
        store.Values["iot.device.key"] = PrivateKeyPem.Replace(KeyLine, "AAAA");

        var credentials = IotCredentials.Read(store.Read, out var problems);

        credentials.Should().BeNull();
        problems.Should().HaveCount(2);
        problems.Should().OnlyContain(p => !p.Contains("BEGIN") && !p.Contains(KeyLine) && !p.Contains(CertLine));
    }

    [Fact]
    public void TheFileNamesAreFixed_InTheProgramsIotFolder()
    {
        IotCredentials.FolderName.Should().Be("iot");
        IotCredentials.CertificateFile.Should().Be("device.pem.crt");
        IotCredentials.RootCaFile.Should().Be("AmazonRootCA1.pem");
        IotCredentials.CertificateFolder("/user/program1/").Should().Be(Path.Combine("/user/program1/", "iot"));
        IotCredentials.CertificateFolder(null!).Should().BeNull();
    }

    /// <summary>
    /// The store holds a matching certificate and key; the folder holds a certificate for another key. The pair is
    /// refused naming the file: the file was used, the store's certificate was not read.
    /// </summary>
    [Fact]
    public void TheFiles_AreReadBeforeTheStore()
    {
        using var folder = new TempFolder();
        var (otherCert, _) = MakeCertificate("device from file");
        var certPath = folder.Write("device.pem.crt", otherCert);
        folder.Write("AmazonRootCA1.pem", CaPem);
        var store = new Secrets(rootCa: CaPem);

        var credentials = IotCredentials.Read(store.Read, folder.Path, out var problems);

        credentials.Should().BeNull();
        problems.Should().ContainSingle().Which.Should().StartWith($"{certPath} and iot.device.key:");
        store.Reads.Should().Equal("iot.device.key");
    }

    [Fact]
    public void FilesThatMatchTheStoredKey_AreUsed_AndTheirPathsAreTheSources()
    {
        using var folder = new TempFolder();
        var certPath = folder.Write("device.pem.crt", CertificatePem);
        var rootPath = folder.Write("AmazonRootCA1.pem", CaPem);
        var store = new Secrets();
        store.Values.Remove("iot.device.cert");

        var credentials = IotCredentials.Read(store.Read, folder.Path, out var problems);

        problems.Should().BeEmpty();
        credentials!.CertificatePem.Should().Be(CertificatePem);
        credentials.RootCaPem.Should().Be(CaPem);
        credentials.CertificateSource.Should().Be(certPath);
        credentials.RootCaSource.Should().Be(rootPath);
        store.Reads.Should().Equal("iot.device.key");
    }

    [Fact]
    public void WithNoFiles_TheStoreIsUsed()
    {
        using var folder = new TempFolder();
        var store = new Secrets(rootCa: CaPem);

        var credentials = IotCredentials.Read(store.Read, folder.Path, out var problems);

        problems.Should().BeEmpty();
        credentials!.CertificateSource.Should().Be("the CrestronSecureSecrets store");
        credentials.RootCaSource.Should().Be("the CrestronSecureSecrets store");
        store.Reads.Should().Equal("iot.device.cert", "iot.device.key", "iot.rootca");
    }

    [Fact]
    public void WithNoRootCaAnywhere_TheSourceIsTheTrustStore()
    {
        using var folder = new TempFolder();

        var credentials = IotCredentials.Read(new Secrets().Read, folder.Path, out _);

        credentials!.RootCaPem.Should().BeNull();
        credentials.RootCaSource.Should().Be("the processor's trust store");
    }

    [Fact]
    public void AKeyFileInTheFolder_IsNeverRead()
    {
        using var folder = new TempFolder();
        folder.Write("device.pem.crt", CertificatePem);
        folder.Write("private.pem.key", PrivateKeyPem);
        folder.Write("iot.device.key", PrivateKeyPem);
        var store = new Secrets();
        store.Values.Remove("iot.device.key");

        var credentials = IotCredentials.Read(store.Read, folder.Path, out var problems);

        credentials.Should().BeNull();
        problems.Should().ContainSingle().Which.Should().StartWith("iot.device.key is not in the CrestronSecureSecrets store");
    }

    [Fact]
    public void AnEmptyFile_IsAProblem_AndTheStoreIsNotUsedInItsPlace()
    {
        using var folder = new TempFolder();
        var certPath = folder.Write("device.pem.crt", "  ");
        var store = new Secrets();

        var credentials = IotCredentials.Read(store.Read, folder.Path, out var problems);

        credentials.Should().BeNull();
        problems.Should().ContainSingle().Which.Should().Be($"{certPath} is empty");
        store.Reads.Should().NotContain("iot.device.cert");
    }

    [Fact]
    public void AMissingCertificate_NamesTheFileAndTheKey()
    {
        using var folder = new TempFolder();
        var store = new Secrets();
        store.Values.Remove("iot.device.cert");

        IotCredentials.Read(store.Read, folder.Path, out var problems);

        problems.Should().ContainSingle().Which.Should().Be(
            $"iot.device.cert is not in the CrestronSecureSecrets store and there is no {Path.Combine(folder.Path, "device.pem.crt")}: " +
            "load it with essentials-devtools, then run iotreload");
    }

    [Fact]
    public void TheDefaultReader_UsesTheCrestronSecureSecretsProvider()
    {
        var provider = TestSecureStore.Provider;
        provider.SetSecret("iot.device.cert", CertificatePem);

        IotCredentials.ReadFromSecureStore("iot.device.cert").Should().Be(CertificatePem);
        IotCredentials.ReadFromSecureStore("iot.not-there").Should().BeNull();
    }

    /// <summary>One in-memory provider registered as CrestronSecureSecrets for this test assembly.</summary>
    private static class TestSecureStore
    {
        public static readonly MemorySecretProvider Provider = Register();

        private static MemorySecretProvider Register()
        {
            var provider = new MemorySecretProvider(IotCredentials.ProviderKey);
            SecretsManager.AddSecretProvider(provider.Key, provider);
            return (MemorySecretProvider)SecretsManager.GetSecretProviderByKey(provider.Key);
        }
    }

    internal sealed class MemorySecretProvider : ISecretProvider
    {
        private readonly ConcurrentDictionary<string, string> _values = new();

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

/// <summary>
/// <c>iotreload</c>: re-reads the store and reconnects with what it holds now; stays disconnected when the certificate
/// or key is gone. Its answer never holds a secret value.
/// </summary>
public class IotReloadTests : IDisposable
{
    private readonly FakeBroker _broker = new();
    private readonly Secrets _store = new(rootCa: CaPem);
    private readonly IotNativeDevice _device;

    public IotReloadTests()
    {
        _device = new IotNativeDevice("iot", "AWS IoT", Direct(), () => null!, _broker.Create,
            (d, t) => Task.CompletedTask, _store.Read);
    }

    public void Dispose() => _device.StopConnection();

    [Fact]
    public void TheCommandIsAdded_AtAdministratorLevel()
    {
        TestInitializer.Console.HasCommand("iotreload").Should().BeTrue();
        TestInitializer.Console.AccessLevelOf("iotreload").Should().Be(ConsoleAccessLevel.AccessAdministrator);
    }

    [Fact]
    public void AtStart_NothingConnectsWhenTheStoreHasNoCertificate()
    {
        _store.Values.Remove("iot.device.cert");

        _device.StartConnection().Should().BeFalse();

        Thread.Sleep(50);
        _broker.Attempts.Should().BeEmpty();
    }

    [Fact]
    public void Reload_ReadsTheStoreAgainAndReconnectsWithTheNewCertificate()
    {
        _broker.Succeed(2);
        _device.StartConnection().Should().BeTrue();
        WaitUntil(() => _device.IsConnected, "connect");
        var first = _broker.Latest;

        var (newCert, newKey) = MakeCertificate("device renewed");
        _store.Values["iot.device.cert"] = newCert;
        _store.Values["iot.device.key"] = newKey;

        var answer = _device.Reload();

        WaitUntil(() => _broker.Clients.Count == 2 && _device.IsConnected, "reconnect");
        first.DisconnectCalled.Should().BeTrue();
        _broker.Attempts.Last().ClientCertificate.Subject.Should().Be("CN=device renewed");
        answer.Should().StartWith("IoT: certificate and key re-read (key from the CrestronSecureSecrets store; " +
            "certificate from the CrestronSecureSecrets store");
        answer.Should().NotContain("BEGIN");
    }

    [Fact]
    public void Reload_WithTheKeyGone_DisconnectsAndStaysDisconnected()
    {
        _broker.Succeed(2);
        _device.StartConnection();
        WaitUntil(() => _device.IsConnected, "connect");

        _store.Values["iot.device.key"] = null;
        var answer = _device.Reload();

        _device.IsConnected.Should().BeFalse();
        Thread.Sleep(50);
        _broker.Clients.Should().ContainSingle();
        answer.Should().StartWith("IoT: not connecting.").And.Contain("iot.device.key is not in the CrestronSecureSecrets store");
    }

    [Fact]
    public void Reload_NeverPrintsASecretValue()
    {
        _store.Values["iot.device.key"] = "-----BEGIN RSA PRIVATE KEY-----\nc2VjcmV0\n-----END RSA PRIVATE KEY-----";

        var answer = _device.Reload();

        answer.Should().NotContain("c2VjcmV0").And.NotContain("BEGIN")
            .And.NotContain(CertificatePem.Split('\n')[1]);
    }
}

/// <summary>
/// <c>iotstatus</c>: mode, connection state, thing name, enabled features and counters; never a secret.
/// </summary>
public class IotStatusTests : IDisposable
{
    private readonly FakeBroker _broker = new();
    private readonly List<IotNativeDevice> _devices = new();

    private IotNativeDevice Make(IotNativeConfig config)
    {
        var device = new IotNativeDevice("iot", "AWS IoT", config, () => null!, _broker.Create,
            (d, t) => Task.CompletedTask, new Secrets(rootCa: CaPem).Read);
        _devices.Add(device);
        return device;
    }

    public void Dispose()
    {
        foreach (var device in _devices) device.StopConnection();
    }

    [Fact]
    public void TheCommandIsAdded()
    {
        Make(Direct());

        TestInitializer.Console.HasCommand("iotstatus").Should().BeTrue();
        TestInitializer.Console.AccessLevelOf("iotstatus").Should().Be(ConsoleAccessLevel.AccessOperator);
    }

    [Fact]
    public void ShowsModeConnectionThingFeaturesAndCounters_AndNoSecret()
    {
        var config = Direct();
        config.Features = new Dictionary<string, IotFeatureSettings> { ["no-such-feature"] = new() };
        var device = Make(config);

        var before = device.Status();
        _broker.Succeed();
        device.StartConnection();
        WaitUntil(() => device.IsConnected, "connect");
        var after = device.Status();

        before.Should().Contain("Mode:        direct").And.Contain("Connection:  not connecting")
            .And.Contain($"Endpoint:    {Endpoint}:443")
            .And.Contain($"Thing:       {ThingName}").And.Contain("Credentials: no ").And.Contain("Features:    none")
            .And.Contain("Events dropped offline:    0");
        after.Should().Contain("Connection:  connected").And.Contain("Connections made:          1")
            .And.Contain($"Endpoint:    {Endpoint}:443").And.Contain("Credentials: yes ");
        foreach (var text in new[] { before, after })
        {
            text.Should().NotContain("BEGIN").And.NotContain(PrivateKeyPem.Split('\n')[1])
                .And.NotContain(CertificatePem.Split('\n')[1]).And.NotContain(CaPem.Split('\n')[1]);
        }
    }

    [Fact]
    public void ShowsTheCoreHostAndPort()
    {
        var device = Make(ViaCore("iot/core-ca.pem", 8883));

        device.Status().Should().Contain($"Endpoint:    {CoreHost}:8883");
    }

    [Fact]
    public void WhenTheCertificateOrKeyIsMissing_CredentialsSaysNo_WithoutAValue()
    {
        var store = new Secrets(rootCa: CaPem);
        store.Values.Remove("iot.device.key");
        var device = new IotNativeDevice("iot", "AWS IoT", Direct(), () => null!, _broker.Create,
            (d, t) => Task.CompletedTask, store.Read);
        _devices.Add(device);

        device.StartConnection().Should().BeFalse();

        var status = device.Status();
        status.Should().Contain("Credentials: no ").And.NotContain("BEGIN").And.NotContain(CertificatePem.Split('\n')[1]);
    }

    [Fact]
    public void ShowsWhereTheCertificateAndRootCaCameFrom()
    {
        using var folder = new TempFolder();
        var certPath = folder.Write(Path.Combine("iot", "device.pem.crt"), CertificatePem);
        var device = new IotNativeDevice("iot", "AWS IoT", Direct(), () => folder.Path, _broker.Create,
            (d, t) => Task.CompletedTask, new Secrets(rootCa: CaPem).Read);
        _devices.Add(device);
        _broker.Succeed();

        device.StartConnection().Should().BeTrue();

        device.Status().Should().Contain($"Credentials: yes (key from the CrestronSecureSecrets store; certificate from {certPath}; " +
            "root CA from the CrestronSecureSecrets store)");
    }

    [Fact]
    public void WhenTheConfigCannotBeUsed_TheEndpointSaysSo()
    {
        var config = Direct();
        config.Endpoint = null!;

        Make(config).Status().Should().Contain("Endpoint:    not set: the iotnative config cannot be used");
    }

    [Fact]
    public void WhenIotIsOff_SaysSo()
    {
        var config = Direct();
        config.Enabled = false;

        Make(config).Status().Should().Contain("IoT is off");
    }
}
