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
/// listeners; nothing is applied on the watcher thread. A folder's own Changed event is dropped: it reports a change of
/// the folder's metadata, which on Windows comes with every file created, deleted or renamed in it, and those files
/// raise events of their own.
/// </summary>
/// <remarks>
/// <para>
/// A watcher follows the folder it was created on, not its path: when Unity deletes <c>Library/ScriptAssemblies/</c>
/// and creates it again, the old watcher sees nothing of the new folder (on Windows it stops with an error). So a
/// watched folder that its parent's watcher reports created, deleted or renamed, or whose watcher stopped because its
/// folder was deleted, gets a new watcher at the next <see cref="Start"/>, which reports it among the folders it started
/// watching.
/// </para>
/// <para>
/// On Windows a watcher holds its folder open. Where a deleted folder lingers until its last handle closes (a file system
/// without POSIX delete semantics), Unity cannot create <c>Library/ScriptAssemblies/</c> again until the watcher's error
/// has reached the thread pool, which a busy daemon delays. So on Windows <c>ScriptAssemblies</c> gets no watcher of its
/// own: the watcher of <c>Library/</c> includes its subfolders and keeps only the events of <c>ScriptAssemblies</c> and
/// the files directly in it. That also leaves <c>Library/</c> free to be renamed.
/// </para>
/// </remarks>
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

    // The folders whose watchers must be replaced at the next Start; guarded by _lock, which event handlers take.
    private HashSet<string> _foldersToRewatch = new(PathComparer.Instance);

    // The folders Start wants watched, for event handlers, which must not take _watchersLock: Start holds it while it
    // disposes watchers. Replaced as a whole, never changed.
    private volatile string[] _wantedFolders = [];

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
    /// first compilation) is watched from the next call. A folder deleted and created again since the last call gets a
    /// new watcher. Returns the folders that got a watcher now; on Windows <c>Library/ScriptAssemblies/</c> is among
    /// them when <c>Library/</c> is, since it is watched through that watcher.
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

            HashSet<string> rewatch;
            lock (_lock)
            {
                rewatch = _foldersToRewatch;
                _foldersToRewatch = new HashSet<string>(PathComparer.Instance);
            }

            List<WatchedFolder> wanted = [];
            foreach (string folder in new[] { "Assets", "Packages", "ProjectSettings" })
            {
                wanted.Add(new WatchedFolder(Path.Combine(_rootPath, folder), Recursive: true));
            }

            wanted.Add(new WatchedFolder(_rootPath));
            AddLibrary(wanted, _rootPath);
            foreach (string folder in _projectFileFolders)
            {
                wanted.Add(new WatchedFolder(folder));
            }

            if (_donorRoot is not null)
            {
                AddLibrary(wanted, _donorRoot);
            }

            HashSet<string> wantedFolders = new(wanted.Select(w => w.Folder), PathComparer.Instance);
            _wantedFolders = [.. wantedFolders];
            foreach ((string folder, FileSystemWatcher watcher) in _watchers
                .Where(pair => rewatch.Contains(pair.Key) || !Directory.Exists(pair.Key) || !wantedFolders.Contains(pair.Key))
                .ToList())
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
                _watchers.Remove(folder);
            }

            foreach (WatchedFolder folder in wanted)
            {
                AddWatcher(folder, added);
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

    private static void AddLibrary(List<WatchedFolder> wanted, string root)
    {
        string library = Path.Combine(root, "Library");
        if (OperatingSystem.IsWindows())
        {
            // No handle on ScriptAssemblies itself (see the remarks of this class). Elsewhere a recursive watcher would
            // cost one inotify watch per folder of Library/, which holds thousands.
            wanted.Add(new WatchedFolder(library, Recursive: true, ScriptAssemblies: Path.Combine(library, ScriptAssembliesName)));
            return;
        }

        wanted.Add(new WatchedFolder(library, Filter: ScriptAssembliesName));
        wanted.Add(new WatchedFolder(Path.Combine(library, ScriptAssembliesName)));
    }

    private void AddWatcher(WatchedFolder wanted, List<string> added)
    {
        string folder = wanted.Folder;
        if (_watchers.ContainsKey(folder) || !Directory.Exists(folder))
        {
            return;
        }

        try
        {
            FileSystemWatcher watcher = new(folder)
            {
                IncludeSubdirectories = wanted.Recursive,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            if (wanted.Filter is not null)
            {
                // Library/ holds Unity's busy caches; only the appearance of ScriptAssemblies matters.
                watcher.Filter = wanted.Filter;
            }

            string? scriptAssemblies = wanted.ScriptAssemblies;
            watcher.Created += (_, args) => OnChange(new FileChange(FileChangeKind.Created, args.FullPath), scriptAssemblies);
            watcher.Changed += (_, args) => OnChange(new FileChange(FileChangeKind.Changed, args.FullPath), scriptAssemblies);
            watcher.Deleted += (_, args) => OnChange(new FileChange(FileChangeKind.Deleted, args.FullPath), scriptAssemblies);
            watcher.Renamed += (_, args) => OnChange(new FileChange(FileChangeKind.Renamed, args.FullPath, args.OldFullPath), scriptAssemblies);
            watcher.Error += (_, args) => OnError(folder, args.GetException(), scriptAssemblies);
            watcher.EnableRaisingEvents = true;
            _watchers[folder] = watcher;
            added.Add(folder);
            if (scriptAssemblies is not null)
            {
                added.Add(scriptAssemblies);
            }
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or PlatformNotSupportedException)
        {
            _logger.LogWarning("Cannot watch {Folder}: {Message}", folder, exception.Message);
        }
    }

    /// <summary>
    /// Handles an event. <paramref name="onlyScriptAssemblies"/>: the <c>ScriptAssemblies</c> folder of a watched
    /// <c>Library/</c> whose other events are dropped (see the remarks of this class).
    /// </summary>
    private void OnChange(FileChange change, string? onlyScriptAssemblies = null)
    {
        if (onlyScriptAssemblies is not null
            && !IsScriptAssembliesPath(change.FullPath, onlyScriptAssemblies)
            && (change.OldFullPath is null || !IsScriptAssembliesPath(change.OldFullPath, onlyScriptAssemblies)))
        {
            return;
        }

        if (change.Kind == FileChangeKind.Changed && Directory.Exists(change.FullPath))
        {
            // Rescanning the folder (the workspace and the asset index both would) finds nothing its files' own events
            // do not report.
            return;
        }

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

            if (change.Kind != FileChangeKind.Changed)
            {
                MarkWatchedFoldersToRewatch(change.FullPath);
                if (change.OldFullPath is not null)
                {
                    MarkWatchedFoldersToRewatch(change.OldFullPath);
                }
            }
        }

        Raise(change);
    }

    /// <summary>
    /// Marks the watched folders at or below a path that was created, deleted or renamed: they are new folders now, or
    /// gone, and their watchers, if any, watch what is no longer there. Must run under <see cref="_lock"/>.
    /// </summary>
    private void MarkWatchedFoldersToRewatch(string path)
    {
        foreach (string folder in _wantedFolders)
        {
            if (PathUtilities.IsUnder(folder, path))
            {
                _foldersToRewatch.Add(folder);
            }
        }
    }

    private static bool IsScriptAssembliesPath(string path, string scriptAssemblies) =>
        PathComparer.Instance.Equals(path, scriptAssemblies) || PathComparer.Instance.Equals(Path.GetDirectoryName(path), scriptAssemblies);

    /// <summary>
    /// Handles a watcher's error: events were lost, so everything is rescanned. <paramref name="onlyScriptAssemblies"/>
    /// as for <see cref="OnChange"/>; internal for tests, which cannot make a watcher fail.
    /// </summary>
    internal void OnError(string folder, Exception exception, string? onlyScriptAssemblies = null)
    {
        if (onlyScriptAssemblies is not null && exception is InternalBufferOverflowException && TryMarkAssemblies(onlyScriptAssemblies))
        {
            // Library's own traffic (an import writes thousands of files) filled the buffer. Of what it is watched for,
            // only the assemblies can have changed unseen, and comparing them is enough.
            _logger.LogDebug("File watcher of {Folder} overflowed; comparing the assemblies of {ScriptAssemblies}", folder, onlyScriptAssemblies);
            return;
        }

        // On Windows a watcher stops for good after any error but an overflow of its buffer. Deleting its folder ends it
        // with "access denied", so a folder gone by now gets a new watcher once it exists again (a parent's watcher
        // reports one recreated before this error came). A watcher that stopped on a folder that still exists (a share
        // that refuses change notification) stays stopped: a new one would fail the same way at every sync, each time
        // with a full rescan.
        bool deleted = OperatingSystem.IsWindows() && exception is not InternalBufferOverflowException && !Directory.Exists(folder);
        if (deleted)
        {
            _logger.LogInformation("Watched folder {Folder} was deleted; rescanning, and watching it again once it exists", folder);
        }
        else
        {
            _logger.LogWarning("File watcher error on {Folder}: {Message}; rescanning", folder, exception.Message);
        }

        lock (_lock)
        {
            if (deleted)
            {
                _foldersToRewatch.Add(folder);
            }

            _overflow = true;
        }

        Raise(new FileChange(FileChangeKind.Overflow, string.Empty));
    }

    /// <summary>Marks every assembly in a folder changed; false when the folder cannot be read.</summary>
    private bool TryMarkAssemblies(string folder)
    {
        List<string> assemblies;
        try
        {
            assemblies = Directory.Exists(folder) ? [.. Directory.EnumerateFiles(folder, "*.dll")] : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        foreach (string assembly in assemblies)
        {
            OnChange(new FileChange(FileChangeKind.Changed, assembly));
        }

        return true;
    }

    /// <summary>A folder to watch.</summary>
    /// <param name="Folder">The folder.</param>
    /// <param name="Recursive">Whether its subfolders are watched too.</param>
    /// <param name="Filter">The only file or folder name to report, or <c>null</c> for all.</param>
    /// <param name="ScriptAssemblies">
    /// For <c>Library/</c> on Windows, its <c>ScriptAssemblies</c> folder: only events of that folder and of the files
    /// directly in it are kept.
    /// </param>
    private readonly record struct WatchedFolder(string Folder, bool Recursive = false, string? Filter = null, string? ScriptAssemblies = null);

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

        // A deleted or renamed path may have been a folder; a created folder may hold scripts. A folder's Changed event
        // never gets here (see OnChange).
        return kind is FileChangeKind.Deleted or FileChangeKind.Renamed
            ? !extension.Equals(".meta", StringComparison.OrdinalIgnoreCase)
            : kind == FileChangeKind.Created && Directory.Exists(path);
    }
}
