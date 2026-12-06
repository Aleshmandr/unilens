using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Unilens.Features.Diagnostics;
using Unilens.Tests.Infrastructure;
using Unilens.Workspace;

namespace Unilens.Tests.Features.Diagnostics;

/// <summary>Diagnostics in code a source generator adds (Unity's generators do), with a small generator built by the test.</summary>
public sealed class GeneratedCodeDiagnosticsTests : IDisposable
{
    private const string GeneratorSource = """
        using Microsoft.CodeAnalysis;

        [Generator]
        public sealed class EchoGenerator : IIncrementalGenerator
        {
            public void Initialize(IncrementalGeneratorInitializationContext context)
            {
                context.RegisterPostInitializationOutput(c => c.AddSource(
                    "Echo.g.cs",
                    "namespace Game\n{\n    internal static class Echo\n    {\n        public static void Run()\n        {\n            int generatedUnused;\n        }\n    }\n}\n"));
            }
        }
        """;

    private readonly FixtureProject _fixture = FixtureProject.Create("DiagnosticsProject");

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public async Task ProjectScopeLabelsDiagnosticsInGeneratedCode()
    {
        _fixture.WriteBytes("Library/Generators/Echo.Generator.dll", CompileGenerator());
        _fixture.WriteText(
            "Assembly-CSharp.csproj",
            _fixture.ReadText("Assembly-CSharp.csproj").Replace(
                "<Compile Include=\"Assets\\Scripts\\Quiet.cs\" />",
                "<Compile Include=\"Assets\\Scripts\\Quiet.cs\" />\n    <Analyzer Include=\"Library\\Generators\\Echo.Generator.dll\" />",
                StringComparison.Ordinal));
        ProjectSession session = await _fixture.LoadAsync();
        DiagnosticsService service = new(session);
        DiagnosticsRequest request = new() { Scope = DiagnosticsScope.Solution, IncludeAnalyzers = false };

        string result = await service.GetDiagnosticsAsync(request, null, session.CurrentSolution, TestContext.Current.CancellationToken);
        string file = await service.GetDiagnosticsAsync(new DiagnosticsRequest { Files = ["Assets/Scripts/Quiet.cs"] }, null, session.CurrentSolution, TestContext.Current.CancellationToken);

        Assert.Contains(
            "[generated] Echo.g.cs:7:17  warning CS0168: The variable 'generatedUnused' is declared but never used\n    int generatedUnused;",
            result,
            StringComparison.Ordinal);
        Assert.Equal("No diagnostics (errors, warnings) in Assets/Scripts/Quiet.cs", file);
    }

    private static byte[] CompileGenerator()
    {
        string[] platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        MetadataReference[] references = [.. platform
            .Where(path => Path.GetFileName(path) is "System.Runtime.dll" or "System.Private.CoreLib.dll" or "netstandard.dll" or "System.Collections.Immutable.dll")
            .Append(typeof(Compilation).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(path => MetadataReference.CreateFromFile(path))];
        CSharpCompilation compilation = CSharpCompilation.Create(
            "Echo.Generator",
            [CSharpSyntaxTree.ParseText(GeneratorSource, cancellationToken: TestContext.Current.CancellationToken)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using MemoryStream stream = new();
        Microsoft.CodeAnalysis.Emit.EmitResult emitted = compilation.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        return stream.ToArray();
    }
}
