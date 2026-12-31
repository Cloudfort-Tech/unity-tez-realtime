#if UNITY_WEBGL && !UNITY_EDITOR
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Tez.Browser
{
    /// <summary>Binding to Plugins/WebGL/TezWebSocket.jslib.</summary>
    internal sealed class TezBrowserSocket : ITezBrowserSocket
    {
        [DllImport("__Internal")] static extern int TezWsOpen(byte[] url, int urlLength);
        [DllImport("__Internal")] static extern int TezWsState(int id);
        [DllImport("__Internal")] static extern int TezWsError(int id, byte[] buffer, int capacity);
        [DllImport("__Internal")] static extern int TezWsSend(int id, byte[] data, int length, int isText);
        [DllImport("__Internal")] static extern int TezWsNextKind(int id);
        [DllImport("__Internal")] static extern int TezWsNextLength(int id);
        [DllImport("__Internal")] static extern int TezWsRead(int id, byte[] buffer, int capacity);
        [DllImport("__Internal")] static extern void TezWsClose(int id);

        readonly int _id;

        internal TezBrowserSocket(string url)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(url);
            _id = TezWsOpen(bytes, bytes.Length);
        }

        public TezBrowserSocketState State => (TezBrowserSocketState)TezWsState(_id);

        public string Error
        {
            get
            {
                var buffer = new byte[512];
                return Encoding.UTF8.GetString(buffer, 0, TezWsError(_id, buffer, buffer.Length));
            }
        }

        public int NextFrame(out bool isText)
        {
            int kind = TezWsNextKind(_id);
            isText = kind == 2;
            return kind == 0 ? -1 : TezWsNextLength(_id);
        }

        public int ReadFrame(byte[] buffer)
        {
            return TezWsRead(_id, buffer, buffer.Length);
        }

        public void Send(byte[] data, int length, bool isText)
        {
            if (TezWsSend(_id, data, length, isText ? 1 : 0) == 0)
            {
                throw new IOException("WebSocket is not open");
            }
        }

        public void Dispose()
        {
            TezWsClose(_id);
        }
    }
}
#endif
