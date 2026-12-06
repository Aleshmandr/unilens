using UnityEngine;

namespace Game
{
    public class Enemy : MonoBehaviour
    {
        [SerializeField] private int armor;
        private int unusedField;
        private int health;

        public int Health => health;

        private void Awake()
        {
            health = armor;
        }

        private void Update()
        {
            health--;
        }

        private void Unused()
        {
        }

        public void Warn()
        {
            int unused;
#pragma warning disable CS0168
            int hidden;
#pragma warning restore CS0168
        }
    }
}
