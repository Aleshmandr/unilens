namespace Unilens.Unity;

/// <summary>Reads Unity <c>.meta</c> files.</summary>
public static class UnityMetaFiles
{
    /// <summary>The <c>.meta</c> file of an asset: the asset path with <c>.meta</c> appended.</summary>
    public static string GetMetaPath(string assetPath) => assetPath + ".meta";

    /// <summary>
    /// Returns the 32-character lowercase GUID from the <c>guid:</c> line of a <c>.meta</c> file, or <c>null</c> when the
    /// file does not exist or has no GUID.
    /// </summary>
    public static string? ReadGuid(string metaPath)
    {
        try
        {
            if (!File.Exists(metaPath))
            {
                return null;
            }

            using FileStream stream = new(metaPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using StreamReader reader = new(stream);
            for (int index = 0; index < 20 && reader.ReadLine() is { } line; index++)
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("guid:", StringComparison.Ordinal))
                {
                    string guid = trimmed[5..].Trim();
                    return IsGuid(guid) ? guid.ToLowerInvariant() : null;
                }
            }

            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The GUID of a script: the GUID in <c>&lt;file&gt;.cs.meta</c>, or <c>null</c>.</summary>
    public static string? GetScriptGuid(string scriptPath) => ReadGuid(GetMetaPath(scriptPath));

    /// <summary>Whether <paramref name="value"/> is 32 hexadecimal characters.</summary>
    public static bool IsGuid(string value) => value.Length == 32 && value.All(char.IsAsciiHexDigit);
}
