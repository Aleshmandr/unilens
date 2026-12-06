using Microsoft.Extensions.DependencyInjection;
using Unilens.Modules;

namespace Unilens.Features.Navigation;

/// <summary>Registers the navigation services: symbol search, definitions, references, implementations, calls, info, outline.</summary>
public sealed class NavigationModule : IUnilensModule
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<PackageSourceLocator>();
        services.AddSingleton<SymbolSearch>();
        services.AddSingleton<DefinitionFinder>();
        services.AddSingleton<ReferenceSearch>();
        services.AddSingleton<ImplementationSearch>();
        services.AddSingleton<CallHierarchy>();
        services.AddSingleton<SymbolInfoReport>();
        services.AddSingleton<FileOutline>();
    }
}
