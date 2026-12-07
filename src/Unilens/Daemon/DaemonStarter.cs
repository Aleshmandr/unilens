using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using Unilens.Instances;

namespace Unilens.Daemon;

/// <summary>
/// How a daemon starts on Windows. A daemon that is its client's direct child inherits the client's handles (a caller
/// that reads the client's output then waits until the daemon exits), stays in the client's job, and is ended with the
/// client when Claude Code ends the process tree of a stdio server it stops, direct children included even when they
/// left its job. So the client starts a short-lived starter, <c>unilens __start-daemon --project &lt;root&gt;</c>, with no
/// inherited handle, and waits for its exit code. The starter creates the daemon with no inherited handle and no console,
/// in a process group of its own, out of the job when the job allows it, and exits shortly after: a daemon whose parent
/// has exited is not part of any tree that is ended later.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class DaemonStarter
{
    /// <summary>
    /// The starter's exit code when the daemon still runs at the end of <see cref="Window"/>. Otherwise the starter exits
    /// with the daemon's own code: 0 when another daemon holds the lock, 1 when it failed, 2 when the folder holds no Unity
    /// project.
    /// </summary>
    public const int StartedExitCode = 3;

    /// <summary>
    /// How long the starter waits for a daemon that fails at once. Short: while the starter runs, a tree kill of its
    /// client takes the daemon too.
    /// </summary>
    public static readonly TimeSpan Window = TimeSpan.FromMilliseconds(300);

    /// <summary>How long a client waits for the starter; it exits within <see cref="Window"/> once it runs.</summary>
    private static readonly TimeSpan StarterTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The client's side: runs the starter <paramref name="starter"/> describes and waits for it. Returns the daemon's exit
    /// code when it ended within the window. Otherwise no exit code and, when it can be found, a handle of the daemon the
    /// starter created, so that a daemon that fails later ends the client's wait at once; or, when the daemon is no longer
    /// there to be found, <c>Exited</c> (it ended after the window, with a code nobody can read now). Throws
    /// <see cref="Win32Exception"/> when the starter cannot be started.
    /// </summary>
    public static async Task<(int? ExitCode, SafeProcessHandle? Daemon, bool Exited)> StartAsync(ProcessStartInfo starter, CancellationToken cancellationToken)
    {
        using SafeProcessHandle process = WindowsProcesses.Start(starter, WindowsProcesses.CreateNoWindow, out int processId);
        int? exitCode = await WindowsProcesses.WaitForExitAsync(process, StarterTimeout, cancellationToken).ConfigureAwait(false);
        if (exitCode is not (null or StartedExitCode))
        {
            return (exitCode, null, true);
        }

        // Looked up while the starter's handle is still open, so that its pid names it alone.
        SafeProcessHandle? daemon = WindowsProcesses.OpenChild(process, processId, Path.GetFileName(starter.FileName), out bool exited);
        return (null, daemon, exited && exitCode == StartedExitCode);
    }

    /// <summary>The starter's side: <c>unilens __start-daemon --project &lt;root&gt;</c>.</summary>
    public static async Task<int> RunAsync(string projectRoot, CancellationToken cancellationToken)
    {
        InstancePaths paths = InstancePaths.Default;
        ProcessStartInfo? daemon = DaemonClient.CreateStartInfo(DaemonClient.DaemonCommand, projectRoot, paths, Environment.ProcessPath);
        if (daemon is null)
        {
            return 1;
        }

        SafeProcessHandle process;
        try
        {
            Directory.CreateDirectory(paths.StateRoot);
            process = StartDetached(daemon);
        }
        catch (Exception exception) when (exception is Win32Exception or IOException or UnauthorizedAccessException)
        {
            // The starter has no output anyone reads: the daemon's log is where its client sends the user.
            LogFailure(paths, projectRoot, exception);
            return 1;
        }

        using (process)
        {
            return await WindowsProcesses.WaitForExitAsync(process, Window, cancellationToken).ConfigureAwait(false) ?? StartedExitCode;
        }
    }

    private static SafeProcessHandle StartDetached(ProcessStartInfo daemon)
    {
        const uint Detached = WindowsProcesses.DetachedProcess | WindowsProcesses.CreateNewProcessGroup;
        try
        {
            return WindowsProcesses.Start(daemon, Detached | WindowsProcesses.CreateBreakawayFromJob, out _);
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == WindowsProcesses.ErrorAccessDenied)
        {
            // A job that forbids breaking away, such as the Claude desktop app's app-wide job: the daemon stays in it.
            return WindowsProcesses.Start(daemon, Detached, out _);
        }
    }

    private static void LogFailure(InstancePaths paths, string projectRoot, Exception exception)
    {
        try
        {
            using FileLoggerProvider provider = new(paths.LogFile(DaemonIdentity.ComputeId(projectRoot)));
            provider.CreateLogger(typeof(DaemonStarter).FullName!).LogError(exception, "Cannot start the daemon for {Root}", projectRoot);
        }
        catch (Exception logException) when (logException is IOException or UnauthorizedAccessException)
        {
            // Nowhere to say it; the client reports that the daemon did not start.
        }
    }
}
