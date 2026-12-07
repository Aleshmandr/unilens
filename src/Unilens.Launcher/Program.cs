using System;

namespace Unilens.Launcher;

internal static class Program
{
    /// <summary>The exit code of a launcher that failed with an exception.</summary>
    public const int FailedExitCode = 70;

    private static int Main(string[] args)
    {
        try
        {
            // The budgets count from the process's creation, which is when Claude Code's start limit began.
            DateTime launchTime = NativeMethods.GetProcessTimes(NativeMethods.GetCurrentProcess(), out long created, out _, out _, out _)
                ? DateTime.FromFileTimeUtc(created)
                : DateTime.UtcNow;
            return new Launcher(FileSystem.ModulePath(), launchTime).Run(args);
        }
        catch (Exception e)
        {
            // A bug; said once on stderr rather than as an error dialog.
            ConsoleText.Error("unilens: the launcher failed: " + e);
            return FailedExitCode;
        }
    }
}
