using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Unilens.Daemon;
using Unilens.Instances;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests.Daemon;

/// <summary>The daemon's lock, taken once and with a reason when it cannot be opened at all, and how it stops listening.</summary>
public sealed class DaemonServerTests
{
    [Fact]
    public void SaysItIsStoppingInItsInstanceFileWhenClosingItsSocketRemovesTheSocketFile()
    {
        using TempFolder folder = TempFolder.Create();
        string socketPath = Path.Combine(folder.RootPath, "d.sock");
        string instanceFile = Path.Combine(folder.RootPath, "instances", "id.json");
        InstanceInfo instance = new(Environment.ProcessId, folder.RootPath, BuildInfo.Version, socketPath, DateTimeOffset.UtcNow);
        instance.Write(instanceFile);
        using Socket listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(socketPath));
        listener.Listen(1);
        Assert.True(File.Exists(socketPath));

        DaemonServer.StopListening(listener, instance, instanceFile, NullLogger.Instance);

        // The daemon still holds its lock and may finish a write for a minute: clients see why it has no socket.
        Assert.False(File.Exists(socketPath));
        InstanceInfo? marked = InstanceInfo.Read(instanceFile);
        Assert.NotNull(marked);
        Assert.Equal(instance with { Stopping = true }, marked with { StoppingSince = null });
        Assert.InRange(DateTimeOffset.UtcNow - marked.StoppingSince!.Value, TimeSpan.Zero, TimeSpan.FromMinutes(1));
        Assert.True(marked.IsStopping);
        // A daemon that has been stopping for longer than any stop takes hangs, and counts as one that lost its socket.
        Assert.False((marked with { StoppingSince = DateTimeOffset.UtcNow - InstanceInfo.StoppingBound }).IsStopping);
    }

    [Fact]
    public void TakesTheLockOnceAndSaysWhyWhenTheLockFileCannotBeOpened()
    {
        using TempFolder folder = TempFolder.Create();
        string lockFile = Path.Combine(folder.RootPath, "id.lock");

        using (FileStream? held = DaemonServer.TryAcquireLock(lockFile, out string? problem))
        {
            Assert.NotNull(held);
            Assert.Null(problem);

            // Another daemon holds it: no problem, the daemon exits with 0 and its client waits for the other one.
            Assert.Null(DaemonServer.TryAcquireLock(lockFile, out problem));
            Assert.Null(problem);
        }

        // A superuser may open a read-only file anyway.
        if (!OperatingSystem.IsWindows() && Environment.UserName == "root")
        {
            return;
        }

        File.SetAttributes(lockFile, FileAttributes.ReadOnly);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(lockFile, UnixFileMode.UserRead);
        }

        try
        {
            Assert.Null(DaemonServer.TryAcquireLock(lockFile, out string? problem));
            Assert.NotNull(problem);
            Assert.Contains(lockFile, problem, StringComparison.Ordinal);
        }
        finally
        {
            File.SetAttributes(lockFile, FileAttributes.Normal);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(lockFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }
}
