using Microsoft.CodeAnalysis.CSharp;
using Unilens.Features.Diagnostics;

namespace Unilens.Tests.Features.Diagnostics;

public sealed class PublicSurfaceTests
{
    private const string Calculator = """
        namespace Game
        {
            /// <summary>Damage.</summary>
            public class Calculator : Base
            {
                public const int Max = 10;
                public int Multiplier = 2;
                private int secret;

                public int Compute(int value)
                {
                    return value * Multiplier;
                }

                public int Total { get; private set; }

                private void Hidden()
                {
                }

                public event System.Action Changed;
            }

            public enum Mode { Easy, Hard }

            internal interface IShape
            {
                int Area();
            }
        }
        """;

    [Fact]
    public void BodiesCommentsAndFormattingDoNotChangeTheSurface()
    {
        string edited = Calculator
            .Replace("return value * Multiplier;", "int result = value * Multiplier * 2; // doubled\n            return result;", StringComparison.Ordinal)
            .Replace("public int Compute(int value)", "public  int   Compute( int value )", StringComparison.Ordinal)
            .Replace("/// <summary>Damage.</summary>", "// Nothing here.", StringComparison.Ordinal);

        Assert.True(Compare(Calculator, edited).IsEmpty);
    }

    [Fact]
    public void PrivateMembersOfANonPartialTypeDoNotCount()
    {
        string edited = Calculator
            .Replace("private int secret;", "private string secret;", StringComparison.Ordinal)
            .Replace("private void Hidden()", "private void Hidden(int value)", StringComparison.Ordinal);

        Assert.True(Compare(Calculator, edited).IsEmpty);
    }

    [Fact]
    public void PrivateMembersOfAPartialTypeCount()
    {
        string before = Calculator.Replace("public class Calculator", "public partial class Calculator", StringComparison.Ordinal);
        string after = before.Replace("private void Hidden()", "private void Hidden(int value)", StringComparison.Ordinal);

        SurfaceChange change = Compare(before, after);

        Assert.Equal(["Calculator.Hidden"], change.Changed);
        Assert.Contains("Hidden", (IReadOnlySet<string>)change.SearchNames);
    }

    [Fact]
    public void ReportsChangedAddedAndRemovedMembers()
    {
        string edited = Calculator
            .Replace("public int Compute(int value)", "public int Compute(int value, int bonus)", StringComparison.Ordinal)
            .Replace("public int Multiplier = 2;", "public int Factor = 2;", StringComparison.Ordinal)
            .Replace("public int Total { get; private set; }", "public int Total { get; set; }", StringComparison.Ordinal);

        SurfaceChange change = Compare(Calculator, edited);

        Assert.Equal(["Calculator.Compute", "Calculator.Total"], change.Changed);
        Assert.Equal(["Calculator.Multiplier"], change.Removed);
        Assert.Equal(["Calculator.Factor"], change.Added);
        Assert.Equal(["Compute", "Factor", "Multiplier", "Total"], change.SearchNames.Order(StringComparer.Ordinal));
        Assert.Equal("Calculator.Compute changed, Calculator.Total changed, Calculator.Multiplier removed, Calculator.Factor added", change.Describe());
    }

    [Fact]
    public void AnAddedOverloadChangesTheMemberGroup()
    {
        string edited = Calculator.Replace(
            "public int Total",
            "public int Compute(long value) => 0;\n\n        public int Total",
            StringComparison.Ordinal);

        Assert.Equal(["Calculator.Compute"], Compare(Calculator, edited).Changed);
    }

    [Fact]
    public void AccessibilityBaseTypesConstantsAndEnumMembersCount()
    {
        Assert.Equal(["Calculator"], Compare(Calculator, Calculator.Replace("public class Calculator : Base", "public class Calculator : Other", StringComparison.Ordinal)).Changed);
        Assert.Equal(["Calculator.Compute"], Compare(Calculator, Calculator.Replace("public int Compute", "internal int Compute", StringComparison.Ordinal)).Changed);
        Assert.Equal(["Calculator.Max"], Compare(Calculator, Calculator.Replace("Max = 10", "Max = 11", StringComparison.Ordinal)).Changed);
        Assert.Equal(["Mode.Hard"], Compare(Calculator, Calculator.Replace("Easy, Hard", "Easy", StringComparison.Ordinal)).Removed);
        Assert.Empty(Compare(Calculator, Calculator.Replace("public int Multiplier = 2;", "public int Multiplier = 3;", StringComparison.Ordinal)).SearchNames);
    }

    [Fact]
    public void InterfaceMembersAlsoSearchForTheInterface()
    {
        SurfaceChange change = Compare(Calculator, Calculator.Replace("int Area();", "int Area();\n        int Perimeter();", StringComparison.Ordinal));

        Assert.Equal(["IShape.Perimeter"], change.Added);
        Assert.Equal(["IShape", "Perimeter"], change.SearchNames.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ConstructorsSearchForTheirType()
    {
        string before = "public class Box { public Box(int size) { } }";
        string after = "public class Box { public Box(int size, int depth) { } }";

        SurfaceChange change = Compare(before, after);

        Assert.Equal(["Box..ctor"], change.Changed);
        Assert.Equal(["Box"], change.SearchNames);
    }

    [Fact]
    public void AttributeTypesAlsoSearchForTheShortName()
    {
        SurfaceChange change = Compare(string.Empty, "public sealed class MarkerAttribute : System.Attribute { }");

        Assert.Equal(["Marker", "MarkerAttribute"], change.SearchNames.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AGlobalUsingChangesEveryDocument()
    {
        SurfaceChange change = Compare("class A { }", "global using System.Linq;\nclass A { }");

        Assert.Contains(PublicSurface.AllDocuments, (IReadOnlySet<string>)change.SearchNames);
    }

    [Fact]
    public void AttributesCountOnlyWhenTheyChangeHowOtherFilesCompile()
    {
        string before = "public class W { public int Size; public void Spin() { } }";

        SurfaceChange obsolete = Compare(before, before.Replace("public void Spin()", "[System.Obsolete(\"gone\", true)] public void Spin()", StringComparison.Ordinal));
        SurfaceChange serialized = Compare(before, before.Replace("public int Size;", "[SerializeField] public int Size;", StringComparison.Ordinal));
        SurfaceChange friends = Compare("[assembly: InternalsVisibleTo(\"X\")]\nclass A { }", "class A { }");

        Assert.Equal(["W.Spin"], obsolete.Changed);
        Assert.True(serialized.IsEmpty);
        Assert.Contains(PublicSurface.AllDocuments, (IReadOnlySet<string>)friends.SearchNames);
    }

    [Fact]
    public void ARenamedNamespaceSearchesForItsLastSegment()
    {
        SurfaceChange change = Compare("namespace Game.Extra { public class Tool { } }", "namespace Game.Other { public class Tool { } }");

        Assert.Equal(["Extra", "Other", "Tool"], change.SearchNames.Order(StringComparer.Ordinal));
        Assert.Contains("namespace Game.Extra removed", change.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void InterfaceMembersReachDerivedTypesAndChangedConstructorsReachImplicitUses()
    {
        SurfaceChange member = Compare(Calculator, Calculator.Replace("int Area();", "int Area();\n        int Perimeter();", StringComparison.Ordinal));
        SurfaceChange constructor = Compare("public class Box { public Box(int size) { } }", "public class Box { public Box(int size, int depth) { } }");
        SurfaceChange addedConstructor = Compare("public class Box { }", "public class Box { public Box(int size) { } }");

        Assert.Equal(["IShape"], member.HierarchyTypes);
        Assert.Empty(member.ImplicitUseTypes);
        Assert.Equal(["Box"], constructor.ImplicitUseTypes);
        Assert.Empty(addedConstructor.ImplicitUseTypes);
    }

    [Fact]
    public void AFirstCheckTreatsEveryDeclarationAsAdded()
    {
        SurfaceChange change = Read(Calculator).AsAdded();

        Assert.Empty(change.Changed);
        Assert.Contains("Calculator.Compute", change.Added);
        Assert.Contains("IShape", change.Added);
        Assert.DoesNotContain("Calculator.Hidden", change.Added);
        Assert.DoesNotContain("Calculator.secret", change.Added);
        Assert.DoesNotContain("namespace Game", change.Added);
        Assert.Empty(change.HierarchyTypes);
    }

    private static SurfaceChange Compare(string before, string after) => Read(before).CompareTo(Read(after));

    private static PublicSurface Read(string text) =>
        PublicSurface.Read(CSharpSyntaxTree.ParseText(text, cancellationToken: TestContext.Current.CancellationToken).GetRoot(TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
}
