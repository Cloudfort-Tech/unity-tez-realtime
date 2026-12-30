using System.Collections.Generic;
using Tez.Protocol;
using UnityEngine;

namespace Tez
{
    /// <summary>
    /// Client-side mirror of one remote player: the latest authoritative
    /// state plus a small receive-timestamped sample buffer used to
    /// interpolate movement between server snapshots. Supports both 2D
    /// and 3D state.
    ///
    /// The buffer is maintained on whichever single thread applies
    /// snapshots (the main thread, when driven through Pump) — never
    /// concurrently from two threads.
    /// </summary>
    public sealed class TezPlayerView
    {
        struct Sample
        {
            public double Time;
            public Vector2 Pos;
            public float Facing;
            public Vector3 Pos3D;
            public Quaternion Rotation;
        }

        // Circular sample buffer; writes are always chronological.
        readonly Sample[] _buf = new Sample[32];
        int _start;
        int _count;

        /// <summary>Ticks further back than this mean the server's counter restarted.</summary>
        const int MaxLateTicks = 300;

        // Tick that last wrote each field, in mask-bit order.
        readonly uint[] _fieldTicks = new uint[7];

        public uint PeerId { get; }
        public Vector2 Position { get; private set; }
        public Vector2 Velocity { get; private set; }
        public float Facing { get; private set; }
        public Vector3 Position3D { get; private set; }
        public Vector3 Velocity3D { get; private set; }
        public Quaternion Rotation { get; private set; }
        public Vector3 Scale { get; private set; }
        public uint LastTick { get; private set; }
        /// <summary>True once at least one full (F_ALL) snapshot has been applied.</summary>
        public bool HasFullSnapshot { get; private set; }

        internal TezPlayerView(uint peerId, Vector2 initialPosition)
        {
            PeerId = peerId;
            Position = initialPosition;
            Position3D = new Vector3(initialPosition.x, 0f, initialPosition.y);
            Rotation = Quaternion.identity;
            Scale = Vector3.one;
        }

        /// <summary>
        /// Positions jumping farther than this between consecutive samples
        /// (join spawns, backpressure resyncs) reset the interpolation
        /// history so we never sweep across a discontinuity.
        /// </summary>
        public const float TeleportDistance = 25f;

        internal void ApplyDelta(in TezPlayerDelta delta, uint tick, double now)
        {
            // UDP reorders: a late snapshot must not roll back newer state,
            // but fields nothing newer has touched are still worth taking.
            bool late = IsOlderTick(tick, LastTick);
            if (delta.HasPos && Take(0, tick, late)) Position = delta.Pos;
            if (delta.HasVel && Take(1, tick, late)) Velocity = delta.Vel;
            if (delta.HasFacing && Take(2, tick, late)) Facing = delta.Facing;
            if (delta.HasPos3D && Take(3, tick, late)) Position3D = delta.Pos3D;
            if (delta.HasVel3D && Take(4, tick, late)) Velocity3D = delta.Vel3D;
            if (delta.HasRotation && Take(5, tick, late)) Rotation = delta.Rotation;
            if (delta.HasScale && Take(6, tick, late)) Scale = delta.Scale;
            if (delta.Mask == TezWire.FAll)
            {
                HasFullSnapshot = true;
            }
            if (late)
            {
                return; // the sample buffer stays chronological
            }
            LastTick = tick;

            // Full masks occur during normal play (all fields changing when
            // a player starts moving), so discontinuities are detected by
            // distance instead: a big jump wipes the sample history.
            if (_count > 0 && (Position - At(_count - 1).Pos).sqrMagnitude > TeleportDistance * TeleportDistance)
            {
                _start = 0;
                _count = 0;
            }

            int end = (_start + _count) % _buf.Length;
            _buf[end] = new Sample { Time = now, Pos = Position, Facing = Facing, Pos3D = Position3D, Rotation = Rotation };
            if (_count == _buf.Length)
            {
                _start = (_start + 1) % _buf.Length;
            }
            else
            {
                _count++;
            }
        }

        bool Take(int field, uint tick, bool late)
        {
            if (late && IsOlderTick(tick, _fieldTicks[field]))
            {
                return false;
            }
            _fieldTicks[field] = tick;
            return true;
        }

        internal static bool IsOlderTick(uint tick, uint reference)
        {
            int behind = unchecked((int)(reference - tick));
            return behind > 0 && behind <= MaxLateTicks;
        }

        Sample At(int i) => _buf[(_start + i) % _buf.Length];

        /// <summary>
        /// Interpolated pose at <paramref name="renderTime"/> (a value from
        /// <see cref="TezClient.NetworkTime"/>, taken on the thread that
        /// pumps the client). Before/after the buffered range the pose clamps
        /// to the oldest/newest sample, extrapolating at most
        /// <paramref name="maxExtrapolation"/> seconds along the last known
        /// velocity.
        /// </summary>
        public void SampleInterpolated(double renderTime, float maxExtrapolation, out Vector2 pos, out float facing)
        {
            if (_count == 0)
            {
                pos = Position;
                facing = Facing;
                return;
            }

            var newest = At(_count - 1);
            if (renderTime >= newest.Time)
            {
                double ahead = renderTime - newest.Time;
                if (ahead > maxExtrapolation)
                {
                    ahead = maxExtrapolation;
                }
                pos = newest.Pos + Velocity * (float)ahead;
                facing = newest.Facing;
                return;
            }

            var oldest = At(0);
            if (renderTime <= oldest.Time)
            {
                pos = oldest.Pos;
                facing = oldest.Facing;
                return;
            }

            // Walk from newest back to find the bracketing pair.
            for (int i = _count - 1; i > 0; i--)
            {
                var s1 = At(i);
                var s0 = At(i - 1);
                if (renderTime >= s0.Time && renderTime <= s1.Time)
                {
                    double span = s1.Time - s0.Time;
                    float t = span > 0.0 ? (float)((renderTime - s0.Time) / span) : 1f;
                    pos = Vector2.LerpUnclamped(s0.Pos, s1.Pos, t);
                    facing = Mathf.LerpAngle(s0.Facing * Mathf.Rad2Deg, s1.Facing * Mathf.Rad2Deg, t) * Mathf.Deg2Rad;
                    return;
                }
            }

            pos = newest.Pos;
            facing = newest.Facing;
        }

        /// <summary>
        /// Interpolated 3D pose at <paramref name="renderTime"/>. Outputs
        /// position, rotation, and scale. Extrapolation uses Velocity3D.
        /// </summary>
        public void SampleInterpolated3D(double renderTime, float maxExtrapolation, out Vector3 pos, out Quaternion rot, out Vector3 scale)
        {
            if (_count == 0)
            {
                pos = Position3D;
                rot = Rotation;
                scale = Scale;
                return;
            }

            var newest = At(_count - 1);
            if (renderTime >= newest.Time)
            {
                double ahead = renderTime - newest.Time;
                if (ahead > maxExtrapolation)
                {
                    ahead = maxExtrapolation;
                }
                pos = newest.Pos3D + Velocity3D * (float)ahead;
                rot = newest.Rotation;
                scale = Scale;
                return;
            }

            var oldest = At(0);
            if (renderTime <= oldest.Time)
            {
                pos = oldest.Pos3D;
                rot = oldest.Rotation;
                scale = Scale;
                return;
            }

            // Walk from newest back to find the bracketing pair.
            for (int i = _count - 1; i > 0; i--)
            {
                var s1 = At(i);
                var s0 = At(i - 1);
                if (renderTime >= s0.Time && renderTime <= s1.Time)
                {
                    double span = s1.Time - s0.Time;
                    float t = span > 0.0 ? (float)((renderTime - s0.Time) / span) : 1f;
                    pos = Vector3.LerpUnclamped(s0.Pos3D, s1.Pos3D, t);
                    rot = Quaternion.SlerpUnclamped(s0.Rotation, s1.Rotation, t);
                    scale = Scale;
                    return;
                }
            }

            pos = newest.Pos3D;
            rot = newest.Rotation;
            scale = Scale;
        }
    }

    /// <summary>
    /// Client-side mirror of the authoritative room state — the exact state
    /// model the Tez engine simulates (planar position, velocity, facing).
    /// Deltas arriving in StateDelta snapshots are applied onto per-player
    /// views; unknown peers are seeded at their deterministic spawn point,
    /// mirroring the server's PlayerState::spawn.
    ///
    /// 3D/VR games typically map the planar (x, y) pair onto their own
    /// ground plane and the facing float onto yaw; game-specific state
    /// beyond this model travels over Custom/Action events.
    /// </summary>
    public sealed class TezWorldMirror
    {
        readonly Dictionary<uint, TezPlayerView> _players = new Dictionary<uint, TezPlayerView>();

        /// <summary>All players in the current room, including the local one.</summary>
        public IReadOnlyDictionary<uint, TezPlayerView> Players => _players;

        public int Count => _players.Count;

        /// <summary>Server tick of the most recently applied snapshot.</summary>
        public uint LastTick { get; private set; }

        public TezPlayerView GetView(uint peerId)
        {
            return _players.TryGetValue(peerId, out var view) ? view : null;
        }

        /// <summary>
        /// Get or create the view for a peer (new views start at the
        /// deterministic spawn point). Useful to pre-create a view when the
        /// Joined event arrives, before the first snapshot.
        /// </summary>
        public TezPlayerView EnsureView(uint peerId)
        {
            if (!_players.TryGetValue(peerId, out var view))
            {
                view = new TezPlayerView(peerId, SpawnPosition(peerId));
                _players[peerId] = view;
            }
            return view;
        }

        /// <summary>Deterministic spawn point the server derives from the peer id.</summary>
        public static Vector2 SpawnPosition(uint peer)
        {
            return new Vector2((peer % 32) * 4f, ((peer / 32) % 32) * 4f);
        }

        /// <summary>Deterministic 3D spawn point (XZ plane, Y=0).</summary>
        public static Vector3 SpawnPosition3D(uint peer)
        {
            var pos2D = SpawnPosition(peer);
            return new Vector3(pos2D.x, 0f, pos2D.y);
        }

        public bool RemovePlayer(uint peer)
        {
            return _players.Remove(peer);
        }

        public void Clear()
        {
            _players.Clear();
            LastTick = 0;
        }

        /// <summary>
        /// Apply a decoded snapshot (deltas applied onto per-player views,
        /// timestamped with the given clock reading). Public so hosts with
        /// custom transports or replay tooling can drive the mirror.
        /// </summary>
        public void ApplySnapshot(uint tick, TezPlayerDelta[] deltas, int count, double now)
        {
            for (int i = 0; i < count; i++)
            {
                EnsureView(deltas[i].Peer).ApplyDelta(deltas[i], tick, now);
            }
            if (count > 0 && !TezPlayerView.IsOlderTick(tick, LastTick))
            {
                LastTick = tick;
            }
        }
    }
}
