using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Tez.Protocol;
using Tez.Transports;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Tez
{
    public enum TezClientState : byte
    {
        Idle = 0,
        Connecting = 1,
        Connected = 2,
        JoinedRoom = 3,
        Disconnected = 4,
    }

    public enum TezDisconnectReason : byte
    {
        /// <summary>Local disposal or an explicit Disconnect call.</summary>
        Requested = 0,
        /// <summary>No Welcome arrived within the handshake timeout.</summary>
        HandshakeTimeout = 1,
        /// <summary>The server went silent past the configured window.</summary>
        ServerSilence = 2,
        /// <summary>The transport raised a fatal error.</summary>
        TransportError = 3,
    }

    /// <summary>
    /// A Tez realtime client: handshakes with a Tez engine, joins rooms,
    /// streams unreliable movement input, receives delta-compressed state
    /// snapshots, and exchanges typed events — with behavior tuned to stay
    /// in lockstep with the Rust server's expectations:
    ///
    /// - Hellos are retried every 500 ms until a Welcome or timeout.
    /// - Reliable server packets are acked immediately (cumulative bitmask),
    ///   stopping the server's 200 ms retransmission loop.
    /// - Pings flow every ~2 s; the server evicts peers silent for 10 s.
    /// - Reliable client messages are resent (after 200 ms, or two round
    ///   trips on slow links) until the server
    ///   acks them; a server packet received twice is delivered once.
    /// - JoinRoom retries on timeout (the server only rejects full rooms,
    ///   and re-joining as an existing member is idempotent).
    ///
    /// Threading model: a dedicated network thread owns the transport and
    /// the decode path; <see cref="Pump"/> must be called on the main
    /// thread every frame to apply snapshots and dispatch events. In WebGL
    /// players, which have no threads, Pump does the network work too (see
    /// <see cref="ITezPolledTransport"/>). Input and
    /// snapshots are allocation-free (pooled event and snapshot records,
    /// reused decode buffers).
    ///
    /// The client is transport-agnostic (see <see cref="ITezTransport"/>)
    /// and game-agnostic: the authoritative state model is the engine's
    /// planar pos/vel/facing, exposed raw through
    /// <see cref="SnapshotApplied"/> for games that keep their own world
    /// representation.
    /// </summary>
    public sealed class TezClient : IDisposable
    {
        // ── pooled internal payloads ─────────────────────────────────────

        enum TezEventType : byte
        {
            Connected,
            JoinSucceeded,
            JoinFailed,
            LeftRoom,
            Disconnected,
            PlayerJoined,
            PlayerLeft,
            Action,
            Chat,
            Custom,
            Snapshot,
            RoomRedirect,
        }

        /// <summary>
        /// A received state snapshot, copied out of the decode buffer and
        /// pooled. Handed to game code only for the duration of the
        /// <see cref="SnapshotApplied"/> callback (borrow semantics).
        /// </summary>
        public sealed class TezSnapshotData
        {
            internal uint Tick;
            internal double ReceiveTime;
            internal TezPlayerDelta[] Deltas = new TezPlayerDelta[16];
            internal int Count;
        }

        sealed class TezEventRecord
        {
            internal TezEventType Type;
            internal uint PeerId;
            internal uint RoomId;
            internal uint Target;
            internal ushort Kind;
            internal TezLeaveReason Reason;
            internal TezDisconnectReason DiscReason;
            internal string Text;
            internal string Detail;
            internal TezSnapshotData Snapshot;
            internal byte[] Data = new byte[32];
            internal int DataLen;
        }

        /// <summary>A reliable message kept until the server acks it.</summary>
        sealed class PendingReliable
        {
            internal byte[] Data;
            internal double SentAt;
            internal int Retries;
            internal bool RoomRequest; // JoinRoom/LeaveRoom: only the newest may be resent
        }

        // ── fields ────────────────────────────────────────────────────────

        readonly TezClientConfig _config;
        readonly ITezTransport _transport;
        readonly ITezPolledTransport _polled; // _transport, if Pump does the network work; else null
        readonly Stopwatch _clock = Stopwatch.StartNew();
        readonly ConcurrentQueue<TezEventRecord> _events = new ConcurrentQueue<TezEventRecord>();
        readonly object _recordPoolLock = new object();
        readonly Stack<TezEventRecord> _recordPool = new Stack<TezEventRecord>(64);
        readonly object _snapshotPoolLock = new object();
        readonly Stack<TezSnapshotData> _snapshotPool = new Stack<TezSnapshotData>(16);

        readonly TezAckTracker _ackTracker = new TezAckTracker();
        readonly byte[] _recvBuf = new byte[65536]; // snapshots of large rooms exceed one MTU
        TezMessage _recvMsg; // reused, like _recvBuf
        readonly byte[] _sendBuf = new byte[TezWire.MaxPacketSize];
        readonly object _sendLock = new object();
        readonly Dictionary<uint, PendingReliable> _pending = new Dictionary<uint, PendingReliable>(); // guarded by _sendLock
        readonly List<uint> _pendingDone = new List<uint>(); // scratch, guarded by _sendLock

        Thread _thread;
        volatile bool _running;
        int _state = (int)TezClientState.Idle;

        // Network-thread-owned timing (monotonic seconds since construction).
        double _connectStartedAt;
        double _helloSentAt = -1;
        double _firstHelloAt = -1; // -1 = no unanswered Hello
        double _resendRtt; // round trip that resends allow for; rises at once, falls slowly
        double _lastServerPacketAt;
        double _lastPingSentAt = -1;
        int _redirects;

        // Room membership: touched by the network thread and by JoinRoom/LeaveRoom.
        readonly object _roomLock = new object();
        double _joinSentAt = -1; // > 0 while a join is unanswered
        int _joinAttempts;
        string _pendingRoomName; // room we want to be in (kept for redirects)
        bool _joinRequestPending;
        uint _joinedRoomId;
        string _joinedRoomName;

        int _reliableSeq; // Interlocked; client->server reliable counter (starts at 1)
        float _rttSec;
        double _lastReconcileAt;

        long _packetsIn;
        long _packetsOut;
        long _bytesIn;
        long _bytesOut;
        long _decodeErrors;
        long _sendErrors;

        // ── public surface ────────────────────────────────────────────────

        public TezClientConfig Config => _config;

        /// <summary>Snapshot of the current room's players (applied on Pump).</summary>
        public TezWorldMirror World { get; } = new TezWorldMirror();

        /// <summary>Optional local-player movement predictor (see class docs).</summary>
        public TezLocalPredictor Predictor { get; } = new TezLocalPredictor();

        /// <summary>Monotonic seconds since client construction; the timeline snapshots and interpolation use.</summary>
        public double NetworkTime => _clock.Elapsed.TotalSeconds;

        public TezClientState State => (TezClientState)Volatile.Read(ref _state);

        bool IsOnline
        {
            get
            {
                var state = State;
                return state == TezClientState.Connected || state == TezClientState.JoinedRoom;
            }
        }

        public uint PeerId { get; private set; }
        public byte TickRate { get; private set; }
        public uint RoomId => _joinedRoomId;
        public string RoomName => _joinedRoomName;

        /// <summary>Round-trip time to the server in seconds (last Ping/Pong exchange).</summary>
        public float RttSec => Volatile.Read(ref _rttSec);

        public long PacketsIn => Interlocked.Read(ref _packetsIn);
        public long PacketsOut => Interlocked.Read(ref _packetsOut);
        public long BytesIn => Interlocked.Read(ref _bytesIn);
        public long BytesOut => Interlocked.Read(ref _bytesOut);
        public long DecodeErrors => Interlocked.Read(ref _decodeErrors);
        public long SendErrors => Interlocked.Read(ref _sendErrors);

        // ── events (all fired on the thread calling Pump) ─────────────────

        /// <summary>The handshake completed; PeerId and TickRate are now valid.</summary>
        public event Action<TezConnectedEventArgs> Connected;

        /// <summary>The server confirmed room membership.</summary>
        public event Action<TezRoomEventArgs> JoinSucceeded;

        /// <summary>Join attempts were exhausted (room at capacity or unreachable).</summary>
        public event Action<TezRoomEventArgs> JoinFailed;

        /// <summary>The local peer left a room (via LeaveRoom).</summary>
        public event Action<TezRoomEventArgs> LeftRoom;

        public event Action<TezDisconnectedEventArgs> Disconnected;

        /// <summary>Another peer joined the room.</summary>
        public event Action<TezPlayerEventArgs> PlayerJoined;

        /// <summary>Another peer left the room (voluntarily or evicted by timeout).</summary>
        public event Action<TezPlayerLeftEventArgs> PlayerLeft;

        /// <summary>Reliable gameplay action relayed from another peer (senders do not receive their own actions).</summary>
        public event Action<TezActionEventArgs> ActionReceived;

        /// <summary>Chat relayed from another peer (senders do not receive their own messages — echo locally if needed).</summary>
        public event Action<TezChatEventArgs> ChatReceived;

        /// <summary>Host-defined or peer-raised binary event. The Data buffer is only valid during the callback (borrowed).</summary>
        public event Action<TezCustomEventArgs> CustomReceived;

        /// <summary>
        /// JSON data received from a peer (via SendData). Fired when a Custom
        /// message contains valid UTF-8 JSON. The Data string is the parsed JSON.
        /// Compatible with the JS SDK's 'data' event.
        /// </summary>
        public event Action<TezDataEventArgs> DataReceived;

        /// <summary>
        /// The requested room lives on another server node (cluster routing).
        /// Transports implementing <see cref="ITezRepointable"/> (the default
        /// WebSocket tunnel) follow the redirect automatically: the datagram
        /// leg rebinds to <see cref="TezRedirectEventArgs.Addr"/>, the
        /// handshake restarts, and the room is re-joined — a fresh Connected
        /// event follows. Over plain UDP the client stays on the old node and
        /// game code decides whether to reconnect to <c>Addr</c>.
        /// </summary>
        public event Action<TezRedirectEventArgs> RoomRedirectReceived;

        /// <summary>
        /// Fired for every applied state snapshot, after the world mirror has
        /// been updated. The deltas array is only valid during the callback
        /// (borrowed, pooled) — copy anything you must retain.
        /// </summary>
        public event Action<TezSnapshotData> SnapshotApplied;

        // ── lifecycle ─────────────────────────────────────────────────────

        /// <summary>
        /// Create a client over the given transport. When <paramref name="transport"/>
        /// is null the default is picked from <see cref="TezClientConfig.Protocol"/>:
        /// <see cref="TezUdpTransport"/> (default) or
        /// <see cref="TezWebSocketTransport"/> over
        /// <see cref="TezClientConfig.WsUrl"/>; in a WebGL player it is always
        /// <see cref="TezBrowserTransport"/> over that URL. An explicit
        /// transport always wins.
        /// </summary>
        public TezClient(TezClientConfig config, ITezTransport transport = null)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _transport = transport ?? CreateTransport(config);
            _polled = _transport as ITezPolledTransport;
        }

        static ITezTransport CreateTransport(TezClientConfig config)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            if (config.Protocol != TezProtocol.WebSocket)
            {
                Debug.LogWarning($"[Tez] Browsers have no UDP; connecting through the bridge at {config.WsUrl} instead.");
            }
            return new TezBrowserTransport(config.WsUrl);
#else
            return config.Protocol == TezProtocol.WebSocket
                ? new TezWebSocketTransport(config.WsUrl)
                : (ITezTransport)new TezUdpTransport();
#endif
        }

        /// <summary>Open the transport and start the network thread, if the transport uses one.</summary>
        public void Connect()
        {
            if (State != TezClientState.Idle)
            {
                throw new InvalidOperationException($"Connect called while in state {State}.");
            }

            SetState(TezClientState.Connecting);
            _running = true;
            _connectStartedAt = _clock.Elapsed.TotalSeconds;
            _lastServerPacketAt = _connectStartedAt;
            _pendingRoomName = string.IsNullOrEmpty(_config.Room) ? null : _config.Room;

            if (_polled != null)
            {
                OpenTransport();
                return;
            }

            _thread = new Thread(NetworkLoop)
            {
                Name = "Tez Client Network",
                IsBackground = true,
            };
            _thread.Start();
        }

        /// <summary>
        /// Main-thread pump: applies queued snapshots to the world mirror,
        /// reconciles the local predictor, and dispatches all events. Call
        /// once per frame.
        /// </summary>
        public void Pump()
        {
            if (_polled != null && _running)
            {
                PollNetwork();
            }
            while (_events.TryDequeue(out var rec))
            {
                Dispatch(rec);
                ReturnRecord(rec);
            }
        }

        void Dispatch(TezEventRecord rec)
        {
            switch (rec.Type)
            {
                case TezEventType.Connected:
                    World.Clear(); // players of an earlier session
                    Connected?.Invoke(new TezConnectedEventArgs(rec.PeerId, unchecked((byte)rec.Kind)));
                    break;

                case TezEventType.JoinSucceeded:
                    World.Clear();
                    // The network thread may have moved on (redirect, disconnect).
                    Interlocked.CompareExchange(ref _state, (int)TezClientState.JoinedRoom, (int)TezClientState.Connected);
                    JoinSucceeded?.Invoke(new TezRoomEventArgs(rec.RoomId, rec.Text));
                    break;

                case TezEventType.JoinFailed:
                    JoinFailed?.Invoke(new TezRoomEventArgs(0, rec.Text));
                    break;

                case TezEventType.LeftRoom:
                    World.Clear();
                    Interlocked.CompareExchange(ref _state, (int)TezClientState.Connected, (int)TezClientState.JoinedRoom);
                    LeftRoom?.Invoke(new TezRoomEventArgs(rec.RoomId, rec.Text));
                    break;

                case TezEventType.Disconnected:
                    SetState(TezClientState.Disconnected);
                    World.Clear();
                    Disconnected?.Invoke(new TezDisconnectedEventArgs(rec.DiscReason, rec.Detail));
                    break;

                case TezEventType.PlayerJoined:
                    World.EnsureView(rec.PeerId);
                    PlayerJoined?.Invoke(new TezPlayerEventArgs(rec.PeerId));
                    break;

                case TezEventType.PlayerLeft:
                    World.RemovePlayer(rec.PeerId);
                    PlayerLeft?.Invoke(new TezPlayerLeftEventArgs(rec.PeerId, rec.Reason));
                    break;

                case TezEventType.Action:
                    ActionReceived?.Invoke(new TezActionEventArgs(rec.PeerId, rec.Kind, rec.Target));
                    break;

                case TezEventType.Chat:
                    ChatReceived?.Invoke(new TezChatEventArgs(rec.PeerId, rec.Text));
                    break;

                case TezEventType.Custom:
                    CustomReceived?.Invoke(new TezCustomEventArgs(rec.PeerId, rec.RoomId, rec.Kind, rec.Data, rec.DataLen));
                    // Try to parse as JSON and fire DataReceived
                    try
                    {
                        string json = System.Text.Encoding.UTF8.GetString(rec.Data, 0, rec.DataLen);
                        // Simple JSON check - starts with { or [
                        if (rec.DataLen > 0 && (rec.Data[0] == (byte)'{' || rec.Data[0] == (byte)'['))
                        {
                            DataReceived?.Invoke(new TezDataEventArgs(rec.PeerId, rec.RoomId, json));
                        }
                    }
                    catch { /* Not valid UTF-8/JSON, ignore */ }
                    break;

                case TezEventType.RoomRedirect:
                    RoomRedirectReceived?.Invoke(new TezRedirectEventArgs(rec.Text));
                    break;

                case TezEventType.Snapshot:
                {
                    var snap = rec.Snapshot;
                    World.ApplySnapshot(snap.Tick, snap.Deltas, snap.Count, snap.ReceiveTime);

                    // Reconcile the local predictor against our own authoritative state.
                    // The server's input model is 2D (vel + facing); 3D fields are derived.
                    // Always reconcile in 2D — the predictor keeps 3D in sync automatically.
                    var self = World.GetView(PeerId);
                    if (self != null)
                    {
                        // Time between the snapshots, not between frames.
                        float dt = (float)Math.Max(0.0, snap.ReceiveTime - _lastReconcileAt);
                        _lastReconcileAt = snap.ReceiveTime;
                        Predictor.Reconcile(self.Position, self.Facing, dt);
                    }

                    SnapshotApplied?.Invoke(snap);
                    ReturnSnapshot(snap);
                    break;
                }
            }
        }

        /// <summary>Stop the client. Remaining queued events are dispatched synchronously on the calling thread.</summary>
        public void Disconnect(TezDisconnectReason reason = TezDisconnectReason.Requested, string detail = null)
        {
            if (!_running && State == TezClientState.Disconnected)
            {
                return;
            }

            _running = false;
            TryJoinThread();

            // Flush anything still queued (e.g. the disconnect record itself).
            Pump();

            if (State != TezClientState.Disconnected)
            {
                SetState(TezClientState.Disconnected);
                World.Clear();
                Disconnected?.Invoke(new TezDisconnectedEventArgs(reason, detail));
            }
            (_transport as IDisposable)?.Dispose();
            Log($"disconnected ({reason}) {detail}");
        }

        public void Dispose()
        {
            Disconnect(TezDisconnectReason.Requested, "disposed");
        }

        void TryJoinThread()
        {
            var thread = _thread;
            if (thread != null && thread.IsAlive)
            {
                // Closing the socket unblocks a pending Receive.
                try
                {
                    (_transport as IDisposable)?.Dispose();
                }
                catch
                {
                    // A possibly-faulted transport must not block shutdown.
                }
                thread.Join(2000);
            }
            _thread = null;
        }

        // ── public send API (thread-safe) ────────────────────────────────

        /// <summary>
        /// Send one movement input sample: the desired velocity (units/s)
        /// and facing. Unreliable — send at a fixed cadence (the engine
        /// queues up to 64 inputs and applies them at its tick boundary).
        /// </summary>
        public void SendInput(Vector2 vel, float facing)
        {
            if (!IsOnline)
            {
                return;
            }
            var m = default(TezMessage);
            m.Kind = TezMsgKind.Input;
            m.Vel = vel;
            m.Facing = facing;
            SendEncoded(ref m, 0);
        }

        /// <summary>
        /// Join (or create) a room by name. Retries on timeout; fires
        /// JoinSucceeded or JoinFailed. After a failed switch the client is
        /// still in its previous room.
        /// </summary>
        public void JoinRoom(string name)
        {
            if (!IsOnline || string.IsNullOrEmpty(name))
            {
                return;
            }
            // The actual send happens on the network thread's next pass.
            lock (_roomLock)
            {
                _pendingRoomName = name;
                _joinRequestPending = true;
            }
        }

        /// <summary>Leave the current room.</summary>
        public void LeaveRoom()
        {
            if (!IsOnline)
            {
                return;
            }
            lock (_roomLock)
            {
                bool joining = _joinRequestPending || _joinSentAt > 0;
                if (_joinedRoomId == 0 && !joining)
                {
                    return;
                }
                var m = default(TezMessage);
                m.Kind = TezMsgKind.LeaveRoom;
                SendEncoded(ref m, NextReliableSeq());

                if (_joinedRoomId != 0)
                {
                    var rec = TakeRecord();
                    rec.Type = TezEventType.LeftRoom;
                    rec.RoomId = _joinedRoomId;
                    rec.Text = _joinedRoomName;
                    _events.Enqueue(rec);
                }
                _joinedRoomId = 0;
                _joinedRoomName = null;
                _pendingRoomName = null;
                _joinRequestPending = false;
                _joinSentAt = -1;
            }
        }

        /// <summary>Send a reliable gameplay action (fire, cast, interact...). Actions are relayed to the room except to this peer.</summary>
        public void SendAction(ushort kind, uint target)
        {
            if (State != TezClientState.JoinedRoom)
            {
                return;
            }
            var m = default(TezMessage);
            m.Kind = TezMsgKind.Action;
            m.ActionKind = kind;
            m.Target = target;
            SendEncoded(ref m, NextReliableSeq());
        }

        /// <summary>Send a chat message. Relay excludes this peer — echo locally if the UI should show own messages.</summary>
        public void SendChat(string text)
        {
            if (State != TezClientState.JoinedRoom)
            {
                return;
            }
            var m = default(TezMessage);
            m.Kind = TezMsgKind.Chat;
            m.Text = text;
            SendEncoded(ref m, NextReliableSeq());
        }

        /// <summary>
        /// Send a reliable custom binary event (game-defined payloads: hits,
        /// inventory sync, ability targets...). The server stamps the sender
        /// and relays it to the room, excluding this peer — like chat, echo
        /// locally if needed.
        /// </summary>
        public void SendCustom(ushort kind, byte[] data, int length)
        {
            if (State != TezClientState.JoinedRoom)
            {
                return;
            }
            var m = default(TezMessage);
            m.Kind = TezMsgKind.Custom;
            m.ActionKind = kind;
            m.CustomData = data;
            m.CustomDataLength = length;
            SendEncoded(ref m, NextReliableSeq());
        }

        /// <summary>
        /// Send a reliable JSON data payload. Convenience wrapper around
        /// SendCustom that serializes the dictionary: strings, numbers,
        /// booleans, null, nested dictionaries, lists and types JsonUtility
        /// can serialize. Compatible with the JS SDK's sendData method.
        /// </summary>
        public void SendData(System.Collections.Generic.IDictionary<string, object> data)
        {
            if (State != TezClientState.JoinedRoom)
            {
                return;
            }
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(TezJson.Serialize(data));
            SendCustom(0, bytes, bytes.Length);
        }

        // ── network thread ───────────────────────────────────────────────

        bool OpenTransport()
        {
            try
            {
                _transport.Open(_config.Host, _config.Port);
                BeginHandshake();
                return true;
            }
            catch (Exception e)
            {
                EnqueueDisconnected(TezDisconnectReason.TransportError, e.Message);
                return false;
            }
        }

        /// <summary>Send the first Hello now, or leave it to RunTimers when a polled transport is not ready yet.</summary>
        void BeginHandshake()
        {
            _firstHelloAt = -1;
            if (_polled == null || _polled.IsReady)
            {
                SendHello();
            }
            else
            {
                _helloSentAt = double.NegativeInfinity;
            }
        }

        /// <summary>One pass of the network work on the main thread, for polled transports.</summary>
        void PollNetwork()
        {
            // The cap keeps a flood from freezing the frame; the rest waits for the next one.
            for (int budget = 1024; budget > 0 && _running; budget--)
            {
                int n;
                try
                {
                    n = _transport.Receive(_recvBuf);
                }
                catch (Exception e)
                {
                    EnqueueDisconnected(TezDisconnectReason.TransportError, e.Message);
                    return;
                }
                if (n == 0)
                {
                    break;
                }
                HandlePacket(n, _clock.Elapsed.TotalSeconds);
            }
            if (_running)
            {
                RunTimers(_clock.Elapsed.TotalSeconds);
            }
        }

        void NetworkLoop()
        {
            if (!OpenTransport())
            {
                return;
            }

            while (_running)
            {
                int n;
                try
                {
                    n = _transport.Receive(_recvBuf);
                }
                catch (Exception e)
                {
                    if (!_running)
                    {
                        break; // Transport closed by Disconnect.
                    }
                    EnqueueDisconnected(TezDisconnectReason.TransportError, e.Message);
                    return;
                }

                double now = _clock.Elapsed.TotalSeconds;

                if (n > 0)
                {
                    HandlePacket(n, now);
                }
                RunTimers(now);
            }
        }

        void HandlePacket(int n, double now)
        {
            Interlocked.Increment(ref _packetsIn);
            Interlocked.Add(ref _bytesIn, n);

            var err = TezCodec.Decode(_recvBuf, n, ref _recvMsg);
            ref TezMessage msg = ref _recvMsg;
            if (err != TezDecodeError.None)
            {
                Interlocked.Increment(ref _decodeErrors);
                return;
            }
            _lastServerPacketAt = now;

            if (msg.Kind == TezMsgKind.Welcome && !(IsOnline && msg.PeerId == PeerId))
            {
                _ackTracker.Reset(); // a new session restarts the server's sequence space
            }
            if (msg.Seq != 0)
            {
                bool fresh = _ackTracker.Observe(msg.Seq);
                SendAck(msg.Seq);
                if (!fresh)
                {
                    return; // resent packet, already delivered
                }
            }

            switch (msg.Kind)
            {
                case TezMsgKind.Welcome:
                    HandleWelcome(ref msg, now);
                    break;

                case TezMsgKind.RoomJoined:
                    HandleRoomJoined(ref msg);
                    break;

                case TezMsgKind.StateDelta:
                    EnqueueSnapshot(ref msg, now);
                    break;

                case TezMsgKind.Event:
                    HandleEvent(ref msg);
                    break;

                case TezMsgKind.RoomRedirect:
                    HandleRoomRedirect(ref msg);
                    break;

                case TezMsgKind.Pong:
                    double rtt = (now * 1_000_000.0 - msg.PingToken) / 1_000_000.0;
                    Volatile.Write(ref _rttSec, (float)rtt);
                    _resendRtt = Math.Max(rtt, _resendRtt * 0.7);
                    break;

                case TezMsgKind.Ack:
                    ForgetAcked(msg.AckSeq, msg.AckBitmask);
                    break;
            }
        }

        void HandleWelcome(ref TezMessage msg, double now)
        {
            if (IsOnline)
            {
                if (msg.PeerId != PeerId)
                {
                    AdoptNewSession(msg.PeerId, msg.TickRate);
                }
                return;
            }
            if (State != TezClientState.Connecting)
            {
                return;
            }

            // Includes any lost Hello, so it can be far too long: capped until the first Pong.
            if (_firstHelloAt >= 0)
            {
                _resendRtt = Math.Min(now - _firstHelloAt, 1.0);
            }
            _firstHelloAt = -1;
            PeerId = msg.PeerId;
            TickRate = msg.TickRate;
            _lastServerPacketAt = now;
            SetState(TezClientState.Connected);

            EnqueueConnected();
            Log($"connected as peer {PeerId} (tick rate {TickRate}/s)");

            ForgetPending(roomRequestsOnly: false); // meant for an earlier session
            lock (_roomLock)
            {
                _joinRequestPending = false;
                _joinAttempts = 0;
                if (_pendingRoomName != null)
                {
                    SendJoin();
                }
            }
        }

        void EnqueueConnected()
        {
            var rec = TakeRecord();
            rec.Type = TezEventType.Connected;
            rec.PeerId = PeerId;
            rec.Kind = TickRate;
            _events.Enqueue(rec);
        }

        /// <summary>
        /// A retried Hello that reached the server late replaced our session:
        /// only the newest peer id is alive, and it is in no room unless a
        /// JoinRoom is still on its way.
        /// </summary>
        void AdoptNewSession(uint peerId, byte tickRate)
        {
            Log($"session replaced: peer {PeerId} is now {peerId}");
            PeerId = peerId;
            TickRate = tickRate;
            SetState(TezClientState.Connected);
            EnqueueConnected();
            lock (_roomLock)
            {
                _joinedRoomId = 0;
                _joinedRoomName = null;
                if (_pendingRoomName != null && _joinSentAt <= 0 && !_joinRequestPending)
                {
                    _joinAttempts = 0;
                    SendJoin();
                }
            }
        }

        void HandleRoomJoined(ref TezMessage msg)
        {
            // Record membership on the network thread the moment the server
            // confirms it: the join watchdog below runs here too, and the
            // main-thread Dispatch (which also assigns _joinedRoomId) can
            // lag arbitrarily (e.g. a stalled player loop). Without this,
            // the watchdog keeps re-sending JoinRoom for an already-confirmed
            // join and the peer ping-pongs join/left in the room.
            lock (_roomLock)
            {
                if (_joinSentAt <= 0)
                {
                    return; // echo of a retried JoinRoom, or we left meanwhile
                }
                _joinSentAt = -1;
                _joinAttempts = 0;
                _redirects = 0;
                _joinedRoomId = msg.Room;
                if (!_joinRequestPending)
                {
                    _joinedRoomName = _pendingRoomName;
                }

                var rec = TakeRecord();
                rec.Type = TezEventType.JoinSucceeded;
                rec.RoomId = msg.Room;
                rec.Text = _joinedRoomName;
                _events.Enqueue(rec);
                Log($"joined room '{_joinedRoomName}' (id {msg.Room})");
            }
        }

        void HandleEvent(ref TezMessage msg)
        {
            var rec = TakeRecord();
            switch (msg.EventKind)
            {
                case TezEventKind.Joined:
                    rec.Type = TezEventType.PlayerJoined;
                    rec.PeerId = msg.EventPeer;
                    break;
                case TezEventKind.Left:
                    rec.Type = TezEventType.PlayerLeft;
                    rec.PeerId = msg.EventPeer;
                    rec.Reason = (TezLeaveReason)msg.LeaveReason;
                    break;
                case TezEventKind.Action:
                    rec.Type = TezEventType.Action;
                    rec.PeerId = msg.EventPeer;
                    rec.Kind = msg.ActionKind;
                    rec.Target = msg.Target;
                    break;
                case TezEventKind.Chat:
                    rec.Type = TezEventType.Chat;
                    rec.PeerId = msg.EventPeer;
                    rec.Text = msg.Text;
                    break;
                case TezEventKind.Custom:
                    rec.Type = TezEventType.Custom;
                    rec.PeerId = msg.EventPeer;
                    rec.RoomId = msg.Room;
                    rec.Kind = msg.ActionKind;
                    if (rec.Data == null || rec.Data.Length < msg.CustomDataLength)
                    {
                        rec.Data = new byte[Math.Max(msg.CustomDataLength, 32)];
                    }
                    Buffer.BlockCopy(msg.CustomData, 0, rec.Data, 0, msg.CustomDataLength);
                    rec.DataLen = msg.CustomDataLength;
                    break;
                default:
                    ReturnRecord(rec);
                    return;
            }
            _events.Enqueue(rec);
        }

        void HandleRoomRedirect(ref TezMessage msg)
        {
            // Cluster routing: the room lives on another node. Stop the join
            // watchdog — this node will never confirm the membership — and
            // surface the target address.
            string roomToFollow;
            lock (_roomLock)
            {
                roomToFollow = _pendingRoomName ?? _joinedRoomName;
                _pendingRoomName = _joinedRoomName;
                _joinRequestPending = false;
                _joinSentAt = -1;
            }
            ForgetPending(roomRequestsOnly: true);
            var rec = TakeRecord();
            rec.Type = TezEventType.RoomRedirect;
            rec.Text = msg.Text;
            _events.Enqueue(rec);
            Log($"room redirected to '{msg.Text}'");

            // Transports that can re-point the datagram leg in place (the
            // WebSocket tunnel asks its bridge, ITezRepointable) follow the
            // redirect transparently — parity with the JS SDK: rebind,
            // restart the handshake, and auto-rejoin the remembered room.
            // Raw UDP does not implement the hook, so its behavior (event
            // only, game code decides) is unchanged.
            if (_transport is ITezRepointable repointable && TryParseAddr(msg.Text, out string host, out int port))
            {
                if (++_redirects > _config.MaxRedirects)
                {
                    EnqueueDisconnected(TezDisconnectReason.TransportError,
                        $"redirected more than {_config.MaxRedirects} times in a row");
                    return;
                }
                repointable.Repoint(host, port);
                ForgetPending(roomRequestsOnly: false);
                lock (_roomLock)
                {
                    _pendingRoomName = roomToFollow;
                    _joinedRoomId = 0;
                    _joinedRoomName = null;
                }
                _connectStartedAt = _clock.Elapsed.TotalSeconds;
                SetState(TezClientState.Connecting);
                BeginHandshake();
            }
        }

        /// <summary>Parse a redirect target of the form <c>host:port</c>.</summary>
        static bool TryParseAddr(string addr, out string host, out int port)
        {
            host = null;
            port = 0;
            if (string.IsNullOrEmpty(addr))
            {
                return false;
            }
            int i = addr.LastIndexOf(':');
            if (i <= 0 || i == addr.Length - 1)
            {
                return false;
            }
            if (!int.TryParse(addr.Substring(i + 1), out port) || port <= 0 || port > 65535)
            {
                return false;
            }
            host = addr.Substring(0, i);
            return host.Length > 0;
        }

        void EnqueueSnapshot(ref TezMessage msg, double now)
        {
            var snap = TakeSnapshot();
            snap.Tick = msg.Tick;
            snap.ReceiveTime = now;
            snap.Count = msg.DeltaCount;
            if (snap.Deltas.Length < msg.DeltaCount)
            {
                snap.Deltas = new TezPlayerDelta[Math.Max(msg.DeltaCount, snap.Deltas.Length * 2)];
            }
            Array.Copy(msg.Deltas, snap.Deltas, msg.DeltaCount);

            var rec = TakeRecord();
            rec.Type = TezEventType.Snapshot;
            rec.Snapshot = snap;
            _events.Enqueue(rec);
        }

        void RunTimers(double now)
        {
            var state = State;
            if (state == TezClientState.Connecting)
            {
                if (now - _helloSentAt >= 0.5)
                {
                    if (now - _connectStartedAt > _config.HandshakeTimeoutSec)
                    {
                        EnqueueDisconnected(TezDisconnectReason.HandshakeTimeout,
                            $"no Welcome within {_config.HandshakeTimeoutSec:F0}s");
                        return;
                    }
                    if (_polled == null || _polled.IsReady)
                    {
                        SendHello();
                    }
                }
                return;
            }

            if (!IsOnline)
            {
                return;
            }

            if (now - _lastServerPacketAt > _config.ServerSilenceTimeoutSec)
            {
                EnqueueDisconnected(TezDisconnectReason.ServerSilence,
                    $"no packets for {_config.ServerSilenceTimeoutSec:F0}s");
                return;
            }

            if (now - _lastPingSentAt >= _config.PingIntervalSec)
            {
                SendPing(now);
            }

            ResendPending(now);

            lock (_roomLock)
            {
                // A JoinRoom API call landed since the last pass.
                if (_joinRequestPending)
                {
                    _joinRequestPending = false;
                    _joinAttempts = 0;
                    SendJoin();
                }

                // Join watchdog: the server answers JoinRoom with RoomJoined,
                // silently rejecting full rooms.
                if (_joinSentAt > 0 && now - _joinSentAt >= _config.JoinTimeoutSec)
                {
                    _joinAttempts++;
                    if (_joinAttempts >= 3)
                    {
                        var rec = TakeRecord();
                        rec.Type = TezEventType.JoinFailed;
                        rec.Text = _pendingRoomName;
                        _events.Enqueue(rec);
                        _joinSentAt = -1;
                        _pendingRoomName = _joinedRoomName; // still in the old room, if any
                    }
                    else
                    {
                        SendJoin();
                    }
                }
            }
        }

        // ── reliable channel ─────────────────────────────────────────────

        void ResendPending(double now)
        {
            // Resending before the ack can be back only sends the message twice.
            double delay = Math.Max(_config.RetransmitIntervalSec, 2 * _resendRtt);
            lock (_sendLock)
            {
                foreach (var entry in _pending)
                {
                    var pending = entry.Value;
                    if (now - pending.SentAt < delay)
                    {
                        continue;
                    }
                    if (pending.Retries >= _config.MaxRetransmits)
                    {
                        _pendingDone.Add(entry.Key);
                        continue;
                    }
                    pending.Retries++;
                    pending.SentAt = now;
                    Transmit(pending.Data, pending.Data.Length);
                }
                RemoveDone();
            }
        }

        void ForgetAcked(uint ackSeq, uint bitmask)
        {
            lock (_sendLock)
            {
                foreach (var entry in _pending)
                {
                    if (TezAckTracker.IsAcked(ackSeq, bitmask, entry.Key))
                    {
                        _pendingDone.Add(entry.Key);
                    }
                }
                RemoveDone();
            }
        }

        void ForgetPending(bool roomRequestsOnly)
        {
            lock (_sendLock)
            {
                foreach (var entry in _pending)
                {
                    if (!roomRequestsOnly || entry.Value.RoomRequest)
                    {
                        _pendingDone.Add(entry.Key);
                    }
                }
                RemoveDone();
            }
        }

        void RemoveDone()
        {
            foreach (uint seq in _pendingDone)
            {
                _pending.Remove(seq);
            }
            _pendingDone.Clear();
        }

        void EnqueueDisconnected(TezDisconnectReason reason, string detail)
        {
            _running = false;
            if (State != TezClientState.Disconnected)
            {
                var rec = TakeRecord();
                rec.Type = TezEventType.Disconnected;
                rec.DiscReason = reason;
                rec.Detail = detail;
                _events.Enqueue(rec);
            }
            Log($"disconnected ({reason}): {detail}");
        }

        // ── send helpers ──────────────────────────────────────────────────

        void SendHello()
        {
            var m = default(TezMessage);
            m.Kind = TezMsgKind.Hello;
            m.Token = _config.Token;
            m.TokenLength = _config.Token?.Length ?? 0;
            SendEncoded(ref m, 0);
            _helloSentAt = _clock.Elapsed.TotalSeconds;
            if (_firstHelloAt < 0)
            {
                _firstHelloAt = _helloSentAt;
            }
        }

        void SendPing(double now)
        {
            var m = default(TezMessage);
            m.Kind = TezMsgKind.Ping;
            m.PingToken = (ulong)(now * 1_000_000.0);
            SendEncoded(ref m, 0);
            _lastPingSentAt = now;
        }

        void SendAck(uint received)
        {
            _ackTracker.GetAck(received, out uint seq, out uint mask);
            var m = default(TezMessage);
            m.Kind = TezMsgKind.Ack;
            m.AckSeq = seq;
            m.AckBitmask = mask;
            SendEncoded(ref m, 0);
        }

        void SendJoin()
        {
            var m = default(TezMessage);
            m.Kind = TezMsgKind.JoinRoom;
            m.Text = _pendingRoomName;
            SendEncoded(ref m, NextReliableSeq());
            _joinSentAt = _clock.Elapsed.TotalSeconds;
        }

        uint NextReliableSeq()
        {
            uint seq = (uint)Interlocked.Increment(ref _reliableSeq);
            return seq == 0 ? NextReliableSeq() : seq;
        }

        void SendEncoded(ref TezMessage m, uint seq)
        {
            lock (_sendLock)
            {
                int len;
                try
                {
                    len = TezCodec.Encode(ref m, seq, _sendBuf);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[Tez] {m.Kind} was not sent: {e.Message}");
                    return;
                }
                if (seq != 0)
                {
                    bool roomRequest = m.Kind == TezMsgKind.JoinRoom || m.Kind == TezMsgKind.LeaveRoom;
                    if (roomRequest)
                    {
                        // A lost older room request resent after this one would undo it.
                        ForgetPending(roomRequestsOnly: true);
                    }
                    var copy = new byte[len];
                    Buffer.BlockCopy(_sendBuf, 0, copy, 0, len);
                    _pending[seq] = new PendingReliable
                    {
                        Data = copy,
                        SentAt = _clock.Elapsed.TotalSeconds,
                        RoomRequest = roomRequest,
                    };
                }
                Transmit(_sendBuf, len);
            }
        }

        void Transmit(byte[] data, int length)
        {
            try
            {
                _transport.Send(data, length);
                Interlocked.Increment(ref _packetsOut);
                Interlocked.Add(ref _bytesOut, length);
            }
            catch (Exception)
            {
                Interlocked.Increment(ref _sendErrors);
            }
        }

        // ── pooling ──────────────────────────────────────────────────────

        TezEventRecord TakeRecord()
        {
            lock (_recordPoolLock)
            {
                if (_recordPool.Count > 0)
                {
                    return _recordPool.Pop();
                }
            }
            return new TezEventRecord();
        }

        void ReturnRecord(TezEventRecord rec)
        {
            rec.Text = null;
            rec.Detail = null;
            rec.Data = null;
            rec.Snapshot = null;
            lock (_recordPoolLock)
            {
                if (_recordPool.Count < 256)
                {
                    _recordPool.Push(rec);
                }
            }
        }

        TezSnapshotData TakeSnapshot()
        {
            lock (_snapshotPoolLock)
            {
                if (_snapshotPool.Count > 0)
                {
                    return _snapshotPool.Pop();
                }
            }
            return new TezSnapshotData();
        }

        void ReturnSnapshot(TezSnapshotData snap)
        {
            lock (_snapshotPoolLock)
            {
                if (_snapshotPool.Count < 64)
                {
                    _snapshotPool.Push(snap);
                }
            }
        }

        // ── misc ──────────────────────────────────────────────────────────

        void SetState(TezClientState state)
        {
            Volatile.Write(ref _state, (int)state);
        }

        void Log(string message)
        {
            if (_config.DebugLogs)
            {
                Debug.Log($"[Tez] {message}");
            }
        }
    }
}
