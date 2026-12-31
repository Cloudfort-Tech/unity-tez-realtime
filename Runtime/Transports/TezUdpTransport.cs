using System;
using System.Net;
using System.Net.Sockets;

namespace Tez.Transports
{
    /// <summary>
    /// Plain UDP transport over System.Net.Sockets — the native path for
    /// Windows, macOS, Linux, iOS, Android and console platforms.
    ///
    /// On Windows, SIO_UDP_CONNRESET is disabled so that ICMP
    /// port-unreachable reports (e.g. while the server is restarting) do not
    /// surface as exceptions on subsequent receives — the same treatment the
    /// Tez server applies to its own sockets.
    /// </summary>
    public sealed class TezUdpTransport : ITezTransport, IDisposable
    {
        /// <summary>WSAIOW(IOC_VENDOR, 12): stop reporting ICMP connection resets.</summary>
        const int SioUdpConnreset = unchecked((int)0x9800000C);

        Socket _socket;
        volatile bool _disposed;

        public void Open(string host, int port)
        {
            IPAddress picked = Resolve(host);

            _socket = new Socket(picked.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN || UNITY_WSA
            try
            {
                _socket.IOControl(SioUdpConnreset, new byte[] { 0 }, null);
            }
            catch
            {
                // Older stacks may not support the ioctl; reset reports then
                // surface as transient SocketErrors handled below.
            }
#endif
            _socket.ReceiveTimeout = 50;
            _socket.SendTimeout = 1000;
            _socket.Connect(picked, port);
            if (_disposed)
            {
                Dispose(); // closed while the name was being resolved
                throw new ObjectDisposedException(nameof(TezUdpTransport));
            }
        }

        static IPAddress Resolve(string host)
        {
            if (IPAddress.TryParse(host, out var literal))
            {
                return literal;
            }

            var addresses = Dns.GetHostAddresses(host);
            foreach (var address in addresses)
            {
                if (address.AddressFamily == AddressFamily.InterNetwork)
                {
                    return address;
                }
            }
            if (addresses.Length == 0)
            {
                throw new SocketException((int)SocketError.HostNotFound);
            }
            return addresses[0];
        }

        public int Receive(byte[] buffer)
        {
            try
            {
                return _socket.Receive(buffer);
            }
            catch (SocketException e) when (
                e.SocketErrorCode == SocketError.TimedOut ||
                e.SocketErrorCode == SocketError.WouldBlock ||
                e.SocketErrorCode == SocketError.ConnectionReset ||
                e.SocketErrorCode == SocketError.ConnectionRefused ||
                e.SocketErrorCode == SocketError.Interrupted ||
                e.SocketErrorCode == SocketError.NetworkUnreachable)
            {
                // Transient: nothing arrived within the timeout, or an ICMP
                // report from a dead peer — keep the loop running.
                return 0;
            }
        }

        public void Send(byte[] data, int length)
        {
            _socket.Send(data, 0, length, SocketFlags.None);
        }

        public void Dispose()
        {
            _disposed = true;
            try
            {
                _socket?.Close();
            }
            catch
            {
                // Disposing a possibly-faulted socket must not throw.
            }
            _socket = null;
        }
    }
}
