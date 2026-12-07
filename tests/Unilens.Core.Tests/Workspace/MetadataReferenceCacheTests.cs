using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Unilens.Tests.Infrastructure;
using Unilens.Workspace;

namespace Unilens.Tests.Workspace;

public sealed class MetadataReferenceCacheTests : IDisposable
{
    private readonly FixtureProject _fixture = FixtureProject.Create();

    public void Dispose() => _fixture.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void RetainDropsAssembliesNoProjectUsesAnyMore()
    {
        MetadataReferenceCache cache = new(NullLogger.Instance);
        string engine = _fixture.GetPath("Library/UnityStubs/UnityEngine.dll");
        string editor = _fixture.GetPath("Library/UnityStubs/UnityEditor.dll");
        Assert.NotNull(cache.Get(engine));
        Assert.NotNull(cache.Get(editor));

        cache.Retain([engine]);

        Assert.Equal(1, cache.Count);
        Assert.NotNull(cache.Get(engine));
        Assert.Equal(1, cache.Count);
    }

    [Fact]
    public void AReferenceKeepsItsPathAndDocumentation()
    {
        string engine = _fixture.GetPath("Library/UnityStubs/UnityEngine.dll");
        WriteEngineDocumentation();
        MetadataReferenceCache cache = new(NullLogger.Instance);

        PortableExecutableReference reference = Assert.IsType<PortableExecutableReference>(cache.Get(engine), exactMatch: false);

        Assert.Equal(engine, reference.FilePath);
        Assert.Equal(engine, reference.Display);
        Assert.Equal(MetadataImageKind.Assembly, reference.Properties.Kind);
        Assert.Same(reference, cache.Get(engine));
        CSharpCompilation compilation = CSharpCompilation.Create("Probe", [], [.. FixtureProject.FrameworkReferences, reference]);
        Assert.Contains(
            "The base class of Unity objects.",
            compilation.GetTypeByMetadataName("UnityEngine.Object")!.GetDocumentationCommentXml(cancellationToken: Token),
            StringComparison.Ordinal);
    }

    [Fact]
    public void AnAssemblyThatIsNotAnImageKeepsThePreviousReference()
    {
        string engine = _fixture.GetPath("Library/UnityStubs/UnityEngine.dll");
        MetadataReferenceCache cache = new(NullLogger.Instance);
        PortableExecutableReference? before = cache.Get(engine);
        Assert.NotNull(before);

        // Unity has only begun to write the new assembly.
        _fixture.WriteBytes("Library/UnityStubs/UnityEngine.dll", [0x4D, 0x5A, 0, 0]);

        Assert.Same(before, cache.Get(engine));
        Assert.True(cache.IsStale(engine));
    }

    [Fact]
    public void FilesBeingReadCanBeRewrittenRenamedAndDeleted()
    {
        // What the cache, the documentation provider and the analyzer loader read through. On Windows a reader that
        // shares the file for reading only makes each of these fail; on macOS and Linux they always succeed. Moving
        // another file over one being read is refused on Windows whatever the reader shares, which is why every read is
        // short: the file is read whole and closed at once.
        string path = _fixture.GetPath("Library/UnityStubs/UnityEngine.dll");
        byte[] bytes = File.ReadAllBytes(path);

        using (FileStream reading = SharedFiles.OpenRead(path))
        {
            Assert.NotEqual(-1, reading.ReadByte());
            File.WriteAllBytes(path, bytes);
        }

        using (FileStream reading = SharedFiles.OpenRead(path))
        {
            Assert.NotEqual(-1, reading.ReadByte());
            File.Move(path, path + ".old");
            File.Delete(path + ".old");
        }

        File.WriteAllBytes(path, bytes);
        using (FileStream reading = SharedFiles.OpenRead(path))
        {
            Assert.NotEqual(-1, reading.ReadByte());
            File.Delete(path);
        }

        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task AssembliesAndDocumentationInUseCanBeReplacedAsUnityDoes()
    {
        // A regression guard: nothing a loaded session keeps holds a referenced assembly or its documentation. It held
        // before the reads went through SharedFiles too, since Roslyn reads an image whole and the documentation only
        // while it parses it; FilesBeingReadCanBeRewrittenRenamedAndDeleted covers the moment of a read.
        string documentation = WriteEngineDocumentation();
        string plugin = _fixture.WriteBytes(
            "Library/PackageCache/com.unity.missing@1.0.0/Plugins/Missing.dll",
            CompileLibrary("Missing", "namespace Missing { public static class Plugin { } }"));
        ProjectSession session = await _fixture.LoadAsync();
        Solution solution = session.CurrentSolution;
        foreach (Project project in solution.Projects)
        {
            Assert.Empty(await FixtureProject.GetErrorsAsync(project));
        }

        Compilation compilation = (await FixtureProject.GetProject(solution, "Assembly-CSharp").GetCompilationAsync(Token))!;
        Assert.NotNull(compilation.GetTypeByMetadataName("Missing.Plugin"));
        Assert.Contains(
            "The base class of Unity objects.",
            compilation.GetTypeByMetadataName("UnityEngine.Object")!.GetDocumentationCommentXml(cancellationToken: Token),
            StringComparison.Ordinal);
        List<string> files = [.. solution.Projects.SelectMany(p => p.MetadataReferences).OfType<PortableExecutableReference>()
            .Select(r => r.FilePath!)
            .Where(path => PathUtilities.IsUnder(path, _fixture.RootPath))
            .Distinct(PathComparer.Instance)];
        Assert.Contains(_fixture.GetPath("Library/ScriptAssemblies/Example.Tools.dll"), files);
        Assert.Contains(plugin, files);
        files.Add(documentation);

        foreach (string file in files)
        {
            UnityFileOperations.Replace(file, File.ReadAllBytes(file));
        }

        // Unity deletes an assembly and writes it again.
        string tools = _fixture.GetPath("Library/ScriptAssemblies/Example.Tools.dll");
        byte[] toolsBytes = File.ReadAllBytes(tools);
        File.Delete(tools);
        File.WriteAllBytes(tools, toolsBytes);
    }

    private string WriteEngineDocumentation() => _fixture.WriteText("Library/UnityStubs/UnityEngine.xml", """
        <?xml version="1.0"?>
        <doc>
          <assembly><name>UnityEngine</name></assembly>
          <members>
            <member name="T:UnityEngine.Object"><summary>The base class of Unity objects.</summary></member>
          </members>
        </doc>
        """);

    private static byte[] CompileLibrary(string assemblyName, string source)
    {
        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source, cancellationToken: Token)],
            FixtureProject.FrameworkReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using MemoryStream stream = new();
        Microsoft.CodeAnalysis.Emit.EmitResult result = compilation.Emit(stream, cancellationToken: Token);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return stream.ToArray();
    }
}
