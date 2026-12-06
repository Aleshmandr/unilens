using Microsoft.CodeAnalysis;
using Unilens.Features.Navigation;
using Unilens.Symbols;
using Unilens.Tests.Infrastructure;
using Unilens.Workspace;

namespace Unilens.Tests.Features.Navigation;

/// <summary>A loaded fixture and the navigation services over it, shared by a test class that never changes its files.</summary>
public abstract class NavigationFixtureBase : IAsyncLifetime
{
    private readonly string _fixtureName;

    protected NavigationFixtureBase(string fixtureName)
    {
        _fixtureName = fixtureName;
    }

    public FixtureProject Fixture { get; private set; } = null!;

    public ProjectSession Session { get; private set; } = null!;

    public SymbolSearch Search { get; private set; } = null!;

    public DefinitionFinder Definitions { get; private set; } = null!;

    public ReferenceSearch References { get; private set; } = null!;

    public ImplementationSearch Implementations { get; private set; } = null!;

    public CallHierarchy Calls { get; private set; } = null!;

    public SymbolInfoReport Info { get; private set; } = null!;

    public FileOutline Outline { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Fixture = FixtureProject.Create(_fixtureName);
        Session = await Fixture.LoadAsync();
        SymbolResolver resolver = new(Session);
        PackageSourceLocator packages = new(Session);
        Search = new SymbolSearch(Session);
        Definitions = new DefinitionFinder(Session, resolver, packages);
        References = new ReferenceSearch(Session, resolver);
        Implementations = new ImplementationSearch(Session, resolver);
        Calls = new CallHierarchy(Session, resolver);
        Info = new SymbolInfoReport(Session, resolver, packages);
        Outline = new FileOutline(Session);
    }

    public ValueTask DisposeAsync()
    {
        Fixture.Dispose();
        return ValueTask.CompletedTask;
    }

    public Task<Solution> SolutionAsync() => Session.GetSynchronizedSolutionAsync(null, TestContext.Current.CancellationToken);
}

/// <summary>The shared BasicProject fixture.</summary>
public sealed class BasicNavigationFixture() : NavigationFixtureBase(FixtureProject.Basic);

/// <summary>
/// The shared NavigationProject fixture: a partial type and partial method, an abstract, virtual and override chain, an
/// interface with a derived interface, a file linked into two projects (Assets/Shared/Linked.cs), writes and event
/// subscriptions, and the package Nav.Tools loaded as an assembly with its sources in Library/PackageCache.
/// </summary>
public sealed class NavigationProjectFixture() : NavigationFixtureBase("NavigationProject");

/// <summary>Helpers for asserting on tool text.</summary>
internal static class NavigationText
{
    public static string[] Lines(string text) => text.Split('\n');

    public static CancellationToken Token => TestContext.Current.CancellationToken;
}
