using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;
using FluentAssertions;
using MQTTnet;
using PepperDash.Essentials.Iot;
using Xunit;
using static PepperDash.Essentials.Tests.Iot.IotConnectionTest;

namespace PepperDash.Essentials.Tests.Iot;

/// <summary>
/// Reading a Greengrass discovery answer: the core endpoints in order, each with its group's CA(s).
/// </summary>
public class IotDiscoveryParseTests
{
    [Fact]
    public void The_request_goes_to_the_regions_discovery_api_on_443_with_the_http_alpn()
    {
        IotDiscovery.Host("us-east-1").Should().Be("greengrass-ats.iot.us-east-1.amazonaws.com");
        IotDiscovery.Path(ThingName).Should().Be($"/greengrass/discover/thing/{ThingName}");
        IotDiscovery.Port.Should().Be(443);
        IotDiscovery.Alpn.Should().Be("x-amzn-http-ca");
    }

    [Fact]
    public void One_core_with_one_endpoint_and_one_ca()
    {
        var endpoints = IotDiscovery.Parse(DiscoveryResponse((new[] { CoreCaPem }, new[] { ("192.0.2.10", (object)8883) })), out var skipped);

        skipped.Should().BeEmpty();
        var endpoint = endpoints.Should().ContainSingle().Subject;
        endpoint.Host.Should().Be("192.0.2.10");
        endpoint.Port.Should().Be(8883);
        endpoint.Alpn.Should().BeNull();
        endpoint.Mode.Should().Be("discovery");
        endpoint.Description.Should().Be("discovery 192.0.2.10:8883");
        endpoint.DiscoveredCaPem.Should().Be(CoreCaPem.Trim());
        endpoint.DiscoveredCaCount.Should().Be(1);
    }

    [Fact]
    public void A_core_with_several_endpoints_and_several_cas_keeps_the_order_and_trusts_every_ca()
    {
        var json = DiscoveryResponse((new[] { CoreCaPem, CoreCa2Pem },
            new[] { ("192.0.2.10", (object)8883), ("core.example.com", (object)8883), ("192.0.2.11", (object)443) }));

        var endpoints = IotDiscovery.Parse(json, out _);

        endpoints.Select(e => $"{e.Host}:{e.Port}").Should().Equal("192.0.2.10:8883", "core.example.com:8883", "192.0.2.11:443");
        endpoints.Should().OnlyContain(e => e.DiscoveredCaCount == 2);
        var trusted = new X509Certificate2Collection();
        trusted.ImportFromPem(endpoints[0].DiscoveredCaPem);
        trusted.Select(c => c.Subject).Should().Equal("CN=core ca one", "CN=core ca two");
    }

    [Fact]
    public void Several_groups_each_keep_their_own_ca()
    {
        var json = DiscoveryResponse(
            (new[] { CoreCaPem }, new[] { ("192.0.2.10", (object)8883) }),
            (new[] { CoreCa2Pem }, new[] { ("192.0.2.20", (object)8883) }));

        var endpoints = IotDiscovery.Parse(json, out _);

        endpoints.Select(e => e.Host).Should().Equal("192.0.2.10", "192.0.2.20");
        endpoints[0].DiscoveredCaPem.Should().Be(CoreCaPem.Trim());
        endpoints[1].DiscoveredCaPem.Should().Be(CoreCa2Pem.Trim());
    }

    [Fact]
    public void A_port_given_as_text_is_read()
    {
        var endpoints = IotDiscovery.Parse(DiscoveryResponse((new[] { CoreCaPem }, new[] { ("192.0.2.10", (object)"8883") })), out _);

        endpoints.Single().Port.Should().Be(8883);
    }

    [Fact]
    public void Unusable_entries_are_skipped_with_a_note()
    {
        var json = DiscoveryResponse((new[] { CoreCaPem }, new[]
        {
            ("", (object)8883), ("192.0.2.10", (object)0), ("192.0.2.10", (object)70000), ("192.0.2.10", (object)"x"),
            ("192.0.2.12", (object)8883),
        }));

        var endpoints = IotDiscovery.Parse(json, out var skipped);

        endpoints.Should().ContainSingle().Which.Host.Should().Be("192.0.2.12");
        skipped.Should().HaveCount(4).And.OnlyContain(n => n.Contains("not a usable host and port"));
    }

    [Fact]
    public void A_group_with_no_readable_ca_is_not_used()
    {
        var json = DiscoveryResponse(
            (new[] { "-----BEGIN CERTIFICATE-----\nnot base64\n-----END CERTIFICATE-----" }, new[] { ("192.0.2.10", (object)8883) }),
            (new[] { CoreCaPem }, new[] { ("192.0.2.20", (object)8883) }));

        var endpoints = IotDiscovery.Parse(json, out var skipped);

        endpoints.Should().ContainSingle().Which.Host.Should().Be("192.0.2.20");
        skipped.Should().Contain(n => n.Contains("cannot be read as a PEM certificate"))
            .And.Contain(n => n.Contains("no usable CA"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData(@"{ ""GGGroups"": [] }")]
    [InlineData(@"{ ""GGGroups"": [ { ""GGGroupId"": ""g"", ""Cores"": [ { ""thingArn"": ""a"", ""Connectivity"": [] } ], ""CAs"": [] } ] }")]
    public void No_usable_endpoint_is_an_error_that_says_what_to_check(string json)
    {
        var act = () => IotDiscovery.Parse(json, out _);

        act.Should().Throw<InvalidOperationException>().WithMessage("discovery returned no core endpoint with a CA*");
    }

    [Fact]
    public void An_answer_that_is_not_json_is_an_error()
    {
        var act = () => IotDiscovery.Parse("<html>", out _);

        act.Should().Throw<InvalidOperationException>().WithMessage("discovery response is not JSON*");
    }

    [Fact]
    public void A_200_answer_gives_its_body()
    {
        IotDiscoveryHttpClient.Body("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n\r\n{\"GGGroups\":[]}")
            .Should().Be("{\"GGGroups\":[]}");
    }

    [Fact]
    public void A_chunked_answer_is_put_back_together()
    {
        IotDiscoveryHttpClient.Body("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\n{\"a\":\r\n2\r\n1}\r\n0\r\n\r\n")
            .Should().Be("{\"a\":1}");
    }

    [Fact]
    public void Any_other_status_is_an_error_naming_it()
    {
        var act = () => IotDiscoveryHttpClient.Body("HTTP/1.1 403 Forbidden\r\n\r\n{\"message\":\"not authorized\"}");

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("discovery answered 'HTTP/1.1 403 Forbidden': {\"message\":\"not authorized\"}");
    }

    [Fact]
    public void Every_ca_in_the_server_ca_pem_is_trusted_by_the_mqtt_client()
    {
        using var cert = IotMqttConnection.LoadClientCertificate(CertificatePem, PrivateKeyPem);

        var options = MqttNetClient.BuildOptions(new IotConnectOptions
        {
            Endpoint = IotEndpoint.Discovered("192.0.2.10", 8883, CoreCaPem + "\n" + CoreCa2Pem, 2),
            ClientId = ThingName,
            ClientCertificate = cert,
            ServerCaPem = CoreCaPem + "\n" + CoreCa2Pem,
        });

        var tcp = (MqttClientTcpOptions)options.ChannelOptions;
        tcp.TlsOptions.ApplicationProtocols.Should().BeNullOrEmpty();
        tcp.TlsOptions.TrustChain.Should().HaveCount(2);
    }
}

/// <summary>
/// Discovery mode: discover at start, try the endpoints in order trusting the discovered CA, and discover again after
/// a refused or failed connection.
/// </summary>
public class IotDiscoveryConnectionTests : IDisposable
{
    private readonly FakeBroker _broker = new();
    private readonly FakeDiscovery _discovery = new();
    private readonly ConcurrentQueue<TimeSpan> _delays = new();
    private readonly List<IotMqttConnection> _connections = new();
    private readonly DateTime _now = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
    private readonly IotCredentials _credentials = Credentials(rootCa: CaPem);

    private IotMqttConnection Make()
    {
        var connection = new IotMqttConnection(new LogOwner(), ViaDiscovery(), () => null!, _broker.Create,
            (delay, token) =>
            {
                _delays.Enqueue(delay);
                return Task.CompletedTask;
            },
            () => _now, _discovery);
        _connections.Add(connection);
        return connection;
    }

    public void Dispose()
    {
        foreach (var connection in _connections) connection.Dispose();
    }

    private static string OneCore(string ca, params string[] hosts) =>
        DiscoveryResponse((new[] { ca }, hosts.Select(h => (h, (object)8883)).ToArray()));

    [Fact]
    public void Discovers_at_start_as_the_thing_then_connects_trusting_the_core_ca()
    {
        _discovery.Answer(OneCore(CoreCaPem, "192.0.2.10"));
        _broker.Succeed();
        var connection = Make();

        connection.Start(_credentials).Should().BeTrue();
        WaitUntil(() => connection.IsConnected, "connect");

        var request = _discovery.Requests.Should().ContainSingle().Subject;
        request.Host.Should().Be(DiscoveryHost);
        request.Path.Should().Be($"/greengrass/discover/thing/{ThingName}");
        request.ClientSubject.Should().Be("CN=device");
        request.RootCaPem.Should().Be(CaPem, "discovery trusts the Amazon root CA");

        var attempt = _broker.Attempts.Should().ContainSingle().Subject;
        attempt.ClientId.Should().Be(ThingName);
        attempt.Endpoint.Host.Should().Be("192.0.2.10");
        attempt.Endpoint.Port.Should().Be(8883);
        attempt.Endpoint.Alpn.Should().BeNull();
        attempt.ServerCaPem.Should().Be(CoreCaPem.Trim());
        connection.Endpoint!.Description.Should().Be("discovery 192.0.2.10:8883");
        connection.LastDiscovery!.Succeeded.Should().BeTrue();
        connection.LastDiscovery.ToString().Should().Be("2026-12-03T12:00:00Z ok: 1 endpoint(s) 192.0.2.10:8883; 1 CA(s)");
    }

    [Fact]
    public void Tries_the_endpoints_in_order_until_one_connects()
    {
        _discovery.Answer(OneCore(CoreCaPem, "192.0.2.10", "192.0.2.11", "192.0.2.12"));
        _broker.Fail().RefuseTls().Succeed();
        var connection = Make();

        connection.Start(_credentials);
        WaitUntil(() => connection.IsConnected, "connect");

        _broker.Attempts.Select(a => a.Endpoint.Host).Should().Equal("192.0.2.10", "192.0.2.11", "192.0.2.12");
        _discovery.Requests.Should().HaveCount(1, "a fresh answer is not asked for again while it has endpoints to try");
        _delays.Should().BeEmpty("the next endpoint is tried at once");
    }

    /// <summary>
    /// The acceptance case: the core gets a new CA. The processor's connection is lost, the reconnect to the remembered
    /// endpoint is refused at the TLS handshake, discovery runs again at once and gives the new CA, and it connects.
    /// </summary>
    [Fact]
    public void After_a_tls_refusal_discovers_again_at_once_and_connects_with_the_new_ca()
    {
        _discovery.Answer(OneCore(CoreCaPem, "192.0.2.10")).Answer(OneCore(CoreCa2Pem, "192.0.2.10"));
        _broker.Succeed().RefuseTls().Succeed();
        var connection = Make();

        connection.Start(_credentials);
        WaitUntil(() => connection.IsConnected, "first connect");
        _broker.Latest.Drop("core restarted");
        WaitUntil(() => _broker.Attempts.Count == 3 && connection.IsConnected, "reconnect after discovering again");

        _discovery.Requests.Should().HaveCount(2);
        _broker.Attempts.Select(a => a.ServerCaPem).Should().Equal(CoreCaPem.Trim(), CoreCaPem.Trim(), CoreCa2Pem.Trim());
        _delays.Should().ContainSingle("one backoff after the lost connection; none between the refusal and discovering again");
    }

    [Fact]
    public void A_lost_connection_first_retries_the_remembered_endpoint_without_discovering()
    {
        _discovery.Answer(OneCore(CoreCaPem, "192.0.2.10"));
        _broker.Succeed(2);
        var connection = Make();

        connection.Start(_credentials);
        WaitUntil(() => connection.IsConnected, "first connect");
        _broker.Latest.Drop();
        WaitUntil(() => _broker.Attempts.Count == 2 && connection.IsConnected, "reconnect");

        _discovery.Requests.Should().ContainSingle();
    }

    [Fact]
    public void When_every_endpoint_of_a_fresh_answer_fails_it_backs_off_and_discovers_again()
    {
        _discovery.Answer(OneCore(CoreCaPem, "192.0.2.10", "192.0.2.11")).Answer(OneCore(CoreCaPem, "192.0.2.20"));
        _broker.Fail(2).Succeed();
        var connection = Make();

        connection.Start(_credentials);
        WaitUntil(() => connection.IsConnected, "connect");

        _broker.Attempts.Select(a => a.Endpoint.Host).Should().Equal("192.0.2.10", "192.0.2.11", "192.0.2.20");
        _discovery.Requests.Should().HaveCount(2);
        _delays.Select(d => d.TotalSeconds).Should().Equal(5);
    }

    [Fact]
    public void A_failed_discovery_backs_off_like_a_failed_connect_and_is_shown()
    {
        // Two failures, then the third request waits: by then the second failure is recorded.
        _discovery.Fail(new IOException("no route to host"))
            .Fail(new InvalidOperationException("discovery answered 'HTTP/1.1 403 Forbidden': {}"));
        var connection = Make();

        connection.Start(_credentials);
        WaitUntil(() => _discovery.Requests.Count == 3, "a third discovery");

        connection.LastDiscovery!.Succeeded.Should().BeFalse();
        connection.LastDiscovery.ToString().Should().Be("2026-12-03T12:00:00Z failed: discovery answered 'HTTP/1.1 403 Forbidden': {}");
        _delays.Select(d => d.TotalSeconds).Should().Equal(5, 10);
        _broker.Attempts.Should().BeEmpty();
        connection.Endpoint.Should().BeNull();
    }

    [Fact]
    public void Starting_again_discovers_again()
    {
        _discovery.Answer(OneCore(CoreCaPem, "192.0.2.10")).Answer(OneCore(CoreCa2Pem, "192.0.2.30"));
        _broker.Succeed(2);
        var connection = Make();

        connection.Start(_credentials);
        WaitUntil(() => connection.IsConnected, "connect");
        connection.Stop(TimeSpan.FromSeconds(5));
        connection.Start(_credentials);
        WaitUntil(() => _broker.Attempts.Count == 2 && connection.IsConnected, "connect again");

        _discovery.Requests.Should().HaveCount(2);
        _broker.Attempts.Last().Endpoint.Host.Should().Be("192.0.2.30");
    }

    [Fact]
    public void Without_a_root_ca_discovery_uses_the_trust_store()
    {
        _discovery.Answer(OneCore(CoreCaPem, "192.0.2.10"));
        _broker.Succeed();
        var connection = Make();

        connection.Start(Credentials());
        WaitUntil(() => connection.IsConnected, "connect");

        _discovery.Requests.Single().RootCaPem.Should().BeNull();
    }
}

/// <summary>
/// <c>iotstatus</c> in discovery mode: the mode, when discovery last ran and what it gave, and the endpoint in use.
/// </summary>
public class IotDiscoveryStatusTests : IDisposable
{
    private readonly FakeBroker _broker = new();
    private readonly FakeDiscovery _discovery = new();
    private readonly List<IotNativeDevice> _devices = new();

    private IotNativeDevice Make()
    {
        var device = new IotNativeDevice("iot", "AWS IoT", ViaDiscovery(), () => null!, _broker.Create,
            (d, t) => Task.CompletedTask, new Secrets(rootCa: CaPem).Read, _discovery);
        _devices.Add(device);
        return device;
    }

    public void Dispose()
    {
        foreach (var device in _devices) device.StopConnection();
    }

    [Fact]
    public void Before_discovery_says_it_has_not_run()
    {
        var status = Make().Status();

        status.Should().Contain("Mode:        discovery")
            .And.Contain($"Discovery:   not run yet ({DiscoveryHost})")
            .And.Contain("Endpoint:    none yet: discovery has not given one");
    }

    [Fact]
    public void After_connecting_shows_the_discovery_result_and_the_endpoint_in_use()
    {
        _discovery.Answer(DiscoveryResponse((new[] { CoreCaPem, CoreCa2Pem }, new[] { ("192.0.2.10", (object)8883), ("192.0.2.11", (object)8883) })));
        _broker.Fail().Succeed();
        var device = Make();

        device.StartConnection().Should().BeTrue();
        WaitUntil(() => device.IsConnected, "connect");
        var status = device.Status();

        status.Should().Contain("Connection:  connected")
            .And.MatchRegex(@"Discovery:   \d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ ok: 2 endpoint\(s\) 192\.0\.2\.10:8883, 192\.0\.2\.11:8883; 2 CA\(s\)")
            .And.Contain("Endpoint:    192.0.2.11:8883")
            .And.NotContain("BEGIN");
    }

    [Fact]
    public void Reload_answer_names_the_discovery_api_before_an_endpoint_is_known()
    {
        var device = Make();

        device.Reload().Should().EndWith($"connecting to discovery via {DiscoveryHost}");
    }

    [Theory]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\n{}", true)]
    [InlineData("HTTP/1.1 200 OK\r\ncontent-length: 4\r\n\r\n{}", false)]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n", false)]
    [InlineData("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n2\r\n{}\r\n0\r\n\r\n", true)]
    [InlineData("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n2\r\n{}\r\n", false)]
    [InlineData("HTTP/1.1 200 OK\r\n\r\n{}", false)]
    public void An_answer_is_complete_by_its_length_not_by_the_connection_closing(string raw, bool complete)
    {
        IotDiscoveryHttpClient.IsComplete(raw).Should().Be(complete);
    }
}
