using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Unilens.Projects;

namespace Unilens.Workspace;

/// <summary>
/// The loaded Unity project: a Roslyn workspace built from the <see cref="ProjectModel"/>, kept in step with the disk.
/// Solutions are immutable snapshots that any thread may read; every change to the workspace goes through this type,
/// which serializes them. See docs/architecture.md, "Workspace and changes".
/// </summary>
public sealed partial class ProjectSession : IDisposable
{
    /// <summary>How long a tool waits for the initial load before it answers with the progress.</summary>
    public static readonly TimeSpan DefaultLoadTimeout = TimeSpan.FromSeconds(120);

    /// <summary>The start of <see cref="DescribeMissingCode"/>, by which the edit hook recognizes it.</summary>
    public const string NoCodeMessagePrefix = "Unilens has no C# loaded";

    private const string WorkspaceKind = "Unilens";

    /// <summary>
    /// A batch of at least this many changed paths (a branch switch, a pull) also compares the scripts on disk with the
    /// workspace, so no script is missed or kept whatever events the file system reported for it.
    /// </summary>
    internal const int LargeChangeBatch = 100;

    /// <summary>A sync that adds, removes or changes at least this many documents compiles the projects again (warm-up).</summary>
    internal const int WarmUpAfterDocumentChanges = 20;

    private readonly ProjectSessionOptions _options;
    private readonly IProjectModelLoader _loader;
    private readonly ILogger _logger;
    private readonly UnilensWorkspace _workspace;
    private readonly MetadataReferenceCache _metadataReferences;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _disposed = new();
    // The token of _disposed, kept so it can still be read (cancelled) after Dispose.
    private readonly CancellationToken _lifetime;
    private readonly Lock _stateLock = new();
    // The root with links resolved, to keep writes inside it whatever links lie on a path.
    private readonly string _resolvedRoot;

    private readonly Dictionary<string, ProjectId> _projectIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ProjectId, ProjectSpec> _specs = [];
    private readonly Dictionary<string, FileStamp> _documentStamps = new(PathComparer.Instance);
    private readonly Dictionary<string, FileStamp> _modelFileStamps = new(PathComparer.Instance);
    private readonly Dictionary<string, SourceText> _editorConfigs = new(PathComparer.Instance);
    private AnalyzerConfigSet? _editorConfigSet;
    private UnityAssemblyRules? _rules;
    // Scripts whose assembly (by Unity's rules) has no loaded project, as the files are now; starts as the model's list.
    private readonly HashSet<string> _unassignedSourceFiles = new(PathComparer.Instance);

    private Task? _loadTask;
    private SessionState _state;
    private LoadProgress _progress = new("Not started");
    private string? _failureMessage;
    private DateTimeOffset? _loadStartedAt;
    private TimeSpan? _loadDuration;
    private ProjectModel? _model;
    private WarmUpResult? _warmUp;
    private bool _isWarmingUp;
    private int _warmUpGeneration;
    private CancellationTokenSource? _warmUpCancellation;
    // Counts the changes of the workspace's solution (load, sync, write); the warm-up remembers the one it compiled.
    private long _workspaceVersion;
    private long _warmUpVersion;

    public ProjectSession(ProjectSessionOptions options, ILoggerFactory? loggerFactory = null)
    {
        loggerFactory ??= NullLoggerFactory.Instance;
        _options = options;
        RootPath = PathUtilities.Normalize(options.RootPath);
        _resolvedRoot = PathUtilities.ResolveLinks(RootPath);
        Configuration = options.Configuration;
        _logger = loggerFactory.CreateLogger<ProjectSession>();
        _loader = options.Loader ?? new UnityProjectLoader(loggerFactory.CreateLogger<UnityProjectLoader>());
        _lifetime = _disposed.Token;
        _workspace = new UnilensWorkspace(CreateHostServices());
        _metadataReferences = new MetadataReferenceCache(_logger);
        Analyzers = new AnalyzerCatalog(options.BundledAnalyzersDirectory, Configuration.Analyzers, _logger);
        Watcher = new ProjectFileWatcher(RootPath, _logger);
    }

    /// <summary>The Unity project root: absolute, no trailing separator.</summary>
    public string RootPath { get; }

    /// <summary>Settings from <c>unilens.json</c>.</summary>
    public UnilensConfiguration Configuration { get; }

    /// <summary>The analyzer assemblies of this session.</summary>
    public AnalyzerCatalog Analyzers { get; }

    /// <summary>
    /// The file watcher. Its <see cref="ProjectFileWatcher.Changed"/> event reports every change under <c>Assets/</c>,
    /// <c>Packages/</c>, <c>ProjectSettings/</c>, the root and <c>Library/ScriptAssemblies/</c> (the asset index uses it).
    /// </summary>
    public ProjectFileWatcher Watcher { get; }

    /// <summary>The Roslyn workspace. Read it freely; never change it directly, use <see cref="ApplyChangesAsync"/>.</summary>
    public Microsoft.CodeAnalysis.Workspace Workspace => _workspace;

    /// <summary>The current solution snapshot, without syncing with the disk first.</summary>
    public Solution CurrentSolution => _workspace.CurrentSolution;

    /// <summary>Raised on a background thread after every successful load or reload.</summary>
    public event EventHandler? Loaded;

    /// <summary>The load state.</summary>
    public SessionState State
    {
        get
        {
            lock (_stateLock)
            {
                return _state;
            }
        }
    }

    /// <summary>What the load is doing.</summary>
    public LoadProgress Progress
    {
        get
        {
            lock (_stateLock)
            {
                return _progress;
            }
        }
    }

    /// <summary>Why the load failed, when <see cref="State"/> is <see cref="SessionState.Failed"/>.</summary>
    public string? FailureMessage
    {
        get
        {
            lock (_stateLock)
            {
                return _failureMessage;
            }
        }
    }

    /// <summary>When the current (or last) load started.</summary>
    public DateTimeOffset? LoadStartedAt
    {
        get
        {
            lock (_stateLock)
            {
                return _loadStartedAt;
            }
        }
    }

    /// <summary>How long the last completed load took (without the warm-up).</summary>
    public TimeSpan? LoadDuration
    {
        get
        {
            lock (_stateLock)
            {
                return _loadDuration;
            }
        }
    }

    /// <summary>The model the workspace was last built from.</summary>
    public ProjectModel? Model
    {
        get
        {
            lock (_stateLock)
            {
                return _model;
            }
        }
    }

    /// <summary>
    /// The Unity project root of another git working tree whose project files the model was read from (this project is
    /// a linked worktree without its own), or <c>null</c>.
    /// </summary>
    public string? BorrowedFrom => Model?.Borrowed?.DonorRoot;

    /// <summary>
    /// The <c>Library/PackageCache/</c> folder with the packages' files: the root's, or, while the project files are
    /// borrowed and the root has none, the donor's.
    /// </summary>
    public string PackageCachePath
    {
        get
        {
            string own = Path.Combine(RootPath, "Library", "PackageCache");
            return !Directory.Exists(own) && BorrowedFrom is { } donor && Directory.Exists(Path.Combine(donor, "Library", "PackageCache"))
                ? Path.Combine(donor, "Library", "PackageCache")
                : own;
        }
    }

    /// <summary>The result of the last warm-up, or <c>null</c> while it runs or when it is disabled.</summary>
    public WarmUpResult? WarmUp
    {
        get
        {
            lock (_stateLock)
            {
                return _warmUp;
            }
        }
    }

    /// <summary>Whether the warm-up compilation is running.</summary>
    public bool IsWarmingUp
    {
        get
        {
            lock (_stateLock)
            {
                return _isWarmingUp;
            }
        }
    }

    /// <summary>
    /// Whether files changed after the solution the last warm-up compiled: its errors may be gone and new ones may have
    /// appeared (get_diagnostics compiles the current state). False while there is no warm-up result.
    /// </summary>
    public bool IsWarmUpOutdated
    {
        get
        {
            lock (_stateLock)
            {
                return _warmUp is not null && _warmUpVersion != _workspaceVersion;
            }
        }
    }

    /// <summary>
    /// Scripts under <c>Assets/</c> and <c>Packages/</c> that no loaded project takes, as the files are now: Unity's rules
    /// put them into an assembly the project files do not have. Starts as <see cref="ProjectModel.UnassignedSourceFiles"/>
    /// and follows the file changes. Sorted.
    /// </summary>
    public ImmutableArray<string> UnassignedSourceFiles
    {
        get
        {
            lock (_stateLock)
            {
                return [.. _unassignedSourceFiles.Order(PathComparer.Instance)];
            }
        }
    }

    /// <summary>
    /// How many documents of <paramref name="solution"/> no project file lists: Unity's rules placed them (scripts added
    /// since Unity last wrote the project files). Counted from the current documents, so it follows the file changes.
    /// </summary>
    public int CountDocumentsPlacedByRules(Solution solution)
    {
        ProjectModel? model = Model;
        if (model is null)
        {
            return 0;
        }

        if (model.ListedSourceFiles.Count == 0)
        {
            // A model without the index (a loader that does not record it) only knows the load's placements.
            return model.Projects.Sum(p => p.UnlistedDocuments.Length);
        }

        return solution.Projects
            .SelectMany(p => p.Documents)
            .Count(d => d.FilePath is { } path && !model.ListedSourceFiles.ContainsKey(path));
    }

    /// <summary>
    /// Why a script that exists has no document, or <c>null</c> when there is no known reason: Unity compiles it into an
    /// assembly the project files do not have yet. The answer says how to get it loaded.
    /// </summary>
    public string? DescribeFileNotLoaded(string path)
    {
        string full = ToAbsolutePath(path);
        UnityAssemblyRules? rules;
        lock (_stateLock)
        {
            if (!_unassignedSourceFiles.Contains(full))
            {
                return null;
            }

            rules = _rules;
        }

        string assembly = rules?.GetAssemblyName(full) is { } name ? $" {name}" : string.Empty;
        return $"{ToRelativePath(full)} is not loaded: Unity compiles it into the assembly{assembly}, which the project files do not have yet " +
            "(an assembly definition added or renamed since Unity last wrote them, often after a branch switch). Unity adds it when it " +
            "regenerates them: focus the editor, or use Preferences > External Tools > Regenerate project files; Unilens loads it then.";
    }

    /// <summary>
    /// A note for an answer that found nothing for <paramref name="name"/> while some scripts are not loaded (see
    /// <see cref="UnassignedSourceFiles"/>): names the scripts that may declare it, or says how many are left out.
    /// <c>null</c> when every script is loaded.
    /// </summary>
    public string? DescribeUnloadedScripts(string? name)
    {
        ImmutableArray<string> unassigned = UnassignedSourceFiles;
        if (unassigned.IsEmpty)
        {
            return null;
        }

        string[] segments = string.IsNullOrWhiteSpace(name)
            ? []
            : name.Split(['.', ':', '(', ')', '<', '>', ',', ' '], StringSplitOptions.RemoveEmptyEntries);
        List<string> matches = [.. unassigned.Where(path => segments.Any(segment =>
            string.Equals(Path.GetFileNameWithoutExtension(path), segment, StringComparison.OrdinalIgnoreCase)))];
        if (matches.Count == 0 && segments.Length > 0 && segments[^1].Length >= 3)
        {
            matches = [.. unassigned.Where(path => Path.GetFileNameWithoutExtension(path).Contains(segments[^1], StringComparison.OrdinalIgnoreCase))];
        }

        string files = matches.Count == 0
            ? string.Empty
            : $" Possibly in: {string.Join(", ", matches.Take(3).Select(ToRelativePath))}{(matches.Count > 3 ? $" and {matches.Count - 3} more" : string.Empty)}.";
        return $"{unassigned.Length} scripts are not loaded: Unity compiles them into assemblies the project files do not have yet " +
            $"(workspace_status lists them; Unity adds them when it regenerates the project files).{files}";
    }

    /// <summary>The number of metadata references (assembly files) in the shared cache.</summary>
    public int MetadataReferenceCount => _metadataReferences.Count;

    /// <summary>Starts the initial load in the background; later calls do nothing.</summary>
    public void StartLoading()
    {
        lock (_stateLock)
        {
            if (_loadTask is not null)
            {
                return;
            }

            _state = SessionState.Loading;
            _loadTask = Task.Run(() => LoadAsync(reload: false, _disposed.Token));
        }
    }

    /// <summary>Starts the load if needed and waits up to <paramref name="timeout"/> for it. True when loaded.</summary>
    public async Task<bool> WaitUntilLoadedAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        StartLoading();
        Task loadTask;
        lock (_stateLock)
        {
            loadTask = _loadTask!;
        }

        try
        {
            await loadTask.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // A load cancelled by the shutdown; the state says what is left.
        }

        return State == SessionState.Ready;
    }

    /// <summary>
    /// Waits for the load (up to <paramref name="timeout"/>, default <see cref="DefaultLoadTimeout"/>), then returns the
    /// synchronized solution; when the workspace is not ready, returns a short message with the progress instead.
    /// Every tool starts with this.
    /// </summary>
    public async Task<ReadySolution> GetReadySolutionAsync(
        IEnumerable<string>? paths,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        if (!await WaitUntilLoadedAsync(timeout ?? DefaultLoadTimeout, cancellationToken).ConfigureAwait(false))
        {
            return new ReadySolution(null, DescribeNotReady());
        }

        Solution solution = await GetSynchronizedSolutionAsync(paths, cancellationToken).ConfigureAwait(false);
        return new ReadySolution(solution, null);
    }

    /// <summary>
    /// Applies every change the watcher has seen, refreshes <paramref name="paths"/> (absolute or relative to the root:
    /// files, folders, project files) when their timestamp or size changed, and returns the current solution. Waits for
    /// the initial load first.
    /// </summary>
    public async Task<Solution> GetSynchronizedSolutionAsync(IEnumerable<string>? paths, CancellationToken cancellationToken)
    {
        StartLoading();
        Task loadTask;
        lock (_stateLock)
        {
            loadTask = _loadTask!;
        }

        try
        {
            await loadTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // A load cancelled by the shutdown; the state check below answers.
        }

        if (State != SessionState.Ready)
        {
            return _workspace.CurrentSolution;
        }

        List<string> explicitPaths = paths?.Where(p => !string.IsNullOrWhiteSpace(p)).Select(ToAbsolutePath).ToList() ?? [];
        if (explicitPaths.Count == 0 && IsInStepWithWatcher())
        {
            return _workspace.CurrentSolution;
        }

        // Also when nothing is dirty: another request may be applying the changes it took (a branch switch), and its
        // solution is the one that matches the disk.
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (State == SessionState.Ready && (explicitPaths.Count > 0 || Watcher.HasDirty))
            {
                // A sync that has started finishes even when the request is cancelled: it takes the dirty paths and
                // updates the bookkeeping as it goes, so stopping halfway would lose changes.
                SynchronizeLocked(explicitPaths, _lifetime);
            }

            return _workspace.CurrentSolution;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Applies the changes the watcher has seen, when the workspace is loaded and has any, without waiting for the load.
    /// Waits up to <paramref name="timeout"/> for a sync or write in progress, also one another request started. True
    /// when the workspace matches the disk (or is not loaded); false when the wait ran out and the changes are still
    /// pending.
    /// </summary>
    public async Task<bool> TrySynchronizeAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (State != SessionState.Ready || IsInStepWithWatcher())
        {
            return true;
        }

        if (!await _gate.WaitAsync(timeout, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        try
        {
            if (State == SessionState.Ready && Watcher.HasDirty)
            {
                // As in GetSynchronizedSolutionAsync, a started sync finishes even when the request is cancelled.
                SynchronizeLocked([], _lifetime);
            }

            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Whether the current solution already holds every change the watcher has seen: no path is dirty and no sync or
    /// write holds the gate. A sync takes the dirty paths when it starts and sets its solution only when it ends, so an
    /// empty dirty set alone does not tell. The order of the two checks matters: once the dirty set is seen empty, a
    /// sync that took it either still holds the gate or has set its solution.
    /// </summary>
    private bool IsInStepWithWatcher() => !Watcher.HasDirty && _gate.CurrentCount > 0;

    /// <summary>
    /// Rebuilds the workspace from scratch (project files, documents, references) and waits for it. The reload runs on
    /// the session's lifetime: cancelling <paramref name="cancellationToken"/> only stops the wait, so a cancelled
    /// request never leaves the workspace half loaded.
    /// </summary>
    public async Task ReloadAsync(CancellationToken cancellationToken)
    {
        Task reload;
        lock (_stateLock)
        {
            Task? previous = _loadTask;
            reload = Task.Run(() => ReloadAfterAsync(previous), CancellationToken.None);
            _loadTask = reload;
        }

        await reload.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ReloadAfterAsync(Task? previous)
    {
        if (previous is not null)
        {
            try
            {
                await previous.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Only the shutdown cancels a load; the reload below then ends the same way.
            }
        }

        await LoadAsync(reload: true, _lifetime).ConfigureAwait(false);
    }

    /// <summary>
    /// A path relative to the project root with forward slashes, or the absolute path (forward slashes) outside it, on
    /// every platform. A relative <paramref name="path"/> is taken from the root (see <see cref="PathUtilities.ToFullPath"/>).
    /// </summary>
    public string ToRelativePath(string path)
    {
        string full = PathUtilities.ToFullPath(path, RootPath);
        return PathUtilities.IsUnder(full, RootPath) && full.Length > RootPath.Length
            ? PathUtilities.ToForwardSlashes(Path.GetRelativePath(RootPath, full))
            : PathUtilities.ToForwardSlashes(full);
    }

    /// <summary>
    /// An absolute path for a path relative to the project root (either separator) or an absolute one, which on Windows
    /// may also be spelled as Git Bash or WSL do (<c>/c/Users/…</c>; see <see cref="PathUtilities.ToFullPath"/>).
    /// </summary>
    public string ToAbsolutePath(string path)
    {
        // Windows reads both separators, and a backslash there must not turn \c\x into Git Bash's /c/x.
        string trimmed = path.Trim();
        return PathUtilities.ToFullPath(OperatingSystem.IsWindows() ? trimmed : trimmed.Replace('\\', '/'), RootPath);
    }

    /// <summary>
    /// The documents of a file (absolute or relative path) in <paramref name="solution"/>. A file is usually in one
    /// project; when it is in several, source projects come first. Empty when the file is not loaded.
    /// </summary>
    public ImmutableArray<Document> FindDocuments(Solution solution, string path)
    {
        string full = ToAbsolutePath(path);
        ImmutableArray<DocumentId> ids = solution.GetDocumentIdsWithFilePath(full);
        if (ids.IsEmpty && PathUtilities.IsCaseInsensitive)
        {
            ids = [.. solution.Projects.SelectMany(p => p.Documents)
                .Where(d => string.Equals(d.FilePath, full, StringComparison.OrdinalIgnoreCase))
                .Select(d => d.Id)];
        }

        return [.. ids.Select(solution.GetDocument)
            .OfType<Document>()
            .OrderBy(d => GetProjectKind(d.Project.Id) == ProjectKind.Source ? 0 : 1)
            .ThenBy(d => d.Project.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Whether a Roslyn project is a source or a package project; <c>null</c> for an unknown id.</summary>
    public ProjectKind? GetProjectKind(ProjectId projectId) => GetProjectSpec(projectId)?.Kind;

    /// <summary>The model entry of a Roslyn project; <c>null</c> for an unknown id.</summary>
    public ProjectSpec? GetProjectSpec(ProjectId projectId)
    {
        lock (_stateLock)
        {
            return _specs.GetValueOrDefault(projectId);
        }
    }

    /// <summary>The <c>.editorconfig</c> options that apply to a file (keys in lower case).</summary>
    public IReadOnlyDictionary<string, string> GetEditorConfigOptions(string path)
    {
        lock (_stateLock)
        {
            _editorConfigSet ??= AnalyzerConfigSet.Create(
                _editorConfigs.Select(pair => AnalyzerConfig.Parse(pair.Value, pair.Key)).ToList());
            return _editorConfigSet.GetOptionsForSourcePath(ToAbsolutePath(path)).AnalyzerOptions;
        }
    }

    /// <summary>A one-line description of why the workspace is not ready.</summary>
    public string DescribeNotReady()
    {
        lock (_stateLock)
        {
            string elapsed = _loadStartedAt is { } started ? $" ({(DateTimeOffset.UtcNow - started).TotalSeconds:0} s so far)" : string.Empty;
            return _state switch
            {
                SessionState.Failed => $"Unilens could not load {RootPath}: {_failureMessage}. Fix the cause and call reload_workspace.",
                SessionState.Ready => "The workspace is ready.",
                _ => $"Unilens is still loading {RootPath}: {_progress}{elapsed}. Try again shortly.",
            };
        }
    }

    /// <summary>
    /// Why the loaded workspace has no C# to answer about, starting with <see cref="NoCodeMessagePrefix"/>: it has no
    /// source project, usually because Unity has not generated project files (a fresh clone or a git worktree). Without
    /// this, every symbol tool would answer "not found" as if the code did not exist. <c>null</c> when the workspace has
    /// a source project or is not loaded.
    /// </summary>
    public string? DescribeMissingCode()
    {
        ProjectModel? model;
        lock (_stateLock)
        {
            model = _state == SessionState.Ready ? _model : null;
        }

        if (model is null || model.Projects.Any(p => p.Kind == ProjectKind.Source))
        {
            return null;
        }

        if (model.Borrowed is not null || UnityProjectLoader.HasProjectFiles(RootPath))
        {
            return $"{NoCodeMessagePrefix} for {RootPath}: its project files list no source project (workspace_status shows what was skipped). Use grep and Read for C#.";
        }

        // A worktree reaches here only when no working tree of its repository has project files to borrow.
        bool otherWorkingTrees = !model.ProjectFileFolders.IsEmpty;
        string worktree = otherWorkingTrees ? " nor in any other working tree of this git repository" : string.Empty;
        string where = otherWorkingTrees ? " here or in another working tree" : string.Empty;
        return $"{NoCodeMessagePrefix} for {RootPath}: Unity has not generated the .sln and .csproj files here{worktree} (a fresh clone or a git worktree has none). " +
            $"Use grep and Read for C#, or open the project in Unity{where} (or use Preferences > External Tools > Regenerate project files): " +
            "Unilens loads the files when they appear.";
    }

    /// <summary>
    /// Says that a file a tool was given does not exist, naming the project root when the path was relative to it: an
    /// agent working in a folder above the project may pass a path relative to its own folder.
    /// </summary>
    public string DescribeMissingFile(string path) =>
        Path.IsPathRooted(path.Trim())
            ? $"{ToRelativePath(ToAbsolutePath(path))} does not exist."
            : $"{ToRelativePath(ToAbsolutePath(path))} does not exist in the project root {RootPath} (tool paths are relative to it).";

    public void Dispose()
    {
        // Cancelling the lifetime also cancels the warm-up, whose source is linked to it.
        _disposed.Cancel();
        Watcher.Dispose();
        _workspace.Dispose();
        _disposed.Dispose();
    }

    private async Task LoadAsync(bool reload, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Stopwatch stopwatch = Stopwatch.StartNew();
        Solution loaded;
        long loadedVersion;
        try
        {
            CancellationTokenSource? previousWarmUp;
            lock (_stateLock)
            {
                _state = SessionState.Loading;
                _loadStartedAt = DateTimeOffset.UtcNow;
                _failureMessage = null;
                _warmUp = null;
                previousWarmUp = StopWarmUpLocked();
            }

            CancelWarmUp(previousWarmUp);

            if (_options.WatchFiles)
            {
                Watcher.Start();
            }

            // Changes seen before this point are covered by the full read below.
            Watcher.TakeDirty();
            SetProgress(new LoadProgress("Reading project files"));
            ProjectModel model = _loader.Load(RootPath, Configuration, cancellationToken);

            if (reload)
            {
                _workspace.ClearSolution();
                lock (_stateLock)
                {
                    _projectIds.Clear();
                    _specs.Clear();
                }

                _documentStamps.Clear();
                _modelFileStamps.Clear();
                _editorConfigs.Clear();
            }

            Solution solution = _workspace.CurrentSolution;
            solution = LoadEditorConfigs(solution, model.EditorConfigFiles);
            solution = ApplyModel(solution, null, model, cancellationToken);
            _workspace.SetSolution(solution);
            RecordModelFileStamps(model);
            WatchProjectFileFolders(model);
            _metadataReferences.Retain(model.Projects.SelectMany(p => p.MetadataReferences));
            stopwatch.Stop();
            lock (_stateLock)
            {
                SetModelLocked(model);
                _loadDuration = stopwatch.Elapsed;
                _progress = new LoadProgress("Loaded");
                _state = SessionState.Ready;
                loaded = solution;
                loadedVersion = ++_workspaceVersion;
            }

            _logger.LogInformation(
                "Loaded {Root} in {Seconds:0.0} s: {Projects} projects, {Documents} documents",
                RootPath,
                stopwatch.Elapsed.TotalSeconds,
                solution.ProjectIds.Count,
                _documentStamps.Count);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            SetFailed("the load was cancelled");
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Loading {Root} failed", RootPath);
            SetFailed(exception.Message);
            return;
        }
        finally
        {
            _gate.Release();
        }

        RaiseLoaded();
        if (_options.WarmUp)
        {
            StartWarmUp(loaded, loadedVersion);
        }
    }

    /// <summary>
    /// Makes <paramref name="model"/> the session's model: the assembly rules follow its assembly definitions, and the
    /// scripts it could not place become the unassigned set again. Call under <c>_stateLock</c>.
    /// </summary>
    private void SetModelLocked(ProjectModel model)
    {
        _model = model;
        _rules = new UnityAssemblyRules(RootPath, model.AssemblyDefinitions);
        _unassignedSourceFiles.Clear();
        _unassignedSourceFiles.UnionWith(model.UnassignedSourceFiles);
    }

    private void RaiseLoaded()
    {
        try
        {
            Loaded?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "A Loaded handler failed");
        }
    }

    /// <summary>
    /// Compiles the source projects of <paramref name="solution"/> in the background, replacing a warm-up that still
    /// runs. <paramref name="version"/> is the workspace version of the solution, kept with the result so the status can
    /// tell when the files have changed since.
    /// </summary>
    private void StartWarmUp(Solution solution, long version)
    {
        CancellationTokenSource? previous;
        CancellationTokenSource cancellation;
        int generation;
        lock (_stateLock)
        {
            if (_lifetime.IsCancellationRequested)
            {
                return;
            }

            previous = StopWarmUpLocked();
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
            _warmUpCancellation = cancellation;
            generation = _warmUpGeneration;
            _isWarmingUp = true;
        }

        CancelWarmUp(previous);
        _ = Task.Run(() => WarmUpAsync(solution, version, generation, cancellation), CancellationToken.None);
    }

    /// <summary>
    /// Makes the running warm-up, if any, obsolete (its result is dropped) and returns its cancellation source, which the
    /// caller cancels outside the lock: cancellation callbacks may run synchronously.
    /// </summary>
    private CancellationTokenSource? StopWarmUpLocked()
    {
        CancellationTokenSource? previous = _warmUpCancellation;
        _warmUpCancellation = null;
        _warmUpGeneration++;
        _isWarmingUp = false;
        return previous;
    }

    private static void CancelWarmUp(CancellationTokenSource? cancellation)
    {
        try
        {
            cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The warm-up ended and disposed its source in the meantime: nothing is left to stop.
        }
    }

    private async Task WarmUpAsync(Solution solution, long version, int generation, CancellationTokenSource cancellation)
    {
        CancellationToken cancellationToken = cancellation.Token;
        Stopwatch stopwatch = Stopwatch.StartNew();
        try
        {
            Project[] projects = [.. solution.Projects.Where(p => GetProjectKind(p.Id) == ProjectKind.Source)];
            ProjectDiagnosticSummary[] summaries = await Task.WhenAll(projects.Select(project => Task.Run(
                async () =>
                {
                    Compilation? compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
                    if (compilation is null)
                    {
                        return new ProjectDiagnosticSummary(project.Name, 0, 0, []);
                    }

                    ImmutableArray<Diagnostic> diagnostics = compilation.GetDiagnostics(cancellationToken);
                    Diagnostic[] errors = [.. diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)];
                    return new ProjectDiagnosticSummary(
                        project.Name,
                        errors.Length,
                        diagnostics.Count(d => d.Severity == DiagnosticSeverity.Warning),
                        [.. errors.Take(5).Select(FormatDiagnostic)]);
                },
                cancellationToken))).ConfigureAwait(false);
            stopwatch.Stop();
            lock (_stateLock)
            {
                if (generation == _warmUpGeneration)
                {
                    _warmUp = new WarmUpResult(stopwatch.Elapsed, [.. summaries.OrderBy(s => s.ProjectName, StringComparer.OrdinalIgnoreCase)]);
                    _warmUpVersion = version;
                }
            }

            _logger.LogInformation(
                "Warm-up compiled {Count} source projects in {Seconds:0.0} s, {Errors} errors",
                projects.Length,
                stopwatch.Elapsed.TotalSeconds,
                summaries.Sum(s => s.ErrorCount));
        }
        catch (OperationCanceledException)
        {
            // The session is shutting down, or a newer warm-up replaced this one.
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Warm-up failed");
        }
        finally
        {
            lock (_stateLock)
            {
                if (generation == _warmUpGeneration)
                {
                    _isWarmingUp = false;
                    _warmUpCancellation = null;
                }
            }

            cancellation.Dispose();
        }
    }

    private string FormatDiagnostic(Diagnostic diagnostic)
    {
        FileLinePositionSpan span = diagnostic.Location.GetMappedLineSpan();
        string location = span.IsValid && !string.IsNullOrEmpty(span.Path)
            ? $"{ToRelativePath(span.Path)}:{span.StartLinePosition.Line + 1}:{span.StartLinePosition.Character + 1}: "
            : string.Empty;
        return $"{location}{diagnostic.Id} {diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}";
    }

    private void SetProgress(LoadProgress progress)
    {
        lock (_stateLock)
        {
            _progress = progress;
        }
    }

    private void SetFailed(string message)
    {
        lock (_stateLock)
        {
            _state = SessionState.Failed;
            _failureMessage = message;
            _progress = new LoadProgress("Failed");
        }
    }

    private static MefHostServices CreateHostServices()
    {
        List<Assembly> assemblies = [.. MefHostServices.DefaultAssemblies];
        // Feature services that need the Features layer (code fixes, refactorings) get it when the package is present.
        foreach (string name in new[] { "Microsoft.CodeAnalysis.Features", "Microsoft.CodeAnalysis.CSharp.Features" })
        {
            try
            {
                assemblies.Add(Assembly.Load(name));
            }
            catch (Exception exception) when (exception is FileNotFoundException or FileLoadException or BadImageFormatException)
            {
                // Not referenced: the default workspace services are enough.
            }
        }

        return MefHostServices.Create(assemblies.Distinct());
    }

    /// <summary>
    /// A workspace like <see cref="AdhocWorkspace"/> (which is sealed) that also lets the session replace its solution
    /// directly. <see cref="Microsoft.CodeAnalysis.Workspace.TryApplyChanges(Solution)"/> accepts every kind of change.
    /// </summary>
    private sealed class UnilensWorkspace : Microsoft.CodeAnalysis.Workspace
    {
        public UnilensWorkspace(MefHostServices host)
            : base(host, WorkspaceKind)
        {
        }

        public override bool CanApplyChange(ApplyChangesKind feature) => true;

        public void SetSolution(Solution solution) => SetCurrentSolution(solution);

        public new void ClearSolution() => base.ClearSolution();
    }
}
