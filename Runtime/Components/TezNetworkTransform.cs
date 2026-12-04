using UnityEngine;

namespace Tez
{
    /// <summary>How a <see cref="TezNetworkTransform"/> is driven.</summary>
    public enum TezTransformControl
    {
        /// <summary>
        /// A remote peer's replica: pose is interpolated from the server's
        /// snapshots of that peer (see <see cref="TezWorldMirror"/>).
        /// </summary>
        RemoteSynced,

        /// <summary>
        /// The object the local player controls: input direction is read
        /// from an <see cref="ITezMoveInput"/> component, streamed to the
        /// server as velocity, and rendered through the SDK's client-side
        /// predictor so movement feels instant despite the round-trip.
        /// </summary>
        LocallyControlled,
    }

    /// <summary>
    /// Continuous pose sync over Tez: the component that actually "syncs an
    /// object". Put it on any GameObject next to a
    /// <see cref="TezNetworkObject"/>.
    ///
    /// The engine's authoritative state model is one planar state per peer
    /// (position x/y, velocity, facing), so each client continuously syncs
    /// ONE controlled object; every other peer's object arrives interpolated
    /// from snapshots. Anything beyond that model (health, pickups, doors)
    /// travels over Action/Custom messages instead.
    ///
    /// The server places each peer at a deterministic spawn point derived
    /// from the peer id on join (see
    /// <see cref="TezWorldMirror.SpawnPosition"/>); the object snaps there
    /// with the first full snapshot regardless of where it sat in the scene.
    ///
    /// Set <see cref="Use3D"/> to true for 3D games to use the full 3D state
    /// (position, rotation, scale) from the server.
    /// </summary>
    [AddComponentMenu("Tez/Tez Network Transform")]
    [RequireComponent(typeof(TezNetworkObject))]
    public sealed class TezNetworkTransform : MonoBehaviour
    {
        [Header("Control")]
        [Tooltip("LocallyControlled = the object you steer (needs an ITezMoveInput component on this GameObject). RemoteSynced = another peer's replica, interpolated from snapshots.")]
        public TezTransformControl Control = TezTransformControl.RemoteSynced;

        [Header("Owner settings")]
        [Tooltip("Movement speed in world units per second, applied to the direction returned by the ITezMoveInput component.")]
        public float MoveSpeed = 6f;

        [Tooltip("Rotate this transform to face the movement direction (Z-axis rotation, 2D style).")]
        public bool SyncFacing = true;

        [Header("3D settings")]
        [Tooltip("Use full 3D state (position, rotation, scale) instead of 2D planar state. Enable for 3D games.")]
        public bool Use3D = false;

        [Header("Remote settings")]
        [Tooltip("Interpolation delay for this object only, in seconds. 0 uses the client-wide default (TezClientConfig.InterpolationDelaySec). Higher = smoother but later.")]
        public float InterpolationDelayOverride = 0f;

        static int _ownerCount;

        TezNetworkObject _identity;
        ITezMoveInput _moveInput;
        float _lastFacing;
        float _lastInputSent;

        void Awake()
        {
            _identity = GetComponent<TezNetworkObject>();
            _moveInput = GetComponent<ITezMoveInput>();
            if (_moveInput == null)
            {
                _moveInput = GetComponentInChildren<ITezMoveInput>();
            }
        }

        void OnEnable()
        {
            if (Control == TezTransformControl.LocallyControlled)
            {
                _ownerCount++;
                if (_ownerCount > 1)
                {
                    Debug.LogWarning("[Tez] more than one LocallyControlled TezNetworkTransform is enabled — the engine syncs one planar state per peer, so only one object per client can be steered continuously.", this);
                }
            }
        }

        void OnDisable()
        {
            if (Control == TezTransformControl.LocallyControlled && _ownerCount > 0)
            {
                _ownerCount--;
            }
        }

        void Update()
        {
            var manager = TezManager.Instance;
            var client = manager != null ? manager.Client : null;
            if (client == null)
            {
                return;
            }

            if (Control == TezTransformControl.LocallyControlled)
            {
                UpdateOwner(client);
            }
            else
            {
                UpdateRemote(client);
            }
        }

        void UpdateOwner(TezClient client)
        {
            if (client.State != TezClientState.JoinedRoom)
            {
                return;
            }
            if (_identity.PeerId == 0)
            {
                // Scene-placed owner object: claim the local peer id now.
                _identity.SetIdentity(client.PeerId, isOwner: true);
                _lastFacing = 0f;
            }
            if (!client.Predictor.Initialized)
            {
                // Initialize the predictor at the deterministic spawn point so
                // the object is positioned immediately; the first authoritative
                // snapshot reconciles any difference.
                var spawn = TezWorldMirror.SpawnPosition(client.PeerId);
                client.Predictor.Initialize(spawn, 0f);
            }

            var dir = _moveInput != null ? _moveInput.GetMove() : Vector2.zero;
            if (dir.sqrMagnitude > 1f)
            {
                dir.Normalize();
            }
            var vel = dir * MoveSpeed;
            float facing = dir.sqrMagnitude > 0.0001f
                ? Mathf.Atan2(dir.y, dir.x)
                : _lastFacing;
            _lastFacing = facing;

            // Predict locally for instant feedback; the client reconciles
            // toward every authoritative snapshot on its own.
            client.Predictor.Integrate(vel, Time.deltaTime);

            // Stream input at the server's tick rate (capped at 30 Hz).
            float rate = Mathf.Min(client.TickRate > 0 ? client.TickRate : (byte)30, 30);
            if (Time.time - _lastInputSent >= 1f / rate)
            {
                _lastInputSent = Time.time;
                client.SendInput(vel, facing);
            }

            ApplyPose(client.Predictor.PredictedPosition, client.Predictor.PredictedFacing);
        }

        void UpdateRemote(TezClient client)
        {
            uint peer = _identity.PeerId;
            if (peer == 0)
            {
                return;
            }
            var view = client.World.GetView(peer);
            if (view == null)
            {
                return;
            }

            float delay = InterpolationDelayOverride > 0f
                ? InterpolationDelayOverride
                : client.Config.InterpolationDelaySec;

            if (Use3D)
            {
                view.SampleInterpolated3D(
                    client.NetworkTime - delay,
                    client.Config.MaxExtrapolationSec,
                    out var pos, out var rot, out var scale);
                ApplyPose3D(pos, rot, scale);
            }
            else
            {
                view.SampleInterpolated(
                    client.NetworkTime - delay,
                    client.Config.MaxExtrapolationSec,
                    out var pos2D, out var facing);
                ApplyPose(pos2D, facing);
            }
        }

        void ApplyPose(Vector2 pos, float facing)
        {
            // Planar (x, y) state; the object keeps whatever Z it was
            // placed at so layered 2D layouts and cameras stay intact.
            var p = transform.position;
            transform.position = new Vector3(pos.x, pos.y, p.z);
            if (SyncFacing)
            {
                var e = transform.eulerAngles;
                e.z = facing * Mathf.Rad2Deg;
                transform.eulerAngles = e;
            }
        }

        void ApplyPose3D(Vector3 pos, Quaternion rot, Vector3 scale)
        {
            transform.position = pos;
            if (SyncFacing)
            {
                transform.rotation = rot;
            }
            transform.localScale = scale;
        }
    }
}
