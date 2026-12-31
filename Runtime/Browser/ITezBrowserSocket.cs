using System;

namespace Tez.Browser
{
    internal enum TezBrowserSocketState
    {
        Connecting = 0,
        Open = 1,
        Closed = 2,
    }

    /// <summary>
    /// The page's WebSocket, seen from the player: starts dialing when
    /// created and is polled from the main thread. No member blocks.
    /// </summary>
    internal interface ITezBrowserSocket : IDisposable
    {
        TezBrowserSocketState State { get; }

        /// <summary>Why the socket is closed (empty before).</summary>
        string Error { get; }

        /// <summary>Length of the oldest received frame, or -1 when there is none. Frames stay readable after a close.</summary>
        int NextFrame(out bool isText);

        /// <summary>Remove the oldest frame and copy it into the buffer. Returns the number of bytes copied.</summary>
        int ReadFrame(byte[] buffer);

        /// <summary>Hand one frame to the browser. Throws when the socket is not open.</summary>
        void Send(byte[] data, int length, bool isText);
    }
}
