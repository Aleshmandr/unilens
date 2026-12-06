using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Operations;
using Unilens.Output;
using Unilens.Symbols;
using Unilens.Unity;
using Unilens.Workspace;

namespace Unilens.Features.Navigation;

/// <summary>
/// <c>call_hierarchy</c>: who calls a method, constructor, property or event (incoming, through
/// <see cref="SymbolFinder.FindCallersAsync(ISymbol, Solution, CancellationToken)"/>, including calls through the
/// interface member or base member it implements or overrides), or what it calls (outgoing, from the operations of its
/// body), as an indented tree up to a depth.
/// </summary>
public sealed class CallHierarchy
{
    /// <summary>The deepest tree the tool builds.</summary>
    public const int MaxDepth = 4;

    private const int MaxCallSites = 3;

    private readonly ProjectSession _session;
    private readonly SymbolResolver _resolver;

    public CallHierarchy(ProjectSession session, SymbolResolver resolver)
    {
        _session = session;
        _resolver = resolver;
    }

    /// <summary>Resolves the query and builds the tree.</summary>
    /// <param name="solution">The solution snapshot.</param>
    /// <param name="query">The method, constructor, property or event.</param>
    /// <param name="outgoing">Calls the symbol makes rather than calls to it.</param>
    /// <param name="depth">Levels of the tree, 1 to <see cref="MaxDepth"/>.</param>
    /// <param name="limit">The most entries in the whole tree.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<string> BuildAsync(Solution solution, SymbolQuery query, bool outgoing, int depth, int limit, CancellationToken cancellationToken)
    {
        (SymbolResolution.Found? found, string? failure) = await NavigationSymbols.ResolveAsync(_resolver, solution, query, cancellationToken).ConfigureAwait(false);
        if (found is null)
        {
            return failure!;
        }

        ISymbol symbol = NavigationSymbols.Normalize(found.Symbol);
        if (symbol is not (IMethodSymbol or IPropertySymbol or IEventSymbol))
        {
            return $"{NavigationSymbols.Describe(symbol)} is not called: call_hierarchy works on methods, constructors, properties and events. Use find_references for other symbols.";
        }

        depth = Math.Clamp(depth, 1, MaxDepth);
        Walk walk = new(solution, limit <= 0 ? int.MaxValue : limit, cancellationToken);
        TextReport report = new(_session);
        if (outgoing)
        {
            report.Line($"Outgoing calls of {NavigationSymbols.Describe(symbol)}, depth {depth}:");
            if (!NavigationSymbols.IsInSource(symbol))
            {
                report.Line("It is declared in an assembly, so its body is not available.");
                return report.ToString();
            }

            await AppendOutgoingAsync(report, walk, symbol, 1, depth, [SymbolKey(symbol)]).ConfigureAwait(false);
        }
        else
        {
            report.Line($"Incoming calls to {NavigationSymbols.Describe(symbol)}, depth {depth}:");
            await AppendIncomingAsync(report, walk, symbol, 1, depth, [SymbolKey(symbol)]).ConfigureAwait(false);
            if (symbol is IMethodSymbol method && UnitySymbols.IsUnityMessage(method))
            {
                report.Line("Note: a Unity message; Unity calls it by name as well.");
            }
        }

        if (walk.Cut > 0)
        {
            report.Line($"… and {walk.Cut} more; raise limit or lower depth");
        }

        return report.ToString();
    }

    private async Task AppendIncomingAsync(TextReport report, Walk walk, ISymbol target, int level, int depth, HashSet<string> path)
    {
        IEnumerable<SymbolCallerInfo> callers = await SymbolFinder.FindCallersAsync(target, walk.Solution, walk.CancellationToken).ConfigureAwait(false);

        // Roslyn also reports callers of overrides and implementations of the target. Only a call through a member the
        // target overrides or implements can reach it, and only when it is dispatched (not base.Member()).
        HashSet<string> dispatchedTo = GetDispatchingMembers(target);
        List<(ISymbol Calling, ISymbol? Via, Location Location)> calls = [];
        foreach (SymbolCallerInfo caller in callers)
        {
            ISymbol? via = caller.IsDirect ? null : NavigationSymbols.Normalize(caller.CalledSymbol);

            // The copy of the target compiled into another project from a linked file is the target itself.
            if (via is not null && SymbolKey(via) == SymbolKey(target))
            {
                via = null;
            }

            if (via is not null && !dispatchedTo.Contains(SymbolKey(via)))
            {
                continue;
            }

            foreach (Location location in caller.Locations)
            {
                if (via is null || !IsBaseCall(location, walk.CancellationToken))
                {
                    calls.Add((NavigationSymbols.Normalize(caller.CallingSymbol), via, location));
                }
            }
        }

        List<Caller> grouped = [.. calls
            .GroupBy(c => SymbolKey(c.Calling))
            .Select(g => new Caller(
                g.First().Calling,
                SourcePlace.Distinct(g.Select(c => SourcePlace.From(c.Location, walk.Solution, _session))),
                g.All(c => c.Via is not null) ? g.First().Via : null))
            .Where(c => c.Sites.Count > 0)
            .OrderBy(c => c.Sites[0].Path, StringComparer.Ordinal)
            .ThenBy(c => c.Sites[0].Line)];

        string indent = new(' ', (level - 1) * 2);
        if (grouped.Count == 0)
        {
            if (level == 1)
            {
                report.Line("No callers in code.");
            }

            return;
        }

        for (int index = 0; index < grouped.Count; index++)
        {
            Caller caller = grouped[index];
            if (!walk.TryTake(grouped.Count - index))
            {
                return;
            }

            string key = SymbolKey(caller.Symbol);
            List<string> notes = [];
            if (caller.Via is not null)
            {
                notes.Add("via " + ShortName(caller.Via));
            }

            if (caller.Symbol is IMethodSymbol method && UnitySymbols.IsUnityMessage(method))
            {
                notes.Add("Unity message");
            }

            bool recursive = path.Contains(key);
            if (recursive)
            {
                notes.Add("recursive");
            }

            report.Line($"{indent}- {DescribeEntry(caller.Symbol)}{Notes(notes)}");
            report.List(caller.Sites, MaxCallSites, (r, site) => NavigationFormat.AppendPlace(r, site, indent: indent + "    "));
            if (level < depth && !recursive && caller.Symbol is IMethodSymbol or IPropertySymbol or IEventSymbol)
            {
                path.Add(key);
                await AppendIncomingAsync(report, walk, caller.Symbol, level + 1, depth, path).ConfigureAwait(false);
                path.Remove(key);
            }
        }
    }

    private async Task AppendOutgoingAsync(TextReport report, Walk walk, ISymbol caller, int level, int depth, HashSet<string> path)
    {
        List<Callee> callees = await CollectCalleesAsync(walk.Solution, caller, walk.CancellationToken).ConfigureAwait(false);
        string indent = new(' ', (level - 1) * 2);
        List<Callee> inSource = [.. callees.Where(c => NavigationSymbols.IsInSource(c.Symbol))];
        if (inSource.Count == 0 && level == 1)
        {
            report.Line("No calls to code of this project.");
        }

        for (int index = 0; index < inSource.Count; index++)
        {
            Callee callee = inSource[index];
            if (!walk.TryTake(inSource.Count - index))
            {
                return;
            }

            string key = SymbolKey(callee.Symbol);
            List<string> notes = [.. callee.Notes];
            bool recursive = path.Contains(key);
            if (recursive)
            {
                notes.Add("recursive");
            }

            SourcePlace? declaration = SourcePlace.OfDeclarations(callee.Symbol, walk.Solution, _session).FirstOrDefault();
            string sites = string.Join(", ", callee.Sites.Take(MaxCallSites).Select(s => $"{s.Line}:{s.Column}"))
                + (callee.Sites.Count > MaxCallSites ? $" +{callee.Sites.Count - MaxCallSites}" : string.Empty);
            report.Line($"{indent}- {DescribeEntry(callee.Symbol)}  {declaration?.Position}{Notes(notes)}  (at {sites})");
            if (level < depth && !recursive)
            {
                path.Add(key);
                await AppendOutgoingAsync(report, walk, callee.Symbol, level + 1, depth, path).ConfigureAwait(false);
                path.Remove(key);
            }
        }

        if (level == 1)
        {
            List<string> external = [.. callees.Where(c => !NavigationSymbols.IsInSource(c.Symbol))
                .GroupBy(c => c.Symbol.ContainingAssembly?.Name ?? "?")
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => $"{g.Key} ({string.Join(", ", g.Take(4).Select(c => ShortName(c.Symbol)))}{(g.Count() > 4 ? $", +{g.Count() - 4}" : string.Empty)})")];
            if (external.Count > 0)
            {
                report.Line("Also calls assemblies: " + string.Join("; ", external));
            }
        }
    }

    /// <summary>
    /// The members the symbol's bodies call, create or access (methods, constructors, properties, events, method
    /// groups), with the places in the body, in order of first use.
    /// </summary>
    internal async Task<List<Callee>> CollectCalleesAsync(Solution solution, ISymbol caller, CancellationToken cancellationToken)
    {
        Dictionary<string, Callee> callees = new(StringComparer.Ordinal);
        foreach (SyntaxReference reference in GetBodyReferences(caller))
        {
            SyntaxNode declaration = await reference.GetSyntaxAsync(cancellationToken).ConfigureAwait(false);
            if (solution.GetDocument(declaration.SyntaxTree) is not { } document
                || await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false) is not { } model)
            {
                continue;
            }

            foreach (SyntaxNode root in GetOperationRoots(declaration))
            {
                if (model.GetOperation(root, cancellationToken) is not { } operation)
                {
                    continue;
                }

                foreach (IOperation descendant in operation.DescendantsAndSelf())
                {
                    if (GetCallee(descendant) is not ({ } target, { } note))
                    {
                        continue;
                    }

                    ISymbol normalized = NavigationSymbols.Normalize(target);
                    string key = SymbolKey(normalized);
                    if (!callees.TryGetValue(key, out Callee? callee))
                    {
                        callee = new Callee(normalized, [], []);
                        callees[key] = callee;
                    }

                    if (note.Length > 0)
                    {
                        callee.Notes.Add(note);
                    }

                    if (SourcePlace.From(descendant.Syntax.GetLocation(), solution, _session) is { } place && !callee.Sites.Any(s => s.Key == place.Key))
                    {
                        callee.Sites.Add(place);
                    }
                }
            }
        }

        return [.. callees.Values];
    }

    private static IEnumerable<SyntaxReference> GetBodyReferences(ISymbol symbol) => symbol switch
    {
        IMethodSymbol { PartialImplementationPart: { } implementation } => implementation.DeclaringSyntaxReferences,
        _ => symbol.DeclaringSyntaxReferences,
    };

    /// <summary>The nodes whose operations hold executable code of a declaration.</summary>
    private static IEnumerable<SyntaxNode> GetOperationRoots(SyntaxNode declaration) => declaration switch
    {
        BaseMethodDeclarationSyntax method => [method],
        AccessorDeclarationSyntax accessor => [accessor],
        BasePropertyDeclarationSyntax property => [
            .. (property.AccessorList?.Accessors ?? []).Cast<SyntaxNode>(),
            .. property is PropertyDeclarationSyntax { ExpressionBody: { } arrow } ? [arrow.Expression] : Array.Empty<SyntaxNode>(),
            .. property is IndexerDeclarationSyntax { ExpressionBody: { } indexerArrow } ? [indexerArrow.Expression] : Array.Empty<SyntaxNode>(),
            .. property is PropertyDeclarationSyntax { Initializer: { } initializer } ? [initializer] : Array.Empty<SyntaxNode>()],
        LocalFunctionStatementSyntax local => new SyntaxNode?[] { local.Body, local.ExpressionBody?.Expression }.OfType<SyntaxNode>(),
        _ => [],
    };

    private static (ISymbol? Target, string? Note) GetCallee(IOperation operation)
    {
        switch (operation)
        {
            case IInvocationOperation invocation:
                return (invocation.TargetMethod, DispatchNote(invocation.TargetMethod, invocation.Instance));
            case IObjectCreationOperation { Constructor: { } constructor }:
                return (constructor, string.Empty);
            case IPropertyReferenceOperation property:
                return (property.Property, DispatchNote(property.Property, property.Instance));
            case IEventReferenceOperation @event:
                return (@event.Event, string.Empty);
            case IMethodReferenceOperation { Parent: not IInvocationOperation } methodGroup:
                return (methodGroup.Method, "method group");
            default:
                return (null, null);
        }
    }

    /// <summary><c>interface</c> or <c>virtual</c> when the call is dispatched at run time.</summary>
    private static string DispatchNote(ISymbol member, IOperation? instance)
    {
        if (instance is null || instance.Syntax is BaseExpressionSyntax)
        {
            return string.Empty;
        }

        if (member.ContainingType?.TypeKind == TypeKind.Interface)
        {
            return "interface";
        }

        return (member.IsVirtual || member.IsAbstract || member.IsOverride) && !member.IsSealed ? "virtual" : string.Empty;
    }

    /// <summary>The members a call can go through to reach <paramref name="target"/>: those it overrides and implements.</summary>
    private static HashSet<string> GetDispatchingMembers(ISymbol target)
    {
        HashSet<string> keys = new(StringComparer.Ordinal);
        for (ISymbol? current = target; current is not null; current = NavigationSymbols.GetOverridden(current)?.OriginalDefinition)
        {
            keys.Add(SymbolKey(current));
            foreach (ISymbol implemented in NavigationSymbols.GetImplementedInterfaceMembers(current))
            {
                keys.Add(SymbolKey(implemented.OriginalDefinition));
            }
        }

        return keys;
    }

    private static bool IsBaseCall(Location location, CancellationToken cancellationToken)
    {
        if (location.SourceTree?.GetRoot(cancellationToken) is not { } root)
        {
            return false;
        }

        SyntaxNode node = root.FindNode(location.SourceSpan, getInnermostNodeForTie: true);
        return node.Parent is MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax } access && access.Name == node;
    }

    private static string Notes(List<string> notes) =>
        notes.Count == 0 ? string.Empty : "  [" + string.Join(", ", notes.Distinct(StringComparer.Ordinal)) + "]";

    private static string ShortName(ISymbol symbol) =>
        symbol.ContainingType is { } type ? $"{type.Name}.{symbol.Name}" : symbol.Name;

    /// <summary>
    /// Identifies a symbol across compilations. A local function has no documentation id of its own and its name alone is not unique
    /// (two methods may each have a <c>Step</c>), so it is keyed by its containing member and declaration place.
    /// </summary>
    private static string SymbolKey(ISymbol symbol)
    {
        if (symbol is not IMethodSymbol { MethodKind: MethodKind.LocalFunction } && symbol.GetDocumentationCommentId() is { } id)
        {
            return symbol.Kind + "|" + id;
        }

        string place = symbol.DeclaringSyntaxReferences.FirstOrDefault() is { } reference
            ? reference.SyntaxTree.FilePath + ":" + reference.Span.Start.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : string.Empty;
        string container = symbol.ContainingSymbol is { } containing && containing is not INamespaceSymbol ? SymbolKey(containing) : string.Empty;
        return symbol.Kind + "|" + container + "/" + SymbolFormat.GetDocumentationId(symbol) + "@" + place;
    }

    /// <summary>The compact description of a caller or callee; a local function names the member it is in.</summary>
    private static string DescribeEntry(ISymbol symbol) =>
        symbol is IMethodSymbol { MethodKind: MethodKind.LocalFunction, ContainingSymbol: { } container }
            ? $"{NavigationSymbols.DescribeCompact(symbol)} in {ShortName(NavigationSymbols.Normalize(container))}"
            : NavigationSymbols.DescribeCompact(symbol);

    private sealed record Caller(ISymbol Symbol, List<SourcePlace> Sites, ISymbol? Via);

    /// <summary>A member called from a body: where, and how it is dispatched.</summary>
    internal sealed record Callee(ISymbol Symbol, HashSet<string> Notes, List<SourcePlace> Sites);

    /// <summary>The state of one tree: the solution, the entry budget and the cancellation.</summary>
    private sealed class Walk(Solution solution, int limit, CancellationToken cancellationToken)
    {
        private int _taken;

        public Solution Solution { get; } = solution;

        public CancellationToken CancellationToken { get; } = cancellationToken;

        /// <summary>Entries that did not fit the limit (at the levels where the limit was reached).</summary>
        public int Cut { get; private set; }

        /// <summary>Takes one entry from the budget; when it is spent, counts the rest of the list as cut.</summary>
        public bool TryTake(int remainingInList)
        {
            CancellationToken.ThrowIfCancellationRequested();
            if (_taken >= limit)
            {
                Cut += remainingInList;
                return false;
            }

            _taken++;
            return true;
        }
    }
}
