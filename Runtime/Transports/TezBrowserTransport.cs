using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using Tez.Browser;
using Debug = UnityEngine.Debug;

namespace Tez.Transports
{
    /// <summary>
    /// The WebSocket tunnel for WebGL builds: same framing and redirect
    /// handling as <see cref="TezWebSocketTransport"/>, over the page's own
    /// WebSocket and without threads. The client picks it by itself in a
    /// WebGL player.
    /// </summary>
    public sealed class TezBrowserTransport : ITezPolledTransport, ITezRepointable, IDisposable
    {
        readonly Func<ITezBrowserSocket> _dial;
        readonly Stopwatch _repointClock = new Stopwatch(); // running while a repoint is unanswered

        ITezBrowserSocket _socket;
        string _repointAddr;
        string _boundAddr;
        bool _disposed;

#if UNITY_WEBGL && !UNITY_EDITOR
        /// <param name="url">ws:// or wss:// bridge URL. A page served over https can only use wss://.</param>
        public TezBrowserTransport(string url)
        {
            if (string.IsNullOrEmpty(url))
            {
                throw new ArgumentException("WebSocket tunnel URL is required.", nameof(url));
            }
            _dial = () => new TezBrowserSocket(url);
        }
#endif

        internal TezBrowserTransport(Func<ITezBrowserSocket> dial)
        {
            _dial = dial;
        }

        /// <inheritdoc/>
        public bool IsReady
        {
            get
            {
                if (_repointClock.IsRunning && _repointClock.ElapsedMilliseconds >= TezTunnelControl.RepointAckTimeoutMs)
                {
                    _repointClock.Reset();
                    Debug.LogWarning($"[Tez] repoint to {_repointAddr}: no bridge ack within {TezTunnelControl.RepointAckTimeoutMs} ms");
                }
                return !_repointClock.IsRunning && _socket != null && _socket.State == TezBrowserSocketState.Open;
            }
        }

        /// <summary>Start dialing the bridge. The arguments are unused: the bridge knows its engine.</summary>
        public void Open(string host, int port)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(TezBrowserTransport));
            }
            if (_socket == null)
            {
                _socket = _dial();
            }
        }

        /// <inheritdoc/>
        public int Receive(byte[] buffer)
        {
            while (_socket != null)
            {
                int length = _socket.NextFrame(out bool isText);
                if (length < 0)
                {
                    if (_socket.State == TezBrowserSocketState.Closed)
                    {
                        throw new IOException($"tez tunnel: {_socket.Error}");
                    }
                    return 0;
                }
                if (isText)
                {
                    var text = new byte[length];
                    _socket.ReadFrame(text);
                    HandleControlText(Encoding.UTF8.GetString(text));
                    continue;
                }
                int n = _socket.ReadFrame(buffer);
                if (n > 0 && !_repointClock.IsRunning) // during a repoint: still from the old node
                {
                    return n;
                }
            }
            return 0;
        }

        /// <inheritdoc/>
        public void Send(byte[] data, int length)
        {
            Send(data, length, isText: false);
        }

        /// <summary>
        /// Ask the bridge to point the tunnel at another engine node.
        /// <see cref="IsReady"/> is false until it answers.
        /// </summary>
        public void Repoint(string host, int port)
        {
            string addr = host + ":" + port;
            if (_boundAddr == addr)
            {
                return;
            }
            byte[] frame = Encoding.UTF8.GetBytes(TezTunnelControl.Repoint(addr));
            try
            {
                Send(frame, frame.Length, isText: true);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Tez] repoint to {addr} failed to send: {e.Message}");
                return;
            }
            _repointAddr = addr;
            _repointClock.Restart();
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            _disposed = true;
            _repointClock.Reset();
            _socket?.Dispose();
            _socket = null;
        }

        void Send(byte[] data, int length, bool isText)
        {
            if (_socket == null)
            {
                throw new IOException("tez tunnel is not connected");
            }
            _socket.Send(data, length, isText);
        }

        void HandleControlText(string json)
        {
            if (!_repointClock.IsRunning || !TezTunnelControl.TryReadRepointAck(json, out bool ok, out string error))
            {
                return;
            }
            _repointClock.Reset();
            if (ok)
            {
                _boundAddr = _repointAddr;
            }
            else
            {
                Debug.LogWarning($"[Tez] repoint to {_repointAddr} rejected: {error ?? "unknown error"}");
            }
        }
    }
}
