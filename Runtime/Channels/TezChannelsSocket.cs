using System;
using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Tez.Browser;

namespace Tez.Channels
{
    /// <summary>One WebSocket connection of the channels client, carrying whole text messages.</summary>
    internal abstract class TezChannelsSocket : IDisposable
    {
        internal static TezChannelsSocket Create()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return new TezChannelsBrowserSocket(url => new TezBrowserSocket(url));
#else
            return new TezChannelsNativeSocket();
#endif
        }

        /// <summary>
        /// Task.Delay, except in WebGL players, where timers never fire: there
        /// it checks the clock once per frame.
        /// </summary>
        internal static async Task Delay(float seconds)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed.TotalSeconds < seconds)
            {
                await Task.Yield();
            }
#else
            await Task.Delay(TimeSpan.FromSeconds(seconds));
#endif
        }

        internal abstract bool IsOpen { get; }

        internal abstract Task Connect(string url, CancellationToken ct);

        /// <summary>The next message, or null once the server closed the connection. Throws when it is lost.</summary>
        internal abstract Task<string> Receive(CancellationToken ct);

        internal abstract void Send(string message);

        /// <summary>Say goodbye to the server, as far as that takes no longer than a second.</summary>
        internal abstract void Close();

        public abstract void Dispose();
    }

    /// <summary>Over System.Net.WebSockets: editor and native players.</summary>
    internal sealed class TezChannelsNativeSocket : TezChannelsSocket
    {
        readonly ClientWebSocket _ws = new ClientWebSocket();
        readonly object _sendLock = new object();
        readonly byte[] _buffer = new byte[16384];
        readonly MemoryStream _message = new MemoryStream();

        internal override bool IsOpen => _ws.State == WebSocketState.Open;

        internal override Task Connect(string url, CancellationToken ct)
        {
            return _ws.ConnectAsync(new Uri(url), ct);
        }

        internal override async Task<string> Receive(CancellationToken ct)
        {
            // Decode only the whole message: a character may span two reads.
            _message.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await _ws.ReceiveAsync(new ArraySegment<byte>(_buffer), ct);
                _message.Write(_buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            return result.MessageType == WebSocketMessageType.Close
                ? null
                : Encoding.UTF8.GetString(_message.GetBuffer(), 0, (int)_message.Length);
        }

        internal override void Send(string message)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(message);
            lock (_sendLock)
            {
                _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text,
                    true, CancellationToken.None).GetAwaiter().GetResult();
            }
        }

        internal override void Close()
        {
            try
            {
                if (_ws.State == WebSocketState.Open)
                {
                    _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "client disconnect",
                        CancellationToken.None).Wait(TimeSpan.FromSeconds(1));
                }
            }
            catch { }
        }

        public override void Dispose()
        {
            _ws.Dispose();
        }
    }

    /// <summary>Over the page's WebSocket, polled once per frame: WebGL players.</summary>
    internal sealed class TezChannelsBrowserSocket : TezChannelsSocket
    {
        readonly Func<string, ITezBrowserSocket> _dial;
        ITezBrowserSocket _socket;

        internal TezChannelsBrowserSocket(Func<string, ITezBrowserSocket> dial)
        {
            _dial = dial;
        }

        internal override bool IsOpen => _socket != null && _socket.State == TezBrowserSocketState.Open;

        internal override async Task Connect(string url, CancellationToken ct)
        {
            var socket = _socket = _dial(url);
            while (socket.State == TezBrowserSocketState.Connecting)
            {
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
            }
            if (socket.State != TezBrowserSocketState.Open)
            {
                throw new IOException(socket.Error);
            }
        }

        internal override async Task<string> Receive(CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int length = _socket.NextFrame(out _);
                if (length >= 0)
                {
                    var bytes = new byte[length];
                    _socket.ReadFrame(bytes);
                    return Encoding.UTF8.GetString(bytes);
                }
                if (_socket.State == TezBrowserSocketState.Closed)
                {
                    throw new IOException(_socket.Error);
                }
                await Task.Yield();
            }
        }

        internal override void Send(string message)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(message);
            _socket.Send(bytes, bytes.Length, isText: true);
        }

        internal override void Close() { } // Dispose sends the close frame

        public override void Dispose()
        {
            _socket?.Dispose();
        }
    }
}
