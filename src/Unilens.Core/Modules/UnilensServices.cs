using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Unilens.Assets;
using Unilens.Symbols;
using Unilens.Workspace;

namespace Unilens.Modules;

/// <summary>The service registrations of a daemon: core services first, then every <see cref="IUnilensModule"/>.</summary>
public static class UnilensServices
{
    /// <summary>
    /// Registers the core services around <paramref name="session"/> (the session, its configuration,
    /// <see cref="SymbolResolver"/>, <see cref="NullUnityAssetIndex"/> as <see cref="IUnityAssetIndex"/>), then the modules
    /// found in <paramref name="moduleAssemblies"/> (default: Unilens.Core and the entry assembly). Logging is the
    /// caller's to register.
    /// </summary>
    public static IServiceCollection AddUnilens(this IServiceCollection services, ProjectSession session, params Assembly[] moduleAssemblies)
    {
        services.AddSingleton(session);
        services.AddSingleton(session.Configuration);
        services.AddSingleton<SymbolResolver>();
        services.AddSingleton<IUnityAssetIndex, NullUnityAssetIndex>();

        foreach (IUnilensModule module in DiscoverModules(moduleAssemblies.Length > 0 ? moduleAssemblies : DefaultAssemblies()))
        {
            module.ConfigureServices(services);
        }

        return services;
    }

    /// <summary>Creates one instance of every concrete <see cref="IUnilensModule"/> in the assemblies, ordered by full name.</summary>
    public static IReadOnlyList<IUnilensModule> DiscoverModules(IEnumerable<Assembly> assemblies)
    {
        return [.. assemblies
            .Distinct()
            .SelectMany(GetLoadableTypes)
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IUnilensModule).IsAssignableFrom(t) && t.GetConstructor(Type.EmptyTypes) is not null)
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .Select(t => (IUnilensModule)Activator.CreateInstance(t)!)];
    }

    private static Assembly[] DefaultAssemblies()
    {
        List<Assembly> assemblies = [typeof(UnilensServices).Assembly];
        if (Assembly.GetEntryAssembly() is { } entry)
        {
            assemblies.Add(entry);
        }

        return [.. assemblies];
    }

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            return exception.Types.OfType<Type>();
        }
    }
}
