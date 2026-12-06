using UnityEngine;

namespace Game
{
    public class Spawner : MonoBehaviour
    {
        public Player prefab;
        [SerializeField] private int count = 3;

        private void Start()
        {
            for (int i = 0; i < count; i++)
            {
                Spawn();
            }
        }

        public Player Spawn()
        {
            Player player = Instantiate(prefab);
            player.TakeDamage(1);
            return player;
        }
    }
}