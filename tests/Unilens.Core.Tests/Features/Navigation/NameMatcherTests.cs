using Unilens.Features.Navigation;

namespace Unilens.Tests.Features.Navigation;

public sealed class NameMatcherTests
{
    [Theory]
    [InlineData("GameplaySystem", "GameplaySystem", 0)]
    [InlineData("GameplaySystem", "gameplaysystem", 1)]
    [InlineData("GameplaySystem", "Gameplay", 2)]
    [InlineData("GameplaySystem", "gameplay", 3)]
    [InlineData("GameplaySystem", "GSys", 4)]
    [InlineData("GameplaySystem", "gasy", 4)]
    [InlineData("GameplaySystem", "GS", 4)]
    [InlineData("UIFrame", "UFr", 4)]
    [InlineData("IVehicleLocomotion", "VLoco", 5)]
    [InlineData("GameplaySystem", "play", 6)]
    [InlineData("GameplaySystem", "System", 5)]
    public void RanksMatchesBestFirst(string name, string pattern, int rank)
    {
        Assert.Equal(rank, NameMatcher.Rank(name, pattern));
    }

    [Theory]
    [InlineData("GameplaySystem", "SG")]
    [InlineData("GameplaySystem", "Gx")]
    [InlineData("Player", "")]
    public void RejectsWhatDoesNotMatch(string name, string pattern)
    {
        Assert.Null(NameMatcher.Rank(name, pattern));
    }

    [Theory]
    [InlineData("GameplaySystem", "Gameplay|System")]
    [InlineData("UIFrame", "UI|Frame")]
    [InlineData("max_health2", "max|health|2")]
    [InlineData("IVehicleLocomotion", "I|Vehicle|Locomotion")]
    [InlineData("HTTPServer2D", "HTTP|Server|2|D")]
    public void SplitsIdentifiersIntoWords(string name, string words)
    {
        Assert.Equal(words, string.Join('|', NameMatcher.SplitWords(name)));
    }
}
