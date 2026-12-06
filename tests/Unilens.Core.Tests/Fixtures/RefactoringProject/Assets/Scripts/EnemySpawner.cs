using UnityEngine;

namespace Arena
{
    public class EnemySpawner : MonoBehaviour
    {
        public Enemy prefab;

        public Enemy Spawn()
        {
            Enemy enemy = Instantiate(prefab);
            enemy.TakeHit(0);
            enemy.speed = 3f;
            return enemy;
        }
    }
}