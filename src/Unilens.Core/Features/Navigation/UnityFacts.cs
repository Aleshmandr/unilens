using Microsoft.CodeAnalysis;
using Unilens.Unity;

namespace Unilens.Features.Navigation;

/// <summary>Short Unity notes about types and members for navigation output.</summary>
public static class UnityFacts
{
    /// <summary>
    /// What a type is to Unity: <c>MonoBehaviour</c>, <c>ScriptableObject</c>, <c>Editor</c>, <c>EditorWindow</c>,
    /// <c>StateMachineBehaviour</c>, <c>AssetPostprocessor</c>, <c>serializable</c> for a <c>[Serializable]</c> class or
    /// struct, or <c>null</c>.
    /// </summary>
    public static string? GetTypeRole(INamedTypeSymbol type)
    {
        if (UnitySymbols.IsMonoBehaviour(type))
        {
            return "MonoBehaviour";
        }

        if (UnitySymbols.DerivesFrom(type, UnitySymbols.EditorWindow))
        {
            return "EditorWindow";
        }

        if (UnitySymbols.DerivesFrom(type, UnitySymbols.Editor))
        {
            return "Editor";
        }

        if (UnitySymbols.DerivesFrom(type, UnitySymbols.StateMachineBehaviour))
        {
            return "StateMachineBehaviour";
        }

        if (UnitySymbols.IsScriptableObject(type))
        {
            return "ScriptableObject";
        }

        if (UnitySymbols.DerivesFrom(type, UnitySymbols.AssetPostprocessor))
        {
            return "AssetPostprocessor";
        }

        if (UnitySymbols.IsUnityObject(type))
        {
            return "UnityEngine.Object";
        }

        return type.TypeKind is TypeKind.Class or TypeKind.Struct && UnitySymbols.IsSerializableType(type) ? "serializable" : null;
    }

    /// <summary>
    /// A note for a member in an outline or a list: <c>serialized</c>, <c>serialized as &lt;Name&gt;k__BackingField</c>,
    /// <c>Unity message</c>, or <c>null</c>.
    /// </summary>
    public static string? GetMemberNote(ISymbol member)
    {
        switch (member)
        {
            case IMethodSymbol method when UnitySymbols.IsUnityMessage(method):
                return "Unity message";
            case IFieldSymbol or IPropertySymbol when UnitySymbols.GetSerializedName(member) is { } serializedName:
                string note = serializedName == member.Name ? "serialized" : $"serialized as {serializedName}";
                IFieldSymbol? field = member as IFieldSymbol ?? (member is IPropertySymbol property ? UnitySymbols.GetSerializedBackingField(property) : null);
                return field is not null && UnitySymbols.HasAttribute(field, "UnityEngine.SerializeReference") ? note + ", SerializeReference" : note;
            default:
                return null;
        }
    }

    /// <summary>
    /// The fields Unity serializes for a type, its own first, then those of its base types up to the first Unity or
    /// framework base type.
    /// </summary>
    public static IEnumerable<IFieldSymbol> GetSerializedFields(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current is not null && !IsEngineOrFrameworkType(current); current = current.BaseType)
        {
            foreach (IFieldSymbol field in current.GetMembers().OfType<IFieldSymbol>())
            {
                if (UnitySymbols.IsSerializedField(field))
                {
                    yield return field;
                }
            }
        }
    }

    private static bool IsEngineOrFrameworkType(INamedTypeSymbol type)
    {
        if (type.SpecialType != SpecialType.None)
        {
            return true;
        }

        string? ns = type.ContainingNamespace?.ToDisplayString();
        return ns is not null && (ns.StartsWith("UnityEngine", StringComparison.Ordinal) || ns.StartsWith("UnityEditor", StringComparison.Ordinal)
            || ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal));
    }
}
