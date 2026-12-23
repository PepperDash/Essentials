# PepperDash.Essentials.Iot

Sends what Essentials knows to AWS IoT, and takes settings and messages back, over MQTT: direct to AWS IoT Core, or
through a site Greengrass core. Portal reads and writes the other side. The message contract (every topic, shadow and
payload) is the Essentials IoT MQTT API in [`docs/mqtt-api/`](docs/mqtt-api/README.md).

Nothing here runs unless the program's configuration has an `iotnative` device. A program without one behaves exactly as
before.

## Who does what

- **The Essentials lead** defines features in this project, by pull request: the feature class, its registry entry,
  any new shadow, and its messages in the MQTT API docs. Every topic and every shadow is built here and checked against
  fixed lists; nothing outside this assembly can name, create or publish to one.
- **Plugin and room developers** never touch MQTT, topics or shadows. They implement an Essentials.Core interface on
  their device (for example `ICommunicationMonitor`, `IHasSessionFeedback`, `IHasHelpRequests`) or call its methods.
  The framework reports the devices the configuration lists for a feature, when they implement its interface, and does
  the rest.
- **The program's configuration** is the one place that chooses what is reported: the `iotnative` device's `features`
  names each feature to switch on and, for a device-level feature, the device keys it reports. Nothing is reported by
  default, and device configs need no IoT setting.

## The four kinds of feature

Each feature is one class in `Features/`, derived from one of these base classes (all in `IotFeature.cs`), and one
entry in `IotFeatureFactoryRegistry`.

| Kind | Direction | Base class | What the feature class does | Example |
|---|---|---|---|---|
| State | processor → cloud: kept current in a named shadow's `reported` | `IotStateFeature<TState>` | `GetCurrentState()` returns the device's whole entry; call `ReportState(state)` whenever the device changes. The framework sends only what changed, coalesced to about one update a second, and everything at each connect | `CommStatusFeature` (`comm-status`) |
| Desired | cloud → processor: Portal writes the shadow's `desired` | `IotDesiredFeature<TDesired>` | As state, plus `Apply(desired)`, called with validated data; the framework then reports the result so the delta clears | `DebugLevelFeature` (`debug-level`) |
| Event | processor → cloud: sent once on `evt/{feature}/{event}` | `IotEventFeature` | Declare an `IotEventDefinition<TData>`; subscribe to the device's event in `Start()` and call `PublishEvent(definition, data)` | `RatingFeature` (`rating`) |
| Command | cloud → processor on `cmd/{feature}/{command}`, answered `accepted` or `rejected` | `IotCommandFeature` (an event feature too) | In the constructor, `AddCommand(definition, handler)`; the handler gets validated data and returns null to accept or a reason to reject | `HelpFeature` (`help`) |

Every feature also has `Validate`: data that fails it is never sent (state, events) or never applied (desired,
commands), and the reason is logged.

### What a device developer calls, per example

| Feature | Device interface | The device does |
|---|---|---|
| `comm-status` | `ICommunicationMonitor` or `IOnline`; identity from `IDeviceInfoProvider` | Nothing new: devices that already have a communication monitor are reported when listed in `features.comm-status.devices` |
| `debug-level` | (the `iotnative` device itself) | Nothing: the console debug level is set from the cloud |
| `identity` | (the `iotnative` device itself) | Nothing: the processor's serial number, MAC address, host name and IP address are reported at every connect |
| `rating` | `IHasSessionFeedback` | Raise `SessionFeedbackReceived` with a `SessionFeedbackEventArgs` for each rating |
| `help` | `IHasHelpRequests` | Expose `public HelpRequestChannel HelpRequests { get; } = new HelpRequestChannel();`. The panel calls `HelpRequests.SendRequest(message, user)` when someone asks for help, and subscribes to `HelpRequests.ResponseReceived` to show the answer. The IoT feature subscribes to `HelpRequests.Requested` and calls `HelpRequests.ReceiveResponse(...)` when an answer arrives |

`samples/iot-mock-room` at the repository root implements `IHasSessionFeedback` and `IHasHelpRequests` with console
commands, to try `rating` and `help` without a panel.

## Adding a feature

1. **Choose the kind** from the table above, and the device interface it reads. Prefer an existing Essentials.Core
   interface. A new one goes in `PepperDash.Essentials.Core/DeviceTypeInterfaces`, built from events and EventArgs
   like `IHasSessionFeedback`, and must not change any existing interface.
2. **Write the data class(es)** in the feature's file, with `[JsonProperty]` names as in the spec. Null properties are
   left out of what is sent.
3. **Write the feature class** in `Features/`:
   - State or desired: pick the shadow from `IotShadow` and a section key the feature owns alone. A new shadow is named
     `native-device-{feature}` and added to `IotShadow.All` (see the naming rule in `IotShadow`). Override `EntryKey` if
     the entry must sit at a fixed path on every processor (as `comm-status` uses slots `d1` to `d16`).
   - Event: declare each event as a static `IotEventDefinition<TData>(name, "1.0", validate)`.
   - Command: declare each command as a static `IotCommandDefinition<TData>(name, "1.0", validate)` and add it in the
     constructor. Every command's data carries `deviceKey`; the framework uses it to find the feature for that device.
     The handler hands the data to the device through its interface and returns at once.
4. **Register it** in `IotFeatureFactoryRegistry.Entries`: the interface, the feature key, the factory, a `predicate`
   if implementing the interface is not enough, and for state and desired features the shadow and section key.
5. **Document it** in `docs/mqtt-api/`: channel, operation, message with an example, schema; bump the spec's minor
   version.
6. **Test it** in `src/PepperDash.Essentials.Tests/Iot/` against the fake sink, as the existing feature tests do.

A feature is **complete on the Essentials side** when its schema is in the MQTT API docs and it can be seen working in
the AWS IoT console: state in the shadow; desired written in the console, applied, and reported back; an event in the
MQTT test client; a command published from the MQTT test client and answered `accepted`, with the device's event
raised. The [MQTT API README](docs/mqtt-api/README.md#check-each-kind-in-the-aws-iot-console) says how to check each.
Storing and showing the data is Portal's side.

## Configuration

One `iotnative` device per program. Its `mode` says where the processor connects. The thing name (also the MQTT client
id) is given by Portal when Native Device is set up for the processor.

**Direct to AWS IoT Core**, no core. Port 443, ALPN `x-amzn-mqtt-ca`.

```json
{
    "key": "iot",
    "name": "AWS IoT",
    "type": "iotnative",
    "group": "iot",
    "properties": {
        "enabled": true,
        "features": {
            "comm-status": { "devices": [ "display-1", "codec-1" ] },
            "rating": { "devices": [ "room-1" ] },
            "help": { "devices": [ "room-1" ] },
            "debug-level": {},
            "identity": {}
        },
        "thingName": "<thingName>",
        "mode": "direct",
        "endpoint": "<prefix>-ats.iot.<region>.amazonaws.com"
    }
}
```

**Through the site core, with Greengrass discovery.** The normal setting for a processor with a core. At program start
and `iotreload` the processor asks `greengrass-ats.iot.<region>.amazonaws.com` (port 443, ALPN `x-amzn-http-ca`) for
its core's broker endpoints and CA(s), then tries them in order; when none accepts the connection (for example after
the core's CA changed) it asks again. The processor needs internet access for discovery, the thing must be a client
device of the core, and the thing's policy must allow `greengrass:Discover`.

```json
{
    "key": "iot",
    "name": "AWS IoT",
    "type": "iotnative",
    "group": "iot",
    "properties": {
        "enabled": true,
        "features": {
            "comm-status": { "devices": [ "display-1", "codec-1" ] },
            "rating": { "devices": [ "room-1" ] },
            "help": { "devices": [ "room-1" ] },
            "debug-level": {},
            "identity": {}
        },
        "thingName": "<thingName>",
        "mode": "discovery",
        "region": "us-east-1"
    }
}
```

**Through the site core at a fixed address: for a processor that cannot reach the internet, or the bench.**
`"mode": "core"` with `coreHost`, `corePort` (443 or 8883) and `coreCaFile` (the PEM of the CA that signed the core's
broker certificate, relative to the program folder unless rooted). The processor trusts that saved CA file, so when the
core's CA changes the file must be replaced by hand. Where the processor can reach the internet, use `discovery`, the
normal setting when there is a core.

**Choosing what is reported.** The `iotnative` device's `features` is the one place that says what is reported, and
nothing is reported unless it is named there. `enabled` false turns all of it off. Device configs and plugins need no
IoT setting.

- A feature not named in `features` is off.
- A device-level feature (`comm-status`, `rating`, `help`) reports only the device keys its `devices` lists (case
  ignored). With no `devices`, or an empty list, it reports nothing and logs one warning.
- A processor-level feature (`debug-level`, `identity`) is on when its key is named, with `{}`.
- A listed key with no such device, or a listed device without the feature's interface, is logged as a warning once
  all devices are loaded, and skipped. An unknown feature key is logged and ignored.

`comm-status` keeps the order of its `devices`: the first in slot `devices.d1` of the `native-device` shadow, up to
`devices.d16`. A key listed twice is logged, and the slots of skipped keys stay empty.

## Certificates

Portal issues each processor a certificate package. Only the private key must be secret: it goes in the processor's
encrypted secret store, never in config or a plain file.

1. In essentials-devtools, open **Add secret**, name it `iot.device.key`, and use **Load value from a file** to load
   the private key file from the package.
2. Copy the device certificate to `/user/program<N>/iot/device.pem.crt` and, optionally, the Amazon root CA to
   `/user/program<N>/iot/AmazonRootCA1.pem`. (They can be stored as secrets instead: `iot.device.cert`, `iot.rootca`.)
3. Run `iotreload` (administrator) or restart the program.

A `certificate`, `privateKey` or `rootCa` property, or anything that looks like PEM, in the `iotnative` config is a
configuration error: it is logged by property name, never by value, and nothing connects until it is removed.

## Console commands

| Command | Access | What it does |
|---|---|---|
| `iotstatus` | operator | Mode, connection, endpoint, where each certificate came from, features, discovery, and counters: events sent and dropped offline, shadow updates sent and rejected, desired entries applied and rejected, commands accepted and rejected, inbound messages ignored |
| `iotreload` | administrator | Re-reads the certificates (and, in `discovery` mode, asks discovery again) and reconnects |

## Limits that bind

An AWS shadow document is at most 8 KB, so a state feature's data must stay small; the processor refuses an update
that would go over. An event payload is at most 128 KB. The processor drops any inbound message over 64 KB, JSON nested
deeper than 32 levels, and a desired entry over 8 KB. Events are never queued while the processor is offline. The full
list is in the spec's conventions.

## Tested on a bench

Seen working on a 4-series processor: the direct, discovery and fixed-address core connections, `comm-status`, and
`debug-level` set from the cloud. Not yet seen on a bench: the `rating` and `help` events and the `help.respond`
command (covered by unit tests).
