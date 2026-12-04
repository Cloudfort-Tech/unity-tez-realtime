namespace Tez.Transports
{
    /// <summary>
    /// Optional transport capability: rebind the peer's datagram leg to a
    /// new <c>host:port</c> target without dropping the underlying
    /// connection. Used by <see cref="Tez.TezClient"/> to follow
    /// <c>RoomRedirect</c> cluster hops in place when the transport tunnels
    /// through a bridge (see <see cref="TezWebSocketTransport"/>).
    ///
    /// Transports that cannot repoint (e.g. raw
    /// <see cref="TezUdpTransport"/>) simply do not implement this
    /// interface; the client then leaves redirect handling to game code.
    /// </summary>
    public interface ITezRepointable
    {
        /// <summary>
        /// Point the transport's datagram leg at <c>host:port</c> from now
        /// on. Blocking; implementations should wait for the bridge's
        /// acknowledgement so a re-handshake sent right after this call
        /// lands on the new node.
        /// </summary>
        void Repoint(string host, int port);
    }
}
