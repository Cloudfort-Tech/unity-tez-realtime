namespace Tez.Transports
{
    /// <summary>
    /// A transport for platforms without threads. When a transport
    /// implements this, <see cref="Tez.TezClient"/> starts no network thread
    /// and does all network work inside <see cref="Tez.TezClient.Pump"/>, so
    /// no member may block: <see cref="ITezTransport.Open"/> only starts
    /// connecting and <see cref="ITezTransport.Receive"/> returns 0 at once
    /// when nothing has arrived. The same goes for
    /// <see cref="ITezRepointable.Repoint"/>, if implemented.
    /// </summary>
    public interface ITezPolledTransport : ITezTransport
    {
        /// <summary>
        /// Whether datagrams sent now reach the server the transport was
        /// last pointed at. The client holds its handshake back until then.
        /// </summary>
        bool IsReady { get; }
    }
}
