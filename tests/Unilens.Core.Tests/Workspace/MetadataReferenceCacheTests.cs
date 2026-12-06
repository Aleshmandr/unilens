using Microsoft.Extensions.Logging.Abstractions;
using Unilens.Tests.Infrastructure;
using Unilens.Workspace;

namespace Unilens.Tests.Workspace;

public sealed class MetadataReferenceCacheTests : IDisposable
{
    private readonly FixtureProject _fixture = FixtureProject.Create();

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public void RetainDropsAssembliesNoProjectUsesAnyMore()
    {
        MetadataReferenceCache cache = new(NullLogger.Instance);
        string engine = _fixture.GetPath("Library/UnityStubs/UnityEngine.dll");
        string editor = _fixture.GetPath("Library/UnityStubs/UnityEditor.dll");
        Assert.NotNull(cache.Get(engine));
        Assert.NotNull(cache.Get(editor));

        cache.Retain([engine]);

        Assert.Equal(1, cache.Count);
        Assert.NotNull(cache.Get(engine));
        Assert.Equal(1, cache.Count);
    }
}
