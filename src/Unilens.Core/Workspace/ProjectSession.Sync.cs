using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using Unilens.Projects;

namespace Unilens.Workspace;

public sealed partial class ProjectSession
{
    /// <summary>
    /// Applies the watcher's dirty paths and <paramref name="explicitPaths"/> to the workspace. Every path is checked
    /// against the disk (timestamp, size, then content), so repeated or echoed events are no-ops. Must run under the gate.
    /// The sync is all or nothing: when it fails, the bookkeeping is put back and the paths it took are marked dirty
    /// again, so the next request retries them.
    /// </summary>
    private void SynchronizeLocked(IReadOnlyCollection<string> explicitPaths, CancellationToken cancellationToken)
    {
        Watcher.SetProjectFileFolders(_model!.ProjectFileFolders, _model.Borrowed?.DonorRoot);
        IReadOnlyList<string> newlyWatched = _options.WatchFiles ? Watcher.Start() : [];
        DirtyPaths dirty = Watcher.TakeDirty();
        List<string> requested = [.. explicitPaths.Where(IsSyncablePath)];
        SyncSnapshot snapshot = TakeSnapshot();
        try
        {
            SynchronizeCore(dirty, requested, newlyWatched, cancellationToken);
        }
        catch (Exception exception)
        {
            RestoreSnapshot(snapshot);
            if (dirty.Overflow)
            {
                Watcher.MarkOverflow();
            }

            foreach (string path in dirty.Paths.Concat(requested))
            {
                Watcher.MarkDirty(path);
            }

            if (exception is OperationCanceledException)
            {
                // Only the shutdown cancels a sync.
                throw;
            }

            _logger.LogError(exception, "Applying file changes failed; the workspace is unchanged and they are retried on the next request");
        }
    }

    private SyncSnapshot TakeSnapshot()
    {
        lock (_stateLock)
        {
            return new SyncSnapshot(
                new Dictionary<string, FileStamp>(_documentStamps, PathComparer.Instance),
                new Dictionary<string, FileStamp>(_modelFileStamps, PathComparer.Instance),
                new Dictionary<string, SourceText>(_editorConfigs, PathComparer.Instance),
                new Dictionary<string, ProjectId>(_projectIds, StringComparer.OrdinalIgnoreCase),
                new Dictionary<ProjectId, ProjectSpec>(_specs),
                _model,
                _rules,
                new HashSet<string>(_unassignedSourceFiles, PathComparer.Instance));
        }
    }

    private void RestoreSnapshot(SyncSnapshot snapshot)
    {
        lock (_stateLock)
        {
            Replace(_documentStamps, snapshot.DocumentStamps);
            Replace(_modelFileStamps, snapshot.ModelFileStamps);
            Replace(_editorConfigs, snapshot.EditorConfigs);
            Replace(_projectIds, snapshot.ProjectIds);
            Replace(_specs, snapshot.Specs);
            _editorConfigSet = null;
            _model = snapshot.Model;
            _rules = snapshot.Rules;
            _unassignedSourceFiles.Clear();
            _unassignedSourceFiles.UnionWith(snapshot.UnassignedSourceFiles);
        }
    }

    private static void Replace<TKey, TValue>(Dictionary<TKey, TValue> target, Dictionary<TKey, TValue> source)
        where TKey : notnull
    {
        target.Clear();
        foreach (KeyValuePair<TKey, TValue> pair in source)
        {
            target[pair.Key] = pair.Value;
        }
    }

    private void SynchronizeCore(DirtyPaths dirty, List<string> requested, IReadOnlyList<string> newlyWatched, CancellationToken cancellationToken)
    {
        HashSet<string> paths = new(dirty.Paths, PathComparer.Instance);
        paths.UnionWith(requested);
        Solution solution = _workspace.CurrentSolution;
        Solution original = solution;
        ProjectModel model = _model!;

        if (dirty.Overflow)
        {
            _logger.LogInformation("File events were lost; rescanning {Root}", RootPath);
            AddRescanPaths(paths);
            paths.UnionWith(model.Projects.SelectMany(p => p.MetadataReferences));
        }
        else if (paths.Count >= LargeChangeBatch)
        {
            // A branch switch or a pull rewrites folders at once, and the events of such a batch name folders as often
            // as files: comparing every script and assembly definition with the disk finds what the events left out.
            _logger.LogInformation("{Count} paths changed at once; comparing the scripts on disk with the workspace", paths.Count);
            AddRescanPaths(paths);
        }

        foreach (string folder in newlyWatched.Where(f => Watcher.IsScriptAssembliesFolder(f) && Directory.Exists(f)))
        {
            // Assemblies Unity wrote before the folder was watched produced no events.
            paths.UnionWith(Directory.EnumerateFiles(folder, "*.dll").Select(PathUtilities.Normalize));
        }

        bool reloadModel = dirty.Overflow;
        List<string> assemblies = [];
        List<string> editorConfigs = [];
        List<string> others = [];
        Dictionary<string, ImmutableArray<string>> folderSources = new(PathComparer.Instance);
        foreach (string path in paths)
        {
            string name = Path.GetFileName(path);
            if (IsModelFile(path))
            {
                reloadModel |= HasModelFileChanged(path);
            }
            else if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                assemblies.Add(path);
            }
            else if (string.Equals(name, EditorConfigFiles.FileName, StringComparison.OrdinalIgnoreCase))
            {
                editorConfigs.Add(path);
            }
            else if (string.Equals(name, UnilensConfiguration.FileName, StringComparison.OrdinalIgnoreCase)
                && PathUtilities.IsUnder(path, RootPath) && string.Equals(Path.GetDirectoryName(path), RootPath, PathUtilities.Comparison))
            {
                _logger.LogWarning("{File} changed; restart the daemon (unilens stop) to apply it", UnilensConfiguration.FileName);
            }
            else
            {
                others.Add(path);
                reloadModel |= CarriesAssemblyDefinitions(path, folderSources);
            }
        }

        reloadModel |= assemblies.Any(BecomesPackageAssembly);
        // A referenced assembly that was missing at the load (Library deleted, a fresh clone) and exists now.
        reloadModel |= assemblies.Any(p => model.MissingReferences.Contains(p, PathComparer.Instance) && File.Exists(p));
        if (reloadModel)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ProjectModel newModel = _loader.Load(RootPath, Configuration, cancellationToken);
            solution = ApplyModel(solution, model, newModel, cancellationToken);
            // Keep the stamps of the loaded editorconfigs: RefreshEditorConfigs compares the disk with them, so an
            // editorconfig changed in the same batch is still applied.
            foreach (string file in _modelFileStamps.Keys.Where(p => !_editorConfigs.ContainsKey(p)).ToList())
            {
                _modelFileStamps.Remove(file);
            }

            RecordModelFileStamps(newModel);
            if (model.Borrowed?.DonorRoot != newModel.Borrowed?.DonorRoot)
            {
                _logger.LogInformation(
                    "Project files now come from {Source}",
                    newModel.Borrowed is { } borrowed ? borrowed.DonorRoot : HasOwnProjectFiles() ? RootPath : "nowhere");
            }

            model = newModel;
            lock (_stateLock)
            {
                SetModelLocked(newModel);
            }

            WatchProjectFileFolders(newModel);
            editorConfigs.AddRange(newModel.EditorConfigFiles);
            _logger.LogInformation("Project files changed; applied the new model");
        }

        solution = RefreshAssemblies(solution, model, assemblies, dirty.Overflow);
        solution = RefreshEditorConfigs(solution, editorConfigs.Concat(dirty.Overflow ? _editorConfigs.Keys.ToList() : []));
        foreach (string path in others)
        {
            cancellationToken.ThrowIfCancellationRequested();
            solution = RefreshPath(solution, path, folderSources);
        }

        if (reloadModel)
        {
            _metadataReferences.Retain(model.Projects.SelectMany(p => p.MetadataReferences));
        }

        if (ReferenceEquals(solution, original))
        {
            return;
        }

        _workspace.SetSolution(solution);
        long version;
        lock (_stateLock)
        {
            version = ++_workspaceVersion;
        }

        // After a branch switch the warm-up's errors describe the old files; compile again so the status stays true.
        if (_options.WarmUp && (reloadModel || CountChangedDocuments(original, solution) >= WarmUpAfterDocumentChanges))
        {
            StartWarmUp(solution, version);
        }
    }

    /// <summary>
    /// Adds every path a full comparison with the disk needs: the scripts and assembly definitions in the scanned
    /// folders, the documents and model files the workspace knows, and the scripts it could not place.
    /// </summary>
    private void AddRescanPaths(HashSet<string> paths)
    {
        ProjectFileScan scan = ProjectFileScanner.Scan(RootPath);
        paths.UnionWith(scan.SourceFiles);
        paths.UnionWith(scan.AssemblyDefinitions);
        paths.UnionWith(_documentStamps.Keys);
        paths.UnionWith(_modelFileStamps.Keys);
        lock (_stateLock)
        {
            paths.UnionWith(_unassignedSourceFiles);
        }
    }

    /// <summary>How many documents a sync added, removed or changed, counting those of added and removed projects.</summary>
    private static int CountChangedDocuments(Solution before, Solution after)
    {
        SolutionChanges changes = after.GetChanges(before);
        int count = changes.GetAddedProjects().Sum(p => p.DocumentIds.Count) + changes.GetRemovedProjects().Sum(p => p.DocumentIds.Count);
        foreach (ProjectChanges project in changes.GetProjectChanges())
        {
            count += project.GetAddedDocuments().Count() + project.GetRemovedDocuments().Count() + project.GetChangedDocuments().Count();
        }

        return count;
    }

    /// <summary>
    /// Whether a request may sync a path: anything under the root, or a document of the workspace outside it (a local
    /// package). Folders are walked only under the scanned folders (see <see cref="RefreshPath"/>).
    /// </summary>
    private bool IsSyncablePath(string path) => PathUtilities.IsUnder(path, RootPath) || _documentStamps.ContainsKey(path);

    /// <summary>Whether a path lies in a folder Unity imports scripts from (<c>Assets/</c>, <c>Packages/</c>), not in an ignored one.</summary>
    private bool IsInScannedFolder(string path)
    {
        if (!ProjectFileScanner.ScannedFolders.Any(folder => PathUtilities.IsUnder(path, Path.Combine(RootPath, folder))))
        {
            return false;
        }

        return !ProjectFileScanner.IsIgnoredName(Path.GetFileName(path)) && !GetFolders(path).Any(ProjectFileScanner.IsIgnoredName);
    }

    /// <summary>
    /// Whether a changed folder brings or takes away assembly definitions: a folder moved, copied or deleted as a whole
    /// is one event for the folder, never one for the <c>.asmdef</c> in it. Records the scripts of an existing folder
    /// for <see cref="RefreshPath"/>.
    /// </summary>
    private bool CarriesAssemblyDefinitions(string path, Dictionary<string, ImmutableArray<string>> folderSources)
    {
        if (Directory.Exists(path))
        {
            if (!IsInScannedFolder(path))
            {
                return false;
            }

            ProjectFileScan scan = ProjectFileScanner.ScanFolder(path);
            folderSources[path] = scan.SourceFiles;
            return scan.AssemblyDefinitions.Any(HasModelFileChanged);
        }

        return !File.Exists(path)
            && _modelFileStamps.Keys.Any(known => IsAssemblyDefinition(known) && !PathComparer.Instance.Equals(known, path) && PathUtilities.IsUnder(known, path));
    }

    private static bool IsAssemblyDefinition(string path)
    {
        string extension = Path.GetExtension(path);
        return extension.Equals(".asmdef", StringComparison.OrdinalIgnoreCase) || extension.Equals(".asmref", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsModelFile(string path)
    {
        if (IsAssemblyDefinition(path))
        {
            // Unity reads assembly definitions only from the scanned folders; one elsewhere (a package in
            // Library/PackageCache/) is not part of the model and must not reload it.
            return IsInScannedFolder(path);
        }

        string extension = Path.GetExtension(path);
        if (!extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".sln", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // The root's own project files, or those of the working tree a git worktree borrows them from.
        string? folder = Path.GetDirectoryName(path);
        return string.Equals(folder, RootPath, PathUtilities.Comparison)
            || (folder is not null && _model!.ProjectFileFolders.Contains(folder, PathComparer.Instance));
    }

    private bool HasOwnProjectFiles() => UnityProjectLoader.HasProjectFiles(RootPath);

    /// <summary>
    /// Points the watcher at the folders whose project files <paramref name="model"/> depends on besides the root. A
    /// borrowed project file written before its folder was watched produced no event, so those of a folder watched only
    /// now are checked at the next sync, and so are the assemblies of a <c>Library/ScriptAssemblies/</c> folder watched
    /// only now (Unity may have deleted and written it again while the model was being read).
    /// </summary>
    private void WatchProjectFileFolders(ProjectModel model)
    {
        Watcher.SetProjectFileFolders(model.ProjectFileFolders, model.Borrowed?.DonorRoot);
        if (!_options.WatchFiles)
        {
            return;
        }

        IReadOnlyList<string> added = Watcher.Start();
        foreach (string file in model.FileStamps.Keys.Where(file => added.Contains(Path.GetDirectoryName(file) ?? string.Empty, PathComparer.Instance)))
        {
            Watcher.MarkDirty(file);
        }

        foreach (string folder in added.Where(f => Watcher.IsScriptAssembliesFolder(f) && Directory.Exists(f)))
        {
            try
            {
                foreach (string assembly in Directory.EnumerateFiles(folder, "*.dll"))
                {
                    Watcher.MarkDirty(PathUtilities.Normalize(assembly));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The load must not fail on a folder Unity is rewriting: the next sync rescans.
                Watcher.MarkOverflow();
            }
        }
    }

    private bool HasModelFileChanged(string path)
    {
        FileStamp? stamp = FileStamp.TryGet(path);
        if (_modelFileStamps.TryGetValue(path, out FileStamp known))
        {
            return stamp != known;
        }

        // A file the model has not seen (a new project file, solution or assembly definition) changes the model.
        return stamp is not null;
    }

    /// <summary>
    /// Whether a compiled assembly that appeared changes how a package loads: from sources to the assembly, or, for a git
    /// worktree that borrows project files, from the donor's assembly to the worktree's own.
    /// </summary>
    private bool BecomesPackageAssembly(string path)
    {
        string? folder = Path.GetDirectoryName(path);
        bool own = string.Equals(folder, Path.Combine(RootPath, "Library", "ScriptAssemblies"), PathUtilities.Comparison);
        bool donor = _model!.Borrowed is { } borrowed
            && string.Equals(folder, Path.Combine(borrowed.DonorRoot, "Library", "ScriptAssemblies"), PathUtilities.Comparison);
        if ((!own && !donor) || Configuration.Packages.LoadAsSource || !File.Exists(path))
        {
            return false;
        }

        string assemblyName = Path.GetFileNameWithoutExtension(path);
        return _model.Projects.Any(p => p.Kind == ProjectKind.Package
            && string.Equals(p.AssemblyName, assemblyName, StringComparison.Ordinal)
            && (p.LoadMode == ProjectLoadMode.Sources || (own && !PathComparer.Instance.Equals(p.AssemblyPath, path))));
    }

    private Solution RefreshAssemblies(Solution solution, ProjectModel model, List<string> assemblies, bool all)
    {
        HashSet<string> changed = new(assemblies.Where(_metadataReferences.IsStale), PathComparer.Instance);
        if (all)
        {
            changed.UnionWith(model.Projects.SelectMany(p => p.MetadataReferences).Where(_metadataReferences.IsStale));
        }

        if (changed.Count == 0)
        {
            return solution;
        }

        foreach (ProjectSpec spec in model.LoadedProjects.Where(p => p.MetadataReferences.Any(changed.Contains)))
        {
            if (_projectIds.TryGetValue(spec.Name, out ProjectId? id))
            {
                solution = solution.WithProjectMetadataReferences(id, CreateMetadataReferences(spec));
                _logger.LogInformation("Updated assembly references of {Project}", spec.Name);
            }
        }

        return solution;
    }

    private Solution RefreshEditorConfigs(Solution solution, IEnumerable<string> paths)
    {
        foreach (string path in paths.Distinct(PathComparer.Instance).ToList())
        {
            bool known;
            lock (_stateLock)
            {
                known = _editorConfigs.ContainsKey(path);
            }

            LoadedText? loaded = TextFiles.TryRead(path);
            if (loaded is null)
            {
                if (known)
                {
                    solution = solution.RemoveAnalyzerConfigDocuments([.. AnalyzerConfigIds(solution, path)]);
                    lock (_stateLock)
                    {
                        _editorConfigs.Remove(path);
                        _editorConfigSet = null;
                    }

                    _modelFileStamps.Remove(path);
                }

                continue;
            }

            if (known && _modelFileStamps.TryGetValue(path, out FileStamp stamp) && stamp == loaded.Stamp)
            {
                continue;
            }

            lock (_stateLock)
            {
                _editorConfigs[path] = loaded.Text;
                _editorConfigSet = null;
            }

            _modelFileStamps[path] = loaded.Stamp;
            if (known)
            {
                foreach (DocumentId id in AnalyzerConfigIds(solution, path))
                {
                    solution = solution.WithAnalyzerConfigDocumentText(id, loaded.Text);
                }
            }
            else
            {
                foreach (ProjectId projectId in _projectIds.Values)
                {
                    solution = solution.AddAnalyzerConfigDocument(
                        DocumentId.CreateNewId(projectId, path),
                        Path.GetFileName(path),
                        loaded.Text,
                        filePath: path);
                }
            }

            _logger.LogInformation("Applied {Path}", ToRelativePath(path));
        }

        return solution;
    }

    private static IEnumerable<DocumentId> AnalyzerConfigIds(Solution solution, string path) =>
        solution.Projects.SelectMany(p => p.AnalyzerConfigDocuments)
            .Where(d => PathComparer.Instance.Equals(d.FilePath, path))
            .Select(d => d.Id);

    /// <summary>
    /// Applies a created, changed or deleted <c>.cs</c> file or folder. A folder is walked only when it is in a scanned
    /// folder (<paramref name="folderSources"/> holds its scripts), so a path such as the root, <c>Library/</c> or a
    /// folder outside the project never walks a large tree while the gate is held.
    /// </summary>
    private Solution RefreshPath(Solution solution, string path, Dictionary<string, ImmutableArray<string>> folderSources)
    {
        if (File.Exists(path))
        {
            return path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ? RefreshSourceFile(solution, path) : solution;
        }

        if (Directory.Exists(path))
        {
            foreach (string file in folderSources.GetValueOrDefault(path, []))
            {
                solution = RefreshSourceFile(solution, file);
            }

            return solution;
        }

        List<string> removed = [.. _documentStamps.Keys.Where(p => PathUtilities.IsUnder(p, path))];
        foreach (string removedPath in removed)
        {
            ImmutableArray<DocumentId> ids = solution.GetDocumentIdsWithFilePath(removedPath);
            if (!ids.IsEmpty)
            {
                solution = solution.RemoveDocuments(ids);
            }

            _documentStamps.Remove(removedPath);
        }

        lock (_stateLock)
        {
            _unassignedSourceFiles.RemoveWhere(p => PathUtilities.IsUnder(p, path));
        }

        return solution;
    }

    private Solution RefreshSourceFile(Solution solution, string path)
    {
        ImmutableArray<DocumentId> ids = solution.GetDocumentIdsWithFilePath(path);
        if (ids.IsEmpty)
        {
            return AddUnlistedFile(solution, path);
        }

        FileStamp? stamp = FileStamp.TryGet(path);
        if (stamp is not null && _documentStamps.TryGetValue(path, out FileStamp known) && known == stamp.Value)
        {
            return solution;
        }

        LoadedText? loaded = TextFiles.TryRead(path);
        if (loaded is null)
        {
            Watcher.MarkDirty(path);
            return solution;
        }

        _documentStamps[path] = loaded.Stamp;
        Document? document = solution.GetDocument(ids[0]);
        if (document is not null && document.TryGetText(out SourceText? current) && current.ContentEquals(loaded.Text))
        {
            return solution;
        }

        return solution.WithDocumentText(ids, loaded.Text, PreservationMode.PreserveIdentity);
    }

    /// <summary>
    /// Adds a script the workspace does not have. One a project file lists goes into the loaded projects that list it, as
    /// at a load (it was missing then, or came back with a branch switch); any other is placed by Unity's rules, and one
    /// whose assembly has no loaded project is remembered as not loaded.
    /// </summary>
    private Solution AddUnlistedFile(Solution solution, string path)
    {
        if (ProjectFileScanner.IsIgnoredName(Path.GetFileName(path))
            || GetFolders(path).Any(ProjectFileScanner.IsIgnoredName))
        {
            return solution;
        }

        ProjectModel model = _model!;
        List<(ProjectId Id, string Name)> targets = [];
        if (model.ListedSourceFiles.TryGetValue(path, out ImmutableArray<string> listedBy))
        {
            foreach (string name in listedBy)
            {
                if (_projectIds.TryGetValue(name, out ProjectId? listedId))
                {
                    targets.Add((listedId, name));
                }
            }

            if (targets.Count == 0)
            {
                // Listed only by projects that are not loaded (skipped, or packages as assemblies): left out, as at a load.
                _logger.LogDebug("{Path}: listed only by projects that are not loaded", path);
                return solution;
            }
        }
        else
        {
            string? assemblyName = _rules?.GetAssemblyName(path);
            ProjectSpec? spec = assemblyName is null ? null : model.FindProjectByAssemblyName(assemblyName);
            if (spec is null || !spec.IsLoadedFromSources || !_projectIds.TryGetValue(spec.Name, out ProjectId? projectId))
            {
                _logger.LogDebug("{Path}: no loaded project for assembly {Assembly}", path, assemblyName ?? "(none)");
                if (assemblyName is not null && IsInScannedFolder(path))
                {
                    // Unity compiles it, into an assembly the project files do not have.
                    lock (_stateLock)
                    {
                        _unassignedSourceFiles.Add(path);
                    }
                }

                return solution;
            }

            targets.Add((projectId, spec.Name));
        }

        LoadedText? loaded = TextFiles.TryRead(path);
        if (loaded is null)
        {
            Watcher.MarkDirty(path);
            return solution;
        }

        _documentStamps[path] = loaded.Stamp;
        lock (_stateLock)
        {
            _unassignedSourceFiles.Remove(path);
        }

        foreach ((ProjectId targetId, string name) in targets)
        {
            _logger.LogInformation("Added {Path} to {Project}", ToRelativePath(path), name);
            solution = solution.AddDocument(DocumentInfo.Create(
                DocumentId.CreateNewId(targetId, path),
                Path.GetFileName(path),
                GetFolders(path),
                SourceCodeKind.Regular,
                TextLoader.From(TextAndVersion.Create(loaded.Text, VersionStamp.Create(), path)),
                path));
        }

        return solution;
    }

    /// <summary>The bookkeeping a sync changes, kept to put it back when the sync fails.</summary>
    private sealed record SyncSnapshot(
        Dictionary<string, FileStamp> DocumentStamps,
        Dictionary<string, FileStamp> ModelFileStamps,
        Dictionary<string, SourceText> EditorConfigs,
        Dictionary<string, ProjectId> ProjectIds,
        Dictionary<ProjectId, ProjectSpec> Specs,
        ProjectModel? Model,
        UnityAssemblyRules? Rules,
        HashSet<string> UnassignedSourceFiles);
}
