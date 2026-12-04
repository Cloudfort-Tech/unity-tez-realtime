using UnityEngine;

namespace Tez.Protocol
{
    /// <summary>
    /// The per-player part of a state delta: a dirty mask plus only the
    /// changed field values. Fields whose mask bit is clear are undefined.
    /// Supports both 2D (Pos, Vel, Facing) and 3D (Pos3D, Vel3D, Rotation, Scale) fields.
    /// </summary>
    public struct TezPlayerDelta
    {
        public uint Peer;
        public byte Mask;
        public Vector2 Pos;
        public Vector2 Vel;
        public float Facing;
        public Vector3 Pos3D;
        public Vector3 Vel3D;
        public Quaternion Rotation;
        public Vector3 Scale;

        public bool HasPos => (Mask & TezWire.FPos) != 0;
        public bool HasVel => (Mask & TezWire.FVel) != 0;
        public bool HasFacing => (Mask & TezWire.FFacing) != 0;
        public bool HasPos3D => (Mask & TezWire.FPos3D) != 0;
        public bool HasVel3D => (Mask & TezWire.FVel3D) != 0;
        public bool HasRotation => (Mask & TezWire.FRotation) != 0;
        public bool HasScale => (Mask & TezWire.FScale) != 0;
    }

    /// <summary>
    /// Every message that can cross the wire, flattened into one reusable
    /// struct so the steady-state decode path is allocation-free. Which fields
    /// are meaningful depends on <see cref="Kind"/>; see TezCodec for the
    /// payload layout of each type.
    /// </summary>
    public struct TezMessage
    {
        public TezMsgKind Kind;

        /// <summary>Reliable-channel sequence number from the datagram header (0 = unreliable).</summary>
        public uint Seq;

        // Hello { token }
        public byte[] Token;
        public int TokenLength;

        // Welcome { peer_id, tick_rate }
        public uint PeerId;
        public byte TickRate;

        // JoinRoom { name } / Chat { text } / RoomRedirect { addr }
        public string Text;

        // RoomJoined { room }
        public uint Room;

        // Input { vel, facing }
        public Vector2 Vel;
        public float Facing;

        // Action { kind, target } / Custom { kind, data } (message + events)
        public ushort ActionKind;
        public uint Target;

        // Ping { token } / Pong { token }
        public ulong PingToken;

        // Ack { seq, bitmask }
        public uint AckSeq;
        public uint AckBitmask;

        // StateDelta { tick, deltas }
        public uint Tick;
        public int DeltaCount;
        /// <summary>Scratch array grown on demand by the decoder; reused across decodes.</summary>
        public TezPlayerDelta[] Deltas;

        // Event payloads.
        public TezEventKind EventKind;
        public uint EventPeer;
        public byte LeaveReason;
        /// <summary>Scratch array for Custom event payloads; reused across decodes.</summary>
        public byte[] CustomData;
        public int CustomDataLength;
    }
}
