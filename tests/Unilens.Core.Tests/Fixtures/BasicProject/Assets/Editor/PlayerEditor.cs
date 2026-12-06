using Game;
using UnityEditor;
using UnityEngine;

namespace GameEditor
{
    [CustomEditor(typeof(Player))]
    public class PlayerEditor : Editor
    {
        public override void OnInspectorGUI()
        {
            DrawDefaultInspector();
            Player player = (Player)target;
            Debug.Log(player.Health);
        }

        private void OnSceneGUI()
        {
        }

        [MenuItem("Game/Heal Player")]
        private static void HealSelected()
        {
        }
    }

    public class TextureImportRules : AssetPostprocessor
    {
        private void OnPreprocessTexture()
        {
        }

        private static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
        {
        }
    }
}
