using System.ComponentModel;
using ModelContextProtocol.Server;
using Unilens.Features.Formatting;
using Unilens.Features.Refactoring;
using Unilens.Symbols;
using Unilens.Workspace;

namespace Unilens.Tools;

/// <summary>Refactoring and formatting tools: rename, safe delete, organize usings, format.</summary>
[McpServerToolType]
internal sealed class RefactoringTools
{
    private const string SymbolHelp =
        "The symbol: a name (Enemy, Enemy.TakeHit, Arena.Enemy.TakeHit, TakeHit(int, string)) or a documentation id " +
        "(M:Arena.Enemy.TakeHit(System.Int32)) for one exact overload. Or leave it out and give file + line.";

    private const string FileHelp = "With line: a file (relative to the project root or absolute) to address the symbol by position.";
    private const string LineHelp = "1-based line in file. Alone, the member declared on that line.";
    private const string ColumnHelp = "1-based column of the identifier on line.";
    private const string NameHelp = "The identifier on line, instead of a column.";
    private const string KindHelp = "Narrows a name: type, class, struct, interface, enum, method, constructor, property, field, event or member.";
    private const string PreviewHelp = "true: only report the files and edits, write nothing.";

    private readonly ProjectSession _session;
    private readonly RenameService _rename;
    private readonly SafeDeleteService _safeDelete;
    private readonly OrganizeUsingsService _organizeUsings;
    private readonly FormatDocumentService _format;

    public RefactoringTools(
        ProjectSession session,
        RenameService rename,
        SafeDeleteService safeDelete,
        OrganizeUsingsService organizeUsings,
        FormatDocumentService format)
    {
        _session = session;
        _rename = rename;
        _safeDelete = safeDelete;
        _organizeUsings = organizeUsings;
        _format = format;
    }

    [McpServerTool(Name = "rename_symbol", Destructive = true, Idempotent = false)]
    [Description("Renames a type, member, local or parameter everywhere in the project's source, then writes the files. Use it " +
        "instead of editing names by hand: it renames every reference, overrides and implementations, refuses a name that " +
        "conflicts with existing code, and follows Unity's rules: a MonoBehaviour/ScriptableObject file is renamed with its " +
        ".meta (GUID kept), a serialized field gets [FormerlySerializedAs] so assets keep their data, a type stored by " +
        "[SerializeReference] gets [MovedFrom], and it warns about Unity messages, UnityEvent calls in assets, string " +
        "literals that name the symbol and the name in inactive #if branches (code for other defines, which it cannot change). Address the symbol by name or documentation id (symbol), or by file + line (+ " +
        "column or name). Symbols from packages, assemblies and namespaces cannot be renamed. Run with preview=true first " +
        "for a widely used symbol.")]
    public async Task<string> RenameSymbol(
        [Description("The new name: a C# identifier (prefix @ to use a keyword).")] string newName,
        [Description(SymbolHelp)] string? symbol = null,
        [Description(FileHelp)] string? file = null,
        [Description(LineHelp)] int? line = null,
        [Description(ColumnHelp)] int? column = null,
        [Description(NameHelp)] string? name = null,
        [Description(KindHelp)] string? kind = null,
        [Description("Also rename the other overloads of a method.")] bool renameOverloads = false,
        [Description("Also rename the name inside string literals (FindProperty(\"…\"), Invoke(\"…\")).")] bool renameInStrings = false,
        [Description("Also rename the name inside comments.")] bool renameInComments = false,
        [Description(PreviewHelp)] bool preview = false,
        CancellationToken cancellationToken = default)
    {
        ReadySolution ready = await ToolSupport.PrepareAsync(_session, [file], cancellationToken).ConfigureAwait(false);
        if (!ready.IsReady)
        {
            return ready.NotReadyMessage;
        }

        SymbolQuery query = SymbolQuery.FromArguments(symbol, file, line, column, name, kind);
        RenameOptions options = new(renameOverloads, renameInStrings, renameInComments, preview);
        return await _rename.RenameAsync(ready.Solution, query, newName, options, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(Name = "safe_delete", Destructive = true, Idempotent = false)]
    [Description("Deletes a type or member only if nothing uses it, then writes the files. Use it to remove dead code: it " +
        "refuses and lists the references when code still uses the symbol (uses inside its own declaration do not " +
        "count), and refuses while scenes, prefabs or assets use a MonoBehaviour/ScriptableObject script. Unless " +
        "force=true it also refuses while assets hold data of a serialized field, call a method or property setter from a " +
        "UnityEvent, store a class by [SerializeReference], Unity calls the method as a message (Update, OnEnable…) or " +
        "through an attribute or base class ([RuntimeInitializeOnLoadMethod], [MenuItem], [InitializeOnLoad], " +
        "AssetPostprocessor…), deleting an enum member renumbers the members after it, or code in an inactive #if branch " +
        "names it. A member is removed " +
        "with its attributes and documentation comment; a type with all its partial parts, and a file left without types " +
        "is deleted with its .meta. Address the symbol by name or documentation id (symbol), or by file + line (+ column " +
        "or name).")]
    public async Task<string> SafeDelete(
        [Description(SymbolHelp)] string? symbol = null,
        [Description(FileHelp)] string? file = null,
        [Description(LineHelp)] int? line = null,
        [Description(ColumnHelp)] int? column = null,
        [Description(NameHelp)] string? name = null,
        [Description(KindHelp)] string? kind = null,
        [Description(PreviewHelp)] bool preview = false,
        [Description("Delete even though assets hold its data or call it by name, Unity calls it as a message or entry point, it renumbers an enum, inactive #if code names it, or the asset index could not check.")] bool force = false,
        [Description("How many references to list when the deletion is refused.")] int limit = 30,
        CancellationToken cancellationToken = default)
    {
        ReadySolution ready = await ToolSupport.PrepareAsync(_session, [file], cancellationToken).ConfigureAwait(false);
        if (!ready.IsReady)
        {
            return ready.NotReadyMessage;
        }

        SymbolQuery query = SymbolQuery.FromArguments(symbol, file, line, column, name, kind);
        return await _safeDelete.DeleteAsync(ready.Solution, query, new SafeDeleteOptions(preview, force, limit), cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(Name = "organize_usings", Destructive = true, Idempotent = true)]
    [Description("Removes unnecessary using directives (as the compiler sees them, counting <see cref> uses in documentation " +
        "comments) and sorts the rest as .editorconfig says (dotnet_sort_system_directives_first, " +
        "dotnet_separate_import_directive_groups), for files or a whole project. Usings stay where they are (top of the " +
        "file or inside the namespace) with their comments and blank-line groups. A using is kept when it is needed in any " +
        "project that compiles the file or when code in an inactive #if branch names something it imports. Use it after " +
        "edits that removed code, or to tidy a file before review.")]
    public async Task<string> OrganizeUsings(
        [Description("A C# file, relative to the project root or absolute.")] string? file = null,
        [Description("Several C# files.")] string[]? files = null,
        [Description("A project (Assembly-CSharp, an asmdef name): every file in it.")] string? project = null,
        [Description("Remove unnecessary usings.")] bool removeUnused = true,
        [Description("Sort the usings.")] bool sort = true,
        [Description(PreviewHelp)] bool preview = false,
        CancellationToken cancellationToken = default)
    {
        List<string> paths = Paths(file, files);
        ReadySolution ready = await ToolSupport.PrepareAsync(_session, paths, cancellationToken).ConfigureAwait(false);
        if (!ready.IsReady)
        {
            return ready.NotReadyMessage;
        }

        OrganizeUsingsOptions options = new(removeUnused, sort, preview);
        return await _organizeUsings.OrganizeAsync(ready.Solution, paths, project, options, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(Name = "format_document", Destructive = true, Idempotent = true)]
    [Description("Formats C# files, or a line range of one file, with Roslyn's formatter and the file's .editorconfig " +
        "(indent_style, indent_size, csharp_new_line_before_open_brace, spacing and wrapping options). Line endings " +
        "(end_of_line) and the final newline (insert_final_newline) follow .editorconfig when the file is written. " +
        "Attribute lists that share a line stay on it one space apart ([SerializeField] [Min(0f)]). Reports how many " +
        "lines changed. Use it after generating or pasting code.")]
    public async Task<string> FormatDocument(
        [Description("A C# file, relative to the project root or absolute.")] string? file = null,
        [Description("Several C# files.")] string[]? files = null,
        [Description("First line to format (1-based); only with a single file.")] int? startLine = null,
        [Description("Last line to format (1-based, inclusive); only with a single file.")] int? endLine = null,
        [Description(PreviewHelp)] bool preview = false,
        CancellationToken cancellationToken = default)
    {
        List<string> paths = Paths(file, files);
        ReadySolution ready = await ToolSupport.PrepareAsync(_session, paths, cancellationToken).ConfigureAwait(false);
        if (!ready.IsReady)
        {
            return ready.NotReadyMessage;
        }

        return await _format.FormatAsync(ready.Solution, paths, new FormatOptions(startLine, endLine, preview), cancellationToken).ConfigureAwait(false);
    }

    private static List<string> Paths(string? file, string[]? files) =>
        [.. new[] { file }.Concat(files ?? []).OfType<string>().Where(p => !string.IsNullOrWhiteSpace(p))];
}
