using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Unilens.Assets;
using Unilens.Modules;

namespace Unilens.Features.Assets;

/// <summary>
/// Registers the asset index (replacing <see cref="NullUnityAssetIndex"/>; it is also the background task that builds
/// it) and the services of the asset tools.
/// </summary>
public sealed class AssetsModule : IUnilensModule
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<UnityAssetIndex>();
        services.Replace(ServiceDescriptor.Singleton<IUnityAssetIndex>(provider => provider.GetRequiredService<UnityAssetIndex>()));
        services.AddSingleton<IUnilensBackgroundTask>(provider => provider.GetRequiredService<UnityAssetIndex>());
        services.AddSingleton<SerializedFieldService>();
        services.AddSingleton<AssetReferenceService>();
    }
}
