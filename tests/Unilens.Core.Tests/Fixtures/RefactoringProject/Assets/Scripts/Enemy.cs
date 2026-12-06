using System;
using UnityEngine;

namespace Arena
{
    /// <summary>An enemy tank.</summary>
    public class Enemy : MonoBehaviour
    {
        [SerializeField] private int health = 10;
        public float speed = 2f;
        [SerializeReference] private Loot loot;
        public int unusedCounter;

        [field: SerializeField] public string Title { get; private set; }

        public event Action Died;

        public int Health => health;

        private void Update()
        {
            transform.position = new Vector3(speed * Time.deltaTime, 0f, 0f);
        }

        public void OnHit()
        {
            TakeHit(1);
        }

        /// <summary>Takes <paramref name="amount"/> damage.</summary>
        public void TakeHit(int amount)
        {
            health -= amount;
            if (health <= 0)
            {
                Died?.Invoke();
            }
        }

        public void TakeHit(int amount, string source)
        {
            Debug.Log(source);
            TakeHit(amount);
        }

        public Loot DropLoot() => loot;
    }
}