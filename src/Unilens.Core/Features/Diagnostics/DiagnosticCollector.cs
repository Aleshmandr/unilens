using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Unilens.Features.Diagnostics;

/// <summary>
/// Computes compiler and analyzer diagnostics. Analyzer runs go through <see cref="CompilationWithAnalyzers"/> with the
/// project's <see cref="AnalyzerOptions"/>, so <c>.editorconfig</c> severities and code style options apply, and
/// diagnostic suppressors (Microsoft.Unity.Analyzers) remove what Unity makes legitimate. One
/// <see cref="CompilationWithAnalyzers"/> is kept per project while its compilation stays the same, so repeated
/// requests reuse the analysis already done.
/// </summary>
internal sealed class DiagnosticCollector
{
    /// <summary>Reported by the analyzer driver when an analyzer throws; logged instead of listed.</summary>
    private const string AnalyzerFailureId = "AD0001";

    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<ProjectId, (Compilation Source, CompilationWithAnalyzers Analyzed)> _analyzed = [];
    private readonly Lazy<DiagnosticAnalyzer?> _compilerAnalyzer;

    public DiagnosticCollector(ILogger logger)
    {
        _logger = logger;
        _compilerAnalyzer = new Lazy<DiagnosticAnalyzer?>(CreateCompilerAnalyzer);
    }

    /// <summary>
    /// The diagnostics of one document: the compiler's for its syntax tree and, with <paramref name="includeAnalyzers"/>,
    /// the analyzers' with suppressors applied to both. Suppressed diagnostics are left out. Without
    /// <paramref name="cache"/> the analysis is neither taken from the cache nor kept, as for a solution made for one request.
    /// </summary>
    public async Task<ImmutableArray<Diagnostic>> GetDocumentDiagnosticsAsync(Document document, bool includeAnalyzers, bool cache, CancellationToken cancellationToken)
    {
        CompilationWithAnalyzers? analyzed = includeAnalyzers ? await GetAnalyzedAsync(document.Project, cache, cancellationToken).ConfigureAwait(false) : null;
        SyntaxTree? tree = await document.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false);
        if (analyzed is null || tree is null || !analyzed.Compilation.ContainsSyntaxTree(tree))
        {
            SemanticModel? model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            return model is null ? [] : Clean(model.GetDiagnostics(cancellationToken: cancellationToken), model.SyntaxTree);
        }

        // The semantic model must come from the analyzed compilation, a copy of the project's that carries the analyzers.
        SemanticModel analyzedModel = analyzed.Compilation.GetSemanticModel(tree);
        AnalysisResult syntax = await analyzed.GetAnalysisResultAsync(tree, cancellationToken).ConfigureAwait(false);
        AnalysisResult semantic = await analyzed.GetAnalysisResultAsync(analyzedModel, filterSpan: null, cancellationToken).ConfigureAwait(false);
        IEnumerable<Diagnostic> diagnostics = syntax.GetAllDiagnostics().Concat(semantic.GetAllDiagnostics());
        if (_compilerAnalyzer.Value is null)
        {
            // Without the compiler's own analyzer, compiler diagnostics come without suppressors.
            diagnostics = diagnostics.Concat(analyzedModel.GetDiagnostics(cancellationToken: cancellationToken));
        }

        return Clean(diagnostics, tree);
    }

    /// <summary>
    /// The diagnostics of a whole project, compiler only or with analyzers and suppressors; <paramref name="cache"/> as for
    /// <see cref="GetDocumentDiagnosticsAsync"/>.
    /// </summary>
    public async Task<ImmutableArray<Diagnostic>> GetProjectDiagnosticsAsync(Project project, bool includeAnalyzers, bool cache, CancellationToken cancellationToken)
    {
        CompilationWithAnalyzers? analyzed = includeAnalyzers ? await GetAnalyzedAsync(project, cache, cancellationToken).ConfigureAwait(false) : null;
        if (analyzed is not null)
        {
            return Clean(await analyzed.GetAllDiagnosticsAsync(cancellationToken).ConfigureAwait(false), tree: null);
        }

        Compilation? compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
        return compilation is null ? [] : Clean(compilation.GetDiagnostics(cancellationToken), tree: null);
    }

    /// <summary>The compiler errors of one document (no analyzers): what the dependents check looks for.</summary>
    public static async Task<ImmutableArray<Diagnostic>> GetErrorsAsync(Document document, CancellationToken cancellationToken)
    {
        SemanticModel? model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        return model is null
            ? []
            : [.. model.GetDiagnostics(cancellationToken: cancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error && !d.IsSuppressed)];
    }

    private async Task<CompilationWithAnalyzers?> GetAnalyzedAsync(Project project, bool cache, CancellationToken cancellationToken)
    {
        Compilation? compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
        if (compilation is null)
        {
            return null;
        }

        lock (_lock)
        {
            if (cache && _analyzed.TryGetValue(project.Id, out (Compilation Source, CompilationWithAnalyzers Analyzed) cached) && ReferenceEquals(cached.Source, compilation))
            {
                return cached.Analyzed;
            }
        }

        ImmutableArray<DiagnosticAnalyzer> analyzers = [.. project.AnalyzerReferences
            .SelectMany(reference => reference.GetAnalyzers(project.Language))
            .Distinct()];
        if (_compilerAnalyzer.Value is { } compilerAnalyzer)
        {
            analyzers = analyzers.Add(compilerAnalyzer);
        }

        if (analyzers.IsEmpty)
        {
            return null;
        }

        CompilationWithAnalyzersOptions options = new(
            project.AnalyzerOptions,
            OnAnalyzerException,
            concurrentAnalysis: true,
            logAnalyzerExecutionTime: false,
            reportSuppressedDiagnostics: false);
        CompilationWithAnalyzers created = compilation.WithAnalyzers(analyzers, options);
        if (!cache)
        {
            return created;
        }

        lock (_lock)
        {
            // A newer compilation may have been cached meanwhile; either is right for its own request. Projects gone
            // after a reload are dropped with their analysis.
            _analyzed[project.Id] = (compilation, created);
            foreach (ProjectId stale in _analyzed.Keys.Where(id => !project.Solution.ContainsProject(id)).ToList())
            {
                _analyzed.Remove(stale);
            }
        }

        return created;
    }

    private ImmutableArray<Diagnostic> Clean(IEnumerable<Diagnostic> diagnostics, SyntaxTree? tree)
    {
        HashSet<(string, TextSpanKey, string)> seen = [];
        ImmutableArray<Diagnostic>.Builder result = ImmutableArray.CreateBuilder<Diagnostic>();
        foreach (Diagnostic diagnostic in diagnostics)
        {
            if (diagnostic.IsSuppressed || (tree is not null && diagnostic.Location.SourceTree != tree))
            {
                continue;
            }

            if (diagnostic.Id == AnalyzerFailureId)
            {
                _logger.LogWarning("Analyzer failure: {Message}", diagnostic.GetMessage(CultureInfo.InvariantCulture));
                continue;
            }

            TextSpanKey span = new(diagnostic.Location.SourceTree?.FilePath ?? string.Empty, diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.End);
            if (seen.Add((diagnostic.Id, span, diagnostic.GetMessage(CultureInfo.InvariantCulture))))
            {
                result.Add(diagnostic);
            }
        }

        return result.ToImmutable();
    }

    private void OnAnalyzerException(Exception exception, DiagnosticAnalyzer analyzer, Diagnostic diagnostic)
    {
        _logger.LogWarning(exception, "Analyzer {Analyzer} failed", analyzer.GetType().FullName);
    }

    /// <summary>
    /// The C# compiler's own diagnostic analyzer, the one IDEs run next to the others. Through it the compiler's
    /// diagnostics of a single document pass the same suppressors as the analyzers' (for example, Unity's suppression of
    /// CS8618 for fields set in <c>Awake</c>). It is internal to Roslyn, so it is created by name; without it compiler
    /// diagnostics of a document are reported without suppressors.
    /// </summary>
    private DiagnosticAnalyzer? CreateCompilerAnalyzer()
    {
        const string TypeName = "Microsoft.CodeAnalysis.Diagnostics.CSharp.CSharpCompilerDiagnosticAnalyzer";
        try
        {
            Type? type = typeof(CSharpCompilation).Assembly.GetType(TypeName, throwOnError: false);
            if (type is not null && Activator.CreateInstance(type, nonPublic: true) is DiagnosticAnalyzer analyzer)
            {
                return analyzer;
            }
        }
        catch (Exception exception) when (exception is MissingMethodException or MemberAccessException or TargetInvocationException)
        {
            _logger.LogWarning(exception, "Could not create {Type}", TypeName);
            return null;
        }

        _logger.LogWarning("{Type} is not in this Roslyn version; compiler diagnostics of a file are reported without suppressors", TypeName);
        return null;
    }

    private readonly record struct TextSpanKey(string Path, int Start, int End);
}
