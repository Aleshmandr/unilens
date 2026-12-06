namespace Unilens.Projects;

/// <summary>What <see cref="ProjectRootLocator.Discover"/> found for a starting folder.</summary>
/// <param name="StartFolder">The starting folder: absolute, without a trailing separator.</param>
/// <param name="Root">
/// The project to serve: the one that contains the starting folder, or else the only one below it, found by a search
/// that did not stop at its limits. <c>null</c> when there is none, or several.
/// </param>
/// <param name="ProjectsBelow">The project roots found below the starting folder, sorted.</param>
/// <param name="SearchedBelow">
/// Whether the subfolders were searched: not when a project contains the starting folder, nor for a home folder, a
/// folder above it or the root of a file system.
/// </param>
/// <param name="SearchCut">Whether the search below stopped at its limits, so that there may be more projects.</param>
public sealed record ProjectDiscovery(string StartFolder, string? Root, IReadOnlyList<string> ProjectsBelow, bool SearchedBelow, bool SearchCut);

/// <summary>How far <see cref="ProjectRootLocator.Discover"/> searches below its starting folder.</summary>
public sealed record ProjectSearchLimits
{
    /// <summary>Two levels of subfolders, at most 2,000 folders and 300 milliseconds.</summary>
    public static ProjectSearchLimits Default { get; } = new();

    /// <summary>Levels of subfolders searched; 1 is the starting folder's own subfolders.</summary>
    public int MaxDepth { get; init; } = 2;

    /// <summary>The most folders looked at, so that a folder with very many subfolders stays fast.</summary>
    public int MaxFolders { get; init; } = 2000;

    /// <summary>The longest the search may take, for slow or network disks.</summary>
    public TimeSpan TimeBudget { get; init; } = TimeSpan.FromMilliseconds(300);
}
