namespace Tez.Protocol
{
    /// <summary>
    /// Client-side tracker for reliable server->peer packets — an exact port
    /// of tez-core's AckTracker. Accumulates what has been received and
    /// produces cumulative acks: (highestSeq, bitmask) where bit i covers
    /// highestSeq - i.
    /// </summary>
    public sealed class TezAckTracker
    {
        uint _highest;
        uint _mask;

        /// <summary>Record reception of a reliable packet with the given sequence number.</summary>
        public void Observe(uint seq)
        {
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
