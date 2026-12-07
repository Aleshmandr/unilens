using System.Diagnostics;
using System.Text.Json;
using Unilens.Instances;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests.Instances;

public sealed class DaemonInstanceTests
{
    [Fact]
    public void DerivesAShortStableIdFromTheRoot()
    {
        string id = DaemonIdentity.ComputeId("/Users/dev/Projects/Game");

        Assert.Equal(16, id.Length);
        Assert.Matches("^[0-9a-f]{16}$", id);
        Assert.Equal(id, DaemonIdentity.ComputeId("/Users/dev/Projects/Game"));
        Assert.NotEqual(id, DaemonIdentity.ComputeId("/Users/dev/Projects/Game2"));
        // SHA-256 of the UTF-8 bytes; pinned so that a change to the scheme is deliberate.
        Assert.Equal("6a50dc8584134c7d", DaemonIdentity.ComputeId("/a"));
    }

    [Fact]
    public void NormalizesTheRootBeforeHashing()
    {
        string root = Directory.CreateTempSubdirectory("unilens-identity-").FullName;
        try
        {
            DaemonIdentity plain = DaemonIdentity.Create(root);
            DaemonIdentity trailing = DaemonIdentity.Create(root + Path.DirectorySeparatorChar);
            DaemonIdentity dotted = DaemonIdentity.Create(Path.Combine(root, "sub", ".."));

            Assert.Equal(plain, trailing);
            Assert.Equal(plain, dotted);
            Assert.Equal(DaemonIdentity.ComputeId(plain.ProjectRoot), plain.Id);
            if (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows())
            {
                Assert.Equal(plain, DaemonIdentity.Create(root.ToUpperInvariant()));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ResolvesSymbolicLinksBeforeHashing()
    {
        string folder = Directory.CreateTempSubdirectory("unilens-identity-").FullName;
        string link = Path.Combine(folder, "Link");
        try
        {
            string project = Directory.CreateDirectory(Path.Combine(folder, "Project")).FullName;
            FileLinks.CreateDirectoryLink(link, project);

            DaemonIdentity physical = DaemonIdentity.Create(project);

            Assert.Equal(physical, DaemonIdentity.Create(link));
            Assert.Equal(physical, DaemonIdentity.Create(Path.Combine(link, "Assets", "..")));
            Assert.Equal(PathUtilities.ResolveLinks(project), physical.ProjectRoot, ignoreCase: PathUtilities.IsCaseInsensitive);
        }
        finally
        {
            DeleteLinkFirst(link);
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void LaysOutInstanceFiles()
    {
        InstancePaths paths = new("/state", "/sockets");

        Assert.Equal(Path.Combine("/state", "instances", "abc.json"), paths.InstanceFile("abc"));
        Assert.Equal(Path.Combine("/state", "instances", "abc.lock"), paths.LockFile("abc"));
        Assert.Equal(Path.Combine("/state", "logs", "abc.log"), paths.LogFile("abc"));
        Assert.Equal(Path.Combine("/sockets", $"abc-{DaemonIdentity.ComputeId("/state")[..8]}.sock"), paths.SocketPath("abc"));
    }

    [Fact]
    public void GivesEveryStateRootItsOwnSocket()
    {
        // A development build with its own UNILENS_HOME must neither reach nor replace the installed daemon's socket.
        InstancePaths installed = new("/home/dev/.unilens", "/sockets");
        InstancePaths development = new("/home/dev/unilens-dev", "/sockets");

        Assert.NotEqual(installed.SocketPath("abc"), development.SocketPath("abc"));
        Assert.Equal(installed.SocketPath("abc"), new InstancePaths("/home/dev/.unilens", "/sockets").SocketPath("abc"));
    }

    [Fact]
    public void GivesEverySpellingOfAStateRootOneSocketOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string folder = Directory.CreateTempSubdirectory("unilens-Home-").FullName;
        try
        {
            string other = char.ToLowerInvariant(folder[0]) + folder[1..].ToUpperInvariant() + Path.DirectorySeparatorChar;

            // TMP may itself be an 8.3 spelling; the state root is always the long one in the case on disk.
            Assert.Equal(PathUtilities.GetRealCase(folder), InstancePaths.ResolveStateRoot(other, "unused"));
            Assert.Equal(
                new InstancePaths(InstancePaths.ResolveStateRoot(folder, "unused"), "sockets").HomeKey,
                new InstancePaths(InstancePaths.ResolveStateRoot(other, "unused"), "sockets").HomeKey);
        }
        finally
        {
            Directory.Delete(folder);
        }
    }

    [Fact]
    public void KeepsSocketPathsShortAndPrivate()
    {
        InstancePaths paths = InstancePaths.Default;
        string socket = paths.SocketPath(DaemonIdentity.ComputeId("/some/project"));

        // macOS limits Unix socket paths to 104 bytes.
        Assert.True(socket.Length < 104, socket);
        Assert.True(paths.CheckSocketPathLength(out string? problem), problem);
        // Not a folder every user of the machine shares.
        Assert.NotEqual(Path.Combine(Path.GetTempPath(), "unilens"), paths.SocketDirectory);
        if (OperatingSystem.IsWindows())
        {
            // Not under AppData, where the temporary folder is: sockets there fail inside the Claude desktop app.
            Assert.Equal(Path.Combine(paths.StateRoot, "sockets"), paths.SocketDirectory);
        }
    }

    [Fact]
    public void PutsTheSocketsOfAStateRootInItsOwnFolderOnWindows()
    {
        string stateRoot = Path.Combine(Path.GetTempPath(), "unilens-state");

        string sockets = InstancePaths.DefaultSocketDirectory(stateRoot);

        if (OperatingSystem.IsWindows())
        {
            // Whatever TMP and TEMP say.
            Assert.Equal(Path.Combine(stateRoot, "sockets"), sockets);
        }
        else
        {
            // macOS limits socket paths to 104 bytes, so they stay in a short folder of their own.
            Assert.False(PathUtilities.IsUnder(sockets, stateRoot), sockets);
        }
    }

    [Fact]
    public void TellsWhenSocketPathsWouldBeLongerThanTheSystemAllows()
    {
        string root = OperatingSystem.IsWindows() ? @"C:\" : "/";
        InstancePaths fits = new(Path.Combine(root, "state"), Path.Combine(root, "s"));
        // 60 characters, 120 bytes of UTF-8: the limit counts bytes.
        InstancePaths cyrillic = new(Path.Combine(root, "state"), Path.Combine(root, new string('ж', 60)));
        InstancePaths ascii = new(Path.Combine(root, "state"), Path.Combine(root, new string('s', 120)));

        Assert.True(fits.CheckSocketPathLength(out string? problem), problem);
        Assert.False(cyrillic.CheckSocketPathLength(out problem));
        Assert.Contains("bytes of UTF-8", problem, StringComparison.Ordinal);
        Assert.False(ascii.CheckSocketPathLength(out problem));
        Assert.Contains(OperatingSystem.IsWindows() ? InstancePaths.HomeVariable : "TMPDIR", problem, StringComparison.Ordinal);
        Assert.Equal(problem, ascii.FindProblem());
    }

    [Fact]
    public void WarnsAboutAStateRootUnderAppDataOnWindows()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Null(InstancePaths.DescribeAppDataStateRoot(Path.Combine(profile, "AppData", "Local", "unilens")));
            return;
        }

        string? warning = InstancePaths.DescribeAppDataStateRoot(Path.Combine(localAppData, "unilens"));

        Assert.NotNull(warning);
        Assert.Contains(InstancePaths.HomeVariable, warning, StringComparison.Ordinal);
        Assert.NotNull(InstancePaths.DescribeAppDataStateRoot(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "unilens")));
        // The desktop app's TEMP spells the profile folder in the 8.3 form.
        Assert.NotNull(InstancePaths.DescribeAppDataStateRoot(@"C:\Users\ALEXAN~1\AppData\Local\Temp\unilens"));
        Assert.Null(InstancePaths.DescribeAppDataStateRoot(Path.Combine(profile, ".unilens")));
        Assert.Null(InstancePaths.DescribeAppDataStateRoot(Path.Combine(profile, "AppDataLocal")));
        Assert.Null(new InstancePaths(Path.Combine(profile, ".unilens"), Path.Combine(profile, ".unilens", "sockets")).StateRootWarning);
    }

    [Fact]
    public void ChecksTheOwnerOfTheSocketFolderAndRefusesAJunctionOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string folder = Directory.CreateTempSubdirectory("unilens-sockets-").FullName;
        try
        {
            InstancePaths paths = new(Path.Combine(folder, "state"), Path.Combine(folder, "sockets"));
            Assert.False(paths.CheckSocketDirectory(out string? problem));
            Assert.Contains("does not exist", problem, StringComparison.Ordinal);
            // FindProblem is not asked here: its answer depends on where TMP is (the length of the socket paths, AppData).
            Assert.True(paths.TryCreateSocketDirectory(out problem), problem);
            Assert.True(paths.CheckSocketDirectory(out problem), problem);

            // A junction needs no privilege, and may point to a folder that another user controls.
            string elsewhere = Directory.CreateDirectory(Path.Combine(folder, "elsewhere")).FullName;
            InstancePaths linked = new(paths.StateRoot, Path.Combine(folder, "linked"));
            using (Process mklink = Process.Start(new ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/J", linked.SocketDirectory, elsewhere])
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            })!)
            {
                mklink.StandardOutput.ReadToEnd();
                mklink.WaitForExit();
                Assert.Equal(0, mklink.ExitCode);
            }

            Assert.False(linked.TryCreateSocketDirectory(out problem));
            Assert.Contains("junction", problem, StringComparison.Ordinal);

            // A folder of another account: the system's own.
            InstancePaths system = new(paths.StateRoot, Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            Assert.False(system.CheckSocketDirectory(out problem));
            Assert.Contains("belongs to", problem, StringComparison.Ordinal);
            Assert.Equal(problem, system.FindProblem());
        }
        finally
        {
            DeleteLinkFirst(Path.Combine(folder, "linked"));
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void MakesTheSocketFolderPrivateAndRefusesALink()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string folder = Directory.CreateTempSubdirectory("unilens-sockets-").FullName;
        try
        {
            InstancePaths paths = new(Path.Combine(folder, "state"), Path.Combine(folder, "sockets"));
            Assert.True(paths.TryCreateSocketDirectory(out string? problem), problem);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(paths.SocketDirectory));

            // A folder others can enter is closed when it is this user's.
            File.SetUnixFileMode(paths.SocketDirectory, (UnixFileMode)0b111_101_101);
            Assert.True(paths.CheckSocketDirectory(out problem), problem);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(paths.SocketDirectory));

            // A link may point anywhere, for example to a folder another user controls.
            string elsewhere = Directory.CreateDirectory(Path.Combine(folder, "elsewhere")).FullName;
            InstancePaths linked = new(paths.StateRoot, Path.Combine(folder, "linked"));
            Directory.CreateSymbolicLink(linked.SocketDirectory, elsewhere);
            Assert.False(linked.TryCreateSocketDirectory(out problem));
            Assert.Contains("symbolic link", problem, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void TellsARunningDaemonByItsLock()
    {
        string folder = Directory.CreateTempSubdirectory("unilens-lock-").FullName;
        try
        {
            InstancePaths paths = new(folder, Path.Combine(folder, "sockets"));
            Assert.False(paths.IsLockHeld("abc"));

            Directory.CreateDirectory(paths.InstancesDirectory);
            using (new FileStream(paths.LockFile("abc"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.True(paths.IsLockHeld("abc"));
            }

            // A lock file left behind by a daemon that was killed is free.
            Assert.False(paths.IsLockHeld("abc"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void WritesAndReadsInstanceFiles()
    {
        string folder = Directory.CreateTempSubdirectory("unilens-instance-").FullName;
        try
        {
            string path = Path.Combine(folder, "id.json");
            InstanceInfo info = new(1234, "/projects/Game", "0.1.0", "/tmp/unilens/id.sock", new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));

            info.Write(path);

            Assert.Equal(info, InstanceInfo.Read(path));
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(1234, document.RootElement.GetProperty("pid").GetInt32());
            Assert.Equal("/tmp/unilens/id.sock", document.RootElement.GetProperty("socket").GetString());
            Assert.Null(InstanceInfo.Read(Path.Combine(folder, "missing.json")));
            File.WriteAllText(path, "{ broken");
            Assert.Null(InstanceInfo.Read(path));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void MarksAStoppingDaemonInItsInstanceFileOnly()
    {
        string folder = Directory.CreateTempSubdirectory("unilens-instance-").FullName;
        try
        {
            string path = Path.Combine(folder, "id.json");
            InstanceInfo running = new(1234, "/projects/Game", "0.1.0", "/tmp/unilens/id.sock", new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));

            // A running daemon's file is as before, so clients of earlier versions read it as they did.
            running.Write(path);
            Assert.False(InstanceInfo.Read(path)!.Stopping);
            Assert.DoesNotContain("stopping", File.ReadAllText(path), StringComparison.Ordinal);

            (running with { Stopping = true }).Write(path);
            Assert.Equal(running with { Stopping = true }, InstanceInfo.Read(path));
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            Assert.True(document.RootElement.GetProperty("stopping").GetBoolean());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void ReadsAnInstanceFileThatAnotherProgramHoldsAndReplacesItOnceThatProgramLetsGo()
    {
        string folder = Directory.CreateTempSubdirectory("unilens-instance-").FullName;
        try
        {
            string path = Path.Combine(folder, "id.json");
            InstanceInfo first = new(1, "/projects/Game", "0.1.0", "/sockets/id.sock", new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
            InstanceInfo second = first with { ProcessId = 2 };
            first.Write(path);

            // Open for writing elsewhere, as a virus scanner may hold it: Windows refuses a reader that does not share that.
            FileStream holder = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            Assert.Equal(first, InstanceInfo.Read(path));

            // Windows refuses to rename over a file that is open, so the daemon tries again until the holder lets go. On a
            // thread of its own: in a busy test run the thread pool may not get to it within the second the writer tries for.
            Thread release = new(() =>
            {
                Thread.Sleep(200);
                holder.Dispose();
            });
            release.Start();
            second.Write(path);
            release.Join();

            Assert.Equal(second, InstanceInfo.Read(path));
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // On Windows a recursive delete of a folder fails on a junction inside it (dotnet/runtime#86249): the link goes first,
    // and only the link, not what it points to.
    private static void DeleteLinkFirst(string link)
    {
        if (OperatingSystem.IsWindows() && Directory.Exists(link))
        {
            Directory.Delete(link);
        }
    }
}
