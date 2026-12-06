using Unilens.Features.Assets;

namespace Unilens.Tests.Features.Assets;

public sealed class UnityYamlFileTests
{
    private const string Text = """
        %YAML 1.1
        %TAG !u! tag:unity3d.com,2011:
        --- !u!1 &-1234
        GameObject:
          m_Name: 'Boss: Final'
        --- !u!114 &11400 stripped
        MonoBehaviour:
          m_CorrespondingSourceObject: {fileID: 77, guid: ABCDEF0123456789ABCDEF0123456789, type: 3}
          m_PrefabInstance: {fileID: 900}
          m_GameObject: {fileID: 0}
          m_Script: {fileID: 11500000, guid: a0000000000000000000000000000001, type: 3}
        --- !u!1001 &900
        PrefabInstance:
          m_Modification:
            serializedVersion: 3
            m_TransformParent: {fileID: 400}
            m_Modifications:
            - target: {fileID: 77, guid: abcdef0123456789abcdef0123456789, type: 3}
              propertyPath: 'items.Array.data[2].count'
              value: 3
              objectReference: {fileID: 0}
            - target: {fileID: 78, guid: abcdef0123456789abcdef0123456789, type: 3}
              propertyPath: m_Name
              value: Renamed
              objectReference: {fileID: 0}
          m_SourcePrefab: {fileID: 100100000, guid: abcdef0123456789abcdef0123456789, type: 3}
        """;

    [Fact]
    public void SplitsDocumentsAndReadsTheirLinks()
    {
        UnityYamlFile file = UnityYamlFile.Parse("Assets/A.unity", Text);

        Assert.Equal(3, file.Documents.Count);
        UnityYamlDocument gameObject = file.Find(-1234)!;
        Assert.Equal("GameObject", gameObject.TypeName);
        Assert.Equal("Boss: Final", gameObject.Name);
        Assert.False(gameObject.Stripped);

        UnityYamlDocument component = file.Find(11400)!;
        Assert.True(component.Stripped);
        Assert.Equal(114, component.ClassId);
        Assert.Equal("a0000000000000000000000000000001", component.ScriptGuid);
        Assert.Equal(new ObjectReference(77, "abcdef0123456789abcdef0123456789"), component.CorrespondingSource);
        Assert.Equal(900, component.PrefabInstance.FileId);

        UnityYamlDocument instance = file.Find(900)!;
        Assert.Equal(400, instance.TransformParent.FileId);
        Assert.Equal("abcdef0123456789abcdef0123456789", instance.SourcePrefab.Guid);
        Assert.Equal(["items.Array.data[2].count", "m_Name"], instance.Modifications.Select(m => m.PropertyPath));
        Assert.Equal(["3", "Renamed"], instance.Modifications.Select(m => m.Value));
        Assert.Equal("propertyPath: 'items.Array.data[2].count'", file.GetLine(instance.Modifications[0].Line).Trim().ToString());
    }

    [Theory]
    [InlineData("speed", "speed", true)]
    [InlineData("speed.x", "speed", true)]
    [InlineData("speedy", "speed", false)]
    [InlineData("items.Array.size", "items", true)]
    [InlineData("items.Array.data[3].count", "items.count", true)]
    [InlineData("items.Array.data[3].count", "items", true)]
    [InlineData("items.Array.data[3].counter", "items.count", false)]
    [InlineData("other.count", "items.count", false)]
    public void MatchesPrefabPropertyPathsToFields(string propertyPath, string field, bool matches)
    {
        Assert.Equal(matches, AssetUsageFinder.PropertyPathMatches(propertyPath, field));
    }

    [Theory]
    [InlineData("\"\\u041A\\u043D\\u043E\\u043F\\u043A\\u0430\"", "Кнопка")]
    [InlineData("\"8\\xB0\"", "8°")]
    [InlineData("\"Say \\\"hi\\\"\\tnow\\\\\"", "Say \"hi\"\tnow\\")]
    [InlineData("\"\\U0001F600 \\uD83D\\uDE00\"", "😀 😀")]
    [InlineData("\"cut \\u04\"", "cut \\u04")]
    [InlineData("\"unknown \\q\"", "unknown \\q")]
    [InlineData("'It''s'", "It's")]
    [InlineData("plain \\u041A", "plain \\u041A")]
    public void UnquotesScalarsAndDecodesDoubleQuotedEscapes(string scalar, string expected)
    {
        Assert.Equal(expected, UnityYaml.Unquote(scalar));
    }

    [Fact]
    public void ParsesFlowMapsWithQuotedValues()
    {
        Dictionary<string, string> map = UnityYaml.ParseFlowMap("{class: 'List`1[[A, B]]', ns: , asm: 'It''s'}")!;

        Assert.Equal("List`1[[A, B]]", map["class"]);
        Assert.Equal(string.Empty, map["ns"]);
        Assert.Equal("It's", map["asm"]);
        Assert.Null(UnityYaml.ParseFlowMap("not a map"));
        Assert.True(UnityYaml.ParseObjectReference("{fileID: 0}").IsNull);
    }
}
