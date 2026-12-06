using Unilens.Projects;
using Unilens.Workspace;

namespace Unilens.Tests.Infrastructure;

/// <summary>
/// Git repository layouts written by hand, as git writes them, so no git binary is needed: a main checkout's <c>.git</c>
/// folder, a bare repository, and linked worktrees (a <c>.git</c> file with <c>gitdir:</c> and an administrative
/// folder with <c>gitdir</c> and <c>commondir</c>).
/// </summary>
public static class GitLayout
{
    /// <summary>Makes <paramref name="top"/> a main checkout; returns its git folder (<c>top/.git</c>).</summary>
    public static string InitMain(string top)
    {
        string git = Path.Combine(top, ".git");
        Directory.CreateDirectory(Path.Combine(git, "refs"));
        File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(git, "config"), "[core]\n\trepositoryformatversion = 0\n\tbare = false\n");
        return git;
    }

    /// <summary>Makes <paramref name="folder"/> a bare repository; returns it.</summary>
    public static string InitBare(string folder)
    {
        Directory.CreateDirectory(Path.Combine(folder, "refs"));
        File.WriteAllText(Path.Combine(folder, "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(folder, "config"), "[core]\n\trepositoryformatversion = 0\n\tbare = true\n");
        return folder;
    }

    /// <summary>
    /// Registers <paramref name="top"/> as a linked worktree of the repository whose git folder is
    /// <paramref name="commonDirectory"/>, under the administrative name <paramref name="adminName"/>. With
    /// <paramref name="relativePaths"/>, the paths are written relative, as <c>worktree.useRelativePaths</c> does.
    /// </summary>
    public static void AddWorktree(string commonDirectory, string adminName, string top, bool relativePaths = false)
    {
        string admin = Path.Combine(commonDirectory, "worktrees", adminName);
        Directory.CreateDirectory(admin);
        Directory.CreateDirectory(top);
        string gitFile = Path.Combine(top, ".git");
        File.WriteAllText(Path.Combine(admin, "HEAD"), "ref: refs/heads/" + adminName + "\n");
        File.WriteAllText(Path.Combine(admin, "commondir"), "../..\n");
        File.WriteAllText(Path.Combine(admin, "gitdir"), (relativePaths ? Path.GetRelativePath(admin, gitFile) : gitFile) + "\n");
        File.WriteAllText(gitFile, "gitdir: " + (relativePaths ? Path.GetRelativePath(top, admin) : admin) + "\n");
    }

    /// <summary>
    /// Copies what a checkout of a Unity project holds from <paramref name="source"/> to <paramref name="destination"/>:
    /// everything but the generated <c>.sln</c> and <c>.csproj</c> files, <c>Library/</c> and <c>.git</c>.
    /// </summary>
    public static void CopyCheckout(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string entry in Directory.EnumerateFileSystemEntries(source))
        {
            string name = Path.GetFileName(entry);
            if (name is "Library" or ".git" or ".claude" || name.EndsWith(".sln", StringComparison.Ordinal) || name.EndsWith(".csproj", StringComparison.Ordinal))
            {
                continue;
            }

            string target = Path.Combine(destination, name);
            if (Directory.Exists(entry))
            {
                CopyDirectory(entry, target);
            }
            else
            {
                File.Copy(entry, target);
            }
        }
    }

    /// <summary>Copies the <c>.sln</c> and <c>.csproj</c> files of <paramref name="source"/> to <paramref name="destination"/>.</summary>
    public static void CopyProjectFiles(string source, string destination)
    {
        foreach (string file in Directory.EnumerateFiles(source).Where(f => f.EndsWith(".sln", StringComparison.Ordinal) || f.EndsWith(".csproj", StringComparison.Ordinal)))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }
    }

    /// <summary>Deletes the <c>.sln</c> and <c>.csproj</c> files of a folder.</summary>
    public static void DeleteProjectFiles(string folder)
    {
        foreach (string file in Directory.EnumerateFiles(folder).Where(f => f.EndsWith(".sln", StringComparison.Ordinal) || f.EndsWith(".csproj", StringComparison.Ordinal)))
        {
            File.Delete(file);
        }
    }

    public static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        }

        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)));
        }
    }
}

/// <summary>
/// A fixture project as the main checkout of a repository (with the project files and <c>Library/</c> Unity made), and
/// a linked worktree of it with the same files but none of those, as <c>git worktree add</c> leaves it.
/// </summary>
public sealed class WorktreeFixture : IDisposable
{
    private readonly List<ProjectSession> _sessions = [];
    private readonly string? _worktreeParent;

    private WorktreeFixture(FixtureProject main, string worktreeRoot, string? worktreeParent)
    {
        Main = main;
        WorktreeRoot = worktreeRoot;
        _worktreeParent = worktreeParent;
    }

    /// <summary>The main checkout: a loaded fixture project with project files and <c>Library/</c>.</summary>
    public FixtureProject Main { get; }

    /// <summary>The worktree's root, which is also its Unity project root: absolute, links resolved.</summary>
    public string WorktreeRoot { get; }

    /// <summary>The main checkout's git folder.</summary>
    public string GitDirectory => Path.Combine(Main.RootPath, ".git");

    /// <summary>
    /// Creates the main checkout and a worktree named <paramref name="name"/>, in a temporary folder of its own or, with
    /// <paramref name="nested"/>, in <c>.claude/worktrees/</c> of the main checkout, where Claude Code puts them.
    /// </summary>
    public static WorktreeFixture Create(bool nested = false, string name = "feature")
    {
        FixtureProject main = FixtureProject.Create();
        string git = GitLayout.InitMain(main.RootPath);
        string? parent = nested ? null : PathUtilities.ResolveLinks(Directory.CreateTempSubdirectory("unilens-worktree-").FullName);
        string root = nested ? Path.Combine(main.RootPath, ".claude", "worktrees", name) : Path.Combine(parent!, name);
        GitLayout.CopyCheckout(main.RootPath, root);
        GitLayout.AddWorktree(git, name, root);
        return new WorktreeFixture(main, root, parent);
    }

    /// <summary>The absolute path of a file of the worktree.</summary>
    public string GetPath(string relativePath) => Path.GetFullPath(Path.Combine(WorktreeRoot, relativePath.Replace('\\', '/')));

    /// <summary>Writes a file of the worktree, moving its timestamp forward so a sync sees the change.</summary>
    public string WriteText(string relativePath, string text)
    {
        string path = GetPath(relativePath);
        DateTime previous = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        if (File.GetLastWriteTimeUtc(path) <= previous)
        {
            File.SetLastWriteTimeUtc(path, previous.AddSeconds(2));
        }

        return path;
    }

    /// <summary>A session over the worktree, not started; the fixture disposes it.</summary>
    public ProjectSession CreateSession(bool watchFiles = false)
    {
        ProjectSession session = new(new ProjectSessionOptions
        {
            RootPath = WorktreeRoot,
            Configuration = UnilensConfiguration.Default,
            BundledAnalyzersDirectory = FixtureProject.BundledAnalyzersDirectory,
            ExtraMetadataReferences = FixtureProject.FrameworkReferences,
            WatchFiles = watchFiles,
            WarmUp = false,
        });
        _sessions.Add(session);
        return session;
    }

    /// <summary>Creates a session over the worktree, loads it and asserts that the load succeeded.</summary>
    public async Task<ProjectSession> LoadAsync(bool watchFiles = false)
    {
        ProjectSession session = CreateSession(watchFiles);
        bool loaded = await session.WaitUntilLoadedAsync(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken);
        Assert.True(loaded, $"The worktree did not load: {session.State} {session.FailureMessage}");
        return session;
    }

    public void Dispose()
    {
        foreach (ProjectSession session in _sessions)
        {
            session.Dispose();
        }

        Main.Dispose();
        if (_worktreeParent is not null)
        {
            try
            {
                Directory.Delete(_worktreeParent, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A leftover temporary folder is harmless.
            }
        }
    }
}
