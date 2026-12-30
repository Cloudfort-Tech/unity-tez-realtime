using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Tez.Transports
{
    /// <summary>
    /// WebSocket datagram-tunnel transport — the TCP path to a Tez
    /// engine for networks that block UDP. A TezBridge process
    /// relays one raw Tez datagram per binary WebSocket frame between the
    /// client and the engine; the bridge never decodes the protocol, so
    /// every SDK feature works through it unchanged.
    ///
    /// Framing contract with the bridge (mirrors the JS SDK's
    /// <c>WebSocketTunnelTransport</c>):
    /// - Binary frame = exactly one raw Tez datagram, unmodified (max 1400
    ///   bytes, the protocol cap).
    /// - Text frame = application control channel (JSON). Only
    ///   <c>{"type":"tez:repoint",...}</c> replies are interpreted (see
    ///   <see cref="Repoint"/>); every other text frame is ignored.
    ///
    /// <see cref="Open"/> dials the bridge URL once; subsequent calls (e.g.
    /// when the client follows a <c>RoomRedirect</c>) send a repoint control
    /// frame instead of reconnecting, so the tunnel session — and the
    /// bridge's TCP leg — survives cluster hops. The initial host:port
    /// arguments are ignored: the bridge uses its own configured default
    /// engine (set <c>WsUrl</c> per deployment, like the JS SDK's
    /// <c>bridgeUrl</c>).
    ///
    /// Implements <see cref="ITezRepointable"/> (transparent redirect hops)
    /// and <see cref="IDisposable"/> (teardown, as the client's Disconnect
    /// path expects).
    /// </summary>
    public sealed class TezWebSocketTransport : ITezTransport, ITezRepointable, IDisposable
    {
        /// <summary>Connect budget for the initial WebSocket handshake.</summary>
        const int ConnectTimeoutMs = 10_000;

        /// <summary>Per-frame send budget; a wedged tunnel surfaces as a send error.</summary>
        const int SendTimeoutMs = 5_000;

        /// <summary>How long Repoint waits for the bridge's ack control frame.</summary>
        const int RepointAckTimeoutMs = 3_000;

        /// <summary>Poll window for Receive — matches the UDP transport's 50 ms socket timeout.</summary>
        const int ReceivePollMs = 50;

        readonly string _url;
        readonly ConcurrentQueue<byte[]> _datagrams = new ConcurrentQueue<byte[]>();
        readonly object _sendLock = new object();
        readonly ManualResetEventSlim _repointAck = new ManualResetEventSlim(false);

        ClientWebSocket _ws;
        CancellationTokenSource _cts;

        volatile bool _open;
        int _disposed;
        string _fault;

        volatile bool _repointOk;
        volatile string _repointError;
        volatile string _boundAddr;

        /// <summary>
        /// Create a tunnel transport toward the given bridge endpoint.
        /// </summary>
        /// <param name="url">
        /// ws:// or wss:// bridge URL, e.g. <c>wss://tez.cloudfort.ir/tez</c>.
        /// </param>
        public TezWebSocketTransport(string url)
        {
            if (string.IsNullOrEmpty(url))
            {
                throw new ArgumentException("WebSocket tunnel URL is required.", nameof(url));
            }
            _url = url;
        }

        /// <summary>
        /// First call dials the bridge (blocking, 10 s budget) and starts the
        /// background receive pump. Calls with a new host:port while already
        /// connected translate to a repoint control frame instead of a
        /// reconnect, keeping the tunnel session alive.
        /// </summary>
        public void Open(string host, int port)
        {
            if (Volatile.Read(ref _open))
            {
                Repoint(host, port);
                return;
            }

            var ws = new ClientWebSocket();
            var cts = new CancellationTokenSource();
            try
            {
                var connect = ws.ConnectAsync(new Uri(_url), cts.Token);
                if (!connect.Wait(ConnectTimeoutMs))
                {
                    throw new WebSocketException($"tez tunnel connect timeout: {_url}");
                }
            }
            catch (AggregateException e)
            {
                try { ws.Abort(); } catch { }
                ws.Dispose();
                cts.Dispose();
                throw new WebSocketException($"tez tunnel connection failed: {_url} ({e.GetBaseException().Message})");
            }
            catch
            {
                try { ws.Abort(); } catch { }
                ws.Dispose();
                cts.Dispose();
                throw;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                ws.Abort(); // closed while dialing
                ws.Dispose();
                cts.Dispose();
                throw new ObjectDisposedException(nameof(TezWebSocketTransport));
            }

            _ws = ws;
            _cts = cts;
            Volatile.Write(ref _fault, null);
            _open = true;
            _ = Task.Run(() => ReceiveLoopAsync(ws, cts.Token));
        }

        /// <summary>
        /// Dequeue the next tunnelled datagram, waiting up to the 50 ms poll
        /// window (so the client loop keeps ticking, exactly like the UDP
        /// transport's socket timeout). Returns 0 when nothing arrived;
        /// throws once the tunnel has failed and no datagrams remain.
        /// </summary>
        public int Receive(byte[] buffer)
        {
            int start = Environment.TickCount;
            while (true)
            {
                if (_datagrams.TryDequeue(out byte[] datagram))
                {
                    int n = Math.Min(datagram.Length, buffer.Length);
                    Buffer.BlockCopy(datagram, 0, buffer, 0, n);
                    return n;
                }

                string fault = Volatile.Read(ref _fault);
                if (fault != null)
                {
                    // Fatal and drained: surface it so the client reports a
                    // transport error. (Locally disposed tunnels stay fault-
                    // free; the loop exits on its running flag instead.)
                    throw new WebSocketException(fault);
                }

                if (Environment.TickCount - start >= ReceivePollMs)
                {
                    return 0;
                }
                Thread.Sleep(2);
            }
        }

        /// <summary>
        /// Send one datagram as a single binary frame. Thread-safe; blocks
        /// until the frame is handed to the socket or the send budget runs
        /// out (the client counts the error and keeps its timers running).
        /// </summary>
        public void Send(byte[] data, int length)
        {
            lock (_sendLock)
            {
                var ws = _ws;
                if (ws == null || ws.State != WebSocketState.Open)
                {
                    throw new WebSocketException("tez tunnel is not connected");
                }
                try
                {
                    var send = ws.SendAsync(new ArraySegment<byte>(data, 0, length),
                        WebSocketMessageType.Binary, true, CancellationToken.None);
                    if (!send.Wait(SendTimeoutMs))
                    {
                        throw new WebSocketException("tez tunnel send timed out");
                    }
                }
                catch (AggregateException e)
                {
                    throw new WebSocketException($"tez tunnel send failed: {e.GetBaseException().Message}");
                }
            }
        }

        /// <summary>
        /// Ask the bridge to re-point this tunnel's UDP leg at
        /// <c>host:port</c> (the redirect hop used by clustered engines) and
        /// wait for its <c>ok</c> acknowledgement so a re-handshake sent
        /// immediately afterwards lands on the new node. Failures are logged,
        /// not thrown: the client's handshake/silence watchdogs then end the
        /// session with a proper disconnect reason, like the JS SDK.
        /// </summary>
        public void Repoint(string host, int port)
        {
            string addr = host + ":" + port;
            if (_boundAddr == addr)
            {
                return; // Already pointed there (e.g. duplicate redirect echo).
            }
            _repointAck.Reset();
            _repointOk = false;
            _repointError = null;

            try
            {
                SendControl("{\"type\":\"tez:repoint\",\"addr\":\"" + addr + "\"}");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Tez] repoint to {addr} failed to send: {e.Message}");
                return;
            }

            if (!TryWaitRepointAck(RepointAckTimeoutMs, out bool ok, out string error))
            {
                Debug.LogWarning($"[Tez] repoint to {addr}: no bridge ack within {RepointAckTimeoutMs} ms");
                return;
            }
            if (!ok)
            {
                Debug.LogWarning($"[Tez] repoint to {addr} rejected: {error ?? "unknown error"}");
                return;
            }
            _boundAddr = addr;
        }

        /// <summary>
        /// Wait for the bridge's reply to the last repoint control frame.
        /// Returns false on timeout. Normally only needed by
        /// <see cref="Repoint"/>, which waits internally.
        /// </summary>
        public bool TryWaitRepointAck(int timeoutMs, out bool ok, out string error)
        {
            bool signaled = _repointAck.Wait(timeoutMs);
            ok = _repointOk;
            error = _repointError;
            return signaled;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            _open = false;

            var ws = _ws;
            _ws = null;
            var cts = _cts;
            _cts = null;

            try { cts?.Cancel(); } catch { }
            try { ws?.Abort(); } catch { }
            try { cts?.Dispose(); } catch { }
            try { ws?.Dispose(); } catch { }

            while (_datagrams.TryDequeue(out _))
            {
                // Drop anything still buffered.
            }
            _repointAck.Set();
        }

        // ── internals ─────────────────────────────────────────────────────

        void SendControl(string json)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            lock (_sendLock)
            {
                var ws = _ws;
                if (ws == null || ws.State != WebSocketState.Open)
                {
                    throw new WebSocketException("tez tunnel is not connected");
                }
                try
                {
                    var send = ws.SendAsync(new ArraySegment<byte>(bytes),
                        WebSocketMessageType.Text, true, CancellationToken.None);
                    if (!send.Wait(SendTimeoutMs))
                    {
                        throw new WebSocketException("tez tunnel control send timed out");
                    }
                }
                catch (AggregateException e)
                {
                    throw new WebSocketException($"tez tunnel control send failed: {e.GetBaseException().Message}");
                }
            }
        }

        async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
        {
            var frame = new byte[8192];
            try
            {
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    MemoryStream binary = null;
                    StringBuilder text = null;
                    WebSocketReceiveResult result;

                    do
                    {
                        result = await ws.ReceiveAsync(new ArraySegment<byte>(frame), ct);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            Fail("tez tunnel closed by the bridge");
                            return;
                        }
                        if (result.MessageType == WebSocketMessageType.Binary)
                        {
                            if (binary == null)
                            {
                                binary = new MemoryStream();
                            }
                            binary.Write(frame, 0, result.Count);
                        }
                        else
                        {
                            if (text == null)
                            {
                                text = new StringBuilder();
                            }
                            text.Append(Encoding.UTF8.GetString(frame, 0, result.Count));
                        }
                    }
                    while (!result.EndOfMessage);

                    if (binary != null)
                    {
                        if (binary.Length > 0)
                        {
                            _datagrams.Enqueue(binary.ToArray());
                        }
                        binary.Dispose();
                    }
                    else if (text != null)
                    {
                        HandleControlText(text.ToString());
                    }
                }

                if (!ct.IsCancellationRequested)
                {
                    Fail("tez tunnel closed");
                }
            }
            catch (OperationCanceledException)
            {
                // Local teardown (Dispose): not a fault — the client loop
                // exits via its running flag.
            }
            catch (WebSocketException e)
            {
                Fail($"tez tunnel failed: {e.Message}");
            }
            catch (Exception e)
            {
                if (!ct.IsCancellationRequested)
                {
                    Fail($"tez tunnel failed: {e.Message}");
                }
            }
        }

        void HandleControlText(string json)
        {
            // Text frames are the application control channel; only the
            // bridge's repoint replies concern us. Ignore everything else.
            if (json.IndexOf("tez:repoint", StringComparison.Ordinal) < 0)
            {
                return;
            }

            try
            {
                var ack = JsonUtility.FromJson<RepointAckMessage>(json);
                if (ack != null && ack.type == "tez:repoint")
                {
                    if (ack.ok)
                    {
                        // Whatever is still queued came from the old node.
                        while (_datagrams.TryDequeue(out _)) { }
                    }
                    _repointOk = ack.ok;
                    _repointError = ack.error;
                    _repointAck.Set();
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Tez] unreadable repoint control frame: {e.Message}");
            }
        }

        void Fail(string message)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            Volatile.Write(ref _fault, message);
            _open = false;
        }

        [Serializable]
        sealed class RepointAckMessage
        {
            public string type;
            public string addr;
            public bool ok;
            public string error;
        }
    }
}
