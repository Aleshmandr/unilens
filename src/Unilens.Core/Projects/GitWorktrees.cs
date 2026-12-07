namespace Unilens.Projects;

/// <summary>A git working tree that contains a path: the main checkout, a linked worktree or a submodule.</summary>
/// <param name="Top">The top folder of the working tree: the folder with the <c>.git</c> entry.</param>
/// <param name="CommonDirectory">
/// The repository's common git directory, links resolved: the same for the main checkout and every linked worktree of
/// one repository.
/// </param>
/// <param name="IsLinkedWorktree">
/// True for a worktree made with <c>git worktree add</c>: its <c>.git</c> is a file that names an administrative folder
/// with a <c>commondir</c> file. A submodule or a <c>--separate-git-dir</c> checkout has a <c>.git</c> file too, but is
/// not a linked worktree.
/// </param>
public sealed record GitCheckout(string Top, string CommonDirectory, bool IsLinkedWorktree);

/// <summary>A working tree of a repository, as <see cref="GitWorktrees.FindOtherWorkingTrees"/> lists it.</summary>
/// <param name="Top">The top folder of the working tree.</param>
/// <param name="IsMain">Whether it is the main checkout, whose <c>.git</c> is the repository's directory.</param>
public sealed record GitWorkingTree(string Top, bool IsMain);

/// <summary>
/// Reads the layout of git working trees from the files git writes (<c>.git</c> files, <c>gitdir</c>, <c>commondir</c>),
/// without running git. Every method answers <c>null</c> or nothing for a folder it cannot read.
/// </summary>
public static class GitWorktrees
{
    private const string GitEntry = ".git";

    /// <summary>The working tree that contains <paramref name="path"/> (a file or folder), or <c>null</c> outside one.</summary>
    public static GitCheckout? FindCheckout(string path)
    {
        string? folder = Directory.Exists(path) ? PathUtilities.Normalize(path) : Path.GetDirectoryName(PathUtilities.Normalize(path));
        while (folder is not null)
        {
            string entry = Path.Combine(folder, GitEntry);
            if (Directory.Exists(entry))
            {
                return new GitCheckout(folder, PathUtilities.ResolveLinks(entry), IsLinkedWorktree: false);
            }

            if (File.Exists(entry))
            {
                return ReadGitFile(folder, entry);
            }

            folder = Path.GetDirectoryName(folder);
        }

        return null;
    }

    /// <summary>
    /// The linked worktree (<c>git worktree add</c>) whose top is <paramref name="folder"/>, or <c>null</c> when the
    /// folder is not the top of one.
    /// </summary>
    public static GitCheckout? FindLinkedWorktreeAt(string folder)
    {
        string entry = Path.Combine(folder, GitEntry);
        return File.Exists(entry) && ReadGitFile(folder, entry) is { IsLinkedWorktree: true } worktree ? worktree : null;
    }

    /// <summary>
    /// The top folders of the other working trees of <paramref name="checkout"/>'s repository that exist: the main
    /// checkout first (none for a bare repository), then the linked worktrees in the order of their administrative
    /// folders. The worktrees are read from <c>&lt;common dir&gt;/worktrees/*/gitdir</c>, never guessed from folder names.
    /// </summary>
    public static IReadOnlyList<GitWorkingTree> FindOtherWorkingTrees(GitCheckout checkout)
    {
        List<GitWorkingTree> result = [];
        string self = PathUtilities.ResolveLinks(checkout.Top);
        if (FindMainWorkingTree(checkout.CommonDirectory) is { } main && !PathComparer.Instance.Equals(PathUtilities.ResolveLinks(main), self))
        {
            result.Add(new GitWorkingTree(main, IsMain: true));
        }

        string worktrees = Path.Combine(checkout.CommonDirectory, "worktrees");
        try
        {
            if (!Directory.Exists(worktrees))
            {
                return result;
            }

            foreach (string admin in Directory.EnumerateDirectories(worktrees).Order(StringComparer.Ordinal))
            {
                if (ReadPathFile(Path.Combine(admin, "gitdir"), admin) is not { } gitFile || !File.Exists(gitFile))
                {
                    // A worktree whose folder was removed without git worktree remove ("prunable").
                    continue;
                }

                string top = Path.GetDirectoryName(gitFile)!;
                string resolved = PathUtilities.ResolveLinks(top);
                if (!PathComparer.Instance.Equals(resolved, self)
                    && !result.Any(tree => PathComparer.Instance.Equals(PathUtilities.ResolveLinks(tree.Top), resolved)))
                {
                    result.Add(new GitWorkingTree(top, IsMain: false));
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // An administrative folder that cannot be read names no working tree we could use.
        }

        return result;
    }

    /// <summary>
    /// Whether <paramref name="path"/> lies in a linked worktree of the repository that contains
    /// <paramref name="otherPath"/>, and not in the same working tree.
    /// </summary>
    public static bool IsInOtherWorktreeOfSameRepository(string path, string otherPath)
    {
        if (FindCheckout(path) is not { IsLinkedWorktree: true } checkout || FindCheckout(otherPath) is not { } other)
        {
            return false;
        }

        return PathComparer.Instance.Equals(checkout.CommonDirectory, other.CommonDirectory)
            && !PathComparer.Instance.Equals(PathUtilities.ResolveLinks(checkout.Top), PathUtilities.ResolveLinks(other.Top));
    }

    /// <summary>
    /// The main working tree of a repository: the parent of a common directory named <c>.git</c> whose <c>.git</c>
    /// entry is that directory. <c>null</c> for a bare repository, or one whose git directory lives elsewhere.
    /// </summary>
    private static string? FindMainWorkingTree(string commonDirectory)
    {
        if (!string.Equals(Path.GetFileName(commonDirectory), GitEntry, StringComparison.Ordinal) || IsBare(commonDirectory))
        {
            return null;
        }

        string main = Path.GetDirectoryName(commonDirectory)!;
        string entry = Path.Combine(main, GitEntry);
        return Directory.Exists(entry) && PathComparer.Instance.Equals(PathUtilities.ResolveLinks(entry), commonDirectory) ? main : null;
    }

    /// <summary>Whether the repository's <c>config</c> sets <c>bare = true</c> in its <c>[core]</c> section.</summary>
    private static bool IsBare(string commonDirectory)
    {
        try
        {
            string config = Path.Combine(commonDirectory, "config");
            if (!File.Exists(config))
            {
                return false;
            }

            bool inCore = false;
            foreach (string line in SharedFiles.ReadLines(config))
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith('['))
                {
                    inCore = trimmed.StartsWith("[core]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                int equals = trimmed.IndexOf('=');
                if (inCore && equals > 0
                    && string.Equals(trimmed[..equals].Trim(), "bare", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(trimmed[(equals + 1)..].Trim(), "true", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return false;
    }

    /// <summary>
    /// Reads a <c>.git</c> file (<c>gitdir: &lt;path&gt;</c>, absolute or relative to its folder). With a <c>commondir</c>
    /// file in the folder it names, the checkout is a linked worktree of that common directory; otherwise (a submodule,
    /// <c>--separate-git-dir</c>) the named folder is the repository itself. On Windows, a path that git in WSL or MSYS
    /// wrote (<c>/mnt/c/…</c>, <c>/c/…</c>) names the drive's folder.
    /// </summary>
    private static GitCheckout? ReadGitFile(string top, string gitFile)
    {
        string? admin = null;
        try
        {
            foreach (string line in SharedFiles.ReadLines(gitFile))
            {
                if (line.StartsWith("gitdir:", StringComparison.Ordinal))
                {
                    string value = line["gitdir:".Length..].Trim();
                    admin = value.Length == 0 ? null : PathUtilities.ToFullPath(value, top);
                    break;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (admin is null || !Directory.Exists(admin))
        {
            return null;
        }

        if (ReadPathFile(Path.Combine(admin, "commondir"), admin) is { } common && Directory.Exists(common))
        {
            return new GitCheckout(top, PathUtilities.ResolveLinks(common), IsLinkedWorktree: true);
        }

        return new GitCheckout(top, PathUtilities.ResolveLinks(admin), IsLinkedWorktree: false);
    }

    /// <summary>The path a one-line file of git holds, resolved against <paramref name="baseFolder"/> when relative.</summary>
    private static string? ReadPathFile(string file, string baseFolder)
    {
        try
        {
            if (!File.Exists(file))
            {
                return null;
            }

            string value = SharedFiles.ReadAllText(file).Trim();
            return value.Length == 0 ? null : PathUtilities.ToFullPath(value, baseFolder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
