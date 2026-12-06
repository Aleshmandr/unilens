using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Microsoft.CodeAnalysis;
using ModelContextProtocol.Server;
using Unilens.Assets;
using Unilens.Output;
using Unilens.Projects;
using Unilens.Workspace;

namespace Unilens.Tools;

/// <summary>Workspace tools: what is loaded, and a full reload.</summary>
[McpServerToolType]
internal sealed class WorkspaceTools
{
    // How long the status waits for a sync or write in progress before it reports the changes as pending.
    private static readonly TimeSpan SyncTimeout = TimeSpan.FromSeconds(5);

    private readonly ProjectSession _session;
    private readonly IUnityAssetIndex _assets;

    public WorkspaceTools(ProjectSession session, IUnityAssetIndex assets)
    {
        _session = session;
        _assets = assets;
    }

    [McpServerTool(Name = "workspace_status", ReadOnly = true, Idempotent = true)]
    [Description("Reports what Unilens has loaded for this Unity project: load state and time, source and package projects, " +
        "documents, compiler errors found by the warm-up compilation, memory, analyzers, configuration and the asset index. " +
        "Call it first when results look wrong.")]
    public async Task<string> WorkspaceStatus(CancellationToken cancellationToken)
    {
        // The counts below describe the files as they are now: apply what the watcher has seen first (never the load).
        bool synchronized = await _session.TrySynchronizeAsync(SyncTimeout, cancellationToken).ConfigureAwait(false);
        _assets.ApplyPendingChanges();
        TextReport report = new(_session);
        report.Line($"Unilens {BuildInfo.Version}, project {_session.RootPath}");
        AppendState(report);
        if (!synchronized)
        {
            report.Line("File changes: still being applied; the counts and errors below may be from before them");
        }

        ProjectModel? model = _session.Model;
        if (model is not null && _session.State == SessionState.Ready)
        {
            AppendModel(report, model, _session.CurrentSolution);
        }

        AppendWarmUp(report, outdated: !synchronized);
        using Process process = Process.GetCurrentProcess();
        report.Line($"Memory: {FormatBytes(process.WorkingSet64)} working set, {FormatBytes(GC.GetTotalMemory(false))} managed heap");
        AppendAnalyzers(report);
        AppendConfiguration(report);
        report.Line($"Asset index: {_assets.StatusText}");
        return report.ToString();
    }

    [McpServerTool(Name = "reload_workspace", Destructive = false, Idempotent = true)]
    [Description("Reloads the whole workspace from disk: project files, documents and references. Unilens follows changes " +
        "on its own, so use this only when results stay wrong after workspace_status looks fine.")]
    public async Task<string> ReloadWorkspace(CancellationToken cancellationToken)
    {
        await _session.ReloadAsync(cancellationToken).ConfigureAwait(false);
        TextReport report = new(_session);
        AppendState(report);
        if (_session.Model is { } model && _session.State == SessionState.Ready)
        {
            AppendModel(report, model, _session.CurrentSolution);
        }

        report.Line("The warm-up compilation runs in the background; workspace_status shows its result.");
        return report.ToString();
    }

    private void AppendState(TextReport report)
    {
        switch (_session.State)
        {
            case SessionState.Ready:
                report.Line($"State: ready, loaded in {FormatSeconds(_session.LoadDuration)}");
                break;
            case SessionState.Failed:
                report.Line($"State: failed: {_session.FailureMessage}");
                break;
            default:
                report.Line($"State: {_session.DescribeNotReady()}");
                break;
        }
    }

    private void AppendModel(TextReport report, ProjectModel model, Solution solution)
    {
        int source = model.Projects.Count(p => p.Kind == ProjectKind.Source);
        int packageAssemblies = model.Projects.Count(p => p.Kind == ProjectKind.Package && p.LoadMode == ProjectLoadMode.Assembly);
        int packageSources = model.Projects.Count(p => p.Kind == ProjectKind.Package && p.LoadMode == ProjectLoadMode.Sources);
        report.Line($"Projects: {source} source, {packageAssemblies} packages as assemblies, {packageSources} packages from sources, " +
            $"{model.SkippedProjects.Length} skipped (from {(model.SolutionPath is null ? "the .csproj files" : Path.GetFileName(model.SolutionPath))})");
        if (model.Borrowed is { } borrowed)
        {
            report.Line($"Project files: borrowed from {borrowed.DonorRoot} (this git worktree has none of its own; their paths are mapped to it, " +
                "files it lacks are left out, and its other scripts are placed by Unity's assembly rules)");
            if (!borrowed.PackageMismatches.IsEmpty)
            {
                report.Line($"  packages at another version than in this worktree's packages-lock.json, loaded as the donor has them: " +
                    string.Join(", ", borrowed.PackageMismatches.Take(10)) + (borrowed.PackageMismatches.Length > 10 ? $" and {borrowed.PackageMismatches.Length - 10} more" : string.Empty));
            }
        }

        int documents = solution.Projects.Sum(p => p.DocumentIds.Count);
        int unlisted = _session.CountDocumentsPlacedByRules(solution);
        report.Line($"Documents: {documents.ToString("N0", CultureInfo.InvariantCulture)}" +
            (unlisted > 0 ? $" ({unlisted} not in the project files yet, placed by Unity's assembly rules)" : string.Empty));
        if (_session.DescribeMissingCode() is { } missingCode)
        {
            report.Line(missingCode);
        }

        ImmutableArray<string> unassigned = _session.UnassignedSourceFiles;
        if (!unassigned.IsEmpty)
        {
            report.Line($"Not loaded: {unassigned.Length} scripts of assemblies the project files do not have " +
                "(Unity has not written their projects yet, or does not compile them; it does when it regenerates the project files)");
            report.List(unassigned, 3, (r, path) => r.Line("  " + _session.ToRelativePath(path)));
        }

        if (!model.MissingReferences.IsEmpty)
        {
            report.Line($"Missing referenced files: {model.MissingReferences.Length}");
            report.List(model.MissingReferences, 5, (r, path) => r.Line("  " + _session.ToRelativePath(path)));
        }

        Dictionary<string, int> skippedReasons = model.SkippedProjects
            .GroupBy(s => s.Reason.StartsWith("test copy", StringComparison.Ordinal) ? "test copies" : s.Reason.StartsWith("same source files", StringComparison.Ordinal) ? "duplicates" : s.Reason)
            .ToDictionary(g => g.Key, g => g.Count());
        if (skippedReasons.Count > 0)
        {
            report.Line("Skipped: " + string.Join("; ", skippedReasons.OrderByDescending(p => p.Value).Select(p => $"{p.Value} {p.Key}")));
        }
    }

    // outdated: file changes are known to be pending, so the result is older than the files.
    private void AppendWarmUp(TextReport report, bool outdated)
    {
        if (_session.IsWarmingUp)
        {
            report.Line(_session.WarmUp is null ? "Warm-up: compiling source projects…" : "Warm-up: compiling source projects again after file changes…");
            return;
        }

        if (_session.WarmUp is not { } warmUp)
        {
            return;
        }

        int errors = warmUp.Projects.Sum(p => p.ErrorCount);
        string olderThanFiles = outdated || _session.IsWarmUpOutdated ? " (before the latest file changes; get_diagnostics reports the current state)" : string.Empty;
        report.Line($"Warm-up: compiled {warmUp.Projects.Length} source projects in {FormatSeconds(warmUp.Duration)}; " +
            $"{errors} compiler errors, {warmUp.Projects.Sum(p => p.WarningCount)} warnings{olderThanFiles}");
        foreach (ProjectDiagnosticSummary project in warmUp.Projects.Where(p => p.ErrorCount > 0).OrderByDescending(p => p.ErrorCount).Take(5))
        {
            report.Line($"  {project.ProjectName}: {project.ErrorCount} errors");
            foreach (string error in project.FirstErrors.Take(3))
            {
                report.Line("    " + TextReport.TrimLineText(error));
            }
        }
    }

    private void AppendAnalyzers(TextReport report)
    {
        IReadOnlyList<AnalyzerAssemblyInfo> analyzers = _session.Analyzers.Assemblies;
        if (analyzers.Count == 0)
        {
            report.Line("Analyzers: none");
            return;
        }

        report.Line($"Analyzers: {analyzers.Count}");
        foreach (IGrouping<AnalyzerOrigin, AnalyzerAssemblyInfo> group in analyzers.GroupBy(a => a.Origin))
        {
            string names = string.Join(", ", group.Select(a => Path.GetFileName(a.Path) + (a.Error is null ? string.Empty : $" (failed: {a.Error})")));
            report.Line($"  {group.Key.ToString().ToLowerInvariant()}: {names}");
        }
    }

    private void AppendConfiguration(TextReport report)
    {
        UnilensConfiguration configuration = _session.Configuration;
        string source = configuration.SourcePath is null ? "defaults (no unilens.json)" : _session.ToRelativePath(configuration.SourcePath);
        report.Line($"Configuration: {source}; packages {(configuration.Packages.LoadAsSource ? "from sources" : "as assemblies")}, " +
            $"Unity analyzers {OnOff(configuration.Analyzers.Unity)}, code style analyzers {OnOff(configuration.Analyzers.CodeStyle)}, " +
            $"{configuration.Analyzers.Paths.Length} extra analyzers, idle timeout {configuration.Daemon.IdleTimeout.TotalMinutes:0.#} min, " +
            $"asset index {OnOff(configuration.Assets.Enabled)}");
        foreach (string warning in configuration.Warnings)
        {
            report.Line("  warning: " + warning);
        }
    }

    private static string OnOff(bool value) => value ? "on" : "off";

    private static string FormatSeconds(TimeSpan? duration) =>
        duration is { } value ? $"{value.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s" : "?";

    private static string FormatBytes(long bytes) =>
        bytes >= 1L << 30
            ? $"{(bytes / (double)(1L << 30)).ToString("0.00", CultureInfo.InvariantCulture)} GB"
            : $"{(bytes / (double)(1L << 20)).ToString("0", CultureInfo.InvariantCulture)} MB";
}
