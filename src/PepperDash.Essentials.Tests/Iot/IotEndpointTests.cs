using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using FluentAssertions;
using MQTTnet;
using MQTTnet.Formatter;
using PepperDash.Essentials.Iot;
using Xunit;
using static PepperDash.Essentials.Tests.Iot.IotConnectionTest;

namespace PepperDash.Essentials.Tests.Iot;

public class IotEndpointTests
{
    [Fact]
    public void Direct_goes_to_the_endpoint_on_443_with_the_mqtt_alpn()
    {
        var endpoint = IotEndpoint.From(Direct());

        endpoint.Host.Should().Be(Endpoint);
        endpoint.Port.Should().Be(443);
        endpoint.Alpn.Should().Be("x-amzn-mqtt-ca");
        endpoint.Description.Should().Be($"direct {Endpoint}:443");
    }

    [Theory]
    [InlineData(443)]
    [InlineData(8883)]
    public void Core_goes_to_the_core_host_and_port_with_no_alpn(int port)
    {
        var endpoint = IotEndpoint.From(ViaCore("core-ca.pem", port));

        endpoint.Host.Should().Be(CoreHost);
        endpoint.Port.Should().Be(port);
        endpoint.Alpn.Should().BeNull();
        endpoint.Description.Should().Be($"core {CoreHost}:{port}");
    }

    [Fact]
    public void Direct_trusts_the_root_ca_from_the_store_when_given()
    {
        IotEndpoint.ServerCaPem(Direct(), CaPem, null!).Should().Be(CaPem);
    }

    [Fact]
    public void Direct_without_a_root_ca_uses_the_processor_trust_store()
    {
        IotEndpoint.ServerCaPem(Direct(), null, null!).Should().BeNull();
    }

    [Fact]
    public void Core_reads_the_ca_file_relative_to_the_program_folder()
    {
        using var folder = new TempFolder();
        folder.Write("iot/core-ca.pem", CaPem);

        IotEndpoint.ServerCaPem(ViaCore("iot/core-ca.pem"), CaPem + "ignored", folder.Path).Should().Be(CaPem);
    }

    [Fact]
    public void Core_reads_a_rooted_ca_file_as_is()
    {
        using var folder = new TempFolder();
        var path = folder.Write("core-ca.pem", CaPem);

        IotEndpoint.ServerCaPem(ViaCore(path), null, "/somewhere/else").Should().Be(CaPem);
    }

    [Fact]
    public void Core_with_a_missing_ca_file_fails_with_the_path()
    {
        using var folder = new TempFolder();

        var act = () => IotEndpoint.ServerCaPem(ViaCore("missing.pem"), null, folder.Path);

        act.Should().Throw<InvalidOperationException>().WithMessage($"core CA file not found: {Path.Combine(folder.Path, "missing.pem")}");
    }

    [Fact]
    public void Client_id_is_the_thing_name_and_protocol_is_mqtt_3_1_1_with_a_persistent_session()
    {
        using var cert = IotMqttConnection.LoadClientCertificate(CertificatePem, PrivateKeyPem);

        var options = MqttNetClient.BuildOptions(new IotConnectOptions
        {
            Endpoint = IotEndpoint.From(Direct()),
            ClientId = ThingName,
            ClientCertificate = cert,
        });

        options.ClientId.Should().Be(ThingName);
        options.ProtocolVersion.Should().Be(MqttProtocolVersion.V311);
        options.CleanSession.Should().BeFalse();
        options.KeepAlivePeriod.Should().Be(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public void Direct_options_use_tls_1_2_the_device_certificate_and_the_alpn()
    {
        using var cert = IotMqttConnection.LoadClientCertificate(CertificatePem, PrivateKeyPem);

        var options = MqttNetClient.BuildOptions(new IotConnectOptions
        {
            Endpoint = IotEndpoint.From(Direct()),
            ClientId = ThingName,
            ClientCertificate = cert,
            ServerCaPem = CaPem,
        });

        var tcp = options.ChannelOptions.Should().BeOfType<MqttClientTcpOptions>().Subject;
        tcp.RemoteEndpoint.Should().BeOfType<DnsEndPoint>().Which.Should().Match<DnsEndPoint>(e => e.Host == Endpoint && e.Port == 443);
        tcp.TlsOptions.UseTls.Should().BeTrue();
        tcp.TlsOptions.SslProtocol.Should().Be(SslProtocols.Tls12);
        tcp.TlsOptions.ApplicationProtocols.Should().Equal(new SslApplicationProtocol("x-amzn-mqtt-ca"));
        tcp.TlsOptions.ClientCertificatesProvider.GetCertificates().Cast<System.Security.Cryptography.X509Certificates.X509Certificate>()
            .Should().ContainSingle().Which.Subject.Should().Be("CN=device");
        tcp.TlsOptions.TrustChain.Should().ContainSingle();
    }

    [Fact]
    public void Core_options_have_no_alpn_and_trust_the_core_ca()
    {
        using var cert = IotMqttConnection.LoadClientCertificate(CertificatePem, PrivateKeyPem);

        var options = MqttNetClient.BuildOptions(new IotConnectOptions
        {
            Endpoint = IotEndpoint.From(ViaCore("core-ca.pem", 8883)),
            ClientId = ThingName,
            ClientCertificate = cert,
            ServerCaPem = CaPem,
        });

        var tcp = (MqttClientTcpOptions)options.ChannelOptions;
        tcp.RemoteEndpoint.Should().BeOfType<DnsEndPoint>().Which.Port.Should().Be(8883);
        tcp.TlsOptions.ApplicationProtocols.Should().BeNullOrEmpty();
        tcp.TlsOptions.TrustChain.Should().ContainSingle();
    }

    [Fact]
    public void Options_without_a_server_ca_use_the_trust_store()
    {
        using var cert = IotMqttConnection.LoadClientCertificate(CertificatePem, PrivateKeyPem);

        var options = MqttNetClient.BuildOptions(new IotConnectOptions
        {
            Endpoint = IotEndpoint.From(Direct()),
            ClientId = ThingName,
            ClientCertificate = cert,
        });

        ((MqttClientTcpOptions)options.ChannelOptions).TlsOptions.TrustChain.Should().BeNullOrEmpty();
    }

    [Fact]
    public void Device_certificate_and_pkcs1_key_load_as_one_certificate_with_its_key()
    {
        using var cert = IotMqttConnection.LoadClientCertificate(CertificatePem, PrivateKeyPem);

        cert.HasPrivateKey.Should().BeTrue();
        cert.Subject.Should().Be("CN=device");
    }

    [Fact]
    public void An_unreadable_key_fails_without_echoing_it()
    {
        const string garbage = "-----BEGIN RSA PRIVATE KEY-----\nnot-a-key-SECRETVALUE\n-----END RSA PRIVATE KEY-----";

        var act = () => IotMqttConnection.LoadClientCertificate(CertificatePem, garbage);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().StartWith("device certificate or private key cannot be read as PEM")
            .And.NotContain("SECRETVALUE");
    }
}
