using System.ComponentModel;
using ModelContextProtocol.Server;
using Unilens.Features.Navigation;
using Unilens.Symbols;
using Unilens.Workspace;

namespace Unilens.Tools;

/// <summary>Navigation tools: find declarations, definitions, references, implementations and calls; describe and outline.</summary>
[McpServerToolType]
internal sealed class NavigationTools
{
    private const string Addressing =
        " Address the symbol by `symbol` (a name such as GameplaySystem, Type.Member such as GameplaySystem.RunTurnAsync, a " +
        "namespace-qualified name, an overload with parameter types such as TakeDamage(int), or a documentation id such as " +
        "M:PD.Foo.Bar(System.Int32)), or by `file` + `line` with `column` or the identifier `name` on that line (with neither, " +
        "the member declared on that line). An ambiguous name lists the candidates with their ids to pass back.";

    private const string SymbolDescription = "Symbol name, Type.Member, qualified name or documentation id. Omit when giving file and line.";
    private const string FileDescription = "File path relative to the project root (or absolute), with line.";
    private const string LineDescription = "1-based line in file.";
    private const string ColumnDescription = "1-based column in line (optional).";
    private const string NameDescription = "Identifier on the line to use instead of a column (optional).";
    private const string KindDescription = "Optional kind filter: type, class, struct, interface, enum, delegate, record, method, constructor, property, field, event, namespace or member.";

    private readonly ProjectSession _session;
    private readonly SymbolSearch _search;
    private readonly DefinitionFinder _definitions;
    private readonly ReferenceSearch _references;
    private readonly ImplementationSearch _implementations;
    private readonly CallHierarchy _calls;
    private readonly SymbolInfoReport _info;
    private readonly FileOutline _outline;

    public NavigationTools(
        ProjectSession session,
        SymbolSearch search,
        DefinitionFinder definitions,
        ReferenceSearch references,
        ImplementationSearch implementations,
        CallHierarchy calls,
        SymbolInfoReport info,
        FileOutline outline)
    {
        _session = session;
        _search = search;
        _definitions = definitions;
        _references = references;
        _implementations = implementations;
        _calls = calls;
        _info = info;
        _outline = outline;
    }

    [McpServerTool(Name = "find_symbol", ReadOnly = true, Idempotent = true)]
    [Description("Finds declarations (types and members) by name when you do not know where something is declared or its exact name. " +
        "Matches the exact name, a prefix, camel humps (GSys finds GameplaySystem) or a part of the name, best matches first and source " +
        "code before packages; Type.Member narrows members by their type. Lists kind, qualified name or signature and location.")]
    public async Task<string> FindSymbol(
        [Description("Name or part of it: GameplaySystem, Gameplay, GSys, Player.Take.")] string query,
        [Description(KindDescription)] string? kind = null,
        [Description("Most matches to list.")] int limit = 50,
        [Description("Also search package projects and referenced assemblies (UnityEngine, packages); slower.")] bool includePackages = false,
        CancellationToken cancellationToken = default)
    {
        ReadySolution ready = await ToolSupport.PrepareAsync(_session, null, cancellationToken).ConfigureAwait(false);
        if (!ready.IsReady)
        {
            return ready.NotReadyMessage!;
        }

        return await _search.FindAsync(ready.Solution!, query, kind, limit, includePackages, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(Name = "go_to_definition", ReadOnly = true, Idempotent = true)]
    [Description("Shows where a symbol is declared, with every part of a partial type or method. For a symbol from an assembly it " +
        "names the assembly file and, for a package, the package's source file. Use it on a usage (file, line and column or name) to " +
        "jump to what the code there refers to." + Addressing)]
    public async Task<string> GoToDefinition(
        [Description(SymbolDescription)] string? symbol = null,
        [Description(FileDescription)] string? file = null,
        [Description(LineDescription)] int? line = null,
        [Description(ColumnDescription)] int? column = null,
        [Description(NameDescription)] string? name = null,
        [Description(KindDescription)] string? kind = null,
        CancellationToken cancellationToken = default)
    {
        ReadySolution ready = await ToolSupport.PrepareAsync(_session, [file], cancellationToken).ConfigureAwait(false);
        if (!ready.IsReady)
        {
            return ready.NotReadyMessage!;
        }

        return await _definitions.FindAsync(ready.Solution!, SymbolQuery.FromArguments(symbol, file, line, column, name, kind), cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(Name = "find_references", ReadOnly = true, Idempotent = true)]
    [Description("Lists every place in code that uses a symbol, grouped by file, as line:col and the line's text: before changing or " +
        "removing it, or to learn how it is used. Marks writes [write], event subscriptions, constructions of a type [new] and uses " +
        "through a related member such as the interface method it implements [via …]. A type's references include `new T()` calls. " +
        "Unity calls by name (messages, UnityEvents in assets) are not code references; the tool notes them." + Addressing)]
    public async Task<string> FindReferences(
        [Description(SymbolDescription)] string? symbol = null,
        [Description(FileDescription)] string? file = null,
        [Description(LineDescription)] int? line = null,
        [Description(ColumnDescription)] int? column = null,
        [Description(NameDescription)] string? name = null,
        [Description(KindDescription)] string? kind = null,
        [Description("Also list the declarations, marked [declaration].")] bool includeDeclaration = false,
        [Description("Most references to list.")] int limit = 200,
        CancellationToken cancellationToken = default)
    {
        ReadySolution ready = await ToolSupport.PrepareAsync(_session, [file], cancellationToken).ConfigureAwait(false);
        if (!ready.IsReady)
        {
            return ready.NotReadyMessage!;
        }

        return await _references.FindAsync(ready.Solution!, SymbolQuery.FromArguments(symbol, file, line, column, name, kind), includeDeclaration, limit, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(Name = "find_implementations", ReadOnly = true, Idempotent = true)]
    [Description("Lists what implements or derives from a symbol: the types implementing an interface, classes deriving from a class " +
        "(MonoBehaviour works too), members implementing an interface member, overrides of a virtual or abstract member. Also shows a " +
        "type's base types and interfaces, and what a member overrides or implements." + Addressing)]
    public async Task<string> FindImplementations(
        [Description(SymbolDescription)] string? symbol = null,
        [Description(FileDescription)] string? file = null,
        [Description(LineDescription)] int? line = null,
        [Description(ColumnDescription)] int? column = null,
        [Description(NameDescription)] string? name = null,
        [Description(KindDescription)] string? kind = null,
        [Description("Include indirect results: types deriving from an implementing or derived type, overrides of overrides.")] bool transitive = true,
        [Description("Most entries per list.")] int limit = 100,
        CancellationToken cancellationToken = default)
    {
        ReadySolution ready = await ToolSupport.PrepareAsync(_session, [file], cancellationToken).ConfigureAwait(false);
        if (!ready.IsReady)
        {
            return ready.NotReadyMessage!;
        }

        return await _implementations.FindAsync(ready.Solution!, SymbolQuery.FromArguments(symbol, file, line, column, name, kind), transitive, limit, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(Name = "call_hierarchy", ReadOnly = true, Idempotent = true)]
    [Description("Shows who calls a method, constructor, property or event (direction incoming, including calls through the interface " +
        "or base member it implements or overrides, with each call site), or what it calls (outgoing: methods, constructors, properties " +
        "and events of this project's code, noting interface and virtual dispatch), as an indented tree. Use it to trace a flow." + Addressing)]
    public async Task<string> GetCallHierarchy(
        [Description(SymbolDescription)] string? symbol = null,
        [Description(FileDescription)] string? file = null,
        [Description(LineDescription)] int? line = null,
        [Description(ColumnDescription)] int? column = null,
        [Description(NameDescription)] string? name = null,
        [Description(KindDescription)] string? kind = null,
        [Description("incoming (callers) or outgoing (callees).")] string direction = "incoming",
        [Description("Levels of the tree, 1 to 4.")] int depth = 1,
        [Description("Most entries in the whole tree.")] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        string normalized = direction.Trim().ToLowerInvariant();
        if (normalized is not ("incoming" or "outgoing"))
        {
            return $"Unknown direction '{direction}'. Use incoming or outgoing.";
        }

        ReadySolution ready = await ToolSupport.PrepareAsync(_session, [file], cancellationToken).ConfigureAwait(false);
        if (!ready.IsReady)
        {
            return ready.NotReadyMessage!;
        }

        return await _calls.BuildAsync(ready.Solution!, SymbolQuery.FromArguments(symbol, file, line, column, name, kind), normalized == "outgoing", depth, limit, cancellationToken)
            .ConfigureAwait(false);
    }

    [McpServerTool(Name = "symbol_info", ReadOnly = true, Idempotent = true)]
    [Description("Describes one symbol: signature with modifiers, documentation id, containing type and project or assembly, " +
        "declarations, XML documentation, attributes; for a type its base types, interfaces and member counts; and Unity facts: " +
        "MonoBehaviour or ScriptableObject, script GUID from the .meta file, serialized fields with their serialized names, whether a " +
        "method is a Unity message, whether a field is serialized and under which name." + Addressing)]
    public async Task<string> GetSymbolInfo(
        [Description(SymbolDescription)] string? symbol = null,
        [Description(FileDescription)] string? file = null,
        [Description(LineDescription)] int? line = null,
        [Description(ColumnDescription)] int? column = null,
        [Description(NameDescription)] string? name = null,
        [Description(KindDescription)] string? kind = null,
        CancellationToken cancellationToken = default)
    {
        ReadySolution ready = await ToolSupport.PrepareAsync(_session, [file], cancellationToken).ConfigureAwait(false);
        if (!ready.IsReady)
        {
            return ready.NotReadyMessage!;
        }

        return await _info.DescribeAsync(ready.Solution!, SymbolQuery.FromArguments(symbol, file, line, column, name, kind), cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(Name = "file_outline", ReadOnly = true, Idempotent = true)]
    [Description("Outlines a C# file without reading it whole: namespaces, types and members as an indented tree with line numbers, " +
        "modifiers and short signatures, marking Unity component and asset types, serialized fields and Unity messages. Use it to find " +
        "the line of a member before reading or editing a part of a large file.")]
    public async Task<string> GetFileOutline(
        [Description("File path relative to the project root, or absolute.")] string file,
        CancellationToken cancellationToken = default)
    {
        ReadySolution ready = await ToolSupport.PrepareAsync(_session, [file], cancellationToken).ConfigureAwait(false);
        if (!ready.IsReady)
        {
            return ready.NotReadyMessage!;
        }

        return await _outline.OutlineAsync(ready.Solution!, file, cancellationToken).ConfigureAwait(false);
    }
}
