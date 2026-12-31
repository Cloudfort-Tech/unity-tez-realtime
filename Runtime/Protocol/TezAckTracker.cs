namespace Tez.Protocol
{
    /// <summary>
    /// Client-side tracker for reliable server->peer packets, based on
    /// tez-core's AckTracker. Accumulates what has been received and
    /// produces cumulative acks: (highestSeq, bitmask) where bit i covers
    /// highestSeq - i.
    /// </summary>
    public sealed class TezAckTracker
    {
        /// <summary>How many recent sequence numbers are remembered for dedupe.</summary>
        const uint SeenSlots = 1024;

        uint _highest;
        uint _mask;
        readonly uint[] _seen = new uint[SeenSlots]; // slot seq % SeenSlots holds the last seq seen there (0 = none)

        /// <summary>
        /// Record reception of a reliable packet with the given sequence
        /// number. Returns false when it was already received: the server
        /// resends until it sees our ack, so such a packet must be acked
        /// again but not delivered again.
        /// </summary>
        public bool Observe(uint seq)
        {
            bool fresh = _seen[seq % SeenSlots] != seq;
            _seen[seq % SeenSlots] = seq;

            if (_mask == 0)
            {
                _highest = seq;
                _mask = 1;
            }
            else if (seq >= _highest)
            {
                uint d = seq - _highest;
                _mask = d < TezWire.AckWindow
                    ? (_mask << (int)d) | 1
                    : 1;
                _highest = seq;
            }
            else
            {
                uint d = _highest - seq;
                if (d >= 1 && d < TezWire.AckWindow)
                {
                    _mask |= 1u << (int)d;
                }
            }
            return fresh;
        }

        /// <summary>Forget everything: a Welcome restarts the server's sequence space.</summary>
        public void Reset()
        {
            _highest = 0;
            _mask = 0;
            System.Array.Clear(_seen, 0, _seen.Length);
        }

        /// <summary>
        /// The ack to send for a packet just observed. One too old for the
        /// bitmask is acked on its own, or the server would never see it acked.
        /// </summary>
        public void GetAck(uint received, out uint seq, out uint bitmask)
        {
            bool tooOld = received < _highest && _highest - received >= TezWire.AckWindow;
            seq = tooOld ? received : _highest;
            bitmask = tooOld ? 1 : _mask;
        }

        /// <summary>The ack to send, if any reliable packet has been observed.</summary>
        public bool TryGetAck(out uint seq, out uint bitmask)
        {
            if (_mask == 0)
            {
                seq = 0;
                bitmask = 0;
                return false;
            }
            seq = _highest;
            bitmask = _mask;
            return true;
        }

        /// <summary>Whether seq is covered by an ack of (ackSeq, bitmask).</summary>
        public static bool IsAcked(uint ackSeq, uint bitmask, uint seq)
        {
            if (bitmask == 0)
            {
                return false;
            }
            uint bit = ackSeq - seq;
            return bit < TezWire.AckWindow && (bitmask & (1u << (int)bit)) != 0;
        }
    }
}
