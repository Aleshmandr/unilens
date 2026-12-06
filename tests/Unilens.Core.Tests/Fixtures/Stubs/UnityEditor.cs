// A small stand-in for UnityEditor.dll, compiled by FixtureProject against the UnityEngine stub.
using System;

namespace UnityEditor
{
    public class Editor : UnityEngine.ScriptableObject
    {
        public UnityEngine.Object target;

        public virtual void OnInspectorGUI()
        {
        }

        public void DrawDefaultInspector()
        {
        }
    }

    public class EditorWindow : UnityEngine.ScriptableObject
    {
        public static T GetWindow<T>() where T : EditorWindow => null;

        public void Show()
        {
        }
    }

    public class ScriptableWizard : EditorWindow
    {
    }

    public class AssetPostprocessor
    {
        public string assetPath;
    }

    public class AssetModificationProcessor
    {
    }

    [AttributeUsage(AttributeTargets.Class)]
    public sealed class CustomEditor : Attribute
    {
        public CustomEditor(Type inspectedType)
        {
        }
    }

    [AttributeUsage(AttributeTargets.Method)]
    public sealed class MenuItem : Attribute
    {
        public MenuItem(string itemName)
        {
        }
    }

    public static class AssetDatabase
    {
        public static string GetAssetPath(UnityEngine.Object assetObject) => string.Empty;
    }
}
