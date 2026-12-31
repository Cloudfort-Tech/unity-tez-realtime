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
Tests/Editor/                     # edit-mode tests
Tez-0.1.1.unitypackage            # SDK, tests and sample scripts for Assets/ installs
```

There are no third-party native plugins: the SDK only uses
`UnityEngine` + `System.Net.Sockets` (UDP) and `System.Net.WebSockets`
(WebSocket tunnel + Channels).

Install either the UPM package or the `.unitypackage`, not both: they hold the
same assets.

## Install

Window → Package Manager → **+ → Add package from git URL**:

```
https://github.com/Cloudfort-Tech/unity-tez-realtime.git#v0.1.1
```

or in `Packages/manifest.json`:

```json
"com.tez.client": "https://github.com/Cloudfort-Tech/unity-tez-realtime.git#v0.1.1"
```

## UDP ↔ TCP protocol switch

`TezManager` has a **Protocol** dropdown (and `TezClientConfig.Protocol`
in code):

- `Udp` — raw datagrams straight to the engine (`Host` + `Port`, default
  `9000`). Fastest path; needs UDP reachability.
- `WebSocket` — the same binary frames tunneled over TCP through a
  `TezBridge` (one WS binary message = one Tez datagram). Set **Ws Url**,
  e.g. `wss://tez.cloudfort.ir/tez`. Use this on networks that
  block UDP.

### WebGL

WebGL players always use the WebSocket path, whatever **Protocol** says,
because browsers have no UDP. Set **Ws Url** to your bridge; `Host` and `Port`
are not used. Channels work too.

- A page served over `https://` can only open `wss://` URLs.
- Your `BroadcastingAuthUrl` server must allow the page's origin (CORS).
- Browsers pause hidden tabs, and the engine drops a peer that is silent for
  10 s. Handle `Disconnected`, for example by calling
  `TezManager.Instance.Connect()` when the tab is visible again.
- Without `TezManager`, call `client.Pump()` every frame: in WebGL it also does
  the network work.

## Quick start

1. Install the package (above) in a Unity 2021.3 or newer project.
2. Put a `TezManager` in the boot scene. Inspector defaults: host
   `127.0.0.1`, port `9000` — point them at `tez.cloudfort.ir` (or your own
   `tez-server`) for live play.
3. Connect and join a room from your game flow:

```csharp
var client = TezManager.Instance.Client;   // created by TezManager on Start
client.JoinSucceeded += e => Debug.Log($"joined {e.RoomName}");
client.JoinFailed += e => Debug.Log($"could not join {e.RoomName}"); // full or unreachable

if (client.State == TezClientState.Connected) client.JoinRoom("arena-1");
else client.Connected += _ => client.JoinRoom("arena-1");
```

   To join one room right after connecting, set **Auto Join Room** on the
   `TezManager` instead. To connect later, turn **Connect On Start** off and
   call `TezManager.Instance.Connect()`.

4. Send per-frame movement as input, and one-shot events as actions/custom
   messages:

```csharp
client.SendInput(moveDir, facing);                  // at a fixed rate, unreliable
client.SendAction(kind: 1, target: 0);              // reliable; target 0 = whole room
client.SendChat("gg");                              // reliable text
client.SendCustom(7, bytes, bytes.Length);          // your own payload, up to about 1,180 bytes
client.SendData(new Dictionary<string, object> { ["hp"] = 80 }); // JSON, compatible with the JS SDK
```

5. Attach `TezNetworkObject` + `TezNetworkTransform` to the player prefab and a
   `TezNetworkSpawner` to the scene; remote peers are instantiated and
   interpolated automatically.

The sample scripts below show all of this in use.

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
`TezAckTracker` (reliable message acks; unacked messages are resent, repeated
ones are delivered once), `TezWorldMirror` +
`TezLocalPredictor` (reconciling local prediction against the server's view).

## Channels

`Runtime/Channels` is a separate WebSocket pub/sub client — it
does not need the UDP connection or a joined room, so chat/presence can run in
menus while no match exists.

- Endpoint shape: `wss://tez.cloudfort.ir/v1/channels/ws?key=<game-key>`
- `TezChannelsManager` is the MonoBehaviour bootstrap; `TezChannelsClient`
  handles the socket, reconnects with backoff and subscribes to your channels
  again. `Subscribe` may be called before the connection is up.
- Clients subscribe; publishing is done by your backend. Incoming events surface
  through `EventReceived` / `OnEvent`, presence through `PresenceChanged`,
  connection state through `Connected` / `Disconnected`.

Channels were the last major feature added to the SDK (see
[Recent changes](#recent-changes)).

## Authentication and tokens

The UDP handshake carries a short HMAC-SHA256 token with a 48-byte layout that
matches the `tez-server` Rust Authenticator.

- `TezTokenMinter` computes those tokens locally **for development only** — it
  embeds the secret in the client.
- In production the game's own backend mints the token at login and the client
  only receives the result: set `TezManager.Token` (or
  `TezClientConfig.Token`) before connecting. Never ship a build with `TezTokenMinter` wired to
  live credentials.

## Samples

The sample scripts are in `Tez-0.1.1.unitypackage` (Assets → Import Package →
Custom Package) and land in `Assets/TezSamples/Common`. The scenes they were
written for are not part of this repository:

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

- **Editor**: press Play against a local or hosted `tez-server`.
- **Desktop, Android, iOS**: Mono or IL2CPP, no extra settings.
- **WebGL**: works through a bridge, see [WebGL](#webgl) above.

## Tests

Edit-mode tests live in `Tests/Editor`. Add `"testables": ["com.tez.client"]` to
your `Packages/manifest.json`, then run them from Window → General → Test
Runner → Edit Mode. They cover the client's delivery rules and exercise
`TezCodec`/`TezWire` framing against known-good byte layouts, so a protocol
change breaks there before it breaks on the wire.

## Recent changes

- **v0.1.1**: `.meta` files added (without them Unity ignored the whole UPM
  package); reliable messages are resent until acked and never delivered twice;
  a failed room switch keeps the old room; `SendData` writes valid JSON;
  Channels subscribe again after a reconnect, retry a failed first connect and
  deliver unescaped text; `TezManager.Token`; WebGL support through the
  bridge.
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

## Security notes

- Keep live handshake secrets server-side; the local minter is dev-only.
- Do not log full tokens or game keys; redact them in bug reports and device
  logs.
