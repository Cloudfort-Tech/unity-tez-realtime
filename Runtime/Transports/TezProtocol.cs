namespace Tez
{
    /// <summary>
    /// Realtime transport the client speaks to the engine over. Switched
    /// with a single value on <see cref="TezClientConfig.Protocol"/> or the
    /// TezManager Inspector (mirrors the JS SDK's <c>protocol: 'udp' | 'ws'</c>).
    /// </summary>
    public enum TezProtocol
    {
        /// <summary>
        /// Raw UDP datagrams straight to <see cref="TezClientConfig.Host"/>:
        /// <see cref="TezClientConfig.Port"/>. The default; works on every
        /// native platform but not in browsers (WebGL cannot open UDP
        /// sockets).
        /// </summary>
        Udp = 0,

        /// <summary>
        /// The same raw Tez datagrams tunnelled one-per-binary-frame over a
        /// WebSocket connection to a TezBridge (TCP). Required for WebGL /
        /// browser builds; the endpoint is
        /// <see cref="TezClientConfig.WsUrl"/>.
        /// </summary>
        WebSocket = 1,
    }
}
