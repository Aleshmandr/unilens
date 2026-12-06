using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using Unilens.Projects;

namespace Unilens.Workspace;

public sealed partial class ProjectSession
{
    // The SDK suppresses these unification warnings by default; Unity's references produce many of them.
    private static readonly string[] DefaultSuppressions = ["CS1701", "CS1702"];

    /// <summary>
    /// Brings <paramref name="solution"/> from <paramref name="oldModel"/> to <paramref name="newModel"/>: removes,
    /// adds and updates projects, their documents, references, options and analyzers. Documents are compared with what
    /// the solution holds, so files added at run time by Unity's rules are kept when the new model has them too.
    /// Must run under the gate.
    /// </summary>
    private Solution ApplyModel(Solution solution, ProjectModel? oldModel, ProjectModel newModel, CancellationToken cancellationToken)
    {
        Dictionary<string, ProjectSpec> oldSpecs = oldModel?.LoadedProjects.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, ProjectSpec>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, ProjectSpec> newSpecs = newModel.LoadedProjects.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);

        foreach (string removed in _projectIds.Keys.Where(name => !newSpecs.ContainsKey(name)).ToList())
        {
            ProjectId id = _projectIds[removed];
            ImmutableArray<string> paths = [.. solution.GetProject(id)?.Documents.Select(d => d.FilePath).OfType<string>() ?? []];
            solution = solution.RemoveProject(id);
            ForgetDocuments(solution, paths);
            lock (_stateLock)
            {
                _projectIds.Remove(removed);
                _specs.Remove(id);
            }

            _logger.LogInformation("Removed project {Project}", removed);
        }

        Dictionary<string, LoadedText> texts = ReadNewDocuments(solution, newSpecs.Values, cancellationToken);

        foreach (ProjectSpec spec in newSpecs.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_projectIds.TryGetValue(spec.Name, out ProjectId? id))
            {
                id = CreateProjectId(spec.Name);
                solution = solution.AddProject(CreateProjectInfo(id, spec, texts));
                lock (_stateLock)
                {
                    _projectIds[spec.Name] = id;
                    _specs[id] = spec;
                }

                continue;
            }

            ProjectSpec? old = oldSpecs.GetValueOrDefault(spec.Name);
            solution = UpdateProject(solution, id, old, spec, texts);
            lock (_stateLock)
            {
                _specs[id] = spec;
            }
        }

        foreach (ProjectSpec spec in newSpecs.Values)
        {
            solution = UpdateProjectReferences(solution, _projectIds[spec.Name], spec);
        }

        return solution;
    }

    /// <summary>
    /// The id of a project, the same for a name in every session. Roslyn orders projects that do not depend on each other
    /// by their ids (find references walks them in that order), so random ids would make answers differ between daemons.
    /// </summary>
    internal static ProjectId CreateProjectId(string name)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(name.ToUpperInvariant()));
        return ProjectId.CreateFromSerialized(new Guid(hash.AsSpan(0, 16)), name);
    }

    private Dictionary<string, LoadedText> ReadNewDocuments(Solution solution, IEnumerable<ProjectSpec> specs, CancellationToken cancellationToken)
    {
        string[] paths = [.. specs
            .SelectMany(s => s.Documents.Concat(s.AdditionalFiles))
            .Distinct(PathComparer.Instance)
            .Where(path => solution.GetDocumentIdsWithFilePath(path).IsEmpty && !HasAdditionalDocument(solution, path))];
        ConcurrentDictionary<string, LoadedText> texts = new(PathComparer.Instance);
        int completed = 0;
        SetProgress(new LoadProgress("Reading documents", 0, paths.Length));
        Parallel.ForEach(paths, new ParallelOptions { CancellationToken = cancellationToken }, path =>
        {
            if (TextFiles.TryRead(path) is { } text)
            {
                texts[path] = text;
            }

            int done = Interlocked.Increment(ref completed);
            if (done % 200 == 0)
            {
                SetProgress(new LoadProgress("Reading documents", done, paths.Length));
            }
        });
        SetProgress(new LoadProgress("Building the workspace"));
        return new Dictionary<string, LoadedText>(texts, PathComparer.Instance);
    }

    private static bool HasAdditionalDocument(Solution solution, string path) =>
        solution.Projects.Any(p => p.AdditionalDocuments.Any(d => PathComparer.Instance.Equals(d.FilePath, path)));

    private ProjectInfo CreateProjectInfo(ProjectId id, ProjectSpec spec, Dictionary<string, LoadedText> texts)
    {
        List<DocumentInfo> documents = [];
        foreach (string path in spec.Documents)
        {
            if (CreateDocumentInfo(id, path, texts) is { } info)
            {
                documents.Add(info);
            }
        }

        List<DocumentInfo> additional = [];
        foreach (string path in spec.AdditionalFiles)
        {
            if (CreateDocumentInfo(id, path, texts) is { } info)
            {
                additional.Add(info);
            }
        }

        return ProjectInfo.Create(
                id,
                VersionStamp.Create(),
                spec.Name,
                spec.AssemblyName,
                LanguageNames.CSharp,
                filePath: spec.CsprojPath,
                compilationOptions: CreateCompilationOptions(spec),
                parseOptions: CreateParseOptions(spec),
                documents: documents,
                metadataReferences: CreateMetadataReferences(spec),
                analyzerReferences: Analyzers.GetProjectReferences(spec.AnalyzerReferences),
                additionalDocuments: additional)
            .WithAnalyzerConfigDocuments(CreateEditorConfigInfos(id));
    }

    private DocumentInfo? CreateDocumentInfo(ProjectId projectId, string path, Dictionary<string, LoadedText> texts)
    {
        SourceText text;
        if (texts.TryGetValue(path, out LoadedText? loaded))
        {
            text = loaded.Text;
            _documentStamps[path] = loaded.Stamp;
        }
        else if (_documentStamps.ContainsKey(path) && FindLoadedText(_workspace.CurrentSolution, path) is { } existing)
        {
            text = existing;
        }
        else if (TextFiles.TryRead(path) is { } read)
        {
            text = read.Text;
            _documentStamps[path] = read.Stamp;
        }
        else
        {
            return null;
        }

        return DocumentInfo.Create(
            DocumentId.CreateNewId(projectId, path),
            Path.GetFileName(path),
            GetFolders(path),
            SourceCodeKind.Regular,
            TextLoader.From(TextAndVersion.Create(text, VersionStamp.Create(), path)),
            path);
    }

    private static SourceText? FindLoadedText(Solution solution, string path)
    {
        foreach (DocumentId id in solution.GetDocumentIdsWithFilePath(path))
        {
            TextDocument? document = (TextDocument?)solution.GetDocument(id) ?? solution.GetAdditionalDocument(id);
            if (document is not null && document.TryGetText(out SourceText? text))
            {
                return text;
            }
        }

        return null;
    }

    private IReadOnlyList<string> GetFolders(string path)
    {
        string? directory = Path.GetDirectoryName(path);
        if (directory is null || !PathUtilities.IsUnder(directory, RootPath) || directory.Length <= RootPath.Length)
        {
            return [];
        }

        return Path.GetRelativePath(RootPath, directory).Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
    }

    private Solution UpdateProject(Solution solution, ProjectId id, ProjectSpec? old, ProjectSpec spec, Dictionary<string, LoadedText> texts)
    {
        if (old is null || !old.Defines.SequenceEqual(spec.Defines) || old.LangVersion != spec.LangVersion)
        {
            solution = solution.WithProjectParseOptions(id, CreateParseOptions(spec));
        }

        if (old is null || !old.NoWarn.SequenceEqual(spec.NoWarn) || old.AllowUnsafe != spec.AllowUnsafe || old.Nullable != spec.Nullable)
        {
            solution = solution.WithProjectCompilationOptions(id, CreateCompilationOptions(spec));
        }

        if (old is null || old.AssemblyName != spec.AssemblyName)
        {
            solution = solution.WithProjectAssemblyName(id, spec.AssemblyName);
        }

        if (old is null || !old.MetadataReferences.SequenceEqual(spec.MetadataReferences, PathComparer.Instance))
        {
            solution = solution.WithProjectMetadataReferences(id, CreateMetadataReferences(spec));
        }

        if (old is null || !old.AnalyzerReferences.SequenceEqual(spec.AnalyzerReferences, PathComparer.Instance))
        {
            solution = solution.WithProjectAnalyzerReferences(id, Analyzers.GetProjectReferences(spec.AnalyzerReferences));
        }

        Project project = solution.GetProject(id)!;
        HashSet<string> wanted = new(spec.Documents, PathComparer.Instance);
        Dictionary<string, DocumentId> present = new(PathComparer.Instance);
        List<DocumentId> removed = [];
        foreach (Document document in project.Documents)
        {
            if (document.FilePath is { } path && wanted.Contains(path) && present.TryAdd(path, document.Id))
            {
                continue;
            }

            removed.Add(document.Id);
        }

        ImmutableArray<string> removedPaths = [.. removed.Select(d => project.GetDocument(d)!.FilePath).OfType<string>()];
        if (removed.Count > 0)
        {
            solution = solution.RemoveDocuments([.. removed]);
        }

        foreach (string path in spec.Documents.Where(p => !present.ContainsKey(p)))
        {
            if (CreateDocumentInfo(id, path, texts) is { } info)
            {
                solution = solution.AddDocument(info);
            }
        }

        ForgetDocuments(solution, removedPaths);

        Project updated = solution.GetProject(id)!;
        HashSet<string> wantedAdditional = new(spec.AdditionalFiles, PathComparer.Instance);
        List<DocumentId> removedAdditional = [.. updated.AdditionalDocuments
            .Where(d => d.FilePath is null || !wantedAdditional.Contains(d.FilePath))
            .Select(d => d.Id)];
        if (removedAdditional.Count > 0)
        {
            solution = solution.RemoveAdditionalDocuments([.. removedAdditional]);
        }

        HashSet<string> presentAdditional = new(updated.AdditionalDocuments.Select(d => d.FilePath).OfType<string>(), PathComparer.Instance);
        foreach (string path in spec.AdditionalFiles.Where(p => !presentAdditional.Contains(p)))
        {
            if (CreateDocumentInfo(id, path, texts) is { } info)
            {
                solution = solution.AddAdditionalDocument(info);
            }
        }

        return solution;
    }

    private Solution UpdateProjectReferences(Solution solution, ProjectId id, ProjectSpec spec)
    {
        List<ProjectReference> references = [];
        foreach (string name in spec.ProjectReferences)
        {
            if (!_projectIds.TryGetValue(name, out ProjectId? target))
            {
                continue;
            }

            if (DependsOn(solution, target, id))
            {
                _logger.LogWarning("Skipping the reference {Project} -> {Target}: it would create a cycle", spec.Name, name);
                continue;
            }

            references.Add(new ProjectReference(target));
        }

        Project project = solution.GetProject(id)!;
        if (project.ProjectReferences.Select(r => r.ProjectId).ToHashSet().SetEquals(references.Select(r => r.ProjectId)))
        {
            return solution;
        }

        // Clear first, so a reference added below never sees a stale reference back to this project.
        solution = solution.WithProjectReferences(id, []);
        List<ProjectReference> accepted = [];
        foreach (ProjectReference reference in references)
        {
            if (!DependsOn(solution, reference.ProjectId, id))
            {
                accepted.Add(reference);
            }
        }

        return solution.WithProjectReferences(id, accepted);
    }

    private static bool DependsOn(Solution solution, ProjectId from, ProjectId target)
    {
        if (from == target)
        {
            return true;
        }

        HashSet<ProjectId> seen = [];
        Stack<ProjectId> pending = new();
        pending.Push(from);
        while (pending.TryPop(out ProjectId? current))
        {
            if (!seen.Add(current))
            {
                continue;
            }

            foreach (ProjectReference reference in solution.GetProject(current)?.ProjectReferences ?? [])
            {
                if (reference.ProjectId == target)
                {
                    return true;
                }

                pending.Push(reference.ProjectId);
            }
        }

        return false;
    }

    private void ForgetDocuments(Solution solution, IEnumerable<string> paths)
    {
        foreach (string path in paths)
        {
            if (solution.GetDocumentIdsWithFilePath(path).IsEmpty)
            {
                _documentStamps.Remove(path);
            }
        }
    }

    private ImmutableArray<MetadataReference> CreateMetadataReferences(ProjectSpec spec)
    {
        List<MetadataReference> references = [];
        foreach (string path in spec.MetadataReferences)
        {
            if (_metadataReferences.Get(path) is { } reference)
            {
                references.Add(reference);
            }
        }

        references.AddRange(_options.ExtraMetadataReferences);
        return [.. references];
    }

    internal static CSharpParseOptions CreateParseOptions(ProjectSpec spec)
    {
        LanguageVersion version = LanguageVersionFacts.TryParse(spec.LangVersion, out LanguageVersion parsed) ? parsed : LanguageVersion.Default;
        return new CSharpParseOptions(version, DocumentationMode.Parse, SourceCodeKind.Regular, spec.Defines);
    }

    internal static CSharpCompilationOptions CreateCompilationOptions(ProjectSpec spec)
    {
        NullableContextOptions nullable = spec.Nullable?.ToLowerInvariant() switch
        {
            "enable" => NullableContextOptions.Enable,
            "warnings" => NullableContextOptions.Warnings,
            "annotations" => NullableContextOptions.Annotations,
            _ => NullableContextOptions.Disable,
        };
        Dictionary<string, ReportDiagnostic> suppressions = new(StringComparer.OrdinalIgnoreCase);
        foreach (string id in spec.NoWarn.Concat(DefaultSuppressions))
        {
            suppressions[id] = ReportDiagnostic.Suppress;
        }

        return new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                allowUnsafe: spec.AllowUnsafe,
                nullableContextOptions: nullable,
                warningLevel: 4,
                specificDiagnosticOptions: suppressions,
                concurrentBuild: true)
            .WithAssemblyIdentityComparer(DesktopAssemblyIdentityComparer.Default);
    }

    private Solution LoadEditorConfigs(Solution solution, ImmutableArray<string> paths)
    {
        foreach (string path in paths)
        {
            if (TextFiles.TryRead(path) is { } loaded)
            {
                lock (_stateLock)
                {
                    _editorConfigs[path] = loaded.Text;
                    _editorConfigSet = null;
                }

                _modelFileStamps[path] = loaded.Stamp;
            }
        }

        return solution;
    }

    private IEnumerable<DocumentInfo> CreateEditorConfigInfos(ProjectId projectId)
    {
        KeyValuePair<string, SourceText>[] configs;
        lock (_stateLock)
        {
            configs = [.. _editorConfigs];
        }

        return configs.Select(pair => DocumentInfo.Create(
            DocumentId.CreateNewId(projectId, pair.Key),
            Path.GetFileName(pair.Key),
            loader: TextLoader.From(TextAndVersion.Create(pair.Value, VersionStamp.Create(), pair.Key)),
            filePath: pair.Key));
    }

    private void RecordModelFileStamps(ProjectModel model)
    {
        IEnumerable<string> files = model.Projects.Select(p => p.CsprojPath)
            .Concat(model.SkippedProjects.Select(p => p.CsprojPath))
            .Concat(model.AssemblyDefinitions.Select(d => d.Path));
        if (model.SolutionPath is not null)
        {
            files = files.Append(model.SolutionPath);
        }

        foreach (string file in files)
        {
            // The stamp from before the loader read the file, so a write during the load still counts as a change.
            if (model.FileStamps.TryGetValue(file, out FileStamp read))
            {
                _modelFileStamps[file] = read;
            }
            else if (model.FileStamps.IsEmpty && FileStamp.TryGet(file) is { } stamp)
            {
                _modelFileStamps[file] = stamp;
            }
        }
    }
}
