using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;
using Unilens.Features.Navigation;
using Unilens.Projects;
using Unilens.Workspace;

namespace Unilens.Symbols;

/// <summary>
/// Resolves a <see cref="SymbolQuery"/> against a solution snapshot: names (simple, partially or fully qualified,
/// members as <c>Type.Member</c>, generic arity optional), documentation comment ids, or a place in a file.
/// Name lookup is case-sensitive; case-insensitive and fuzzy matches are offered as suggestions.
/// </summary>
public sealed class SymbolResolver
{
    private static readonly string[] Kinds =
        ["type", "class", "struct", "interface", "enum", "delegate", "record", "method", "constructor", "property", "field", "event", "namespace", "member"];

    /// <summary>Type names without C# keywords, so <c>System.Int32</c> and <c>Int32</c> match an <c>int</c> parameter.</summary>
    private static readonly SymbolDisplayFormat ClrTypeFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.None);

    private readonly ProjectSession _session;

    public SymbolResolver(ProjectSession session)
    {
        _session = session;
    }

    /// <summary>Resolves <paramref name="query"/>; never throws for unknown names, files or positions.</summary>
    public async Task<SymbolResolution> ResolveAsync(Solution solution, SymbolQuery query, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query.Kind))
        {
            query = query with { Kind = null };
        }
        else if (!Kinds.Contains(query.Kind.Trim().ToLowerInvariant()))
        {
            return new SymbolResolution.NotFound($"Unknown kind '{query.Kind}'. Use one of: {string.Join(", ", Kinds)}.", []);
        }

        if (!string.IsNullOrWhiteSpace(query.File))
        {
            return await ResolvePositionAsync(solution, query, cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(query.Symbol))
        {
            return new SymbolResolution.NotFound("Give a symbol name (or documentation id), or a file with a line.", []);
        }

        string symbol = query.Symbol.Trim();
        return IsDocumentationId(symbol)
            ? await ResolveDocumentationIdAsync(solution, symbol, query.Kind, cancellationToken).ConfigureAwait(false)
            : await ResolveNameAsync(solution, symbol, query.Kind, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Text for an <see cref="SymbolResolution.Ambiguous"/> or <see cref="SymbolResolution.NotFound"/> result, for tools
    /// to return as is: the candidates with their ids, or the message with suggestions. Empty for <see cref="SymbolResolution.Found"/>.
    /// </summary>
    public string FormatFailure(SymbolResolution resolution, int limit = 20)
    {
        StringBuilder builder = new();
        switch (resolution)
        {
            case SymbolResolution.Ambiguous ambiguous:
                builder.Append(ambiguous.Candidates.Length).AppendLine(" symbols match. Pass one of these ids as the symbol:");
                foreach (ISymbol candidate in ambiguous.Candidates.Take(limit))
                {
                    builder.Append("  ").Append(SymbolFormat.GetDocumentationId(candidate)).Append("  ")
                        .Append(SymbolFormat.GetKind(candidate)).Append(' ')
                        .Append(SymbolFormat.GetSignature(candidate)).Append("  ")
                        .AppendLine(SymbolFormat.GetLocation(candidate, _session));
                }

                if (ambiguous.Candidates.Length > limit)
                {
                    builder.Append("  … and ").Append(ambiguous.Candidates.Length - limit).AppendLine(" more");
                }

                break;
            case SymbolResolution.NotFound notFound:
                builder.AppendLine(notFound.Message);
                if (!notFound.Suggestions.IsEmpty)
                {
                    builder.Append("Did you mean: ").AppendLine(string.Join(", ", notFound.Suggestions.Take(limit)));
                }

                if (notFound.Note is not null)
                {
                    builder.AppendLine(notFound.Note);
                }

                break;
        }

        return builder.ToString().TrimEnd();
    }

    private static bool IsDocumentationId(string symbol) =>
        symbol.Length > 2 && symbol[1] == ':' && "TMFPEN".Contains(symbol[0], StringComparison.Ordinal);

    private async Task<SymbolResolution> ResolveDocumentationIdAsync(Solution solution, string id, string? kind, CancellationToken cancellationToken)
    {
        List<(ISymbol Symbol, Project Project)> found = [];
        foreach (Project project in OrderedProjects(solution))
        {
            Compilation? compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
            if (compilation is null)
            {
                continue;
            }

            foreach (ISymbol symbol in DocumentationCommentId.GetSymbolsForDeclarationId(id, compilation))
            {
                found.Add((symbol, project));
            }
        }

        List<(ISymbol Symbol, Project Project)> matches = Deduplicate(found.Where(c => MatchesKind(c.Symbol, kind)));
        return matches.Count switch
        {
            0 => new SymbolResolution.NotFound(
                $"No symbol has the id '{id}'.",
                await SuggestAsync(solution, NameFromDocumentationId(id), cancellationToken).ConfigureAwait(false),
                _session.DescribeUnloadedScripts(NameFromDocumentationId(id))),
            1 => new SymbolResolution.Found(matches[0].Symbol, matches[0].Project),
            _ => new SymbolResolution.Ambiguous([.. Order(matches).Select(m => m.Symbol)]),
        };
    }

    private async Task<SymbolResolution> ResolveNameAsync(Solution solution, string text, string? kind, CancellationToken cancellationToken)
    {
        ParsedName? parsed = ParsedName.Parse(text);
        if (parsed is null)
        {
            return new SymbolResolution.NotFound($"'{text}' is not a symbol name.", []);
        }

        string? normalizedKind = string.IsNullOrWhiteSpace(kind) ? null : kind.Trim().ToLowerInvariant();
        List<(ISymbol Symbol, Project Project)> matches;
        if (parsed.IsExplicitConstructor)
        {
            matches = await FindConstructorsAsync(solution, parsed, kind, cancellationToken).ConfigureAwait(false);
        }
        else if (parsed.IsRepeatedName && normalizedKind == "constructor")
        {
            matches = await FindConstructorsAsync(solution, parsed, kind, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            matches = await FindMatchesAsync(solution, parsed.Segments, parsed.Segments[^1].Name, constructor: false, parsed.Parameters, kind, cancellationToken).ConfigureAwait(false);
            // "X.X" is a constructor unless it names a type X in a namespace X (a class named like its folder), which
            // the plain reading finds; a kind other than constructor asks for the plain reading only.
            if (parsed.IsRepeatedName && normalizedKind is null && !matches.Any(m => m.Symbol is not INamespaceSymbol))
            {
                List<(ISymbol Symbol, Project Project)> constructors = await FindConstructorsAsync(solution, parsed, kind, cancellationToken).ConfigureAwait(false);
                if (constructors.Count > 0)
                {
                    matches = constructors;
                }
            }
        }

        if (matches.Count == 1)
        {
            return new SymbolResolution.Found(matches[0].Symbol, matches[0].Project);
        }

        if (matches.Count > 1)
        {
            return new SymbolResolution.Ambiguous([.. Order(matches).Select(m => m.Symbol)]);
        }

        // A suggestion equal to the query names a symbol that exists but is not of the requested kind.
        string query = text.StartsWith("global::", StringComparison.Ordinal) ? text[8..] : text;
        ImmutableArray<string> suggestions = [.. (await SuggestAsync(solution, text, cancellationToken).ConfigureAwait(false))
            .Where(s => !string.Equals(s, query, StringComparison.Ordinal))];
        return new SymbolResolution.NotFound(
            $"No symbol named '{text}' was found{(normalizedKind is null ? string.Empty : $" of kind {normalizedKind}")}.",
            suggestions,
            _session.DescribeUnloadedScripts(query));
    }

    private Task<List<(ISymbol Symbol, Project Project)>> FindConstructorsAsync(Solution solution, ParsedName parsed, string? kind, CancellationToken cancellationToken) =>
        FindMatchesAsync(solution, [.. parsed.Segments.Take(parsed.Segments.Count - 1)], parsed.Segments[^2].Name, constructor: true, parsed.Parameters, kind, cancellationToken);

    private async Task<List<(ISymbol Symbol, Project Project)>> FindMatchesAsync(
        Solution solution,
        IReadOnlyList<NameSegment> segments,
        string lookupName,
        bool constructor,
        string? parameters,
        string? kind,
        CancellationToken cancellationToken)
    {
        List<(ISymbol Symbol, Project Project)> candidates = [];
        foreach (Project project in OrderedProjects(solution))
        {
            foreach (ISymbol symbol in await SymbolFinder.FindSourceDeclarationsAsync(project, lookupName, ignoreCase: false, SymbolFilter.All, cancellationToken).ConfigureAwait(false))
            {
                candidates.Add((symbol, project));
            }
        }

        List<(ISymbol Symbol, Project Project)> matches = Filter(candidates, segments, constructor, parameters, kind, ignoreCase: false);
        if (matches.Count == 0)
        {
            candidates.Clear();
            foreach (Project project in OrderedProjects(solution).Where(p => _session.GetProjectKind(p.Id) == ProjectKind.Source))
            {
                foreach (ISymbol symbol in await SymbolFinder.FindDeclarationsAsync(project, lookupName, ignoreCase: false, SymbolFilter.All, cancellationToken).ConfigureAwait(false))
                {
                    if (!symbol.Locations.Any(l => l.IsInSource))
                    {
                        candidates.Add((symbol, project));
                    }
                }

                // The declaration index of referenced assemblies holds types, not all their members: look members up
                // through their containing type.
                if (segments.Count >= 2 && !constructor)
                {
                    foreach (ISymbol container in await SymbolFinder.FindDeclarationsAsync(project, segments[^2].Name, ignoreCase: false, SymbolFilter.Type, cancellationToken).ConfigureAwait(false))
                    {
                        if (container is INamedTypeSymbol type && !type.Locations.Any(l => l.IsInSource))
                        {
                            candidates.AddRange(type.GetMembers(lookupName).Select(member => (member, project)));
                        }
                    }
                }

                matches = Filter(candidates, segments, constructor, parameters, kind, ignoreCase: false);
                if (matches.Count > 0)
                {
                    break;
                }
            }
        }

        return matches;
    }

    private static List<(ISymbol Symbol, Project Project)> Filter(
        List<(ISymbol Symbol, Project Project)> candidates,
        IReadOnlyList<NameSegment> segments,
        bool constructor,
        string? parameters,
        string? kind,
        bool ignoreCase)
    {
        IEnumerable<(ISymbol Symbol, Project Project)> matches = candidates
            .Where(c => MatchesQualification(c.Symbol, segments, ignoreCase));
        if (constructor)
        {
            matches = matches
                .Where(c => c.Symbol is INamedTypeSymbol)
                .SelectMany(c => ((INamedTypeSymbol)c.Symbol).InstanceConstructors
                    .Concat(((INamedTypeSymbol)c.Symbol).StaticConstructors)
                    .Where(m => !m.IsImplicitlyDeclared || ((INamedTypeSymbol)c.Symbol).InstanceConstructors.Length == 1)
                    .Select(m => ((ISymbol)m, c.Project)));
        }

        if (parameters is not null)
        {
            matches = matches.Where(c => MatchesParameters(c.Symbol, parameters));
        }

        List<(ISymbol Symbol, Project Project)> result = Deduplicate(matches.Where(c => MatchesKind(c.Symbol, kind)));
        if (kind is null && result.Any(r => r.Symbol is not INamespaceSymbol))
        {
            result.RemoveAll(r => r.Symbol is INamespaceSymbol);
        }

        return result;
    }

    private static bool MatchesQualification(ISymbol symbol, IReadOnlyList<NameSegment> segments, bool ignoreCase)
    {
        StringComparison comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        ISymbol? current = symbol;
        for (int index = segments.Count - 1; index >= 0; index--)
        {
            if (current is null || current is INamespaceSymbol { IsGlobalNamespace: true })
            {
                return false;
            }

            NameSegment segment = segments[index];
            if (!string.Equals(current.Name, segment.Name, comparison))
            {
                return false;
            }

            if (segment.Arity is { } arity && GetArity(current) != arity)
            {
                return false;
            }

            current = current.ContainingSymbol;
            // Nested namespaces are a chain of namespace symbols; the module and assembly are not part of a name.
            while (current is IModuleSymbol or IAssemblySymbol)
            {
                current = current.ContainingSymbol;
            }
        }

        return true;
    }

    private static int GetArity(ISymbol symbol) => symbol switch
    {
        INamedTypeSymbol type => type.Arity,
        IMethodSymbol method => method.Arity,
        _ => 0,
    };

    private static bool MatchesParameters(ISymbol symbol, string parameters)
    {
        ImmutableArray<IParameterSymbol> actual = symbol switch
        {
            IMethodSymbol method => method.Parameters,
            IPropertySymbol property => property.Parameters,
            _ => default,
        };
        if (actual.IsDefault)
        {
            return false;
        }

        string[] wanted = SplitTopLevel(parameters);
        if (wanted.Length != actual.Length)
        {
            return false;
        }

        for (int index = 0; index < wanted.Length; index++)
        {
            (string wantedType, RefKind? refKind) = ParseParameter(wanted[index]);
            if (refKind is { } wantedRefKind && actual[index].RefKind != wantedRefKind)
            {
                return false;
            }

            string expected = RemoveSpaces(wantedType);
            ITypeSymbol type = actual[index].Type;
            string minimal = RemoveSpaces(type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
            string full = RemoveSpaces(type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat));
            string qualified = RemoveSpaces(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)).Replace("global::", string.Empty, StringComparison.Ordinal);
            string metadata = RemoveSpaces(type.ToDisplayString(ClrTypeFormat));
            if (expected != minimal && expected != full && expected != qualified && expected != metadata
                && !qualified.EndsWith("." + expected, StringComparison.Ordinal) && !metadata.EndsWith("." + expected, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static string RemoveSpaces(string value) => value.Replace(" ", string.Empty, StringComparison.Ordinal);

    /// <summary>
    /// The type of one parameter as a query writes it, and its ref kind when the query names one. The tools print
    /// signatures with modifiers, names and default values (<c>out FlowTarget target</c>, <c>int count = 1</c>), so a
    /// parameter copied from their output is accepted as well as a bare type.
    /// </summary>
    private static (string Type, RefKind? RefKind) ParseParameter(string parameter)
    {
        string text = parameter.Trim();
        int defaultValue = IndexOfTopLevel(text, '=');
        if (defaultValue > 0)
        {
            text = text[..defaultValue].TrimEnd();
        }

        RefKind? refKind = null;
        while (true)
        {
            int space = text.IndexOfAny([' ', '\t']);
            if (space < 0)
            {
                break;
            }

            string word = text[..space];
            RefKind? modifier = word switch
            {
                "ref" => RefKind.Ref,
                "out" => RefKind.Out,
                "in" => RefKind.In,
                _ => null,
            };
            if (modifier is not null)
            {
                refKind = modifier;
            }
            else if (word == "readonly" && refKind == RefKind.Ref)
            {
                refKind = RefKind.RefReadOnlyParameter;
            }
            else if (word is not ("this" or "params" or "scoped"))
            {
                break;
            }

            text = text[(space + 1)..].TrimStart();
        }

        // A trailing parameter name: the last word after a space outside brackets.
        int nameStart = LastIndexOfTopLevelSpace(text);
        if (nameStart > 0 && SyntaxFacts.IsValidIdentifier(text[(nameStart + 1)..].TrimStart('@')))
        {
            text = text[..nameStart].TrimEnd();
        }

        return (text, refKind);
    }

    private static int IndexOfTopLevel(string value, char wanted)
    {
        int depth = 0;
        for (int index = 0; index < value.Length; index++)
        {
            char character = value[index];
            if (character is '<' or '[' or '(')
            {
                depth++;
            }
            else if (character is '>' or ']' or ')')
            {
                depth--;
            }
            else if (character == wanted && depth == 0)
            {
                return index;
            }
        }

        return -1;
    }

    private static int LastIndexOfTopLevelSpace(string value)
    {
        int depth = 0;
        for (int index = value.Length - 1; index >= 0; index--)
        {
            char character = value[index];
            if (character is '>' or ']' or ')')
            {
                depth++;
            }
            else if (character is '<' or '[' or '(')
            {
                depth--;
            }
            else if (character is ' ' or '\t' && depth == 0)
            {
                return index;
            }
        }

        return -1;
    }

    private static bool MatchesKind(ISymbol symbol, string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
        {
            return true;
        }

        return kind.Trim().ToLowerInvariant() switch
        {
            "type" => symbol is INamedTypeSymbol,
            "class" => symbol is INamedTypeSymbol { TypeKind: TypeKind.Class },
            "struct" => symbol is INamedTypeSymbol { TypeKind: TypeKind.Struct },
            "interface" => symbol is INamedTypeSymbol { TypeKind: TypeKind.Interface },
            "enum" => symbol is INamedTypeSymbol { TypeKind: TypeKind.Enum },
            "delegate" => symbol is INamedTypeSymbol { TypeKind: TypeKind.Delegate },
            "record" => symbol is INamedTypeSymbol { IsRecord: true },
            "method" => symbol is IMethodSymbol { MethodKind: not (MethodKind.Constructor or MethodKind.StaticConstructor) },
            "constructor" => symbol is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor },
            "property" => symbol is IPropertySymbol,
            "field" => symbol is IFieldSymbol,
            "event" => symbol is IEventSymbol,
            "namespace" => symbol is INamespaceSymbol,
            "member" => symbol is IMethodSymbol or IPropertySymbol or IFieldSymbol or IEventSymbol,
            _ => false,
        };
    }

    private static List<(ISymbol Symbol, Project Project)> Deduplicate(IEnumerable<(ISymbol Symbol, Project Project)> symbols)
    {
        Dictionary<string, (ISymbol Symbol, Project Project)> unique = new(StringComparer.Ordinal);
        foreach ((ISymbol symbol, Project project) in symbols)
        {
            ISymbol definition = Normalize(symbol);
            string key = (definition.ContainingAssembly?.Name ?? string.Empty) + "|" + SymbolFormat.GetDocumentationId(definition)
                + "|" + (definition is INamespaceSymbol ? string.Empty : definition.Kind.ToString());
            if (definition is INamespaceSymbol)
            {
                key = "namespace|" + SymbolFormat.GetQualifiedName(definition);
            }

            if (!unique.TryGetValue(key, out (ISymbol Symbol, Project Project) existing)
                || (!existing.Symbol.Locations.Any(l => l.IsInSource) && definition.Locations.Any(l => l.IsInSource)))
            {
                unique[key] = (definition, project);
            }
        }

        // A file linked into several projects declares the same symbol in each assembly: one declaration, one match.
        return [.. unique.Values.DistinctBy(u => SymbolFormat.GetSourceLocation(u.Symbol) is { SourceTree: { } tree } location
            ? $"{tree.FilePath}@{location.SourceSpan.Start}|{SymbolFormat.GetDocumentationId(u.Symbol)}|{u.Symbol.Kind}"
            : $"{u.Symbol.ContainingAssembly?.Name}|{SymbolFormat.GetDocumentationId(u.Symbol)}|{u.Symbol.Kind}")];
    }

    private static ISymbol Normalize(ISymbol symbol) => symbol switch
    {
        IMethodSymbol { ReducedFrom: { } reduced } => reduced.OriginalDefinition,
        _ => symbol.OriginalDefinition,
    };

    /// <summary>
    /// Candidates in an order that depends only on the declarations, never on the order of documents in a project (a
    /// file removed and added again moves to the end): source before metadata, source projects before packages, then by
    /// file and position, or by assembly for metadata, then by documentation id.
    /// </summary>
    private IEnumerable<(ISymbol Symbol, Project Project)> Order(IEnumerable<(ISymbol Symbol, Project Project)> matches) =>
        matches
            .Select(m => (Match: m, Location: SymbolFormat.GetSourceLocation(m.Symbol)))
            .OrderBy(m => m.Location is null ? 1 : 0)
            .ThenBy(m => _session.GetProjectKind(m.Match.Project.Id) == ProjectKind.Source ? 0 : 1)
            .ThenBy(m => m.Location?.SourceTree?.FilePath ?? m.Match.Symbol.ContainingAssembly?.Name ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(m => m.Location?.SourceSpan.Start ?? 0)
            .ThenBy(m => SymbolFormat.GetDocumentationId(m.Match.Symbol), StringComparer.Ordinal)
            .ThenBy(m => m.Match.Symbol.Kind)
            .Select(m => m.Match);

    private IEnumerable<Project> OrderedProjects(Solution solution) =>
        solution.Projects.OrderBy(p => _session.GetProjectKind(p.Id) == ProjectKind.Source ? 0 : 1)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase);

    private async Task<ImmutableArray<string>> SuggestAsync(Solution solution, string text, CancellationToken cancellationToken)
    {
        ParsedName? parsed = ParsedName.Parse(text);
        if (parsed is null)
        {
            return [];
        }

        string name = parsed.Segments[^1].Name;
        List<string> suggestions = [];
        List<(ISymbol Symbol, Project Project)> insensitive = [];
        List<(ISymbol Symbol, Project Project)> sameName = [];
        foreach (Project project in OrderedProjects(solution))
        {
            foreach (ISymbol symbol in await SymbolFinder.FindSourceDeclarationsAsync(project, name, ignoreCase: true, SymbolFilter.TypeAndMember, cancellationToken).ConfigureAwait(false))
            {
                sameName.Add((symbol, project));
                if (MatchesQualification(symbol, parsed.Segments, ignoreCase: true))
                {
                    insensitive.Add((symbol, project));
                }
            }
        }

        suggestions.AddRange(Rank(Deduplicate(insensitive), text).Select(s => SymbolFormat.GetQualifiedName(s.Symbol)));
        suggestions.AddRange(Rank(Deduplicate(sameName), text).Select(s => SymbolFormat.GetQualifiedName(s.Symbol)));
        if (suggestions.Count < 10 && name.Length >= 3)
        {
            // Every pattern match, ranked, so the suggestions do not depend on the order of projects and documents.
            IEnumerable<ISymbol> similar = await SymbolFinder.FindSourceDeclarationsWithPatternAsync(solution, name, SymbolFilter.TypeAndMember, cancellationToken).ConfigureAwait(false);
            suggestions.AddRange(similar
                .Select(symbol => (Symbol: symbol, QualifiedName: SymbolFormat.GetQualifiedName(symbol)))
                .DistinctBy(s => s.QualifiedName, StringComparer.Ordinal)
                .OrderBy(s => NameMatcher.Rank(s.Symbol.Name, name) ?? int.MaxValue)
                .ThenBy(s => s.Symbol is INamedTypeSymbol ? 0 : 1)
                .ThenBy(s => s.Symbol.Name.Length)
                .ThenBy(s => s.QualifiedName, StringComparer.Ordinal)
                .Select(s => s.QualifiedName));
        }

        return [.. suggestions.Distinct(StringComparer.Ordinal).Take(10)];
    }

    /// <summary>
    /// The likeliest meaning first, before the list is cut to ten: a name equal to the query but for case, then types
    /// before members (the class rather than its many same-named fields), then source before packages.
    /// </summary>
    private IEnumerable<(ISymbol Symbol, Project Project)> Rank(IEnumerable<(ISymbol Symbol, Project Project)> candidates, string text) =>
        candidates
            .OrderBy(c => string.Equals(SymbolFormat.GetQualifiedName(c.Symbol), text, StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Symbol.Name, text, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(c => c.Symbol is INamedTypeSymbol ? 0 : 1)
            .ThenBy(c => _session.GetProjectKind(c.Project.Id) == ProjectKind.Source ? 0 : 1)
            .ThenBy(c => SymbolFormat.GetQualifiedName(c.Symbol), StringComparer.Ordinal);

    private static string NameFromDocumentationId(string id)
    {
        string name = id[2..];
        int parenthesis = name.IndexOf('(', StringComparison.Ordinal);
        return parenthesis >= 0 ? name[..parenthesis] : name;
    }

    private async Task<SymbolResolution> ResolvePositionAsync(Solution solution, SymbolQuery query, CancellationToken cancellationToken)
    {
        string file = query.File!;
        ImmutableArray<Document> documents = _session.FindDocuments(solution, file);
        if (documents.IsEmpty)
        {
            string full = _session.ToAbsolutePath(file);
            return new SymbolResolution.NotFound(
                File.Exists(full)
                    ? _session.DescribeFileNotLoaded(full) ?? $"{_session.ToRelativePath(full)} is not part of any loaded project."
                    : _session.DescribeMissingFile(file),
                []);
        }

        if (query.Line is not { } line)
        {
            return new SymbolResolution.NotFound("Give a line (1-based) with the file.", []);
        }

        Document document = documents[0];
        SourceText text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        string relative = _session.ToRelativePath(document.FilePath!);
        if (line < 1 || line > text.Lines.Count)
        {
            return new SymbolResolution.NotFound($"{relative} has {text.Lines.Count} lines; line {line} does not exist.", []);
        }

        TextLine textLine = text.Lines[line - 1];
        string lineText = textLine.ToString().Trim();
        SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        SemanticModel? model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (root is null || model is null)
        {
            return new SymbolResolution.NotFound($"{relative} has no syntax tree.", []);
        }

        List<ISymbol> symbols = [];
        if (query.Column is { } column)
        {
            int position = textLine.Start + Math.Clamp(column - 1, 0, Math.Max(0, textLine.Span.Length - 1));
            if (await FindSymbolAtAsync(document, root, model, position, cancellationToken).ConfigureAwait(false) is { } symbol)
            {
                symbols.Add(symbol);
            }

            if (symbols.Count == 0)
            {
                return new SymbolResolution.NotFound($"No symbol at {relative}:{line}:{column}: {lineText}", []);
            }
        }
        else if (!string.IsNullOrWhiteSpace(query.Name))
        {
            string name = query.Name.Trim();
            foreach (SyntaxToken token in root.DescendantTokens(textLine.Span).Where(t => t.Span.IntersectsWith(textLine.Span)))
            {
                if (token.ValueText == name || token.Text == name)
                {
                    if (await FindSymbolAtAsync(document, root, model, token.SpanStart, cancellationToken).ConfigureAwait(false) is { } symbol)
                    {
                        symbols.Add(symbol);
                    }
                }
            }

            if (symbols.Count == 0)
            {
                return new SymbolResolution.NotFound($"No symbol named '{name}' on {relative}:{line}: {lineText}", []);
            }
        }
        else
        {
            foreach (SyntaxNode node in root.DescendantNodes(textLine.Span))
            {
                if (model.GetDeclaredSymbol(node, cancellationToken) is { } declared
                    && declared.Locations.Any(l => l.IsInSource && l.SourceTree == model.SyntaxTree && textLine.Span.Contains(l.SourceSpan.Start)))
                {
                    symbols.Add(declared);
                }
            }

            if (symbols.Count == 0)
            {
                return new SymbolResolution.NotFound($"Nothing is declared on {relative}:{line}; give a column or a name. Line: {lineText}", []);
            }

            // "void Heal(int amount)" declares a method and a parameter; the line means the method.
            if (symbols.Any(s => s is not (IParameterSymbol or ITypeParameterSymbol or ILocalSymbol or IRangeVariableSymbol)))
            {
                symbols.RemoveAll(s => s is IParameterSymbol or ITypeParameterSymbol or ILocalSymbol or IRangeVariableSymbol);
            }
        }

        List<(ISymbol Symbol, Project Project)> matches = Deduplicate(symbols
            .Where(s => MatchesKind(s, query.Kind))
            .Select(s => (s, ProjectOf(solution, s) ?? document.Project)));
        return matches.Count switch
        {
            0 => new SymbolResolution.NotFound($"No {query.Kind} at {relative}:{line}: {lineText}", []),
            1 => new SymbolResolution.Found(matches[0].Symbol, matches[0].Project),
            _ => new SymbolResolution.Ambiguous([.. Order(matches).Select(m => m.Symbol)]),
        };
    }

    private static async Task<ISymbol?> FindSymbolAtAsync(Document document, SyntaxNode root, SemanticModel model, int position, CancellationToken cancellationToken)
    {
        ISymbol? symbol = await SymbolFinder.FindSymbolAtPositionAsync(document, position, cancellationToken).ConfigureAwait(false);
        if (symbol is not null)
        {
            return symbol;
        }

        SyntaxToken token = root.FindToken(position);
        for (SyntaxNode? node = token.Parent; node is not null; node = node.Parent)
        {
            if (model.GetDeclaredSymbol(node, cancellationToken) is { } declared)
            {
                return declared;
            }

            if (node is Microsoft.CodeAnalysis.CSharp.Syntax.StatementSyntax or Microsoft.CodeAnalysis.CSharp.Syntax.MemberDeclarationSyntax)
            {
                break;
            }
        }

        return null;
    }

    private static Project? ProjectOf(Solution solution, ISymbol symbol)
    {
        Location? location = SymbolFormat.GetSourceLocation(symbol.OriginalDefinition);
        return location?.SourceTree is { } tree ? solution.GetDocument(tree)?.Project : null;
    }

    private static string[] SplitTopLevel(string value)
    {
        List<string> parts = [];
        int depth = 0;
        int start = 0;
        for (int index = 0; index < value.Length; index++)
        {
            switch (value[index])
            {
                case '<' or '[' or '(':
                    depth++;
                    break;
                case '>' or ']' or ')':
                    depth--;
                    break;
                case ',' when depth == 0:
                    parts.Add(value[start..index].Trim());
                    start = index + 1;
                    break;
            }
        }

        string last = value[start..].Trim();
        if (last.Length > 0 || parts.Count > 0)
        {
            parts.Add(last);
        }

        return [.. parts];
    }

    private sealed record NameSegment(string Name, int? Arity);

    /// <summary>A dotted name split into segments, with generic arity and an optional parameter list.</summary>
    private sealed record ParsedName(IReadOnlyList<NameSegment> Segments, string? Parameters)
    {
        /// <summary>The name ends in <c>.ctor</c>, <c>#ctor</c> or <c>ctor</c>.</summary>
        public bool IsExplicitConstructor => Segments.Count >= 2 && Segments[^1].Name is ".ctor" or "#ctor" or "ctor";

        /// <summary>The last two segments are the same name: <c>Type.Type</c>, a constructor, or a type in a namespace of its name.</summary>
        public bool IsRepeatedName => Segments.Count >= 2 && Segments[^1].Name == Segments[^2].Name;

        public static ParsedName? Parse(string text)
        {
            string value = text.Trim();
            if (value.StartsWith("global::", StringComparison.Ordinal))
            {
                value = value[8..];
            }

            string? parameters = null;
            int open = IndexOfTopLevel(value, '(');
            if (open >= 0)
            {
                int close = value.LastIndexOf(')');
                parameters = close > open ? value[(open + 1)..close] : value[(open + 1)..];
                value = value[..open];
            }

            value = value.Replace(".#ctor", "..ctor", StringComparison.Ordinal);
            List<NameSegment> segments = [];
            int depth = 0;
            int start = 0;
            for (int index = 0; index <= value.Length; index++)
            {
                char character = index < value.Length ? value[index] : '.';
                if (character == '<')
                {
                    depth++;
                }
                else if (character == '>')
                {
                    depth--;
                }
                else if (character == '.' && depth == 0)
                {
                    if (index + 1 < value.Length && value[index + 1] == '.' )
                    {
                        // "Type..ctor": the second dot starts the constructor name.
                        if (index > start)
                        {
                            segments.Add(ParseSegment(value[start..index]));
                        }

                        start = index + 1;
                        index++;
                        continue;
                    }

                    if (index > start)
                    {
                        segments.Add(ParseSegment(value[start..index]));
                    }

                    start = index + 1;
                }
            }

            if (segments.Count == 0 || segments.Any(s => s.Name.Length == 0))
            {
                return null;
            }

            return new ParsedName(segments, parameters);
        }

        private static NameSegment ParseSegment(string segment)
        {
            string name = segment.Trim();
            int? arity = null;
            int angle = name.IndexOf('<', StringComparison.Ordinal);
            if (angle >= 0)
            {
                string arguments = name[(angle + 1)..].TrimEnd('>');
                arity = SplitTopLevel(arguments).Length;
                name = name[..angle];
            }

            int tick = name.IndexOf('`', StringComparison.Ordinal);
            if (tick >= 0)
            {
                arity = int.TryParse(name[(tick + 1)..], out int parsed) ? parsed : null;
                name = name[..tick];
            }

            if (name.StartsWith('@'))
            {
                name = name[1..];
            }

            return new NameSegment(name, arity);
        }

        private static int IndexOfTopLevel(string value, char character)
        {
            int depth = 0;
            for (int index = 0; index < value.Length; index++)
            {
                if (value[index] == '<')
                {
                    depth++;
                }
                else if (value[index] == '>')
                {
                    depth--;
                }
                else if (value[index] == character && depth == 0)
                {
                    return index;
                }
            }

            return -1;
        }
    }
}
