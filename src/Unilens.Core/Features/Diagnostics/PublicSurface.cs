using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Unilens.Features.Diagnostics;

/// <summary>
/// What a file declares that other files can see: types and members with their signatures (modifiers, types,
/// parameters, base lists, accessors), but no bodies, comments or formatting. Two surfaces of a file differ only when
/// an edit can change how other files compile, so an edit inside method bodies leaves the surface equal. Read from
/// syntax alone, so it is cheap and needs no compilation.
/// </summary>
/// <remarks>
/// A private member counts only when its type is partial (another file may hold a part). Global using directives and
/// <c>[assembly: InternalsVisibleTo]</c> count as a change of every file of the project. Attributes count only when
/// they change how other files compile (<c>Obsolete</c>, <c>AttributeUsage</c>, <c>Conditional</c>). The namespaces a
/// file declares count too, so a renamed namespace reaches the files that only import it.
/// </remarks>
internal sealed class PublicSurface
{
    /// <summary>The search name standing for "every document of the project" (a global using changed).</summary>
    public const string AllDocuments = "*";

    private readonly FrozenDictionary<string, Group> _groups;

    private PublicSurface(FrozenDictionary<string, Group> groups)
    {
        _groups = groups;
    }

    /// <summary>A surface with nothing declared.</summary>
    public static PublicSurface Empty { get; } = new(FrozenDictionary<string, Group>.Empty);

    /// <summary>The number of declaration groups (a type, or a member name of a type with all its overloads).</summary>
    public int Count => _groups.Count;

    /// <summary>Reads the surface of a syntax tree.</summary>
    public static PublicSurface Read(SyntaxNode root, CancellationToken cancellationToken)
    {
        Dictionary<string, GroupBuilder> groups = new(StringComparer.Ordinal);
        Reader reader = new(groups, cancellationToken);
        reader.VisitMembers(root.ChildNodes(), container: string.Empty, containerName: null, visible: true, containerIsPartial: false, containerIsInterface: false);
        foreach (UsingDirectiveSyntax directive in root.ChildNodes().OfType<UsingDirectiveSyntax>().Where(u => u.GlobalKeyword != default))
        {
            Add(groups, "global using", Signature(directive), "global using", [AllDocuments]);
        }

        // Friend assemblies compile against the internals of the project: every document of its dependents may change.
        foreach (AttributeSyntax attribute in root.ChildNodes().OfType<AttributeListSyntax>()
            .Where(list => list.Target?.Identifier.IsKind(SyntaxKind.AssemblyKeyword) == true)
            .SelectMany(list => list.Attributes)
            .Where(attribute => AttributeName(attribute) == "InternalsVisibleTo"))
        {
            Add(groups, "assembly InternalsVisibleTo", Signature(attribute), "[assembly: InternalsVisibleTo]", [AllDocuments], new GroupTraits(OnlyWhenChanged: true));
        }

        return new PublicSurface(groups.ToFrozenDictionary(
            pair => pair.Key,
            pair => new Group(
                pair.Value.Display,
                pair.Value.Signatures.ToImmutableSortedSet(StringComparer.Ordinal),
                [.. pair.Value.SearchNames],
                [.. pair.Value.HierarchyTypes],
                [.. pair.Value.ImplicitUseTypes],
                pair.Value.OnlyWhenChanged),
            StringComparer.Ordinal));
    }

    /// <summary>
    /// Everything this surface declares, as a change from nothing (when there is no earlier surface to compare). Its
    /// names do not reach derived types or implicit uses, and namespaces and friend assemblies do not count: with
    /// nothing to compare, they would only widen every first check.
    /// </summary>
    public SurfaceChange AsAdded()
    {
        SurfaceChange change = new PublicSurface(_groups.Where(pair => !pair.Value.OnlyWhenChanged).ToFrozenDictionary(StringComparer.Ordinal))
            .CompareFrom(Empty);
        return change with { HierarchyTypes = FrozenSet<string>.Empty, ImplicitUseTypes = FrozenSet<string>.Empty };
    }

    /// <summary>What changed from this surface to <paramref name="newer"/>.</summary>
    public SurfaceChange CompareTo(PublicSurface newer) => newer.CompareFrom(this);

    private SurfaceChange CompareFrom(PublicSurface older)
    {
        List<string> added = [];
        List<string> removed = [];
        List<string> changed = [];
        HashSet<string> names = new(StringComparer.Ordinal);
        HashSet<string> hierarchy = new(StringComparer.Ordinal);
        HashSet<string> implicitUses = new(StringComparer.Ordinal);
        foreach (string key in older._groups.Keys.Union(_groups.Keys).Order(StringComparer.Ordinal))
        {
            Group? before = older._groups.GetValueOrDefault(key);
            Group? after = _groups.GetValueOrDefault(key);
            if (before is not null && after is not null && before.Signatures.SetEquals(after.Signatures))
            {
                continue;
            }

            Group group = after ?? before!;
            (before is null ? added : after is null ? removed : changed).Add(group.Display);
            names.UnionWith(before?.SearchNames ?? []);
            names.UnionWith(after?.SearchNames ?? []);
            hierarchy.UnionWith(before?.HierarchyTypes ?? []);
            hierarchy.UnionWith(after?.HierarchyTypes ?? []);

            // A new constructor, operator or type cannot break a use that does not name it; a changed or removed one can.
            implicitUses.UnionWith(before?.ImplicitUseTypes ?? []);
        }

        return new SurfaceChange(
            [.. added],
            [.. removed],
            [.. changed],
            names.ToFrozenSet(StringComparer.Ordinal),
            hierarchy.ToFrozenSet(StringComparer.Ordinal),
            implicitUses.ToFrozenSet(StringComparer.Ordinal));
    }

    private static void Add(
        Dictionary<string, GroupBuilder> groups,
        string key,
        string signature,
        string display,
        IEnumerable<string> searchNames,
        GroupTraits traits = default)
    {
        if (!groups.TryGetValue(key, out GroupBuilder? group))
        {
            group = new GroupBuilder(display, traits.OnlyWhenChanged);
            groups[key] = group;
        }

        group.Signatures.Add(signature);
        group.SearchNames.UnionWith(searchNames);
        group.HierarchyTypes.UnionWith(traits.HierarchyTypes ?? []);
        group.ImplicitUseTypes.UnionWith(traits.ImplicitUseTypes ?? []);
    }

    /// <summary>The name of an attribute without its qualifier and <c>Attribute</c> suffix.</summary>
    private static string AttributeName(AttributeSyntax attribute)
    {
        string name = attribute.Name switch
        {
            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            _ => attribute.Name.ToString(),
        };
        return name.EndsWith("Attribute", StringComparison.Ordinal) && name.Length > "Attribute".Length ? name[..^"Attribute".Length] : name;
    }

    /// <summary>
    /// The attributes in <paramref name="lists"/> that change how other files compile, as signature text: an error-level
    /// <c>Obsolete</c> fails every use, <c>AttributeUsage</c> where an attribute may go, <c>Conditional</c> whether calls
    /// compile at all. Other attributes (<c>SerializeField</c>, <c>Header</c>) do not count.
    /// </summary>
    private static string CompileAttributes(SyntaxList<AttributeListSyntax> lists)
    {
        StringBuilder builder = new();
        foreach (AttributeSyntax attribute in lists.SelectMany(list => list.Attributes))
        {
            if (AttributeName(attribute) is "Obsolete" or "AttributeUsage" or "Conditional")
            {
                builder.Append(" [").Append(Signature(attribute)).Append(']');
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// The tokens of a node joined by single spaces, without the nodes in <paramref name="skip"/>, braces and semicolons:
    /// no trivia, so formatting and comments do not count.
    /// </summary>
    private static string Signature(SyntaxNode node, params SyntaxNode?[] skip)
    {
        StringBuilder builder = new();
        foreach (SyntaxToken token in node.DescendantTokens(child => Array.IndexOf(skip, child) < 0))
        {
            if (token.Kind() is SyntaxKind.OpenBraceToken or SyntaxKind.CloseBraceToken or SyntaxKind.SemicolonToken)
            {
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            builder.Append(token.Text);
        }

        return builder.ToString();
    }

    private sealed record Group(
        string Display,
        ImmutableSortedSet<string> Signatures,
        ImmutableArray<string> SearchNames,
        ImmutableArray<string> HierarchyTypes,
        ImmutableArray<string> ImplicitUseTypes,
        bool OnlyWhenChanged);

    /// <summary>What a group adds to a change besides its search names.</summary>
    /// <param name="HierarchyTypes">Types whose derived types and implementations may break although they do not name the change.</param>
    /// <param name="ImplicitUseTypes">Types whose values may be used without naming the type (<c>new(…)</c>, operators, conversions).</param>
    /// <param name="OnlyWhenChanged">Whether the group is left out of a first check, which has nothing to compare with.</param>
    private readonly record struct GroupTraits(string[]? HierarchyTypes = null, string[]? ImplicitUseTypes = null, bool OnlyWhenChanged = false);

    private sealed class GroupBuilder(string display, bool onlyWhenChanged)
    {
        public string Display { get; } = display;

        public bool OnlyWhenChanged { get; } = onlyWhenChanged;

        public HashSet<string> Signatures { get; } = new(StringComparer.Ordinal);

        public HashSet<string> SearchNames { get; } = new(StringComparer.Ordinal);

        public HashSet<string> HierarchyTypes { get; } = new(StringComparer.Ordinal);

        public HashSet<string> ImplicitUseTypes { get; } = new(StringComparer.Ordinal);
    }

    private sealed class Reader(Dictionary<string, GroupBuilder> groups, CancellationToken cancellationToken)
    {
        public void VisitMembers(IEnumerable<SyntaxNode> members, string container, string? containerName, bool visible, bool containerIsPartial, bool containerIsInterface)
        {
            foreach (SyntaxNode member in members)
            {
                cancellationToken.ThrowIfCancellationRequested();
                switch (member)
                {
                    case BaseNamespaceDeclarationSyntax ns:
                        string qualified = Qualify(container, ns.Name.ToString());
                        // "using Game.Extra;" names only the namespace: its last segment finds the files that import it.
                        string lastSegment = ns.Name is QualifiedNameSyntax q ? q.Right.Identifier.ValueText : ns.Name.ToString();
                        Add(groups, "namespace " + qualified, "namespace " + qualified, "namespace " + qualified, [lastSegment], new GroupTraits(OnlyWhenChanged: true));
                        VisitMembers(ns.Members, qualified, null, visible, false, false);
                        break;
                    case BaseTypeDeclarationSyntax type:
                        VisitType(type, container, containerName, visible, containerIsPartial);
                        break;
                    case DelegateDeclarationSyntax @delegate:
                        AddMember(@delegate, container, containerName, @delegate.Identifier.ValueText + Arity(@delegate.TypeParameterList), visible, containerIsPartial, containerIsInterface, Signature(@delegate));
                        break;
                    case MemberDeclarationSyntax declaration when containerName is not null:
                        VisitMember(declaration, container, containerName, visible, containerIsPartial, containerIsInterface);
                        break;
                }
            }
        }

        private void VisitType(BaseTypeDeclarationSyntax type, string container, string? containerName, bool visible, bool containerIsPartial)
        {
            bool isPartial = type.Modifiers.Any(SyntaxKind.PartialKeyword);
            bool exposed = visible && IsExposed(type.Modifiers, defaultPrivate: containerName is not null, containerIsPartial, isInterfaceMember: false);
            string name = type.Identifier.ValueText;
            string key = Qualify(container, name + Arity((type as TypeDeclarationSyntax)?.TypeParameterList));
            if (exposed)
            {
                // The declaration line without members: modifiers, keyword, name, type parameters, record parameters,
                // base list and constraints. Attributes and members are left out (and the commas between enum members).
                SyntaxNode?[] skip = [.. type.AttributeLists, .. type.ChildNodes().OfType<MemberDeclarationSyntax>()];
                string signature = (type is EnumDeclarationSyntax e
                    ? string.Join(' ', e.Modifiers.Select(m => m.Text)) + " enum " + e.Identifier.Text + (e.BaseList is null ? string.Empty : " " + Signature(e.BaseList))
                    : Signature(type, skip)) + CompileAttributes(type.AttributeLists);
                List<string> searchNames = [name];
                if (name.EndsWith("Attribute", StringComparison.Ordinal) && name.Length > "Attribute".Length)
                {
                    searchNames.Add(name[..^"Attribute".Length]);
                }

                // A changed base list or kind reaches derived types, and values of the type that never name it.
                Add(groups, key, signature, Display(containerName, name), searchNames, new GroupTraits([name], [name]));
            }

            if (type is TypeDeclarationSyntax typeDeclaration)
            {
                bool isInterface = type is InterfaceDeclarationSyntax;
                VisitMembers(typeDeclaration.Members, key, name, exposed, isPartial, isInterface);
            }
            else if (type is EnumDeclarationSyntax enumDeclaration && exposed)
            {
                foreach (EnumMemberDeclarationSyntax member in enumDeclaration.Members)
                {
                    string memberName = member.Identifier.ValueText;
                    Add(groups, Qualify(key, memberName), Signature(member, [.. member.AttributeLists]) + CompileAttributes(member.AttributeLists), Display(name, memberName), [memberName]);
                }
            }
        }

        private void VisitMember(MemberDeclarationSyntax member, string container, string containerName, bool visible, bool containerIsPartial, bool containerIsInterface)
        {
            switch (member)
            {
                case EventFieldDeclarationSyntax eventField:
                    foreach (VariableDeclaratorSyntax variable in eventField.Declaration.Variables)
                    {
                        string signature = string.Join(' ', eventField.Modifiers.Select(m => m.Text)) + " event " + Signature(eventField.Declaration.Type) + " " + variable.Identifier.Text
                            + CompileAttributes(eventField.AttributeLists);
                        AddMember(eventField, container, containerName, variable.Identifier.ValueText, visible, containerIsPartial, containerIsInterface, signature);
                    }

                    break;
                case BaseFieldDeclarationSyntax field:
                    foreach (VariableDeclaratorSyntax variable in field.Declaration.Variables)
                    {
                        // Only a constant's value is part of what other files compile against.
                        bool isConst = field.Modifiers.Any(SyntaxKind.ConstKeyword);
                        string signature = string.Join(' ', field.Modifiers.Select(m => m.Text)) + " " + Signature(field.Declaration.Type) + " " +
                            (isConst ? Signature(variable) : variable.Identifier.Text) + CompileAttributes(field.AttributeLists);
                        AddMember(field, container, containerName, variable.Identifier.ValueText, visible, containerIsPartial, containerIsInterface, signature);
                    }

                    break;
                case BaseMethodDeclarationSyntax method:
                    AddMember(method, container, containerName, MemberName(method, containerName), visible, containerIsPartial, containerIsInterface,
                        Signature(method, [.. method.AttributeLists, method.Body, method.ExpressionBody, (method as ConstructorDeclarationSyntax)?.Initializer])
                        + CompileAttributes(method.AttributeLists));
                    break;
                case BasePropertyDeclarationSyntax property:
                    AddMember(property, container, containerName, MemberName(property, containerName), visible, containerIsPartial, containerIsInterface,
                        PropertySignature(property) + CompileAttributes(property.AttributeLists));
                    break;
            }
        }

        private void AddMember(
            MemberDeclarationSyntax member,
            string container,
            string? containerName,
            string name,
            bool visible,
            bool containerIsPartial,
            bool containerIsInterface,
            string signature)
        {
            if (member is DestructorDeclarationSyntax
                || !visible
                || !IsExposed(member.Modifiers, defaultPrivate: containerName is not null && !containerIsInterface, containerIsPartial, containerIsInterface))
            {
                return;
            }

            List<string> searchNames = [];
            List<string> hierarchyTypes = [];
            List<string> implicitUseTypes = [];
            string simpleName = name.Split('`')[0];
            if (member is ConstructorDeclarationSyntax or OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax or IndexerDeclarationSyntax)
            {
                // Uses of these do not name them: `new T(…)`, `a + b`, `x[i]`. Look for the type instead, and for the
                // files that reach values of the type without naming it (`new(…)`, `var`).
                searchNames.Add(containerName ?? simpleName);
                if (containerName is not null)
                {
                    implicitUseTypes.Add(containerName);
                }
            }
            else
            {
                searchNames.Add(simpleName);
            }

            // Every implementation or derived class of an interface or abstract member names the type, not the member,
            // and one that derives through another type names only that one.
            if (containerName is not null && (containerIsInterface || member.Modifiers.Any(SyntaxKind.AbstractKeyword)))
            {
                searchNames.Add(containerName);
                hierarchyTypes.Add(containerName);
            }

            string normalizedSignature = string.Join(' ', signature.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => t != "async"));
            Add(groups, Qualify(container, name), normalizedSignature, Display(containerName, name.Split('`')[0]), searchNames, new GroupTraits([.. hierarchyTypes], [.. implicitUseTypes]));
        }

        private static string PropertySignature(BasePropertyDeclarationSyntax property)
        {
            StringBuilder builder = new(Signature(property, [.. property.AttributeLists, property.AccessorList, (property as PropertyDeclarationSyntax)?.Initializer, (property as PropertyDeclarationSyntax)?.ExpressionBody, (property as IndexerDeclarationSyntax)?.ExpressionBody]));
            if (property.AccessorList is { } accessors)
            {
                foreach (AccessorDeclarationSyntax accessor in accessors.Accessors)
                {
                    builder.Append(' ').Append(string.Join(' ', accessor.Modifiers.Select(m => m.Text))).Append(' ').Append(accessor.Keyword.Text);
                }
            }
            else
            {
                builder.Append(" get");
            }

            return builder.ToString();
        }

        private static string MemberName(MemberDeclarationSyntax member, string containerName) => member switch
        {
            MethodDeclarationSyntax method => method.Identifier.ValueText + Arity(method.TypeParameterList),
            ConstructorDeclarationSyntax constructor => (constructor.Modifiers.Any(SyntaxKind.StaticKeyword) ? ".cctor" : ".ctor"),
            OperatorDeclarationSyntax op => "operator " + op.OperatorToken.Text,
            ConversionOperatorDeclarationSyntax conversion => "operator " + conversion.ImplicitOrExplicitKeyword.Text + " " + conversion.Type,
            PropertyDeclarationSyntax property => property.Identifier.ValueText,
            IndexerDeclarationSyntax => "this[]",
            EventDeclarationSyntax @event => @event.Identifier.ValueText,
            _ => containerName,
        };

        /// <summary>
        /// Whether a declaration with these modifiers can be seen from another file: anything but private (or
        /// <c>file</c>); a private one only inside a partial type, whose other parts may be elsewhere.
        /// </summary>
        private static bool IsExposed(SyntaxTokenList modifiers, bool defaultPrivate, bool containerIsPartial, bool isInterfaceMember)
        {
            if (modifiers.Any(SyntaxKind.FileKeyword))
            {
                return false;
            }

            bool hasAccessibility = modifiers.Any(m => m.Kind() is SyntaxKind.PublicKeyword or SyntaxKind.InternalKeyword or SyntaxKind.ProtectedKeyword or SyntaxKind.PrivateKeyword);
            bool isPrivate = modifiers.Any(SyntaxKind.PrivateKeyword) && !modifiers.Any(SyntaxKind.ProtectedKeyword)
                || (!hasAccessibility && defaultPrivate && !isInterfaceMember);
            return !isPrivate || containerIsPartial;
        }

        private static string Qualify(string container, string name) => container.Length == 0 ? name : container + "." + name;

        private static string Display(string? containerName, string name) => containerName is null ? name : containerName + "." + name;

        private static string Arity(TypeParameterListSyntax? list) => list is null ? string.Empty : "`" + list.Parameters.Count;
    }
}

/// <summary>The difference between two surfaces of a file.</summary>
/// <param name="Added">Declarations that are new (display names such as <c>Type.Member</c>).</param>
/// <param name="Removed">Declarations that are gone.</param>
/// <param name="Changed">Declarations whose signature (or set of overloads) changed.</param>
/// <param name="SearchNames">
/// Identifiers whose uses may compile differently now; <see cref="PublicSurface.AllDocuments"/> stands for every document.
/// </param>
/// <param name="HierarchyTypes">
/// Types whose derived types and implementations (to any depth) may break: an interface or abstract member, a base list.
/// </param>
/// <param name="ImplicitUseTypes">
/// Types whose values may break where the type is not named: a changed or removed constructor, operator, conversion,
/// indexer or base list.
/// </param>
internal sealed record SurfaceChange(
    ImmutableArray<string> Added,
    ImmutableArray<string> Removed,
    ImmutableArray<string> Changed,
    FrozenSet<string> SearchNames,
    FrozenSet<string> HierarchyTypes,
    FrozenSet<string> ImplicitUseTypes)
{
    /// <summary>Whether nothing that other files see changed.</summary>
    public bool IsEmpty => SearchNames.Count == 0;

    /// <summary>A short description: <c>Type.Member changed, Type.Other added</c>, cut after a few names.</summary>
    public string Describe(int limit = 5)
    {
        IEnumerable<string> parts = Changed.Select(n => n + " changed")
            .Concat(Removed.Select(n => n + " removed"))
            .Concat(Added.Select(n => n + " added"));
        string[] all = [.. parts];
        string text = string.Join(", ", all.Take(limit));
        return all.Length > limit ? $"{text} and {all.Length - limit} more" : text;
    }
}
