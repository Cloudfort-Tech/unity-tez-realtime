using System;
using System.Text;
using UnityEngine;

namespace Tez.Protocol
{
    /// <summary>Decode failures, mirroring tez-core CodecError.</summary>
    public enum TezDecodeError
    {
        None = 0,
        TooShort,
        BadMagic,
        UnsupportedVersion,
        UnknownMessageType,
        UnknownEventKind,
        Truncated,
        TrailingBytes,
        InvalidUtf8,
        InvalidDeltaMask,
    }

    /// <summary>
    /// Encoder/decoder for the Tez wire format — an exact C# mirror of
    /// tez-core/src/protocol.rs. All integers are little-endian.
    ///
    /// Encoding is done into a caller-provided buffer; decoding fills a
    /// reusable <see cref="TezMessage"/> whose scratch arrays are grown on
    /// demand, so the steady-state hot path performs no allocations.
    /// </summary>
    public static class TezCodec
    {
        static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        // ── encode ────────────────────────────────────────────────────────

        /// <summary>
        /// Encode <paramref name="msg"/> with the given sequence number into
        /// <paramref name="buffer"/>. Returns the total datagram length.
        /// Encodable kinds: client->server messages plus RoomRedirect (for
        /// conformance round-trips); pure server-emitted kinds are rejected.
        /// </summary>
        public static int Encode(ref TezMessage msg, uint seq, byte[] buffer)
        {
            int p = 0;
            WriteU16(buffer, ref p, TezWire.Magic);
            buffer[p++] = TezWire.Version;
            buffer[p++] = (byte)msg.Kind;
            WriteU32(buffer, ref p, seq);

            switch (msg.Kind)
            {
                case TezMsgKind.Hello:
                    WriteBytes16(buffer, ref p, msg.Token, msg.TokenLength);
                    break;
                case TezMsgKind.JoinRoom:
                    WriteString16(buffer, ref p, msg.Text);
                    break;
                case TezMsgKind.LeaveRoom:
                    break;
                case TezMsgKind.Input:
                    WriteF32(buffer, ref p, msg.Vel.x);
                    WriteF32(buffer, ref p, msg.Vel.y);
                    WriteF32(buffer, ref p, msg.Facing);
                    break;
                case TezMsgKind.Action:
                    WriteU16(buffer, ref p, msg.ActionKind);
                    WriteU32(buffer, ref p, msg.Target);
                    break;
                case TezMsgKind.Chat:
                    WriteString16(buffer, ref p, msg.Text);
                    break;
                case TezMsgKind.Custom:
                    WriteU16(buffer, ref p, msg.ActionKind);
                    WriteBytes16(buffer, ref p, msg.CustomData, msg.CustomDataLength);
                    break;
                case TezMsgKind.RoomRedirect:
                    WriteString16(buffer, ref p, msg.Text);
                    break;
                case TezMsgKind.Ping:
                case TezMsgKind.Pong:
                    WriteU64(buffer, ref p, msg.PingToken);
                    break;
                case TezMsgKind.Ack:
                    WriteU32(buffer, ref p, msg.AckSeq);
                    WriteU32(buffer, ref p, msg.AckBitmask);
                    break;
                default:
                    throw new NotSupportedException(
                        $"Message kind {msg.Kind} is server-only and cannot be encoded by a client.");
            }

            return p;
        }

        // ── decode ────────────────────────────────────────────────────────

        /// <summary>
        /// Decode a datagram into <paramref name="msg"/> (including the
        /// reliable header sequence number, surfaced as <see cref="TezMessage.Seq"/>).
        /// Rejects bad magic, unknown versions, truncated payloads, and
        /// trailing bytes. Scratch arrays owned by the message are grown as
        /// needed.
        /// </summary>
        public static TezDecodeError Decode(byte[] buf, int len, ref TezMessage msg)
        {
            if (len < TezWire.HeaderLength)
            {
                return TezDecodeError.TooShort;
            }

            int p = 0;
            if (ReadU16(buf, ref p) != TezWire.Magic)
            {
                return TezDecodeError.BadMagic;
            }
            byte version = buf[p++];
            if (version < TezWire.MinVersion || version > TezWire.Version)
            {
                return TezDecodeError.UnsupportedVersion;
            }
            byte msgType = buf[p++];
            uint seq = ReadU32(buf, ref p);

            var err = TezDecodeError.None;
            switch ((TezMsgKind)msgType)
            {
                case TezMsgKind.Hello:
                    msg.Kind = TezMsgKind.Hello;
                    err = ReadBytes16(buf, ref p, len, ref msg.Token, out msg.TokenLength);
                    break;
                case TezMsgKind.Welcome:
                    msg.Kind = TezMsgKind.Welcome;
                    msg.PeerId = ReadU32(buf, ref p);
                    msg.TickRate = ReadU8(buf, ref p);
                    break;
                case TezMsgKind.JoinRoom:
                    msg.Kind = TezMsgKind.JoinRoom;
                    err = ReadString16(buf, ref p, len, out msg.Text);
                    break;
                case TezMsgKind.RoomJoined:
                    msg.Kind = TezMsgKind.RoomJoined;
                    msg.Room = ReadU32(buf, ref p);
                    break;
                case TezMsgKind.LeaveRoom:
                    msg.Kind = TezMsgKind.LeaveRoom;
                    break;
                case TezMsgKind.Input:
                    msg.Kind = TezMsgKind.Input;
                    msg.Vel = new Vector2(ReadF32(buf, ref p), ReadF32(buf, ref p));
                    msg.Facing = ReadF32(buf, ref p);
                    break;
                case TezMsgKind.Action:
                    msg.Kind = TezMsgKind.Action;
                    msg.ActionKind = ReadU16(buf, ref p);
                    msg.Target = ReadU32(buf, ref p);
                    break;
                case TezMsgKind.Chat:
                    msg.Kind = TezMsgKind.Chat;
                    err = ReadString16(buf, ref p, len, out msg.Text);
                    break;
                case TezMsgKind.Custom:
                    msg.Kind = TezMsgKind.Custom;
                    msg.ActionKind = ReadU16(buf, ref p);
                    err = ReadBytes16(buf, ref p, len, ref msg.CustomData, out msg.CustomDataLength);
                    break;
                case TezMsgKind.RoomRedirect:
                    msg.Kind = TezMsgKind.RoomRedirect;
                    err = ReadString16(buf, ref p, len, out msg.Text);
                    break;
                case TezMsgKind.StateDelta:
                    msg.Kind = TezMsgKind.StateDelta;
                    err = DecodeStateDelta(buf, len, ref p, ref msg);
                    break;
                case TezMsgKind.Event:
                    msg.Kind = TezMsgKind.Event;
                    err = DecodeEvent(buf, len, ref p, ref msg);
                    break;
                case TezMsgKind.Ping:
                    msg.Kind = TezMsgKind.Ping;
                    msg.PingToken = ReadU64(buf, ref p);
                    break;
                case TezMsgKind.Pong:
                    msg.Kind = TezMsgKind.Pong;
                    msg.PingToken = ReadU64(buf, ref p);
                    break;
                case TezMsgKind.Ack:
                    msg.Kind = TezMsgKind.Ack;
                    msg.AckSeq = ReadU32(buf, ref p);
                    msg.AckBitmask = ReadU32(buf, ref p);
                    break;
                default:
                    return TezDecodeError.UnknownMessageType;
            }

            if (err != TezDecodeError.None)
            {
                return err;
            }
            if (p != len)
            {
                return TezDecodeError.TrailingBytes;
            }
            msg.Seq = seq;
            return TezDecodeError.None;
        }

        static TezDecodeError DecodeStateDelta(byte[] buf, int len, ref int p, ref TezMessage msg)
        {
            if (p + 6 > len) return TezDecodeError.Truncated;
            msg.Tick = ReadU32(buf, ref p);
            int count = ReadU16(buf, ref p);
            if (msg.Deltas == null || msg.Deltas.Length < count)
            {
                msg.Deltas = new TezPlayerDelta[Math.Max(count, 16)];
            }
            msg.DeltaCount = count;

            for (int i = 0; i < count; i++)
            {
                if (p + 5 > len) return TezDecodeError.Truncated;
                var d = default(TezPlayerDelta);
                d.Peer = ReadU32(buf, ref p);
                d.Mask = ReadU8(buf, ref p);
                if ((d.Mask & ~TezWire.FAll) != 0)
                {
                    return TezDecodeError.InvalidDeltaMask;
                }
                if (d.HasPos)
                {
                    if (p + 8 > len) return TezDecodeError.Truncated;
                    d.Pos = new Vector2(ReadF32(buf, ref p), ReadF32(buf, ref p));
                }
                if (d.HasVel)
                {
                    if (p + 8 > len) return TezDecodeError.Truncated;
                    d.Vel = new Vector2(ReadF32(buf, ref p), ReadF32(buf, ref p));
                }
                if (d.HasFacing)
                {
                    if (p + 4 > len) return TezDecodeError.Truncated;
                    d.Facing = ReadF32(buf, ref p);
                }
                if (d.HasPos3D)
                {
                    if (p + 12 > len) return TezDecodeError.Truncated;
                    d.Pos3D = new Vector3(ReadF32(buf, ref p), ReadF32(buf, ref p), ReadF32(buf, ref p));
                }
                if (d.HasVel3D)
                {
                    if (p + 12 > len) return TezDecodeError.Truncated;
                    d.Vel3D = new Vector3(ReadF32(buf, ref p), ReadF32(buf, ref p), ReadF32(buf, ref p));
                }
                if (d.HasRotation)
                {
                    if (p + 16 > len) return TezDecodeError.Truncated;
                    d.Rotation = new Quaternion(ReadF32(buf, ref p), ReadF32(buf, ref p), ReadF32(buf, ref p), ReadF32(buf, ref p));
                }
                if (d.HasScale)
                {
                    if (p + 12 > len) return TezDecodeError.Truncated;
                    d.Scale = new Vector3(ReadF32(buf, ref p), ReadF32(buf, ref p), ReadF32(buf, ref p));
                }
                msg.Deltas[i] = d;
            }
            return TezDecodeError.None;
        }

        static TezDecodeError DecodeEvent(byte[] buf, int len, ref int p, ref TezMessage msg)
        {
            if (p + 1 > len) return TezDecodeError.Truncated;
            byte eventKind = ReadU8(buf, ref p);
            switch ((TezEventKind)eventKind)
            {
                case TezEventKind.Joined:
                    if (p + 8 > len) return TezDecodeError.Truncated;
                    msg.EventKind = TezEventKind.Joined;
                    msg.EventPeer = ReadU32(buf, ref p);
                    msg.Room = ReadU32(buf, ref p);
                    return TezDecodeError.None;
                case TezEventKind.Left:
                    if (p + 9 > len) return TezDecodeError.Truncated;
                    msg.EventKind = TezEventKind.Left;
                    msg.EventPeer = ReadU32(buf, ref p);
                    msg.Room = ReadU32(buf, ref p);
                    msg.LeaveReason = ReadU8(buf, ref p);
                    return TezDecodeError.None;
                case TezEventKind.Action:
                    if (p + 14 > len) return TezDecodeError.Truncated;
                    msg.EventKind = TezEventKind.Action;
                    msg.EventPeer = ReadU32(buf, ref p);
                    msg.Room = ReadU32(buf, ref p);
                    msg.ActionKind = ReadU16(buf, ref p);
                    msg.Target = ReadU32(buf, ref p);
                    return TezDecodeError.None;
                case TezEventKind.Chat:
                    if (p + 8 > len) return TezDecodeError.Truncated;
                    msg.EventKind = TezEventKind.Chat;
                    msg.EventPeer = ReadU32(buf, ref p);
                    msg.Room = ReadU32(buf, ref p);
                    return ReadString16(buf, ref p, len, out msg.Text);
                case TezEventKind.Custom:
                    if (p + 10 > len) return TezDecodeError.Truncated;
                    msg.EventKind = TezEventKind.Custom;
                    msg.EventPeer = ReadU32(buf, ref p);
                    msg.Room = ReadU32(buf, ref p);
                    msg.ActionKind = ReadU16(buf, ref p);
                    return ReadBytes16(buf, ref p, len, ref msg.CustomData, out msg.CustomDataLength);
                default:
                    return TezDecodeError.UnknownEventKind;
            }
        }

        // ── primitive writers ─────────────────────────────────────────────

        static void WriteU16(byte[] b, ref int p, ushort v)
        {
            Ensure(b, p, 2);
            b[p] = (byte)v;
            b[p + 1] = (byte)(v >> 8);
            p += 2;
        }

        static void WriteU32(byte[] b, ref int p, uint v)
        {
            Ensure(b, p, 4);
            b[p] = (byte)v;
            b[p + 1] = (byte)(v >> 8);
            b[p + 2] = (byte)(v >> 16);
            b[p + 3] = (byte)(v >> 24);
            p += 4;
        }

        static void WriteU64(byte[] b, ref int p, ulong v)
        {
            WriteU32(b, ref p, (uint)v);
            WriteU32(b, ref p, (uint)(v >> 32));
        }

        static void WriteF32(byte[] b, ref int p, float v)
        {
            WriteU32(b, ref p, unchecked((uint)BitConverter.SingleToInt32Bits(v)));
        }

        static void WriteBytes16(byte[] b, ref int p, byte[] data, int length)
        {
            if (length > ushort.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(data), "Length-prefixed payload exceeds 65535 bytes.");
            }
            WriteU16(b, ref p, (ushort)length);
            Ensure(b, p, length);
            Buffer.BlockCopy(data, 0, b, p, length);
            p += length;
        }

        static void WriteString16(byte[] b, ref int p, string s)
        {
            s ??= string.Empty;
            int byteCount = Encoding.UTF8.GetByteCount(s);
            if (byteCount > ushort.MaxValue || p + 2 + byteCount > b.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(s), "String does not fit into the encode buffer.");
            }
            WriteU16(b, ref p, (ushort)byteCount);
            p += Encoding.UTF8.GetBytes(s, 0, s.Length, b, p);
        }

        static void Ensure(byte[] b, int p, int n)
        {
            if (p + n > b.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(b),
                    $"Encoded datagram exceeds the buffer ({b.Length} bytes).");
            }
        }

        // ── primitive readers ─────────────────────────────────────────────

        static byte ReadU8(byte[] b, ref int p)
        {
            return b[p++];
        }

        static ushort ReadU16(byte[] b, ref int p)
        {
            ushort v = (ushort)(b[p] | (b[p + 1] << 8));
            p += 2;
            return v;
        }

        static uint ReadU32(byte[] b, ref int p)
        {
            uint v = (uint)(b[p] | (b[p + 1] << 8) | (b[p + 2] << 16) | (b[p + 3] << 24));
            p += 4;
            return v;
        }

        static ulong ReadU64(byte[] b, ref int p)
        {
            ulong lo = ReadU32(b, ref p);
            ulong hi = ReadU32(b, ref p);
            return lo | (hi << 32);
        }

        static float ReadF32(byte[] b, ref int p)
        {
            return BitConverter.Int32BitsToSingle((int)ReadU32(b, ref p));
        }

        static TezDecodeError ReadBytes16(byte[] b, ref int p, int len, ref byte[] scratch, out int length)
        {
            length = 0;
            if (p + 2 > len) return TezDecodeError.Truncated;
            length = ReadU16(b, ref p);
            if (p + length > len) { length = 0; return TezDecodeError.Truncated; }
            if (scratch == null || scratch.Length < length)
            {
                scratch = new byte[Math.Max(length, 32)];
            }
            Buffer.BlockCopy(b, p, scratch, 0, length);
            p += length;
            return TezDecodeError.None;
        }

        static TezDecodeError ReadString16(byte[] b, ref int p, int len, out string s)
        {
            s = null;
            if (p + 2 > len) return TezDecodeError.Truncated;
            int length = ReadU16(b, ref p);
            if (p + length > len) return TezDecodeError.Truncated;
            try
            {
                s = StrictUtf8.GetString(b, p, length);
            }
            catch (DecoderFallbackException)
            {
                return TezDecodeError.InvalidUtf8;
            }
            p += length;
            return TezDecodeError.None;
        }
    }
}
