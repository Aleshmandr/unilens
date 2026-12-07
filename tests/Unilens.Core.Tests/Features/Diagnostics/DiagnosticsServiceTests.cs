using Microsoft.CodeAnalysis;
using Unilens.Features.Diagnostics;
using Unilens.Tests.Infrastructure;
using Unilens.Workspace;

namespace Unilens.Tests.Features.Diagnostics;

public sealed class DiagnosticsServiceTests : IDisposable
{
    private const string Fixture = "DiagnosticsProject";
    private const string Calculator = "Assets/Logic/DamageCalculator.cs";

    private readonly FixtureProject _fixture = FixtureProject.Create(Fixture);

    public void Dispose() => _fixture.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ACleanFileStartsWithNoDiagnostics()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();

        string result = await CallAsync(session, service, new DiagnosticsRequest { Files = ["Assets/Scripts/Quiet.cs"] });

        Assert.Equal("No diagnostics (errors, warnings) in Assets/Scripts/Quiet.cs", result);
    }

    [Fact]
    public async Task ReportsWarningsWithTheirLineAndHonoursNoWarnAndPragmas()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();

        string result = await CallAsync(session, service, new DiagnosticsRequest { Files = [_fixture.GetPath("Assets/Scripts/Enemy.cs")] });

        Assert.Equal(
            """
            1 warning in Assets/Scripts/Enemy.cs
            Assets/Scripts/Enemy.cs:29:17  warning CS0168: The variable 'unused' is declared but never used
                int unused;
            """.ReplaceLineEndings("\n"),
            result);
        Assert.DoesNotContain("hidden", result, StringComparison.Ordinal);
        Assert.DoesNotContain("CS0169", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MinimumSeverityAndIdsFilter()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();

        string errorsOnly = await CallAsync(session, service, new DiagnosticsRequest { Files = ["Assets/Scripts/Enemy.cs"], MinSeverity = DiagnosticSeverity.Error });
        string otherId = await CallAsync(session, service, new DiagnosticsRequest { Files = ["Assets/Scripts/Enemy.cs"], Ids = ["CS0103"] });
        string info = await CallAsync(session, service, new DiagnosticsRequest { Files = ["Assets/Scripts/Enemy.cs"], MinSeverity = DiagnosticSeverity.Info });

        Assert.Equal("No diagnostics (errors) in Assets/Scripts/Enemy.cs", errorsOnly);
        Assert.Equal("No diagnostics (errors, warnings; ids CS0103) in Assets/Scripts/Enemy.cs", otherId);
        Assert.Contains("info IDE0044: Make field readonly", info, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnitySuppressorsKeepMessagesFromBeingReportedAsUnused()
    {
        _fixture.WriteText(".editorconfig", "root = true\n\n[*.cs]\ndotnet_diagnostic.IDE0051.severity = warning\n");
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();

        string result = await CallAsync(session, service, new DiagnosticsRequest { Files = ["Assets/Scripts/Enemy.cs"] });

        Assert.Contains("Assets/Scripts/Enemy.cs:23:22  warning IDE0051: Private member 'Enemy.Unused' is unused", result, StringComparison.Ordinal);
        Assert.Contains("'Enemy.unusedField' is unused", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Enemy.Update", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Enemy.Awake", result, StringComparison.Ordinal);
        Assert.StartsWith("3 warnings in Assets/Scripts/Enemy.cs", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutAnalyzersOnlyTheCompilerReports()
    {
        _fixture.WriteText(".editorconfig", "root = true\n\n[*.cs]\ndotnet_diagnostic.IDE0051.severity = warning\n");
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();

        string result = await CallAsync(session, service, new DiagnosticsRequest { Files = ["Assets/Scripts/Enemy.cs"], IncludeAnalyzers = false });

        Assert.StartsWith("1 warning in Assets/Scripts/Enemy.cs", result, StringComparison.Ordinal);
        Assert.DoesNotContain("IDE0051", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EditorConfigSeveritiesApplyToCompilerAndCodeStyleDiagnostics()
    {
        _fixture.WriteText(
            ".editorconfig",
            "root = true\n\n[*.cs]\ndotnet_diagnostic.CS0168.severity = error\ndotnet_style_readonly_field = true:warning\n\n[Assets/Logic/**.cs]\ndotnet_diagnostic.CS0168.severity = none\n");
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();

        string result = await CallAsync(session, service, new DiagnosticsRequest { Files = ["Assets/Scripts/Enemy.cs"] });

        Assert.Contains("Assets/Scripts/Enemy.cs:29:17  error CS0168", result, StringComparison.Ordinal);
        Assert.Contains("Assets/Scripts/Enemy.cs:8:21  warning IDE0044: Make field readonly", result, StringComparison.Ordinal);
        // The serialized field is written by Unity: the Unity suppressor removes IDE0044 for it.
        Assert.DoesNotContain("Enemy.cs:7:", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SuppressorsApplyToCompilerDiagnosticsToo()
    {
        _fixture.WriteText(
            "Assets/Scripts/Quiet.cs",
            """
            #nullable enable
            using UnityEngine;

            namespace Game
            {
                public class Quiet : MonoBehaviour
                {
                    private string label;
                    private string other;

                    public string Text => label + other;

                    private void Awake()
                    {
                        label = "ready";
                    }
                }
            }
            """);
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();

        string withAnalyzers = await CallAsync(session, service, new DiagnosticsRequest { Files = ["Assets/Scripts/Quiet.cs"] });
        string compilerOnly = await CallAsync(session, service, new DiagnosticsRequest { Files = ["Assets/Scripts/Quiet.cs"], IncludeAnalyzers = false });

        Assert.Contains("CS8618: Non-nullable field 'other'", withAnalyzers, StringComparison.Ordinal);
        Assert.DoesNotContain("'label'", withAnalyzers, StringComparison.Ordinal);
        Assert.Contains("CS8618: Non-nullable field 'label'", compilerOnly, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsAnErrorIntroducedOnDisk()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();
        _fixture.WriteText("Assets/Scripts/Quiet.cs", _fixture.ReadText("Assets/Scripts/Quiet.cs").Replace("return value * 2;", "return valeu * 2;", StringComparison.Ordinal));

        string result = await CallAsync(session, service, new DiagnosticsRequest { Files = ["Assets/Scripts/Quiet.cs"] });

        Assert.Equal(
            """
            1 error in Assets/Scripts/Quiet.cs
            Assets/Scripts/Quiet.cs:7:20  error CS0103: The name 'valeu' does not exist in the current context
                return valeu * 2;
            """.ReplaceLineEndings("\n"),
            result);
    }

    [Fact]
    public async Task ANewFileIsCheckedBeforeUnityAddsItToAProject()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();
        _fixture.WriteText("Assets/Scripts/Fresh.cs", "namespace Game\n{\n    public class Fresh\n    {\n        public int Value => Missing;\n    }\n}\n");

        string result = await CallAsync(session, service, Dependents("Assets/Scripts/Fresh.cs"));

        Assert.Equal(
            """
            1 error in Assets/Scripts/Fresh.cs; dependents: no other file uses them (first check, all declarations)
            Assets/Scripts/Fresh.cs:5:29  error CS0103: The name 'Missing' does not exist in the current context
                public int Value => Missing;
            """.ReplaceLineEndings("\n"),
            result);
    }

    [Fact]
    public async Task AnEditInsideABodySkipsTheDependents()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();
        _fixture.WriteText(Calculator, _fixture.ReadText(Calculator).Replace("return baseDamage * Multiplier;", "return baseDamage * Multiplier + 1;", StringComparison.Ordinal));

        string result = await CallAsync(session, service, Dependents(Calculator));

        Assert.Equal($"No diagnostics (errors, warnings) in {Calculator}; dependents not checked: no declaration changed", result);
    }

    [Fact]
    public async Task AChangedSignatureChecksTheFilesThatUseItInEveryDependentProject()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();
        _fixture.WriteText(Calculator, _fixture.ReadText(Calculator).Replace("public int Compute(int baseDamage)", "public int Compute(int baseDamage, int bonus)", StringComparison.Ordinal));

        string result = await CallAsync(session, service, Dependents(Calculator));

        Assert.Equal(
            $"""
            {Calculator}: no diagnostics (errors, warnings); dependents: 2 errors in 2 files (DamageCalculator.Compute changed)
            Errors in dependent files:
            Assets/Logic/Shield.cs:9:54  error CS7036: There is no argument given that corresponds to the required parameter 'bonus' of 'DamageCalculator.Compute(int, int)'
                return DamageCalculator.Clamp(calculator.Compute(damage), 10);
            Assets/Scripts/Turret.cs:12:54  error CS7036: There is no argument given that corresponds to the required parameter 'bonus' of 'DamageCalculator.Compute(int, int)'
                return DamageCalculator.Clamp(calculator.Compute(power), 100);
            """.ReplaceLineEndings("\n"),
            result);
    }

    [Fact]
    public async Task DependentsThatFailedAreCheckedAgainUntilTheyCompile()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();
        string original = _fixture.ReadText(Calculator);
        _fixture.WriteText(Calculator, original.Replace("public int Compute(int baseDamage)", "public int Compute(int baseDamage, int bonus)", StringComparison.Ordinal));

        string broken = await CallAsync(session, service, Dependents(Calculator));
        _fixture.WriteText(Calculator, original.Replace("public int Compute(int baseDamage)", "public int Compute(int baseDamage, int bonus)", StringComparison.Ordinal)
            .Replace("return baseDamage * Multiplier;", "return baseDamage * Multiplier + bonus;", StringComparison.Ordinal));
        string stillBroken = await CallAsync(session, service, Dependents(Calculator));
        _fixture.WriteText("Assets/Logic/Shield.cs", _fixture.ReadText("Assets/Logic/Shield.cs").Replace("Compute(damage)", "Compute(damage, 0)", StringComparison.Ordinal));
        await session.GetSynchronizedSolutionAsync(["Assets/Logic/Shield.cs"], Token);
        string oneFixed = await CallAsync(session, service, Dependents(Calculator));
        _fixture.WriteText("Assets/Scripts/Turret.cs", _fixture.ReadText("Assets/Scripts/Turret.cs").Replace("Compute(power)", "Compute(power, 0)", StringComparison.Ordinal));
        await session.GetSynchronizedSolutionAsync(["Assets/Scripts/Turret.cs"], Token);
        string allFixed = await CallAsync(session, service, Dependents(Calculator));
        string after = await CallAsync(session, service, Dependents(Calculator));

        Assert.StartsWith($"{Calculator}: no diagnostics (errors, warnings); dependents: 2 errors in 2 files (DamageCalculator.Compute changed)", broken, StringComparison.Ordinal);
        Assert.StartsWith($"{Calculator}: no diagnostics (errors, warnings); dependents: 2 errors in 2 files (files that failed or were not reached after an earlier change)", stillBroken, StringComparison.Ordinal);
        Assert.StartsWith($"{Calculator}: no diagnostics (errors, warnings); dependents: 1 error in 1 file (files that failed or were not reached after an earlier change)", oneFixed, StringComparison.Ordinal);
        Assert.Contains("Assets/Scripts/Turret.cs:12:54  error CS7036", oneFixed, StringComparison.Ordinal);
        Assert.Equal($"No diagnostics (errors, warnings) in {Calculator}; dependents: no errors in 1 file (files that failed or were not reached after an earlier change)", allFixed);
        Assert.Equal($"No diagnostics (errors, warnings) in {Calculator}; dependents not checked: no declaration changed", after);
    }

    [Fact]
    public async Task AChangedInterfaceMemberBreaksItsImplementations()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();
        _fixture.WriteText(Calculator, _fixture.ReadText(Calculator).Replace("int Absorb(int damage);", "int Absorb(int damage, bool piercing);", StringComparison.Ordinal));

        string result = await CallAsync(session, service, Dependents(Calculator));

        Assert.StartsWith($"{Calculator}: no diagnostics (errors, warnings); dependents: 2 errors in 2 files (IArmor.Absorb changed)", result, StringComparison.Ordinal);
        Assert.Contains("Assets/Scripts/Plating.cs:5:28  error CS0535", result, StringComparison.Ordinal);
        Assert.Contains("Assets/Logic/Shield.cs:3:27  error CS0535", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAddedInterfaceMemberBreaksImplementationsThroughADerivedInterface()
    {
        _fixture.WriteText("Assets/Scripts/HeavyArmor.cs", "namespace Game\n{\n    public interface IHeavyArmor : Game.Logic.IArmor\n    {\n    }\n}\n");
        _fixture.WriteText("Assets/Scripts/Bulwark.cs", "namespace Game\n{\n    public class Bulwark : IHeavyArmor\n    {\n        public int Absorb(int damage) => damage;\n    }\n}\n");
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();
        _fixture.WriteText(Calculator, _fixture.ReadText(Calculator).Replace("int Absorb(int damage);", "int Absorb(int damage);\n\n        int Pierce();", StringComparison.Ordinal));

        string result = await CallAsync(session, service, Dependents(Calculator));

        Assert.StartsWith($"{Calculator}: no diagnostics (errors, warnings); dependents: 3 errors in 3 files (IArmor.Pierce added)", result, StringComparison.Ordinal);
        Assert.Contains("Assets/Scripts/Bulwark.cs:3:28  error CS0535", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChangedConstructorsAndOperatorsReachFilesThatNeverNameTheType()
    {
        const string Widget = "Assets/Scripts/Widget.cs";
        string widget = "namespace Game\n{\n    public class Widget\n    {\n        public Widget(int size) { }\n\n        public static Widget operator +(Widget a, Widget b) => a;\n    }\n}\n";
        _fixture.WriteText(Widget, widget);
        _fixture.WriteText("Assets/Scripts/Workshop.cs", "namespace Game\n{\n    public static class Workshop\n    {\n        public static Widget Make() => null;\n\n        public static void Keep(Widget widget) { }\n    }\n}\n");
        _fixture.WriteText("Assets/Scripts/Assembler.cs", "namespace Game\n{\n    public static class Assembler\n    {\n        public static void Run()\n        {\n            Workshop.Keep(new(3));\n            var made = Workshop.Make();\n            var sum = made + made;\n        }\n    }\n}\n");
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();
        _fixture.WriteText(Widget, widget
            .Replace("public Widget(int size)", "public Widget(int size, int depth)", StringComparison.Ordinal)
            .Replace("        public static Widget operator +(Widget a, Widget b) => a;\n", string.Empty, StringComparison.Ordinal));

        string result = await CallAsync(session, service, Dependents(Widget));

        Assert.Contains("Assets/Scripts/Assembler.cs:7:27  error CS7036", result, StringComparison.Ordinal);
        Assert.Contains("Assets/Scripts/Assembler.cs:9:23  error CS0019", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARenamedNamespaceReachesTheFilesThatOnlyImportIt()
    {
        const string Extra = "Assets/Scripts/Extra.cs";
        _fixture.WriteText(Extra, "namespace Game.Extra\n{\n    public class Tool\n    {\n    }\n}\n");
        _fixture.WriteText("Assets/Scripts/Consumer.cs", "using Game.Extra;\n\nnamespace Game\n{\n    public class Consumer\n    {\n    }\n}\n");
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();
        _fixture.WriteText(Extra, "namespace Game.Other\n{\n    public class Tool\n    {\n    }\n}\n");

        string result = await CallAsync(session, service, Dependents(Extra));

        Assert.StartsWith($"{Extra}: no diagnostics (errors, warnings); dependents: 1 error in 1 file (", result, StringComparison.Ordinal);
        Assert.Contains("namespace Game.Extra removed", result, StringComparison.Ordinal);
        Assert.Contains("Assets/Scripts/Consumer.cs:1:12  error CS0234", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnfinishedFirstCheckOfAnEditAnotherRequestSyncedCarriesItsFilesForward()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();
        _fixture.WriteText(Calculator, _fixture.ReadText(Calculator).Replace("public int Compute(int baseDamage)", "public int Compute(int baseDamage, int bonus)", StringComparison.Ordinal));
        // Another request (another tool, another session) syncs the edit first: this one sees no earlier text.
        await session.GetSynchronizedSolutionAsync([Calculator], Token);

        string exhausted = await CallAsync(session, service, Dependents(Calculator) with { TimeBudget = TimeSpan.Zero });
        string retried = await CallAsync(session, service, Dependents(Calculator));

        Assert.StartsWith($"{Calculator}: no diagnostics (errors, warnings); dependents: no errors so far, checked 0 of 3 dependent files within 0 ms (first check, all declarations)", exhausted, StringComparison.Ordinal);
        Assert.StartsWith($"{Calculator}: no diagnostics (errors, warnings); dependents: 2 errors in 2 files (files that failed or were not reached after an earlier change)", retried, StringComparison.Ordinal);
        Assert.Contains("Assets/Logic/Shield.cs:9:54  error CS7036", retried, StringComparison.Ordinal);
        Assert.Contains("Assets/Scripts/Turret.cs:12:54  error CS7036", retried, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnaffectedDependentsAreReportedAsClean()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();
        _fixture.WriteText(Calculator, _fixture.ReadText(Calculator).Replace("public static int Clamp(", "public static int Limit(int value) => value;\n\n        public static int Clamp(", StringComparison.Ordinal));

        string result = await CallAsync(session, service, Dependents(Calculator));

        Assert.Equal($"No diagnostics (errors, warnings) in {Calculator}; dependents: no other file uses them (DamageCalculator.Limit added)", result);
    }

    [Fact]
    public async Task WithoutABaselineEveryDeclarationIsCheckedOnceThenTheCacheIsTheBaseline()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();

        string first = await CallAsync(session, service, Dependents(Calculator));
        string second = await CallAsync(session, service, Dependents(Calculator));
        _fixture.WriteText(Calculator, _fixture.ReadText(Calculator).Replace("public int Multiplier = 2;", "public readonly int Multiplier = 2;", StringComparison.Ordinal));
        string third = await CallAsync(session, service, Dependents(Calculator));

        Assert.Equal($"No diagnostics (errors, warnings) in {Calculator}; dependents: no errors in 3 files (first check, all declarations)", first);
        Assert.Equal($"No diagnostics (errors, warnings) in {Calculator}; dependents not checked: no declaration changed", second);
        Assert.Equal($"No diagnostics (errors, warnings) in {Calculator}; dependents: no other file uses them (DamageCalculator.Multiplier changed)", third);
    }

    [Fact]
    public async Task AnExhaustedBudgetSaysWhatWasNotCheckedAndKeepsTheBaseline()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();
        _fixture.WriteText(Calculator, _fixture.ReadText(Calculator).Replace("public int Compute(int baseDamage)", "public int Compute(int baseDamage, int bonus = 0)", StringComparison.Ordinal));

        string exhausted = await CallAsync(session, service, Dependents(Calculator) with { TimeBudget = TimeSpan.Zero });
        string retried = await CallAsync(session, service, Dependents(Calculator));

        // Not "No diagnostics" first: the hook must show an unfinished check.
        Assert.Equal(
            $"{Calculator}: no diagnostics (errors, warnings); dependents: no errors so far, checked 0 of 2 dependent files within 0 ms (DamageCalculator.Compute changed)",
            exhausted);
        Assert.Equal($"No diagnostics (errors, warnings) in {Calculator}; dependents: no errors in 2 files (DamageCalculator.Compute changed)", retried);
    }

    [Fact]
    public async Task ReportsSeveralFilesAndExplainsFilesItCannotCheck()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();
        _fixture.WriteText("Assets/Editor/Stray.txt", "not code");

        string result = await CallAsync(session, service, new DiagnosticsRequest
        {
            Files = ["Assets/Scripts/Quiet.cs", "Assets/Scripts/Enemy.cs", "Assets/Editor/Stray.txt", "Assets/Scripts/Missing.cs"],
        });

        Assert.Equal(
            """
            1 warning in 2 files
            Not checked: Assets/Editor/Stray.txt is not compiled by any loaded source project (package code is read from its assembly; Unity compiles only files under Assets/ and Packages/)
            File not found: Assets/Scripts/Missing.cs
            Assets/Scripts/Enemy.cs:29:17  warning CS0168: The variable 'unused' is declared but never used
                int unused;
            """.ReplaceLineEndings("\n"),
            result);
    }

    [Fact]
    public async Task AFileOutsideEveryProjectIsNotAnError()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();
        string outside = Path.Combine(_fixture.RootPath, "Tools", "Script.cs");
        _fixture.WriteText("Tools/Script.cs", "class Script { }");

        string result = await CallAsync(session, service, new DiagnosticsRequest { Files = [outside], IncludeDependents = true });

        Assert.StartsWith("No diagnostics: Tools/Script.cs is not compiled by any loaded source project", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileInTwoProjectsIsReportedOnce()
    {
        _fixture.WriteText(
            "Game.Logic.csproj",
            _fixture.ReadText("Game.Logic.csproj").Replace(
                """<Compile Include="Assets\Logic\Shield.cs" />""",
                """<Compile Include="Assets\Logic\Shield.cs" /><Compile Include="Assets\Scripts\Enemy.cs" />""",
                StringComparison.Ordinal));
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();
        Assert.Equal(2, session.FindDocuments(session.CurrentSolution, "Assets/Scripts/Enemy.cs").Length);

        string result = await CallAsync(session, service, new DiagnosticsRequest { Files = ["Assets/Scripts/Enemy.cs"] });
        string inOneProject = await CallAsync(session, service, new DiagnosticsRequest { Files = ["Assets/Scripts/Enemy.cs"], Project = "Game.Logic" });

        Assert.StartsWith("1 warning in Assets/Scripts/Enemy.cs", result, StringComparison.Ordinal);
        Assert.StartsWith("1 warning in Assets/Scripts/Enemy.cs", inOneProject, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProjectScopeListsTheProjectsDiagnosticsWithCompilationLevelWarnings()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();

        string result = await CallAsync(session, service, new DiagnosticsRequest { Scope = DiagnosticsScope.Project, Project = "assembly-csharp", IncludeAnalyzers = false });

        // CS0649 comes from the whole compilation only; with analyzers, Unity's suppressor removes it for the serialized field.
        Assert.StartsWith("2 warnings in Assembly-CSharp (errors, warnings; compiler only)", result, StringComparison.Ordinal);
        Assert.Contains("Assets/Scripts/Enemy.cs:7:38  warning CS0649", result, StringComparison.Ordinal);
        string analyzed = await CallAsync(session, service, new DiagnosticsRequest { Scope = DiagnosticsScope.Project, Project = "Assembly-CSharp", IncludeAnalyzers = true });
        Assert.StartsWith("1 warning in Assembly-CSharp (errors, warnings)", analyzed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProjectScopeFindsTheProjectOfAFile()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();

        string result = await CallAsync(session, service, new DiagnosticsRequest { Scope = DiagnosticsScope.Project, Files = [Calculator], IncludeAnalyzers = false });

        Assert.Equal("No diagnostics (errors, warnings; compiler only) in Game.Logic", result);
    }

    [Fact]
    public async Task SolutionScopeSummarisesEachProjectAndListsErrorsFirst()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();
        _fixture.WriteText("Assets/Logic/Shield.cs", _fixture.ReadText("Assets/Logic/Shield.cs").Replace("10);", "ten);", StringComparison.Ordinal));
        await session.GetSynchronizedSolutionAsync(["Assets/Logic/Shield.cs"], Token);

        string result = await CallAsync(session, service, new DiagnosticsRequest { Scope = DiagnosticsScope.Solution, IncludeAnalyzers = false, Limit = 2 });

        Assert.Equal(
            """
            1 error, 2 warnings in 2 projects (errors, warnings; compiler only)
              Assembly-CSharp: 2 warnings
              Game.Logic: 1 error
            Assets/Logic/Shield.cs:9:71  error CS0103: The name 'ten' does not exist in the current context
                return DamageCalculator.Clamp(calculator.Compute(damage), ten);
            Assets/Scripts/Enemy.cs:7:38  warning CS0649: Field 'Enemy.armor' is never assigned to, and will always have its default value 0
                [SerializeField] private int armor;
            … and 1 more
            """.ReplaceLineEndings("\n"),
            result);
    }

    [Fact]
    public async Task SolutionScopeStopsAfterTheBudget()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();

        string result = await CallAsync(session, service, new DiagnosticsRequest { Scope = DiagnosticsScope.Solution, IncludeAnalyzers = false, TimeBudget = TimeSpan.Zero });

        Assert.StartsWith("2 warnings in Assembly-CSharp", result, StringComparison.Ordinal);
        Assert.Contains("Not checked within 0 ms: Game.Logic", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnknownProjectListsTheLoadedOnes()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();

        string result = await CallAsync(session, service, new DiagnosticsRequest { Scope = DiagnosticsScope.Project, Project = "Gameplay" });

        Assert.Equal("No project named 'Gameplay'. Loaded projects: Assembly-CSharp, Game.Logic", result);
    }

    [Fact]
    public async Task CodeOfAnotherBuildTargetIsCountedAsNotCompiledAndDefinesCheckIt()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();
        const string GameCenter = "Assets/Scripts/GameCenter.cs";
        _fixture.WriteText(
            GameCenter,
            "#if UNITY_IOS\nnamespace Game\n{\n    public static class GameCenter\n    {\n        public static int SignIn() => Missing;\n    }\n}\n#endif\n");

        string editor = await CallAsync(session, service, new DiagnosticsRequest { Files = [GameCenter] });
        string ios = await CallAsync(session, service, new DiagnosticsRequest { Files = [GameCenter], DefinedSymbols = ["UNITY_IOS"] });
        string iosProject = await CallAsync(
            session, service, new DiagnosticsRequest { Scope = DiagnosticsScope.Project, Files = [GameCenter], IncludeAnalyzers = false, DefinedSymbols = ["UNITY_IOS"] });
        string editorAgain = await CallAsync(session, service, new DiagnosticsRequest { Files = [GameCenter] });

        Assert.Equal(
            """
            No diagnostics (errors, warnings) in Assets/Scripts/GameCenter.cs
            Not compiled: 7 lines in inactive #if branches; to check them, pass defines [UNITY_IOS].
            """.ReplaceLineEndings("\n"),
            editor);
        Assert.Equal(
            """
            1 error in Assets/Scripts/GameCenter.cs
            Assets/Scripts/GameCenter.cs:6:39  error CS0103: The name 'Missing' does not exist in the current context
                public static int SignIn() => Missing;
            """.ReplaceLineEndings("\n"),
            ios);
        Assert.Contains("Assets/Scripts/GameCenter.cs:6:39  error CS0103", iosProject, StringComparison.Ordinal);
        // The session's own solution keeps the projects' symbols.
        Assert.Equal(editor, editorAgain);
    }

    [Fact]
    public async Task DefinesLeaveOutSymbolsAndAnElseBranchNamesWhatSwitchesItOn()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();
        const string Platform = "Assets/Scripts/Platform.cs";
        _fixture.WriteText(
            Platform,
            "namespace Game\n{\n    public static class Platform\n    {\n#if UNITY_EDITOR\n        public static int Build() => 1;\n#else\n" +
            "        public static int Build() => Missing;\n#endif\n#if UNITY_ANDROID\n        public static int Store() => 1;\n#elif UNITY_IOS\n" +
            "        public static int Store() => 2;\n#endif\n    }\n}\n");

        string editor = await CallAsync(session, service, new DiagnosticsRequest { Files = [Platform] });
        string player = await CallAsync(session, service, new DiagnosticsRequest { Files = [Platform], UndefinedSymbols = ["UNITY_EDITOR"] });

        Assert.Equal(
            """
            No diagnostics (errors, warnings) in Assets/Scripts/Platform.cs
            Not compiled: 3 lines in inactive #if branches; to check them, pass defines, one call each: [!UNITY_EDITOR]; [UNITY_ANDROID]; [UNITY_IOS].
            """.ReplaceLineEndings("\n"),
            editor);
        Assert.StartsWith(
            """
            1 error in Assets/Scripts/Platform.cs
            Assets/Scripts/Platform.cs:8:38  error CS0103: The name 'Missing' does not exist in the current context
            """.ReplaceLineEndings("\n"),
            player);
    }

    [Fact]
    public async Task WithDefinesTheSummaryNamesThemAndTheDependentsAreNotChecked()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();

        string result = await CallAsync(session, service, Dependents("Assets/Scripts/Quiet.cs") with { DefinedSymbols = ["UNITY_IOS"], UndefinedSymbols = ["UNITY_EDITOR"] });

        Assert.Equal(
            "No diagnostics (errors, warnings; defines UNITY_IOS, !UNITY_EDITOR) in Assets/Scripts/Quiet.cs; dependents are not checked with " +
            "defines (scope 'project' checks whole assemblies)",
            result);
    }

    [Fact]
    public async Task ConditionsAreEvaluatedForTheFewestSymbolsThatSwitchABranchOn()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();
        const string Conditions = "Assets/Scripts/Conditions.cs";
        _fixture.WriteText(
            Conditions,
            "namespace Game\n{\n    public static class Conditions\n    {\n" +
            "#if UNITY_ANDROID && !UNITY_EDITOR\n        public static int A() => 1;\n#endif\n" +
            "#if (UNITY_IOS || UNITY_ANDROID) && DEVELOPMENT_BUILD\n        public static int B() => 1;\n#elif DEBUG\n        public static int B() => 2;\n#endif\n" +
            "#if UNITY_EDITOR\n        public static int C() => 1;\n#elif UNITY_IOS\n        public static int C() => 2;\n#endif\n" +
            "#if UNITY_6000_1_OR_NEWER || false\n        public static int D() => 1;\n#endif\n" +
            "#if DEVELOPMENT_BUILD || UNITY_EDITOR\n#if UNITY_EDITOR\n        public static int E() => 1;\n#else\n        public static int E() => 2;\n#endif\n#endif\n    }\n}\n");

        string editor = await CallAsync(session, service, new DiagnosticsRequest { Files = [Conditions] });
        string ios = await CallAsync(session, service, new DiagnosticsRequest { Files = [Conditions], DefinedSymbols = ["UNITY_IOS", "DEVELOPMENT_BUILD"] });

        // Another Unity version and #if false are not counted: no defines switch them on. The #else inside
        // #if DEVELOPMENT_BUILD || UNITY_EDITOR is compiled only while that #if is taken too.
        Assert.Equal(
            """
            No diagnostics (errors, warnings) in Assets/Scripts/Conditions.cs
            Not compiled: 4 lines in inactive #if branches; to check them, pass defines, one call each: [UNITY_ANDROID, !UNITY_EDITOR]; [UNITY_IOS, DEVELOPMENT_BUILD]; [!UNITY_EDITOR, UNITY_IOS]; [DEVELOPMENT_BUILD, !UNITY_EDITOR].
            """.ReplaceLineEndings("\n"),
            editor);
        // The symbols of the request stay as it sets them; the branch it switches off (#elif DEBUG) is not counted.
        Assert.Equal(
            """
            No diagnostics (errors, warnings; defines UNITY_IOS, DEVELOPMENT_BUILD) in Assets/Scripts/Conditions.cs
            Not compiled with these defines: 3 lines in inactive #if branches; to check them, add to defines, one call each: [UNITY_ANDROID, !UNITY_EDITOR]; [!UNITY_EDITOR].
            """.ReplaceLineEndings("\n"),
            ios);
    }

    [Fact]
    public async Task LeavingOutASymbolNoProjectDefinesIsNamed()
    {
        (ProjectSession session, DiagnosticsService service) = await LoadAsync();

        string result = await CallAsync(session, service, new DiagnosticsRequest { Files = ["Assets/Scripts/Quiet.cs"], UndefinedSymbols = ["UNITY_EDITR", "UNITY_EDITOR"] });

        Assert.Equal(
            """
            No diagnostics (errors, warnings; defines !UNITY_EDITR, !UNITY_EDITOR) in Assets/Scripts/Quiet.cs
            No project defines UNITY_EDITR: leaving it out changes nothing.
            """.ReplaceLineEndings("\n"),
            result);
    }

    // A slow CI runner (macOS on Intel) can spend more than the default 5 s on the first dependents check; the tests
    // that are about the budget set their own.
    private static DiagnosticsRequest Dependents(string file) => new() { Files = [file], IncludeDependents = true, TimeBudget = TimeSpan.FromMinutes(2) };

    private async Task<(ProjectSession Session, DiagnosticsService Service)> LoadAsync()
    {
        ProjectSession session = await _fixture.LoadAsync();
        return (session, new DiagnosticsService(session));
    }

    /// <summary>What the tool does: remember the solution before the sync, sync the files, then ask the service.</summary>
    private static async Task<string> CallAsync(ProjectSession session, DiagnosticsService service, DiagnosticsRequest request)
    {
        Solution previous = session.CurrentSolution;
        Solution solution = await session.GetSynchronizedSolutionAsync(request.Files, Token);
        return await service.GetDiagnosticsAsync(request, previous, solution, Token);
    }
}
