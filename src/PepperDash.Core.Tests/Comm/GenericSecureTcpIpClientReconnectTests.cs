using Crestron.SimplSharp;
using Crestron.SimplSharp.CrestronSockets;
using FluentAssertions;
using Xunit;

namespace PepperDash.Core.Tests.Comm;

/// <summary>
/// Runs the shipped GenericSecureTcpIpClient source against a stand-in for Crestron's SecureTCPClient, which
/// does not load on a PC. A retry is a second socket being created.
/// </summary>
public class GenericSecureTcpIpClientReconnectTests : IDisposable
{
    // The client waits between half and one and a half times this before it retries.
    private const int IntervalMs = 40;
    private static readonly TimeSpan RetryTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan NoRetryWait = TimeSpan.FromMilliseconds(IntervalMs * 10);

    private readonly GenericSecureTcpIpClient _client;
    private int _reconnectsTriggered;

    public GenericSecureTcpIpClientReconnectTests()
    {
        SecureTCPClient.Reset();
        _client = new GenericSecureTcpIpClient("secure", "192.0.2.1", 443, 2000)
        {
            AutoReconnect = true,
            AutoReconnectIntervalMs = IntervalMs,
        };
        _client.AutoReconnectTriggered += (s, e) => System.Threading.Interlocked.Increment(ref _reconnectsTriggered);
    }

    public void Dispose() => _client.Disconnect();

    private static bool Retried(int sockets = 2) =>
        SpinWait.SpinUntil(() => SecureTCPClient.Created.Count >= sockets, RetryTimeout);

    private static bool StayedAt(int sockets)
    {
        Thread.Sleep(NoRetryWait);
        return SecureTCPClient.Created.Count == sockets;
    }

    [Fact]
    public void Reconnects_after_the_far_end_drops_the_connection()
    {
        _client.Connect();
        _client.IsConnected.Should().BeTrue();

        SecureTCPClient.Created[0].DropFromFarEnd();

        Retried().Should().BeTrue("AutoReconnect is on and nobody called Disconnect");
        SpinWait.SpinUntil(() => _client.IsConnected, RetryTimeout).Should().BeTrue();
        SecureTCPClient.Created[0].DisposeCount.Should().Be(1);
    }

    [Fact]
    public void Reconnects_after_a_receive_ends_with_no_data()
    {
        _client.Connect();

        SecureTCPClient.Created[0].EndReceiveWithNoData();

        Retried().Should().BeTrue("AutoReconnect is on and nobody called Disconnect");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Keeps_retrying_while_the_connect_fails_and_then_connects(bool raiseStatus)
    {
        SecureTCPClient.ConnectResult = SocketStatus.SOCKET_STATUS_CONNECT_FAILED;
        SecureTCPClient.RaiseStatusOnConnectFailure = raiseStatus;

        _client.Connect();

        Retried(sockets: 3).Should().BeTrue("a failed retry must schedule the next one");

        SecureTCPClient.ConnectResult = SocketStatus.SOCKET_STATUS_CONNECTED;
        SpinWait.SpinUntil(() => _client.IsConnected, RetryTimeout).Should().BeTrue();
    }

    [Fact]
    public void Disconnect_while_connected_does_not_throw_or_retry()
    {
        _client.Connect();

        _client.Invoking(c => c.Disconnect()).Should().NotThrow();

        StayedAt(1).Should().BeTrue();
        _client.IsConnected.Should().BeFalse();
        _reconnectsTriggered.Should().Be(0);
        SecureTCPClient.Created[0].DisposeCount.Should().Be(1);
    }

    [Fact]
    public void Disconnect_cancels_a_pending_retry()
    {
        _client.AutoReconnectIntervalMs = 400;
        _client.Connect();
        SecureTCPClient.Created[0].DropFromFarEnd();
        _reconnectsTriggered.Should().Be(1, "a retry must be pending for this test to mean anything");

        _client.Disconnect();

        Thread.Sleep(800);
        SecureTCPClient.Created.Should().HaveCount(1);
    }

    [Fact]
    public void Deactivate_cancels_a_pending_retry()
    {
        _client.AutoReconnectIntervalMs = 400;
        _client.Connect();
        SecureTCPClient.Created[0].DropFromFarEnd();
        _reconnectsTriggered.Should().Be(1, "a retry must be pending for this test to mean anything");

        _client.Deactivate();

        Thread.Sleep(800);
        SecureTCPClient.Created.Should().HaveCount(1);
    }

    [Fact]
    public void Program_stopping_does_not_retry()
    {
        _client.Connect();

        CrestronEnvironment.RaiseProgramStatus(eProgramStatusEventType.Stopping);

        StayedAt(1).Should().BeTrue();
    }

    [Fact]
    public void Does_not_retry_when_AutoReconnect_is_off()
    {
        _client.AutoReconnect = false;
        _client.Connect();

        SecureTCPClient.Created[0].DropFromFarEnd();

        StayedAt(1).Should().BeTrue();
    }

    [Fact]
    public void Reconnects_after_a_missed_heartbeat()
    {
        _client.HeartbeatEnabled = true;
        _client.HeartbeatString = "heartbeat";
        _client.HeartbeatInterval = 50;

        _client.Connect();

        Retried().Should().BeTrue("the client itself closed the connection, not the user");
        SecureTCPClient.Created[0].DisposeCount.Should().Be(1);
    }
}
