using System.Collections.Concurrent;
using System.Reflection.PortableExecutable;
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
            DocumentationProvider? documentation = File.Exists(xmlPath) ? new SharedXmlDocumentationProvider(xmlPath) : null;
            PortableExecutableReference reference = ReadReference(path, documentation);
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
    /// Reads the whole image of an assembly into memory and closes the file, as <see cref="MetadataReference.CreateFromFile"/>
    /// does, but through <see cref="SharedFiles.OpenRead"/>.
    /// </summary>
    private static PortableExecutableReference ReadReference(string path, DocumentationProvider? documentation)
    {
        using FileStream stream = SharedFiles.OpenRead(path);
        ModuleMetadata module = ModuleMetadata.CreateFromStream(stream, PEStreamOptions.PrefetchEntireImage);

        // Sharing the file with a writer means reading one Unity has only begun to write. Its headers and metadata are
        // then incomplete: reading the module's identity throws, and the previous reference stays until the next change.
        module.GetModuleVersionId();
        return AssemblyMetadata.Create(module).GetReference(documentation, filePath: path);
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

    /// <summary>
    /// The documentation file of an assembly, read when a symbol's documentation is first asked for. Unlike
    /// <see cref="XmlDocumentationProvider.CreateFromFile"/> it reads through <see cref="SharedFiles.OpenRead"/>.
    /// </summary>
    private sealed class SharedXmlDocumentationProvider(string path) : XmlDocumentationProvider
    {
        private readonly string _path = path;

        protected override Stream GetSourceStream(CancellationToken cancellationToken) => SharedFiles.OpenRead(_path);

        public override bool Equals(object? obj) =>
            obj is SharedXmlDocumentationProvider other && PathComparer.Instance.Equals(_path, other._path);

        public override int GetHashCode() => PathComparer.Instance.GetHashCode(_path);
    }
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
