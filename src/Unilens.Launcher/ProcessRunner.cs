using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Unilens.Launcher;

/// <summary>Starts processes through <c>CreateProcessW</c>, which .NET Framework's <c>Process</c> cannot configure.</summary>
internal static class ProcessRunner
{
    // Kept in a field so that the collector never frees the callback while Windows can still call it.
    private static NativeMethods.ConsoleCtrlHandler? _ctrlHandler;

    /// <summary>
    /// Runs <paramref name="program"/> with this process's standard handles and environment, waits for it and gives its
    /// exit code. Only the three standard handles are inherited (an explicit handle list), so the build and the
    /// daemons it starts hold no other handle of this process. The launcher must outlive the build: Claude Code takes
    /// the launcher's exit for the end of the server and of the hook. Returns false with the reason when the program
    /// cannot start.
    /// </summary>
    public static bool TryRun(string program, IList<string> arguments, out int exitCode, out string error)
    {
        exitCode = 0;
        error = string.Empty;
        IntPtr[] standard =
        [
            NativeMethods.GetStdHandle(NativeMethods.StdInputHandle),
            NativeMethods.GetStdHandle(NativeMethods.StdOutputHandle),
            NativeMethods.GetStdHandle(NativeMethods.StdErrorHandle),
        ];
        List<IntPtr> inherited = [];
        for (int i = 0; i < standard.Length; i++)
        {
            IntPtr handle = standard[i];
            if (handle == IntPtr.Zero || handle == NativeMethods.InvalidHandleValue)
            {
                standard[i] = IntPtr.Zero;
                continue;
            }

            // stdout and stderr are often one handle; a handle list must not name one twice.
            if (inherited.Contains(handle))
            {
                continue;
            }

            if (NativeMethods.SetHandleInformation(handle, NativeMethods.HandleFlagInherit, NativeMethods.HandleFlagInherit))
            {
                inherited.Add(handle);
            }
            else
            {
                standard[i] = IntPtr.Zero;
            }
        }

        // Ctrl+C reaches every process of the console: the build decides what it means, and the launcher waits for it.
        _ctrlHandler = static ctrlType => ctrlType is NativeMethods.CtrlCEvent or NativeMethods.CtrlBreakEvent;
        NativeMethods.SetConsoleCtrlHandler(_ctrlHandler, true);

        NativeMethods.StartupInfoEx startup = default;
        startup.StartupInfo.Flags = NativeMethods.StartfUseStdHandles;
        startup.StartupInfo.StdInput = standard[0];
        startup.StartupInfo.StdOutput = standard[1];
        startup.StartupInfo.StdError = standard[2];
        // Without a console of its own the launcher would give the build a new, visible console window.
        int flags = HasConsole() ? 0 : NativeMethods.CreateNoWindow;
        IntPtr attributeList = IntPtr.Zero;
        IntPtr handleArray = IntPtr.Zero;
        try
        {
            if (inherited.Count > 0)
            {
                IntPtr size = IntPtr.Zero;
                NativeMethods.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
                attributeList = Marshal.AllocHGlobal(size);
                if (!NativeMethods.InitializeProcThreadAttributeList(attributeList, 1, 0, ref size))
                {
                    Marshal.FreeHGlobal(attributeList);
                    attributeList = IntPtr.Zero;
                    error = Win32Message(Marshal.GetLastWin32Error());
                    return false;
                }

                handleArray = Marshal.AllocHGlobal(IntPtr.Size * inherited.Count);
                for (int i = 0; i < inherited.Count; i++)
                {
                    Marshal.WriteIntPtr(handleArray, i * IntPtr.Size, inherited[i]);
                }

                if (!NativeMethods.UpdateProcThreadAttribute(
                        attributeList,
                        0,
                        new IntPtr(NativeMethods.ProcThreadAttributeHandleList),
                        handleArray,
                        new IntPtr(IntPtr.Size * inherited.Count),
                        IntPtr.Zero,
                        IntPtr.Zero))
                {
                    error = Win32Message(Marshal.GetLastWin32Error());
                    return false;
                }

                startup.AttributeList = attributeList;
                startup.StartupInfo.Cb = Marshal.SizeOf<NativeMethods.StartupInfoEx>();
                flags |= NativeMethods.ExtendedStartupInfoPresent;
            }
            else
            {
                startup.StartupInfo.Cb = Marshal.SizeOf<NativeMethods.StartupInfo>();
            }

            Environment.SetEnvironmentVariable("UNILENS_LAUNCHER", "1");
            if (!NativeMethods.CreateProcessW(
                    program,
                    CommandLine(program, arguments),
                    IntPtr.Zero,
                    IntPtr.Zero,
                    inherited.Count > 0,
                    flags,
                    IntPtr.Zero,
                    null,
                    ref startup,
                    out NativeMethods.ProcessInformation process))
            {
                error = Win32Message(Marshal.GetLastWin32Error());
                return false;
            }

            NativeMethods.CloseHandle(process.Thread);
            NativeMethods.WaitForSingleObject(process.Process, NativeMethods.Infinite);
            NativeMethods.GetExitCodeProcess(process.Process, out exitCode);
            NativeMethods.CloseHandle(process.Process);
            return true;
        }
        finally
        {
            if (attributeList != IntPtr.Zero)
            {
                NativeMethods.DeleteProcThreadAttributeList(attributeList);
                Marshal.FreeHGlobal(attributeList);
            }

            if (handleArray != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(handleArray);
            }
        }
    }

    /// <summary>
    /// Starts <paramref name="program"/> detached: no inherited handle, no console, a process group of its own, and out
    /// of the job of this process where the job allows it. Claude Code kills a server's process tree about 400 ms after
    /// it closes the server's input, direct children included even outside its job, so a process that must live on is
    /// started by a short-lived starter that has already exited by then. Returns the process handle, which the caller
    /// closes, or <see cref="IntPtr.Zero"/> with the Win32 error code in <paramref name="error"/>.
    /// </summary>
    public static IntPtr StartDetached(string program, IList<string> arguments, string currentDirectory, out int error)
    {
        NativeMethods.StartupInfoEx startup = default;
        startup.StartupInfo.Cb = Marshal.SizeOf<NativeMethods.StartupInfo>();
        int flags = NativeMethods.DetachedProcess | NativeMethods.CreateNewProcessGroup | NativeMethods.CreateBreakawayFromJob;
        NativeMethods.ProcessInformation process;
        bool started = NativeMethods.CreateProcessW(
            program, CommandLine(program, arguments), IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero, currentDirectory, ref startup, out process);
        int lastError = started ? 0 : Marshal.GetLastWin32Error();
        if (!started && lastError == NativeMethods.ErrorAccessDenied)
        {
            // A job that does not allow breakaway, such as the desktop app's own.
            flags &= ~NativeMethods.CreateBreakawayFromJob;
            started = NativeMethods.CreateProcessW(
                program, CommandLine(program, arguments), IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero, currentDirectory, ref startup, out process);
            lastError = started ? 0 : Marshal.GetLastWin32Error();
        }

        error = lastError;
        if (!started)
        {
            return IntPtr.Zero;
        }

        NativeMethods.CloseHandle(process.Thread);
        return process.Process;
    }

    /// <summary>Waits up to <paramref name="milliseconds"/> for a process, closes its handle and gives its exit code,
    /// or null when it still runs.</summary>
    public static int? WaitAndClose(IntPtr process, int milliseconds)
    {
        try
        {
            if (NativeMethods.WaitForSingleObject(process, (uint)milliseconds) != NativeMethods.WaitObject0
                || !NativeMethods.GetExitCodeProcess(process, out int exitCode))
            {
                return null;
            }

            return exitCode;
        }
        finally
        {
            NativeMethods.CloseHandle(process);
        }
    }

    /// <summary>
    /// The command line that gives <paramref name="arguments"/> back unchanged to a program that splits its command
    /// line by the rules of <c>CommandLineToArgvW</c> and of the C runtime.
    /// </summary>
    public static StringBuilder CommandLine(string program, IEnumerable<string> arguments)
    {
        // The program name is never escaped, only quoted: a path holds no quotes.
        StringBuilder line = new StringBuilder().Append('"').Append(program).Append('"');
        foreach (string argument in arguments)
        {
            line.Append(' ');
            AppendArgument(line, argument);
        }

        return line;
    }

    public static void AppendArgument(StringBuilder line, string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
        {
            line.Append(argument);
            return;
        }

        line.Append('"');
        int backslashes = 0;
        foreach (char c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            // Backslashes are literal unless they precede a quote: then each is doubled, and the quote escaped.
            line.Append('\\', c == '"' ? (backslashes * 2) + 1 : backslashes);
            backslashes = 0;
            line.Append(c);
        }

        // The closing quote follows: the backslashes before it are doubled.
        line.Append('\\', backslashes * 2);
        line.Append('"');
    }

    /// <summary>Whether this process has a console, visible or not, that a console program it starts would share.</summary>
    public static bool HasConsole() => NativeMethods.GetConsoleProcessList(new int[1], 1) > 0;

    public static string Win32Message(int code) => $"{new Win32Exception(code).Message} (error {code})";
}
