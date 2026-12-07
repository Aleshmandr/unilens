using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using Microsoft.Win32.SafeHandles;
using Unilens.Daemon;
using Unilens.Instances;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests.Daemon;

/// <summary>Starting a daemon, and stopping one that cannot be reached, by its lock and its instance file.</summary>
public sealed class DaemonClientTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ulc-").FullName;
    private readonly InstancePaths _paths;
    private readonly DaemonClient _client;

    public DaemonClientTests()
    {
        _paths = new InstancePaths(Path.Combine(_folder, "state"), Path.Combine(_folder, "sockets"));
        _client = new DaemonClient(new DaemonIdentity(Path.Combine(_folder, "project"), "0123456789abcdef"), _paths);
        Directory.CreateDirectory(_paths.InstancesDirectory);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void StartsTheDaemonInItsStateRootWithThatRootAsAnAbsoluteHome()
    {
        ProcessStartInfo? startInfo = _client.CreateDaemonStartInfo();

        Assert.NotNull(startInfo);
        Assert.Equal(_paths.StateRoot, startInfo.WorkingDirectory);
        Assert.Equal(_paths.StateRoot, startInfo.Environment[InstancePaths.HomeVariable]);
        // On Windows through the starter, which hands both on to the daemon.
        string command = OperatingSystem.IsWindows() ? DaemonClient.StarterCommand : DaemonClient.DaemonCommand;
        Assert.Equal<string>([command, "--project", _client.Identity.ProjectRoot], startInfo.ArgumentList.TakeLast(3));
    }

    [Theory]
    [InlineData("state", "")]
    [InlineData("", "")]
    [InlineData("", "/home//user")]
    public void HandsTheDaemonAHomeThatNamesTheClientsStateRoot(string home, string profile)
    {
        // A relative UNILENS_HOME, a home folder that is unknown or not normalized: the daemon, started in another
        // folder, must still find the client's state root and hash it into the same socket name.
        InstancePaths client = new(InstancePaths.ResolveStateRoot(home, profile), _paths.SocketDirectory);
        ProcessStartInfo startInfo = new DaemonClient(_client.Identity, client).CreateDaemonStartInfo()!;

        string daemonRoot = InstancePaths.ResolveStateRoot(startInfo.Environment[InstancePaths.HomeVariable], profile);

        Assert.True(Path.IsPathFullyQualified(startInfo.WorkingDirectory), startInfo.WorkingDirectory);
        Assert.Equal(client.StateRoot, daemonRoot);
        Assert.Equal(client.HomeKey, new InstancePaths(daemonRoot, _paths.SocketDirectory).HomeKey);
    }

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task RemovesAStaleInstanceFileWithoutTouchingTheProcessThatReusedItsPid()
    {
        using Process other = StartLongRunningProcess();
        try
        {
            WriteInstance(other.Id, DateTimeOffset.UtcNow.AddMinutes(1));
            Stopwatch stopwatch = Stopwatch.StartNew();

            Assert.True(await _client.StopAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken));

            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), stopwatch.Elapsed.ToString());
            Assert.Null(_client.ReadInstance());
            Assert.False(other.HasExited);
        }
        finally
        {
            other.Kill();
        }
    }

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task SignalsAnUnreachableDaemonThatHoldsTheLock()
    {
        // On Windows the client ends it once it has had time to stop by itself, after checking that its executable is a
        // daemon's; this one stands in.
        DaemonClient client = new(_client.Identity, _paths) { IsDaemonExecutable = _ => true, OrphanGrace = TimeSpan.FromMilliseconds(500) };
        using Process daemon = StartLongRunningProcess();
        try
        {
            // The daemon started before it wrote its instance file; its socket is gone, so only a signal reaches it.
            WriteInstance(daemon.Id, DateTimeOffset.UtcNow.AddSeconds(1));
            using (HoldLock())
            {
                await client.StopAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            }

            Assert.True(daemon.WaitForExit(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            if (!daemon.HasExited)
            {
                daemon.Kill();
            }
        }
    }

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task LeavesAProcessYoungerThanTheInstanceFileAlone()
    {
        DaemonClient client = new(_client.Identity, _paths) { IsDaemonExecutable = _ => true };
        using Process other = StartLongRunningProcess();
        try
        {
            WriteInstance(other.Id, DateTimeOffset.UtcNow.AddHours(-1));
            using (HoldLock())
            {
                await client.StopAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            }

            Assert.False(other.HasExited);
        }
        finally
        {
            other.Kill();
        }
    }

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task LeavesADaemonThatIsStoppingAlone()
    {
        // A stopping daemon has no socket file and holds the lock while it finishes its requests and writes, as an orphan
        // would; its instance file tells. ExecutablePath null: this client starts no daemon of its own.
        DaemonClient client = new(_client.Identity, _paths) { IsDaemonExecutable = _ => true, ExecutablePath = null };
        using Process daemon = StartLongRunningProcess();
        try
        {
            WriteInstance(daemon.Id, DateTimeOffset.UtcNow.AddSeconds(1), stopping: true);
            using (HoldLock())
            {
                Assert.Null(await client.ConnectOrStartAsync(TestContext.Current.CancellationToken));
                Assert.False(await client.StopAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));
            }

            Assert.False(daemon.WaitForExit(TimeSpan.FromSeconds(1)));
        }
        finally
        {
            if (!daemon.HasExited)
            {
                daemon.Kill();
            }
        }
    }

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task EndsADaemonThatHasBeenStoppingForLongerThanAStopTakes()
    {
        DaemonClient client = new(_client.Identity, _paths) { IsDaemonExecutable = _ => true, OrphanGrace = TimeSpan.Zero, ExecutablePath = null };
        using Process daemon = StartLongRunningProcess();
        try
        {
            WriteInstance(daemon.Id, DateTimeOffset.UtcNow.AddSeconds(1), stopping: true, stoppingSince: DateTimeOffset.UtcNow - InstanceInfo.StoppingBound);
            using (HoldLock())
            {
                await client.StopAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            }

            Assert.True(daemon.WaitForExit(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            if (!daemon.HasExited)
            {
                daemon.Kill();
            }
        }
    }

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task LeavesAnUnreachableDaemonThatStopsWithinTheGraceAloneOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        DaemonClient client = new(_client.Identity, _paths) { IsDaemonExecutable = _ => true, OrphanGrace = TimeSpan.FromSeconds(5), ExecutablePath = null };
        using Process daemon = StartLongRunningProcess();
        try
        {
            DateTimeOffset started = DateTimeOffset.UtcNow.AddSeconds(1);
            WriteInstance(daemon.Id, started);
            using (HoldLock())
            {
                Task<bool> stop = client.StopAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
                // The daemon notices that its socket is gone and marks itself stopping, as it does every 5 s.
                await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
                WriteInstance(daemon.Id, started, stopping: true, stoppingSince: DateTimeOffset.UtcNow);
                await stop;
            }

            Assert.False(daemon.HasExited);
        }
        finally
        {
            if (!daemon.HasExited)
            {
                daemon.Kill();
            }
        }
    }

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task EndsAProcessOnWindowsOnlyWhenItStartedBeforeItsInstanceFileAndIsADaemon()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using Process other = StartLongRunningProcess();
        try
        {
            DateTimeOffset started = new(other.StartTime);
            CancellationToken cancellationToken = TestContext.Current.CancellationToken;

            // Started after the instance file was written: a program that reused the daemon's pid.
            Assert.False(await WindowsProcesses.TerminateIfDaemonAsync(other.Id, started.AddSeconds(-1), _ => true, TimeSpan.FromSeconds(5), cancellationToken));
            Assert.False(other.HasExited);
            Assert.False(await WindowsProcesses.TerminateIfDaemonAsync(other.Id, started.AddSeconds(1), _ => false, TimeSpan.FromSeconds(5), cancellationToken));
            Assert.False(other.HasExited);

            Assert.True(await WindowsProcesses.TerminateIfDaemonAsync(
                other.Id,
                started.AddSeconds(1),
                path => Path.GetFileName(path).Equals("ping.exe", StringComparison.OrdinalIgnoreCase),
                TimeSpan.FromSeconds(5),
                cancellationToken));
            Assert.True(other.HasExited);
        }
        finally
        {
            if (!other.HasExited)
            {
                other.Kill();
            }
        }
    }

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task FindsTheChildOfAProcessOnWindowsAndTellsWhenItHasNone()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using Process parent = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c ping -n 120 127.0.0.1 >nul")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        try
        {
            SafeProcessHandle? child = null;
            for (int attempt = 0; child is null && attempt < 100; attempt++)
            {
                await Task.Delay(50, TestContext.Current.CancellationToken);
                child = WindowsProcesses.OpenChild(parent.SafeHandle, parent.Id, "ping.exe", out _);
            }

            Assert.NotNull(child);
            child.Dispose();

            // What the starter's client sees when the daemon ended before it looked: no child of that name.
            Assert.Null(WindowsProcesses.OpenChild(parent.SafeHandle, parent.Id, "unilens.exe", out bool exited));
            Assert.True(exited);
        }
        finally
        {
            parent.Kill(entireProcessTree: true);
        }
    }

    [Fact(Timeout = TestTimeouts.Watcher)]
    public async Task LetsAStoppingDaemonFinishWhileOtherClientsFindItWithoutASocketOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using TempFolder folder = TempFolder.Create();
        InstancePaths paths = CreateDaemonPaths(folder);
        DaemonClient client = new(DaemonIdentity.Create(folder.UnityProject("Game")), paths)
        {
            ExecutablePath = Path.Combine(AppContext.BaseDirectory, "unilens.exe"),
        };

        // A proxy reconnecting, a hook, a second stop: clients that start no daemon of their own here.
        DaemonClient other = new(client.Identity, paths) { ExecutablePath = null };
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        try
        {
            await using (NetworkStream? stream = await client.ConnectOrStartAsync(cancellationToken))
            {
                Assert.NotNull(stream);
            }

            InstanceInfo instance = await WaitForInstanceAsync(client);
            using Process daemon = Process.GetProcessById(instance.ProcessId);
            // Waited for from now on, so that its exit code can be read once it has exited: 1 when a client ended it.
            Task exited = daemon.WaitForExitAsync(cancellationToken);

            // The daemon closes its socket, which removes the file, and then finishes while it holds the lock: before it
            // marked its instance file as stopping, the clients below took it for an orphan and ended it (exit code 1).
            Assert.NotNull(await client.SendControlAsync(ControlProtocol.Stop, TimeSpan.FromSeconds(5), cancellationToken));
            Stopwatch stopwatch = Stopwatch.StartNew();
            await Task.WhenAll(Enumerable.Range(0, 4).Select(index => Task.Run(
                async () =>
                {
                    while (!exited.IsCompleted && stopwatch.Elapsed < TimeSpan.FromSeconds(60))
                    {
                        if (index == 0)
                        {
                            await other.StopAsync(TimeSpan.Zero, cancellationToken);
                        }
                        else if (await other.ConnectOrStartAsync(cancellationToken) is { } stream)
                        {
                            // Until the daemon has closed its socket a connection may still land in its backlog.
                            await stream.DisposeAsync();
                        }
                    }
                },
                cancellationToken)));

            await exited.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            Assert.Equal(0, daemon.ExitCode);
            Assert.Contains("Daemon stopped", File.ReadAllText(paths.LogFile(client.Identity.Id)), StringComparison.Ordinal);
        }
        finally
        {
            Assert.True(await client.StopAsync(TimeSpan.FromSeconds(30), CancellationToken.None));
        }
    }

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task LeavesAnUnreachableProcessThatIsNoUnilensExecutableAloneOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Old enough to be the daemon of the instance file, but ping.exe: a program that took over a daemon's pid.
        using Process other = StartLongRunningProcess();
        try
        {
            WriteInstance(other.Id, DateTimeOffset.UtcNow.AddSeconds(1));
            using (HoldLock())
            {
                await _client.StopAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            }

            Assert.False(other.HasExited);
        }
        finally
        {
            other.Kill();
        }
    }

    [Fact(Timeout = TestTimeouts.Watcher)]
    public async Task StartsTheDaemonOnWindowsThroughAStarterSoThatItHoldsNoHandleOfItsClientAndHasNoParent()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using TempFolder folder = TempFolder.Create();
        InstancePaths paths = CreateDaemonPaths(folder);
        DaemonClient client = new(DaemonIdentity.Create(folder.UnityProject("Game")), paths)
        {
            // The build of unilens beside the tests; this process is the test host.
            ExecutablePath = Path.Combine(AppContext.BaseDirectory, "unilens.exe"),
        };

        // Stands in for the output pipe of a caller that reads until every holder of its write end has closed it.
        using AnonymousPipeServerStream pipe = new(PipeDirection.In, HandleInheritability.Inheritable);
        try
        {
            await using (NetworkStream? stream = await client.ConnectOrStartAsync(TestContext.Current.CancellationToken))
            {
                Assert.NotNull(stream);
            }

            InstanceInfo instance = await WaitForInstanceAsync(client);
            Assert.Equal(paths.SocketPath(client.Identity.Id), instance.SocketPath);

            pipe.DisposeLocalCopyOfClientHandle();
            Task<int> read = pipe.ReadAsync(new byte[1], TestContext.Current.CancellationToken).AsTask();
            Assert.Equal(0, await read.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

            // Its parent was the starter, which has exited: a tree kill of this process would not reach the daemon.
            int? parent = WindowsProcesses.GetParentProcessId(instance.ProcessId);
            Assert.NotNull(parent);
            Assert.NotEqual(Environment.ProcessId, parent);
            using Process daemon = Process.GetProcessById(instance.ProcessId);
            Assert.False(IsRunningSince(parent.Value, daemon.StartTime));
        }
        finally
        {
            Assert.True(await client.StopAsync(TimeSpan.FromSeconds(30), CancellationToken.None));
        }
    }

    /// <summary>
    /// A process that runs for a minute or two and is no Unilens executable: <c>sleep</c>, or on Windows, which has none,
    /// <c>ping</c>, without a window and with its output read and dropped.
    /// </summary>
    private static Process StartLongRunningProcess()
    {
        if (!OperatingSystem.IsWindows())
        {
            return Process.Start(new ProcessStartInfo("sleep", "60") { UseShellExecute = false })!;
        }

        Process process = Process.Start(new ProcessStartInfo("ping.exe", "-n 120 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!;
        process.BeginOutputReadLine();
        return process;
    }

    /// <summary>Whether a process <paramref name="processId"/> runs that started no later than <paramref name="time"/>.</summary>
    private static bool IsRunningSince(int processId, DateTime time)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            return !process.HasExited && process.StartTime <= time;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// The paths of a daemon that a test starts, with the sockets where the daemon puts them by default. In a short folder:
    /// the temporary folder's own length counts against the limit of socket paths.
    /// </summary>
    private static InstancePaths CreateDaemonPaths(TempFolder folder)
    {
        string state = folder.Folder("s");
        InstancePaths paths = new(state, InstancePaths.DefaultSocketDirectory(state));
        Assert.True(paths.CheckSocketPathLength(out string? problem), problem);
        return paths;
    }

    /// <summary>The instance file of a daemon this test started: it writes the file right after it starts listening.</summary>
    private static async Task<InstanceInfo> WaitForInstanceAsync(DaemonClient client)
    {
        InstanceInfo? instance = client.ReadInstance();
        for (int attempt = 0; instance is null && attempt < 100; attempt++)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
            instance = client.ReadInstance();
        }

        Assert.NotNull(instance);
        return instance;
    }

    // This build's version: a client asks an older daemon to stop before anything else.
    private void WriteInstance(int processId, DateTimeOffset startTime, bool stopping = false, DateTimeOffset? stoppingSince = null) =>
        new InstanceInfo(processId, _client.Identity.ProjectRoot, BuildInfo.Version, _paths.SocketPath(_client.Identity.Id), startTime, stopping, stoppingSince)
            .Write(_paths.InstanceFile(_client.Identity.Id));

    private FileStream HoldLock() => new(_paths.LockFile(_client.Identity.Id), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
}
