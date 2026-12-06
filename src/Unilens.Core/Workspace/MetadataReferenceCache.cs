using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace Unilens.Workspace;

/// <summary>
/// One <see cref="PortableExecutableReference"/> per assembly path and file timestamp, shared by every project: Unity's
/// engine and framework assemblies appear in every project. A <c>.xml</c> documentation file next to an assembly is
/// attached as its documentation provider.
/// </summary>
public sealed class MetadataReferenceCache
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(PathComparer.Instance);
    private readonly ILogger _logger;

    public MetadataReferenceCache(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>The number of cached assemblies.</summary>
    public int Count => _entries.Count;

    /// <summary>
    /// Returns the reference for the current version of the file at <paramref name="path"/>, or <c>null</c> when it does
    /// not exist or cannot be read (for example, while Unity is writing it).
    /// </summary>
    public PortableExecutableReference? Get(string path)
    {
        FileStamp? stamp = FileStamp.TryGet(path);
        if (stamp is null)
        {
            return null;
        }

        if (_entries.TryGetValue(path, out Entry? entry) && entry.Stamp == stamp.Value)
        {
            return entry.Reference;
        }

        try
        {
            string xmlPath = Path.ChangeExtension(path, ".xml");
            DocumentationProvider? documentation = File.Exists(xmlPath) ? XmlDocumentationProvider.CreateFromFile(xmlPath) : null;
            PortableExecutableReference reference = MetadataReference.CreateFromFile(path, MetadataReferenceProperties.Assembly, documentation);
            _entries[path] = new Entry(stamp.Value, reference);
            return reference;
        }
        catch (Exception exception) when (exception is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Cannot read assembly {Path}: {Message}", path, exception.Message);
            return entry?.Reference;
        }
    }

    /// <summary>
    /// Drops the references of assemblies not in <paramref name="paths"/>: after an editor or package upgrade the old
    /// assemblies' images would otherwise stay in memory for the daemon's lifetime.
    /// </summary>
    public void Retain(IEnumerable<string> paths)
    {
        HashSet<string> keep = new(paths, PathComparer.Instance);
        foreach (string path in _entries.Keys)
        {
            if (!keep.Contains(path))
            {
                _entries.TryRemove(path, out _);
            }
        }
    }

    /// <summary>Whether the cached reference for <paramref name="path"/> is older than the file on disk.</summary>
    public bool IsStale(string path) =>
        _entries.TryGetValue(path, out Entry? entry) && FileStamp.TryGet(path) is { } stamp && stamp != entry.Stamp;

    private sealed record Entry(FileStamp Stamp, PortableExecutableReference Reference);
}

/// <summary>The last write time and length of a file, used to tell whether it changed.</summary>
public readonly record struct FileStamp(DateTime LastWriteTimeUtc, long Length)
{
    /// <summary>Reads the stamp of a file, or <c>null</c> when it does not exist.</summary>
    public static FileStamp? TryGet(string path)
    {
        try
        {
            FileInfo info = new(path);
            return info.Exists ? new FileStamp(info.LastWriteTimeUtc, info.Length) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
