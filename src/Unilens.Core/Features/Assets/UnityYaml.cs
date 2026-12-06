using System.Globalization;

namespace Unilens.Features.Assets;

/// <summary>A reference to an object: <c>{fileID: 123, guid: abc…, type: 3}</c>; <see cref="Guid"/> is null for a local one.</summary>
internal readonly record struct ObjectReference(long FileId, string? Guid)
{
    public bool IsNull => FileId == 0;
}

/// <summary>One entry of a prefab instance's <c>m_Modifications</c>.</summary>
/// <param name="Target">The modified object in the source prefab.</param>
/// <param name="PropertyPath">The serialized property path, for example <c>speed</c> or <c>items.Array.data[2].count</c>.</param>
/// <param name="Value">The scalar value (empty for object references).</param>
/// <param name="Line">0-based line of the <c>propertyPath</c>.</param>
internal sealed record PrefabModification(ObjectReference Target, string PropertyPath, string Value, int Line);

/// <summary>
/// One object of a Unity YAML file: <c>--- !u!&lt;classId&gt; &amp;&lt;fileId&gt; [stripped]</c> and the lines below it up to
/// the next header. The few top-level properties the asset queries need are parsed; the rest is read from the lines.
/// </summary>
internal sealed class UnityYamlDocument
{
    public const int GameObjectClass = 1;
    public const int TransformClass = 4;
    public const int MonoBehaviourClass = 114;
    public const int RectTransformClass = 224;
    public const int PrefabInstanceClass = 1001;

    public UnityYamlDocument(int classId, long fileId, bool stripped, int startLine)
    {
        ClassId = classId;
        FileId = fileId;
        Stripped = stripped;
        StartLine = startLine;
    }

    public int ClassId { get; }

    public long FileId { get; }

    /// <summary>A placeholder for an object of a prefab instance (<c>stripped</c>): only the link to its source is stored.</summary>
    public bool Stripped { get; }

    /// <summary>The line of the <c>---</c> header (0-based).</summary>
    public int StartLine { get; }

    /// <summary>The line after the last line of the object (0-based, exclusive).</summary>
    public int EndLine { get; set; }

    /// <summary>The type line below the header, for example <c>MonoBehaviour</c>.</summary>
    public string TypeName { get; set; } = string.Empty;

    public string? Name { get; set; }

    public ObjectReference GameObject { get; set; }

    public ObjectReference Father { get; set; }

    public string? ScriptGuid { get; set; }

    public ObjectReference CorrespondingSource { get; set; }

    public ObjectReference PrefabInstance { get; set; }

    public ObjectReference SourcePrefab { get; set; }

    public ObjectReference TransformParent { get; set; }

    public List<PrefabModification> Modifications { get; } = [];

    public bool IsTransform => ClassId is TransformClass or RectTransformClass;
}

/// <summary>A Unity YAML file split into its objects. Lines are kept so that queries can look at any property.</summary>
internal sealed class UnityYamlFile
{
    private readonly string _text;
    private readonly int[] _lineStarts;
    private readonly Dictionary<long, UnityYamlDocument> _byFileId = [];

    private UnityYamlFile(string path, string text, int[] lineStarts, List<UnityYamlDocument> documents)
    {
        Path = path;
        _text = text;
        _lineStarts = lineStarts;
        Documents = documents;
    }

    /// <summary>The path relative to the project root.</summary>
    public string Path { get; }

    public IReadOnlyList<UnityYamlDocument> Documents { get; }

    public int LineCount => _lineStarts.Length;

    public UnityYamlDocument? Find(long fileId) => fileId != 0 && _byFileId.TryGetValue(fileId, out UnityYamlDocument? document) ? document : null;

    /// <summary>A line without its line break.</summary>
    public ReadOnlySpan<char> GetLine(int index)
    {
        int start = _lineStarts[index];
        int end = index + 1 < _lineStarts.Length ? _lineStarts[index + 1] : _text.Length;
        ReadOnlySpan<char> line = _text.AsSpan(start, end - start);
        return line.TrimEnd("\r\n");
    }

    /// <summary>Parses the text of a Unity YAML file.</summary>
    public static UnityYamlFile Parse(string path, string text)
    {
        List<int> lineStarts = [0];
        for (int index = text.IndexOf('\n'); index >= 0; index = text.IndexOf('\n', index + 1))
        {
            if (index + 1 < text.Length)
            {
                lineStarts.Add(index + 1);
            }
        }

        UnityYamlFile file = new(path, text, [.. lineStarts], []);
        List<UnityYamlDocument> documents = (List<UnityYamlDocument>)file.Documents;
        UnityYamlDocument? current = null;
        PrefabModification? pending = null;
        for (int lineIndex = 0; lineIndex < file.LineCount; lineIndex++)
        {
            ReadOnlySpan<char> line = file.GetLine(lineIndex);
            if (line.StartsWith("--- !u!"))
            {
                if (current is not null)
                {
                    current.EndLine = lineIndex;
                }

                current = ParseHeader(line, lineIndex);
                if (current is not null)
                {
                    documents.Add(current);
                }

                pending = null;
                continue;
            }

            if (current is null)
            {
                continue;
            }

            if (lineIndex == current.StartLine + 1 && line.Length > 0 && line[0] != ' ')
            {
                current.TypeName = line.TrimEnd(':').ToString();
                continue;
            }

            int indent = line.Length - line.TrimStart(' ').Length;
            ReadOnlySpan<char> content = line[indent..];
            if (indent == 2)
            {
                ParseTopLevel(current, content);
            }

            if (current.ClassId == UnityYamlDocument.PrefabInstanceClass && indent >= 4)
            {
                pending = ParseModificationLine(current, content, lineIndex, pending);
            }
        }

        if (current is not null)
        {
            current.EndLine = file.LineCount;
        }

        foreach (UnityYamlDocument document in documents)
        {
            file._byFileId.TryAdd(document.FileId, document);
        }

        return file;
    }

    private static UnityYamlDocument? ParseHeader(ReadOnlySpan<char> line, int lineIndex)
    {
        // --- !u!114 &11400000 stripped
        ReadOnlySpan<char> rest = line["--- !u!".Length..];
        int space = rest.IndexOf(' ');
        if (space <= 0 || !int.TryParse(rest[..space], NumberStyles.Integer, CultureInfo.InvariantCulture, out int classId))
        {
            return null;
        }

        rest = rest[(space + 1)..].TrimStart();
        if (rest.Length == 0 || rest[0] != '&')
        {
            return null;
        }

        rest = rest[1..];
        int end = rest.IndexOf(' ');
        ReadOnlySpan<char> id = end < 0 ? rest : rest[..end];
        if (!long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out long fileId))
        {
            return null;
        }

        bool stripped = end >= 0 && rest[end..].Trim().SequenceEqual("stripped");
        return new UnityYamlDocument(classId, fileId, stripped, lineIndex);
    }

    private static void ParseTopLevel(UnityYamlDocument document, ReadOnlySpan<char> content)
    {
        int colon = content.IndexOf(':');
        if (colon <= 0)
        {
            return;
        }

        ReadOnlySpan<char> key = content[..colon];
        ReadOnlySpan<char> value = content[(colon + 1)..].Trim();
        switch (key)
        {
            case "m_Name":
                document.Name = UnityYaml.Unquote(value.ToString());
                break;
            case "m_GameObject":
                document.GameObject = UnityYaml.ParseObjectReference(value);
                break;
            case "m_Father":
                document.Father = UnityYaml.ParseObjectReference(value);
                break;
            case "m_Script":
                document.ScriptGuid = UnityYaml.ParseObjectReference(value).Guid;
                break;
            case "m_CorrespondingSourceObject":
                document.CorrespondingSource = UnityYaml.ParseObjectReference(value);
                break;
            case "m_PrefabInstance":
                document.PrefabInstance = UnityYaml.ParseObjectReference(value);
                break;
            case "m_SourcePrefab":
            case "m_ParentPrefab":
                document.SourcePrefab = UnityYaml.ParseObjectReference(value);
                break;
            default:
                break;
        }
    }

    private static PrefabModification? ParseModificationLine(UnityYamlDocument document, ReadOnlySpan<char> content, int lineIndex, PrefabModification? pending)
    {
        if (content.StartsWith("m_TransformParent:"))
        {
            document.TransformParent = UnityYaml.ParseObjectReference(content["m_TransformParent:".Length..].Trim());
            return null;
        }

        if (content.StartsWith("- target:"))
        {
            return new PrefabModification(UnityYaml.ParseObjectReference(content["- target:".Length..].Trim()), string.Empty, string.Empty, lineIndex);
        }

        if (pending is null)
        {
            return null;
        }

        if (content.StartsWith("propertyPath:"))
        {
            string path = UnityYaml.Unquote(content["propertyPath:".Length..].Trim().ToString());
            PrefabModification modification = pending with { PropertyPath = path, Line = lineIndex };
            document.Modifications.Add(modification);
            return modification;
        }

        if (content.StartsWith("value:") && document.Modifications.Count > 0 && ReferenceEquals(document.Modifications[^1], pending))
        {
            PrefabModification withValue = pending with { Value = UnityYaml.Unquote(content["value:".Length..].Trim().ToString()) };
            document.Modifications[^1] = withValue;
            return withValue;
        }

        return pending;
    }
}

/// <summary>Small parsers for Unity's YAML scalars and flow maps.</summary>
internal static class UnityYaml
{
    /// <summary>
    /// Removes the quotes of a single- or double-quoted scalar: <c>''</c> becomes <c>'</c>, and the escapes of a
    /// double-quoted one are decoded (Unity writes non-ASCII text as <c>\u041A</c>, <c>\xB0</c>).
    /// </summary>
    public static string Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
        {
            return value[1..^1].Replace("''", "'", StringComparison.Ordinal);
        }

        if (value.Length < 2 || value[0] != '"' || value[^1] != '"')
        {
            return value;
        }

        string inner = value[1..^1];
        return inner.Contains('\\', StringComparison.Ordinal) ? DecodeEscapes(inner) : inner;
    }

    // YAML double-quoted escapes; an unknown or cut escape is kept as written.
    private static string DecodeEscapes(string text)
    {
        System.Text.StringBuilder builder = new(text.Length);
        for (int index = 0; index < text.Length; index++)
        {
            char current = text[index];
            if (current != '\\' || index + 1 >= text.Length)
            {
                builder.Append(current);
                continue;
            }

            char escape = text[index + 1];
            int hexDigits = escape switch { 'x' => 2, 'u' => 4, 'U' => 8, _ => 0 };
            if (hexDigits > 0)
            {
                if (index + 2 + hexDigits <= text.Length
                    && int.TryParse(text.AsSpan(index + 2, hexDigits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int code)
                    && (hexDigits < 8 || code is >= 0 and <= 0x10FFFF and not (>= 0xD800 and <= 0xDFFF)))
                {
                    // \u halves of a surrogate pair are UTF-16 units and pair up as they are appended.
                    if (hexDigits < 8)
                    {
                        builder.Append((char)code);
                    }
                    else
                    {
                        builder.Append(char.ConvertFromUtf32(code));
                    }

                    index += 1 + hexDigits;
                }
                else
                {
                    builder.Append(current);
                }

                continue;
            }

            string? decoded = escape switch
            {
                '0' => "\0",
                'a' => "\a",
                'b' => "\b",
                't' or '\t' => "\t",
                'n' => "\n",
                'v' => "\v",
                'f' => "\f",
                'r' => "\r",
                'e' => "\u001B",
                ' ' => " ",
                '"' => "\"",
                '/' => "/",
                '\\' => "\\",
                'N' => "\u0085",
                '_' => "\u00A0",
                'L' => "\u2028",
                'P' => "\u2029",
                _ => null,
            };
            if (decoded is null)
            {
                builder.Append(current);
                continue;
            }

            builder.Append(decoded);
            index++;
        }

        return builder.ToString();
    }

    /// <summary><c>{fileID: 123, guid: abc, type: 3}</c>; a default reference when the text is not one.</summary>
    public static ObjectReference ParseObjectReference(ReadOnlySpan<char> text)
    {
        if (ParseFlowMap(text) is not { } map)
        {
            return default;
        }

        long fileId = map.TryGetValue("fileID", out string? id) && long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) ? parsed : 0;
        string? guid = map.TryGetValue("guid", out string? value) && value.Length == AssetGuid.Length ? value.ToLowerInvariant() : null;
        return new ObjectReference(fileId, guid);
    }

    /// <summary>Parses <c>{key: value, key: 'quoted, value'}</c> on one line; <c>null</c> when the text is not a flow map.</summary>
    public static Dictionary<string, string>? ParseFlowMap(ReadOnlySpan<char> text)
    {
        text = text.Trim();
        if (text.Length < 2 || text[0] != '{')
        {
            return null;
        }

        Dictionary<string, string> map = new(StringComparer.Ordinal);
        int position = 1;
        while (position < text.Length)
        {
            while (position < text.Length && text[position] is ' ' or ',')
            {
                position++;
            }

            if (position >= text.Length || text[position] == '}')
            {
                return map;
            }

            int colon = text[position..].IndexOf(':');
            if (colon < 0)
            {
                return null;
            }

            string key = text.Slice(position, colon).Trim().ToString();
            position += colon + 1;
            while (position < text.Length && text[position] == ' ')
            {
                position++;
            }

            string value;
            if (position < text.Length && text[position] is '\'' or '"')
            {
                char quote = text[position];
                int end = position + 1;
                System.Text.StringBuilder builder = new();
                while (end < text.Length)
                {
                    if (text[end] == quote)
                    {
                        if (quote == '\'' && end + 1 < text.Length && text[end + 1] == '\'')
                        {
                            builder.Append('\'');
                            end += 2;
                            continue;
                        }

                        break;
                    }

                    builder.Append(text[end]);
                    end++;
                }

                value = builder.ToString();
                position = end + 1;
            }
            else
            {
                int end = text[position..].IndexOfAny(',', '}');
                if (end < 0)
                {
                    return null;
                }

                value = text.Slice(position, end).Trim().ToString();
                position += end;
            }

            map[key] = value;
        }

        return null;
    }
}
