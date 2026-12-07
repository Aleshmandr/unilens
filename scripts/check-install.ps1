# Installs a Unilens release through the plugin's Windows launcher, the way users get it, and runs the installed build.
#
#   scripts\check-install.ps1                             the release of plugin.json's version at its repository
#   scripts\check-install.ps1 file:///C:/path/to/release  a folder with v<version>\<archive> and v<version>\SHA256SUMS
#   $env:UNILENS_RID = 'win-x64'; scripts\check-install.ps1
#                                                         another build than this computer's (win-x64 runs on Arm64)
#   scripts\check-install.ps1 -Launcher <path>            another build of the launcher than plugin\bin\unilens.exe
#
# The Windows counterpart of scripts/check-install.sh. The launcher runs with a small environment of its own: the
# variables every Windows program expects (SystemRoot, which Winsock needs, so never an empty one), PATH with only the
# Windows folders, and its own USERPROFILE, plugin data folder, UNILENS_HOME, TMP and TEMP, all in a work folder under
# the caller's TMP, with UNILENS_USE_RELEASE=1. So a build of your own (UNILENS_BIN, %USERPROFILE%\.unilens\bin, PATH)
# is not found, the daemons and sockets of your own sessions are never touched, and nothing is left outside the work
# folder. Under the Claude desktop app the caller's TMP must lie outside AppData, where sockets do not work.
#
# The checks: `launcher fetch` downloads and installs the build, and its download worker finishes; `version` prints the
# plugin's version; `mcp` answers `initialize` with that version; `call workspace_status` starts a daemon for a copy of
# a fixture project and answers through its socket; `status` lists that daemon; the hook reports the error of an edit
# that breaks a C# file and no longer once the file is fixed; `stop --all` stops the daemon, and no process is left
# running from the installed build. Every step has a time limit. scripts\package.ps1 runs it on every archive it makes;
# the release workflow runs it against the published release. Windows PowerShell 5.1 or PowerShell 7.
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [string] $Url = '',
    [string] $Launcher = ''
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$ProgressPreference = 'SilentlyContinue'

$repo = Split-Path -Parent $PSScriptRoot

# Starts the launcher as Claude Code starts a plugin's server: CreateProcess with an environment of its own, no console
# window, and standard handles that are files (or a pipe for MCP input). Only those three handles are inherited:
# PowerShell's own, such as the pipe of a CI runner, would otherwise reach the daemon and keep the step open until it
# exits. C# 5, because Windows PowerShell compiles with the csc of .NET Framework.
if (-not ('UnilensCheckInstall.Native' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace UnilensCheckInstall
{
    public sealed class Child : IDisposable
    {
        private IntPtr _process;
        private FileStream _input;

        internal Child(IntPtr process, int id, FileStream input)
        {
            _process = process;
            _input = input;
            Id = id;
        }

        public int Id { get; private set; }

        public int ExitCode
        {
            get
            {
                uint code;
                if (!Native.GetExitCodeProcess(_process, out code))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                return unchecked((int)code);
            }
        }

        /// <summary>Writes UTF-8 without a byte order mark to the child's standard input.</summary>
        public void Write(string text)
        {
            byte[] bytes = new UTF8Encoding(false).GetBytes(text);
            _input.Write(bytes, 0, bytes.Length);
            _input.Flush();
        }

        public void CloseInput()
        {
            if (_input != null)
            {
                _input.Dispose();
                _input = null;
            }
        }

        public bool WaitForExit(int milliseconds)
        {
            return Native.WaitForSingleObject(_process, (uint)milliseconds) == 0;
        }

        public void Kill()
        {
            Native.TerminateProcess(_process, 1);
            Native.WaitForSingleObject(_process, 5000);
        }

        public void Dispose()
        {
            CloseInput();
            if (_process != IntPtr.Zero)
            {
                Native.CloseHandle(_process);
                _process = IntPtr.Zero;
            }
        }
    }

    public static class Native
    {
        private const uint GenericRead = 0x80000000;
        private const uint GenericWrite = 0x40000000;
        private const uint ShareAll = 7;
        private const uint CreateAlways = 2;
        private const uint OpenExisting = 3;
        private const uint HandleFlagInherit = 1;
        private const uint StartfUseStdHandles = 0x100;
        private const uint CreateUnicodeEnvironment = 0x400;
        private const uint ExtendedStartupInfoPresent = 0x80000;
        private const uint CreateNoWindow = 0x08000000;
        private const int ProcThreadAttributeHandleList = 0x20002;
        private const uint ProcessQueryLimitedInformation = 0x1000;

        [StructLayout(LayoutKind.Sequential)]
        private struct SecurityAttributes
        {
            public int Length;
            public IntPtr SecurityDescriptor;
            public bool InheritHandle;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public int Cb;
            public string Reserved;
            public string Desktop;
            public string Title;
            public int X;
            public int Y;
            public int XSize;
            public int YSize;
            public int XCountChars;
            public int YCountChars;
            public int FillAttribute;
            public uint Flags;
            public short ShowWindow;
            public short Reserved2Size;
            public IntPtr Reserved2;
            public IntPtr StdInput;
            public IntPtr StdOutput;
            public IntPtr StdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfoEx
        {
            public StartupInfo StartupInfo;
            public IntPtr AttributeList;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr Process;
            public IntPtr Thread;
            public int ProcessId;
            public int ThreadId;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateProcessW")]
        private static extern bool CreateProcess(string applicationName, StringBuilder commandLine, IntPtr processAttributes,
            IntPtr threadAttributes, bool inheritHandles, uint creationFlags, IntPtr environment, string currentDirectory,
            ref StartupInfoEx startupInfo, out ProcessInformation processInformation);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateFileW")]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, ref SecurityAttributes security,
            uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, ref SecurityAttributes security, int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetHandleInformation(SafeHandle handle, uint mask, uint flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size,
            IntPtr previousValue, IntPtr returnSize);

        [DllImport("kernel32.dll")]
        private static extern void DeleteProcThreadAttributeList(IntPtr list);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool GetExitCodeProcess(IntPtr process, out uint code);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool TerminateProcess(IntPtr process, uint code);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
        private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref uint size);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetLongPathNameW")]
        private static extern uint GetLongPathName(string shortPath, StringBuilder longPath, uint size);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);

        /// <summary>The IMAGE_FILE_MACHINE_* of the computer, also under emulation, or -1 before Windows 10 1709.</summary>
        public static int NativeMachine()
        {
            try
            {
                ushort processMachine;
                ushort nativeMachine;
                if (IsWow64Process2(GetCurrentProcess(), out processMachine, out nativeMachine))
                {
                    return nativeMachine;
                }
            }
            catch (EntryPointNotFoundException)
            {
            }

            return -1;
        }

        /// <summary>The path with 8.3 short names expanded, or the path itself.</summary>
        public static string LongPath(string path)
        {
            StringBuilder buffer = new StringBuilder(1024);
            uint length = GetLongPathName(path, buffer, (uint)buffer.Capacity);
            return length == 0 || length >= buffer.Capacity ? path : buffer.ToString();
        }

        /// <summary>"pid path" of every process whose executable lies in the folder.</summary>
        public static string[] ProcessesUnder(string folder)
        {
            string prefix = folder.TrimEnd('\\') + "\\";
            List<string> found = new List<string>();
            foreach (Process process in Process.GetProcesses())
            {
                using (process)
                {
                    IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, process.Id);
                    if (handle == IntPtr.Zero)
                    {
                        continue;
                    }

                    try
                    {
                        StringBuilder name = new StringBuilder(1024);
                        uint size = (uint)name.Capacity;
                        if (QueryFullProcessImageName(handle, 0, name, ref size) &&
                            name.ToString().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            found.Add(process.Id + " " + name);
                        }
                    }
                    finally
                    {
                        CloseHandle(handle);
                    }
                }
            }

            return found.ToArray();
        }

        /// <summary>
        /// Starts a program with the environment given as NAME=value strings. Standard input is the file
        /// <paramref name="input"/>, or NUL when it is empty, or a pipe for <see cref="Child.Write"/> when
        /// <paramref name="pipeInput"/> is set; standard output and error go to new files.
        /// </summary>
        public static Child Start(string application, string[] arguments, string[] environment, string directory,
            bool pipeInput, string input, string output, string error)
        {
            StringBuilder commandLine = new StringBuilder();
            AppendArgument(commandLine, application);
            foreach (string argument in arguments)
            {
                AppendArgument(commandLine, argument);
            }

            List<string> variables = new List<string>(environment);
            variables.Sort(StringComparer.OrdinalIgnoreCase);
            string block = string.Join("\0", variables.ToArray()) + "\0";

            SecurityAttributes inheritable = new SecurityAttributes();
            inheritable.Length = Marshal.SizeOf(typeof(SecurityAttributes));
            inheritable.InheritHandle = true;

            SafeFileHandle stdin = null;
            SafeFileHandle stdinWriter = null;
            SafeFileHandle stdout = null;
            SafeFileHandle stderr = null;
            IntPtr environmentBlock = IntPtr.Zero;
            IntPtr attributes = IntPtr.Zero;
            IntPtr handles = IntPtr.Zero;
            bool attributesReady = false;
            FileStream writer = null;
            try
            {
                if (pipeInput)
                {
                    if (!CreatePipe(out stdin, out stdinWriter, ref inheritable, 0) ||
                        !SetHandleInformation(stdinWriter, HandleFlagInherit, 0))
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    }
                }
                else
                {
                    stdin = Open(string.IsNullOrEmpty(input) ? "NUL" : input, GenericRead, OpenExisting, ref inheritable);
                }

                stdout = Open(output, GenericWrite, CreateAlways, ref inheritable);
                stderr = Open(error, GenericWrite, CreateAlways, ref inheritable);

                IntPtr size = IntPtr.Zero;
                InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
                attributes = Marshal.AllocHGlobal(size);
                if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                attributesReady = true;
                handles = Marshal.AllocHGlobal(IntPtr.Size * 3);
                Marshal.WriteIntPtr(handles, 0, stdin.DangerousGetHandle());
                Marshal.WriteIntPtr(handles, IntPtr.Size, stdout.DangerousGetHandle());
                Marshal.WriteIntPtr(handles, IntPtr.Size * 2, stderr.DangerousGetHandle());
                if (!UpdateProcThreadAttribute(attributes, 0, (IntPtr)ProcThreadAttributeHandleList, handles,
                    (IntPtr)(IntPtr.Size * 3), IntPtr.Zero, IntPtr.Zero))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                StartupInfoEx startup = new StartupInfoEx();
                startup.StartupInfo.Cb = Marshal.SizeOf(typeof(StartupInfoEx));
                startup.StartupInfo.Flags = StartfUseStdHandles;
                startup.StartupInfo.StdInput = stdin.DangerousGetHandle();
                startup.StartupInfo.StdOutput = stdout.DangerousGetHandle();
                startup.StartupInfo.StdError = stderr.DangerousGetHandle();
                startup.AttributeList = attributes;

                environmentBlock = Marshal.StringToHGlobalUni(block);
                ProcessInformation information;
                if (!CreateProcess(application, commandLine, IntPtr.Zero, IntPtr.Zero, true,
                    CreateUnicodeEnvironment | ExtendedStartupInfoPresent | CreateNoWindow, environmentBlock, directory,
                    ref startup, out information))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot start " + application);
                }

                CloseHandle(information.Thread);
                if (pipeInput)
                {
                    writer = new FileStream(stdinWriter, FileAccess.Write, 1);
                    stdinWriter = null;
                }

                return new Child(information.Process, information.ProcessId, writer);
            }
            finally
            {
                if (attributesReady)
                {
                    DeleteProcThreadAttributeList(attributes);
                }

                if (attributes != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(attributes);
                }

                if (handles != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(handles);
                }

                if (environmentBlock != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(environmentBlock);
                }

                foreach (SafeFileHandle handle in new[] { stdin, stdinWriter, stdout, stderr })
                {
                    if (handle != null)
                    {
                        handle.Dispose();
                    }
                }
            }
        }

        private static SafeFileHandle Open(string path, uint access, uint disposition, ref SecurityAttributes security)
        {
            SafeFileHandle handle = CreateFile(path, access, ShareAll, ref security, disposition, 0, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot open " + path);
            }

            return handle;
        }

        // The quoting that CommandLineToArgvW and the C runtime undo.
        private static void AppendArgument(StringBuilder commandLine, string argument)
        {
            if (commandLine.Length > 0)
            {
                commandLine.Append(' ');
            }

            if (argument.Length > 0 && argument.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0)
            {
                commandLine.Append(argument);
                return;
            }

            commandLine.Append('"');
            int backslashes = 0;
            foreach (char character in argument)
            {
                if (character == '\\')
                {
                    backslashes++;
                    continue;
                }

                commandLine.Append('\\', character == '"' ? backslashes * 2 + 1 : backslashes);
                commandLine.Append(character);
                backslashes = 0;
            }

            commandLine.Append('\\', backslashes * 2);
            commandLine.Append('"');
        }
    }
}
'@
}

function Exit-Check([string] $Message) {
    [Console]::Error.WriteLine("check-install.ps1: $Message")
    exit 1
}

# The launcher's rule: the processor of the computer, not of this process, so win-arm64 also under x64 emulation.
function Get-HostRid {
    switch ([UnilensCheckInstall.Native]::NativeMachine()) {
        0x8664 { return 'win-x64' }
        0xAA64 { return 'win-arm64' }
        default {
            $architecture = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }
            switch ($architecture) {
                'AMD64' { return 'win-x64' }
                'ARM64' { return 'win-arm64' }
            }
        }
    }
    return ''
}

function Get-ManifestString([string] $Name) {
    $text = [IO.File]::ReadAllText((Join-Path $repo 'plugin\.claude-plugin\plugin.json'))
    $match = [regex]::Match($text, '"' + $Name + '"\s*:\s*"([^"]*)"')
    if ($match.Success) { return $match.Groups[1].Value }
    return ''
}

# Text of a file that a running process may still hold open for writing.
function Read-Text([string] $Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return '' }
    $stream = New-Object IO.FileStream($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
    try {
        $reader = New-Object IO.StreamReader($stream, (New-Object Text.UTF8Encoding($false)))
        return $reader.ReadToEnd()
    } finally {
        $stream.Dispose()
    }
}

function Write-Utf8([string] $Path, [string] $Text) {
    [IO.File]::WriteAllText($Path, $Text, (New-Object Text.UTF8Encoding($false)))
}

function Copy-Tree([string] $Source, [string] $Destination) {
    [void][IO.Directory]::CreateDirectory($Destination)
    foreach ($folder in [IO.Directory]::GetDirectories($Source, '*', [IO.SearchOption]::AllDirectories)) {
        [void][IO.Directory]::CreateDirectory((Join-Path $Destination $folder.Substring($Source.Length + 1)))
    }
    foreach ($file in [IO.Directory]::GetFiles($Source, '*', [IO.SearchOption]::AllDirectories)) {
        [IO.File]::Copy($file, (Join-Path $Destination $file.Substring($Source.Length + 1)))
    }
}

# "pid path" of the processes that run from the work folder: the installed build, its daemons and their starters.
function Get-LeftProcesses {
    return [UnilensCheckInstall.Native]::ProcessesUnder($work)
}

# Runs the launcher with the arguments and waits for it at most $Seconds. Standard output and error go to
# <work>\<Name>.out and <Name>.log; a daemon it starts may keep them open. A run past its time is killed and fails the
# check, or with -NoExit returns $null: an exit in the cleanup would skip the rest of it.
function Invoke-Launcher {
    param(
        [Parameter(Mandatory = $true)] [string] $Name,
        [Parameter(Mandatory = $true)] [string[]] $Arguments,
        [int] $Seconds = 60,
        [string] $InputFile = '',
        [switch] $NoExit
    )
    $output = Join-Path $work "$Name.out"
    $errors = Join-Path $work "$Name.log"
    $child = [UnilensCheckInstall.Native]::Start($launcherPath, $Arguments, $launcherEnvironment, $empty, $false, $InputFile, $output, $errors)
    try {
        if (-not $child.WaitForExit($Seconds * 1000)) {
            $child.Kill()
            [Console]::Error.Write((Read-Text $errors))
            $message = "unilens $($Arguments -join ' ') did not finish within $Seconds s"
            if ($NoExit) {
                [Console]::Error.WriteLine("check-install.ps1: $message")
                return $null
            }
            Exit-Check $message
        }
        return New-Object PSObject -Property @{ Code = $child.ExitCode; Output = (Read-Text $output); Errors = (Read-Text $errors) }
    } finally {
        $child.Dispose()
    }
}

function Invoke-Hook([string] $File) {
    $hookInput = [ordered]@{
        session_id = 'check-install'
        transcript_path = ''
        cwd = $project
        hook_event_name = 'PostToolUse'
        tool_name = 'Write'
        tool_input = [ordered]@{ file_path = $File; content = '' }
        tool_response = [ordered]@{ filePath = $File; success = $true }
    }
    Write-Utf8 (Join-Path $work 'hook-input.json') ($hookInput | ConvertTo-Json -Compress)
    return Invoke-Launcher -Name hook -Arguments @('hook', 'claude-post-tool-use') -Seconds 30 -InputFile (Join-Path $work 'hook-input.json')
}

$version = Get-ManifestString 'version'
$repository = Get-ManifestString 'repository'
if (-not $version) { Exit-Check 'plugin/.claude-plugin/plugin.json has no version' }
$hostRid = Get-HostRid
$rid = if ($env:UNILENS_RID) { $env:UNILENS_RID } else { $hostRid }
if (-not $rid) { Exit-Check "no release build for this computer's processor ($env:PROCESSOR_ARCHITECTURE)" }
$launcherPath = if ($Launcher) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Launcher) } else { Join-Path $repo 'plugin\bin\unilens.exe' }
if (-not (Test-Path -LiteralPath $launcherPath -PathType Leaf)) {
    Exit-Check "the Windows launcher $launcherPath is missing"
}

# A short folder in the long form: socket paths are limited to 107 bytes, and an 8.3 name (C:\Users\RUNNER~1 on
# GitHub's runners) would give the project a second spelling. The sockets go to the launcher's own TMP or state root,
# both in the work folder.
$tmp = [UnilensCheckInstall.Native]::LongPath([IO.Path]::GetTempPath()).TrimEnd('\')
$work = Join-Path $tmp ('ulc-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$data = Join-Path $work 'data'
$state = Join-Path $work 'state'
$empty = Join-Path $work 'empty'
$launcherTmp = Join-Path $work 'tmp'
$build = Join-Path $data "builds\unilens-$version-$rid"
$builtExe = Join-Path $build 'unilens.exe'

$variables = @{}
foreach ($name in 'SystemRoot', 'windir', 'SystemDrive', 'ComSpec', 'PATHEXT', 'OS', 'NUMBER_OF_PROCESSORS',
    'PROCESSOR_ARCHITECTURE', 'PROCESSOR_ARCHITEW6432', 'PROCESSOR_IDENTIFIER', 'USERNAME', 'USERDOMAIN', 'COMPUTERNAME',
    'ALLUSERSPROFILE', 'ProgramData', 'ProgramFiles') {
    $value = [Environment]::GetEnvironmentVariable($name)
    if ($value) { $variables[$name] = $value }
}
$systemRoot = $variables['SystemRoot']
# System32 holds curl.exe and tar.exe.
$variables['Path'] = "$systemRoot\System32;$systemRoot;$systemRoot\System32\Wbem;$systemRoot\System32\WindowsPowerShell\v1.0"
$variables['TMP'] = $launcherTmp
$variables['TEMP'] = $launcherTmp
$variables['USERPROFILE'] = Join-Path $work 'home'
$variables['CLAUDE_PLUGIN_DATA'] = $data
$variables['CLAUDE_PROJECT_DIR'] = $empty
$variables['UNILENS_HOME'] = $state
$variables['UNILENS_USE_RELEASE'] = '1'
if ($Url) { $variables['UNILENS_RELEASE_URL'] = $Url }
if ($env:UNILENS_RID) { $variables['UNILENS_RID'] = $env:UNILENS_RID }
$launcherEnvironment = [string[]]@($variables.Keys | ForEach-Object { "$_=$($variables[$_])" })

try {
    [void][IO.Directory]::CreateDirectory((Join-Path $work 'home'))
    [void][IO.Directory]::CreateDirectory($empty)
    [void][IO.Directory]::CreateDirectory($launcherTmp)
    $from = if ($Url) { $Url } else { "$repository/releases/download" }
    Write-Host "Installing Unilens $version for $rid through the launcher from $from..."
    $fetch = Invoke-Launcher -Name fetch -Arguments @('launcher', 'fetch') -Seconds 180
    if ($fetch.Code -ne 0) {
        [Console]::Error.Write($fetch.Output + $fetch.Errors)
        Exit-Check "unilens launcher fetch failed (exit code $($fetch.Code))"
    }
    Write-Host ($fetch.Output + $fetch.Errors).TrimEnd()
    # The worker removes its lock and temporary folder after it has moved the build into place.
    $deadline = (Get-Date).AddSeconds(60)
    while ((Test-Path -LiteralPath (Join-Path $data 'lock')) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
    if (Test-Path -LiteralPath (Join-Path $data 'lock')) { Exit-Check "the download worker still holds $data\lock 60 s after the fetch" }
    $leftovers = @(Get-ChildItem -LiteralPath $data -Filter 'tmp.*' -Force)
    if ($leftovers.Count -gt 0) { Exit-Check "the download worker left $($leftovers[0].FullName)" }

    $versionRun = Invoke-Launcher -Name version -Arguments @('version') -Seconds 60
    if ($versionRun.Code -ne 0) {
        [Console]::Error.Write($versionRun.Errors)
        Exit-Check "unilens version failed (exit code $($versionRun.Code))"
    }
    $installed = $versionRun.Output.Trim()
    if ($installed -ne $version) { Exit-Check "unilens version printed '$installed', not $version" }
    if (-not (Test-Path -LiteralPath (Join-Path $build '.unilens-download') -PathType Leaf)) {
        Exit-Check "the launcher installed no release build in $build"
    }
    foreach ($file in 'unilens.exe', 'LICENSE', 'THIRD-PARTY-NOTICES.md') {
        if (-not (Test-Path -LiteralPath (Join-Path $build $file) -PathType Leaf)) { Exit-Check "the installed build has no $file" }
    }
    if (@(Get-ChildItem -LiteralPath (Join-Path $build 'analyzers') -Filter '*.dll' -ErrorAction SilentlyContinue).Count -eq 0) {
        Exit-Check 'the installed build has no bundled analyzers'
    }
    Write-Host "ok: unilens version prints $version from $build"

    # The server stops when its input closes, so the pipe stays open until it has answered.
    $mcpOut = Join-Path $work 'mcp.out'
    $mcpLog = Join-Path $work 'mcp.log'
    $mcp = [UnilensCheckInstall.Native]::Start($launcherPath, [string[]]@('mcp'), $launcherEnvironment, $empty, $true, '', $mcpOut, $mcpLog)
    try {
        try {
            $mcp.Write('{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"check-install","version":"0"}}}' + "`n")
        } catch [IO.IOException] {
            # The server has already exited; the checks below say how.
        }
        $deadline = (Get-Date).AddSeconds(40)
        while (-not (Read-Text $mcpOut).Contains('"id":1') -and (Get-Date) -lt $deadline -and -not $mcp.WaitForExit(0)) {
            Start-Sleep -Milliseconds 500
        }
        $mcp.CloseInput()
        if (-not $mcp.WaitForExit(20000)) {
            $mcp.Kill()
            Exit-Check 'unilens mcp did not stop within 20 s after its input closed'
        }
        $mcpCode = $mcp.ExitCode
    } finally {
        $mcp.Dispose()
    }
    $answer = Read-Text $mcpOut
    $mcpErrors = Read-Text $mcpLog
    if (-not $answer.Contains('"id":1')) {
        [Console]::Error.Write($mcpErrors)
        Exit-Check "unilens mcp gave no answer to initialize within 40 s (exit code $mcpCode)"
    }
    if ($mcpErrors -match '(?m)^unilens: ') {
        [Console]::Error.Write($mcpErrors)
        Exit-Check 'the launcher served its stand-in instead of the installed build'
    }
    if (-not $answer.Contains('"serverInfo"') -or -not $answer.Contains("`"version`":`"$version`"")) {
        [Console]::Error.Write($answer)
        Exit-Check "unilens mcp did not answer initialize as Unilens $version"
    }
    Write-Host "ok: unilens mcp answers initialize as Unilens $version"

    $project = Join-Path $work 'BasicProject'
    Copy-Tree (Join-Path $repo 'tests\Unilens.Core.Tests\Fixtures\BasicProject') $project
    $call = Invoke-Launcher -Name call -Arguments @('call', 'workspace_status', '--project', $project, '--timeout', '120') -Seconds 150
    if ($call.Code -ne 0) {
        [Console]::Error.Write($call.Errors + $call.Output)
        Exit-Check "unilens call workspace_status failed (exit code $($call.Code))"
    }
    if (-not $call.Output.StartsWith("Unilens $version, project ")) {
        [Console]::Error.Write($call.Output)
        Exit-Check "workspace_status did not answer from a Unilens $version daemon"
    }
    Write-Host 'ok: a daemon answered workspace_status for a fixture project'

    $status = Invoke-Launcher -Name status -Arguments @('status') -Seconds 30
    $listed = @($status.Output -split "`r?`n" | Where-Object { $_.Contains("v$version  running") -and $_.EndsWith($project, [StringComparison]::OrdinalIgnoreCase) })
    if ($status.Code -ne 0 -or $listed.Count -ne 1) {
        [Console]::Error.Write($status.Output + $status.Errors)
        Exit-Check "unilens status does not list one running daemon for $project"
    }
    Write-Host 'ok: unilens status lists the daemon'

    # An edit that breaks a C# file, as Claude's Write tool would leave it; the hook runs after it, then the file is
    # fixed. The fixture has no .NET reference assemblies without Unity, so the file has other errors too: the check is
    # for the name the edit introduces. Those other errors also make the daemon's answer for the fixed file non-empty,
    # while a hook that cannot reach the daemon prints nothing. The daemon may still be loading the project, so each
    # waits up to a minute.
    $edited = Join-Path $project 'Assets\Game\Core\Stats.cs'
    $original = [IO.File]::ReadAllBytes($edited)
    $missing = 'UnilensCheckInstallMissing'
    [IO.File]::AppendAllText($edited, "`nnamespace Game.Core`n{`n    internal static class CheckInstall`n    {`n        internal static void Broken() { $missing(); }`n    }`n}`n")
    $deadline = (Get-Date).AddSeconds(60)
    do {
        $hook = Invoke-Hook $edited
        $reported = $hook.Code -eq 0 -and $hook.Output.Contains('"hookSpecificOutput"') -and $hook.Output.Contains($missing)
        if (-not $reported) { Start-Sleep -Seconds 1 }
    } while (-not $reported -and (Get-Date) -lt $deadline)
    if (-not $reported) {
        [Console]::Error.Write($hook.Output + $hook.Errors)
        Exit-Check "the hook did not report the error of the edit within 60 s (exit code $($hook.Code))"
    }
    [IO.File]::WriteAllBytes($edited, $original)
    $deadline = (Get-Date).AddSeconds(60)
    do {
        $hook = Invoke-Hook $edited
        $fixed = $hook.Code -eq 0 -and $hook.Output.Contains('"hookSpecificOutput"') -and -not $hook.Output.Contains($missing)
        if (-not $fixed) { Start-Sleep -Seconds 1 }
    } while (-not $fixed -and (Get-Date) -lt $deadline)
    if (-not $fixed) {
        [Console]::Error.Write($hook.Output + $hook.Errors)
        Exit-Check "the hook did not report the diagnostics of the fixed file without the error within 60 s (exit code $($hook.Code))"
    }
    Write-Host 'ok: the hook reports the error of an edit, and no longer once the file is fixed'

    $stop = Invoke-Launcher -Name stop -Arguments @('stop', '--all') -Seconds 60
    Write-Host $stop.Output.TrimEnd()
    if ($stop.Code -ne 0 -or $stop.Output.IndexOf("Stopped the daemon for $project", [StringComparison]::OrdinalIgnoreCase) -lt 0) {
        [Console]::Error.Write($stop.Errors)
        Exit-Check "unilens stop --all did not stop the daemon (exit code $($stop.Code))"
    }
    $deadline = (Get-Date).AddSeconds(20)
    while (@(Get-LeftProcesses).Count -gt 0 -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
    $left = @(Get-LeftProcesses)
    if ($left.Count -gt 0) { Exit-Check "processes still run from $work 20 s after stop --all: $($left -join '; ')" }
    $status = Invoke-Launcher -Name status-after -Arguments @('status') -Seconds 30
    if ($status.Output.Trim() -ne 'No Unilens daemon is running.') {
        [Console]::Error.Write($status.Output + $status.Errors)
        Exit-Check 'unilens status still lists a daemon after stop --all'
    }
    if (@(Get-ChildItem -LiteralPath (Join-Path $state 'logs') -Filter '*.log' -ErrorAction SilentlyContinue).Count -eq 0) {
        Exit-Check "the daemon wrote no log in $state\logs"
    }
    Write-Host 'ok: unilens stop --all stopped the daemon, and no process is left'
    Write-Host "Unilens $version for $rid installs and runs."
} finally {
    if (@(Get-LeftProcesses).Count -gt 0 -and (Test-Path -LiteralPath $builtExe -PathType Leaf)) {
        try {
            [void](Invoke-Launcher -Name stop-cleanup -Arguments @('stop', '--all') -Seconds 60 -NoExit)
        } catch {
            [Console]::Error.WriteLine("check-install.ps1: stop --all while cleaning up: $_")
        }
    }
    foreach ($entry in Get-LeftProcesses) {
        Stop-Process -Id ([int]$entry.Split(' ')[0]) -Force -ErrorAction SilentlyContinue
    }
    # A download still running after a failed fetch.
    $owner = Join-Path $data 'lock\owner'
    if (Test-Path -LiteralPath $owner -PathType Leaf) {
        $workerId = (Read-Text $owner).Trim().Split(' ')[0]
        if ($workerId -match '^[0-9]+$' -and
            @([UnilensCheckInstall.Native]::ProcessesUnder((Split-Path -Parent $launcherPath)) -match "^$workerId ").Count -gt 0) {
            Stop-Process -Id ([int]$workerId) -Force -ErrorAction SilentlyContinue
        }
    }
    # Files of a process that has just exited may stay in use for a moment.
    for ($attempt = 1; $attempt -le 10 -and (Test-Path -LiteralPath $work); $attempt++) {
        try {
            Remove-Item -LiteralPath $work -Recurse -Force
        } catch {
            if ($attempt -eq 10) { [Console]::Error.WriteLine("check-install.ps1: could not delete $($work): $_") }
            Start-Sleep -Seconds 1
        }
    }
}
exit 0
