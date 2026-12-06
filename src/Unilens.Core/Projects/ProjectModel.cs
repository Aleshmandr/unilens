using System.Collections.Frozen;
using System.Collections.Immutable;

namespace Unilens.Projects;

/// <summary>Whether a project holds the user's code or comes from a package.</summary>
public enum ProjectKind
{
    /// <summary>Code under <c>Assets/</c>, an embedded or local package, or any other place outside <c>Library/</c>.</summary>
    Source,

    /// <summary>A package from <c>Library/PackageCache/</c>.</summary>
    Package,
}

/// <summary>How the workspace gets the code of a project.</summary>
public enum ProjectLoadMode
{
    /// <summary>The documents are loaded and compiled: a Roslyn project exists for it.</summary>
    Sources,

    /// <summary>
    /// The compiled assembly <see cref="ProjectSpec.AssemblyPath"/> is referenced as metadata by the projects that use
    /// it; no Roslyn project exists for it.
    /// </summary>
    Assembly,
}

/// <summary>One project as Unity described it, after Unilens decided how to load it. All paths are absolute.</summary>
/// <param name="Name">Project name: the <c>.csproj</c> file name without extension. Unique in a model.</param>
/// <param name="AssemblyName">The assembly name from the project file.</param>
/// <param name="CsprojPath">The <c>.csproj</c> file.</param>
/// <param name="Kind">Source or package.</param>
/// <param name="LoadMode">Sources (a Roslyn project) or a compiled assembly.</param>
/// <param name="Documents">
/// The <c>.cs</c> files of the project: those the project file lists plus <see cref="UnlistedDocuments"/>. For a
/// project loaded as an assembly, the source files of the package (not loaded, kept to find a package's sources).
/// </param>
/// <param name="UnlistedDocuments">Files no project file lists, assigned to this project by Unity's rules.</param>
/// <param name="AssemblyPath"><c>Library/ScriptAssemblies/&lt;AssemblyName&gt;.dll</c> when loaded as an assembly.</param>
/// <param name="MetadataReferences">
/// Existing assembly files to reference: the project's own <c>&lt;Reference&gt;</c> hint paths and the assemblies of
/// referenced package projects that are loaded as assemblies.
/// </param>
/// <param name="ProjectReferences">Names of referenced projects that are loaded from sources.</param>
/// <param name="AnalyzerReferences">Analyzer and source generator assemblies the project file lists (existing files).</param>
/// <param name="AdditionalFiles">Additional files the project file lists.</param>
/// <param name="Defines">Preprocessor symbols.</param>
/// <param name="LangVersion">C# language version as written (<c>9.0</c>, <c>latest</c>…).</param>
/// <param name="Nullable">Nullable context as written (<c>enable</c>, <c>disable</c>…), or <c>null</c>.</param>
/// <param name="AllowUnsafe">Whether unsafe code is allowed.</param>
/// <param name="NoWarn">Suppressed diagnostic ids, normalized (<c>0169</c> becomes <c>CS0169</c>).</param>
public sealed record ProjectSpec(
    string Name,
    string AssemblyName,
    string CsprojPath,
    ProjectKind Kind,
    ProjectLoadMode LoadMode,
    ImmutableArray<string> Documents,
    ImmutableArray<string> UnlistedDocuments,
    string? AssemblyPath,
    ImmutableArray<string> MetadataReferences,
    ImmutableArray<string> ProjectReferences,
    ImmutableArray<string> AnalyzerReferences,
    ImmutableArray<string> AdditionalFiles,
    ImmutableArray<string> Defines,
    string LangVersion,
    string? Nullable,
    bool AllowUnsafe,
    ImmutableArray<string> NoWarn)
{
    /// <summary>Whether a Roslyn project exists for this project.</summary>
    public bool IsLoadedFromSources => LoadMode == ProjectLoadMode.Sources;
}

/// <summary>A project file Unilens does not use, with the reason.</summary>
public sealed record SkippedProject(string Name, string CsprojPath, string Reason);

/// <summary>An assembly definition (<c>.asmdef</c>) or assembly definition reference (<c>.asmref</c>) file.</summary>
/// <param name="Path">The file.</param>
/// <param name="IsReference">True for an <c>.asmref</c>.</param>
/// <param name="Name">For an <c>.asmdef</c>, the assembly name; <c>null</c> for an <c>.asmref</c>.</param>
/// <param name="Reference">For an <c>.asmref</c>, the referenced assembly name or <c>GUID:…</c>.</param>
/// <param name="Guid">The GUID from the <c>.meta</c> file next to it, or <c>null</c>.</param>
public sealed record AssemblyDefinitionFile(string Path, bool IsReference, string? Name, string? Reference, string? Guid);

/// <summary>
/// The project files of another working tree of the same git repository, which a model of a linked worktree without
/// project files of its own was read from (see docs/unity.md, "Git worktrees").
/// </summary>
/// <param name="DonorRoot">The Unity project root whose <c>.sln</c> and <c>.csproj</c> files were read.</param>
/// <param name="PackageMismatches">
/// Packages in use that the donor's <c>Packages/packages-lock.json</c> pins to another version or commit than the
/// worktree's, so their compiled assemblies or sources are the donor's version; sorted.
/// </param>
public sealed record BorrowedProjectFiles(string DonorRoot, ImmutableArray<string> PackageMismatches);

/// <summary>An immutable description of a Unity project's code, read from disk.</summary>
/// <param name="RootPath">The Unity project root (absolute, no trailing separator).</param>
/// <param name="SolutionPath">The solution file the project list came from, or <c>null</c> when every root <c>.csproj</c> was used.</param>
/// <param name="Projects">Projects in use: source projects and the package projects they need.</param>
/// <param name="SkippedProjects">Project files that are not used.</param>
/// <param name="MissingReferences">Referenced assembly files that do not exist.</param>
/// <param name="EditorConfigFiles">
/// <c>.editorconfig</c> files that apply: those above the root up to one with <c>root = true</c>, then the root's and
/// those below it, outermost first.
/// </param>
/// <param name="AssemblyDefinitions">Every <c>.asmdef</c> and <c>.asmref</c> under <c>Assets/</c> and <c>Packages/</c>.</param>
public sealed record ProjectModel(
    string RootPath,
    string? SolutionPath,
    ImmutableArray<ProjectSpec> Projects,
    ImmutableArray<SkippedProject> SkippedProjects,
    ImmutableArray<string> MissingReferences,
    ImmutableArray<string> EditorConfigFiles,
    ImmutableArray<AssemblyDefinitionFile> AssemblyDefinitions)
{
    /// <summary>Finds a project by name (ordinal, case-insensitive).</summary>
    public ProjectSpec? FindProject(string name) =>
        Projects.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Finds a project by assembly name (ordinal).</summary>
    public ProjectSpec? FindProjectByAssemblyName(string assemblyName) =>
        Projects.FirstOrDefault(p => string.Equals(p.AssemblyName, assemblyName, StringComparison.Ordinal));

    /// <summary>Projects that become Roslyn projects.</summary>
    public IEnumerable<ProjectSpec> LoadedProjects => Projects.Where(p => p.IsLoadedFromSources);

    /// <summary>
    /// The stamp each solution, project file and assembly definition had right before the loader read it. A file
    /// written after it was read therefore still differs from its stamp, and the workspace reloads the model for it.
    /// Empty when the loader does not record stamps.
    /// </summary>
    public ImmutableDictionary<string, Workspace.FileStamp> FileStamps { get; init; } =
        ImmutableDictionary.Create<string, Workspace.FileStamp>(PathComparer.Instance);

    /// <summary>
    /// Set when the project files came from another working tree of the git repository (the project is in a linked
    /// worktree without project files of its own); <c>null</c> when they are the root's own, or there are none.
    /// </summary>
    public BorrowedProjectFiles? Borrowed { get; init; }

    /// <summary>
    /// The folders besides the root whose <c>.sln</c> and <c>.csproj</c> files the model depends on, to be watched:
    /// for a project in a linked git worktree without project files of its own, the donor's root, or while no working
    /// tree has project files, the project's root in every other working tree. Empty otherwise.
    /// </summary>
    public ImmutableArray<string> ProjectFileFolders { get; init; } = [];

    /// <summary>
    /// Scripts under <c>Assets/</c> and <c>Packages/</c> that no loaded project takes: Unity's rules put them into an
    /// assembly the project files do not have (an assembly definition Unity has not written a project for yet, or one it
    /// does not compile). Sorted.
    /// </summary>
    public ImmutableArray<string> UnassignedSourceFiles { get; init; } = [];

    /// <summary>
    /// Every source file a project file lists, whether it exists or not, with the names of the projects loaded from
    /// sources that compile it (empty when only skipped or package projects list it). A script that appears later goes
    /// where these say before Unity's rules are asked, as at a load; a document that is not here was placed by the rules.
    /// </summary>
    public FrozenDictionary<string, ImmutableArray<string>> ListedSourceFiles { get; init; } =
        FrozenDictionary<string, ImmutableArray<string>>.Empty;
}
