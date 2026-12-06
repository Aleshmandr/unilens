using UnityEngine;

namespace Game
{
    [CreateAssetMenu(fileName = "Weapon", menuName = "Game/Weapon")]
    public class WeaponConfig : ScriptableObject
    {
        public int damage = 10;
        public string displayName;
        [SerializeField] private Color tint;

        public Color Tint => tint;

        private void OnValidate()
        {
            damage = Mathf.Max(0, damage);
        }

        public void Describe()
        {
        }
    }
}