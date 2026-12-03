using System;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// The transport the framework publishes and subscribes through: the MQTT connection to AWS IoT Core or a site Greengrass core.
/// Internal on purpose. Features never see it; they hand typed data to the framework, which builds the topic and
/// payload and checks them before calling <see cref="Publish"/>.
/// </summary>
internal interface IIotSink
{
    /// <summary>
    /// The processor's AWS IoT thing name, <c>{env}-ggv2-{companyId}-{deviceId}</c>. Appears in every topic.
    /// </summary>
    string ThingName { get; }

    /// <summary>
    /// Whether the connection is up. Nothing is published while it is down.
    /// </summary>
    bool IsConnected { get; }

    /// <summary>
    /// Raised each time the connection comes up. The framework sends every state feature in full here.
    /// </summary>
    event EventHandler Connected;

    /// <summary>
    /// Raised for each message that arrives on a subscribed topic, already checked against the inbound size limit.
    /// </summary>
    event EventHandler<IotInboundMessage> MessageReceived;

    /// <summary>
    /// Subscribes to a topic now, if connected, and again at every connect. Must not block.
    /// </summary>
    void Subscribe(string topic);

    /// <summary>
    /// Publishes one message. Must not block: the framework calls it while holding its own lock so messages
    /// leave in the order they were built.
    /// </summary>
    /// <param name="topic">Full MQTT topic.</param>
    /// <param name="payload">UTF-8 JSON payload.</param>
    /// <param name="qos">MQTT QoS. The framework always passes <see cref="IotLimits.Qos"/>.</param>
    void Publish(string topic, string payload, int qos);
}
