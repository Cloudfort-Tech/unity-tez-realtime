using UnityEngine;

namespace Tez
{
    /// <summary>
    /// A movement-input source for a locally controlled
    /// <see cref="TezNetworkTransform"/>. Implement this on any
    /// MonoBehaviour — keyboard, gamepad, touch, VR controller — and place
    /// it on the same GameObject (or a child): the networked transform asks
    /// it for a direction every frame and streams that direction to the
    /// server as velocity.
    ///
    /// Keeping input behind this one-method contract means the sync layer
    /// never cares how your game reads input.
    /// </summary>
    public interface ITezMoveInput
    {
        /// <summary>
        /// Desired movement direction in world X/Y. Magnitudes above 1 are
        /// normalized by the sync layer; zero means "stand still".
        /// </summary>
        Vector2 GetMove();
    }
}
