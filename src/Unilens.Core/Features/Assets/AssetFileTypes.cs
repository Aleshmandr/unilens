using System.Collections.Frozen;

namespace Unilens.Features.Assets;

/// <summary>How the asset index reads a file.</summary>
internal enum AssetFileKind
{
    /// <summary>Not read: code, binary media, plain text without references.</summary>
    None,

    /// <summary>A <c>.meta</c> file: its own GUID and the references in its import settings.</summary>
    Meta,

    /// <summary>Read when it starts with <c>%YAML</c> (Unity's text serialization); skipped otherwise (binary serialization).</summary>
    Yaml,

    /// <summary>Text that is not YAML but holds GUIDs: JSON assets (<c>.shadergraph</c>, <c>.asmdef</c>…) and UI Toolkit files.</summary>
    Text,
}

/// <summary>Which files under <c>Assets/</c>, <c>Packages/</c> and <c>ProjectSettings/</c> the asset index reads.</summary>
internal static class AssetFileTypes
{
    /// <summary>The folders of a project the index covers, relative to the root.</summary>
    public static readonly string[] IndexedFolders = ["Assets", "Packages", "ProjectSettings"];

    private static readonly FrozenSet<string> TextExtensions = FrozenSet.Create(StringComparer.OrdinalIgnoreCase,
        ".shadergraph", ".shadersubgraph", ".asmdef", ".asmref", ".inputactions", ".uxml", ".uss", ".tss");

    // Never Unity-serialized: reading even their header would cost a file open each, and there are thousands.
    private static readonly FrozenSet<string> SkippedExtensions = FrozenSet.Create(StringComparer.OrdinalIgnoreCase,
        ".cs", ".js", ".boo", ".dll", ".so", ".a", ".aar", ".jar", ".bundle", ".framework", ".pdb", ".mdb", ".exe",
        ".png", ".jpg", ".jpeg", ".tga", ".psd", ".psb", ".tif", ".tiff", ".exr", ".hdr", ".gif", ".bmp", ".iff", ".pict", ".ktx", ".dds", ".svg", ".webp",
        ".fbx", ".obj", ".blend", ".dae", ".3ds", ".max", ".ma", ".mb", ".abc", ".vox", ".gltf", ".glb", ".usd", ".usdz",
        ".wav", ".mp3", ".ogg", ".aif", ".aiff", ".m4a", ".flac", ".mod", ".it", ".s3m", ".xm",
        ".mp4", ".mov", ".webm", ".avi", ".m4v", ".mpg", ".mpeg", ".ogv",
        ".ttf", ".otf", ".ttc", ".fnt",
        ".shader", ".cginc", ".hlsl", ".glsl", ".compute", ".raytrace", ".hlslinc",
        ".txt", ".md", ".pdf", ".json", ".xml", ".html", ".htm", ".csv", ".yaml", ".yml", ".bytes", ".bin", ".data", ".haptic",
        ".zip", ".gz", ".7z", ".rar", ".unitypackage",
        ".h", ".c", ".cpp", ".m", ".mm", ".swift", ".java", ".kt", ".gradle", ".pro", ".properties", ".plist", ".storyboard",
        ".xib", ".modulemap", ".py", ".sh", ".bat", ".ps1", ".rsp", ".csproj", ".sln", ".editorconfig", ".ds_store");

    /// <summary>How to read the file at <paramref name="path"/> (any separators).</summary>
    public static AssetFileKind GetKind(string path)
    {
        string extension = Path.GetExtension(path);
        if (extension.Equals(".meta", StringComparison.OrdinalIgnoreCase))
        {
            return AssetFileKind.Meta;
        }

        if (TextExtensions.Contains(extension))
        {
            return AssetFileKind.Text;
        }

        return SkippedExtensions.Contains(extension) ? AssetFileKind.None : AssetFileKind.Yaml;
    }

    /// <summary>Whether Unity ignores a file or folder by its name: hidden (<c>.name</c>) or ending with <c>~</c>.</summary>
    public static bool IsIgnoredName(ReadOnlySpan<char> name) => name.Length == 0 || name[0] == '.' || name[^1] == '~';

    /// <summary>
    /// Whether a path relative to the project root (forward slashes) lies in an indexed folder and no part of it is
    /// ignored by Unity.
    /// </summary>
    public static bool IsIndexedPath(string relativePath)
    {
        int slash = relativePath.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0)
        {
            return false;
        }

        ReadOnlySpan<char> top = relativePath.AsSpan(0, slash);
        bool indexedFolder = false;
        foreach (string folder in IndexedFolders)
        {
            if (top.Equals(folder, StringComparison.OrdinalIgnoreCase))
            {
                indexedFolder = true;
                break;
            }
        }

        if (!indexedFolder)
        {
            return false;
        }

        foreach (Range segment in relativePath.AsSpan(slash + 1).Split('/'))
        {
            if (IsIgnoredName(relativePath.AsSpan(slash + 1)[segment]))
            {
                return false;
            }
        }

        return true;
    }
}
