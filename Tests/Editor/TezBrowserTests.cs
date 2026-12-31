using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Tez.Browser;
using Tez.Channels;
using Tez.Protocol;
using Tez.Transports;

namespace Tez.Tests
{
    /// <summary>The WebGL path: no threads, everything polled. The page's WebSocket is scripted.</summary>
    public class TezBrowserTests
    {
        sealed class FakeSocket : ITezBrowserSocket
        {
            readonly Queue<KeyValuePair<bool, byte[]>> _frames = new Queue<KeyValuePair<bool, byte[]>>();

            public readonly List<TezMsgKind> Datagrams = new List<TezMsgKind>();
            public readonly List<string> Texts = new List<string>();
            public bool Disposed;

            public TezBrowserSocketState State { get; set; }
            public string Error { get; set; } = "";

            public int NextFrame(out bool isText)
            {
                isText = _frames.Count > 0 && _frames.Peek().Key;
                return _frames.Count > 0 ? _frames.Peek().Value.Length : -1;
            }

            public int ReadFrame(byte[] buffer)
            {
                byte[] frame = _frames.Dequeue().Value;
                Buffer.BlockCopy(frame, 0, buffer, 0, frame.Length);
                return frame.Length;
            }

            public void Send(byte[] data, int length, bool isText)
            {
                if (State != TezBrowserSocketState.Open) throw new IOException("not open");
                if (isText) Texts.Add(Encoding.UTF8.GetString(data, 0, length));
                else Datagrams.Add((TezMsgKind)data[3]);
            }

            public void Dispose() => Disposed = true;

            public void Text(string text) => _frames.Enqueue(new KeyValuePair<bool, byte[]>(true, Encoding.UTF8.GetBytes(text)));

            public void Datagram(TezMsgKind kind, uint seq, IEnumerable<byte> payload)
            {
                _frames.Enqueue(new KeyValuePair<bool, byte[]>(false, new byte[] { 0xE2, 0x07, 2, (byte)kind }
                    .Concat(BitConverter.GetBytes(seq)).Concat(payload).ToArray()));
            }

            public void Welcome(uint peer) => Datagram(TezMsgKind.Welcome, 0, BitConverter.GetBytes(peer).Concat(new byte[] { 30 }));

            public void Redirect(string addr)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(addr);
                Datagram(TezMsgKind.RoomRedirect, 0, BitConverter.GetBytes((ushort)bytes.Length).Concat(bytes));
            }
        }

        FakeSocket _socket;
        TezClient _client;

        void Start(float handshakeTimeout = 10f)
        {
            _socket = new FakeSocket();
            _client = new TezClient(new TezClientConfig { Room = "a", HandshakeTimeoutSec = handshakeTimeout },
                new TezBrowserTransport(() => _socket));
            _client.Connect();
        }

        void Open()
        {
            _socket.State = TezBrowserSocketState.Open;
            _client.Pump();
        }

        [TearDown]
        public void TearDown() => _client?.Dispose();

        [Test]
        public void HandshakeWaitsForTheSocketAndRunsInsidePump()
        {
            Start();
            _client.Pump();
            Assert.IsEmpty(_socket.Datagrams);

            Open();
            CollectionAssert.AreEqual(new[] { TezMsgKind.Hello }, _socket.Datagrams);

            uint peer = 0;
            _client.Connected += e => peer = e.PeerId;
            _socket.Welcome(7);
            _client.Pump();
            Assert.AreEqual(7, peer);
            CollectionAssert.Contains(_socket.Datagrams, TezMsgKind.JoinRoom);

            _socket.Datagram(TezMsgKind.RoomJoined, 1, BitConverter.GetBytes(5u));
            _client.Pump();
            Assert.AreEqual(TezClientState.JoinedRoom, _client.State);
            CollectionAssert.Contains(_socket.Datagrams, TezMsgKind.Ack);
        }

        [Test]
        public void FailedConnectionIsReportedOnce()
        {
            Start();
            var details = new List<string>();
            _client.Disconnected += e => details.Add(e.Detail);
            _socket.Error = "could not connect (code 1006)";
            _socket.State = TezBrowserSocketState.Closed;
            _client.Pump();
            _client.Pump();
            Assert.AreEqual(1, details.Count);
            StringAssert.Contains("1006", details[0]);
        }

        [Test]
        public void SocketThatNeverOpensTimesOut()
        {
            Start(handshakeTimeout: 0.02f);
            var reasons = new List<TezDisconnectReason>();
            _client.Disconnected += e => reasons.Add(e.Reason);
            Thread.Sleep(40);
            _client.Pump();
            CollectionAssert.AreEqual(new[] { TezDisconnectReason.HandshakeTimeout }, reasons);
        }

        [Test]
        public void PacketsReceivedBeforeTheCloseAreStillDelivered()
        {
            Start();
            Open();
            uint peer = 0;
            _client.Connected += e => peer = e.PeerId;
            _socket.Welcome(7);
            _socket.State = TezBrowserSocketState.Closed;
            _client.Pump();
            Assert.AreEqual(7, peer);
            Assert.AreEqual(TezClientState.Disconnected, _client.State);
        }

        [Test]
        public void RedirectWaitsForTheBridgeBeforeTheNewHandshake()
        {
            Start();
            Open();
            _socket.Welcome(7);
            _client.Pump();
            _socket.Datagrams.Clear();

            _socket.Redirect("10.0.0.2:9000");
            _client.Pump();
            Assert.AreEqual(1, _socket.Texts.Count);
            StringAssert.Contains("10.0.0.2:9000", _socket.Texts[0]);
            CollectionAssert.DoesNotContain(_socket.Datagrams, TezMsgKind.Hello);

            _socket.Welcome(7); // late packet of the old node
            _client.Pump();
            Assert.AreEqual(TezClientState.Connecting, _client.State);

            _socket.Text("{\"type\":\"tez:repoint\",\"addr\":\"10.0.0.2:9000\",\"ok\":true}");
            _client.Pump();
            CollectionAssert.Contains(_socket.Datagrams, TezMsgKind.Hello);
            _socket.Welcome(8);
            _client.Pump();
            Assert.AreEqual(8, _client.PeerId);
            CollectionAssert.Contains(_socket.Datagrams, TezMsgKind.JoinRoom);
        }

        [Test]
        public void SessionOfALateHelloIsTakenOverAndItsRoomRejoined()
        {
            Start();
            Open();
            var peers = new List<uint>();
            _client.Connected += e => peers.Add(e.PeerId);
            int Joins() => _socket.Datagrams.Count(k => k == TezMsgKind.JoinRoom);
            _socket.Welcome(7);
            _client.Pump();

            // The JoinRoom sent after the first Welcome is still on its way.
            _socket.Welcome(8);
            _client.Pump();
            Assert.AreEqual(8, _client.PeerId);
            Assert.AreEqual(1, Joins());
            _socket.Datagram(TezMsgKind.RoomJoined, 1, BitConverter.GetBytes(5u));
            _client.Pump();
            Assert.AreEqual(TezClientState.JoinedRoom, _client.State);

            // It was already answered: the new session is in no room.
            _socket.Welcome(9);
            _client.Pump();
            Assert.AreEqual(TezClientState.Connected, _client.State);
            Assert.AreEqual(2, Joins());
            CollectionAssert.AreEqual(new uint[] { 7, 8, 9 }, peers);

            _socket.Welcome(9); // an echo changes nothing
            _client.Pump();
            Assert.AreEqual(3, peers.Count);
        }

        [Test]
        public void SlowLinksWaitTwoRoundTripsBeforeResending()
        {
            Start();
            Open();
            Thread.Sleep(200); // the Welcome takes 200 ms
            _socket.Welcome(7);
            _client.Pump();
            int Joins() => _socket.Datagrams.Count(k => k == TezMsgKind.JoinRoom);
            Thread.Sleep(280);
            _client.Pump();
            Assert.AreEqual(1, Joins());
            Thread.Sleep(250);
            _client.Pump();
            Assert.AreEqual(2, Joins());
        }

        [Test]
        public void PacketTooOldForTheBitmaskIsAckedOnItsOwn()
        {
            var tracker = new TezAckTracker();
            tracker.Observe(40);
            tracker.Observe(8);
            tracker.GetAck(8, out uint seq, out uint mask);
            Assert.AreEqual(8, seq);
            Assert.AreEqual(1, mask);
            tracker.Observe(9);
            tracker.GetAck(9, out seq, out mask);
            Assert.AreEqual(40, seq);
            Assert.AreEqual(0x80000001u, mask);
        }

        [Test]
        public void DisposeClosesTheSocket()
        {
            Start();
            Open();
            _client.Dispose();
            Assert.IsTrue(_socket.Disposed);
        }

        static T Wait<T>(Task<T> task)
        {
            Assert.IsTrue(task.Wait(2000), "timed out");
            return task.Result;
        }

        [Test]
        public void ChannelsSocketPollsForMessages()
        {
            // Off the main thread: a blocked editor loop would never resume the polling.
            string received = Wait(Task.Run(async () =>
            {
                var socket = new FakeSocket();
                var channels = new TezChannelsBrowserSocket(_ => socket);
                Task connecting = channels.Connect("ws://x", CancellationToken.None);
                Assert.IsFalse(connecting.IsCompleted);
                socket.State = TezBrowserSocketState.Open;
                await connecting;

                channels.Send("سلام");
                Assert.AreEqual("سلام", socket.Texts[0]);
                socket.Text("درود");
                return await channels.Receive(CancellationToken.None);
            }));
            Assert.AreEqual("درود", received);
        }

        [Test]
        public void ChannelsSocketReportsAFailedConnection()
        {
            string error = Wait(Task.Run(async () =>
            {
                var socket = new FakeSocket { State = TezBrowserSocketState.Closed, Error = "bad url" };
                try
                {
                    await new TezChannelsBrowserSocket(_ => socket).Connect("x", CancellationToken.None);
                    return null;
                }
                catch (Exception e)
                {
                    return e.Message;
                }
            }));
            Assert.AreEqual("bad url", error);
        }
    }
}
