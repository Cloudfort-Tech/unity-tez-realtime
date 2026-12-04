namespace Tez.Transports
{
    /// <summary>
    /// A datagram transport the Tez client can run over. The default
    /// <see cref="TezUdpTransport"/> uses System.Net.Sockets UDP and works on
    /// every native Unity platform (Windows, macOS, Linux, iOS, Android,
    /// consoles with socket access). WebGL cannot open UDP sockets — provide
    /// a WebSocket/WebTransport-backed implementation of this interface
    /// (paired with a matching server-side bridge) to target browsers.
    ///
    /// All members are called from the client's network thread only, except
    /// <see cref="Send"/> which may be called from any thread and must be
    /// safe to call concurrently with itself.
    ///
    /// See <see cref="TezWebSocketTransport"/> for the WebSocket tunnel
    /// (TCP) path used for WebGL/browser builds via a TezBridge, and
    /// <see cref="Tez.TezProtocol"/> for selecting between them.
    /// </summary>
    public interface ITezTransport
    {
        /// <summary>Open the transport toward the given server. Blocking.</summary>
        void Open(string host, int port);

        /// <summary>
        /// Receive one datagram into the buffer. Returns the number of bytes
        /// read, or 0 when nothing arrived within the transport's receive
        /// timeout (used to wake the network loop for periodic work). Throws
        /// on fatal errors.
        /// </summary>
        int Receive(byte[] buffer);

        /// <summary>Send one datagram. Blocking; must be thread-safe.</summary>
        void Send(byte[] data, int length);
    }
}
