using Microsoft.Extensions.DependencyInjection;
using Unilens.Modules;

namespace Unilens.Features.Refactoring;

/// <summary>Registers the refactoring services: rename and safe delete.</summary>
public sealed class RefactoringModule : IUnilensModule
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<UnityAssetLookup>();
        services.AddSingleton<RenameService>();
        services.AddSingleton<SafeDeleteService>();
    }
}
