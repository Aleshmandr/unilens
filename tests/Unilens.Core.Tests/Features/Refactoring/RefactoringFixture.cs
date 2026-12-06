using System.Text;
using Microsoft.CodeAnalysis;
using Unilens.Assets;
using Unilens.Features.Formatting;
using Unilens.Features.Refactoring;
using Unilens.Symbols;
using Unilens.Tests.Infrastructure;
using Unilens.Workspace;

namespace Unilens.Tests.Features.Refactoring;

/// <summary>
/// A fresh copy of the RefactoringProject fixture per test, with the refactoring and formatting services over a
/// fake asset index. Tests may add files before <see cref="LoadAsync"/>.
/// </summary>
public sealed class RefactoringFixture : IDisposable
{
    public const string Name = "RefactoringProject";

    /// <summary>The script GUID of Assets/Scripts/Enemy.cs.</summary>
    public const string EnemyGuid = "2e948b4c7baf5f1f46660ffd723326f8";

    /// <summary>The script GUID of Assets/Scripts/EnemySpawner.cs.</summary>
    public const string EnemySpawnerGuid = "3d7948526484f43515792753023c3e66";

    /// <summary>The script GUID of Assets/Scripts/Loot.cs.</summary>
    public const string LootGuid = "f5340ed1728b1c9ef0d99a827879bbd1";

    public FixtureProject Project { get; } = FixtureProject.Create(Name);

    public FakeUnityAssetIndex Assets { get; } = new();

    public ProjectSession Session { get; private set; } = null!;

    public static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Loads the copy; <paramref name="index"/> replaces the fake asset index (for example with the null index).</summary>
    public async Task LoadAsync(IUnityAssetIndex? index = null)
    {
        Session = await Project.LoadAsync();
        UnityAssetLookup lookup = new(index ?? Assets);
        SymbolResolver resolver = new(Session);
        Rename = new RenameService(Session, resolver, lookup);
        SafeDelete = new SafeDeleteService(Session, resolver, lookup);
        OrganizeUsings = new OrganizeUsingsService(Session);
        Format = new FormatDocumentService(Session);
    }

    public RenameService Rename { get; private set; } = null!;

    public SafeDeleteService SafeDelete { get; private set; } = null!;

    public OrganizeUsingsService OrganizeUsings { get; private set; } = null!;

    public FormatDocumentService Format { get; private set; } = null!;

    /// <summary>The synchronized solution, as a tool gets it.</summary>
    public Task<Solution> SolutionAsync() => Session.GetSynchronizedSolutionAsync(null, Token);

    public Task<string> RenameAsync(string symbol, string newName, bool preview = false, bool renameInStrings = false) =>
        RenameAsync(new SymbolQuery(Symbol: symbol), newName, new RenameOptions(RenameInStrings: renameInStrings, Preview: preview));

    public async Task<string> RenameAsync(SymbolQuery query, string newName, RenameOptions options) =>
        await Rename.RenameAsync(await SolutionAsync(), query, newName, options, Token);

    public async Task<string> DeleteAsync(string symbol, bool preview = false, bool force = false) =>
        await SafeDelete.DeleteAsync(await SolutionAsync(), new SymbolQuery(Symbol: symbol), new SafeDeleteOptions(preview, force), Token);

    /// <summary>A file of the copy as text with line breaks shown as <c>\n</c>, to compare with expected source.</summary>
    public string ReadLf(string relativePath) => Project.ReadText(relativePath).Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>Whether a file uses CRLF line breaks only and ends without a line break, as the fixture's .editorconfig asks for Assets/Scripts.</summary>
    public bool IsCrlfWithoutFinalNewline(string relativePath)
    {
        string text = Encoding.UTF8.GetString(Project.ReadBytes(relativePath));
        return text.Contains("\r\n", StringComparison.Ordinal)
            && !text.Replace("\r\n", string.Empty, StringComparison.Ordinal).Contains('\n', StringComparison.Ordinal)
            && !text.EndsWith('\n');
    }

    /// <summary>Compiler errors of Assembly-CSharp in the current workspace.</summary>
    public async Task<string> ErrorsAsync()
    {
        Project project = FixtureProject.GetProject(Session.CurrentSolution, "Assembly-CSharp");
        return string.Join("\n", await FixtureProject.GetErrorsAsync(project));
    }

    public void Dispose() => Project.Dispose();
}
