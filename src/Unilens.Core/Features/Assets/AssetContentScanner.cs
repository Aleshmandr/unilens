using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Unilens.Features.Assets;

/// <summary>The number of references to one GUID in a file.</summary>
internal readonly record struct GuidCount(AssetGuid Guid, int Count);

/// <summary>The number of occurrences of a name (a method name or a managed reference type key) in a file.</summary>
internal readonly record struct NameCount(string Name, int Count);

/// <summary>What the scanner found in one file.</summary>
/// <param name="OwnGuid">For a <c>.meta</c> file, the GUID it gives its asset.</param>
/// <param name="References">GUIDs the file refers to, with counts, sorted.</param>
/// <param name="MethodNames">Values of <c>m_MethodName</c> (persistent UnityEvent calls), with counts.</param>
/// <param name="ManagedTypes">
/// <c>[SerializeReference]</c> type records as keys from <see cref="AssetContentScanner.ManagedTypeKey"/>, with counts.
/// </param>
/// <param name="AnimationEvents">
/// Values of <c>functionName</c> (AnimationEvents of a clip, or of the clips in a model's import settings), with counts.
/// </param>
internal sealed record ScannedContent(AssetGuid? OwnGuid, GuidCount[] References, NameCount[] MethodNames, NameCount[] ManagedTypes, NameCount[] AnimationEvents);

/// <summary>
/// Finds GUID references, persistent call method names, AnimationEvent function names and <c>[SerializeReference]</c> type
/// records in a text-serialized asset without parsing it: a few vectorized searches over the bytes, read in chunks so
/// that huge scenes cost no more memory than small ones. One instance per thread.
/// </summary>
internal sealed class AssetContentScanner
{
    private const int BufferSize = 1 << 20;

    // The longest match parsed after a needle starts; a chunk keeps this much of its end for the next one.
    private const int Overlap = 4096;

    // Bytes kept before the carried part so that a needle can look at the byte before it.
    private const int Lookback = 8;

    private const int MaxSeparatorLength = 8;
    private const int MaxNameLength = 512;

    private static readonly byte[] Yaml = "%YAML"u8.ToArray();

    private readonly byte[] _buffer = new byte[BufferSize];
    private readonly Dictionary<AssetGuid, int> _references = [];
    private readonly Dictionary<string, int> _methodNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _managedTypes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _animationEvents = new(StringComparer.Ordinal);
    private AssetGuid? _ownGuid;

    /// <summary>The key of a <c>[SerializeReference]</c> type record: <c>asm|ns|class</c>.</summary>
    public static string ManagedTypeKey(string className, string? ns, string assembly) => $"{assembly}|{ns ?? string.Empty}|{className}";

    /// <summary>
    /// Scans a file. Returns <c>null</c> when the file cannot be read or is not text-serialized (a <see cref="AssetFileKind.Yaml"/>
    /// file without the <c>%YAML</c> header).
    /// </summary>
    public ScannedContent? Scan(string path, AssetFileKind kind, CancellationToken cancellationToken)
    {
        try
        {
            using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Scan(handle, kind, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Scans text already in memory (tests and small inputs).</summary>
    public ScannedContent? Scan(ReadOnlySpan<byte> content, AssetFileKind kind)
    {
        Reset();
        if (kind == AssetFileKind.Yaml && !HasYamlHeader(content))
        {
            return null;
        }

        ScanChunk(content, 0, content.Length, kind == AssetFileKind.Meta);
        return CreateResult();
    }

    private ScannedContent? Scan(SafeFileHandle handle, AssetFileKind kind, CancellationToken cancellationToken)
    {
        Reset();
        long fileLength = RandomAccess.GetLength(handle);
        long offset = 0;
        int carried = 0;
        int start = 0;
        bool first = true;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = 0;
            while (carried + read < _buffer.Length && offset < fileLength)
            {
                int count = RandomAccess.Read(handle, _buffer.AsSpan(carried + read), offset);
                if (count == 0)
                {
                    fileLength = offset;
                    break;
                }

                read += count;
                offset += count;
            }

            int length = carried + read;
            bool last = offset >= fileLength;
            if (first)
            {
                if (kind == AssetFileKind.Yaml && !HasYamlHeader(_buffer.AsSpan(0, length)))
                {
                    return null;
                }

                first = false;
            }

            int limit = last ? length : length - Overlap;
            ScanChunk(_buffer.AsSpan(0, length), start, limit, kind == AssetFileKind.Meta);
            if (last)
            {
                break;
            }

            int keepFrom = limit - Lookback;
            _buffer.AsSpan(keepFrom, length - keepFrom).CopyTo(_buffer);
            carried = length - keepFrom;
            start = Lookback;
        }

        return CreateResult();
    }

    private void Reset()
    {
        _references.Clear();
        _methodNames.Clear();
        _managedTypes.Clear();
        _animationEvents.Clear();
        _ownGuid = null;
    }

    private ScannedContent CreateResult()
    {
        GuidCount[] references = [.. _references.Select(p => new GuidCount(p.Key, p.Value)).OrderBy(r => r.Guid.High).ThenBy(r => r.Guid.Low)];
        NameCount[] methods = [.. _methodNames.Select(p => new NameCount(p.Key, p.Value))];
        NameCount[] managedTypes = [.. _managedTypes.Select(p => new NameCount(p.Key, p.Value))];
        NameCount[] animationEvents = [.. _animationEvents.Select(p => new NameCount(p.Key, p.Value))];
        return new ScannedContent(_ownGuid, references, methods, managedTypes, animationEvents);
    }

    private static bool HasYamlHeader(ReadOnlySpan<byte> content)
    {
        if (content.StartsWith("﻿"u8))
        {
            content = content[3..];
        }

        return content.StartsWith(Yaml);
    }

    /// <summary>Scans matches that start in <c>[start, limit)</c>; the text after <paramref name="limit"/> is lookahead.</summary>
    private void ScanChunk(ReadOnlySpan<byte> text, int start, int limit, bool isMeta)
    {
        ScanGuids(text, start, limit, "uid"u8, isMeta);
        ScanGuids(text, start, limit, "UID"u8, isMeta);
        ScanNames(text, start, limit, "m_MethodName:"u8, _methodNames);
        ScanNames(text, start, limit, "functionName:"u8, _animationEvents);
        ScanManagedTypes(text, start, limit);
    }

    // Matches guid: <hex>, "guid": "<hex>", \"guid\":\"<hex>\", GUID:<hex>, m_AssetGUID: <hex>, assetGuid: <hex>, guid=<hex>.
    private void ScanGuids(ReadOnlySpan<byte> text, int start, int limit, ReadOnlySpan<byte> needle, bool isMeta)
    {
        int position = start;
        while (position < limit)
        {
            // A needle may start before the limit and end after it: search past the limit, keep only starts before it.
            int found = text[position..].IndexOf(needle);
            if (found < 0 || position + found >= limit)
            {
                return;
            }

            int index = position + found;
            position = index + needle.Length;
            if (index == 0 || (text[index - 1] | 0x20) != 'g')
            {
                continue;
            }

            int cursor = index + needle.Length;
            bool separated = false;
            int separatorEnd = Math.Min(text.Length, cursor + MaxSeparatorLength);
            while (cursor < separatorEnd && text[cursor] is (byte)'"' or (byte)'\\' or (byte)':' or (byte)'=' or (byte)' ' or (byte)'\t')
            {
                separated |= text[cursor] is (byte)':' or (byte)'=';
                cursor++;
            }

            if (!separated || cursor + AssetGuid.Length > text.Length
                || (cursor + AssetGuid.Length < text.Length && AssetGuid.IsHex(text[cursor + AssetGuid.Length]))
                || !AssetGuid.TryParse(text.Slice(cursor, AssetGuid.Length), out AssetGuid guid))
            {
                continue;
            }

            position = cursor + AssetGuid.Length;
            if (isMeta && _ownGuid is null && text[index - 1] == 'g' && StartsLine(text, index - 1))
            {
                _ownGuid = guid;
                continue;
            }

            _references[guid] = _references.GetValueOrDefault(guid) + 1;
        }
    }

    // Whether only spaces stand between the line start and position: the meta's own "guid:" key, not a reference in a map.
    private static bool StartsLine(ReadOnlySpan<byte> text, int position)
    {
        int index = position - 1;
        while (index >= 0 && text[index] is (byte)' ' or (byte)'\t')
        {
            index--;
        }

        return index < 0 || text[index] == '\n';
    }

    // The scalar after a key: m_MethodName: Honk, functionName: OnFootstep.
    private static void ScanNames(ReadOnlySpan<byte> text, int start, int limit, ReadOnlySpan<byte> needle, Dictionary<string, int> names)
    {
        int position = start;
        while (position < limit)
        {
            // A needle may start before the limit and end after it: search past the limit, keep only starts before it.
            int found = text[position..].IndexOf(needle);
            if (found < 0 || position + found >= limit)
            {
                return;
            }

            int valueStart = position + found + needle.Length;
            ReadOnlySpan<byte> rest = text[valueStart..Math.Min(text.Length, valueStart + MaxNameLength)];
            int end = rest.IndexOfAny((byte)'\n', (byte)'\r');
            string name = UnityYaml.Unquote(Encoding.UTF8.GetString(end < 0 ? rest : rest[..end]).Trim());
            position = valueStart;
            if (name.Length > 0)
            {
                names[name] = names.GetValueOrDefault(name) + 1;
            }
        }
    }

    // type: {class: Dash, ns: Game, asm: Assembly-CSharp}
    private void ScanManagedTypes(ReadOnlySpan<byte> text, int start, int limit)
    {
        ReadOnlySpan<byte> needle = "{class:"u8;
        int position = start;
        while (position < limit)
        {
            // A needle may start before the limit and end after it: search past the limit, keep only starts before it.
            int found = text[position..].IndexOf(needle);
            if (found < 0 || position + found >= limit)
            {
                return;
            }

            int recordStart = position + found;
            position = recordStart + needle.Length;
            ReadOnlySpan<byte> rest = text[recordStart..Math.Min(text.Length, recordStart + MaxNameLength * 2)];
            int end = rest.IndexOfAny((byte)'\n', (byte)'\r');
            string record = Encoding.UTF8.GetString(end < 0 ? rest : rest[..end]);
            if (UnityYaml.ParseFlowMap(record) is { } map
                && map.TryGetValue("class", out string? className) && className.Length > 0
                && map.TryGetValue("asm", out string? assembly))
            {
                string key = ManagedTypeKey(className, map.GetValueOrDefault("ns"), assembly);
                _managedTypes[key] = _managedTypes.GetValueOrDefault(key) + 1;
            }
        }
    }
}
