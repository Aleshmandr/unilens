using System.Text.Json;
using Unilens.Instances;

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
        try
        {
            string project = Directory.CreateDirectory(Path.Combine(folder, "Project")).FullName;
            string link = Path.Combine(folder, "Link");
            Directory.CreateSymbolicLink(link, project);

            DaemonIdentity physical = DaemonIdentity.Create(project);

            Assert.Equal(physical, DaemonIdentity.Create(link));
            Assert.Equal(physical, DaemonIdentity.Create(Path.Combine(link, "Assets", "..")));
            Assert.Equal(PathUtilities.ResolveLinks(project), physical.ProjectRoot, ignoreCase: PathUtilities.IsCaseInsensitive);
        }
        finally
        {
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
    public void KeepsSocketPathsShortAndPrivate()
    {
        InstancePaths paths = InstancePaths.Default;
        string socket = paths.SocketPath(DaemonIdentity.ComputeId("/some/project"));

        // macOS limits Unix socket paths to 104 bytes.
        Assert.True(socket.Length < 104, socket);
        // Not a folder every user of the machine shares.
        Assert.NotEqual(Path.Combine(Path.GetTempPath(), "unilens"), paths.SocketDirectory);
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
}
