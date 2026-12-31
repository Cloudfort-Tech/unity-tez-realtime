using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using NUnit.Framework;
using Tez.Protocol;
using Tez.Transports;
using UnityEngine;

namespace Tez.Tests
{
    /// <summary>TezClient behavior against a scripted engine; no network involved.</summary>
    public class TezClientTests
    {
        /// <summary>Records what the client sends and answers like the engine.</summary>
        sealed class FakeEngine : ITezTransport
        {
            public struct Packet
            {
                public TezMsgKind Kind;
                public uint Seq;
                public string Text;
                public byte[] Data;
            }

            readonly BlockingCollection<byte[]> _toClient = new BlockingCollection<byte[]>();
            readonly ConcurrentQueue<Packet> _sent = new ConcurrentQueue<Packet>();

            public volatile bool Acks = true;
            public volatile string Rejects = "";
            uint _seq;

            public Packet[] Sent => _sent.ToArray();
            public int CountOf(TezMsgKind kind) => Sent.Count(p => p.Kind == kind);

            public void Open(string host, int port) { }

            public int Receive(byte[] buffer)
            {
                if (!_toClient.TryTake(out var packet, 5))
                {
                    return 0;
                }
                Buffer.BlockCopy(packet, 0, buffer, 0, packet.Length);
                return packet.Length;
            }

            public void Send(byte[] data, int length)
            {
                // The codec decodes only what the server sends; read the client's messages here.
                var packet = new Packet
                {
                    Kind = (TezMsgKind)data[3],
                    Seq = BitConverter.ToUInt32(data, 4),
                };
                if (packet.Kind == TezMsgKind.JoinRoom || packet.Kind == TezMsgKind.Chat)
                {
                    packet.Text = Encoding.UTF8.GetString(data, 10, length - 10);
                }
                if (packet.Kind == TezMsgKind.Custom)
                {
                    packet.Data = data.Skip(12).Take(length - 12).ToArray();
                }
                _sent.Enqueue(packet);

                if (packet.Kind == TezMsgKind.Hello)
                {
                    ToClient(TezMsgKind.Welcome, 0, U32(7).Concat(new byte[] { 30 }));
                }
                if (packet.Kind == TezMsgKind.JoinRoom && packet.Text != Rejects)
                {
                    ToClient(TezMsgKind.RoomJoined, ++_seq, U32((uint)packet.Text.Length));
                }
                if (packet.Seq != 0 && Acks)
                {
                    ToClient(TezMsgKind.Ack, 0, U32(packet.Seq).Concat(U32(1)));
                }
            }

            public void Chat(string text, uint seq)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                ToClient(TezMsgKind.Event, seq, new byte[] { 3 }.Concat(U32(9)).Concat(U32(1))
                    .Concat(BitConverter.GetBytes((ushort)bytes.Length)).Concat(bytes));
            }

            void ToClient(TezMsgKind kind, uint seq, IEnumerable<byte> payload)
            {
                _toClient.Add(new byte[] { 0xE2, 0x07, 2, (byte)kind }.Concat(U32(seq)).Concat(payload).ToArray());
            }

            static byte[] U32(uint value) => BitConverter.GetBytes(value);
        }

        FakeEngine _engine;
        TezClient _client;

        void Start(Action<TezClientConfig> configure = null)
        {
            var config = new TezClientConfig { Room = "a", RetransmitIntervalSec = 0.03f, JoinTimeoutSec = 0.05f };
            configure?.Invoke(config);
            _engine = _engine ?? new FakeEngine();
            _client = new TezClient(config, _engine);
            _client.Connect();
        }

        void PumpUntil(Func<bool> condition, string what)
        {
            for (int i = 0; i < 600; i++)
            {
                _client.Pump();
                if (condition())
                {
                    return;
                }
                Thread.Sleep(5);
            }
            Assert.Fail("timed out: " + what);
        }

        void PumpFor(int ms)
        {
            for (int i = 0; i < ms / 5; i++)
            {
                _client.Pump();
                Thread.Sleep(5);
            }
        }

        void Join() => PumpUntil(() => _client.State == TezClientState.JoinedRoom, "join");

        [TearDown]
        public void TearDown()
        {
            _client?.Dispose();
            _client = null;
            _engine = null;
        }

        [Test]
        public void UnackedMessagesAreResentUntilAcked()
        {
            Start();
            Join();
            _engine.Acks = false;
            _client.SendChat("hi");
            PumpUntil(() => _engine.CountOf(TezMsgKind.Chat) >= 3, "resends");
            Assert.AreEqual(1, _engine.Sent.Where(p => p.Kind == TezMsgKind.Chat).Select(p => p.Seq).Distinct().Count());

            _engine.Acks = true;
            PumpFor(100); // the next resend is acked
            int sent = _engine.CountOf(TezMsgKind.Chat);
            PumpFor(150);
            Assert.AreEqual(sent, _engine.CountOf(TezMsgKind.Chat));
        }

        [Test]
        public void ResentServerPacketIsDeliveredOnce()
        {
            Start();
            Join();
            var chats = new List<string>();
            _client.ChatReceived += e => chats.Add(e.Text);
            _engine.Chat("one", 50);
            _engine.Chat("one", 50);
            _engine.Chat("two", 51);
            PumpUntil(() => chats.Contains("two"), "chat");
            CollectionAssert.AreEqual(new[] { "one", "two" }, chats);
        }

        [Test]
        public void FailedSwitchKeepsTheOldRoom()
        {
            Start();
            Join();
            uint room = _client.RoomId;
            string failed = null;
            _client.JoinFailed += e => failed = e.RoomName;
            _engine.Rejects = "full";
            _client.JoinRoom("full");
            PumpUntil(() => failed != null, "JoinFailed");
            Assert.AreEqual("full", failed);
            Assert.AreEqual(room, _client.RoomId);
            Assert.AreEqual("a", _client.RoomName);
            Assert.AreEqual(TezClientState.JoinedRoom, _client.State);
        }

        [Test]
        public void SupersededJoinIsNotResent()
        {
            Start(c => { c.Room = null; c.JoinTimeoutSec = 60f; });
            PumpUntil(() => _client.State == TezClientState.Connected, "connect");
            _engine.Acks = false;
            _engine.Rejects = "first";
            _client.JoinRoom("first");
            PumpUntil(() => _engine.CountOf(TezMsgKind.JoinRoom) > 0, "first join");
            _client.JoinRoom("second");
            PumpUntil(() => _engine.Sent.Any(p => p.Text == "second"), "second join");
            PumpFor(100);
            Assert.IsFalse(_engine.Sent.SkipWhile(p => p.Text != "second").Any(p => p.Text == "first"));
            Assert.AreEqual("second", _client.RoomName);
        }

        [Test]
        public void LeaveRoomLeaves()
        {
            Start();
            Join();
            bool left = false;
            _client.LeftRoom += _ => left = true;
            _client.LeaveRoom();
            PumpUntil(() => left, "LeftRoom");
            Assert.AreEqual(TezClientState.Connected, _client.State);
            Assert.AreEqual(0u, _client.RoomId);
        }

        [Test]
        public void NothingIsSentAfterDisconnect()
        {
            Start();
            Join();
            _client.Disconnect();
            int sent = _engine.Sent.Length;
            _client.SendInput(new Vector2(1f, 0f), 0f);
            _client.SendChat("x");
            _client.JoinRoom("b");
            _client.LeaveRoom();
            Assert.AreEqual(sent, _engine.Sent.Length);
        }

        [Test]
        public void SendDataWritesValidJsonInAnyCulture()
        {
            Start();
            Join();
            var culture = Thread.CurrentThread.CurrentCulture;
            try
            {
                Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
                _client.SendData(new Dictionary<string, object>
                {
                    ["msg"] = "he said \"hi\"\n",
                    ["x"] = 1.5f,
                    ["list"] = new[] { 1, 2 },
                    ["nested"] = new Dictionary<string, object> { ["ok"] = true, ["none"] = null },
                });
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = culture;
            }
            PumpUntil(() => _engine.CountOf(TezMsgKind.Custom) > 0, "custom");
            string json = Encoding.UTF8.GetString(_engine.Sent.First(p => p.Kind == TezMsgKind.Custom).Data);
            Assert.AreEqual("{\"msg\":\"he said \\\"hi\\\"\\n\",\"x\":1.5,\"list\":[1,2],\"nested\":{\"ok\":true,\"none\":null}}", json);
        }

        [Test]
        public void LateSnapshotOnlyFillsFieldsNothingNewerWrote()
        {
            var world = new TezWorldMirror();
            void Apply(uint tick, TezPlayerDelta delta) => world.ApplySnapshot(tick, new[] { delta }, 1, tick);

            Apply(10, new TezPlayerDelta { Peer = 1, Mask = TezWire.FPos, Pos = new Vector2(10f, 0f) });
            Apply(9, new TezPlayerDelta { Peer = 1, Mask = TezWire.FPos | TezWire.FVel, Pos = new Vector2(9f, 0f), Vel = new Vector2(1f, 0f) });
            Assert.AreEqual(10f, world.GetView(1).Position.x);
            Assert.AreEqual(1f, world.GetView(1).Velocity.x);
            Assert.AreEqual(10u, world.LastTick);
        }
    }
}
