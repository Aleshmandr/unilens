using Microsoft.Extensions.Logging;

namespace Unilens.Workspace;

/// <summary>The kind of a file system change.</summary>
public enum FileChangeKind
{
    Created,
    Changed,
    Deleted,
    Renamed,

    /// <summary>Events were lost; every listener must treat everything as changed.</summary>
    Overflow,
}

/// <summary>A file system change seen by the watcher. Paths are absolute.</summary>
/// <param name="Kind">What happened.</param>
/// <param name="FullPath">The file or folder (the new path for a rename; empty for an overflow).</param>
/// <param name="OldFullPath">The old path of a rename, otherwise <c>null</c>.</param>
public readonly record struct FileChange(FileChangeKind Kind, string FullPath, string? OldFullPath = null);

/// <summary>The paths marked dirty since the last call to <see cref="ProjectFileWatcher.TakeDirty"/>.</summary>
/// <param name="Paths">Changed paths the workspace cares about.</param>
/// <param name="Overflow">True when events were lost and everything must be rescanned.</param>
public sealed record DirtyPaths(IReadOnlyCollection<string> Paths, bool Overflow)
{
    public bool IsEmpty => Paths.Count == 0 && !Overflow;
}

/// <summary>
/// Watches <c>Assets/</c>, <c>Packages/</c> and <c>ProjectSettings/</c> recursively, the project root (for <c>.sln</c>,
/// <c>.csproj</c> and <c>unilens.json</c>) and <c>Library/ScriptAssemblies/</c>, plus <c>Library/</c> for the appearance
/// of <c>ScriptAssemblies</c> only. For a git worktree that borrows project files, also the folders they come from (see
/// <see cref="SetProjectFileFolders"/>). Events only mark paths dirty and are forwarded to <see cref="Changed"/>
/// listeners; nothing is applied on the watcher thread.
/// </summary>
public sealed class ProjectFileWatcher : IDisposable
{
    private const string ScriptAssembliesName = "ScriptAssemblies";

    private static readonly string[] WorkspaceExtensions = [".cs", ".asmdef", ".asmref", ".editorconfig", ".csproj", ".sln", ".dll"];

    private readonly string _rootPath;
    private readonly ILogger _logger;
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(PathComparer.Instance);
    private readonly Lock _watchersLock = new();
    private readonly Lock _lock = new();
    private HashSet<string> _dirty = new(PathComparer.Instance);
    private bool _overflow;
    private bool _isDisposed;
    private IReadOnlyList<string> _projectFileFolders = [];
    private string? _donorRoot;

    public ProjectFileWatcher(string rootPath, ILogger logger)
    {
        _rootPath = rootPath;
        _logger = logger;
    }

    /// <summary>
    /// Raised on a thread-pool thread for every change under the watched folders, including files the workspace
    /// ignores (assets, <c>.meta</c>). Handlers must be fast and must not throw.
    /// </summary>
    public event Action<FileChange>? Changed;

    /// <summary>Whether the watchers are running.</summary>
    public bool IsRunning
    {
        get
        {
            lock (_watchersLock)
            {
                return _watchers.Count > 0;
            }
        }
    }

    /// <summary>The folder of Unity's compiled script assemblies.</summary>
    public string ScriptAssembliesPath => Path.Combine(_rootPath, "Library", ScriptAssembliesName);

    /// <summary>Whether changes are waiting to be applied.</summary>
    public bool HasDirty
    {
        get
        {
            lock (_lock)
            {
                return _overflow || _dirty.Count > 0;
            }
        }
    }

    /// <summary>
    /// Sets the folders outside the root whose <c>.sln</c> and <c>.csproj</c> files the model depends on
    /// (<see cref="Projects.ProjectModel.ProjectFileFolders"/>), watched without their subfolders, and the root of the
    /// working tree the project files are borrowed from, whose <c>Library/ScriptAssemblies/</c> is watched too. Takes
    /// effect at the next <see cref="Start"/>, which drops the watchers of folders no longer set.
    /// </summary>
    public void SetProjectFileFolders(IEnumerable<string> folders, string? donorRoot)
    {
        lock (_watchersLock)
        {
            _projectFileFolders = [.. folders.Where(f => !PathComparer.Instance.Equals(f, _rootPath)).Distinct(PathComparer.Instance)];
            _donorRoot = donorRoot;
        }
    }

    /// <summary>
    /// Starts watching the folders that exist and are not watched yet, and drops the watchers of folders that were
    /// deleted or are no longer wanted, so a folder that appears later (<c>Library/ScriptAssemblies/</c> after Unity's
    /// first compilation) is watched from the next call. Returns the folders that got a watcher now.
    /// </summary>
    public IReadOnlyList<string> Start()
    {
        List<string> added = [];
        lock (_watchersLock)
        {
            if (_isDisposed)
            {
                return added;
            }

            List<(string Folder, bool Recursive, string? Filter)> wanted = [];
            foreach (string folder in new[] { "Assets", "Packages", "ProjectSettings" })
            {
                wanted.Add((Path.Combine(_rootPath, folder), true, null));
            }

            wanted.Add((_rootPath, false, null));
            AddLibrary(wanted, _rootPath);
            foreach (string folder in _projectFileFolders)
            {
                wanted.Add((folder, false, null));
            }

            if (_donorRoot is not null)
            {
                AddLibrary(wanted, _donorRoot);
            }

            HashSet<string> wantedFolders = new(wanted.Select(w => w.Folder), PathComparer.Instance);
            foreach ((string folder, FileSystemWatcher watcher) in _watchers.Where(pair => !Directory.Exists(pair.Key) || !wantedFolders.Contains(pair.Key)).ToList())
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
                _watchers.Remove(folder);
            }

            foreach ((string folder, bool recursive, string? filter) in wanted)
            {
                AddWatcher(folder, recursive, filter, added);
            }
        }

        return added;
    }

    /// <summary>Whether a folder is a <c>Library/ScriptAssemblies/</c> folder this watcher watches or would watch.</summary>
    public bool IsScriptAssembliesFolder(string folder)
    {
        lock (_watchersLock)
        {
            return PathComparer.Instance.Equals(folder, ScriptAssembliesPath)
                || (_donorRoot is not null && PathComparer.Instance.Equals(folder, Path.Combine(_donorRoot, "Library", ScriptAssembliesName)));
        }
    }

    /// <summary>Returns and clears the dirty paths.</summary>
    public DirtyPaths TakeDirty()
    {
        lock (_lock)
        {
            DirtyPaths result = new(_dirty, _overflow);
            _dirty = new HashSet<string>(PathComparer.Instance);
            _overflow = false;
            return result;
        }
    }

    /// <summary>Marks a path dirty again, for example when it could not be read yet.</summary>
    public void MarkDirty(string path)
    {
        lock (_lock)
        {
            _dirty.Add(path);
        }
    }

    /// <summary>Marks everything dirty.</summary>
    public void MarkOverflow()
    {
        lock (_lock)
        {
            _overflow = true;
        }
    }

    public void Dispose()
    {
        lock (_watchersLock)
        {
            _isDisposed = true;
            foreach (FileSystemWatcher watcher in _watchers.Values)
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }

            _watchers.Clear();
        }
    }

    private static void AddLibrary(List<(string Folder, bool Recursive, string? Filter)> wanted, string root)
    {
        wanted.Add((Path.Combine(root, "Library"), false, ScriptAssembliesName));
        wanted.Add((Path.Combine(root, "Library", ScriptAssembliesName), false, null));
    }

    private void AddWatcher(string folder, bool recursive, string? filter, List<string> added)
    {
        if (_watchers.ContainsKey(folder) || !Directory.Exists(folder))
        {
            return;
        }

        try
        {
            FileSystemWatcher watcher = new(folder)
            {
                IncludeSubdirectories = recursive,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            if (filter is not null)
            {
                // Library/ holds Unity's busy caches; only the appearance of ScriptAssemblies matters.
                watcher.Filter = filter;
            }

            watcher.Created += (_, args) => OnChange(new FileChange(FileChangeKind.Created, args.FullPath));
            watcher.Changed += (_, args) => OnChange(new FileChange(FileChangeKind.Changed, args.FullPath));
            watcher.Deleted += (_, args) => OnChange(new FileChange(FileChangeKind.Deleted, args.FullPath));
            watcher.Renamed += (_, args) => OnChange(new FileChange(FileChangeKind.Renamed, args.FullPath, args.OldFullPath));
            watcher.Error += (_, args) =>
            {
                _logger.LogWarning("File watcher error on {Folder}: {Message}; rescanning", folder, args.GetException().Message);
                MarkOverflow();
                Raise(new FileChange(FileChangeKind.Overflow, string.Empty));
            };
            watcher.EnableRaisingEvents = true;
            _watchers[folder] = watcher;
            added.Add(folder);
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or PlatformNotSupportedException)
        {
            _logger.LogWarning("Cannot watch {Folder}: {Message}", folder, exception.Message);
        }
    }

    private void OnChange(FileChange change)
    {
        lock (_lock)
        {
            if (IsWorkspaceRelevant(change.FullPath, change.Kind))
            {
                _dirty.Add(change.FullPath);
            }

            if (change.OldFullPath is not null && IsWorkspaceRelevant(change.OldFullPath, FileChangeKind.Deleted))
            {
                _dirty.Add(change.OldFullPath);
            }
        }

        Raise(change);
    }

    private void Raise(FileChange change)
    {
        try
        {
            Changed?.Invoke(change);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "A file change listener failed");
        }
    }

    private static bool IsWorkspaceRelevant(string path, FileChangeKind kind)
    {
        string extension = Path.GetExtension(path);
        if (extension.Length > 0 && WorkspaceExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        string name = Path.GetFileName(path);
        if (string.Equals(name, ".editorconfig", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, Projects.UnilensConfiguration.FileName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // A deleted or renamed path may have been a folder; a created folder may hold scripts.
        return kind is FileChangeKind.Deleted or FileChangeKind.Renamed
            ? !extension.Equals(".meta", StringComparison.OrdinalIgnoreCase)
            : Directory.Exists(path);
    }
}
