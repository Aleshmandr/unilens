using System.Collections.Immutable;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Unilens.Projects;
using Unilens.Tests.Infrastructure;
using Unilens.Workspace;

namespace Unilens.Tests.Workspace;

public sealed class AnalyzerCatalogTests : IDisposable
{
    private const string HelperSource = """
        namespace Demo.Helper
        {
            public static class Names
            {
                // A property, not a constant, so a generator that uses it needs this assembly at run time.
                public static string Prefix => "FromHelper";
            }
        }
        """;

    private static readonly ImmutableArray<MetadataReference> PlatformReferences =
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(path => MetadataReference.CreateFromFile(path))];

    private readonly string _folder = Directory.CreateTempSubdirectory("unilens-analyzers-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A leftover temporary folder is harmless.
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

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

    [Fact]
    public void LoadedBundledAnalyzersLeaveTheirFilesFree()
    {
        // The bundled set: code style analyzers that load their shared assembly from their own folder.
        string folder = Path.Combine(_folder, "analyzers");
        Directory.CreateDirectory(folder);
        foreach (string file in Directory.EnumerateFiles(FixtureProject.BundledAnalyzersDirectory, "*.dll"))
        {
            File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
        }

        AnalyzerCatalog catalog = new(folder, new AnalyzerSettings(), NullLogger.Instance);
        ImmutableArray<DiagnosticAnalyzer> analyzers = [.. catalog.CommonReferences.SelectMany(r => r.GetAnalyzers(LanguageNames.CSharp))];

        Assert.Contains(analyzers, a => a.GetType().Assembly.GetName().Name == "Microsoft.Unity.Analyzers");
        Assert.Contains(analyzers, a => a.GetType().Assembly.GetName().Name == "Microsoft.CodeAnalysis.CSharp.CodeStyle");
        Assert.All(catalog.Assemblies, info => Assert.Null(info.Error));
        foreach (string path in Directory.GetFiles(folder, "*.dll"))
        {
            UnityFileOperations.Replace(path, File.ReadAllBytes(path));
        }
    }

    [Fact]
    public void AGeneratorLoadsItsDependencyFromItsOwnFolderAndLeavesBothFilesFree()
    {
        string helper = Emit("com.example.generator@1.0.0", "Demo.Helper", HelperSource, []);
        string generator = Emit("com.example.generator@1.0.0", "Demo.Generator", GeneratorSource("Generator"), [helper]);
        AnalyzerCatalog catalog = new(null, new AnalyzerSettings(), NullLogger.Instance);

        Compilation output = RunGenerator(catalog.GetReference(generator, AnalyzerOrigin.Project));

        Assert.NotNull(output.GetTypeByMetadataName("Generated.FromHelperGenerator"));
        UnityFileOperations.Replace(generator, File.ReadAllBytes(generator));
        UnityFileOperations.Replace(helper, File.ReadAllBytes(helper));
    }

    [Fact]
    public void GeneratorsOfOneFolderShareOneLoadOfTheirDependency()
    {
        string helper = Emit("com.example.generators@1.0.0", "Demo.Helper", HelperSource, []);
        string first = Emit("com.example.generators@1.0.0", "Demo.First", GeneratorSource("First"), [helper]);
        string second = Emit("com.example.generators@1.0.0", "Demo.Second", GeneratorSource("Second"), [helper]);
        AnalyzerCatalog catalog = new(null, new AnalyzerSettings(), NullLogger.Instance);
        AnalyzerFileReference firstReference = catalog.GetReference(first, AnalyzerOrigin.Project);

        Assert.Same(firstReference, catalog.GetReference(first, AnalyzerOrigin.Project));
        Assert.NotNull(RunGenerator(firstReference).GetTypeByMetadataName("Generated.FromHelperFirst"));
        Assert.NotNull(RunGenerator(catalog.GetReference(second, AnalyzerOrigin.Project)).GetTypeByMetadataName("Generated.FromHelperSecond"));

        AssemblyLoadContext context = Assert.Single(
            [.. new[] { firstReference, catalog.GetReference(second, AnalyzerOrigin.Project) }
                .Select(r => AssemblyLoadContext.GetLoadContext(Assert.Single(r.GetGenerators(LanguageNames.CSharp)).GetGeneratorType().Assembly)!)
                .Distinct()]);
        Assert.Single(context.Assemblies, a => a.GetName().Name == "Demo.Helper");
    }

    [Fact]
    public async Task APackageWhoseGeneratorASessionRunsCanBeRemovedAndInstalledAgain()
    {
        using FixtureProject fixture = FixtureProject.Create();
        string package = fixture.GetPath("Library/PackageCache/com.example.generator@1.0.0");
        string analyzers = Path.Combine(package, "Analyzers");
        string helper = Emit(analyzers, "Demo.Helper", HelperSource, []);
        Emit(analyzers, "Demo.Generator", GeneratorSource("Package"), [helper]);
        fixture.WriteText("Game.Core.csproj", fixture.ReadText("Game.Core.csproj").Replace(
            "<Compile Include=\"Assets\\Game\\Core\\IDamageable.cs\" />",
            "<Analyzer Include=\"Library\\PackageCache\\com.example.generator@1.0.0\\Analyzers\\Demo.Generator.dll\" />"
                + "<Compile Include=\"Assets\\Game\\Core\\IDamageable.cs\" />",
            StringComparison.Ordinal));
        ProjectSession session = await fixture.LoadAsync();
        Project project = FixtureProject.GetProject(session.CurrentSolution, "Game.Core");
        Compilation compilation = (await project.GetCompilationAsync(Token))!;

        Assert.NotNull(compilation.GetTypeByMetadataName("Generated.FromHelperPackage"));
        Assert.Empty(await FixtureProject.GetErrorsAsync(project));
        Assert.Contains(session.Analyzers.Assemblies, info => info.Path.EndsWith("Demo.Generator.dll", StringComparison.Ordinal) && info.Error is null);

        // The package manager removes the package's folder and writes the package again.
        byte[][] images = [.. Directory.GetFiles(analyzers).Order(StringComparer.Ordinal).Select(File.ReadAllBytes)];
        string[] names = [.. Directory.GetFiles(analyzers).Order(StringComparer.Ordinal).Select(Path.GetFileName).OfType<string>()];
        Directory.Delete(package, recursive: true);
        Directory.CreateDirectory(analyzers);
        for (int index = 0; index < names.Length; index++)
        {
            File.WriteAllBytes(Path.Combine(analyzers, names[index]), images[index]);
        }
    }

    private static string GetDiagnosticId(AnalyzerFileReference reference) =>
        Assert.Single(Assert.Single(reference.GetAnalyzers(LanguageNames.CSharp)).SupportedDiagnostics).Id;

    private static Compilation RunGenerator(AnalyzerFileReference reference)
    {
        ISourceGenerator generator = Assert.Single(reference.GetGenerators(LanguageNames.CSharp));
        CSharpCompilation compilation = CSharpCompilation.Create(
            "Game",
            [],
            PlatformReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        CSharpGeneratorDriver.Create(generator).RunGeneratorsAndUpdateCompilation(compilation, out Compilation output, out ImmutableArray<Diagnostic> diagnostics, Token);
        Assert.Empty(diagnostics);
        return output;
    }

    private static string GeneratorSource(string suffix) => $$"""
        using Microsoft.CodeAnalysis;

        [Generator]
        public sealed class DemoGenerator : IIncrementalGenerator
        {
            public void Initialize(IncrementalGeneratorInitializationContext context) =>
                context.RegisterPostInitializationOutput(output => output.AddSource(
                    "Generated.g.cs",
                    "namespace Generated { public class " + Demo.Helper.Names.Prefix + "{{suffix}} { } }"));
        }
        """;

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
        return Emit(folder, "Demo.Generator", source, []);
    }

    /// <summary>Compiles an assembly into <paramref name="folder"/>: relative to this test's folder, or absolute.</summary>
    private string Emit(string folder, string assemblyName, string source, string[] references)
    {
        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source, cancellationToken: Token)],
            [.. PlatformReferences, .. references.Select(path => MetadataReference.CreateFromImage(File.ReadAllBytes(path)))],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        string path = Path.Combine(_folder, folder, assemblyName + ".dll");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Microsoft.CodeAnalysis.Emit.EmitResult result = compilation.Emit(path, cancellationToken: Token);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return path;
    }
}
