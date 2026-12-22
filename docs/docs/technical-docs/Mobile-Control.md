# Mobile Control: architecture and client communication

## TL;DR

Mobile Control is a WebSocket-based messaging layer built into Essentials. Devices expose small
"messenger" classes that register JSON message paths (e.g. `/device/{key}/startMeeting`) with a
central `MobileControlSystemController`. Clients (typically a React app built on
[`@pepperdash/mobile-control-react-app-core`](https://github.com/PepperDash/mobile-control-react-app-core))
connect over WebSocket with a per-room token, send the same JSON envelope to invoke device methods,
and receive unsolicited state-update messages that a Redux store uses to keep device/room state in
sync in real time.

## Server-side architecture

### Projects involved

* `PepperDash.Essentials.MobileControl` - the `MobileControlSystemController` device, its
  WebSocket server (`WebSocketServer/MobileControlWebsocketServer.cs`), room bridges, and
  touchpanel controller.
* `PepperDash.Essentials.MobileControl.Messengers` (namespace `PepperDash.Essentials.AppServer.Messengers`) -
  the `MessengerBase` class and the library of built-in messengers for common device interfaces
  (`IHasStartMeetingMessenger`, `IHasMeetingInfoMessenger`, `ICommunicationMonitorMessenger`,
  `IRoutingMidpointWithFeedbackMessenger`, etc.), plus the message envelope types.
* `PepperDash.Essentials.Core.DeviceTypeInterfaces` - the public contracts:
  `IMobileControl`, `IMobileControlMessenger`, `IMobileControlMessengerWithSubscriptions`,
  `IMobileControlRoomMessenger`, `IMobileControlAction`, `IMobileControlMessage`, and the
  touchpanel-controller interfaces.

### Direct Server vs. Edge Server

Mobile Control supports two (non-exclusive) transport modes, configured in the `properties`
(`MobileControlConfig`) of the Mobile Control device (type `mobilecontrol`; `appserver` and
`webserver` are aliases):

* **Direct Server** (`directServer.enableDirectServer: true`) - `MobileControlWebsocketServer` runs an
  HTTP/WebSocket server directly on the processor hardware (HTTPS/WSS when `directServer.Secure` is
  `true`). Clients on the same network connect straight to the processor - lowest
  latency, no external dependency. This is what `mobile-control-react-app-core`'s local dev flow
  and the deployed `mcUserApp` React app use.
* **Edge Server** (API server / cloud gateway; `enableApiServer`, default `true`, with the server at
  `serverUrl`) - the processor instead makes an *outbound* WebSocket connection to an external Mobile
  Control server, which relays messages between it and remote
  clients. Useful when clients can't reach the processor directly (e.g. no local network access).

Both modes can be enabled simultaneously; outgoing messages are queued and sent down whichever
transport(s) are active.

### The WebSocket endpoint (Direct Server)

`MobileControlWebsocketServer` (`WebSocketServer/MobileControlWebsocketServer.cs`) hosts the
Direct Server:

* **Path**: `/mc/api/ui/join/` (`_wsPath`)
* **Port**: `50000 + <program slot number>` by default (e.g. program slot 2 → port `50002`), or a
  custom port from `directServer.port`
* **User app**: static files are served from `/user/programX/mcUserApp` (`_appPath`) at the base
  href `/mc/app` (`_userAppBaseHref`) - this is exactly the `mcUserApp` deployment directory used
  when [deploying](../Get-started.md) a built React app.

### Connecting and authentication (tokens)

A client doesn't connect straight to the WebSocket - it first needs a **token** identifying which
room/UI-client slot it's joining:

1. **Get a token** - on the processor console, run:
   ```
   mobileinfo:[programSlot]
   ```
   This prints the Direct Server port, any existing UI-client tokens, and full connect URLs (e.g.
   `http://[ip]:[port]/mc/app?token=[token]`). New tokens can also be added dynamically
   (`mobileadduiclient:[programSlot] [roomKey] [grantCode]`) - see the console command's help text for
   details. These console commands are only registered on a 4-series processor; on VC-4, get the same
   information from the Essentials web API (`GET .../api/device/{mcKey}/info`) and add a client with
   `POST .../api/devices/{mcKey}-directServer/client` and a `{ "roomKey", "grantCode" }` body.
2. **Join a room** - the client calls `GET {apiPath}/ui/joinroom?token={token}` (i.e.
   `/mc/api/ui/joinroom` on the Direct Server), which validates the token and returns room data
   including a generated `clientId`.
3. **Open the WebSocket** - the client connects to
   `ws://[processor-ip]:[port]/mc/api/ui/join/{token}?clientId={clientId}` (`wss://` when the Direct
   Server is secure).

Each connected client is tracked as a `UiClient`; disconnecting removes its subscriptions from
every messenger it was subscribed to.

#### Touchpanel app control

The UI can open, hide and close the panel's application, and read whether it's open, on x60, x70
(including TSW-570 and TS models) and 1080 panels. Zoom Room call status and ending a call aren't
available on 1080 panels, which don't expose them.

#### Touchpanel setup screen

The UI can send `/device/{touchpanelKey}/enterSetup` to open the panel's own setup screen. It takes no
content. The device's full status includes `enterSetupSupported`; use it to enable the control, because
every touchpanel device reports the `ITswSetupControl` interface whether or not its panel can do this.

Setup is supported on x50, x60, x70 and 1080 panels and the DGE-1000. It isn't supported on xPanel, the
Crestron app or the UC engine, where the request is logged and ignored.

#### Touchpanel brightness and volume

On x70 and 1080 panels, the panel's own screen brightness and speaker volume are level controls on the
touchpanel device, with the point keys `brightness` and `volume`:

- `/device/{touchpanelKey}/volume/level` with `{ "value": 0-65535 }`
- `/device/{touchpanelKey}/volume/volumeUp` and `volumeDown` (press and hold)
- `/device/{touchpanelKey}/volume/muteOn`, `muteOff` and `muteToggle`

`brightness` takes the same messages, but can't be muted and always reports unmuted. The full status
includes `levelControls.{point}.level` and `.muted`. On other panels `levelControls` is empty, so enable
each control only when its point is present.

While a panel's automatic brightness is on, it may override the level sent. Essentials doesn't change
that setting.

#### Touchpanel button toolbar (virtual keys)

On x70 and 1080 panels, the optional `panelButtonToolbar` property on the touchpanel device sets how
Essentials drives the button toolbar as the panel switches between an application, such as Zoom Room
Controls, and the panel's own UI. Other panel families aren't affected.

**Default.** Omit `panelButtonToolbar`. On x70 panels, Essentials shows the toolbar and turns button 2
on while an application is open, hides the toolbar and turns button 2 off when it's hidden, and turns
buttons 1 and 3-6 off each time the panel comes online. 1080 panels are left alone. Set
`"overridePanelSettings": true` to give a 1080 panel the x70 behavior.

**Leave the panel alone.** Essentials sends no button toolbar signals, even if states are also configured:

```json
"panelButtonToolbar": { "overridePanelSettings": false }
```

**Choose the states.** Configure `appOpen`, `appHidden`, or both:

```json
"panelButtonToolbar": {
  "appOpen": { "visible": true, "button2": true },
  "appHidden": { "visible": true, "button1": true }
}
```

Each state accepts `visible` and `button1` through `button6`. A setting you leave out uses its default:

| Setting | `appOpen` | `appHidden` |
|---|---|---|
| `visible` | `true` | `false` |
| `button2` | `true` | `false` |
| `button1`, `button3`-`button6` | `false` | `false` |

Once either state is configured, Essentials sends the toolbar visibility and all six buttons on every
application switch and when the panel comes online. To keep a button on across both states, set it in
both.

#### A fixed URL for a browser-only client

For a client that only ever runs in a browser (for example a technician's bookmarked page), add an
`mcwebclient` device instead of creating the token by hand. It needs no IP-ID, so it doesn't add an
xPanel to the IP table:

```json
{
  "key": "tech-browser-1",
  "name": "Tech Browser",
  "type": "mcwebclient",
  "group": "touchpanel",
  "properties": {
    "defaultRoomKey": "room-1",
    "useDirectServer": true,
    "defaultPath": "/techPin"
  }
}
```

- Like a touchpanel, it gets its own token the first time the program starts, keyed by the device key.
  The app receives that key as the client's touchpanel key.
- The processor keeps the token in its secret file, so the URL stays the same across restarts.
- The device's `appUrl` feedback (`devfb [deviceKey]`) gives the URL to bookmark. `defaultPath`
  (optional) is added before the token, e.g. `http://[ip]:[port]/mc/app/techPin?token=[token]`. Use an app
  route with no `.` that doesn't repeat part of `/mc/app` (such as `/app`); the processor's app server can't
  serve those.
- To replace the token (for example if the URL leaked), remove it with `mobileremoveuiclient [token]` and
  restart the program; the server then issues a new token for the device.

### The message envelope

Every message sent in either direction is the same simple JSON envelope
(`MobileControlMessage`, namespace `PepperDash.Essentials.AppServer.Messengers`):

```json
{
  "type": "/device/zoomRoom1/startMeeting",
  "clientId": "abc-123",
  "content": { "value": 30 }
}
```

* `type` - a path identifying the target device/room and action (client → server), or the
  device/room whose state is being reported (server → client).
* `clientId` - which client sent the message, or (server → client) which single client a targeted
  reply is meant for; omitted/ignored for broadcasts to all subscribers.
* `content` - a `JToken` payload. For simple values, `MobileControlSimpleContent<T>` wraps a single
  `value` property (as in the example above); for state updates, `content` is the device's full
  serialized state object.

### The messenger pattern

Each device that wants to be controllable/observable over Mobile Control gets a small **messenger**
class deriving from `MessengerBase` (`PepperDash.Essentials.AppServer.Messengers`):

```csharp
public class IHasStartMeetingMessenger : MessengerBase
{
    // ...
    protected override void RegisterActions()
    {
        base.RegisterActions();

        AddAction("/fullStatus", (id, content) => SendFullStatus(id));

        AddAction("/startMeeting", (id, content) =>
        {
            var msg = content.ToObject<MobileControlSimpleContent<uint>>();
            _startMeeting.StartMeeting(msg?.Value ?? _startMeeting.DefaultMeetingDurationMin);
        });

        AddAction("/leaveMeeting", (id, content) => _startMeeting.LeaveMeeting());
    }
}
```

* The messenger is constructed with a **base `MessagePath`** (e.g. `/device/zoomRoom1`) and calls
  `AddAction(subPath, handler)` for each supported action, relative to that base path.
* `RegisterWithAppServer(IMobileControl appServerController)` registers the messenger's
  `HandleMessage` callback with the system controller via `IMobileControl.AddAction<T>(...)`, then
  calls `RegisterActions()`. You don't normally call it yourself: hand the messenger to
  `IMobileControl.AddDeviceMessenger(...)` and the system controller registers it when it initializes.
* When an incoming message's `type` starts with the messenger's `MessagePath`, `HandleMessage`
  strips that prefix (leaving e.g. `/startMeeting`) and dispatches to the matching registered
  action. The sending client is automatically added to that messenger's subscriber list, so it
  receives future unsolicited feedback from it.
* To push state out, messengers call `PostStatusMessage(DeviceStateMessageBase message, clientId)` -
  omitting `clientId` broadcasts to every subscribed client; passing one targets a single client
  (e.g. replying to a `/fullStatus` request). One-off events go out with `PostEventMessage(...)`, typed
  `/event{MessagePath}/{eventType}`.

### How devices opt in

`EssentialsDevice.CustomActivate()` calls a virtual `CreateMobileControlMessengers()` hook once all
devices have activated. The default implementation calls
`IMobileControl.AddDefaultMessengersForDevice(this)`, which creates the built-in messenger for every
interface the device implements (falling back to a `GenericMessenger`) at `/device/{deviceKey}`, so most
devices need no Mobile Control code at all. A device that needs a custom messenger overrides the hook,
calls the base implementation to keep the defaults, and adds its own messenger:

```csharp
protected override void CreateMobileControlMessengers()
{
    base.CreateMobileControlMessengers();

    var mc = DeviceManager.AllDevices.OfType<IMobileControl>().FirstOrDefault();
    if (mc == null) return;

    var messenger = new MyDeviceMessenger($"{Key}-myDevice", $"/device/{Key}", this);
    mc.AddDeviceMessenger(messenger);
}
```

Rooms get a room-level messenger at `/room/{roomKey}` the same way: the default messengers for an
`IEssentialsRoom` include a `MobileControlEssentialsRoomBridge` (a `MobileControlBridgeBase`, which
implements `IMobileControlRoomMessenger`), and any messenger made for a room's interfaces shares that
`/room/{roomKey}` path.

### The routing graph messenger

`MobileControlSystemController` always registers a `RoutingGraphMessenger` at
`/device/routingGraph`. It gives a client the same routing view as the Dev Tools app gets from the
web API (`routingDevicesAndTieLines`, the routing feedback socket and `routingCommand`), so a
touchpanel can show and change any route in the system:

| Send | Reply |
|---|---|
| `/device/routingGraph/fullStatus` | A `/device/routingGraph` status to that client: `devices` (with their ports), `tieLines`, `midpointRoutes`, `sinkRoutes` and `layouts` |
| `/device/routingGraph/routingCommand` with a `routingCommand` body plus a `requestId` | `/event/device/routingGraph/commandResult` to that client only: `{ requestId, statusCode, response }`, where `statusCode` and `response` are what the web API would return |

After `fullStatus`, the client gets a new `midpointRoutes` / `sinkRoutes` / `layouts` status whenever
a route or layout changes. Every midpoint and sink is listed, with an empty list when nothing is
routed, because the client merges each status into the last.

Any connected client can send `routingCommand`, as with the per-device `route` actions, so restrict
it in the UI (for example behind the tech PIN).

## Client-side architecture (React)

`@pepperdash/mobile-control-react-app-core` provides the client building blocks used by apps like
[beincourt-pv2-react-app](https://github.com/pepperdash-beincourt/beincourt-pv2-react-app):

### Connection lifecycle

The real work happens in a Redux middleware (`src/lib/store/middleware/websocketMiddleware.ts`);
`WebsocketProvider`/`WebsocketContext` are a thin, backward-compatible React Context wrapper around
it that simply dispatches Redux actions (`wsConnect`, `wsSendMessage`, `wsReconnect`, ...).

1. On mount, `wsConnect()` is dispatched.
2. The middleware reads `apiPath` from the app's local config (`_config.local.json`/
   `_config.default.json`) and the connection `token` (from the URL's `?token=` query param).
3. It calls `GET {apiPath}/ui/joinroom?token={token}` to validate the token and get room data
   (including a `clientId`).
4. It opens a WebSocket at `{apiPath with ws(s) scheme}/ui/join/{token}?clientId={clientId}`.
5. On specific close codes (e.g. `4000` user code changed, `4002` room combination changed) it stops
   auto-reconnecting and surfaces an error; otherwise it automatically retries.

### Sending messages

```ts
const { sendMessage } = useWebsocketContext();
sendMessage('/device/zoomRoom1/startMeeting', { value: 30 });
```

`sendMessage` serializes `{ type, clientId, content }` (the same envelope described above) and
sends it over the open WebSocket.

### Receiving messages / state hydration

Incoming messages are routed by their `type` prefix:

| Prefix | Handling |
| --- | --- |
| `/system/*` | Internal system messages (user code, touchpanel key, room-combination/device-interface changes, initial sync complete, aggregated batch status, ...) |
| `/event/*` | Dispatched to any handlers registered via `addEventHandler(eventType, key, callback)` |
| `/room/*` | `dispatch(roomsActions.setRoomState(message))` |
| `/device/*` | `dispatch(devicesActions.setDeviceState(message))` |

Device/room state lives in Redux slices keyed by device/room key, so any component can read the
latest known state for a given key.

### Requesting device state in batches

Instead of sending one `/device/{key}/fullStatus` request per device, a client sends one
`/system/batchDeviceFullStatus` request listing every device and status path it wants. The processor
runs each matching messenger action once and answers when all of them have replied:

```json
{ "type": "/system/batchDeviceFullStatus", "clientId": "<id>",
  "content": { "devices": { "display-1": ["/powerStatus", "/inputStatus"], "dsp-1--program": ["/volumeStatus"] },
               "aggregate": true, "requestId": "batch-lq3x9k-1" } }
```

* **`devices`** maps each device key to the status paths to request (`/fullStatus`, or narrower
  per-messenger paths such as `/powerStatus`, `/inputStatus`, `/volumeStatus`, `/commStatus`,
  `/deviceInfo`). Each `/device/{key}{path}` runs every action registered for it; a path no messenger
  handles is skipped.
* **`aggregate`** (optional, default `false`): when `true`, the replies are collected and sent as one
  `/system/batchDeviceStatus` message, `{ requestId, messages: [{ type, content }, ...], syncComplete: true }`,
  which a client can apply in a single state update. Without it, each messenger replies on its own and
  `/system/initialSyncComplete` follows. Builds without aggregation support ignore the flag and reply
  the old way.
* **`requestId`** (optional): echoed back on the aggregated reply and on `/system/initialSyncComplete`.

A messenger's reply is captured in the batch only if it is sent while its action is running. A
messenger that replies from work it starts on another thread (for example `Task.Run`) is still sent,
but separately, after the aggregated message; the processor logs those at Debug level.

By default each connected client has its own transmit queue (`directServer.perClientQueues`, set to
`false` to share one transmit thread), so one slow client cannot delay messages to the others. A client
that falls 1,000 messages behind is disconnected and resyncs when it reconnects.

For the client side of this, including how to update a React app built on
`@pepperdash/mobile-control-react-app-core`, see
[Adopting the sync performance improvements in a React app](https://github.com/PepperDash/mobile-control-react-app-core/blob/feat/essentials-v3/docs/sync-performance-app-dev.md).

### The hook pattern

Each supported device interface has a small hook that combines reading state with calling actions,
e.g. `useIHasStartMeeting`:

```ts
export function useIHasStartMeeting(key: string): IHasStartMeetingReturn | undefined {
  const { sendMessage } = useWebsocketContext();
  const state = useGetDevice<IHasStartMeetingState>(key); // reads devices[key] from Redux

  return useMemo(() => {
    if (!state) return undefined;
    const path = `/device/${key}`;
    return {
      state,
      startMeeting: (durationMin?: number) => sendMessage(`${path}/startMeeting`, { value: durationMin }),
      leaveMeeting: () => sendMessage(`${path}/leaveMeeting`, null),
    };
  }, [key, sendMessage, state]);
}
```

Components use these hooks to read live device state and call device actions without needing to
know anything about the WebSocket transport underneath.

## Full round-trip example: starting a meeting

1. **UI**: user clicks "Start Meeting"; component calls `startMeeting(30)` from `useIHasStartMeeting('zoomRoom1')`.
2. **Client → server**: `sendMessage('/device/zoomRoom1/startMeeting', { value: 30 })` sends
   `{"type":"/device/zoomRoom1/startMeeting","clientId":"abc-123","content":{"value":30}}` over the WebSocket.
3. **Server routing**: the system controller matches `/device/zoomRoom1` against the registered
   `IHasStartMeetingMessenger`'s `MessagePath`, strips the prefix to get `/startMeeting`, and invokes
   its registered action, which calls `StartMeeting(30)` on the underlying device.
4. **Device fires feedback**: the device's meeting-started feedback fires.
5. **Server → clients**: the messenger calls `PostStatusMessage(...)`, broadcasting
   `{"type":"/device/zoomRoom1","clientId":null,"content":{ ...state }}` to every client subscribed
   to that messenger.
6. **Client receives**: the message's `type` starts with `/device/`, so
   `dispatch(devicesActions.setDeviceState(message))` merges the new state into Redux under
   `devices['zoomRoom1']`.
7. **UI updates**: `useIHasStartMeeting('zoomRoom1')`'s `state` reflects the new meeting info on the
   next render.
