using Microsoft.Extensions.DependencyInjection;

namespace Unilens.Modules;

/// <summary>
/// Registers a feature's services in the daemon container. Implementations need a public parameterless constructor and
/// are found by reflection in the Unilens assemblies; they run after the core registrations, so a module may replace a
/// core service (the assets module replaces <see cref="Assets.IUnityAssetIndex"/>).
/// </summary>
public interface IUnilensModule
{
    void ConfigureServices(IServiceCollection services);
}

/// <summary>
/// A long-running background job of a feature (for example, building the asset index). The daemon resolves every
/// registered <see cref="IUnilensBackgroundTask"/> after the session starts loading and runs it until shutdown.
/// </summary>
public interface IUnilensBackgroundTask
{
    /// <summary>Runs until <paramref name="stoppingToken"/> is cancelled. Exceptions are logged, not rethrown.</summary>
    Task RunAsync(CancellationToken stoppingToken);
}
