using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;
using Unilens.Features.Navigation;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests.Features.Navigation;

/// <summary>
/// Two reference profiles as Unity has them: the library and one consumer compile against an assembly that declares the
/// framework types; another consumer against a second assembly that declares them too, with a facade that forwards the
/// first one's types to it (as <c>mscorlib.dll</c> with <c>Facades/netstandard.dll</c> next to <c>netstandard.dll</c>).
/// </summary>
public sealed class CrossProfileReferencesTests
{
    private const string FrameworkTypes =
        "namespace Sys { public interface ICountable { int Count { get; } } public class Bag : ICountable { public int Count => 0; } }";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FindsUsesOfTheFrameworkMemberInAProjectOfTheOtherProfile()
    {
        MetadataReference profileA = Compile("Framework", FrameworkTypes);
        MetadataReference profileB = Compile("FrameworkB", FrameworkTypes);
        MetadataReference facade = Compile(
            "Framework",
            "[assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(Sys.ICountable))] [assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(Sys.Bag))]",
            profileB);
        using AdhocWorkspace workspace = new();
        Solution solution = workspace.CurrentSolution;
        (solution, ProjectId library) = AddProject(solution, "Library", [profileA], [], "public class Pool : Sys.ICountable { public int Count => 1; public void Clear() { } }");
        (solution, _) = AddProject(solution, "Bridge", [profileB, facade], [library], "class Bridge { int M(Pool pool) => pool.Count; }");
        (solution, _) = AddProject(solution, "Editor", [profileB], [], "class Editor { int M(Sys.ICountable items) => items.Count; }");
        INamedTypeSymbol pool = (await solution.GetProject(library)!.GetCompilationAsync(Token))!.GetTypeByMetadataName("Pool")!;

        IReadOnlyList<ReferencedSymbol> found = await CrossProfileReferences.FindAsync(solution, pool.GetMembers("Count").Single(), Token);

        ReferenceLocation location = Assert.Single(found.SelectMany(r => r.Locations));
        Assert.Equal("Editor.cs", location.Document.Name);
        Assert.Equal("FrameworkB", Assert.Single(found, r => r.Locations.Any()).Definition.ContainingAssembly.Name);
        Assert.Empty(await CrossProfileReferences.FindAsync(solution, pool.GetMembers("Clear").Single(), Token));
    }

    [Fact]
    public void RootsAreTheFrameworkMembersASymbolImplementsOrOverrides()
    {
        CSharpCompilation compilation = CSharpCompilation.Create(
            "Library",
            [CSharpSyntaxTree.ParseText("public class Pool : System.Collections.Generic.IReadOnlyCollection<int> { public int Count => 0; public override string ToString() => \"\"; public void Clear() { } " +
                "public System.Collections.Generic.IEnumerator<int> GetEnumerator() => null; System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null; }", cancellationToken: Token)],
            FixtureProject.FrameworkReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        INamedTypeSymbol pool = compilation.GetTypeByMetadataName("Pool")!;

        Assert.Equal(["System.Collections.Generic.IReadOnlyCollection<T>.Count"], Roots(pool.GetMembers("Count").Single()));
        Assert.Equal(["object.ToString"], Roots(pool.GetMembers("ToString").Single()));
        Assert.Equal(["System.Collections.IEnumerable.GetEnumerator"], Roots(pool.GetMembers().Single(m => m.Name.EndsWith("IEnumerable.GetEnumerator", StringComparison.Ordinal))));
        Assert.Empty(Roots(pool.GetMembers("Clear").Single()));
        Assert.Empty(Roots(pool));
    }

    private static string[] Roots(ISymbol symbol) =>
        [.. CrossProfileReferences.FindMetadataRoots(symbol).Select(root => $"{root.ContainingType?.ToDisplayString()}.{root.Name}").Order(StringComparer.Ordinal)];

    private static MetadataReference Compile(string name, string source, params MetadataReference[] references)
    {
        CSharpCompilation compilation = CSharpCompilation.Create(
            name,
            [CSharpSyntaxTree.ParseText(source, cancellationToken: Token)],
            [.. FixtureProject.FrameworkReferences, .. references],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using MemoryStream stream = new();
        EmitResult result = compilation.Emit(stream, cancellationToken: Token);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    private static (Solution Solution, ProjectId Id) AddProject(
        Solution solution,
        string name,
        MetadataReference[] references,
        ProjectId[] projectReferences,
        string source)
    {
        ProjectId id = ProjectId.CreateNewId(name);
        solution = solution.AddProject(ProjectInfo.Create(
            id,
            VersionStamp.Create(),
            name,
            name,
            LanguageNames.CSharp,
            compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            metadataReferences: [.. FixtureProject.FrameworkReferences, .. references],
            projectReferences: projectReferences.Select(p => new ProjectReference(p))));
        solution = solution.AddDocument(DocumentId.CreateNewId(id), name + ".cs", SourceText.From(source), filePath: Path.Combine(Path.GetTempPath(), "cross-profile", name + ".cs"));
        return (solution, id);
    }
}
