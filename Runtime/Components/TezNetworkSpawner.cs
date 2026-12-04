using System.Collections.Generic;
using UnityEngine;

namespace Tez
{
    /// <summary>
    /// Spawns one instance of a prefab for every peer in the room — the
    /// "arrange a prefab once, it appears for everyone" piece. Point
    /// <see cref="PlayerPrefab"/> at a GameObject carrying
    /// <see cref="TezNetworkObject"/> + <see cref="TezNetworkTransform"/>
    /// (plus any visuals/input you like) and the spawner handles the whole
    /// join/leave lifecycle:
    ///
    /// - room joined  -> instantiate the local instance (+ anyone already in the room),
    /// - peer joined  -> instantiate their replica,
    /// - peer left    -> destroy their replica,
    /// - disconnected -> destroy everything.
    ///
    /// Instances are placed at the deterministic server spawn point for
    /// their peer id; the spawned local instance is switched to
    /// <see cref="TezTransformControl.LocallyControlled"/>, replicas stay
    /// <see cref="TezTransformControl.RemoteSynced"/>.
    /// </summary>
    [AddComponentMenu("Tez/Tez Network Spawner")]
    public sealed class TezNetworkSpawner : MonoBehaviour
    {
        [Tooltip("Prefab instantiated for every peer in the room. Must carry TezNetworkObject and TezNetworkTransform.")]
        public GameObject PlayerPrefab;

        [Tooltip("Optional parent for spawned instances (keeps the hierarchy tidy). Defaults to the scene root.")]
        public Transform SpawnRoot;

        [Tooltip("Also instantiate the local player's instance. Disable if your scene already contains a LocallyControlled object.")]
        public bool SpawnLocal = true;

        readonly Dictionary<uint, GameObject> _spawned = new Dictionary<uint, GameObject>();
        TezClient _client;
        bool _inRoom;

        void Update()
        {
            // Reconcile against the world mirror: peers already present when
            // we join are seeded into the mirror by snapshots, which can
            // arrive after JoinSucceeded fires — a one-shot catch-up would
            // miss them, so we keep checking while in a room.
            if (_inRoom && _client != null)
            {
                foreach (var peer in _client.World.Players.Keys)
                {
                    if (!_spawned.ContainsKey(peer))
                    {
                        SpawnPeer(peer, peer == _client.PeerId);
                    }
                }
            }
        }

        void Start()
        {
            var manager = TezManager.Instance;
            if (manager == null)
            {
                Debug.LogError("[Tez] TezNetworkSpawner needs a TezManager in the scene — it owns the connection.", this);
                enabled = false;
                return;
            }
            manager.ClientCreated += OnClientCreated;
            if (manager.Client != null)
            {
                OnClientCreated(manager.Client);
            }
        }

        void OnDestroy()
        {
            var manager = TezManager.Instance;
            if (manager != null)
            {
                manager.ClientCreated -= OnClientCreated;
            }
            Unbind();
        }

        void OnClientCreated(TezClient client)
        {
            // The client is re-created on every reconnect: re-subscribe.
            Unbind();
            _client = client;
            client.JoinSucceeded += OnJoinSucceeded;
            client.LeftRoom += OnLeftRoom;
            client.PlayerJoined += OnPlayerJoined;
            client.PlayerLeft += OnPlayerLeft;
            client.Disconnected += OnDisconnected;

            // Late bind after a reconnect: we may already be in a room.
            _inRoom = client.State == TezClientState.JoinedRoom;
            if (_inRoom)
            {
                SpawnAllPresent(client);
            }
        }

        void Unbind()
        {
            if (_client == null)
            {
                return;
            }
            _client.JoinSucceeded -= OnJoinSucceeded;
            _client.LeftRoom -= OnLeftRoom;
            _client.PlayerJoined -= OnPlayerJoined;
            _client.PlayerLeft -= OnPlayerLeft;
            _client.Disconnected -= OnDisconnected;
            _client = null;
        }

        void OnJoinSucceeded(TezRoomEventArgs e)
        {
            _inRoom = true;
            if (_client != null)
            {
                SpawnAllPresent(_client);
            }
        }

        void SpawnAllPresent(TezClient client)
        {
            if (SpawnLocal)
            {
                SpawnPeer(client.PeerId, owner: true);
            }
            foreach (var peer in client.World.Players.Keys)
            {
                if (peer != client.PeerId)
                {
                    SpawnPeer(peer, owner: false);
                }
            }
        }

        void OnPlayerJoined(TezPlayerEventArgs e)
        {
            if (_client != null && e.PeerId != _client.PeerId)
            {
                SpawnPeer(e.PeerId, owner: false);
            }
        }

        void OnPlayerLeft(TezPlayerLeftEventArgs e)
        {
            Despawn(e.PeerId);
        }

        void OnLeftRoom(TezRoomEventArgs e)
        {
            ClearSpawned();
        }

        void OnDisconnected(TezDisconnectedEventArgs e)
        {
            ClearSpawned();
        }

        void ClearSpawned()
        {
            _inRoom = false;
            foreach (var go in _spawned.Values)
            {
                if (go != null)
                {
                    Destroy(go);
                }
            }
            _spawned.Clear();
        }

        void SpawnPeer(uint peer, bool owner)
        {
            if (PlayerPrefab == null || _spawned.ContainsKey(peer))
            {
                return;
            }

            var go = Instantiate(PlayerPrefab, SpawnRoot);
            go.name = $"Player P{peer}{(owner ? " (you)" : "")}";

            var sync = go.GetComponent<TezNetworkTransform>();
            bool use3D = sync != null && sync.Use3D;

            // Deterministic server spawn point for this peer id.
            if (use3D)
            {
                var spawn3D = TezWorldMirror.SpawnPosition3D(peer);
                go.transform.position = spawn3D;
            }
            else
            {
                var spawn = TezWorldMirror.SpawnPosition(peer);
                var p = go.transform.position;
                go.transform.position = new Vector3(spawn.x, spawn.y, p.z);
            }

            var identity = go.GetComponent<TezNetworkObject>();
            if (identity != null)
            {
                identity.SetIdentity(peer, owner);
            }
            if (sync != null)
            {
                sync.Control = owner
                    ? TezTransformControl.LocallyControlled
                    : TezTransformControl.RemoteSynced;
            }

            _spawned[peer] = go;
        }

        void Despawn(uint peer)
        {
            if (_spawned.TryGetValue(peer, out var go))
            {
                _spawned.Remove(peer);
                if (go != null)
                {
                    Destroy(go);
                }
            }
        }
    }
}
