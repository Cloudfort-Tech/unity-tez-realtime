# Tez "How To" Samples

These scenes teach you how to wire the **Tez realtime service** into your own
Unity game: how to arrange a scene, and how to mark objects so they are
synced over the network. This is not the SDK itself — the SDK lives in
`Assets/TezSDK` and is fully game-agnostic. Everything here is example code
you are meant to read, copy, and adapt.

## Before you start

1. A Tez server must be reachable. Set **Host / Port / Auto Join Room** on the
   `TezManager` component in each scene (default `tez.cloudfort.ir`).
2. Press **Play**. The status line in the top-left shows connection state,
   your peer id, the room, the peer count, and RTT.
3. To see multiplayer, run **two clients** in the same room: open the project
   twice, build a player and run it next to the editor, or run any other Tez
   client (e.g. the Rust `sim-client`).

## The one rule of Tez state

The engine continuously syncs **one planar state per peer**: position (x/y),
velocity, and facing. That means:

| What you want to sync | How |
| --- | --- |
| The object each player controls (avatar, ship, VR rig root) | `TezNetworkObject` + `TezNetworkTransform` — continuous, interpolated, predicted |
| Every other player's object | Same components — spawned/interpolated automatically |
| Discrete events (fire, jump, emote) | `client.SendAction(kind, target)` |
| Chat | `client.SendChat(text)` |
| Anything else (pickups, doors, scores, world edits) | `client.SendCustom(kind, bytes)` — your payload, your encoding |

## The SDK components used here

| Component | Role |
| --- | --- |
| `TezManager` | Owns the connection: pumps the client every frame, exposes `Client`. One per scene. |
| `TezNetworkObject` | Identity marker: "this GameObject is networked". Holds the peer id and owner flag. |
| `TezNetworkTransform` | The actual sync: streams your input as velocity (owner) or interpolates snapshots (remote). |
| `TezNetworkSpawner` | Instantiates your prefab once per peer on join, destroys it on leave. |
| `ITezMoveInput` | One-method input contract (`Vector2 GetMove()`) — plug in keyboard, gamepad, touch, VR. |
| `TezMultiPlatformMove` | Built-in `ITezMoveInput` implementation: keyboard/gamepad on desktop, virtual joystick on mobile. |
| `TezMobileUI` | Auto-spawns touch joystick on mobile devices. Add to prefab alongside `TezMultiPlatformMove`. |

## The two tracks

- **Beginner** (`Beginner/`) — three small scenes, one concept each. Start
  with Scene 1 and work through in order; each has its own README:
  1. `Scene1_ConnectAndMove` — connect and move yourself.
  2. `Scene2_SyncObject` — arrange a prefab and see it sync for everyone.
  3. `Scene3_ChatAndEvents` — chat, actions, and custom payloads.
- **Advanced** (`Advanced/Arena`) — one complete, editor-arranged scene with
  everything wired together, plus a numbered step-by-step README.

All sample code is in `Common/` and shared by both tracks.

## Multi-platform support

The samples work on **desktop (keyboard/gamepad)** and **mobile (touch joystick)** out of the box:

- **Desktop**: WASD/arrows + gamepad work automatically via `TezMultiPlatformMove`
- **Mobile**: Add `TezMobileUI` to the prefab — it auto-spawns a virtual joystick on touch devices
- **VR/Other**: Implement `ITezMoveInput` with your input source

See [MultiPlatformSetup.md](MultiPlatformSetup.md) for prefab setup steps and build configuration.
