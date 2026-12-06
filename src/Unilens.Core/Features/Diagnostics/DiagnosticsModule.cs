using Microsoft.Extensions.DependencyInjection;
using Unilens.Modules;

namespace Unilens.Features.Diagnostics;

/// <summary>Registers the diagnostics feature: one <see cref="DiagnosticsService"/> per daemon, holding its caches.</summary>
public sealed class DiagnosticsModule : IUnilensModule
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<DiagnosticsService>();
    }
}
