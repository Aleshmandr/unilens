using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Unilens.Tests.Infrastructure;
using Unilens.Workspace;

namespace Unilens.Tests.Workspace;

public sealed class ProjectSessionWriteTests : IDisposable
{
    private static readonly byte[] Bom = [0xEF, 0xBB, 0xBF];

    private readonly FixtureProject _fixture = FixtureProject.Create();

    public void Dispose() => _fixture.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WritesWithTheEditorConfigLineEndingAndTheFilesByteOrderMark()
    {
        // The file on disk has a BOM, LF line breaks and a final newline; .editorconfig asks for CRLF and no final newline.
        _fixture.WriteBytes("Assets/Scripts/Spawner.cs", [.. Bom, .. Encoding.UTF8.GetBytes("namespace Game\n{\n}\n")]);
        ProjectSession session = await _fixture.LoadAsync();

        ApplyChangesResult result = await ChangeTextAsync(session, "Assets/Scripts/Spawner.cs", "namespace Game\n{\n    public class Spawner { }\n}\n");

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal([_fixture.GetPath("Assets/Scripts/Spawner.cs")], result.WrittenFiles);
        byte[] bytes = _fixture.ReadBytes("Assets/Scripts/Spawner.cs");
        Assert.Equal(Bom, bytes[..3]);
        Assert.Equal("namespace Game\r\n{\r\n    public class Spawner { }\r\n}", Encoding.UTF8.GetString(bytes[3..]));
    }

    [Fact]
    public async Task KeepsTheFilesOwnFormatWithoutEditorConfigRules()
    {
        ProjectSession session = await _fixture.LoadAsync();

        ApplyChangesResult result = await ChangeTextAsync(session, "Assets/Game/Core/Stats.cs", "namespace Game.Core\r\n{\r\n    public enum Team { Red }\r\n}");

        Assert.True(result.Succeeded, result.Message);
        byte[] bytes = _fixture.ReadBytes("Assets/Game/Core/Stats.cs");
        Assert.NotEqual(Bom, bytes[..3]);
        Assert.Equal("namespace Game.Core\n{\n    public enum Team { Red }\n}\n", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public async Task TheWorkspaceHoldsWhatWasWritten()
    {
        ProjectSession session = await _fixture.LoadAsync();

        await ChangeTextAsync(session, "Assets/Game/Core/Stats.cs", "namespace Game.Core { public enum Team { Red } }");

        Document document = Assert.Single(session.FindDocuments(session.CurrentSolution, "Assets/Game/Core/Stats.cs"));
        Assert.Equal(_fixture.ReadText("Assets/Game/Core/Stats.cs"), (await document.GetTextAsync(Token)).ToString());
        Assert.Same(session.CurrentSolution, await session.GetSynchronizedSolutionAsync(["Assets/Game/Core/Stats.cs"], Token));
    }

    [Fact]
    public async Task RejectsAChangePreparedOnAStaleSolution()
    {
        ProjectSession session = await _fixture.LoadAsync();
        Solution stale = session.CurrentSolution;
        _fixture.WriteText("Assets/Game/Core/Stats.cs", "namespace Game.Core { public struct Stats { public int ChangedOnDisk; } }");
        await session.GetSynchronizedSolutionAsync(["Assets/Game/Core/Stats.cs"], Token);

        Document document = Assert.Single(session.FindDocuments(stale, "Assets/Game/Core/Stats.cs"));
        Solution changed = document.WithText(SourceText.From("namespace Game.Core { }")).Project.Solution;
        ApplyChangesResult result = await session.ApplyChangesAsync(changed, null, Token);

        Assert.False(result.Succeeded);
        Assert.Contains("Run the operation again", result.Message, StringComparison.Ordinal);
        Assert.Contains("ChangedOnDisk", _fixture.ReadText("Assets/Game/Core/Stats.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MovesAFileWithItsMetaAndReassignsItsAssembly()
    {
        ProjectSession session = await _fixture.LoadAsync();
        string guid = _fixture.ReadText("Assets/Scripts/HealButton.cs.meta");

        ApplyChangesResult result = await session.ApplyChangesAsync(
            session.CurrentSolution,
            [FileOperation.Move("Assets/Scripts/HealButton.cs", "Assets/Plugins/UI/HealButton.cs")],
            Token);

        Assert.True(result.Succeeded, result.Message);
        Assert.False(File.Exists(_fixture.GetPath("Assets/Scripts/HealButton.cs")));
        Assert.False(File.Exists(_fixture.GetPath("Assets/Scripts/HealButton.cs.meta")));
        Assert.Equal(guid, _fixture.ReadText("Assets/Plugins/UI/HealButton.cs.meta"));
        Document moved = Assert.Single(session.FindDocuments(session.CurrentSolution, "Assets/Plugins/UI/HealButton.cs"));
        Assert.Equal("Assembly-CSharp-firstpass", moved.Project.Name);
        Assert.Empty(session.FindDocuments(session.CurrentSolution, "Assets/Scripts/HealButton.cs"));
    }

    [Fact]
    public async Task MovesADocumentWhoseFilePathChanged()
    {
        ProjectSession session = await _fixture.LoadAsync();
        Document document = Assert.Single(session.FindDocuments(session.CurrentSolution, "Assets/Scripts/WeaponConfig.cs"));
        string target = _fixture.GetPath("Assets/Scripts/Config/WeaponConfig.cs");

        ApplyChangesResult result = await session.ApplyChangesAsync(
            session.CurrentSolution.WithDocumentFilePath(document.Id, target),
            null,
            Token);

        Assert.True(result.Succeeded, result.Message);
        Assert.True(File.Exists(target));
        Assert.True(File.Exists(target + ".meta"));
        Assert.Single(session.FindDocuments(session.CurrentSolution, target));
    }

    [Fact]
    public async Task DeletesAFileWithItsMeta()
    {
        ProjectSession session = await _fixture.LoadAsync();
        Document document = Assert.Single(session.FindDocuments(session.CurrentSolution, "Assets/Scripts/HealButton.cs"));

        ApplyChangesResult result = await session.ApplyChangesAsync(session.CurrentSolution.RemoveDocument(document.Id), null, Token);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal([_fixture.GetPath("Assets/Scripts/HealButton.cs")], result.DeletedFiles);
        Assert.False(File.Exists(_fixture.GetPath("Assets/Scripts/HealButton.cs")));
        Assert.False(File.Exists(_fixture.GetPath("Assets/Scripts/HealButton.cs.meta")));
        Assert.Empty(session.FindDocuments(session.CurrentSolution, "Assets/Scripts/HealButton.cs"));
    }

    [Fact]
    public async Task ReportsAMoveOntoAnExistingFile()
    {
        ProjectSession session = await _fixture.LoadAsync();

        ApplyChangesResult result = await session.ApplyChangesAsync(
            session.CurrentSolution,
            [FileOperation.Move("Assets/Scripts/HealButton.cs", "Assets/Scripts/Spawner.cs")],
            Token);

        Assert.False(result.Succeeded);
        Assert.Contains("the file exists", Assert.Single(result.Errors), StringComparison.Ordinal);
        Assert.True(File.Exists(_fixture.GetPath("Assets/Scripts/HealButton.cs")));
    }

    [Fact]
    public async Task RejectsAChangeToAFileEditedOnDiskBeforeAnySync()
    {
        ProjectSession session = await _fixture.LoadAsync();
        Solution prepared = session.CurrentSolution;
        // The user saves the file while the change is being prepared; no request has synced it yet.
        _fixture.WriteText("Assets/Game/Core/Stats.cs", "namespace Game.Core { public struct Stats { public int ChangedOnDisk; } }");

        Document document = Assert.Single(session.FindDocuments(prepared, "Assets/Game/Core/Stats.cs"));
        ApplyChangesResult result = await session.ApplyChangesAsync(
            document.WithText(SourceText.From("namespace Game.Core { }")).Project.Solution,
            null,
            Token);

        Assert.False(result.Succeeded);
        Assert.Contains("Run the operation again", result.Message, StringComparison.Ordinal);
        Assert.Contains("ChangedOnDisk", _fixture.ReadText("Assets/Game/Core/Stats.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AcceptsAFileThatWasOnlyTouched()
    {
        ProjectSession session = await _fixture.LoadAsync();
        string path = _fixture.GetPath("Assets/Game/Core/Stats.cs");
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(5));

        ApplyChangesResult result = await ChangeTextAsync(session, "Assets/Game/Core/Stats.cs", "namespace Game.Core { public struct Stats { } }\n", sync: false);

        Assert.True(result.Succeeded, result.Message);
    }

    [Fact]
    public async Task NeverWritesTextToTheTargetOfARefusedMove()
    {
        ProjectSession session = await _fixture.LoadAsync();
        string healButton = _fixture.ReadText("Assets/Scripts/HealButton.cs");
        string weaponConfig = _fixture.ReadText("Assets/Scripts/WeaponConfig.cs");
        Document document = Assert.Single(session.FindDocuments(session.CurrentSolution, "Assets/Scripts/WeaponConfig.cs"));
        Solution renamed = document.WithText(SourceText.From("// renamed")).Project.Solution
            .WithDocumentFilePath(document.Id, _fixture.GetPath("Assets/Scripts/HealButton.cs"));

        ApplyChangesResult result = await session.ApplyChangesAsync(renamed, null, Token);

        Assert.False(result.Succeeded);
        Assert.Empty(result.WrittenFiles);
        Assert.Equal(healButton, _fixture.ReadText("Assets/Scripts/HealButton.cs"));
        Assert.Equal(weaponConfig, _fixture.ReadText("Assets/Scripts/WeaponConfig.cs"));
        Document kept = Assert.Single(session.FindDocuments(session.CurrentSolution, "Assets/Scripts/WeaponConfig.cs"));
        Assert.Equal(weaponConfig, (await kept.GetTextAsync(Token)).ToString());
        Document other = Assert.Single(session.FindDocuments(session.CurrentSolution, "Assets/Scripts/HealButton.cs"));
        Assert.Equal(healButton, (await other.GetTextAsync(Token)).ToString());
    }

    [Fact]
    public async Task AFailedWriteLeavesTheWorkspaceMatchingTheDisk()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Uses Unix file modes.");
            return;
        }

        ProjectSession session = await _fixture.LoadAsync();
        string path = _fixture.GetPath("Assets/Game/Core/Stats.cs");
        string original = _fixture.ReadText("Assets/Game/Core/Stats.cs");
        UnixFileMode mode = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, UnixFileMode.UserRead);
        ApplyChangesResult result;
        try
        {
            result = await ChangeTextAsync(session, "Assets/Game/Core/Stats.cs", "namespace Game.Core { public struct OnlyInMemory { } }");
        }
        finally
        {
            File.SetUnixFileMode(path, mode);
        }

        Assert.False(result.Succeeded);
        Assert.Equal(original, _fixture.ReadText("Assets/Game/Core/Stats.cs"));
        Solution solution = await session.GetSynchronizedSolutionAsync(["Assets/Game/Core/Stats.cs"], Token);
        Document document = Assert.Single(session.FindDocuments(solution, "Assets/Game/Core/Stats.cs"));
        Assert.Equal(original, (await document.GetTextAsync(Token)).ToString());
    }

    [Fact]
    public async Task KeepsTheBytesOfAFileThatIsNotUtf8()
    {
        // "// café" in Windows-1252, which is not valid UTF-8.
        _fixture.WriteBytes("Assets/Game/Core/Stats.cs", [.. "// caf"u8, 0xE9, .. "\nnamespace Game.Core { public struct Stats { } }\n"u8]);
        ProjectSession session = await _fixture.LoadAsync();
        Document document = Assert.Single(session.FindDocuments(session.CurrentSolution, "Assets/Game/Core/Stats.cs"));
        string text = (await document.GetTextAsync(Token)).ToString();

        ApplyChangesResult result = await session.ApplyChangesAsync(
            document.WithText(SourceText.From(text.Replace("struct Stats { }", "struct Stats { int Health; }", StringComparison.Ordinal))).Project.Solution,
            null,
            Token);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(
            [.. "// caf"u8, 0xE9, .. "\nnamespace Game.Core { public struct Stats { int Health; } }\n"u8],
            _fixture.ReadBytes("Assets/Game/Core/Stats.cs"));
    }

    private async Task<ApplyChangesResult> ChangeTextAsync(ProjectSession session, string relativePath, string text, bool sync = true)
    {
        Solution solution = sync ? await session.GetSynchronizedSolutionAsync([relativePath], Token) : session.CurrentSolution;
        Document document = Assert.Single(session.FindDocuments(solution, relativePath));
        return await session.ApplyChangesAsync(document.WithText(SourceText.From(text)).Project.Solution, null, Token);
    }
}
