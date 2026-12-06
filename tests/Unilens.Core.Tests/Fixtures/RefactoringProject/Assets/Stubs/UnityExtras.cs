// UnityEngine types the shared stub lacks, declared here for refactoring tests.
namespace UnityEngine.Serialization
{
    [System.AttributeUsage(System.AttributeTargets.Field, AllowMultiple = true)]
    public sealed class FormerlySerializedAsAttribute : System.Attribute
    {
        public FormerlySerializedAsAttribute(string oldName)
        {
        }
    }
}

namespace UnityEngine.Scripting.APIUpdating
{
    [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Struct)]
    public sealed class MovedFromAttribute : System.Attribute
    {
        public MovedFromAttribute(bool autoUpdateAPI, string sourceNamespace = null, string sourceAssembly = null, string sourceClassName = null)
        {
        }
    }
}
