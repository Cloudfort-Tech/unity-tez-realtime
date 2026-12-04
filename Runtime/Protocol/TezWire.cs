namespace Tez.Protocol
{
    /// <summary>
    /// Wire-level constants of the Tez protocol (mirrors tez-core/src/protocol.rs).
    /// Every datagram is a fixed 8-byte header followed by a type-specific
    /// little-endian payload:
    ///
    /// +--------+---------+----------+----------+-------------+
    /// | magic  | version | msg_type |   seq    |   payload   |
    /// | u16 LE | u8      | u8       | u32 LE   | variable    |
    /// +--------+---------+----------+----------+-------------+
    ///
    /// `seq` is 0 for unreliable messages; nonzero sequence numbers belong to
    /// the reliable channel and are acknowledged with Ack messages.
    /// </summary>
    public static class TezWire
    {
        public const ushort Magic = 0x07E2;

        /// <summary>
        /// Current wire version. v2 adds RoomRedirect for cluster routing;
        /// the decoder stays backward-compatible with v1 payloads.
        /// </summary>
        public const byte Version = 2;

        /// <summary>Oldest wire version this codec still accepts.</summary>
        public const byte MinVersion = 1;

        public const int HeaderLength = 8;

        /// <summary>Safe default datagram size; fits comfortably under typical MTUs.</summary>
        public const int MaxPacketSize = 1200;

        /// <summary>How far back the ack bitmask reaches.</summary>
        public const uint AckWindow = 32;

        // Player-delta field bits (mirrors tez-core/src/delta.rs).
        public const byte FPos = 0b0000_0001;
        public const byte FVel = 0b0000_0010;
        public const byte FFacing = 0b0000_0100;
        public const byte FPos3D = 0b0000_1000;
        public const byte FVel3D = 0b0001_0000;
        public const byte FRotation = 0b0010_0000;
        public const byte FScale = 0b0100_0000;
        public const byte FAll = FPos | FVel | FFacing | FPos3D | FVel3D | FRotation | FScale;
    }

    /// <summary>Message type discriminants on the wire.</summary>
    public enum TezMsgKind : byte
    {
        Hello = 0,
        Welcome = 1,
        JoinRoom = 2,
        RoomJoined = 3,
        LeaveRoom = 4,
        Input = 5,
        Action = 6,
        StateDelta = 7,
        Event = 8,
        Ping = 9,
        Pong = 10,
        Ack = 11,
        Chat = 12,
        Custom = 13,
        RoomRedirect = 14,
    }

    /// <summary>GameEvent discriminants carried inside Event messages.</summary>
    public enum TezEventKind : byte
    {
        Joined = 0,
        Left = 1,
        Action = 2,
        Chat = 3,
        Custom = 4,
    }

    /// <summary>Why a player left a room (mirrors tez-core LeaveReason).</summary>
    public enum TezLeaveReason : byte
    {
        Voluntary = 0,
        Timeout = 1,
    }
}
