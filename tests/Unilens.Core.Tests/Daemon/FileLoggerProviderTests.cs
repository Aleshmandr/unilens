using Microsoft.Extensions.Logging;
using Unilens.Daemon;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests.Daemon;

/// <summary>The daemon log: rotated at start when large, and never in the way of a start.</summary>
public sealed class FileLoggerProviderTests
{
    [Fact]
    public void RotatesALargeLogAtStart()
    {
        using TempFolder folder = TempFolder.Create();
        string path = Path.Combine(folder.RootPath, "logs", "id.log");
        WriteLargeLog(path);

        using (FileLoggerProvider provider = new(path))
        {
            provider.CreateLogger("Unilens.Daemon.DaemonServer").LogInformation("after");
        }

        Assert.True(File.Exists(path + ".1"));
        Assert.Equal("after", File.ReadAllText(path).Split(": ", 2)[1].TrimEnd());
    }

    [Fact]
    public void KeepsAppendingWhenAnotherProgramHoldsALargeLog()
    {
        using TempFolder folder = TempFolder.Create();
        string path = Path.Combine(folder.RootPath, "logs", "id.log");
        WriteLargeLog(path);

        // As an editor or a viewer may hold it: without sharing delete, which a move needs on Windows.
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            using FileLoggerProvider provider = new(path);
            provider.CreateLogger("Unilens.Daemon.DaemonServer").LogInformation("after");
        }

        string log = File.ReadAllText(path);
        Assert.EndsWith("DaemonServer: after", log.TrimEnd(), StringComparison.Ordinal);
        if (OperatingSystem.IsWindows())
        {
            Assert.False(File.Exists(path + ".1"));
            Assert.Contains("Cannot rotate the log", log, StringComparison.Ordinal);
        }
    }

    private static void WriteLargeLog(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = new(path, FileMode.Create, FileAccess.Write);
        byte[] line = "2026-01-01 00:00:00.000 INFO  DaemonServer: before\n"u8.ToArray();
        while (stream.Length <= 10 * 1024 * 1024)
        {
            stream.Write(line);
        }
    }
}
