# Essentials IoT MQTT API

The contract between a processor running PepperDash Essentials v3 and Portal, over MQTT (direct to AWS IoT Core or
through a site Greengrass core). The implementation is `src/PepperDash.Essentials.Iot`. **Decided items only:** the
conventions plus each feature once its message shape is agreed. Jira EWP-8319. **Draft 0.4.0; becomes 1.0.0 when
approved.**

| File | What |
|---|---|
| `asyncapi.yaml` | The spec: conventions (in `info.description`), servers, every topic and shadow, operations, messages |
| `schemas/*.json` | JSON Schema (draft 2020-12) per message. `envelope.json` is the fixed envelope for events and commands; `devices-state.json` is the `essentials-push` shadow's `devices` section (feature `comm-status`); `debug-level.json` is its `debug` section (feature `debug-level`, desired); `rating-feedback-received.json` is the `data` of the session rating event; `common.json` holds shared definitions |

This folder is not part of the DocFX site: `docs/docfx.json` builds only `docs/docs/**`, the API reference, `index.md`
and `toc.yml`, so nothing here needs a toc entry.

## Validate it

Needs Node 18 or later. From this folder:

```
npx @asyncapi/cli@6.2.3 validate asyncapi.yaml
```

The one expected info-level finding is that AsyncAPI 3.1.0 exists; the spec stays on 3.0.0 until the HTML template is
confirmed to render 3.1.

## View it

```
npx @asyncapi/cli@6.2.3 generate fromTemplate asyncapi.yaml @asyncapi/html-template@3.5.6 --output out --force-write --param singleFile=true --param outFilename=index.html
```

Then open `out/index.html`. Keep `out/` out of git. The VS Code "AsyncAPI Preview" extension also renders
`asyncapi.yaml` in a side panel.

## Change it

- Edit `asyncapi.yaml` for topics, operations and conventions; edit `schemas/*.json` for payloads.
- Every message has an `examples` entry; keep it valid against its schema.
- Add a feature's message here in the same pull request as the feature (see `IotFeatureFactoryRegistry`).
- Additive change: bump `schemaVersion` minor in the schema's example and description. Breaking change: bump major and
  move to `essentials/v2/...` or a new shadow name. See "Versioning" in the spec.

## The iotpush connection

The `iotpush` device's `mode` says where the processor connects. Every mode uses the thing name as the MQTT client
ID. The private key comes only from the encrypted secret store (`iot.device.key`). The device certificate and the
optional Amazon root CA are read from `device.pem.crt` and `AmazonRootCA1.pem` in the program's `iot` folder
(`/user/program<slot>/iot/`) when there, else from the store (`iot.device.cert`, `iot.rootca`). With no root CA the
processor's trust store is used. `iotstatus` shows the mode, the endpoint in use and where each certificate came from.

🧪 Not tested on a bench yet: `discovery` mode and the certificate files.

**Direct to AWS IoT Core**, no core. Port 443 with ALPN `x-amzn-mqtt-ca`.

```json
{
    "key": "iot",
    "name": "AWS IoT",
    "type": "iotpush",
    "group": "iot",
    "properties": {
        "enabled": true,
        "features": [ "comm-status" ],
        "commStatusDevices": [ "display-1", "codec-1" ],
        "thingName": "<env>-ggv2-<companyId>-<deviceId>",
        "mode": "direct",
        "endpoint": "<prefix>-ats.iot.<region>.amazonaws.com"
    }
}
```

**Through the site core, with discovery.** The normal setting for a processor with a core. At program start and
`iotreload` the processor asks `greengrass-ats.iot.<region>.amazonaws.com` (port 443, ALPN `x-amzn-http-ca`) for its
core's broker endpoints and CA(s), then tries the endpoints in order. When no endpoint accepts the connection (for
example after the core's CA changed), it asks again at once and tries what it gets; when that fails too it retries
with the usual backoff (5 s doubling to 60 s). `iotstatus` shows when discovery last ran and what it gave. The
processor needs internet access to reach the discovery API, the thing must be a client device of the core, the core
must have connectivity info, and the thing's IoT policy must allow `greengrass:Discover`.

```json
{
    "key": "iot",
    "name": "AWS IoT",
    "type": "iotpush",
    "group": "iot",
    "properties": {
        "enabled": true,
        "features": [ "comm-status" ],
        "commStatusDevices": [ "display-1", "codec-1" ],
        "thingName": "<env>-ggv2-<companyId>-<deviceId>",
        "mode": "discovery",
        "region": "us-east-1"
    }
}
```

**Through the site core at a fixed address: bench and fallback only.** The core's host, port (443 or 8883) and the
PEM file of the CA that signed its broker certificate (relative to the program folder unless rooted) come from
config. Nothing recovers on its own when the core's CA changes: the new CA must be copied to `coreCaFile` by hand.
Use `discovery` wherever the processor can reach the internet.

```json
{
    "key": "iot",
    "name": "AWS IoT",
    "type": "iotpush",
    "group": "iot",
    "properties": {
        "enabled": true,
        "features": [ "comm-status" ],
        "commStatusDevices": [ "display-1", "codec-1" ],
        "thingName": "<env>-ggv2-<companyId>-<deviceId>",
        "mode": "core",
        "coreHost": "core.example.com",
        "corePort": 8883,
        "coreCaFile": "iot/core-ca.pem"
    }
}
```

## Which devices comm-status reports

`comm-status` reports only the devices listed in the `iotpush` device's `commStatusDevices`, by Essentials device
key, in order: the first under `devices.d1` of the `essentials-push` shadow, the second under `devices.d2`, up to
`devices.d16`. Each entry's `key` field names the device in the slot. Fixed slots mean every processor writes the same
paths, so Portal can define one property per path. A device not listed is not reported. Each of these is logged as a
warning once all devices are loaded, and the slot stays empty: a listed key with no device, a listed device that has
neither a communication monitor nor `IOnline`, a listed device with `iot.enabled` false, a key listed twice (only its
first slot is written). Keys past the sixteenth are ignored, with a warning.

## Bench demo: set the debug level from the AWS console

🧪 Not tested on a bench yet.

1. On the processor, add `debug-level` to the `iotpush` device's `features` list and load the config. At connect the
   processor reports its level at `reported.debug.level` of the `essentials-push` shadow. Check it in the AWS IoT
   console: the thing, then **Device Shadows**, then `essentials-push`.
2. In the AWS IoT console's **MQTT test client**, publish to
   `$aws/things/<thingName>/shadow/name/essentials-push/update`:

   ```
   {"state":{"desired":{"debug":{"level":"Debug"}}}}
   ```

   The name must be exactly one of `Verbose`, `Debug`, `Information`, `Warning`, `Error`, `Fatal`.
3. The processor logs `IoT debug-level: the cloud changes the console debug level from Information to Debug`, the
   console shows debug lines, and `reported.debug.level` becomes `Debug`, so the shadow's delta clears.
   `iotstatus` counts it under "Desired applied". A wrong name is logged and counted under "Desired rejected".
4. To end the demo, publish the same with `"Information"`, then remove the desired value with
   `{"state":{"desired":{"debug":null}}}`. Left at Debug or Verbose, the console goes back to Information on its own
   after the console timeout (120 minutes by default), as it does after `appdebug`; the processor does not report that
   change until its next connect.
