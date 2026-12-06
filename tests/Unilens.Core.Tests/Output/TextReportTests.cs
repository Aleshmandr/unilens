using Microsoft.CodeAnalysis;
using Unilens.Output;
using Unilens.Symbols;
using Unilens.Tests.Infrastructure;
using Unilens.Workspace;

namespace Unilens.Tests.Output;

public sealed class TextReportTests : IDisposable
{
    private readonly FixtureProject _fixture = FixtureProject.Create();

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public void FormatsLocationsRelativeToTheRoot()
    {
        TextReport report = new(_fixture.CreateSession());

        report.Location(_fixture.GetPath("Assets/Scripts/Player.cs"), 3, 5, "    public void Heal(int amount)   ", "write");

        Assert.Equal("Assets/Scripts/Player.cs:3:5  public void Heal(int amount)  [write]", report.ToString());
    }

    [Fact]
    public void CutsListsAtTheLimit()
    {
        TextReport report = new(_fixture.CreateSession());

        report.List([1, 2, 3, 4, 5], 3, (r, item) => r.Line(item.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        Assert.Equal("1\n2\n3\n… and 2 more", report.ToString());
    }

    [Fact]
    public void CutsLongLineText()
    {
        string text = TextReport.TrimLineText(new string('x', 500));

        Assert.Equal(TextReport.MaxLineTextLength, text.Length);
        Assert.EndsWith("…", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FormatsSourceAndMetadataLocations()
    {
        ProjectSession session = await _fixture.LoadAsync();
        SymbolResolver resolver = new(session);
        CancellationToken token = TestContext.Current.CancellationToken;
        ISymbol heal = Assert.IsType<SymbolResolution.Found>(await resolver.ResolveAsync(session.CurrentSolution, SymbolQuery.ByName("Player.Heal"), token)).Symbol;
        ISymbol mathf = Assert.IsType<SymbolResolution.Found>(await resolver.ResolveAsync(session.CurrentSolution, SymbolQuery.ByName("Mathf"), token)).Symbol;

        TextReport report = new TextReport(session).Location(heal.Locations[0]).Location(mathf.Locations[0]);

        string[] lines = report.ToString().Split('\n');
        Assert.Matches(@"^Assets/Scripts/Player\.cs:\d+:21  public void Heal\(int amount\)$", lines[0]);
        Assert.Equal("UnityEngine (metadata)", lines[1]);
    }
}
