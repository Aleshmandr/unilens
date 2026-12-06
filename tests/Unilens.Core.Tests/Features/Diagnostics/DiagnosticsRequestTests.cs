using Microsoft.CodeAnalysis;
using Unilens.Features.Diagnostics;

namespace Unilens.Tests.Features.Diagnostics;

public sealed class DiagnosticsRequestTests
{
    [Fact]
    public void FileScopeIsTheDefaultWithFilesAndRunsAnalyzers()
    {
        DiagnosticsRequest request = Create(file: "Assets/A.cs", files: ["Assets/B.cs", "Assets/A.cs"], includeDependents: true);

        Assert.Equal(DiagnosticsScope.File, request.Scope);
        Assert.Equal(["Assets/A.cs", "Assets/B.cs"], request.Files);
        Assert.True(request.IncludeAnalyzers);
        Assert.True(request.IncludeDependents);
        Assert.Equal(DiagnosticSeverity.Warning, request.MinSeverity);
        Assert.Null(request.TimeBudget);
        Assert.Equal(DiagnosticsRequest.DefaultLimit, request.Limit);
    }

    [Fact]
    public void ProjectScopeIsTheDefaultWithOnlyAProjectAndSkipsAnalyzers()
    {
        DiagnosticsRequest request = Create(project: "Assembly-CSharp", includeDependents: true);

        Assert.Equal(DiagnosticsScope.Project, request.Scope);
        Assert.False(request.IncludeAnalyzers);
        Assert.False(request.IncludeDependents);
    }

    [Theory]
    [InlineData("error", DiagnosticSeverity.Error)]
    [InlineData("Warning", DiagnosticSeverity.Warning)]
    [InlineData("info", DiagnosticSeverity.Info)]
    [InlineData("hidden", DiagnosticSeverity.Hidden)]
    [InlineData(null, DiagnosticSeverity.Warning)]
    public void ParsesTheMinimumSeverity(string? value, DiagnosticSeverity expected)
    {
        Assert.Equal(expected, Create(file: "A.cs", minSeverity: value).MinSeverity);
    }

    [Theory]
    [InlineData(null, null, null, null, "Name what to check")]
    [InlineData(null, null, "file", null, "needs file")]
    [InlineData(null, null, "project", null, "needs project")]
    [InlineData("A.cs", null, "everything", null, "Unknown scope")]
    [InlineData("A.cs", null, null, "fatal", "Unknown minSeverity")]
    public void ExplainsArgumentsThatDoNotFit(string? file, string? project, string? scope, string? minSeverity, string expected)
    {
        DiagnosticsRequest? request = DiagnosticsRequest.Create(file, null, project, scope, minSeverity, null, false, null, null, 100, out string? error);

        Assert.Null(request);
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    [Fact]
    public void SolutionScopeNeedsNothingElse()
    {
        DiagnosticsRequest request = Create(scope: "solution", timeBudgetMs: 2500);

        Assert.Equal(DiagnosticsScope.Solution, request.Scope);
        Assert.False(request.IncludeAnalyzers);
        Assert.Equal(TimeSpan.FromMilliseconds(2500), request.TimeBudget);
    }

    [Fact]
    public void FiltersIdsExactlyOrByPrefix()
    {
        DiagnosticsRequest request = Create(file: "A.cs", ids: ["CS0103", "UNT*"]);

        Assert.True(request.MatchesId("CS0103"));
        Assert.True(request.MatchesId("cs0103"));
        Assert.True(request.MatchesId("UNT0001"));
        Assert.False(request.MatchesId("CS0104"));
        Assert.True(Create(file: "A.cs").MatchesId("anything"));
    }

    private static DiagnosticsRequest Create(
        string? file = null,
        string[]? files = null,
        string? project = null,
        string? scope = null,
        string? minSeverity = "warning",
        bool includeDependents = false,
        int? timeBudgetMs = null,
        string[]? ids = null)
    {
        DiagnosticsRequest? request = DiagnosticsRequest.Create(file, files, project, scope, minSeverity, null, includeDependents, timeBudgetMs, ids, 100, out string? error);
        Assert.Null(error);
        return Assert.IsType<DiagnosticsRequest>(request);
    }
}
