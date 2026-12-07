using System.Diagnostics;
using Unilens.Daemon;
using Unilens.Instances;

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
        Assert.Equal<string>(["daemon", "--project", _client.Identity.ProjectRoot], startInfo.ArgumentList.TakeLast(3));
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

    [Fact]
    public async Task RemovesAStaleInstanceFileWithoutTouchingTheProcessThatReusedItsPid()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using Process other = StartSleep();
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

    [Fact]
    public async Task SignalsAnUnreachableDaemonThatHoldsTheLock()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using Process daemon = StartSleep();
        try
        {
            // The daemon started before it wrote its instance file; its socket is gone, so only a signal reaches it.
            WriteInstance(daemon.Id, DateTimeOffset.UtcNow.AddSeconds(1));
            using (HoldLock())
            {
                await _client.StopAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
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

    [Fact]
    public async Task LeavesAProcessYoungerThanTheInstanceFileAlone()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using Process other = StartSleep();
        try
        {
            WriteInstance(other.Id, DateTimeOffset.UtcNow.AddHours(-1));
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

    private static Process StartSleep() => Process.Start(new ProcessStartInfo("sleep", "60") { UseShellExecute = false })!;

    private void WriteInstance(int processId, DateTimeOffset startTime) =>
        new InstanceInfo(processId, _client.Identity.ProjectRoot, "0.0.1", _paths.SocketPath(_client.Identity.Id), startTime)
            .Write(_paths.InstanceFile(_client.Identity.Id));

    private FileStream HoldLock() => new(_paths.LockFile(_client.Identity.Id), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
}
