using System.Diagnostics;
using System.Globalization;
using System.IO.Enumeration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Unilens.Assets;
using Unilens.Modules;
using Unilens.Unity;
using Unilens.Workspace;

namespace Unilens.Features.Assets;

/// <summary>
/// The Unity asset index: GUIDs of every <c>.meta</c> file and the GUID references of every text-serialized asset under
/// <c>Assets/</c>, <c>Packages/</c> and <c>ProjectSettings/</c>. Built in the background once the workspace has loaded,
/// then kept current from the session's file watcher (changes are applied before each query). Detailed queries read
/// only the files the index points to. See docs/architecture.md, "Unity asset index".
/// </summary>
public sealed class UnityAssetIndex : IUnityAssetIndex, IUnilensBackgroundTask, IDisposable
{
    /// <summary>How long a tool waits for the index before it answers with the progress.</summary>
    public static readonly TimeSpan DefaultWaitTimeout = TimeSpan.FromSeconds(60);

    private const int ParallelUpdateThreshold = 16;

    private readonly ProjectSession _session;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly Lock _pendingLock = new();
    private readonly SemaphoreSlim _updateGate = new(1, 1);
    private readonly SemaphoreSlim _rebuildSignal = new(0);
    private readonly TaskCompletionSource<bool> _firstBuild = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private HashSet<string> _pending = new(PathComparer.Instance);
    private AssetIndexStore? _store;
    private AssetIndexState _state;
    private bool _waitingForWorkspace = true;
    private bool _rebuilding;
    private int _packagesChanged;
    private int _scanned;
    private int _total;
    private TimeSpan _buildDuration;
    private string? _failure;

    public UnityAssetIndex(ProjectSession session, ILogger<UnityAssetIndex>? logger = null)
    {
        _session = session;
        _logger = logger ?? NullLogger<UnityAssetIndex>.Instance;
        _state = session.Configuration.Assets.Enabled ? AssetIndexState.Building : AssetIndexState.Disabled;
        if (_state == AssetIndexState.Disabled)
        {
            _firstBuild.TrySetResult(false);
            return;
        }

        session.Watcher.Changed += OnFileChanged;
        session.Loaded += OnSessionLoaded;
    }

    public AssetIndexState State
    {
        get
        {
            lock (_lock)
            {
                return _state;
            }
        }
    }

    public string StatusText
    {
        get
        {
            lock (_lock)
            {
                return _state switch
                {
                    AssetIndexState.Disabled => "off (assets.enabled is false in unilens.json)",
                    AssetIndexState.Failed => $"failed: {_failure}",
                    AssetIndexState.Building when _waitingForWorkspace => "building after the workspace loads",
                    AssetIndexState.Building => $"building: {Format(_scanned)}/{Format(_total)} files scanned",
                    AssetIndexState.Ready when _store is { } store => DescribeReady(store),
                    _ => _state.ToString().ToLowerInvariant(),
                };
            }
        }
    }

    /// <summary>How long a tool waits for the index (<see cref="DefaultWaitTimeout"/>; tests shorten it).</summary>
    internal TimeSpan WaitTimeout { get; set; } = DefaultWaitTimeout;

    /// <summary>The project the index belongs to.</summary>
    internal ProjectSession Session => _session;

    public async Task<bool> WaitUntilReadyAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            await _firstBuild.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return false;
        }

        return State == AssetIndexState.Ready;
    }

    /// <summary>Waits for the workspace, builds the index, then rebuilds it when the watcher lost events or on a reload.</summary>
    public async Task RunAsync(CancellationToken stoppingToken)
    {
        if (State == AssetIndexState.Disabled)
        {
            return;
        }

        try
        {
            await _session.WaitUntilLoadedAsync(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
            await BuildAsync(stoppingToken).ConfigureAwait(false);
            while (true)
            {
                await _rebuildSignal.WaitAsync(stoppingToken).ConfigureAwait(false);
                while (_rebuildSignal.Wait(0))
                {
                    // Coalesce rebuild requests that arrived together.
                }

                await BuildAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _firstBuild.TrySetResult(false);
        }
    }

    public string? GetGuid(string assetPath) => Read(store => store.GetGuid(ToRelative(assetPath))?.ToString());

    public string? GetPath(string guid) =>
        AssetGuid.TryParse(guid.AsSpan().Trim(), out AssetGuid parsed) ? Read(store => store.GetPath(parsed)) : null;

    public IReadOnlyList<AssetReference> FindReferencingFiles(string guid)
    {
        if (!AssetGuid.TryParse(guid.AsSpan().Trim(), out AssetGuid parsed))
        {
            return [];
        }

        return Read(store => store.GetReferencingFiles(parsed).Select(f => new AssetReference(f.Path, f.Count)).ToList()) ?? [];
    }

    public async Task<IReadOnlyList<ComponentUsage>> FindComponentUsagesAsync(string scriptGuid, CancellationToken cancellationToken)
    {
        ScriptUsages usages = await new AssetUsageFinder(this).FindScriptUsagesAsync([scriptGuid], includeInstances: false, cancellationToken).ConfigureAwait(false);
        return [.. usages.Objects.Where(c => c.IsComponent).Select(c => new ComponentUsage(c.File, c.ObjectName, c.FileId))];
    }

    public async Task<IReadOnlyList<SerializedFieldUsage>> FindSerializedFieldUsagesAsync(string scriptGuid, string serializedName, CancellationToken cancellationToken)
    {
        FieldUsages usages = await new AssetUsageFinder(this).FindFieldUsagesAsync([scriptGuid], [serializedName], cancellationToken).ConfigureAwait(false);
        return [.. usages.Usages.Select(u => new SerializedFieldUsage(u.File, u.Values + u.Overrides, u.Overrides > 0))];
    }

    public async Task<IReadOnlyList<PersistentCallUsage>> FindPersistentCallsAsync(string methodName, CancellationToken cancellationToken)
    {
        IReadOnlyList<PersistentCall> calls = await new AssetUsageFinder(this).FindPersistentCallsAsync(methodName, cancellationToken).ConfigureAwait(false);
        return [.. calls.Select(c => new PersistentCallUsage(c.File, c.TargetScriptGuid))];
    }

    public Task<IReadOnlyList<AnimationEventUsage>> FindAnimationEventsAsync(string functionName, CancellationToken cancellationToken)
    {
        IReadOnlyList<AnimationEventUsage> result = Read(store => store.GetFilesWithAnimationEvent(functionName).Select(f => new AnimationEventUsage(f.Path, f.Count)).ToList()) ?? [];
        return Task.FromResult(result);
    }

    public Task<IReadOnlyList<SerializeReferenceUsage>> FindSerializeReferenceUsagesAsync(string className, string? ns, string assembly, CancellationToken cancellationToken)
    {
        string key = AssetContentScanner.ManagedTypeKey(className, ns, assembly);
        IReadOnlyList<SerializeReferenceUsage> result = Read(store => store.GetFilesWithManagedType(key).Select(f => new SerializeReferenceUsage(f.Path, f.Count)).ToList()) ?? [];
        return Task.FromResult(result);
    }

    public void Dispose()
    {
        _session.Watcher.Changed -= OnFileChanged;
        _session.Loaded -= OnSessionLoaded;
        _updateGate.Dispose();
        _rebuildSignal.Dispose();
    }

    /// <summary>
    /// Applies pending watcher changes, then runs <paramref name="read"/> on the store under the lock. <c>default</c> when
    /// the index has not been built.
    /// </summary>
    internal T? Read<T>(Func<AssetIndexStore, T> read)
    {
        ApplyPendingChanges();
        lock (_lock)
        {
            return _store is null ? default : read(_store);
        }
    }

    /// <summary>A path relative to the project root with forward slashes, for an absolute or relative path.</summary>
    internal string ToRelative(string path) => _session.ToRelativePath(path.Trim());

    /// <summary>Called for every change the session's watcher sees; only queues it.</summary>
    internal void OnFileChanged(FileChange change)
    {
        if (change.Kind == FileChangeKind.Overflow)
        {
            RequestRebuild();
            return;
        }

        if (IsPackageSignal(change.FullPath) || change.OldFullPath is { } oldPath && IsPackageSignal(oldPath))
        {
            Volatile.Write(ref _packagesChanged, 1);
        }

        lock (_pendingLock)
        {
            QueueIfIndexed(change.FullPath);
            if (change.OldFullPath is not null)
            {
                QueueIfIndexed(change.OldFullPath);
            }
        }
    }

    /// <summary>Applies the queued file changes to the store. Does nothing before the first build or during a rebuild.</summary>
    public void ApplyPendingChanges()
    {
        RefreshPackageGuidsIfChanged();
        HashSet<string> pending;
        lock (_pendingLock)
        {
            lock (_lock)
            {
                if (_store is null || _rebuilding || _pending.Count == 0)
                {
                    return;
                }
            }

            pending = _pending;
            _pending = new HashSet<string>(PathComparer.Instance);
        }

        _updateGate.Wait();
        try
        {
            ApplyChanges(pending);
        }
        finally
        {
            _updateGate.Release();
        }
    }

    // Library/PackageCache is not watched. A package update rewrites packages-lock.json, and Unity then recompiles into
    // Library/ScriptAssemblies; either tells the index to look at the package folders again.
    private bool IsPackageSignal(string fullPath)
    {
        string relative = _session.ToRelativePath(fullPath);
        if (_session.BorrowedFrom is { } donor && PathUtilities.IsUnder(fullPath, Path.Combine(donor, "Library", "ScriptAssemblies")))
        {
            // A git worktree that borrows project files may name the donor's packages.
            return true;
        }

        return relative.StartsWith("Library/ScriptAssemblies", StringComparison.OrdinalIgnoreCase)
            || relative.Equals("Packages/packages-lock.json", StringComparison.OrdinalIgnoreCase)
            || relative.Equals("Packages/manifest.json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Reads the package GUIDs again when a package signal came and the package folders (one per package and version)
    /// are not the ones read last, so a package update names its new paths and scripts without a rebuild.
    /// </summary>
    private void RefreshPackageGuidsIfChanged()
    {
        if (Volatile.Read(ref _packagesChanged) == 0)
        {
            return;
        }

        lock (_lock)
        {
            if (_store is null || _rebuilding)
            {
                return;
            }
        }

        _updateGate.Wait();
        try
        {
            if (Interlocked.Exchange(ref _packagesChanged, 0) == 0)
            {
                return;
            }

            string fingerprint = ReadPackageFingerprint();
            lock (_lock)
            {
                if (_store is null || _rebuilding || _store.PackageFingerprint == fingerprint)
                {
                    return;
                }
            }

            List<(string Path, AssetGuid Guid)> guids;
            try
            {
                guids = ReadPackageGuids(CancellationToken.None);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Unity is still writing the package cache: try again at the next query.
                Volatile.Write(ref _packagesChanged, 1);
                _logger.LogDebug(exception, "Asset index: the package cache could not be read yet");
                return;
            }

            lock (_lock)
            {
                if (_store is { } store && !_rebuilding)
                {
                    store.SetPackageGuids(guids);
                    store.PackageFingerprint = fingerprint;
                }
            }

            _logger.LogInformation("Asset index: the package cache changed; {Count} package assets named", guids.Count);
        }
        finally
        {
            _updateGate.Release();
        }
    }

    // The package folders of Library/PackageCache (name@version or name@hash), sorted: a package update changes them.
    private string ReadPackageFingerprint()
    {
        string packageCache = _session.PackageCachePath;
        try
        {
            if (!Directory.Exists(packageCache))
            {
                return string.Empty;
            }

            List<string> names = [.. Directory.EnumerateDirectories(packageCache).Select(Path.GetFileName).OfType<string>()];
            names.Sort(StringComparer.Ordinal);
            return string.Join('\n', names);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private void QueueIfIndexed(string fullPath)
    {
        if (fullPath.Length > 0 && AssetFileTypes.IsIndexedPath(_session.ToRelativePath(fullPath)))
        {
            _pending.Add(fullPath);
        }
    }

    private void RequestRebuild()
    {
        try
        {
            _rebuildSignal.Release();
        }
        catch (ObjectDisposedException)
        {
            // Shutting down.
        }
    }

    private void OnSessionLoaded(object? sender, EventArgs e)
    {
        // The first load is followed by the initial build anyway; a reload (reload_workspace) rebuilds the index too.
        lock (_lock)
        {
            if (_store is null)
            {
                return;
            }
        }

        RequestRebuild();
    }

    private async Task BuildAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _waitingForWorkspace = false;
            _rebuilding = true;
            _scanned = 0;
            _total = 0;
        }

        try
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            AssetIndexStore store = await Task.Run(() => BuildStore(cancellationToken), cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            lock (_lock)
            {
                _store = store;
                _state = AssetIndexState.Ready;
                _buildDuration = stopwatch.Elapsed;
                _rebuilding = false;
                _failure = null;
                _logger.LogInformation("Asset index: {Status}", DescribeReady(store));
            }

            _firstBuild.TrySetResult(true);
            ApplyPendingChanges();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // A bug or an unreadable project must not leave tools waiting for an index that never comes.
            _logger.LogError(exception, "The asset index could not be built");
            lock (_lock)
            {
                _rebuilding = false;
                if (_store is null)
                {
                    _state = AssetIndexState.Failed;
                    _failure = exception.Message;
                }
            }

            _firstBuild.TrySetResult(false);
        }
    }

    private AssetIndexStore BuildStore(CancellationToken cancellationToken)
    {
        List<(string Path, AssetFileKind Kind)> files = [];
        foreach (string folder in AssetFileTypes.IndexedFolders)
        {
            files.AddRange(EnumerateIndexedFiles(Path.Combine(_session.RootPath, folder)));
        }

        lock (_lock)
        {
            _total = files.Count;
        }

        ScannedContent?[] results = new ScannedContent?[files.Count];
        Parallel.For(
            0,
            files.Count,
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Environment.ProcessorCount },
            () => new AssetContentScanner(),
            (index, _, scanner) =>
            {
                results[index] = scanner.Scan(files[index].Path, files[index].Kind, cancellationToken);
                Interlocked.Increment(ref _scanned);
                return scanner;
            },
            _ => { });

        AssetIndexStore store = new();
        for (int index = 0; index < files.Count; index++)
        {
            store.SetFile(_session.ToRelativePath(files[index].Path), results[index]);
        }

        store.PackageFingerprint = ReadPackageFingerprint();
        store.SetPackageGuids(ReadPackageGuids(cancellationToken));
        return store;
    }

    // Unity resolves registry and git packages from Library/PackageCache; their GUIDs name what assets refer to.
    private List<(string Path, AssetGuid Guid)> ReadPackageGuids(CancellationToken cancellationToken)
    {
        string packageCache = _session.PackageCachePath;
        if (!Directory.Exists(packageCache))
        {
            return [];
        }

        string[] metas = [.. EnumerateFiles(packageCache, ".meta")];
        (string Path, AssetGuid Guid)?[] guids = new (string, AssetGuid)?[metas.Length];
        Parallel.For(0, metas.Length, new ParallelOptions { CancellationToken = cancellationToken }, index =>
        {
            if (UnityMetaFiles.ReadGuid(metas[index]) is { } guid && AssetGuid.TryParse(guid, out AssetGuid parsed))
            {
                guids[index] = (_session.ToRelativePath(metas[index][..^".meta".Length]), parsed);
            }
        });
        return [.. guids.OfType<(string, AssetGuid)>()];
    }

    private void ApplyChanges(HashSet<string> paths)
    {
        List<(string Path, AssetFileKind Kind)> toScan = [];
        List<string> removed = [];
        foreach (string path in paths)
        {
            if (Directory.Exists(path))
            {
                toScan.AddRange(EnumerateIndexedFiles(path));
            }
            else if (File.Exists(path))
            {
                AssetFileKind kind = AssetFileTypes.GetKind(path);
                if (kind != AssetFileKind.None)
                {
                    toScan.Add((path, kind));
                }
            }
            else
            {
                removed.Add(_session.ToRelativePath(path));
            }
        }

        ScannedContent?[] results = new ScannedContent?[toScan.Count];
        if (toScan.Count > ParallelUpdateThreshold)
        {
            Parallel.For(0, toScan.Count, () => new AssetContentScanner(), (index, _, scanner) =>
            {
                results[index] = scanner.Scan(toScan[index].Path, toScan[index].Kind, CancellationToken.None);
                return scanner;
            }, _ => { });
        }
        else
        {
            AssetContentScanner scanner = new();
            for (int index = 0; index < toScan.Count; index++)
            {
                results[index] = scanner.Scan(toScan[index].Path, toScan[index].Kind, CancellationToken.None);
            }
        }

        lock (_lock)
        {
            AssetIndexStore store = _store!;
            foreach (string path in removed)
            {
                store.SetFile(path, null);
            }

            // A deleted path may have been a folder: the watcher reports only the folder.
            store.RemoveUnder([.. removed.Where(p => !p.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))]);

            for (int index = 0; index < toScan.Count; index++)
            {
                store.SetFile(_session.ToRelativePath(toScan[index].Path), results[index]);
            }
        }

        _logger.LogDebug("Asset index: applied {Count} changed paths", paths.Count);
    }

    private static IEnumerable<(string Path, AssetFileKind Kind)> EnumerateIndexedFiles(string folder) =>
        EnumerateFiles(folder, null)
            .Select(path => (path, AssetFileTypes.GetKind(path)))
            .Where(file => file.Item2 != AssetFileKind.None);

    private static IEnumerable<string> EnumerateFiles(string folder, string? extension)
    {
        if (!Directory.Exists(folder))
        {
            return [];
        }

        EnumerationOptions options = new() { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.None };
        return new FileSystemEnumerable<string>(folder, (ref FileSystemEntry entry) => entry.ToFullPath(), options)
        {
            ShouldRecursePredicate = (ref FileSystemEntry entry) => !AssetFileTypes.IsIgnoredName(entry.FileName),
            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                !entry.IsDirectory && !AssetFileTypes.IsIgnoredName(entry.FileName)
                && (extension is null || entry.FileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase)),
        };
    }

    private string DescribeReady(AssetIndexStore store)
    {
        string text = $"ready: {Format(store.AssetCount)} assets, {Format(store.ReferenceCount)} references in {Format(store.FileCount)} files, " +
            $"built in {_buildDuration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s";
        if (store.PackageAssetCount > 0)
        {
            text += $"; {Format(store.PackageAssetCount)} package assets named";
        }

        if (store.DuplicateGuidCount > 0)
        {
            text += $"; {Format(store.DuplicateGuidCount)} GUIDs used by more than one .meta";
        }

        return _rebuilding ? text + "; rebuilding" : text;
    }

    private static string Format(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
}
