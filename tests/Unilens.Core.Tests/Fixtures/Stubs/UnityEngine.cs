// A small stand-in for UnityEngine.dll: just the types the fixtures use, with Unity's names and shapes.
// FixtureProject compiles it into Library/UnityStubs/UnityEngine.dll of each fixture copy.
using System;
using System.Collections;

namespace UnityEngine
{
    public class Object
    {
        public string name;

        public static void Destroy(Object obj)
        {
        }

        public static T Instantiate<T>(T original) where T : Object => original;

        public static implicit operator bool(Object exists) => !ReferenceEquals(exists, null);
    }

    public class Component : Object
    {
        public GameObject gameObject;
        public Transform transform;

        public T GetComponent<T>() => default(T);
    }

    public class Behaviour : Component
    {
        public bool enabled;
    }

    public class MonoBehaviour : Behaviour
    {
        public Coroutine StartCoroutine(IEnumerator routine) => null;

        public void Invoke(string methodName, float time)
        {
        }
    }

    public class ScriptableObject : Object
    {
        public static T CreateInstance<T>() where T : ScriptableObject => null;
    }

    public abstract class StateMachineBehaviour : ScriptableObject
    {
    }

    public sealed class GameObject : Object
    {
        public Transform transform;

        public T AddComponent<T>() where T : Component => null;

        public void SetActive(bool value)
        {
        }
    }

    public class Transform : Component
    {
        public Vector3 position;
    }

    public class Collider : Component
    {
    }

    public sealed class Coroutine
    {
    }

    public struct Vector3
    {
        public float x;
        public float y;
        public float z;

        public Vector3(float x, float y, float z)
        {
            this.x = x;
            this.y = y;
            this.z = z;
        }

        public static Vector3 zero => default(Vector3);
    }

    public struct Color
    {
        public float r;
        public float g;
        public float b;
        public float a;
    }

    // Unity serializes these natively; its assembly does not mark them [Serializable].
    public class AnimationCurve
    {
    }

    public class Gradient
    {
    }

    public static class Mathf
    {
        public static int Max(int a, int b) => a > b ? a : b;

        public static int Min(int a, int b) => a < b ? a : b;

        public static float Clamp01(float value) => value < 0f ? 0f : value > 1f ? 1f : value;
    }

    public static class Debug
    {
        public static void Log(object message)
        {
        }

        public static void LogWarning(object message)
        {
        }
    }

    public static class Time
    {
        public static float deltaTime => 0.02f;
    }

    [AttributeUsage(AttributeTargets.Field)]
    public sealed class SerializeField : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Field)]
    public sealed class SerializeReference : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Field)]
    public sealed class HideInInspector : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Field)]
    public sealed class HeaderAttribute : Attribute
    {
        public HeaderAttribute(string header)
        {
        }
    }

    [AttributeUsage(AttributeTargets.Class)]
    public sealed class CreateAssetMenuAttribute : Attribute
    {
        public string fileName;
        public string menuName;
    }

    [AttributeUsage(AttributeTargets.Method)]
    public sealed class RuntimeInitializeOnLoadMethodAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
    public sealed class RequireComponent : Attribute
    {
        public RequireComponent(Type requiredComponent)
        {
        }
    }
}

namespace UnityEngine.Events
{
    public class UnityEvent
    {
        public void AddListener(System.Action call)
        {
        }

        public void Invoke()
        {
        }
    }

    public class UnityEvent<T0>
    {
        public void Invoke(T0 arg0)
        {
        }
    }
}
