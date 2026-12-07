using System.ComponentModel;
using Microsoft.CodeAnalysis;
using ModelContextProtocol.Server;
using Unilens.Features.Diagnostics;
using Unilens.Workspace;

namespace Unilens.Tools;

/// <summary>Diagnostics tools: compiler and analyzer errors and warnings of files, projects or the whole solution.</summary>
[McpServerToolType]
internal sealed class DiagnosticsTools
{
    private readonly ProjectSession _session;
    private readonly DiagnosticsService _diagnostics;

    public DiagnosticsTools(ProjectSession session, DiagnosticsService diagnostics)
    {
        _session = session;
        _diagnostics = diagnostics;
    }

    [McpServerTool(Name = "get_diagnostics", ReadOnly = true, Idempotent = true)]
    [Description("Compiler errors and warnings, plus analyzer diagnostics (Unity analyzers, .editorconfig code style), of C# files " +
        "as they are on disk, without Unity. Use it after editing a .cs file to see whether it compiles, or with scope " +
        "'project'/'solution' to list the errors of a whole assembly. With includeDependents, it also checks the files that use " +
        "what the file declares, but only when a declaration (type, member signature, accessibility) changed since the last " +
        "check; edits inside method bodies skip it. A clean answer starts with 'No diagnostics'. Severities and suppressions " +
        "follow the project's .editorconfig, csproj NoWarn, #pragma and Unity's suppressors. Code under #if of a build target " +
        "other than the editor's is not compiled: a clean answer counts its lines and names the defines that switch it on.")]
    public async Task<string> GetDiagnostics(
        [Description("A .cs file, absolute or relative to the Unity project root.")] string? file = null,
        [Description("Several .cs files, absolute or relative to the project root.")] string[]? files = null,
        [Description("A project (assembly) name such as Assembly-CSharp, for scope 'project'; with files, keeps only that project's copy of a linked file.")]
        string? project = null,
        [Description("'file' (default when file or files are given), 'project' (the named project, or the projects of the files), or 'solution' (every source project).")]
        string? scope = null,
        [Description("Lowest severity listed: 'error', 'warning' (default), 'info' or 'hidden'.")] string minSeverity = "warning",
        [Description("Run analyzers and suppressors besides the compiler. Default: true for file scope, false for project and solution (slower).")]
        bool? includeAnalyzers = null,
        [Description("File scope: also check the files that use declarations of these files that changed since the last check, for compiler errors.")]
        bool includeDependents = false,
        [Description("Milliseconds the dependents check may take (default 5000); for scope 'solution', projects after the first are skipped once it is spent (default: no limit).")]
        int? timeBudgetMs = null,
        [Description("Only these diagnostic ids, such as CS0103 or UNT0001; a trailing * matches a prefix (IDE*).")] string[]? ids = null,
        [Description("Check the #if branches of another build target: preprocessor symbols to define besides the projects' own, " +
            "such as 'UNITY_IOS', and '!NAME' to leave one out, such as '!UNITY_EDITOR' for player-only code. Only the symbols " +
            "change: references stay those of the editor's build target, and editor assemblies get the same symbols. Applies to " +
            "every project; the dependents check is skipped.")]
        string[]? defines = null,
        [Description("The most diagnostics listed (default 100); 0 lists all.")] int limit = DiagnosticsRequest.DefaultLimit,
        CancellationToken cancellationToken = default)
    {
        DiagnosticsRequest? request = DiagnosticsRequest.Create(
            file, files, project, scope, minSeverity, includeAnalyzers, includeDependents, timeBudgetMs, ids, defines, limit, out string? error);
        if (request is null)
        {
            return error!;
        }

        // Taken before the sync: a file edited since the last request still has its old text here, which tells what changed.
        Solution? previous = _session.State == SessionState.Ready ? _session.CurrentSolution : null;
        ReadySolution ready = await ToolSupport.PrepareAsync(_session, request.Files, cancellationToken).ConfigureAwait(false);
        if (!ready.IsReady)
        {
            return ready.NotReadyMessage;
        }

        return await _diagnostics.GetDiagnosticsAsync(request, previous, ready.Solution, cancellationToken).ConfigureAwait(false);
    }
}
