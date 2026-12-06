using System.Collections.Frozen;
using Microsoft.CodeAnalysis;

namespace Unilens.Unity;

/// <summary>Unity knowledge about symbols: Unity object types, serialized fields and message methods.</summary>
public static class UnitySymbols
{
    /// <summary><c>UnityEngine.Object</c>.</summary>
    public const string UnityObject = "UnityEngine.Object";

    /// <summary><c>UnityEngine.Component</c>.</summary>
    public const string Component = "UnityEngine.Component";

    /// <summary><c>UnityEngine.MonoBehaviour</c>.</summary>
    public const string MonoBehaviour = "UnityEngine.MonoBehaviour";

    /// <summary><c>UnityEngine.ScriptableObject</c>.</summary>
    public const string ScriptableObject = "UnityEngine.ScriptableObject";

    /// <summary><c>UnityEditor.Editor</c>.</summary>
    public const string Editor = "UnityEditor.Editor";

    /// <summary><c>UnityEditor.EditorWindow</c>.</summary>
    public const string EditorWindow = "UnityEditor.EditorWindow";

    /// <summary><c>UnityEditor.ScriptableWizard</c>.</summary>
    public const string ScriptableWizard = "UnityEditor.ScriptableWizard";

    /// <summary><c>UnityEditor.AssetPostprocessor</c>.</summary>
    public const string AssetPostprocessor = "UnityEditor.AssetPostprocessor";

    /// <summary><c>UnityEditor.AssetModificationProcessor</c>.</summary>
    public const string AssetModificationProcessor = "UnityEditor.AssetModificationProcessor";

    /// <summary><c>UnityEngine.StateMachineBehaviour</c>.</summary>
    public const string StateMachineBehaviour = "UnityEngine.StateMachineBehaviour";

    private const string SerializeFieldAttribute = "UnityEngine.SerializeField";
    private const string SerializeReferenceAttribute = "UnityEngine.SerializeReference";
    private const string NonSerializedAttribute = "System.NonSerializedAttribute";
    private const string SerializableAttribute = "System.SerializableAttribute";

    // The built-in types Unity serializes in a field; decimal is not one of them.
    private static readonly FrozenSet<SpecialType> SerializablePrimitives = FrozenSet.Create(
    [
        SpecialType.System_Boolean, SpecialType.System_Char, SpecialType.System_SByte, SpecialType.System_Byte, SpecialType.System_Int16,
        SpecialType.System_UInt16, SpecialType.System_Int32, SpecialType.System_UInt32, SpecialType.System_Int64, SpecialType.System_UInt64,
        SpecialType.System_Single, SpecialType.System_Double, SpecialType.System_String,
    ]);

    // Unity classes that Unity serializes natively although their assemblies do not mark them [Serializable].
    private static readonly FrozenSet<string> NativeSerializableClasses = FrozenSet.Create(StringComparer.Ordinal,
        ["UnityEngine.AnimationCurve", "UnityEngine.Gradient", "UnityEngine.RectOffset", "UnityEngine.GUIStyle"]);

    /// <summary>Messages Unity sends to every <c>MonoBehaviour</c> by name.</summary>
    public static readonly FrozenSet<string> MonoBehaviourMessages = FrozenSet.Create(StringComparer.Ordinal,
    [
        "Awake", "Start", "Update", "FixedUpdate", "LateUpdate", "OnEnable", "OnDisable", "OnDestroy", "OnValidate", "Reset",
        "OnGUI", "OnApplicationFocus", "OnApplicationPause", "OnApplicationQuit",
        "OnBecameVisible", "OnBecameInvisible",
        "OnCollisionEnter", "OnCollisionStay", "OnCollisionExit", "OnCollisionEnter2D", "OnCollisionStay2D", "OnCollisionExit2D",
        "OnTriggerEnter", "OnTriggerStay", "OnTriggerExit", "OnTriggerEnter2D", "OnTriggerStay2D", "OnTriggerExit2D",
        "OnControllerColliderHit", "OnJointBreak", "OnJointBreak2D",
        "OnMouseDown", "OnMouseDrag", "OnMouseEnter", "OnMouseExit", "OnMouseOver", "OnMouseUp", "OnMouseUpAsButton",
        "OnParticleCollision", "OnParticleTrigger", "OnParticleSystemStopped", "OnParticleUpdateJobScheduled",
        "OnPreCull", "OnPreRender", "OnPostRender", "OnRenderImage", "OnRenderObject", "OnWillRenderObject",
        "OnDrawGizmos", "OnDrawGizmosSelected",
        "OnAnimatorIK", "OnAnimatorMove", "OnAudioFilterRead",
        "OnBeforeTransformParentChanged", "OnTransformParentChanged", "OnTransformChildrenChanged",
        "OnCanvasGroupChanged", "OnCanvasHierarchyChanged", "OnRectTransformDimensionsChange", "OnRectTransformRemoved",
        "OnDidApplyAnimationProperties", "OnLevelWasLoaded",
        "OnServerInitialized", "OnConnectedToServer", "OnDisconnectedFromServer", "OnFailedToConnect",
        "OnFailedToConnectToMasterServer", "OnMasterServerEvent", "OnNetworkInstantiate", "OnPlayerConnected",
        "OnPlayerDisconnected", "OnSerializeNetworkView",
    ]);

    /// <summary>Messages Unity sends to every <c>ScriptableObject</c> by name.</summary>
    public static readonly FrozenSet<string> ScriptableObjectMessages = FrozenSet.Create(StringComparer.Ordinal,
        ["Awake", "OnEnable", "OnDisable", "OnDestroy", "OnValidate", "Reset"]);

    /// <summary>Messages Unity sends to a custom <c>Editor</c> by name, besides the <c>ScriptableObject</c> ones.</summary>
    public static readonly FrozenSet<string> EditorMessages = FrozenSet.Create(StringComparer.Ordinal,
        ["OnSceneGUI", "HasFrameBounds", "OnGetFrameBounds", "OnPreSceneGUI"]);

    /// <summary>Messages Unity sends to an <c>EditorWindow</c> by name, besides the <c>ScriptableObject</c> ones.</summary>
    public static readonly FrozenSet<string> EditorWindowMessages = FrozenSet.Create(StringComparer.Ordinal,
    [
        "OnGUI", "Update", "CreateGUI", "OnFocus", "OnLostFocus", "OnHierarchyChange", "OnProjectChange", "OnInspectorUpdate",
        "OnSelectionChange", "OnBecameVisible", "OnBecameInvisible", "ModifierKeysChanged", "ShowButton",
        "OnAddedAsTab", "OnBeforeRemovedAsTab", "OnTabDetached", "OnMainWindowMove", "OnDidOpenScene",
    ]);

    /// <summary>Messages Unity sends to a <c>ScriptableWizard</c> by name, besides the <c>EditorWindow</c> ones.</summary>
    public static readonly FrozenSet<string> ScriptableWizardMessages = FrozenSet.Create(StringComparer.Ordinal,
        ["OnWizardCreate", "OnWizardUpdate", "OnWizardOtherButton"]);

    /// <summary>Static callbacks Unity calls on an <c>AssetModificationProcessor</c> by name.</summary>
    public static readonly FrozenSet<string> AssetModificationProcessorMessages = FrozenSet.Create(StringComparer.Ordinal,
    [
        "OnWillCreateAsset", "OnWillDeleteAsset", "OnWillMoveAsset", "OnWillSaveAssets", "IsOpenForEdit", "MakeEditable",
        "OnStatusUpdated", "CanOpenForEdit", "FileModeChanged",
    ]);

    /// <summary>Messages Unity sends to an <c>AssetPostprocessor</c> by name.</summary>
    public static readonly FrozenSet<string> AssetPostprocessorMessages = FrozenSet.Create(StringComparer.Ordinal,
    [
        "OnPreprocessAsset", "OnPreprocessTexture", "OnPostprocessTexture", "OnPreprocessModel", "OnPostprocessModel",
        "OnPreprocessAudio", "OnPostprocessAudio", "OnPostprocessAllAssets", "OnPostprocessPrefab", "OnPostprocessMaterial",
        "OnPostprocessGameObjectWithUserProperties", "OnPreprocessAnimation", "OnPostprocessAnimation",
        "OnAssignMaterialModel", "OnPostprocessSprites", "OnPreprocessSpeedTree", "OnPostprocessSpeedTree",
        "OnPostprocessMeshHierarchy", "OnPreprocessCameraDescription", "OnPreprocessLightDescription",
        "OnPreprocessMaterialDescription", "OnPostprocessCubemap", "OnPostprocessTexture2DArray",
        "OnPostprocessTexture3D", "OnPostprocessAssetbundleNameChanged", "OnPostprocessGameObjectWithAnimatedUserProperties",
    ]);

    /// <summary>Attributes through which Unity calls a method that no code calls (full names, the suffix optional).</summary>
    public static readonly FrozenSet<string> EntryPointMethodAttributes = FrozenSet.Create(StringComparer.Ordinal,
    [
        "UnityEngine.RuntimeInitializeOnLoadMethodAttribute", "UnityEngine.ContextMenu", "UnityEditor.InitializeOnLoadMethodAttribute",
        "UnityEditor.InitializeOnEnterPlayModeAttribute", "UnityEditor.MenuItem", "UnityEditor.Callbacks.DidReloadScripts",
        "UnityEditor.Callbacks.PostProcessBuildAttribute", "UnityEditor.Callbacks.PostProcessSceneAttribute",
        "UnityEditor.Callbacks.OnOpenAssetAttribute", "UnityEditor.SettingsProviderAttribute", "UnityEditor.SettingsProviderGroupAttribute",
        "UnityEditor.ShortcutManagement.ShortcutAttribute", "UnityEditor.ShortcutManagement.ClutchShortcutAttribute",
    ]);

    /// <summary>Attributes through which Unity creates or runs a type that no code names.</summary>
    public static readonly FrozenSet<string> EntryPointTypeAttributes = FrozenSet.Create(StringComparer.Ordinal,
    [
        "UnityEditor.InitializeOnLoadAttribute", "UnityEditor.CustomEditor", "UnityEditor.CustomPropertyDrawer",
        "UnityEditor.CustomPreviewAttribute", "UnityEditor.AssetImporters.ScriptedImporterAttribute", "UnityEngine.CreateAssetMenuAttribute",
    ]);

    /// <summary>Base classes and interfaces whose implementations Unity finds and runs by reflection.</summary>
    public static readonly FrozenSet<string> EntryPointBaseTypes = FrozenSet.Create(StringComparer.Ordinal,
    [
        AssetPostprocessor, AssetModificationProcessor, "UnityEditor.Build.IPreprocessBuildWithReport",
        "UnityEditor.Build.IPostprocessBuildWithReport", "UnityEditor.Build.IProcessSceneWithReport", "UnityEditor.Build.IActiveBuildTargetChanged",
        "UnityEditor.Build.IPreprocessShaders", "UnityEditor.Build.IPreprocessComputeShaders", "UnityEditor.Build.IFilterBuildAssemblies",
        "UnityEditor.Build.IPostBuildPlayerScriptDLLs",
    ]);

    /// <summary>
    /// How Unity uses a method or type that no code references: <c>[MenuItem]</c> for a method or type with such an
    /// attribute, or the base class or interface Unity finds it by (<c>AssetPostprocessor</c>). <c>null</c> when none.
    /// </summary>
    public static string? GetEntryPoint(ISymbol symbol)
    {
        if (symbol is IMethodSymbol or INamedTypeSymbol)
        {
            FrozenSet<string> attributes = symbol is IMethodSymbol ? EntryPointMethodAttributes : EntryPointTypeAttributes;
            foreach (AttributeData attribute in symbol.GetAttributes())
            {
                if (attribute.AttributeClass is not { } attributeClass)
                {
                    continue;
                }

                string name = WithoutAttributeSuffix(GetFullName(attributeClass));
                if (attributes.Contains(name) || attributes.Contains(name + "Attribute"))
                {
                    return $"[{WithoutAttributeSuffix(attributeClass.Name)}]";
                }
            }
        }

        if (symbol is INamedTypeSymbol type)
        {
            for (ITypeSymbol? current = type.BaseType; current is not null; current = current.BaseType)
            {
                if (EntryPointBaseTypes.Contains(GetFullName(current)))
                {
                    return current.Name;
                }
            }

            if (type.AllInterfaces.FirstOrDefault(i => EntryPointBaseTypes.Contains(GetFullName(i))) is { } callback)
            {
                return callback.Name;
            }
        }

        return null;
    }

    /// <summary>Whether <paramref name="type"/> is or derives from the class with the given full name.</summary>
    public static bool DerivesFrom(ITypeSymbol? type, string fullName)
    {
        for (ITypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            if (GetFullName(current) == fullName)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether the type derives from <c>UnityEngine.Object</c>.</summary>
    public static bool IsUnityObject(ITypeSymbol? type) => DerivesFrom(type, UnityObject);

    /// <summary>Whether the type derives from <c>UnityEngine.Component</c>.</summary>
    public static bool IsComponent(ITypeSymbol? type) => DerivesFrom(type, Component);

    /// <summary>Whether the type derives from <c>UnityEngine.MonoBehaviour</c>.</summary>
    public static bool IsMonoBehaviour(ITypeSymbol? type) => DerivesFrom(type, MonoBehaviour);

    /// <summary>Whether the type derives from <c>UnityEngine.ScriptableObject</c> (editors and editor windows included).</summary>
    public static bool IsScriptableObject(ITypeSymbol? type) => DerivesFrom(type, ScriptableObject);

    /// <summary>
    /// Whether the type is editor code: it derives from a <c>UnityEditor</c> class (<c>Editor</c>, <c>EditorWindow</c>,
    /// <c>AssetPostprocessor</c>, <c>PropertyDrawer</c>…).
    /// </summary>
    public static bool IsEditorType(ITypeSymbol? type)
    {
        for (ITypeSymbol? current = type?.BaseType; current is not null; current = current.BaseType)
        {
            string? ns = current.ContainingNamespace?.ToDisplayString();
            if (ns is not null && (ns == "UnityEditor" || ns.StartsWith("UnityEditor.", StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether Unity serializes instances of the type when a serialized field holds them by value: a
    /// <c>UnityEngine.Object</c> (by reference) or a class or struct marked <c>[System.Serializable]</c>.
    /// </summary>
    public static bool IsSerializableType(ITypeSymbol? type)
    {
        if (type is null)
        {
            return false;
        }

        return IsUnityObject(type) || IsMarkedSerializable(type);
    }

    /// <summary>
    /// Whether Unity serializes the field: not static, const or readonly; public, <c>[SerializeField]</c> or
    /// <c>[SerializeReference]</c>; not <c>[NonSerialized]</c>; declared in a serializable type; and of a type Unity can
    /// serialize. Auto-property backing fields count when marked <c>[field: SerializeField]</c>.
    /// </summary>
    public static bool IsSerializedField(IFieldSymbol field)
    {
        if (field.IsStatic || field.IsConst || field.IsReadOnly || HasAttribute(field, NonSerializedAttribute))
        {
            return false;
        }

        bool serializeReference = HasAttribute(field, SerializeReferenceAttribute);
        bool explicitlySerialized = serializeReference || HasAttribute(field, SerializeFieldAttribute);
        bool isBackingField = field.AssociatedSymbol is IPropertySymbol;
        if (!explicitlySerialized && (isBackingField || field.DeclaredAccessibility != Accessibility.Public))
        {
            return false;
        }

        if (!IsSerializableType(field.ContainingType))
        {
            return false;
        }

        return serializeReference ? IsSerializeReferenceFieldType(field.Type) : IsSerializableFieldType(field.Type);
    }

    /// <summary>The serialized field behind a property marked <c>[field: SerializeField]</c>, or <c>null</c>.</summary>
    public static IFieldSymbol? GetSerializedBackingField(IPropertySymbol property)
    {
        IFieldSymbol? field = property.ContainingType.GetMembers()
            .OfType<IFieldSymbol>()
            .FirstOrDefault(f => SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, property));
        return field is not null && IsSerializedField(field) ? field : null;
    }

    /// <summary>
    /// The key Unity writes for a serialized field or property: the field name, or <c>&lt;Name&gt;k__BackingField</c>
    /// for an auto-property marked <c>[field: SerializeField]</c>. <c>null</c> when the symbol is not serialized.
    /// </summary>
    public static string? GetSerializedName(ISymbol symbol)
    {
        return symbol switch
        {
            IFieldSymbol field when IsSerializedField(field) => field.AssociatedSymbol is IPropertySymbol property
                ? BackingFieldName(property.Name)
                : field.Name,
            IPropertySymbol property when GetSerializedBackingField(property) is not null => BackingFieldName(property.Name),
            _ => null,
        };
    }

    /// <summary><c>&lt;Name&gt;k__BackingField</c>, the compiler's name for an auto-property's field.</summary>
    public static string BackingFieldName(string propertyName) => $"<{propertyName}>k__BackingField";

    /// <summary>
    /// Whether Unity calls the method by name as a message: <c>Update</c> on a <c>MonoBehaviour</c>,
    /// <c>OnValidate</c> on a <c>ScriptableObject</c>, <c>OnSceneGUI</c> on an <c>Editor</c>, and so on.
    /// </summary>
    public static bool IsUnityMessage(IMethodSymbol method) =>
        method.MethodKind == MethodKind.Ordinary && method.ContainingType is { } type && IsMessage(type, method.Name, method.IsStatic);

    /// <summary>Whether Unity would call a method named <paramref name="name"/> on <paramref name="type"/> as a message.</summary>
    public static bool IsMessage(INamedTypeSymbol type, string name, bool isStatic)
    {
        // Unity finds the callbacks of these two by reflection, static or not.
        if (DerivesFrom(type, AssetPostprocessor))
        {
            return AssetPostprocessorMessages.Contains(name);
        }

        if (DerivesFrom(type, AssetModificationProcessor))
        {
            return AssetModificationProcessorMessages.Contains(name);
        }

        if (isStatic)
        {
            return false;
        }

        if (IsMonoBehaviour(type))
        {
            return MonoBehaviourMessages.Contains(name);
        }

        if (DerivesFrom(type, EditorWindow))
        {
            return EditorWindowMessages.Contains(name) || ScriptableObjectMessages.Contains(name)
                || DerivesFrom(type, ScriptableWizard) && ScriptableWizardMessages.Contains(name);
        }

        if (DerivesFrom(type, Editor))
        {
            return EditorMessages.Contains(name) || ScriptableObjectMessages.Contains(name);
        }

        return IsScriptableObject(type) && ScriptableObjectMessages.Contains(name);
    }

    /// <summary>
    /// The public setter of a public property of a Unity object, which a UnityEvent can call by name (<c>set_X</c>), or
    /// <c>null</c>.
    /// </summary>
    public static IMethodSymbol? GetUnityEventSetter(IPropertySymbol property) =>
        property is { IsIndexer: false, IsStatic: false, DeclaredAccessibility: Accessibility.Public, SetMethod: { DeclaredAccessibility: Accessibility.Public, IsInitOnly: false } setter }
            && IsUnityObject(property.ContainingType)
            ? setter
            : null;

    /// <summary>
    /// Whether an AnimationEvent can call the method: Unity calls an event's function by name on every <c>MonoBehaviour</c>
    /// of the animated GameObject, whatever the method's access, with at most one parameter.
    /// </summary>
    public static bool CanReceiveAnimationEvent(IMethodSymbol method) =>
        method is { MethodKind: MethodKind.Ordinary, IsStatic: false, IsGenericMethod: false, Parameters.Length: <= 1 } && IsMonoBehaviour(method.ContainingType);

    /// <summary>Whether the symbol has an attribute of the given full name (with or without the <c>Attribute</c> suffix).</summary>
    public static bool HasAttribute(ISymbol symbol, string fullName)
    {
        string withSuffix = fullName.EndsWith("Attribute", StringComparison.Ordinal) ? fullName : fullName + "Attribute";
        foreach (AttributeData attribute in symbol.GetAttributes())
        {
            string? name = attribute.AttributeClass is { } attributeClass ? GetFullName(attributeClass) : null;
            if (name == fullName || name == withSuffix)
            {
                return true;
            }
        }

        return false;
    }

    // [Serializable] is a pseudo-attribute: an assembly stores it as a type flag, not as an attribute.
    private static bool IsMarkedSerializable(ITypeSymbol type) =>
        type.OriginalDefinition is INamedTypeSymbol { IsSerializable: true } || HasAttribute(type.OriginalDefinition, SerializableAttribute);

    private static bool IsSerializableFieldType(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol array)
        {
            return array.Rank == 1 && array.ElementType is not IArrayTypeSymbol && IsSerializableElementType(array.ElementType);
        }

        if (type is INamedTypeSymbol { IsGenericType: true } named && GetFullName(named.OriginalDefinition) == "System.Collections.Generic.List<T>")
        {
            ITypeSymbol element = named.TypeArguments[0];
            return element is not IArrayTypeSymbol && !IsList(element) && IsSerializableElementType(element);
        }

        return IsSerializableElementType(type);
    }

    private static bool IsSerializableElementType(ITypeSymbol type)
    {
        if (type.TypeKind is TypeKind.Delegate or TypeKind.Pointer or TypeKind.FunctionPointer or TypeKind.Dynamic or TypeKind.TypeParameter)
        {
            return type.TypeKind == TypeKind.TypeParameter;
        }

        if (SerializablePrimitives.Contains(type.SpecialType) || type.TypeKind == TypeKind.Enum)
        {
            return true;
        }

        if (IsUnityObject(type) || NativeSerializableClasses.Contains(GetFullName(type.OriginalDefinition)))
        {
            return true;
        }

        if (type.TypeKind == TypeKind.Interface || type.IsAbstract)
        {
            return false;
        }

        // Unity's built-in value types (Vector3, Color, Rect…) and serializable classes and structs.
        string? ns = type.ContainingNamespace?.ToDisplayString();
        return (type.IsValueType && ns is not null && ns.StartsWith("UnityEngine", StringComparison.Ordinal))
            || IsMarkedSerializable(type);
    }

    private static bool IsSerializeReferenceFieldType(ITypeSymbol type)
    {
        ITypeSymbol element = type switch
        {
            IArrayTypeSymbol array => array.ElementType,
            INamedTypeSymbol named when IsList(named) => named.TypeArguments[0],
            _ => type,
        };
        return !element.IsValueType && !IsUnityObject(element) && element.SpecialType != SpecialType.System_String;
    }

    private static bool IsList(ITypeSymbol type) =>
        type is INamedTypeSymbol { IsGenericType: true } named && GetFullName(named.OriginalDefinition) == "System.Collections.Generic.List<T>";

    private static string WithoutAttributeSuffix(string name) =>
        name.EndsWith("Attribute", StringComparison.Ordinal) && name.Length > "Attribute".Length ? name[..^"Attribute".Length] : name;

    private static string GetFullName(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
}
