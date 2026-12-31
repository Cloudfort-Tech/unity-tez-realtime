using System.Text;

namespace Tez
{
    /// <summary>
    /// Tunables for a <see cref="TezClient"/>. Defaults match the Tez
    /// server's expectations (30 t/s ticks, 10 s peer timeout, ~2 s
    /// heartbeats keep a session alive).
    /// </summary>
    public sealed class TezClientConfig
    {
        /// <summary>Tez server host (IP or hostname; resolved on the network thread).</summary>
        public string Host = "127.0.0.1";

        /// <summary>Tez server UDP port (default engine bind is 9000).</summary>
        public int Port = 9000;

        /// <summary>
        /// Realtime transport protocol. <see cref="TezProtocol.Udp"/> (the
        /// default, unchanged for existing users) speaks raw datagrams to
        /// <see cref="Host"/>:<see cref="Port"/>;
        /// <see cref="TezProtocol.WebSocket"/> tunnels the very same
        /// datagrams through a TezBridge over TCP
        /// (<see cref="WsUrl"/>), for networks that block UDP. WebGL
        /// players always use the latter: browsers have no UDP.
        /// </summary>
        public TezProtocol Protocol = TezProtocol.Udp;

        /// <summary>
        /// TezBridge endpoint used when <see cref="Protocol"/> is
        /// <see cref="TezProtocol.WebSocket"/> (ws:// or wss:// URL, path
        /// <c>/tez</c>). Each binary frame carries one raw Tez datagram.
        /// </summary>
        public string WsUrl = "wss://tez.cloudfort.ir/tez";

        /// <summary>
        /// Handshake token. In the server's open dev mode any bytes pass;
        /// with an auth key configured this must be a 48-byte HMAC-SHA256
        /// token (see <see cref="TezTokenMinter"/> — production setups mint
        /// tokens server-side and hand them to the client).
        /// </summary>
        public byte[] Token = Encoding.UTF8.GetBytes("unity-client");

        /// <summary>Room to join automatically right after the handshake (null = stay in the lobby-less state).</summary>
        public string Room;

        /// <summary>How long to keep retrying Hellos before giving up.</summary>
        public float HandshakeTimeoutSec = 10f;

        /// <summary>Heartbeat interval; the server evicts peers silent for 10 s.</summary>
        public float PingIntervalSec = 2f;

        /// <summary>If no packet arrives from the server within this window, the client disconnects.</summary>
        public float ServerSilenceTimeoutSec = 8f;

        /// <summary>Delay applied when interpolating remote players (trade-off: smoothness vs. latency).</summary>
        public float InterpolationDelaySec = 0.12f;

        /// <summary>How far remote players may extrapolate past their last snapshot before freezing.</summary>
        public float MaxExtrapolationSec = 0.1f;

        /// <summary>Time without a RoomJoined reply after which JoinFailed fires (server rejects only full rooms).</summary>
        public float JoinTimeoutSec = 5f;

        /// <summary>Shortest resend delay for reliable messages the server has not acked; slow links wait two round trips.</summary>
        public float RetransmitIntervalSec = 0.2f;

        /// <summary>Resends per reliable message before it is dropped.</summary>
        public int MaxRetransmits = 8;

        /// <summary>Redirects followed in a row before giving up; resets once a room is joined.</summary>
        public int MaxRedirects = 4;

        /// <summary>Emit Debug.Log lines for connect/disconnect/error transitions.</summary>
        public bool DebugLogs;
    }
}
