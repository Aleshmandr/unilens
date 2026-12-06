using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Unilens.Features.Diagnostics;

/// <summary>What <c>get_diagnostics</c> looks at.</summary>
public enum DiagnosticsScope
{
    /// <summary>The given files (and, on request, the files that depend on what they declare).</summary>
    File,

    /// <summary>Whole projects: the named one, or the projects of the given files.</summary>
    Project,

    /// <summary>Every source project.</summary>
    Solution,
}

/// <summary>A validated <c>get_diagnostics</c> request.</summary>
public sealed record DiagnosticsRequest
{
    /// <summary>The default number of diagnostics listed.</summary>
    public const int DefaultLimit = 100;

    /// <summary>The default time budget of the dependents check.</summary>
    public static readonly TimeSpan DefaultDependentsBudget = TimeSpan.FromSeconds(5);

    /// <summary>Files to report on, absolute or relative to the project root.</summary>
    public ImmutableArray<string> Files { get; init; } = [];

    /// <summary>A project name for the project scope.</summary>
    public string? Project { get; init; }

    public DiagnosticsScope Scope { get; init; } = DiagnosticsScope.File;

    /// <summary>The lowest severity reported.</summary>
    public DiagnosticSeverity MinSeverity { get; init; } = DiagnosticSeverity.Warning;

    /// <summary>Whether analyzer diagnostics (and suppressors) apply, besides the compiler's.</summary>
    public bool IncludeAnalyzers { get; init; } = true;

    /// <summary>Whether files that use the changed declarations of <see cref="Files"/> are checked for errors.</summary>
    public bool IncludeDependents { get; init; }

    /// <summary>
    /// How long the dependents check (file scope) or the projects after the first (solution scope) may take, counted
    /// from the start of the request; <c>null</c> for the default (5 s for dependents, no limit for projects).
    /// </summary>
    public TimeSpan? TimeBudget { get; init; }

    /// <summary>Diagnostic ids to keep (exact, or a prefix ending with <c>*</c>); empty keeps all.</summary>
    public ImmutableArray<string> Ids { get; init; } = [];

    /// <summary>The most diagnostics listed; zero or less lists all.</summary>
    public int Limit { get; init; } = DefaultLimit;

    /// <summary>
    /// Builds a request from tool arguments. Returns <c>null</c> and a message for the agent when they do not fit
    /// together. The scope defaults to <c>file</c> when files are given, to <c>project</c> when only a project is.
    /// </summary>
    public static DiagnosticsRequest? Create(
        string? file,
        IEnumerable<string>? files,
        string? project,
        string? scope,
        string? minSeverity,
        bool? includeAnalyzers,
        bool includeDependents,
        int? timeBudgetMs,
        IEnumerable<string>? ids,
        int limit,
        out string? error)
    {
        error = null;
        ImmutableArray<string> allFiles = [.. new[] { file }.Concat(files ?? []).OfType<string>()
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(f => f.Trim())
            .Distinct(StringComparer.Ordinal)];
        string? projectName = string.IsNullOrWhiteSpace(project) ? null : project.Trim();

        DiagnosticsScope resolvedScope;
        switch (scope?.Trim().ToLowerInvariant())
        {
            case null or "":
                if (allFiles.IsEmpty && projectName is null)
                {
                    error = "Name what to check: file (or files), project, or scope 'solution'.";
                    return null;
                }

                resolvedScope = allFiles.IsEmpty ? DiagnosticsScope.Project : DiagnosticsScope.File;
                break;
            case "file":
                if (allFiles.IsEmpty)
                {
                    error = "Scope 'file' needs file or files.";
                    return null;
                }

                resolvedScope = DiagnosticsScope.File;
                break;
            case "project":
                if (allFiles.IsEmpty && projectName is null)
                {
                    error = "Scope 'project' needs project, or a file of the project.";
                    return null;
                }

                resolvedScope = DiagnosticsScope.Project;
                break;
            case "solution":
                resolvedScope = DiagnosticsScope.Solution;
                break;
            default:
                error = $"Unknown scope '{scope}'. Use 'file', 'project' or 'solution'.";
                return null;
        }

        DiagnosticSeverity? severity = ParseSeverity(minSeverity);
        if (severity is null)
        {
            error = $"Unknown minSeverity '{minSeverity}'. Use 'error', 'warning', 'info' or 'hidden'.";
            return null;
        }

        return new DiagnosticsRequest
        {
            Files = allFiles,
            Project = projectName,
            Scope = resolvedScope,
            MinSeverity = severity.Value,
            IncludeAnalyzers = includeAnalyzers ?? resolvedScope == DiagnosticsScope.File,
            IncludeDependents = includeDependents && resolvedScope == DiagnosticsScope.File,
            TimeBudget = timeBudgetMs is { } ms ? TimeSpan.FromMilliseconds(Math.Max(0, ms)) : null,
            Ids = [.. (ids ?? []).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim())],
            Limit = limit,
        };
    }

    /// <summary>Whether a diagnostic id passes the <see cref="Ids"/> filter.</summary>
    public bool MatchesId(string id)
    {
        if (Ids.IsEmpty)
        {
            return true;
        }

        foreach (string filter in Ids)
        {
            bool matches = filter.EndsWith('*')
                ? id.StartsWith(filter[..^1], StringComparison.OrdinalIgnoreCase)
                : string.Equals(id, filter, StringComparison.OrdinalIgnoreCase);
            if (matches)
            {
                return true;
            }
        }

        return false;
    }

    private static DiagnosticSeverity? ParseSeverity(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or "warning" or "warnings" => DiagnosticSeverity.Warning,
        "error" or "errors" => DiagnosticSeverity.Error,
        "info" or "information" or "suggestion" => DiagnosticSeverity.Info,
        "hidden" or "silent" => DiagnosticSeverity.Hidden,
        _ => null,
    };
}
