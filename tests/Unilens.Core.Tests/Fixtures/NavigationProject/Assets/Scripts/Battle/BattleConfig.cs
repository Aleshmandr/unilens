using UnityEngine;

namespace Nav.Battle
{
    [CreateAssetMenu(fileName = "Battle", menuName = "Nav/Battle")]
    public class BattleConfig : ScriptableObject
    {
        public int turns = 10;
        [System.NonSerialized] public int runtimeOnly;

        [field: SerializeField] public float Gravity { get; private set; } = 9.8f;
        public Nav.Tools.FloatRange spread;

        private void OnValidate()
        {
            turns = Mathf.Max(1, turns);
        }
    }
}
