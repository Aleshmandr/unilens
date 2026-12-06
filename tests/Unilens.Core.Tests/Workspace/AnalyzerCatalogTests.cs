using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Unilens.Projects;
using Unilens.Workspace;

namespace Unilens.Tests.Workspace;

public sealed class AnalyzerCatalogTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("unilens-analyzers-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A loaded assembly may keep its file busy on Windows; a leftover temporary folder is harmless.
        }
    }

    [Fact]
    public void AnAnalyzerAtANewPathRunsItsOwnCode()
    {
        // The same assembly name in two folders, as after a package upgrade while the daemon runs.
        string before = EmitAnalyzer("com.example.generator@1.0.0", "DEMO1");
        string after = EmitAnalyzer("com.example.generator@2.0.0", "DEMO2");
        AnalyzerCatalog catalog = new(null, new AnalyzerSettings(), NullLogger.Instance);

        Assert.Equal("DEMO1", GetDiagnosticId(catalog.GetReference(before, AnalyzerOrigin.Project)));
        Assert.Equal("DEMO2", GetDiagnosticId(catalog.GetReference(after, AnalyzerOrigin.Project)));
    }

    private static string GetDiagnosticId(AnalyzerFileReference reference) =>
        Assert.Single(Assert.Single(reference.GetAnalyzers(LanguageNames.CSharp)).SupportedDiagnostics).Id;

    private string EmitAnalyzer(string folder, string diagnosticId)
    {
        string source = $$"""
            using System.Collections.Immutable;
            using Microsoft.CodeAnalysis;
            using Microsoft.CodeAnalysis.Diagnostics;

            [DiagnosticAnalyzer(LanguageNames.CSharp)]
            public sealed class DemoAnalyzer : DiagnosticAnalyzer
            {
                private static readonly DiagnosticDescriptor Rule =
                    new("{{diagnosticId}}", "Demo", "Demo", "Demo", DiagnosticSeverity.Warning, isEnabledByDefault: true);

                public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

                public override void Initialize(AnalysisContext context)
                {
                }
            }
            """;
        string[] platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        CSharpCompilation compilation = CSharpCompilation.Create(
            "Demo.Generator",
            [CSharpSyntaxTree.ParseText(source)],
            [.. platform.Select(path => MetadataReference.CreateFromFile(path))],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        string path = Path.Combine(_folder, folder, "Demo.Generator.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Microsoft.CodeAnalysis.Emit.EmitResult result = compilation.Emit(path);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return path;
    }
}
