using Unilens.Projects;

namespace Unilens.Daemon;

/// <summary>
/// The MCP server instructions a daemon sends in its <c>initialize</c> result: when a coding agent working in the project
/// should use which tool. Claude Code puts them into the model's context at the start of a session, also while the tools
/// themselves wait behind its tool search, and cuts them at a limit, so the rules that matter most come first.
/// </summary>
internal static class ProjectInstructions
{
    /// <summary>
    /// The smallest limit for server instructions in current Claude Code versions: 2,048 characters before version 2.1.296,
    /// 4,096 from it. Text past the limit is cut.
    /// </summary>
    public const int MaxLength = 2048;

    private const string RootPlaceholder = "{root}";

    private const string Template = """
        Unity project at {root}; tool paths are relative to it. Unilens has this project's C# loaded exactly as Unity compiles it and reads its scenes, prefabs and .meta files. Use it for every C# task in this project; for .cs files outside it, such as other folders of the repository, use grep and Read.
        - Find code with find_symbol, go_to_definition, find_references, find_implementations, call_hierarchy and symbol_info rather than grep: their answers are exact. Run file_outline before reading a large .cs file, then read only the lines you need. Use grep for comments, strings, YAML and shaders.
        - Address a symbol by name (Player, Player.TakeDamage), documentation id, or file + line. An ambiguous name lists its candidates.
        - Rename a type, member, field, local or parameter only with rename_symbol, never by hand: it renames the script file with its .meta and keeps serialized data. Run it with preview: true first when the rename is wide or touches serialized fields. Remove a type or member with safe_delete, not by deleting its code.
        - Before you change or remove a serialized field, a script class or a public method, see which assets use it with find_serialized_field_usages or find_asset_references.
        - Edit .cs files with your edit tool (Edit, Write), not sed, heredocs or scripts: only then do their compiler errors, and those they cause in other files, arrive as hook context; fix them. After any other edit of a .cs file, run get_diagnostics on it. Before you finish a C# change, run get_diagnostics on the changed files with includeDependents: true.
        - If your client defers these tools, load them all with one tool search for "unilens" with max_results 30 (the default is 5). If a tool says no C# is loaded, use grep and Read. Call workspace_status when results look wrong.
        """;

    private const string WithoutProjectFilesTemplate = """
        Unity project at {root}, but Unity has not generated its .sln and .csproj files here (a fresh clone or a git worktree has none), so Unilens has no C# loaded and its code tools find nothing. Use grep and Read for C# in this session. Unity writes the files when it opens the project (or with Preferences > External Tools > Regenerate project files); Unilens then loads them by itself, and workspace_status shows the projects.
        """;

    private const string WorktreeWithoutProjectFilesTemplate = """
        Unity project at {root}, in a git worktree, but Unity has not generated its .sln and .csproj files here nor in any other working tree of this repository, so Unilens has no C# loaded and its code tools find nothing. Use grep and Read for C# in this session. Unity writes the files when it opens the project, here or in another working tree (or with Preferences > External Tools > Regenerate project files); Unilens then loads them by itself, borrowing those of another working tree, and workspace_status shows the projects.
        """;

    /// <summary>
    /// The instructions for a connection to the daemon of <paramref name="projectRoot"/>: <see cref="Build"/>, or
    /// <see cref="BuildWithoutProjectFiles"/> while Unity has written no project files there and, for a git worktree,
    /// no other working tree of the repository has any to borrow, since every code tool would then answer as if the code
    /// did not exist.
    /// </summary>
    public static string For(string projectRoot)
    {
        if (UnityProjectLoader.HasProjectFiles(projectRoot))
        {
            return Build(projectRoot);
        }

        WorktreeProjectFiles? worktree = WorktreeProjectFiles.Find(projectRoot);
        if (worktree?.FindDonor() is not null)
        {
            return Build(projectRoot);
        }

        // The daemon watches the other working trees that hold the project, and borrows the first files one of them gets.
        return BuildWithoutProjectFiles(projectRoot, inWorktreeWithOthers: worktree is { Others.IsEmpty: false });
    }

    /// <summary>The instructions for the project at <paramref name="projectRoot"/>.</summary>
    public static string Build(string projectRoot) => Template.Replace(RootPlaceholder, projectRoot, StringComparison.Ordinal);

    /// <summary>
    /// The instructions for a project without the <c>.sln</c> and <c>.csproj</c> files Unity generates. With
    /// <paramref name="inWorktreeWithOthers"/>, for a git worktree whose repository has other working trees that hold
    /// the project, none of which has them either: opening the project in Unity in any of them loads this one too.
    /// </summary>
    public static string BuildWithoutProjectFiles(string projectRoot, bool inWorktreeWithOthers = false) =>
        (inWorktreeWithOthers ? WorktreeWithoutProjectFilesTemplate : WithoutProjectFilesTemplate).Replace(RootPlaceholder, projectRoot, StringComparison.Ordinal);
}
