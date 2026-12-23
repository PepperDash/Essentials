using System.Collections.Concurrent;
using FluentAssertions;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Iot;
using Xunit;
using static PepperDash.Essentials.Tests.Iot.IotConnectionTest;

namespace PepperDash.Essentials.Tests.Iot;

public class IotReconnectBackoffTests
{
    [Fact]
    public void Delay_starts_at_5_seconds_and_doubles_to_60()
    {
        var backoff = new IotReconnectBackoff();

        Enumerable.Range(0, 7).Select(_ => backoff.NextDelay().TotalSeconds)
            .Should().Equal(5, 10, 20, 40, 60, 60, 60);
    }

    [Fact]
    public void Delay_resets_after_a_connection_that_lasted()
    {
        var backoff = new IotReconnectBackoff();
        for (var i = 0; i < 5; i++) backoff.NextDelay();

        backoff.ConnectionEnded(TimeSpan.FromSeconds(60));

        backoff.NextDelay().Should().Be(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Delay_keeps_growing_when_the_broker_drops_the_connection_at_once()
    {
        var backoff = new IotReconnectBackoff();
        backoff.NextDelay();
        backoff.NextDelay();

        backoff.ConnectionEnded(TimeSpan.FromMilliseconds(20));

        backoff.NextDelay().Should().Be(TimeSpan.FromSeconds(20));
    }
}

public class IotMqttConnectionTests : IDisposable
{
    private readonly FakeBroker _broker = new();
    private readonly ConcurrentQueue<TimeSpan> _delays = new();
    private readonly List<IotMqttConnection> _connections = new();
    private DateTime _now = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
    private readonly IotCredentials _credentials = Credentials(rootCa: CaPem);

    private IotMqttConnection Make(IotNativeConfig? config = null, string? folder = null)
    {
        var connection = new IotMqttConnection(
            new LogOwner(),
            config ?? Direct(),
            () => folder!,
            _broker.Create,
            (delay, token) =>
            {
                _delays.Enqueue(delay);
                return Task.CompletedTask;
            },
            () => _now);
        _connections.Add(connection);
        return connection;
    }

    public void Dispose()
    {
        foreach (var connection in _connections) connection.Dispose();
    }

    [Fact]
    public void Bad_config_does_not_connect()
    {
        var config = Direct();
        config.ThingName = null!;
        var connection = Make(config);

        connection.Start(_credentials).Should().BeFalse();

        Thread.Sleep(50);
        _broker.Attempts.Should().BeEmpty();
        connection.IsConnected.Should().BeFalse();
    }

    [Fact]
    public void Connects_as_the_thing_to_the_direct_endpoint()
    {
        _broker.Succeed();
        var connection = Make();
        var connected = 0;
        connection.Connected += (s, e) => connected++;

        connection.Start(_credentials).Should().BeTrue();
        WaitUntil(() => connection.IsConnected, "connect");

        var attempt = _broker.Attempts.Should().ContainSingle().Subject;
        attempt.ClientId.Should().Be(ThingName);
        attempt.ClientId.Should().Be(connection.ThingName);
        attempt.Endpoint.Host.Should().Be(Endpoint);
        attempt.Endpoint.Port.Should().Be(443);
        attempt.Endpoint.Alpn.Should().Be("x-amzn-mqtt-ca");
        attempt.ServerCaPem.Should().Be(CaPem);
        attempt.ClientCertificate.HasPrivateKey.Should().BeTrue();
        WaitUntil(() => connected == 1, "Connected");
    }

    [Fact]
    public void Connects_through_the_core_with_the_core_ca_file()
    {
        using var folder = new TempFolder();
        folder.Write("iot/core-ca.pem", CaPem);
        _broker.Succeed();
        var connection = Make(ViaCore("iot/core-ca.pem", 8883), folder.Path);

        connection.Start(_credentials);
        WaitUntil(() => connection.IsConnected, "connect");

        var attempt = _broker.Attempts.Should().ContainSingle().Subject;
        attempt.ClientId.Should().Be(ThingName);
        attempt.Endpoint.Host.Should().Be(CoreHost);
        attempt.Endpoint.Port.Should().Be(8883);
        attempt.Endpoint.Alpn.Should().BeNull();
        attempt.ServerCaPem.Should().Be(CaPem);
    }

    [Fact]
    public void Missing_core_ca_file_is_retried_with_backoff()
    {
        using var folder = new TempFolder();
        var connection = Make(ViaCore("missing.pem"), folder.Path);

        connection.Start(_credentials);
        WaitUntil(() => _delays.Count >= 3, "retries");

        _broker.Attempts.Should().BeEmpty();
        _delays.Take(3).Select(d => d.TotalSeconds).Should().Equal(5, 10, 20);
    }

    [Fact]
    public void Failed_connects_back_off_then_connect()
    {
        _broker.Fail(3).Succeed();
        var connection = Make();

        connection.Start(_credentials);
        WaitUntil(() => connection.IsConnected, "connect");

        _broker.Attempts.Should().HaveCount(4);
        _delays.Select(d => d.TotalSeconds).Should().Equal(5, 10, 20);
    }

    [Fact]
    public void Publish_is_dropped_while_disconnected()
    {
        var connection = Make();
        connection.Start(_credentials);
        WaitUntil(() => _broker.Attempts.Count == 1, "attempt");

        connection.Publish("topic/a", "{}", 1);

        Thread.Sleep(50);
        _broker.Published.Should().BeEmpty();
    }

    [Fact]
    public void Publishes_in_order_without_blocking_the_caller()
    {
        _broker.Succeed();
        var connection = Make();
        connection.Start(_credentials);
        WaitUntil(() => connection.IsConnected, "connect");

        _broker.PublishGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = DateTime.UtcNow;
        for (var i = 0; i < 20; i++) connection.Publish($"topic/{i}", $"{{\"n\":{i}}}", 1);
        (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(1), "Publish only queues");
        _broker.Published.Should().BeEmpty("the broker has not acknowledged anything yet");

        _broker.PublishGate.SetResult();
        WaitUntil(() => _broker.Published.Count == 20, "20 publishes");

        _broker.Published.Select(p => p.Topic).Should().Equal(Enumerable.Range(0, 20).Select(i => $"topic/{i}"));
        _broker.Published.Should().OnlyContain(p => p.Qos == 1);
    }

    [Fact]
    public void Lost_connection_raises_disconnected_then_reconnects_and_raises_connected_again()
    {
        _broker.Succeed(2);
        var connection = Make();
        var events = new ConcurrentQueue<string>();
        connection.Connected += (s, e) => events.Enqueue("connected");
        connection.Disconnected += (s, e) => events.Enqueue("disconnected");

        connection.Start(_credentials);
        WaitUntil(() => connection.IsConnected, "first connect");
        var first = _broker.Latest;

        first.Drop();
        WaitUntil(() => _broker.Clients.Count == 2 && connection.IsConnected, "reconnect");

        events.Should().Equal("connected", "disconnected", "connected");
        first.Disposed.Should().BeTrue();
        _delays.Should().Equal(TimeSpan.FromSeconds(5));
        _broker.Attempts.Should().OnlyContain(a => a.ClientId == ThingName);
    }

    [Fact]
    public void Connection_dropped_at_once_keeps_backing_off()
    {
        _broker.Succeed(3);
        var connection = Make();
        connection.Start(_credentials);

        for (var i = 1; i <= 2; i++)
        {
            WaitUntil(() => _broker.Clients.Count == i && connection.IsConnected, $"connect {i}");
            _broker.Latest.Drop("policy refused");
        }
        WaitUntil(() => _broker.Clients.Count == 3 && connection.IsConnected, "connect 3");

        _delays.Select(d => d.TotalSeconds).Should().Equal(5, 10);
    }

    [Fact]
    public void Connection_that_lasted_resets_the_backoff()
    {
        _broker.Fail(2).Succeed(2);
        var connection = Make();
        connection.Start(_credentials);
        WaitUntil(() => connection.IsConnected, "connect");

        _now = _now.AddMinutes(5);
        _broker.Latest.Drop();
        WaitUntil(() => _broker.Clients.Count == 4 && connection.IsConnected, "reconnect");

        _delays.Select(d => d.TotalSeconds).Should().Equal(5, 10, 5);
    }

    [Fact]
    public void Messages_queued_when_the_connection_drops_are_not_sent_on_the_next_connection()
    {
        _broker.Succeed(2);
        var connection = Make();
        connection.Start(_credentials);
        WaitUntil(() => connection.IsConnected, "connect");

        _broker.PublishGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Publish("topic/held", "{}", 1);
        connection.Publish("topic/queued", "{}", 1);
        _broker.Latest.Drop();
        WaitUntil(() => _broker.Clients.Count == 2 && connection.IsConnected, "reconnect");

        _broker.PublishGate = null;
        connection.Publish("topic/after", "{}", 1);
        WaitUntil(() => _broker.Published.Count == 1, "publish after reconnect");

        _broker.Published.Select(p => p.Topic).Should().Equal("topic/after");
    }

    [Fact]
    public void Stop_disconnects_raises_disconnected_and_stops_reconnecting()
    {
        _broker.Succeed(2);
        var connection = Make();
        var disconnected = 0;
        connection.Disconnected += (s, e) => disconnected++;
        connection.Start(_credentials);
        WaitUntil(() => connection.IsConnected, "connect");

        connection.Stop(TimeSpan.FromSeconds(5));

        connection.IsConnected.Should().BeFalse();
        _broker.Latest.DisconnectCalled.Should().BeTrue();
        disconnected.Should().Be(1);
        Thread.Sleep(50);
        _broker.Clients.Should().ContainSingle();
    }

    private static string Delta => $"$aws/things/{ThingName}/shadow/name/native-device/update/delta";

    [Fact]
    public void Subscribes_before_connected_is_raised_and_again_at_every_connect()
    {
        _broker.Succeed(2);
        var connection = Make();
        connection.Subscribe(Delta);
        var subscribedAtConnected = new ConcurrentQueue<int>();
        connection.Connected += (s, e) => subscribedAtConnected.Enqueue(_broker.Subscribed.Count);

        connection.Start(_credentials);
        WaitUntil(() => connection.IsConnected, "connect");
        _broker.Latest.Drop();
        WaitUntil(() => _broker.Clients.Count == 2 && connection.IsConnected, "reconnect");
        WaitUntil(() => subscribedAtConnected.Count == 2, "connected twice");

        _broker.Subscribed.Should().HaveCount(2).And.OnlyContain(t => t.SequenceEqual(new[] { Delta }));
        subscribedAtConnected.Should().Equal(1, 2);
    }

    [Fact]
    public void A_topic_added_while_connected_is_subscribed_at_once()
    {
        _broker.Succeed();
        var connection = Make();
        connection.Start(_credentials);
        WaitUntil(() => connection.IsConnected, "connect");

        connection.Subscribe(Delta);
        connection.Subscribe(Delta);

        WaitUntil(() => _broker.Subscribed.Count == 1, "subscribe");
        Thread.Sleep(50);
        _broker.Subscribed.Should().ContainSingle().Which.Should().Equal(Delta);
    }

    [Fact]
    public void A_refused_subscribe_is_logged_and_the_connection_stays_up()
    {
        _broker.Succeed();
        _broker.SubscribeFailure = new InvalidOperationException("subscribe refused");
        var connection = Make();
        connection.Subscribe(Delta);

        connection.Start(_credentials);
        WaitUntil(() => connection.IsConnected, "connect");

        connection.Publish("topic/a", "{}", 1);
        WaitUntil(() => _broker.Published.Count == 1, "publish");
    }

    [Fact]
    public void Messages_on_subscribed_topics_are_handed_on()
    {
        _broker.Succeed();
        var connection = Make();
        connection.Subscribe(Delta);
        var received = new ConcurrentQueue<IotInboundMessage>();
        connection.MessageReceived += (s, m) => received.Enqueue(m);
        connection.Start(_credentials);
        WaitUntil(() => connection.IsConnected, "connect");

        _broker.Latest.Deliver(Delta, "{\"state\":{}}");

        var message = received.Should().ContainSingle().Subject;
        message.Topic.Should().Be(Delta);
        message.Payload.Should().Be("{\"state\":{}}");
    }

    [Fact]
    public void Messages_on_other_topics_or_over_the_inbound_limit_are_dropped()
    {
        _broker.Succeed();
        var connection = Make();
        connection.Subscribe(Delta);
        var received = new ConcurrentQueue<IotInboundMessage>();
        connection.MessageReceived += (s, m) => received.Enqueue(m);
        connection.Start(_credentials);
        WaitUntil(() => connection.IsConnected, "connect");

        _broker.Latest.Deliver("$aws/things/other/shadow/update/delta", "{}");
        _broker.Latest.Deliver(Delta, new string('x', IotLimits.MaxInboundPayloadBytes + 1));
        _broker.Latest.Deliver(Delta, new string('x', IotLimits.MaxInboundPayloadBytes));

        received.Should().ContainSingle().Which.Payload.Length.Should().Be(IotLimits.MaxInboundPayloadBytes);
    }

    [Fact]
    public void A_failing_message_handler_does_not_break_the_connection()
    {
        _broker.Succeed();
        var connection = Make();
        connection.Subscribe(Delta);
        connection.MessageReceived += (s, m) => throw new InvalidOperationException("handler bug");
        connection.Start(_credentials);
        WaitUntil(() => connection.IsConnected, "connect");

        _broker.Latest.Deliver(Delta, "{}");
        connection.Publish("topic/a", "{}", 1);

        WaitUntil(() => _broker.Published.Count == 1, "publish");
        connection.IsConnected.Should().BeTrue();
    }

    [Fact]
    public void Handler_failure_does_not_break_the_connection()
    {
        _broker.Succeed();
        var connection = Make();
        connection.Connected += (s, e) => throw new InvalidOperationException("handler bug");
        connection.Start(_credentials);
        WaitUntil(() => connection.IsConnected, "connect");

        connection.Publish("topic/a", "{}", 1);

        WaitUntil(() => _broker.Published.Count == 1, "publish");
    }
}

public class IotNativeDeviceTests : IDisposable
{
    private readonly FakeBroker _broker = new();
    private readonly IotNativeDevice _device;

    public IotNativeDeviceTests()
    {
        _device = new IotNativeDevice("iot", "AWS IoT", Direct(), () => null!, _broker.Create,
            (d, t) => Task.CompletedTask, new Secrets(rootCa: CaPem).Read);
    }

    public void Dispose() => _device.StopConnection();

    [Fact]
    public void Feedback_and_events_follow_the_connection()
    {
        _broker.Succeed(2);
        var events = new ConcurrentQueue<string>();
        var feedback = new ConcurrentQueue<bool>();
        _device.Connected += (s, e) => events.Enqueue("connected");
        _device.Disconnected += (s, e) => events.Enqueue("disconnected");
        _device.IsConnectedFeedback.OutputChange += (s, e) => feedback.Enqueue(e.BoolValue);

        _device.IsConnectedFeedback.BoolValue.Should().BeFalse();
        _device.StartConnection().Should().BeTrue();
        WaitUntil(() => events.Count == 1, "connected");
        _device.IsConnected.Should().BeTrue();
        _device.IsConnectedFeedback.BoolValue.Should().BeTrue();

        _broker.Latest.Drop();
        WaitUntil(() => events.Count == 3, "reconnected");

        events.Should().Equal("connected", "disconnected", "connected");
        feedback.Should().Equal(true, false, true);
    }

    [Fact]
    public void Feedback_is_already_true_when_connected_is_raised()
    {
        _broker.Succeed();
        bool? atConnect = null;
        _device.Connected += (s, e) => atConnect = _device.IsConnectedFeedback.BoolValue;

        _device.StartConnection();
        WaitUntil(() => atConnect.HasValue, "connected");

        atConnect.Should().BeTrue();
    }

    [Fact]
    public void Is_the_sink_the_feature_controller_reports_through()
    {
        ((IIotSink)_device).ThingName.Should().Be(ThingName);
        _device.Should().BeAssignableTo<Core.DeviceTypeInterfaces.IIotNativeController>();
        _device.Should().BeAssignableTo<EssentialsDevice>();
    }

    [Fact]
    public void Sink_publish_goes_out_on_the_connection()
    {
        _broker.Succeed();
        _device.StartConnection();
        WaitUntil(() => _device.IsConnected, "connect");

        ((IIotSink)_device).Publish($"$aws/things/{ThingName}/shadow/name/native-device/update", "{\"state\":{}}", 1);

        // The get at connect (for the switched-off comm-status section) may also be there.
        WaitUntil(() => _broker.Published.Any(p => p.Topic == $"$aws/things/{ThingName}/shadow/name/native-device/update"),
            "publish");
    }
}
