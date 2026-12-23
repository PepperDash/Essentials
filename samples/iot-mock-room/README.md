# Essentials IoT sample: mock room

A small Essentials v3 plugin for a test bench. One device type, `mockroom`, that implements two interfaces from
Essentials.Core the way a real room program would, with console commands standing in for a touchpanel:

| Interface | What the mock does | IoT feature that carries it |
|---|---|---|
| `IHasSessionFeedback` | `mockrate` raises a session rating | `rating`: sends `rating.feedback-received` |
| `IHasHelpRequests` | `mockhelp` asks for help; it listens on `HelpRequests.ResponseReceived` and keeps the latest answer, which `mockhelpshow` prints | `help`: sends `help.requested`, receives the `help.respond` command |

It exists to try the Essentials IoT framework (`src/PepperDash.Essentials.Iot`) end to end without a panel, and to
show the pattern: the room implements interfaces and knows nothing about IoT, MQTT or shadows.

**What it is not:** a room, a plugin to deploy to a real system, or a model for how a room should present ratings or
help. It has no configuration, no panel and no business logic. Rating in particular belongs in a small reusable
device or plugin that a room program references, rather than in room code.

**When to remove it:** once real implementations of these interfaces exist to test with. It is not part of
`PepperDash.Essentials.4Series.sln` and is never built into an Essentials release.

## Build

The interfaces are not in a released Essentials package yet, so the plugin builds against this repository's own
`src` folder (compile only; nothing from Essentials is copied, because the processor already runs it):

```
cd samples/iot-mock-room/src
dotnet build -c Release
```

To build against another checkout, add `-p:EssentialsSrc=/path/to/Essentials/src`. Output:
`src/bin/Release/net8.0/epi-mock-room.4Series.dll`. The processor must run an Essentials built from the same source.

## Load

1. Load Essentials with a working `iotnative` device (see `src/PepperDash.Essentials.Iot/README.md`).
2. Copy `epi-mock-room.4Series.dll` to `/user/program<N>/plugins/`.
3. Add a mock room to the config, and list it for the features in the `iotnative` device's `features` (a feature or
   device not named there is not reported):

```json
{
  "key": "room-1",
  "name": "Mock Room",
  "type": "mockroom",
  "group": "pluginDevices",
  "properties": {}
}
```

```json
"features": {
  "rating": { "devices": ["room-1"] },
  "help": { "devices": ["room-1"] }
}
```

4. Restart the program (`progreset -p:<N>`).

## Console commands

| Command | What happens |
|---|---|
| `mockrate room-1 up session Example User` | Rating 1 (up), context `session`, user "Example User" |
| `mockrate room-1 down` | Rating 2 (down), nobody signed in |
| `mockrate room-1 none tutorial` | Rating 0 (no answer), context `tutorial` |
| `mockhelp room-1 The display will not turn on` | A help request with that message; prints its `requestId` |
| `mockhelp room-1` | A help request with no message |
| `mockhelpshow room-1` | Prints the latest answer the room received, or that there is none |
| any command with no room key | Usage and the mock rooms' keys |

`up`/`good` is a thumbs up, `down`/`poor` a thumbs down, anything else no answer. `iotstatus` counts events sent,
events dropped while offline (an event raised while IoT is disconnected is dropped, never sent later), and commands
accepted and rejected.

## Check it in AWS

Use the AWS IoT console's **MQTT test client**, in the account and region the processor connects to.

1. Subscribe to `native-device/v1/<thingName>/evt/#` and `native-device/v1/<thingName>/cmd/#`.
2. `mockrate room-1 up` and `mockhelp room-1 hello`: one message each arrives, on `.../evt/rating/feedback-received`
   and `.../evt/help/requested`. Note the `requestId` of the help request.
3. Publish to `native-device/v1/<thingName>/cmd/help/respond` (use a new UUID for `messageId` each time; a repeated one is
   ignored):

```json
{
  "type": "help.respond",
  "schemaVersion": "1.0",
  "messageId": "2c4e6a8b-1d3f-4a5b-9c7d-8e0f1a2b3c4d",
  "timestamp": "2026-12-02T15:06:00.000Z",
  "data": {
    "deviceKey": "room-1",
    "message": "A technician is on the way",
    "requestId": "<requestId from step 2>",
    "from": { "name": "Support Desk" }
  }
}
```

4. `command.accepted` arrives on `.../cmd/help/respond/accepted` with `correlationId` = your `messageId`, and
   `mockhelpshow room-1` prints the answer. Send it with a blank `message` or an unknown `deviceKey` to see
   `command.rejected` on `.../rejected` with the reason.

The processor's certificate policy must allow it to publish events and replies and to receive commands; see the IoT
README.
