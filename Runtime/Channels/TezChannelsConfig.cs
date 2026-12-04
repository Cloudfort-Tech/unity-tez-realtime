namespace Tez.Channels
{
    /// <summary>
    /// Tunables for a <see cref="TezChannelsClient"/>. Defaults match the
    /// tez-channels server's expectations (20 s JSON ping, grant-based auth
    /// for private/presence channels).
    /// </summary>
    public sealed class TezChannelsConfig
    {
        /// <summary>
        /// Full WebSocket URL including the API key query parameter.
        /// Example: <c>wss://tez.cloudfort.ir/v1/channels/ws?key=piole</c>
        /// </summary>
        public string Endpoint;

        /// <summary>
        /// HTTP endpoint for channel subscription auth grants.
        /// Called for private- and presence- channels.
        /// </summary>
        public string BroadcastingAuthUrl;

        /// <summary>Automatically reconnect on unexpected disconnects.</summary>
        public bool AutoReconnect = true;

        /// <summary>Maximum reconnection attempts before giving up.</summary>
        public int MaxReconnectAttempts = 10;

        /// <summary>Base delay (seconds) for exponential backoff between reconnect attempts.</summary>
        public float ReconnectBaseDelaySec = 1f;

        /// <summary>Maximum delay (seconds) between reconnect attempts.</summary>
        public float ReconnectMaxDelaySec = 30f;

        /// <summary>Emit Debug.Log lines for connect/disconnect/error transitions.</summary>
        public bool DebugLogs;
    }
}
