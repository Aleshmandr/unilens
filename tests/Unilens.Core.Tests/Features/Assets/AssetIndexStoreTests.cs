using Unilens.Features.Assets;

namespace Unilens.Tests.Features.Assets;

public sealed class AssetIndexStoreTests
{
    private const string Original = "Assets/Enemies/Orc.prefab";
    private const string Copy = "Assets/Enemies copy/Orc.prefab";

    [Fact]
    public void AGuidThatACopyGaveUpMapsBackToTheAssetThatStillHasIt()
    {
        AssetIndexStore store = new();
        store.SetFile(Original + ".meta", Meta("a0000000000000000000000000000001"));
        store.SetFile(Copy + ".meta", Meta("a0000000000000000000000000000001"));

        // "Assets/Enemies copy/" sorts before "Assets/Enemies/", so the copy wins while both claim the GUID.
        Assert.Equal(Copy, store.GetPath(Guid("a0000000000000000000000000000001")));
        Assert.Equal(1, store.DuplicateGuidCount);

        // Unity gives the copy a new GUID on import.
        store.SetFile(Copy + ".meta", Meta("b0000000000000000000000000000002"));

        Assert.Equal(Original, store.GetPath(Guid("a0000000000000000000000000000001")));
        Assert.Equal(Copy, store.GetPath(Guid("b0000000000000000000000000000002")));
        Assert.Equal(0, store.DuplicateGuidCount);
    }

    [Fact]
    public void DeletingEveryCopyOfADuplicatedGuidForgetsIt()
    {
        AssetIndexStore store = new();
        store.SetFile(Original + ".meta", Meta("a0000000000000000000000000000001"));
        store.SetFile(Copy + ".meta", Meta("a0000000000000000000000000000001"));
        store.SetFile("Assets/Third/Orc.prefab.meta", Meta("a0000000000000000000000000000001"));

        store.SetFile(Copy + ".meta", null);
        Assert.Equal(Original, store.GetPath(Guid("a0000000000000000000000000000001")));
        Assert.Equal(1, store.DuplicateGuidCount);

        store.RemoveUnder(["Assets/Enemies", "Assets/Third"]);
        Assert.Null(store.GetPath(Guid("a0000000000000000000000000000001")));
        Assert.Equal(0, store.DuplicateGuidCount);
        Assert.Equal(0, store.AssetCount);
    }

    private static ScannedContent Meta(string guid) => new(Guid(guid), [], [], [], []);

    private static AssetGuid Guid(string text)
    {
        Assert.True(AssetGuid.TryParse(text, out AssetGuid guid));
        return guid;
    }
}
