using System.Text;
using Unilens.Features.Assets;

namespace Unilens.Tests.Features.Assets;

public sealed class AssetContentScannerTests
{
    private const string Guid1 = "a0000000000000000000000000000001";
    private const string Guid2 = "b0000000000000000000000000000002";

    private static ScannedContent Scan(string text, AssetFileKind kind = AssetFileKind.Yaml) =>
        new AssetContentScanner().Scan(Encoding.UTF8.GetBytes(text), kind) ?? throw new InvalidOperationException("Not scanned");

    private static Dictionary<string, int> References(ScannedContent content) =>
        content.References.ToDictionary(r => r.Guid.ToString(), r => r.Count);

    [Fact]
    public void CountsYamlReferencesPerGuid()
    {
        ScannedContent content = Scan($"%YAML 1.1\n  m_Script: {{fileID: 11500000, guid: {Guid1}, type: 3}}\n  a: {{fileID: 1, guid: {Guid1}, type: 2}}\n  - {{fileID: 2, guid: {Guid2}, type: 3}}\n");

        Assert.Equal(new Dictionary<string, int> { [Guid1] = 2, [Guid2] = 1 }, References(content));
        Assert.Null(content.OwnGuid);
    }

    [Theory]
    [InlineData("\"guid\": \"A0000000000000000000000000000001\"")]
    [InlineData("{\\\"fileID\\\":2800000,\\\"guid\\\":\\\"a0000000000000000000000000000001\\\",\\\"type\\\":3}")]
    [InlineData("\"GUID:a0000000000000000000000000000001\"")]
    [InlineData("m_AssetGUID: a0000000000000000000000000000001")]
    [InlineData("  - assetGuid: a0000000000000000000000000000001")]
    [InlineData("m_TableCollectionName: GUID:a0000000000000000000000000000001")]
    [InlineData("url(\"project://database/Assets/A.png?fileID=2800000&guid=a0000000000000000000000000000001&type=3#A\")")]
    public void FindsEveryGuidSpelling(string text)
    {
        ScannedContent content = Scan(text, AssetFileKind.Text);

        Assert.Equal(Guid1, Assert.Single(content.References).Guid.ToString());
    }

    [Theory]
    [InlineData("guid: a00000000000000000000000000000011")]
    [InlineData("guid: a000000000000000000000000000001")]
    [InlineData("guid a0000000000000000000000000000001")]
    [InlineData("m_ObjectId: a0000000000000000000000000000001")]
    [InlineData("fluid: a0000000000000000000000000000001")]
    public void IgnoresWhatIsNotAGuidReference(string text)
    {
        Assert.Empty(Scan(text, AssetFileKind.Text).References);
    }

    [Fact]
    public void SkipsYamlFilesWithoutTheHeader()
    {
        Assert.Null(new AssetContentScanner().Scan(Encoding.UTF8.GetBytes($"\0\0binary guid: {Guid1}"), AssetFileKind.Yaml));
        Assert.NotNull(new AssetContentScanner().Scan(Encoding.UTF8.GetBytes($"﻿%YAML 1.1\nguid: {Guid1}"), AssetFileKind.Yaml));
    }

    [Theory]
    [InlineData("fileFormatVersion: 2\nguid: a0000000000000000000000000000001\nModelImporter:\n  externalObjects:\n  - second: {fileID: 2100000, guid: b0000000000000000000000000000002, type: 2}\n")]
    [InlineData("  fileFormatVersion: 2\n  guid: a0000000000000000000000000000001\n  NativeFormatImporter:\n    second: {fileID: 1, guid: b0000000000000000000000000000002, type: 2}\n")]
    public void SeparatesTheMetaFilesOwnGuidFromItsReferences(string text)
    {
        ScannedContent content = Scan(text, AssetFileKind.Meta);

        Assert.Equal(Guid1, content.OwnGuid?.ToString());
        Assert.Equal(Guid2, Assert.Single(content.References).Guid.ToString());
    }

    [Fact]
    public void CollectsPersistentCallMethodNames()
    {
        ScannedContent content = Scan("%YAML 1.1\n        m_MethodName: Heal\n        m_MethodName: Heal\r\n        m_MethodName: 'Fire'\n        m_MethodName: \n");

        Assert.Equal(new Dictionary<string, int> { ["Heal"] = 2, ["Fire"] = 1 }, content.MethodNames.ToDictionary(m => m.Name, m => m.Count));
    }

    [Theory]
    [InlineData(false, "%YAML 1.1\n  m_Events:\n  - time: 0.5\n    functionName: OnChestOpened\n    data: \n  - time: 1\n    functionName: OnChestOpened\n  - time: 2\n    functionName: \"OnStep\"\n")]
    [InlineData(true, "fileFormatVersion: 2\nguid: a0000000000000000000000000000001\nModelImporter:\n  clipAnimations:\n  - name: Open\n    events:\n    - time: 0.5\n      functionName: OnChestOpened\n    - time: 0.7\n      functionName: OnChestOpened\n    - time: 0.9\n      functionName: OnStep\n")]
    public void CollectsAnimationEventFunctionNamesOfClipsAndModels(bool meta, string text)
    {
        ScannedContent content = Scan(text, meta ? AssetFileKind.Meta : AssetFileKind.Yaml);

        Assert.Equal(new Dictionary<string, int> { ["OnChestOpened"] = 2, ["OnStep"] = 1 }, content.AnimationEvents.ToDictionary(m => m.Name, m => m.Count));
        Assert.Empty(content.MethodNames);
    }

    [Fact]
    public void CollectsSerializeReferenceTypeRecords()
    {
        ScannedContent content = Scan(
            "%YAML 1.1\n      type: {class: Dash, ns: Game, asm: Assembly-CSharp}\n      type: {class: Dash, ns: Game, asm: Assembly-CSharp}\n" +
            "      type: {class: 'Outer/Inner', ns: , asm: Other}\n      type: {class: , ns: , asm: }\n");

        Assert.Equal(
            new Dictionary<string, int>
            {
                [AssetContentScanner.ManagedTypeKey("Dash", "Game", "Assembly-CSharp")] = 2,
                [AssetContentScanner.ManagedTypeKey("Outer/Inner", null, "Other")] = 1,
            },
            content.ManagedTypes.ToDictionary(m => m.Name, m => m.Count));
    }

    [Fact]
    public void ReadsLargeFilesInChunksWithoutLosingMatchesAtTheBoundaries()
    {
        string path = Path.Combine(Directory.CreateTempSubdirectory("unilens-scan-").FullName, "Big.asset");
        try
        {
            StringBuilder text = new("%YAML 1.1\n");
            string line = $"  - {{fileID: 1, guid: {Guid1}, type: 3}}\n        m_MethodName: Fire\n";
            int lines = 0;
            while (text.Length < 5 * 1024 * 1024)
            {
                // Shift the lines against the chunk size so that some matches straddle a boundary.
                text.Append(' ', lines % 7).Append(line);
                lines++;
            }

            File.WriteAllText(path, text.ToString());
            ScannedContent content = new AssetContentScanner().Scan(path, AssetFileKind.Yaml, TestContext.Current.CancellationToken)!;

            Assert.Equal(lines, Assert.Single(content.References).Count);
            Assert.Equal(lines, Assert.Single(content.MethodNames).Count);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }
}
