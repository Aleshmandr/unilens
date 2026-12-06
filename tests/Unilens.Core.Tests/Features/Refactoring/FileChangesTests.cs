using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Unilens.Features.Refactoring;

namespace Unilens.Tests.Features.Refactoring;

public sealed class FileChangesTests
{
    [Fact]
    public void ARemovedLineIsOneChangedLineHoweverLongTheFile()
    {
        StringBuilder body = new();
        for (int index = 0; index < 500; index++)
        {
            body.Append("        int value").Append(index).Append(" = ").Append(index).Append(";\n");
        }

        SourceText oldText = SourceText.From("using A;\nusing B;\n\nclass C\n{\n" + body + "}\n");
        SourceText newText = SourceText.From("using B;\n\nclass C\n{\n" + body + "}\n");

        (ImmutableArray<EditPoint> edits, int changedLines) = FileChanges.Describe(oldText, newText, FileChanges.Diff(oldText, newText));

        Assert.Equal(1, changedLines);
        Assert.Equal(new EditPoint(1, 1, "using B;"), Assert.Single(edits));
    }

    [Fact]
    public void SwappedLinesAreTheirOwnChangesNarrowedToTheDifference()
    {
        SourceText oldText = SourceText.From("using System;\nusing Arena;\nusing Zoo;\n\nclass C\n{\n}\n");
        SourceText newText = SourceText.From("using Arena;\nusing System;\nusing Zoo;\n\nclass C\n{\n}\n");

        IReadOnlyList<TextChange> changes = FileChanges.Diff(oldText, newText);
        (ImmutableArray<EditPoint> edits, int changedLines) = FileChanges.Describe(oldText, newText, changes);

        Assert.Equal(2, changedLines);
        Assert.Equal([1, 3], edits.Select(e => e.Line));
        Assert.Equal(newText.ToString(), oldText.WithChanges(changes).ToString());
    }

    [Fact]
    public void AChangedLineIsNarrowedToTheCharactersThatDiffer()
    {
        SourceText oldText = SourceText.From("class C\n{\n    [SerializeField] private int speed;\n}\n");
        SourceText newText = SourceText.From("class C\n{\n    [SerializeField] [FormerlySerializedAs(\"speed\")] private int velocity;\n}\n");

        IReadOnlyList<TextChange> changes = FileChanges.Diff(oldText, newText);

        Assert.Equal(3, FileChanges.Describe(oldText, newText, changes).Edits.Single().Line);
        Assert.Equal(22, FileChanges.Describe(oldText, newText, changes).Edits.Single().Column);
        Assert.Equal(newText.ToString(), oldText.WithChanges(changes).ToString());
    }

    [Fact]
    public void PairedTokensGiveOneEditPerRenamedIdentifierAndPerReindentedLine()
    {
        SourceText oldText = SourceText.From("class C\n{\nint count;\n    int Twice() => count + count;\n}\n");
        SourceText newText = SourceText.From("class C\n{\n    int total;\n    int Twice() => total + total;\n}\n");

        IReadOnlyList<TextChange> changes = FileChanges.PairTokens(oldText, Parse(oldText), newText, Parse(newText))!;
        (ImmutableArray<EditPoint> edits, int changedLines) = FileChanges.Describe(oldText, newText, changes);

        Assert.Equal(2, changedLines);
        Assert.Equal([(3, 1), (3, 9), (4, 20), (4, 28)], edits.Select(e => (e.Line, e.Column)));
        Assert.Equal(newText.ToString(), oldText.WithChanges(changes).ToString());
        Assert.Null(FileChanges.PairTokens(oldText, Parse(oldText), SourceText.From("class C { }"), Parse(SourceText.From("class C { }"))));
    }

    private static SyntaxNode Parse(SourceText text) => CSharpSyntaxTree.ParseText(text, cancellationToken: TestContext.Current.CancellationToken).GetRoot(TestContext.Current.CancellationToken);
}