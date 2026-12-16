using System;
using System.Collections.Generic;
using PepperDash.Core;
using PepperDash.Core.Logging;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// Sits between the framework and the connection and refuses any topic that is not one the framework builds for its
/// own fixed shadow list (<see cref="IotShadow.All"/>) or for a registered feature's events and commands. Everything
/// the framework publishes or subscribes to goes through it.
/// </summary>
internal sealed class IotTopicGuard : IIotSink
{
    private readonly IIotSink _inner;
    private readonly IKeyed _log;
    private readonly HashSet<string> _featureKeys;

    /// <param name="inner">The connection.</param>
    /// <param name="log">Owner of the log lines.</param>
    /// <param name="featureKeys">The registered feature keys an event or command topic may carry.</param>
    public IotTopicGuard(IIotSink inner, IKeyed log, IEnumerable<string> featureKeys)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _log = log;
        _featureKeys = new HashSet<string>(featureKeys ?? Array.Empty<string>(), StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public string ThingName => _inner.ThingName;

    /// <inheritdoc />
    public bool IsConnected => _inner.IsConnected;

    /// <inheritdoc />
    public event EventHandler Connected
    {
        add => _inner.Connected += value;
        remove => _inner.Connected -= value;
    }

    /// <inheritdoc />
    public event EventHandler<IotInboundMessage> MessageReceived
    {
        add => _inner.MessageReceived += value;
        remove => _inner.MessageReceived -= value;
    }

    /// <inheritdoc />
    public void Subscribe(string topic)
    {
        if (!IotTopics.IsSubscribeAllowed(_inner.ThingName, topic, _featureKeys))
        {
            _log.LogError("IoT subscribe to {topic} refused: not a topic the framework subscribes to", topic);
            return;
        }

        _inner.Subscribe(topic);
    }

    /// <inheritdoc />
    public void Publish(string topic, string payload, int qos)
    {
        if (!IotTopics.IsPublishAllowed(_inner.ThingName, topic, _featureKeys))
        {
            _log.LogError("IoT publish to {topic} refused: not a topic the framework publishes to", topic);
            return;
        }

        _inner.Publish(topic, payload, qos);
    }
}
