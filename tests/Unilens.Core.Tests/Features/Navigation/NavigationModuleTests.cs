using Microsoft.Extensions.DependencyInjection;
using Unilens.Features.Navigation;
using Unilens.Modules;

namespace Unilens.Tests.Features.Navigation;

public sealed class NavigationModuleTests
{
    [Fact]
    public void RegistersEveryNavigationServiceOnceAsASingleton()
    {
        ServiceCollection services = new();

        new NavigationModule().ConfigureServices(services);

        Type[] expected =
        [
            typeof(PackageSourceLocator), typeof(SymbolSearch), typeof(DefinitionFinder), typeof(ReferenceSearch), typeof(ImplementationSearch),
            typeof(CallHierarchy), typeof(SymbolInfoReport), typeof(FileOutline),
        ];
        Assert.Equal(expected.Order(TypeComparer.Instance), services.Select(s => s.ServiceType).Order(TypeComparer.Instance));
        Assert.All(services, s => Assert.Equal(ServiceLifetime.Singleton, s.Lifetime));
    }

    [Fact]
    public void IsDiscoveredInTheCoreAssembly()
    {
        IReadOnlyList<IUnilensModule> modules = UnilensServices.DiscoverModules([typeof(NavigationModule).Assembly]);

        Assert.Contains(modules, m => m is NavigationModule);
    }

    private sealed class TypeComparer : IComparer<Type>
    {
        public static readonly TypeComparer Instance = new();

        public int Compare(Type? x, Type? y) => string.CompareOrdinal(x?.FullName, y?.FullName);
    }
}
