using Microsoft.Extensions.DependencyInjection;
using Unilens.Features.Formatting;
using Unilens.Features.Refactoring;
using Unilens.Modules;
using Unilens.Tests.Infrastructure;
using Unilens.Workspace;

namespace Unilens.Tests.Features.Refactoring;

public sealed class RefactoringModuleTests
{
    [Fact]
    public void TheModulesRegisterTheServicesAsSingletons()
    {
        using FixtureProject fixture = FixtureProject.Create(RefactoringFixture.Name);
        ProjectSession session = fixture.CreateSession();
        ServiceCollection services = new();

        services.AddUnilens(session, typeof(RefactoringModule).Assembly);

        foreach (Type type in new[] { typeof(UnityAssetLookup), typeof(RenameService), typeof(SafeDeleteService), typeof(OrganizeUsingsService), typeof(FormatDocumentService) })
        {
            ServiceDescriptor descriptor = Assert.Single(services, d => d.ServiceType == type);
            Assert.Equal(ServiceLifetime.Singleton, descriptor.Lifetime);
        }
    }
}
