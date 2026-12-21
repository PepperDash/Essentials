# Essentials IoT MQTT API

The message contract between a processor running PepperDash Essentials v3 and Portal, over MQTT: direct to AWS IoT
Core, or through a site Greengrass core. It lists every topic and shadow the processor uses and the exact shape of every
message. The code that implements it is this project, `src/PepperDash.Essentials.Iot`; how to use and extend that code
is in the project's `README.md`.

**Draft 0.7.0.** It holds only what is agreed. It becomes 1.0.0 when approved. 0.7.0 documents how Portal shows a `direct` processor online or offline; no message changed. 0.6.0 renamed the wire names to vendor-neutral ones (shadow `device-push`, topics `device-push/v1/...`; before: `essentials-push` and `essentials/v1/...`), because Portal accepts the same contract from any device it supports for push.

| File | What |
|---|---|
| `asyncapi.yaml` | The spec, in AsyncAPI 3.0: conventions (in `info.description`), the two servers, every topic and shadow (`channels`), what the processor sends and receives (`operations`), and every message with an example |
| `schemas/envelope.json` | The envelope every event, command and command reply carries |
| `schemas/devices-state.json` | Shadow `device-push`, section `devices`: feature `comm-status` (state) |
| `schemas/debug-level.json` | Shadow `device-push`, section `debug`: feature `debug-level` (desired) |
| `schemas/identity.json` | Shadow `device-push`, section `identity`: feature `identity` (state) |
| `schemas/rating-feedback-received.json` | Event `rating.feedback-received`: feature `rating` |
| `schemas/help-requested.json` | Event `help.requested`: feature `help` |
| `schemas/help-respond.json` | Command `help.respond`: feature `help` |
| `schemas/command-result.json` | The `data` of `command.accepted` and `command.rejected` |
| `schemas/common.json` | Shared definitions (device identity, keys, user) |

## The four kinds of message

| Kind | Direction | Where | Example feature |
|---|---|---|---|
| State | processor → cloud | named shadow, `reported` | `comm-status` |
| Desired | cloud → processor | named shadow, `desired` (the processor reports back what it applied) | `debug-level` |
| Event | processor → cloud | `device-push/v1/{thingName}/evt/{feature}/{event}` | `rating`, `help` |
| Command | cloud → processor | `device-push/v1/{thingName}/cmd/{feature}/{command}`, answered on `.../accepted` or `.../rejected` | `help` |

`{thingName}` is the processor's AWS IoT thing name, which is also its MQTT client id.

## Read it

Open `asyncapi.yaml` in any editor: the conventions table at the top is the quickest overview. To see it rendered:

- **VS Code:** the "AsyncAPI Preview" extension renders it in a side panel.
- **HTML page** (needs Node 18 or later), from this folder:

  ```
  npx @asyncapi/cli@6.2.3 generate fromTemplate asyncapi.yaml @asyncapi/html-template@3.5.6 --output out --force-write --param singleFile=true --param outFilename=index.html
  ```

  Then open `out/index.html`. Keep `out/` out of git.

## Validate it

```
npx @asyncapi/cli@6.2.3 validate asyncapi.yaml
```

The one expected finding is information-level: AsyncAPI 3.1.0 exists. The spec stays on 3.0.0 until the HTML template is
confirmed to render 3.1.

## Change it

- Add a feature's messages here in the same pull request as the feature: the channel, the operation, the message with
  an example, and its schema under `schemas/`.
- Every message has an `examples` entry; keep it valid against its schema.
- A new shadow is named `device-push-{feature}` (see "State" in the spec's conventions).
- Additive change: bump the message's `schemaVersion` minor, and the spec's `info.version` minor. Breaking change: bump
  major and move to `device-push/v2/...` or a new shadow name. See "Versioning" in the spec.

## Check each kind in the AWS IoT console

In the AWS IoT console, in the account and region the processor connects to. Thing names and keys below are
placeholders.

**State.** Open **Manage → Things**, the processor's thing, then **Device Shadows** and the shadow (`device-push`).
`state.reported` shows what the processor reports; it changes within about a second of the device changing.

**Desired.** On the same shadow, **Edit** and add under `desired`, or publish in the **MQTT test client** to
`$aws/things/<thingName>/shadow/name/device-push/update`:

```json
{"state":{"desired":{"debug":{"level":"Debug"}}}}
```

The processor applies it and reports the same value under `reported`, so the shadow's `delta` disappears. Remove the
desired value afterwards with `{"state":{"desired":{"debug":null}}}`.

**Event.** In the **MQTT test client**, subscribe to `device-push/v1/<thingName>/evt/#`. Each event arrives once, in the
envelope, when the device raises it. An event raised while the processor is offline is never sent.

**Command.** Subscribe to `device-push/v1/<thingName>/cmd/#`, then publish a command to
`device-push/v1/<thingName>/cmd/<feature>/<command>`, for example `.../cmd/help/respond`:

```json
{
  "type": "help.respond",
  "schemaVersion": "1.0",
  "messageId": "2c4e6a8b-1d3f-4a5b-9c7d-8e0f1a2b3c4d",
  "timestamp": "2026-12-02T15:06:00.000Z",
  "data": { "deviceKey": "room-1", "message": "A technician is on the way" }
}
```

The processor answers on `.../cmd/help/respond/accepted` with `correlationId` equal to your `messageId`, or on
`.../rejected` with `data.reason`. Use a new UUID for each command: a repeated `messageId` is treated as a duplicate and
ignored.

The processor's certificate policy decides what it may use: its own shadows, publishing to its `evt/*` topics and its
`cmd/*/accepted` and `cmd/*/rejected` replies, and subscribing to and receiving its `cmd/*` topics. Through a Greengrass
core, the core's MQTT bridge must also relay those topics to and from AWS IoT Core.
