using System.Collections.Generic;
using UnityEngine;

namespace Tez
{
    /// <summary>
    /// Identity marker — "this GameObject takes part in the Tez room".
    /// Add it to any object that is synced over the realtime service;
    /// <see cref="TezNetworkTransform"/> requires it, and
    /// <see cref="TezNetworkSpawner"/> assigns it to everything it spawns.
    ///
    /// Each networked object represents exactly one peer. The local player's
    /// object has <see cref="IsOwner"/> true; every other peer's object is a
    /// remote replica interpolated from server snapshots.
    /// </summary>
    [AddComponentMenu("Tez/Tez Network Object")]
    public sealed class TezNetworkObject : MonoBehaviour
    {
        static readonly Dictionary<uint, TezNetworkObject> _byPeer = new Dictionary<uint, TezNetworkObject>();

        /// <summary>Tez peer id this object represents (0 until assigned).</summary>
        public uint PeerId { get; private set; }

        /// <summary>True when the local player controls this object.</summary>
        public bool IsOwner { get; private set; }

        /// <summary>The networked object for a peer, or null if not spawned.</summary>
        public static TezNetworkObject Find(uint peerId)
        {
            return _byPeer.TryGetValue(peerId, out var obj) ? obj : null;
        }

        /// <summary>
        /// Assign the identity and register the object. Called by
        /// <see cref="TezNetworkSpawner"/> for spawned instances, or by an
        /// owner-mode <see cref="TezNetworkTransform"/> for objects placed
        /// directly in the scene.
        /// </summary>
        public void SetIdentity(uint peerId, bool isOwner)
        {
            if (PeerId != 0 && PeerId != peerId)
            {
                _byPeer.Remove(PeerId);
            }
            PeerId = peerId;
            IsOwner = isOwner;
            _byPeer[peerId] = this;
        }

        void OnDestroy()
        {
            if (PeerId != 0 && _byPeer.TryGetValue(PeerId, out var obj) && obj == this)
            {
                _byPeer.Remove(PeerId);
            }
        }
    }
}
