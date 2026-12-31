namespace Tez.Channels
{
    /// <summary>Fired when the channels handshake completes and the socket_id is available.</summary>
    public readonly struct TezChannelsConnectedEventArgs
    {
        public readonly string SocketId;

        public TezChannelsConnectedEventArgs(string socketId)
        {
            SocketId = socketId;
        }
    }

    /// <summary>Fired when a channel event is dispatched from the server.</summary>
    public readonly struct TezChannelsEventArgs
    {
        public readonly string Channel;
        public readonly string EventName;

        /// <summary>The event's data: the text itself when it is a JSON string, raw JSON otherwise.</summary>
        public readonly string Data;

        public TezChannelsEventArgs(string channel, string eventName, string data)
        {
            Channel = channel;
            EventName = eventName;
            Data = data;
        }
    }

    /// <summary>Fired when the server sends an error frame.</summary>
    public readonly struct TezChannelsErrorEventArgs
    {
        public readonly string Code;
        public readonly string Message;
        public readonly string Channel;

        public TezChannelsErrorEventArgs(string code, string message, string channel)
        {
            Code = code;
            Message = message;
            Channel = channel;
        }
    }

    /// <summary>Fired when a channel subscription is confirmed by the server.</summary>
    public readonly struct TezChannelsSubscribedEventArgs
    {
        public readonly string Channel;

        public TezChannelsSubscribedEventArgs(string channel)
        {
            Channel = channel;
        }
    }

    /// <summary>Fired when a presence channel member joins or leaves.</summary>
    public readonly struct TezChannelsMemberEventArgs
    {
        public readonly string Channel;
        public readonly string UserId;

        /// <summary>Raw JSON object of the member profile; empty on leave.</summary>
        public readonly string UserInfoJson;
        public readonly bool Joined;
        public readonly int Revision;

        public TezChannelsMemberEventArgs(string channel, string userId, string userInfoJson, bool joined, int revision)
        {
            Channel = channel;
            UserId = userId;
            UserInfoJson = userInfoJson;
            Joined = joined;
            Revision = revision;
        }
    }

    /// <summary>Fired when the roster of a presence channel changes.</summary>
    public readonly struct TezChannelsPresenceEventArgs
    {
        public readonly string Channel;
        public readonly string[] UserIds;
        public readonly int Revision;

        public TezChannelsPresenceEventArgs(string channel, string[] userIds, int revision)
        {
            Channel = channel;
            UserIds = userIds;
            Revision = revision;
        }
    }

    /// <summary>Fired when the WebSocket connection closes.</summary>
    public readonly struct TezChannelsDisconnectedEventArgs
    {
        public readonly string Reason;

        public TezChannelsDisconnectedEventArgs(string reason)
        {
            Reason = reason;
        }
    }
}
