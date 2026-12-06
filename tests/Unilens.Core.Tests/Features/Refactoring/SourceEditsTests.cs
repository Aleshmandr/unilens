using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Unilens.Features.Refactoring;

namespace Unilens.Tests.Features.Refactoring;

public sealed class SourceEditsTests
{
    [Theory]
    [InlineData("using System;\nusing UnityEngine;\n\nclass C { }\n", "using System;\nusing UnityEngine;\nusing UnityEngine.Serialization;\n\nclass C { }\n")]
    [InlineData("using System;\nusing Zenject;\n\nclass C { }\n", "using System;\nusing UnityEngine.Serialization;\nusing Zenject;\n\nclass C { }\n")]
    [InlineData("using Zenject;\nusing System;\n\nclass C { }\n", "using Zenject;\nusing System;\nusing UnityEngine.Serialization;\n\nclass C { }\n")]
    [InlineData("// Header\nclass C { }\n", "// Header\nusing UnityEngine.Serialization;\n\nclass C { }\n")]
    [InlineData("namespace N\n{\n    using System;\n\n    class C { }\n}\n", "namespace N\n{\n    using System;\n    using UnityEngine.Serialization;\n\n    class C { }\n}\n")]
    [InlineData("using System;\r\n\r\nclass C { }", "using System;\r\nusing UnityEngine.Serialization;\r\n\r\nclass C { }")]
    [InlineData("using UnityEngine.Serialization;\nclass C { }\n", "using UnityEngine.Serialization;\nclass C { }\n")]
    public void AddsAUsingWhereTheFileKeepsThem(string source, string expected)
    {
        SourceText text = SourceText.From(source);
        CompilationUnitSyntax root = (CompilationUnitSyntax)CSharpSyntaxTree.ParseText(text, cancellationToken: TestContext.Current.CancellationToken).GetRoot(TestContext.Current.CancellationToken);
        int position = root.DescendantNodes().OfType<ClassDeclarationSyntax>().Single().SpanStart;

        TextChange? change = SourceEdits.AddUsing(text, root, position, "UnityEngine.Serialization", systemFirst: true);

        Assert.Equal(expected, change is { } value ? text.WithChanges(value).ToString() : source);
    }

    [Theory]
    [InlineData("using UnityEngine;\n#if UNITY_EDITOR\nusing UnityEditor;\n#endif\n\nclass C { }\n", "using UnityEngine;\nusing UnityEngine.Serialization;\n#if UNITY_EDITOR\nusing UnityEditor;\n#endif\n\nclass C { }\n")]
    [InlineData("using System;\n#if UNITY_EDITOR\nusing UnityEditor;\n#endif\nusing Zenject;\n\nclass C { }\n", "using System;\n#if UNITY_EDITOR\nusing UnityEditor;\n#endif\nusing UnityEngine.Serialization;\nusing Zenject;\n\nclass C { }\n")]
    [InlineData("#if UNITY_EDITOR\nusing UnityEditor;\nusing Zenject;\n\nclass C { }\n#endif\n", "#if UNITY_EDITOR\nusing UnityEditor;\nusing UnityEngine.Serialization;\nusing Zenject;\n\nclass C { }\n#endif\n")]
    public void NeverAddsAUsingToAnIfBranchTheCodeIsNotIn(string source, string expected)
    {
        SourceText text = SourceText.From(source);
        CSharpParseOptions options = new(preprocessorSymbols: ["UNITY_EDITOR"]);
        CompilationUnitSyntax root = (CompilationUnitSyntax)CSharpSyntaxTree.ParseText(text, options, cancellationToken: TestContext.Current.CancellationToken).GetRoot(TestContext.Current.CancellationToken);
        int position = root.DescendantNodes().OfType<ClassDeclarationSyntax>().Single().SpanStart;

        TextChange? change = SourceEdits.AddUsing(text, root, position, "UnityEngine.Serialization", systemFirst: true);

        Assert.Equal(expected, change is { } value ? text.WithChanges(value).ToString() : source);
    }

    [Theory]
    [InlineData("class C\n{\n    public int a;\n}\n", "class C\n{\n    [X]\n    public int a;\n}\n")]
    [InlineData("class C\n{\n    [S] public int a;\n}\n", "class C\n{\n    [S] [X] public int a;\n}\n")]
    [InlineData("class C\n{\n    /// <summary>A.</summary>\n    [S]\n    public int a;\n}\n", "class C\n{\n    /// <summary>A.</summary>\n    [S]\n    [X]\n    public int a;\n}\n")]
    public void InsertsAnAttributeInTheStyleOfTheDeclaration(string source, string expected)
    {
        SourceText text = SourceText.From(source);
        FieldDeclarationSyntax field = CSharpSyntaxTree.ParseText(text, cancellationToken: TestContext.Current.CancellationToken).GetRoot(TestContext.Current.CancellationToken).DescendantNodes().OfType<FieldDeclarationSyntax>().Single();

        Assert.Equal(expected, text.WithChanges(SourceEdits.InsertAttributeList(text, field, "[X]")).ToString());
    }

    [Theory]
    [InlineData("System", "UnityEngine", true, -1)]
    [InlineData("Arena", "System.Text", true, 1)]
    [InlineData("Arena", "System.Text", false, -1)]
    [InlineData("UnityEngine", "UnityEngine.Serialization", true, -1)]
    [InlineData("UnityEngine.UI", "UnityEngineX", true, -1)]
    [InlineData("unity", "Unity", true, 1)]
    public void ComparesNamespacesAsVisualStudioSortsThem(string left, string right, bool systemFirst, int sign)
    {
        Assert.Equal(sign, Math.Sign(SourceEdits.CompareNamespaces(left, right, systemFirst)));
    }
}
