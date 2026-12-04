using Tez.Protocol;

namespace Tez
{
    public readonly struct TezConnectedEventArgs
    {
        public readonly uint PeerId;
        public readonly byte TickRate;

        public TezConnectedEventArgs(uint peerId, byte tickRate)
        {
            PeerId = peerId;
            TickRate = tickRate;
        }
    }

    public readonly struct TezRoomEventArgs
    {
        public readonly uint RoomId;
        public readonly string RoomName;

        public TezRoomEventArgs(uint roomId, string roomName)
        {
            RoomId = roomId;
            RoomName = roomName;
        }
    }

    public readonly struct TezDisconnectedEventArgs
    {
        public readonly TezDisconnectReason Reason;
        public readonly string Detail;

        public TezDisconnectedEventArgs(TezDisconnectReason reason, string detail)
        {
            Reason = reason;
            Detail = detail;
        }
    }

    public readonly struct TezPlayerEventArgs
    {
        public readonly uint PeerId;

        public TezPlayerEventArgs(uint peerId)
        {
            PeerId = peerId;
        }
    }

    public readonly struct TezPlayerLeftEventArgs
    {
        public readonly uint PeerId;
        public readonly TezLeaveReason Reason;

        public TezPlayerLeftEventArgs(uint peerId, TezLeaveReason reason)
        {
            PeerId = peerId;
            Reason = reason;
        }
    }

    public readonly struct TezActionEventArgs
    {
        public readonly uint PeerId;
        public readonly ushort Kind;
        public readonly uint Target;

        public TezActionEventArgs(uint peerId, ushort kind, uint target)
        {
            PeerId = peerId;
            Kind = kind;
            Target = target;
        }
    }

    public readonly struct TezChatEventArgs
    {
        public readonly uint PeerId;
        public readonly string Text;

        public TezChatEventArgs(uint peerId, string text)
        {
            PeerId = peerId;
            Text = text;
        }
    }

    public readonly struct TezCustomEventArgs
    {
        /// <summary>Peer that raised the custom event (0 for server-raised events).</summary>
        public readonly uint PeerId;
        public readonly uint RoomId;
        public readonly ushort Kind;
        public readonly byte[] Data;
        public readonly int DataLength;

        public TezCustomEventArgs(uint peerId, uint roomId, ushort kind, byte[] data, int dataLength)
        {
            PeerId = peerId;
            RoomId = roomId;
            Kind = kind;
            Data = data;
            DataLength = dataLength;
        }
    }

    /// <summary>
    /// JSON data received from a peer via SendData. Fired when a Custom
    /// message contains valid UTF-8 JSON.
    /// </summary>
    public readonly struct TezDataEventArgs
    {
        /// <summary>Peer that sent the data.</summary>
        public readonly uint PeerId;
        public readonly uint RoomId;
        /// <summary>The JSON string (parsed from the Custom payload).</summary>
        public readonly string Json;

        public TezDataEventArgs(uint peerId, uint roomId, string json)
        {
            PeerId = peerId;
            RoomId = roomId;
            Json = json;
        }
    }

    /// <summary>
    /// The requested room lives on another server node; the client should
    /// re-handshake against <see cref="Addr"/> (cluster routing, v2+).
    /// </summary>
    public readonly struct TezRedirectEventArgs
    {
        public readonly string Addr;

        public TezRedirectEventArgs(string addr)
        {
            Addr = addr;
        }
    }
}
