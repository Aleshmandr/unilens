using System.Text.Json;
using Unilens.Unity;

namespace Unilens.Projects;

/// <summary>
/// Unity's rules for the assembly a script belongs to, used for <c>.cs</c> files that no project file lists yet:
/// the nearest <c>.asmdef</c> (or <c>.asmref</c> pointing to one) in the file's folder or above decides; otherwise
/// the location selects one of the predefined assemblies.
/// </summary>
public sealed class UnityAssemblyRules
{
    /// <summary>The main runtime assembly.</summary>
    public const string AssemblyCSharp = "Assembly-CSharp";

    /// <summary>Runtime scripts under <c>Assets/Plugins/</c> and the standard assets folders.</summary>
    public const string AssemblyCSharpFirstpass = "Assembly-CSharp-firstpass";

    /// <summary>Scripts in <c>Editor</c> folders.</summary>
    public const string AssemblyCSharpEditor = "Assembly-CSharp-Editor";

    /// <summary>Scripts in <c>Editor</c> folders under the firstpass folders.</summary>
    public const string AssemblyCSharpEditorFirstpass = "Assembly-CSharp-Editor-firstpass";

    private static readonly string[] FirstpassFolders = ["Plugins", "Standard Assets", "Pro Standard Assets"];

    private readonly string _assetsPath;
    private readonly Dictionary<string, AssemblyDefinitionFile> _definitionsByFolder = new(PathComparer.Instance);
    private readonly Dictionary<string, string> _assemblyNamesByGuid = new(StringComparer.OrdinalIgnoreCase);

    public UnityAssemblyRules(string rootPath, IEnumerable<AssemblyDefinitionFile> definitions)
    {
        _assetsPath = Path.Combine(rootPath, "Assets");
        foreach (AssemblyDefinitionFile definition in definitions)
        {
            string folder = Path.GetDirectoryName(definition.Path)!;
            if (!_definitionsByFolder.TryGetValue(folder, out AssemblyDefinitionFile? existing) || (existing.IsReference && !definition.IsReference))
            {
                _definitionsByFolder[folder] = definition;
            }

            if (!definition.IsReference && definition.Guid is not null && definition.Name is not null)
            {
                _assemblyNamesByGuid[definition.Guid] = definition.Name;
            }
        }
    }

    /// <summary>
    /// Returns the name of the assembly Unity compiles <paramref name="filePath"/> into, or <c>null</c> when Unity would
    /// not compile it (outside <c>Assets/</c> without an assembly definition, or an unresolved <c>.asmref</c>).
    /// </summary>
    public string? GetAssemblyName(string filePath)
    {
        string path = PathUtilities.Normalize(filePath);
        string? folder = Path.GetDirectoryName(path);
        while (folder is not null)
        {
            if (_definitionsByFolder.TryGetValue(folder, out AssemblyDefinitionFile? definition))
            {
                return ResolveDefinition(definition);
            }

            folder = Path.GetDirectoryName(folder);
        }

        if (!PathUtilities.IsUnder(path, _assetsPath))
        {
            return null;
        }

        string[] segments = Path.GetRelativePath(_assetsPath, path)
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        bool firstpass = segments.Length > 1 && FirstpassFolders.Contains(segments[0], StringComparer.OrdinalIgnoreCase);
        bool editor = segments.Take(segments.Length - 1).Contains("Editor", StringComparer.OrdinalIgnoreCase);
        return (firstpass, editor) switch
        {
            (true, true) => AssemblyCSharpEditorFirstpass,
            (true, false) => AssemblyCSharpFirstpass,
            (false, true) => AssemblyCSharpEditor,
            _ => AssemblyCSharp,
        };
    }

    private string? ResolveDefinition(AssemblyDefinitionFile definition)
    {
        if (!definition.IsReference)
        {
            return definition.Name;
        }

        string? reference = definition.Reference;
        if (string.IsNullOrEmpty(reference))
        {
            return null;
        }

        if (reference.StartsWith("GUID:", StringComparison.OrdinalIgnoreCase))
        {
            return _assemblyNamesByGuid.GetValueOrDefault(reference[5..].Trim());
        }

        return reference;
    }

    /// <summary>Reads an <c>.asmdef</c> or <c>.asmref</c> file and the GUID of its <c>.meta</c>; <c>null</c> when unreadable.</summary>
    public static AssemblyDefinitionFile? ReadDefinition(string path)
    {
        bool isReference = path.EndsWith(".asmref", StringComparison.OrdinalIgnoreCase);
        try
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using JsonDocument document = JsonDocument.Parse(stream, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            string? name = null;
            string? reference = null;
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (document.RootElement.TryGetProperty("name", out JsonElement nameElement) && nameElement.ValueKind == JsonValueKind.String)
                {
                    name = nameElement.GetString();
                }

                if (document.RootElement.TryGetProperty("reference", out JsonElement referenceElement) && referenceElement.ValueKind == JsonValueKind.String)
                {
                    reference = referenceElement.GetString();
                }
            }

            return new AssemblyDefinitionFile(
                PathUtilities.Normalize(path),
                isReference,
                isReference ? null : name,
                isReference ? reference : null,
                UnityMetaFiles.ReadGuid(path + ".meta"));
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
