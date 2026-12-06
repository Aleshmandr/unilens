using UnityEngine;

namespace Nav.Units
{
    public abstract partial class Unit
    {
        public float Travelled { get; private set; }

        /// <summary>Moves the unit forward by <paramref name="distance"/>.</summary>
        /// <param name="distance">How far to move.</param>
        public void Move(float distance)
        {
            Travelled += distance;
            OnMoved(distance);
        }

        partial void OnMoved(float distance)
        {
            Debug.Log(distance);
        }
    }
}
