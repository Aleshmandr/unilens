using Microsoft.Extensions.DependencyInjection;
using Unilens.Modules;

namespace Unilens.Features.Formatting;

/// <summary>Registers the formatting services: organize usings and format documents.</summary>
public sealed class FormattingModule : IUnilensModule
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<OrganizeUsingsService>();
        services.AddSingleton<FormatDocumentService>();
    }
}
