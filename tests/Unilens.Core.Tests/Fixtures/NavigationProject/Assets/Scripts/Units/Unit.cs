using System;
using UnityEngine;

namespace Nav.Units
{
    /// <summary>A unit on the battlefield, see <see cref="IMovable"/>.</summary>
    public abstract partial class Unit : MonoBehaviour, IMovable
    {
        [SerializeField] private float speed = 2f;
        public int health = 10;

        public float Speed => speed;

        public event Action<int> Damaged;

        public abstract void Fire();

        public virtual void TakeHit(int damage)
        {
            health -= damage;
            Damaged?.Invoke(damage);
        }

        partial void OnMoved(float distance);

        private void Update()
        {
            Move(speed * Time.deltaTime);
        }
    }
}
