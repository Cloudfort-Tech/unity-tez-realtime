# Tez — Realtime Multiplayer SDK for Unity

Tez is the CloudFort realtime service client for Unity. It gives a game two
independent capabilities:

1. **Room sync over UDP** — low-latency state exchange for small player counts
   (movement, facing, actions, chat, custom messages) with interpolation, a
   server-state mirror, and optional client-side prediction.
2. **Channels over WebSocket** — a pub/sub service for chat, presence and
   lobby-style events, usable on its own without joining a UDP room.

The server side is `tez-server` (Rust), hosted at `tez.cloudfort.ir`. One
project here — the Unity SDK and its runnable samples.

> **فارسی:** راهنمای فارسی در `README.fa.md` همین پوشه است.

## Contents

- [What is in this repository](#what-is-in-this-repository)
- [Install](#install)
- [UDP ↔ TCP protocol switch](#udp--tcp-protocol-switch)
- [Quick start](#quick-start)
- [Core concepts](#core-concepts)
- [Channels](#channels)
- [Authentication and tokens](#authentication-and-tokens)
- [Samples](#samples)
- [Building and running](#building-and-running)
- [Tests](#tests)
- [Recent changes](#recent-changes)

## What is in this repository

The repo root is an installable **UPM package** (`com.tez.client`):

```
package.json                      # com.tez.client
Runtime/                          # the SDK itself (assembly: TezSDK.Runtime)
├── TezClient.cs                  # connection state machine + send APIs
├── TezManager.cs                 # MonoBehaviour bootstrap, pumps the client per frame
├── TezClientConfig.cs            # host/port, protocol, room, tick options
├── TezEventArgs.cs               # event payloads (peer join/leave, chat, custom…)
├── TezLocalPredictor.cs          # client-side prediction
├── TezWorldMirror.cs             # reconciled mirror of server state
├── TezTokenMinter.cs             # dev-only HMAC handshake tokens
├── Protocol/                     # TezCodec, TezMessage, TezWire, TezAckTracker
├── Transports/                   # ITezTransport + UDP + WebSocket tunnel
├── Components/                   # TezNetworkObject / Transform / Spawner, ITezMoveInput
└── Channels/                     # TezChannelsClient / Manager / Config / EventArgs
```

There are no third-party native plugins: the SDK only uses
`UnityEngine` + `System.Net.Sockets` (UDP) and `System.Net.WebSockets`
(WebSocket tunnel + Channels).

## Install

Window → Package Manager → **+ → Add package from git URL**:

```
https://github.com/Cloudfort-Tech/unity-tez-realtime.git#v0.1.0
```

or in `Packages/manifest.json`:

```json
"com.tez.client": "https://github.com/Cloudfort-Tech/unity-tez-realtime.git#v0.1.0"
```

## UDP ↔ TCP protocol switch

`TezManager` has a **Protocol** dropdown (and `TezClientConfig.Protocol`
in code):

- `Udp` — raw datagrams straight to the engine (`Host` + `Port`, default
  `9000`). Fastest path; needs UDP reachability.
- `WebSocket` — the same binary frames tunneled over TCP through a
  `TezBridge` (one WS binary message = one Tez datagram). Set **Ws Url**,
  e.g. `wss://tez.cloudfort.ir/tez`. Use this on restrictive networks and
  for WebGL builds (UDP is blocked in browsers).

## Quick start

1. Open the project in **Unity 6000.5.8f1** (Android, Windows and Web build
   profiles ship in `Assets/Settings/Build Profiles`).
2. Put a `TezManager` in the boot scene. Inspector defaults: host
   `127.0.0.1`, port `9000` — point them at `tez.cloudfort.ir` (or your own
   `tez-server`) for live play.
3. Connect and join a room from your game flow:

```csharp
var client = TezManager.Instance.Client;
await client.ConnectAsync();
client.JoinRoom("arena-1");
```

4. Send per-frame movement as input, and one-shot events as actions/custom
   messages:

```csharp
client.SendInput(moveDir, facing);      // every frame, unreliable
client.SendAction("jump");              // reliable, acked
client.SendChat("gg");                  // reliable text
client.SendCustom(myWireBytes);         // your own payload
```

5. Attach `TezNetworkObject` + `TezNetworkTransform` to the player prefab and a
   `TezNetworkSpawner` to the scene; remote peers are instantiated and
   interpolated automatically.

The fastest way to see all of this working is the Beginner sample scenes below.

## Core concepts

**The one rule of Tez state.** Each peer owns exactly one planar state
(position + facing) that it streams every frame. Everything else — jumps,
shots, chat — is discrete messages on top. Designing around that single
authority per peer is what keeps sync simple; the sample README expands this.

**Client state machine.** `TezClient` moves through `Idle → Connecting →
Connected → JoinedRoom` and raises events for peers joining/leaving and for
incoming messages. `TezManager` pumps it once per render frame.

**Transport.** `TezUdpTransport` is the default (with a Windows fix for
ICMP-reset noise on closed peers). The `ITezTransport` seam exists so other
transports can be swapped in.

**Reliability.** Protocol-level pieces: `TezCodec`/`TezWire` (framing),
`TezAckTracker` (reliable message acks), `TezWorldMirror` +
`TezLocalPredictor` (reconciling local prediction against the server's view).

## Channels

`Assets/TezSDK/Runtime/Channels` is a separate WebSocket pub/sub client — it
does not need the UDP connection or a joined room, so chat/presence can run in
menus while no match exists.

- Endpoint shape: `wss://tez.cloudfort.ir/v1/channels/ws?key=<game-key>`
- `TezChannelsManager` is the MonoBehaviour bootstrap; `TezChannelsClient`
  handles the socket, auto-reconnecting with backoff.
- Subscribe/publish by channel name; incoming events surface through
  `TezChannelsEventArgs` (message received, presence changes, connection
  state).

Channels were the last major feature added to the SDK (see
[Recent changes](#recent-changes)).

## Authentication and tokens

The UDP handshake carries a short HMAC-SHA256 token with a 48-byte layout that
matches the `tez-server` Rust Authenticator.

- `TezTokenMinter` computes those tokens locally **for development only** — it
  embeds the secret in the client.
- In production the game's own backend mints the token at login and the client
  only receives the result. Never ship a build with `TezTokenMinter` wired to
  live credentials.

## Samples

All under `Assets/TezSamples`, each with its own README:

| Scene | What it teaches |
| --- | --- |
| `Beginner/ConnectAndMove` | connect, join a room, see a remote peer move |
| `Beginner/SyncObject` | `TezNetworkObject`/`TezNetworkTransform`, spawning |
| `Beginner/ChatAndEvents` | chat, actions, custom messages, Channels |
| `Advanced/Arena` | full 2D arena: joystick input, visuals, dressing |

Sample scripts worth copying from: `TezMultiPlatformMove.cs` (keyboard + touch
stick via `ITezMoveInput`), `TezMobileUI.cs`, `TezChatSample.cs`,
`TezActionSample.cs`, `TezCustomSample.cs`, `TezGateProbe.cs` (NAT/gate
diagnostics), `TezPlayerVisuals.cs`.

## Building and running

- **Editor**: open any sample scene and press Play against a local or hosted
  `tez-server`.
- **Android**: package `ir.cloudfort.tez`, IL2CPP, minSdk 28, targetSdk 36;
  select the Android build profile in Build Settings.
- **Windows / Web**: build profiles included; the Web target was validated via
  an IL2CPP+WASM output in `Data/Plugins`.
- Scripting defines used: `SENTIS_ANALYTICS_ENABLED`, `APP_UI_EDITOR_ONLY`.

`com.unity.purchasing` is in the manifest but nothing in this project uses it —
it is template inheritance, not a dependency of the SDK.

## Tests

Codec conformance tests live in `Assets/TezSDK/Tests/Editor`. Run them from
Window → General → Test Runner → Edit Mode inside Unity. They exercise
`TezCodec`/`TezWire` framing against known-good byte layouts, so a protocol
change breaks there before it breaks on the wire.

## Recent changes

- **v0.1.0 (Dec 2026)**: repo repackaged as a UPM git package; **Protocol
  dropdown** on `TezManager` to switch the realtime transport between raw
  UDP and a WebSocket tunnel (TezBridge) without code changes;
  `ITezRepointable` follows server redirects over the tunnel.
- **Channels service (Oct 2026)**: `Runtime/Channels/*` — WebSocket
  pub/sub with auto-reconnect and backoff, its own config/manager/events, and
  the ChatAndEvents sample.
- `TezClient` / `TezEventArgs` / config extended to surface channel-friendly
  event payloads.
- `TezNetworkTransform` refinements for smoother remote interpolation.
- Web build profile + WASM validation pass.

## Security notes

- Keep live handshake secrets server-side; the local minter is dev-only.
- Do not log full tokens or game keys; redact them in bug reports and device
  logs.
