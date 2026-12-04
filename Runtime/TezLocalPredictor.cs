using UnityEngine;

namespace Tez
{
    /// <summary>
    /// Lightweight client-side prediction for the local player. The server
    /// stays authoritative (it integrates pos += vel*dt at its tick rate);
    /// this predictor integrates the same velocity locally and softly
    /// reconciles toward every authoritative snapshot instead of waiting a
    /// full round-trip for movement to register. Supports both 2D and 3D.
    /// </summary>
    public sealed class TezLocalPredictor
    {
        /// <summary>Hard snap threshold (world units) for reconciliation errors.</summary>
        public float SnapDistance = 3f;

        /// <summary>Per-second rate at which smaller errors are corrected.</summary>
        public float CorrectionRate = 10f;

        public Vector2 PredictedPosition { get; set; }
        public float PredictedFacing { get; set; }
        public Vector3 PredictedPosition3D { get; set; }
        public Quaternion PredictedRotation { get; set; }
        public bool Initialized { get; private set; }

        public void Initialize(Vector2 position, float facing = 0f)
        {
            PredictedPosition = position;
            PredictedFacing = facing;
            PredictedPosition3D = new Vector3(position.x, 0f, position.y);
            PredictedRotation = Quaternion.Euler(0f, facing * Mathf.Rad2Deg, 0f);
            Initialized = true;
        }

        public void Initialize3D(Vector3 position, Quaternion rotation)
        {
            PredictedPosition3D = position;
            PredictedRotation = rotation;
            PredictedPosition = new Vector2(position.x, position.z);
            PredictedFacing = rotation.eulerAngles.y * Mathf.Deg2Rad;
            Initialized = true;
        }

        /// <summary>Advance the prediction by dt using the desired velocity (rad/s semantics: units/s).</summary>
        public void Integrate(Vector2 desiredVelocity, float dt)
        {
            if (!Initialized)
            {
                return;
            }
            PredictedPosition += desiredVelocity * dt;
            // Update 3D position on XZ plane
            PredictedPosition3D = new Vector3(PredictedPosition.x, PredictedPosition3D.y, PredictedPosition.y);
        }

        /// <summary>Advance 3D prediction by dt using desired 3D velocity.</summary>
        public void Integrate3D(Vector3 desiredVelocity, float dt)
        {
            if (!Initialized)
            {
                return;
            }
            PredictedPosition3D += desiredVelocity * dt;
            // Keep 2D in sync (XZ plane)
            PredictedPosition = new Vector2(PredictedPosition3D.x, PredictedPosition3D.z);
        }

        /// <summary>Pull the prediction toward the authoritative state.</summary>
        public void Reconcile(Vector2 authoritativePosition, float authoritativeFacing, float dt)
        {
            if (!Initialized)
            {
                Initialize(authoritativePosition, authoritativeFacing);
                return;
            }

            Vector2 error = authoritativePosition - PredictedPosition;
            if (error.magnitude > SnapDistance || float.IsNaN(error.x) || float.IsNaN(error.y))
            {
                PredictedPosition = authoritativePosition;
            }
            else
            {
                PredictedPosition += error * Mathf.Min(1f, CorrectionRate * dt);
            }
            PredictedFacing = authoritativeFacing;
            // Sync 3D
            PredictedPosition3D = new Vector3(PredictedPosition.x, PredictedPosition3D.y, PredictedPosition.y);
            PredictedRotation = Quaternion.Euler(0f, authoritativeFacing * Mathf.Rad2Deg, 0f);
        }

        /// <summary>Pull the 3D prediction toward the authoritative state.</summary>
        public void Reconcile3D(Vector3 authoritativePosition, Quaternion authoritativeRotation, float dt)
        {
            if (!Initialized)
            {
                Initialize3D(authoritativePosition, authoritativeRotation);
                return;
            }

            Vector3 error = authoritativePosition - PredictedPosition3D;
            if (error.magnitude > SnapDistance || float.IsNaN(error.x) || float.IsNaN(error.y) || float.IsNaN(error.z))
            {
                PredictedPosition3D = authoritativePosition;
            }
            else
            {
                PredictedPosition3D += error * Mathf.Min(1f, CorrectionRate * dt);
            }
            PredictedRotation = authoritativeRotation;
            // Sync 2D (XZ plane)
            PredictedPosition = new Vector2(PredictedPosition3D.x, PredictedPosition3D.z);
            PredictedFacing = authoritativeRotation.eulerAngles.y * Mathf.Deg2Rad;
        }
    }
}
