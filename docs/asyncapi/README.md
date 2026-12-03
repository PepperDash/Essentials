# Essentials IoT MQTT API

The contract between a processor running PepperDash Essentials v3 and Portal, over MQTT (direct to AWS IoT Core or
through a site Greengrass core). The implementation is `src/PepperDash.Essentials.Iot`. **Decided items only:** the
conventions plus each feature once its message shape is agreed. Jira EWP-8319. **Draft 0.3.0; becomes 1.0.0 when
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

## Bench demo: set the debug level from the AWS console

🧪 Not tested on a bench yet.

1. On the processor, add `debug-level` to the `iotpush` device's `features` list and load the config. At connect the
   processor reports its level under `reported.debug.<iotpushKey>` of the `essentials-push` shadow (`<iotpushKey>` is
   the `iotpush` device's key, for example `iot`). Check it in the AWS IoT console: the thing, then **Device
   Shadows**, then `essentials-push`.
2. In the AWS IoT console's **MQTT test client**, publish to
   `$aws/things/<thingName>/shadow/name/essentials-push/update`:

   ```
   {"state":{"desired":{"debug":{"<iotpushKey>":{"level":"Debug"}}}}}
   ```

   The name must be exactly one of `Verbose`, `Debug`, `Information`, `Warning`, `Error`, `Fatal`.
3. The processor logs `IoT debug-level: the cloud changes the console debug level from Information to Debug`, the
   console shows debug lines, and `reported.debug.<iotpushKey>.level` becomes `Debug`, so the shadow's delta clears.
   `iotstatus` counts it under "Desired applied". A wrong name is logged and counted under "Desired rejected".
4. To end the demo, publish the same with `"Information"`, then remove the desired value with
   `{"state":{"desired":{"debug":null}}}`. Left at Debug or Verbose, the console goes back to Information on its own
   after the console timeout (120 minutes by default), as it does after `appdebug`; the processor does not report that
   change until its next connect.
