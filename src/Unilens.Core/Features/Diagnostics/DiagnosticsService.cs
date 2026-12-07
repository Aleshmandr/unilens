using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Unilens.Output;
using Unilens.Projects;
using Unilens.Workspace;

namespace Unilens.Features.Diagnostics;

/// <summary>
/// Compiler and analyzer diagnostics of files, projects or the whole solution, as compact text for an agent. For a file
/// it can also check the files that depend on it: only when the file's public surface (what other files compile
/// against) changed since the last check, and only the files that use a changed name, within a time budget.
/// </summary>
public sealed class DiagnosticsService
{
    private const int MaxMessageLength = 300;

    private readonly ProjectSession _session;
    private readonly DiagnosticCollector _collector;
    private readonly DependentsChecker _dependents = new();

    // Per file, what its last dependents check saw: the baseline of the next one.
    private readonly ConcurrentDictionary<string, DependentsState> _states = new(PathComparer.Instance);

    public DiagnosticsService(ProjectSession session, ILogger<DiagnosticsService>? logger = null)
    {
        _session = session;
        _collector = new DiagnosticCollector((ILogger?)logger ?? NullLogger.Instance);
    }

    /// <summary>Answers a request on <paramref name="solution"/>.</summary>
    /// <param name="request">What to check.</param>
    /// <param name="previous">
    /// The session's solution before it was synchronized for this request, or <c>null</c>. When a file changed on disk
    /// since then, it still holds the old text, which is the baseline of the dependents check if this service has none.
    /// </param>
    /// <param name="solution">The synchronized solution.</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    public async Task<string> GetDiagnosticsAsync(DiagnosticsRequest request, Solution? previous, Solution solution, CancellationToken cancellationToken)
    {
        Stopwatch clock = Stopwatch.StartNew();
        if (!request.ChangesSymbols)
        {
            return request.Scope == DiagnosticsScope.File
                ? await GetFileDiagnosticsAsync(request, previous, solution, clock, cancellationToken).ConfigureAwait(false)
                : await GetProjectDiagnosticsAsync(request, solution, clock, cancellationToken).ConfigureAwait(false);
        }

        // A misspelt symbol to leave out would otherwise go unnoticed: the answer looks the same.
        string[] notDefined = [.. request.UndefinedSymbols.Where(symbol => !solution.Projects.Any(
            project => project.ParseOptions is CSharpParseOptions options && options.PreprocessorSymbolNames.Contains(symbol, StringComparer.Ordinal)))];
        solution = WithSymbols(solution, request);
        string answer = request.Scope == DiagnosticsScope.File
            ? await GetFileDiagnosticsAsync(request, previous, solution, clock, cancellationToken).ConfigureAwait(false)
            : await GetProjectDiagnosticsAsync(request, solution, clock, cancellationToken).ConfigureAwait(false);
        return notDefined.Length == 0
            ? answer
            : $"{answer}\nNo project defines {string.Join(", ", notDefined)}: leaving {(notDefined.Length == 1 ? "it" : "them")} out changes nothing.";
    }

    /// <summary>
    /// A copy of <paramref name="solution"/> whose projects all have the symbols of the request, as when Unity compiles for
    /// another build target; the session's solution keeps the projects' own. Only the projects a request compiles are
    /// parsed and compiled again. Assemblies Unity compiled, such as packages read from theirs, stay as they are.
    /// </summary>
    private static Solution WithSymbols(Solution solution, DiagnosticsRequest request)
    {
        foreach (Project project in solution.Projects)
        {
            if (project.ParseOptions is CSharpParseOptions options)
            {
                IEnumerable<string> symbols = options.PreprocessorSymbolNames
                    .Except(request.UndefinedSymbols, StringComparer.Ordinal)
                    .Union(request.DefinedSymbols, StringComparer.Ordinal);
                solution = solution.WithProjectParseOptions(project.Id, options.WithPreprocessorSymbols(symbols));
            }
        }

        return solution;
    }

    private async Task<string> GetFileDiagnosticsAsync(
        DiagnosticsRequest request,
        Solution? previous,
        Solution solution,
        Stopwatch clock,
        CancellationToken cancellationToken)
    {
        List<FileTarget> targets = [];
        List<string> notFound = [];
        List<string> notLoaded = [];
        foreach (string file in request.Files)
        {
            string path = _session.ToAbsolutePath(file);
            ImmutableArray<Document> documents = _session.FindDocuments(solution, path);
            if (request.Project is { } projectName)
            {
                documents = [.. documents.Where(d => string.Equals(d.Project.Name, projectName, StringComparison.OrdinalIgnoreCase))];
            }

            if (!documents.IsEmpty)
            {
                targets.Add(new FileTarget(documents[0].FilePath ?? path, documents));
            }
            else if (!File.Exists(path))
            {
                notFound.Add(_session.ToRelativePath(path));
            }
            else
            {
                notLoaded.Add(_session.ToRelativePath(path));
            }
        }

        TextReport report = new(_session);
        if (targets.Count == 0)
        {
            if (notLoaded.Count > 0)
            {
                // "No diagnostics" first: the Claude Code hook stays quiet for files Unilens does not compile.
                report.Line($"No diagnostics: {DescribeNotLoaded(notLoaded, request.Project)}");
            }

            foreach (string path in notFound)
            {
                report.Line($"File not found: {path}");
            }

            return report.ToString();
        }

        ImmutableArray<Diagnostic>[] perFile = await Task.WhenAll(targets.Select(target => GetFileDiagnosticsAsync(target, request, cancellationToken))).ConfigureAwait(false);
        Diagnostic[] own = [.. Deduplicate(perFile.SelectMany(d => d))
            .OrderBy(d => d.Location.SourceTree?.FilePath ?? string.Empty, PathComparer.Instance)
            .ThenBy(d => d.Location.SourceSpan.Start)];

        // Other symbols would make every declaration under #if look changed, and the baseline of the next check wrong.
        DependentsOutcome? dependents = request.IncludeDependents && !request.ChangesSymbols
            ? await CheckDependentsAsync(request, targets, previous, solution, clock, cancellationToken).ConfigureAwait(false)
            : null;
        Diagnostic[] dependentErrors = dependents is null
            ? []
            : [.. Deduplicate(dependents.Result?.Errors ?? []).Where(d => request.MatchesId(d.Id))
                .OrderBy(d => d.Location.SourceTree?.FilePath ?? string.Empty, PathComparer.Instance)
                .ThenBy(d => d.Location.SourceSpan.Start)];

        string subject = targets.Count == 1 ? _session.ToRelativePath(targets[0].Path) : $"{targets.Count} files";
        string dependentsNote = dependents is not null
            ? "; " + DescribeDependents(dependents, dependentErrors)
            : request.IncludeDependents
                ? "; dependents are not checked with defines (scope 'project' checks whole assemblies)"
                : string.Empty;
        // "No diagnostics" first only when the answer is complete: the Claude Code hook stays quiet for it, and an
        // unfinished dependents check must reach the agent.
        if (own.Length == 0 && dependentErrors.Length == 0 && dependents?.Result is not { IsComplete: false })
        {
            report.Line($"No diagnostics ({DescribeFilter(request)}) in {subject}{dependentsNote}");
        }
        else if (own.Length == 0)
        {
            report.Line($"{subject}: no diagnostics ({DescribeFilter(request)}){dependentsNote}");
        }
        else
        {
            report.Line($"{CountBySeverity(own)} in {subject}{dependentsNote}");
        }

        // A clean file may be clean only because the compiler skipped it, as a file under #if UNITY_IOS is in an Android
        // project. Only in an answer the hook keeps quiet: it shows the others after every edit.
        if (own.Length == 0 && dependentErrors.Length == 0 && dependents?.Result is not { IsComplete: false }
            && await InactiveBranches.FindAsync(
                targets.Select(t => t.Documents[0]),
                request.DefinedSymbols.Concat(request.UndefinedSymbols).ToHashSet(StringComparer.Ordinal),
                cancellationToken).ConfigureAwait(false) is { } inactive)
        {
            report.Line(DescribeInactive(inactive, request.ChangesSymbols));
        }

        if (notLoaded.Count > 0)
        {
            report.Line($"Not checked: {DescribeNotLoaded(notLoaded, request.Project)}");
        }

        foreach (string path in notFound)
        {
            report.Line($"File not found: {path}");
        }

        List<(Diagnostic Diagnostic, bool IsDependent)> items = [.. own.Select(d => (d, false)), .. dependentErrors.Select(d => (d, true))];
        bool headerWritten = false;
        report.List(items, request.Limit, (r, item) =>
        {
            if (item.IsDependent && !headerWritten)
            {
                r.Line("Errors in dependent files:");
                headerWritten = true;
            }

            AppendDiagnostic(r, item.Diagnostic, generatedNames: null);
        });
        return report.ToString();
    }

    private async Task<ImmutableArray<Diagnostic>> GetFileDiagnosticsAsync(FileTarget target, DiagnosticsRequest request, CancellationToken cancellationToken)
    {
        ImmutableArray<Diagnostic>[] results = await Task.WhenAll(target.Documents.Select(
            document => _collector.GetDocumentDiagnosticsAsync(document, request.IncludeAnalyzers, cache: !request.ChangesSymbols, cancellationToken))).ConfigureAwait(false);
        return [.. results.SelectMany(d => d).Where(d => d.Severity >= request.MinSeverity && request.MatchesId(d.Id))];
    }

    private async Task<DependentsOutcome> CheckDependentsAsync(
        DiagnosticsRequest request,
        IReadOnlyList<FileTarget> targets,
        Solution? previous,
        Solution solution,
        Stopwatch clock,
        CancellationToken cancellationToken)
    {
        List<(FileTarget Target, PublicSurface Surface, DependentsState? State, PublicSurface? Baseline)> files = [];
        List<string> added = [];
        List<string> removed = [];
        List<string> changed = [];
        HashSet<string> names = new(StringComparer.Ordinal);
        HashSet<string> hierarchy = new(StringComparer.Ordinal);
        HashSet<string> implicitUses = new(StringComparer.Ordinal);
        HashSet<string> recheck = new(PathComparer.Instance);
        bool firstCheck = false;
        foreach (FileTarget target in targets)
        {
            Document document = target.Documents[0];
            SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            PublicSurface current = root is null ? PublicSurface.Empty : PublicSurface.Read(root, cancellationToken);
            DependentsState? state = _states.GetValueOrDefault(target.Path);
            PublicSurface? baseline = state?.Surface ?? await ReadPreviousSurfaceAsync(previous, document, cancellationToken).ConfigureAwait(false);
            SurfaceChange change = baseline?.CompareTo(current) ?? current.AsAdded();
            firstCheck |= baseline is null;
            files.Add((target, current, state, baseline));
            added.AddRange(change.Added);
            removed.AddRange(change.Removed);
            changed.AddRange(change.Changed);
            names.UnionWith(change.SearchNames);
            hierarchy.UnionWith(change.HierarchyTypes);
            implicitUses.UnionWith(change.ImplicitUseTypes);
            recheck.UnionWith(state?.FailingFiles ?? []);
            recheck.UnionWith(state?.UncheckedFiles ?? []);
        }

        SurfaceChange combined = new(
            [.. added],
            [.. removed],
            [.. changed],
            names.ToFrozenSet(StringComparer.Ordinal),
            hierarchy.ToFrozenSet(StringComparer.Ordinal),
            implicitUses.ToFrozenSet(StringComparer.Ordinal));
        TimeSpan budget = request.TimeBudget ?? DiagnosticsRequest.DefaultDependentsBudget;
        DependentsResult? result = null;
        if (!combined.IsEmpty || recheck.Count > 0)
        {
            result = await _dependents.CheckAsync(
                    solution, [.. targets.SelectMany(t => t.Documents)], combined, recheck, clock, budget, cancellationToken)
                .ConfigureAwait(false);
        }

        ImmutableHashSet<string> nowFailing = result is null
            ? []
            : [.. result.Errors.Select(d => d.Location.SourceTree?.FilePath).OfType<string>()];
        ImmutableHashSet<string> nowUnchecked = result?.UncheckedFiles ?? [];
        bool complete = result is null || result.IsComplete;
        foreach ((FileTarget target, PublicSurface surface, _, PublicSurface? baseline) in files)
        {
            // An unfinished check keeps the old baseline, so the next request finds the same change, and the candidates it
            // did not reach, which the next request checks first: repeating the same order would stop at the same files.
            // A first check has no baseline to keep, so only its unreached candidates carry the change forward. A file
            // that failed and was not reached is among them.
            _states[target.Path] = new DependentsState(
                !complete && baseline is not null ? baseline : surface,
                nowFailing.WithComparer(PathComparer.Instance),
                nowUnchecked.WithComparer(PathComparer.Instance));
        }

        return new DependentsOutcome(combined, firstCheck, result, budget);
    }

    /// <summary>The surface of the file in the solution before this request's sync, when its text was different.</summary>
    private static async Task<PublicSurface?> ReadPreviousSurfaceAsync(Solution? previous, Document current, CancellationToken cancellationToken)
    {
        if (previous is null || current.FilePath is null)
        {
            return null;
        }

        DocumentId? id = previous.GetDocumentIdsWithFilePath(current.FilePath).FirstOrDefault();
        if (id is null || previous.GetDocument(id) is not { } old)
        {
            return null;
        }

        SourceText oldText = await old.GetTextAsync(cancellationToken).ConfigureAwait(false);
        SourceText newText = await current.GetTextAsync(cancellationToken).ConfigureAwait(false);
        if (oldText.ContentEquals(newText))
        {
            return null;
        }

        SyntaxNode? root = await old.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        return root is null ? null : PublicSurface.Read(root, cancellationToken);
    }

    private async Task<string> GetProjectDiagnosticsAsync(DiagnosticsRequest request, Solution solution, Stopwatch clock, CancellationToken cancellationToken)
    {
        TextReport report = new(_session);
        bool explicitProject = request.Project is not null;
        List<Project> projects;
        if (request.Project is { } name)
        {
            Project? project = solution.Projects.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (project is null)
            {
                string known = string.Join(", ", solution.Projects.Select(p => p.Name).Order(StringComparer.OrdinalIgnoreCase));
                return $"No project named '{name}'. Loaded projects: {known}";
            }

            projects = [project];
        }
        else if (request.Scope == DiagnosticsScope.Project)
        {
            projects = [.. request.Files.SelectMany(f => _session.FindDocuments(solution, f)).Select(d => d.Project).DistinctBy(p => p.Id)];
            if (projects.Count == 0)
            {
                return $"No diagnostics: {DescribeNotLoaded([.. request.Files.Select(_session.ToRelativePath)], null)}";
            }
        }
        else
        {
            projects = [.. solution.Projects.Where(p => _session.GetProjectKind(p.Id) == ProjectKind.Source)];
        }

        projects = [.. projects.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];
        List<(Project Project, Diagnostic[] Diagnostics)> checkedProjects = [];
        List<string> skipped = [];
        HashSet<DiagnosticKey> seen = [];
        int outsideRoot = 0;
        Dictionary<SyntaxTree, string> generatedNames = [];
        foreach (Project project in projects)
        {
            if (checkedProjects.Count > 0 && request.TimeBudget is { } budget && clock.Elapsed >= budget)
            {
                skipped.Add(project.Name);
                continue;
            }

            ImmutableArray<Diagnostic> diagnostics = await _collector.GetProjectDiagnosticsAsync(project, request.IncludeAnalyzers, cache: !request.ChangesSymbols, cancellationToken).ConfigureAwait(false);
            diagnostics = [.. diagnostics.Where(d => d.Severity >= request.MinSeverity && request.MatchesId(d.Id) && seen.Add(DiagnosticKey.Of(d)))];
            await AddGeneratedNamesAsync(project, diagnostics, generatedNames, cancellationToken).ConfigureAwait(false);
            List<Diagnostic> kept = [];
            foreach (Diagnostic diagnostic in diagnostics)
            {
                if (!explicitProject && diagnostic.Location.SourceTree is { FilePath: { Length: > 0 } path } tree && !generatedNames.ContainsKey(tree)
                    && Path.IsPathRooted(path) && !PathUtilities.IsUnder(path, _session.RootPath))
                {
                    outsideRoot++;
                    continue;
                }

                kept.Add(diagnostic);
            }

            checkedProjects.Add((project, [.. kept]));
        }

        Diagnostic[] all = [.. checkedProjects.SelectMany(p => p.Diagnostics)
            .OrderByDescending(d => d.Severity)
            .ThenBy(d => d.Location.SourceTree?.FilePath ?? string.Empty, PathComparer.Instance)
            .ThenBy(d => d.Location.SourceSpan.Start)];
        string subject = checkedProjects.Count == 1 ? checkedProjects[0].Project.Name : $"{checkedProjects.Count} projects";
        report.Line(all.Length == 0
            ? $"No diagnostics ({DescribeFilter(request)}) in {subject}"
            : $"{CountBySeverity(all)} in {subject} ({DescribeFilter(request)})");
        if (checkedProjects.Count > 1 && all.Length > 0)
        {
            foreach ((Project project, Diagnostic[] diagnostics) in checkedProjects.Where(p => p.Diagnostics.Length > 0))
            {
                report.Line($"  {project.Name}: {CountBySeverity(diagnostics)}");
            }

            int clean = checkedProjects.Count(p => p.Diagnostics.Length == 0);
            if (clean > 0)
            {
                report.Line($"  {Plural(clean, "other project")}: none");
            }
        }

        if (skipped.Count > 0)
        {
            report.Line($"Not checked within {FormatDuration(request.TimeBudget!.Value)}: {string.Join(", ", skipped)}");
        }

        if (outsideRoot > 0)
        {
            report.Line($"{outsideRoot} in files outside the project root not shown; name the project to see them");
        }

        report.List(all, request.Limit, (r, diagnostic) => AppendDiagnostic(r, diagnostic, generatedNames));
        return report.ToString();
    }

    /// <summary>Records the hint names of the source-generated trees that have diagnostics, to label them instead of a made-up path.</summary>
    private static async Task AddGeneratedNamesAsync(
        Project project,
        IReadOnlyCollection<Diagnostic> diagnostics,
        Dictionary<SyntaxTree, string> names,
        CancellationToken cancellationToken)
    {
        HashSet<SyntaxTree> trees = [.. diagnostics.Select(d => d.Location.SourceTree).OfType<SyntaxTree>()
            .Where(tree => project.GetDocument(tree) is null or SourceGeneratedDocument)];
        if (trees.Count == 0)
        {
            return;
        }

        foreach (SourceGeneratedDocument generated in await project.GetSourceGeneratedDocumentsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await generated.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false) is { } tree && trees.Contains(tree))
            {
                names[tree] = generated.HintName;
            }
        }
    }

    private void AppendDiagnostic(TextReport report, Diagnostic diagnostic, IReadOnlyDictionary<SyntaxTree, string>? generatedNames)
    {
        string message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        if (message.Length > MaxMessageLength)
        {
            message = message[..(MaxMessageLength - 1)] + "…";
        }

        string text = $"{FormatSeverity(diagnostic.Severity)} {diagnostic.Id}: {message}";
        Location location = diagnostic.Location;
        if (!location.IsInSource || location.SourceTree is not { } tree)
        {
            report.Line(text);
            return;
        }

        FileLinePositionSpan span = location.GetLineSpan();
        int line = span.StartLinePosition.Line;
        string place = generatedNames is not null && generatedNames.TryGetValue(tree, out string? hintName)
            ? $"[generated] {hintName}:{line + 1}:{span.StartLinePosition.Character + 1}"
            : report.FormatLocation(span.Path, line + 1, span.StartLinePosition.Character + 1);
        report.Line($"{place}  {text}");
        SourceText source = tree.GetText();
        if (line < source.Lines.Count && source.Lines[line].ToString() is { } lineText && !string.IsNullOrWhiteSpace(lineText))
        {
            report.Line("    " + TextReport.TrimLineText(lineText));
        }
    }

    private static string DescribeDependents(DependentsOutcome outcome, IReadOnlyCollection<Diagnostic> errors)
    {
        if (outcome.Result is not { } result)
        {
            return "dependents not checked: no declaration changed";
        }

        string what = outcome.Change.IsEmpty
            ? "files that failed or were not reached after an earlier change"
            : outcome.IsFirstCheck && outcome.Change.Removed.IsEmpty && outcome.Change.Changed.IsEmpty
                ? "first check, all declarations"
                : outcome.Change.Describe();
        if (result.FileCount == 0)
        {
            return $"dependents: no other file uses them ({what})";
        }

        int files = errors.Select(d => d.Location.SourceTree?.FilePath ?? string.Empty).Distinct(PathComparer.Instance).Count();
        string found = errors.Count == 0
            ? result.IsComplete ? $"no errors in {Plural(result.CheckedCount, "file")}" : "no errors so far"
            : $"{Plural(errors.Count, "error")} in {Plural(files, "file")}";
        string coverage = result.IsComplete
            ? string.Empty
            : $", checked {result.CheckedCount} of {Plural(result.FileCount, "dependent file")} within {FormatDuration(outcome.Budget)}";
        return $"dependents: {found}{coverage} ({what})";
    }

    private string DescribeNotLoaded(IReadOnlyList<string> paths, string? project)
    {
        if (project is not null)
        {
            return $"{string.Join(", ", paths)} {(paths.Count == 1 ? "is" : "are")} not in project {project}";
        }

        // A script of an assembly the project files do not have yet gets its own reason: Unity will compile it.
        List<string> reasons = [];
        List<string> others = [];
        foreach (string path in paths)
        {
            if (_session.DescribeFileNotLoaded(path) is { } reason)
            {
                reasons.Add(reason);
            }
            else
            {
                others.Add(path);
            }
        }

        if (others.Count > 0)
        {
            reasons.Add($"{string.Join(", ", others)} {(others.Count == 1 ? "is" : "are")} not compiled by any loaded source project " +
                "(package code is read from its assembly; Unity compiles only files under Assets/ and Packages/)");
        }

        return string.Join("; ", reasons);
    }

    private static string DescribeFilter(DiagnosticsRequest request)
    {
        string severities = request.MinSeverity switch
        {
            DiagnosticSeverity.Error => "errors",
            DiagnosticSeverity.Warning => "errors, warnings",
            DiagnosticSeverity.Info => "errors, warnings, info",
            _ => "all severities",
        };
        if (!request.IncludeAnalyzers)
        {
            severities += "; compiler only";
        }

        if (!request.Ids.IsEmpty)
        {
            severities += "; ids " + string.Join(", ", request.Ids);
        }

        return request.ChangesSymbols
            ? severities + "; defines " + string.Join(", ", request.DefinedSymbols.Concat(request.UndefinedSymbols.Select(s => "!" + s)))
            : severities;
    }

    private static string DescribeInactive(InactiveBranches inactive, bool withDefines)
    {
        const int MaxSwitches = 4;
        // Each set switches on a branch of its own, and two of one #if chain do not go together.
        string switches = (inactive.Switches.Length == 1 ? " " : ", one call each: ")
            + string.Join("; ", inactive.Switches.Take(MaxSwitches).Select(s => $"[{string.Join(", ", s)}]"))
            + (inactive.Switches.Length > MaxSwitches ? $"; and {inactive.Switches.Length - MaxSwitches} more" : string.Empty);
        return withDefines
            ? $"Not compiled with these defines: {Plural(inactive.Lines, "line")} in inactive #if branches; to check them, add to defines{switches}."
            : $"Not compiled: {Plural(inactive.Lines, "line")} in inactive #if branches; to check them, pass defines{switches}.";
    }

    private static string CountBySeverity(IReadOnlyCollection<Diagnostic> diagnostics) =>
        string.Join(", ", diagnostics
            .GroupBy(d => d.Severity)
            .OrderByDescending(g => g.Key)
            .Select(g => g.Key switch
            {
                DiagnosticSeverity.Error => Plural(g.Count(), "error"),
                DiagnosticSeverity.Warning => Plural(g.Count(), "warning"),
                DiagnosticSeverity.Info => $"{g.Count()} info",
                _ => $"{g.Count()} hidden",
            }));

    private static string FormatSeverity(DiagnosticSeverity severity) => severity switch
    {
        DiagnosticSeverity.Error => "error",
        DiagnosticSeverity.Warning => "warning",
        DiagnosticSeverity.Info => "info",
        _ => "hidden",
    };

    private static string Plural(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    private static string FormatDuration(TimeSpan duration) =>
        duration.TotalSeconds >= 1 && duration.Milliseconds == 0
            ? $"{duration.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s"
            : $"{duration.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture)} ms";

    private static IEnumerable<Diagnostic> Deduplicate(IEnumerable<Diagnostic> diagnostics)
    {
        HashSet<DiagnosticKey> seen = [];
        return diagnostics.Where(d => seen.Add(DiagnosticKey.Of(d)));
    }

    /// <summary>A file and its documents (more than one when the file is linked into several projects).</summary>
    private sealed record FileTarget(string Path, ImmutableArray<Document> Documents);

    private sealed record DependentsOutcome(SurfaceChange Change, bool IsFirstCheck, DependentsResult? Result, TimeSpan Budget);

    /// <summary>
    /// What the last dependents check of a file saw: its surface, the dependent files that had errors then, and those the
    /// budget did not reach. They are checked again (first) on every request until they compile and have been checked,
    /// even when the surface no longer changes.
    /// </summary>
    private sealed record DependentsState(PublicSurface Surface, ImmutableHashSet<string> FailingFiles, ImmutableHashSet<string> UncheckedFiles);

    /// <summary>Identifies a diagnostic across the projects of a linked file.</summary>
    private readonly record struct DiagnosticKey(string Id, string Path, int Start, int End, string Message)
    {
        public static DiagnosticKey Of(Diagnostic diagnostic) => new(
            diagnostic.Id,
            diagnostic.Location.SourceTree?.FilePath ?? string.Empty,
            diagnostic.Location.SourceSpan.Start,
            diagnostic.Location.SourceSpan.End,
            diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }
}
