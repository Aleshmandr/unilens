using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Unilens.Daemon;

/// <summary>
/// Processes on Windows through kernel32, for what <see cref="Process"/> cannot do on .NET 10: start a program that
/// inherits no handle (<see cref="Process.Start()"/> always passes <c>bInheritHandles</c> TRUE, so a daemon would keep its
/// client's output pipe open), with creation flags of its own, find the process a starter created, and end a process
/// only after checking on the same handle that it is the one meant.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsProcesses
{
    /// <summary>The process gets a console of its own that is never shown.</summary>
    public const uint CreateNoWindow = 0x0800_0000;

    /// <summary>The process gets no console.</summary>
    public const uint DetachedProcess = 0x0000_0008;

    /// <summary>The process heads a process group of its own, so console control events of its creator's group miss it.</summary>
    public const uint CreateNewProcessGroup = 0x0000_0200;

    /// <summary>The process leaves its creator's job; creating it fails with access denied when the job forbids that.</summary>
    public const uint CreateBreakawayFromJob = 0x0100_0000;

    /// <summary><c>ERROR_ACCESS_DENIED</c>.</summary>
    public const int ErrorAccessDenied = 5;

    private const uint CreateUnicodeEnvironment = 0x0000_0400;
    private const uint ProcessTerminate = 0x0001;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint Synchronize = 0x0010_0000;
    private const uint SnapshotProcesses = 0x0000_0002;
    private const uint WaitObject0 = 0;

    /// <summary>How often <see cref="WaitForExitAsync"/> looks at the process.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(10);

    /// <summary>
    /// Starts the program of <paramref name="startInfo"/> with its arguments, environment and working directory, inheriting
    /// no handle of this process. Throws <see cref="Win32Exception"/> when Windows refuses.
    /// </summary>
    public static SafeProcessHandle Start(ProcessStartInfo startInfo, uint creationFlags, out int processId)
    {
        IntPtr commandLine = Marshal.StringToHGlobalUni(BuildCommandLine(startInfo.FileName, startInfo.ArgumentList));
        IntPtr environment = Marshal.StringToHGlobalUni(BuildEnvironmentBlock(startInfo.Environment));
        try
        {
            StartupInfo startup = new() { Size = Marshal.SizeOf<StartupInfo>() };
            string? workingDirectory = string.IsNullOrEmpty(startInfo.WorkingDirectory) ? null : startInfo.WorkingDirectory;
            if (!CreateProcess(
                startInfo.FileName,
                commandLine,
                IntPtr.Zero,
                IntPtr.Zero,
                inheritHandles: false,
                creationFlags | CreateUnicodeEnvironment,
                environment,
                workingDirectory,
                ref startup,
                out ProcessInformation created))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            CloseHandle(created.Thread);
            processId = created.ProcessId;
            return new SafeProcessHandle(created.Process, ownsHandle: true);
        }
        finally
        {
            Marshal.FreeHGlobal(commandLine);
            Marshal.FreeHGlobal(environment);
        }
    }

    /// <summary>The exit code of a process that has exited; <c>null</c> while it runs.</summary>
    public static int? TryGetExitCode(SafeProcessHandle process) =>
        WaitForSingleObject(process, 0) == WaitObject0 && GetExitCodeProcess(process, out uint exitCode) ? unchecked((int)exitCode) : null;

    /// <summary>The exit code once the process has exited, or <c>null</c> when it still runs after <paramref name="timeout"/>.</summary>
    public static async Task<int?> WaitForExitAsync(SafeProcessHandle process, TimeSpan timeout, CancellationToken cancellationToken)
    {
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            if (TryGetExitCode(process) is { } exitCode)
            {
                return exitCode;
            }

            if (Stopwatch.GetElapsedTime(start) >= timeout)
            {
                return null;
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Opens the process that <paramref name="parent"/> created from the executable named <paramref name="imageName"/>, to
    /// wait for it; <c>null</c> when there is none. While this process holds the parent's handle its pid cannot be reused,
    /// so a process that names that pid as its parent and started after the parent is the parent's child, even when the
    /// parent has exited. A console program's <c>conhost.exe</c> is its child too, hence the name.
    /// <paramref name="exited"/> is true when the list of processes was read and holds no such child: it has exited.
    /// </summary>
    public static SafeProcessHandle? OpenChild(SafeProcessHandle parent, int parentId, string imageName, out bool exited)
    {
        exited = false;
        if (!GetProcessTimes(parent, out long parentCreated, out _, out _, out _)
            || ListProcesses() is not { Count: > 0 } processes)
        {
            return null;
        }

        bool unknown = false;
        foreach ((int processId, int parentProcessId, string executable) in processes)
        {
            if (parentProcessId != parentId || !executable.Equals(imageName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            SafeProcessHandle child = OpenProcess(Synchronize | ProcessQueryLimitedInformation, inheritHandle: false, processId);
            if (!child.IsInvalid && GetProcessTimes(child, out long created, out _, out _, out _))
            {
                if (created >= parentCreated)
                {
                    return child;
                }

                // Older than the parent: the child of an earlier process with the same pid.
            }
            else
            {
                // It may be the child: whether that has exited stays unknown.
                unknown = true;
            }

            child.Dispose();
        }

        exited = !unknown;
        return null;
    }

    /// <summary>The pid of the process that created <paramref name="processId"/>, which may have exited since; <c>null</c> when it is unknown.</summary>
    public static int? GetParentProcessId(int processId)
    {
        foreach ((int id, int parentProcessId, string _) in ListProcesses())
        {
            if (id == processId)
            {
                return parentProcessId;
            }
        }

        return null;
    }

    /// <summary>
    /// Ends the process <paramref name="processId"/> alone, not its children, when it started no later than
    /// <paramref name="startedBy"/> and the path of its executable passes <paramref name="isDaemonExecutable"/>: the daemon
    /// of an instance file, not a later program that reused its pid. The checks and the end use one handle, so the pid
    /// cannot change hands in between. Returns once the process has exited, and with it let go of its files (the lock),
    /// or after <paramref name="timeout"/>; true when it was ended.
    /// </summary>
    public static async Task<bool> TerminateIfDaemonAsync(
        int processId,
        DateTimeOffset startedBy,
        Func<string, bool> isDaemonExecutable,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using SafeProcessHandle process = OpenProcess(ProcessTerminate | ProcessQueryLimitedInformation | Synchronize, inheritHandle: false, processId);
        if (process.IsInvalid
            || TryGetExitCode(process) is not null
            || !GetProcessTimes(process, out long created, out _, out _, out _)
            || DateTimeOffset.FromFileTime(created) > startedBy
            || GetExecutablePath(process) is not { } executable
            || !isDaemonExecutable(executable)
            || !TerminateProcess(process, 1))
        {
            return false;
        }

        // TerminateProcess only starts the end.
        await WaitForExitAsync(process, timeout, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>A command line that the C runtime's and .NET's argument parsing split back into the same arguments.</summary>
    internal static string BuildCommandLine(string fileName, IEnumerable<string> arguments)
    {
        StringBuilder commandLine = new();
        AppendArgument(commandLine, fileName);
        foreach (string argument in arguments)
        {
            commandLine.Append(' ');
            AppendArgument(commandLine, argument);
        }

        return commandLine.ToString();
    }

    private static void AppendArgument(StringBuilder commandLine, string argument)
    {
        if (argument.Length > 0 && !argument.Any(c => char.IsWhiteSpace(c) || c == '"'))
        {
            commandLine.Append(argument);
            return;
        }

        // Backslashes are literal except before a quote, so those before a quote (or the closing one) are doubled.
        commandLine.Append('"');
        int backslashes = 0;
        foreach (char c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            commandLine.Append('\\', c == '"' ? (backslashes * 2) + 1 : backslashes);
            commandLine.Append(c);
            backslashes = 0;
        }

        commandLine.Append('\\', backslashes * 2);
        commandLine.Append('"');
    }

    /// <summary>
    /// A Unicode environment block: <c>name=value</c> strings sorted by name without regard to case, as Windows wants
    /// them, each ending in a null character; the null character that ends the block is added when it is copied.
    /// </summary>
    private static string BuildEnvironmentBlock(IDictionary<string, string?> environment)
    {
        StringBuilder block = new();
        foreach ((string name, string? value) in environment.Where(pair => pair.Value is not null).OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            block.Append(name).Append('=').Append(value).Append('\0');
        }

        if (block.Length == 0)
        {
            block.Append('\0');
        }

        return block.ToString();
    }

    private static List<(int ProcessId, int ParentProcessId, string Executable)> ListProcesses()
    {
        List<(int, int, string)> processes = [];
        using SafeFileHandle snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
        if (snapshot.IsInvalid)
        {
            return processes;
        }

        ProcessEntry entry = new() { Size = Marshal.SizeOf<ProcessEntry>() };
        for (bool more = Process32First(snapshot, ref entry); more; more = Process32Next(snapshot, ref entry))
        {
            processes.Add((entry.ProcessId, entry.ParentProcessId, entry.ExeFile));
        }

        return processes;
    }

    private static string? GetExecutablePath(SafeProcessHandle process)
    {
        char[] buffer = new char[32_768];
        int length = buffer.Length;
        return QueryFullProcessImageName(process, 0, buffer, ref length) ? new string(buffer, 0, length) : null;
    }

    // Plain P/Invokes: LibraryImport would need unsafe code.
    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(
        string applicationName,
        IntPtr commandLine,
        IntPtr processAttributes,
        IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint creationFlags,
        IntPtr environment,
        string? currentDirectory,
        ref StartupInfo startupInfo,
        out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creationTime, out long exitTime, out long kernelTime, out long userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, [Out] char[] buffer, ref int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, int processId);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry entry);

    /// <summary><c>STARTUPINFOW</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved;
        public IntPtr Desktop;
        public IntPtr Title;
        public int X;
        public int Y;
        public int XSize;
        public int YSize;
        public int XCountChars;
        public int YCountChars;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2Size;
        public IntPtr Reserved2;
        public IntPtr StandardInput;
        public IntPtr StandardOutput;
        public IntPtr StandardError;
    }

    /// <summary><c>PROCESS_INFORMATION</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    /// <summary><c>PROCESSENTRY32W</c>.</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public int Size;
        public int Usage;
        public int ProcessId;
        public IntPtr DefaultHeapId;
        public int ModuleId;
        public int Threads;
        public int ParentProcessId;
        public int PriorityClassBase;
        public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }
}
