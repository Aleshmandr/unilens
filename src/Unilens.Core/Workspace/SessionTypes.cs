using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Unilens.Projects;

namespace Unilens.Workspace;

/// <summary>The load state of a <see cref="ProjectSession"/>.</summary>
public enum SessionState
{
    NotStarted,
    Loading,
    Ready,
    Failed,
}

/// <summary>Where the load is: a stage and, when known, how many items of it are done.</summary>
public sealed record LoadProgress(string Stage, int Completed = 0, int Total = 0)
{
    public override string ToString() => Total > 0 ? $"{Stage} {Completed}/{Total}" : Stage;
}

/// <summary>Compiler diagnostics of one source project, counted during the warm-up after a load.</summary>
/// <param name="ProjectName">The project.</param>
/// <param name="ErrorCount">Compiler errors.</param>
/// <param name="WarningCount">Compiler warnings.</param>
/// <param name="FirstErrors">The first few errors as <c>path:line:col: id message</c>, paths relative to the root.</param>
public sealed record ProjectDiagnosticSummary(string ProjectName, int ErrorCount, int WarningCount, ImmutableArray<string> FirstErrors);

/// <summary>The result of compiling every source project once after a load.</summary>
public sealed record WarmUpResult(TimeSpan Duration, ImmutableArray<ProjectDiagnosticSummary> Projects);

/// <summary>A solution snapshot when the workspace is loaded, otherwise a message saying why there is none.</summary>
public sealed record ReadySolution(Solution? Solution, string? NotReadyMessage)
{
    /// <summary>Whether <see cref="Solution"/> is available.</summary>
    [MemberNotNullWhen(true, nameof(Solution))]
    [MemberNotNullWhen(false, nameof(NotReadyMessage))]
    public bool IsReady => Solution is not null;
}

/// <summary>A file operation that <see cref="ProjectSession.ApplyChangesAsync"/> performs with the text changes.</summary>
public abstract record FileOperation
{
    /// <summary>Moves or renames a file and its <c>.meta</c>. Paths may be relative to the project root.</summary>
    public static FileOperation Move(string from, string to) => new MoveFileOperation(from, to);

    /// <summary>Deletes a file and its <c>.meta</c>. The path may be relative to the project root.</summary>
    public static FileOperation Delete(string path) => new DeleteFileOperation(path);
}

/// <summary>Moves a file and its <c>.meta</c>; the documents of the file follow it.</summary>
public sealed record MoveFileOperation(string From, string To) : FileOperation;

/// <summary>Deletes a file and its <c>.meta</c>; the documents of the file are removed.</summary>
public sealed record DeleteFileOperation(string Path) : FileOperation;

/// <summary>A file moved by <see cref="ProjectSession.ApplyChangesAsync"/> (absolute paths).</summary>
public sealed record FileMove(string From, string To);

/// <summary>What <see cref="ProjectSession.ApplyChangesAsync"/> did. Paths are absolute.</summary>
/// <param name="Succeeded">True when every change was written.</param>
/// <param name="Message">Why nothing was applied (a conflict), or <c>null</c>.</param>
/// <param name="WrittenFiles">Files written: changed and created documents.</param>
/// <param name="MovedFiles">Files moved, each with its <c>.meta</c> when there was one.</param>
/// <param name="DeletedFiles">Files deleted, each with its <c>.meta</c> when there was one.</param>
/// <param name="Errors">Files that could not be written, moved or deleted, with the reason.</param>
public sealed record ApplyChangesResult(
    bool Succeeded,
    string? Message,
    ImmutableArray<string> WrittenFiles,
    ImmutableArray<FileMove> MovedFiles,
    ImmutableArray<string> DeletedFiles,
    ImmutableArray<string> Errors)
{
    internal static ApplyChangesResult Failed(string message) => new(false, message, [], [], [], []);
}

/// <summary>Options of a <see cref="ProjectSession"/>.</summary>
public sealed record ProjectSessionOptions
{
    /// <summary>The Unity project root.</summary>
    public required string RootPath { get; init; }

    /// <summary>Settings from <c>unilens.json</c>.</summary>
    public UnilensConfiguration Configuration { get; init; } = UnilensConfiguration.Default;

    /// <summary>The project model loader; <see cref="UnityProjectLoader"/> when <c>null</c>.</summary>
    public IProjectModelLoader? Loader { get; init; }

    /// <summary>The folder of bundled analyzers, or <c>null</c> for none.</summary>
    public string? BundledAnalyzersDirectory { get; init; } = AnalyzerCatalog.DefaultBundledDirectory;

    /// <summary>References added to every loaded project, after its own (tests use them for the framework).</summary>
    public ImmutableArray<MetadataReference> ExtraMetadataReferences { get; init; } = [];

    /// <summary>Whether to watch the file system. Without it, only paths passed to a sync are refreshed.</summary>
    public bool WatchFiles { get; init; } = true;

    /// <summary>Whether to compile every source project once after a load.</summary>
    public bool WarmUp { get; init; } = true;
}
