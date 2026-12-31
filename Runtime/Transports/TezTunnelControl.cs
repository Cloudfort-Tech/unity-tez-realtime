using System;
using UnityEngine;

namespace Tez.Transports
{
    /// <summary>The bridge's JSON control frames, shared by both tunnel transports.</summary>
    internal static class TezTunnelControl
    {
        /// <summary>How long to wait for the bridge's reply to a repoint.</summary>
        internal const int RepointAckTimeoutMs = 3_000;

        internal static string Repoint(string addr)
        {
            return "{\"type\":\"tez:repoint\",\"addr\":\"" + addr + "\"}";
        }

        /// <summary>Read a repoint reply. False for every other control frame.</summary>
        internal static bool TryReadRepointAck(string json, out bool ok, out string error)
        {
            ok = false;
            error = null;
            if (json.IndexOf("tez:repoint", StringComparison.Ordinal) < 0)
            {
                return false;
            }
            try
            {
                var ack = JsonUtility.FromJson<RepointAckMessage>(json);
                if (ack == null || ack.type != "tez:repoint")
                {
                    return false;
                }
                ok = ack.ok;
                error = ack.error;
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Tez] unreadable repoint control frame: {e.Message}");
                return false;
            }
        }

        [Serializable]
        sealed class RepointAckMessage
        {
            public string type;
            public string addr;
            public bool ok;
            public string error;
        }
    }
}
