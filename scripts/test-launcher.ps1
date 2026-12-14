<#
.SYNOPSIS
Tests the plugin's Windows launcher, plugin\bin\unilens.exe, against fake release builds.

.DESCRIPTION
The Windows counterpart of scripts/test-launcher.sh, with its cases that apply on Windows: the lookup order, downloads
from a fake release served on 127.0.0.1 and from a file:// folder, failed downloads and the cooldown, the stand-in
server, the hook, the lock, a detached worker, upgrades, fallback and cleanup, the data folder, the platform,
`unilens launcher`, no arguments, and the hand-over to the build: arguments, exit code, standard input and output.

The fake builds and the release server are small C# programs compiled with the .NET Framework's own csc.exe. Every
launcher run gets a scratch environment (USERPROFILE, data folder, UNILENS_HOME, TEMP), so the real profile, its
.unilens and the Claude Code configuration are never read. It needs Windows PowerShell 5.1 or PowerShell 7, curl.exe in
System32 and no network beyond 127.0.0.1. It prints one PASS or FAIL line per case and exits with 1 when a case failed.

.PARAMETER Launcher
The launcher to test; plugin\bin\unilens.exe of this repository by default.

.EXAMPLE
scripts\test-launcher.ps1
scripts\test-launcher.ps1 -Launcher src\Unilens.Launcher\bin\Release\net48\unilens.exe
#>
param(
    [string]$Launcher
)

Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
if (-not $Launcher) {
    $Launcher = Join-Path $repo 'plugin\bin\unilens.exe'
}
$Launcher = (Resolve-Path $Launcher).Path
$verbose = [bool]$env:TEST_VERBOSE

$T = Join-Path ([IO.Path]::GetTempPath()) ('unilens-test.' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force $T | Out-Null
$T = (Resolve-Path $T).Path
$utf8 = New-Object System.Text.UTF8Encoding($false)
# Windows PowerShell opens a child's standard input with the console's input encoding and, when that is UTF-8, sends
# a byte order mark first, which no MCP client does. The code page stays; only the preamble goes.
if ([Console]::InputEncoding.GetPreamble().Length -gt 0) {
    [Console]::InputEncoding = $utf8
}
$stdPath ="$env:SystemRoot\System32;$env:SystemRoot"
$background = New-Object System.Collections.ArrayList

# --- Fake builds and the release server ------------------------------------------------------------------------------

$csc = "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    $csc = "$env:SystemRoot\Microsoft.NET\Framework\v4.0.30319\csc.exe"
}

# The fake build: `version` prints version.txt beside it (exit 3 when a file crash is there), `mcp` answers initialize,
# `hook` prints one line, `args` prints its arguments and UNILENS_LAUNCHER, `cat` copies input to output, `exit N` and
# `sleep N` do that, anything else prints "fake-unilens <version> <arguments>". C# 5, for the in-box compiler.
$fakeSource = @'
using System;
using System.IO;
using System.Text;
using System.Threading;

static class Fake
{
    static int Main(string[] args)
    {
        string folder = AppDomain.CurrentDomain.BaseDirectory;
        string versionFile = Path.Combine(folder, "version.txt");
        string version = File.Exists(versionFile) ? File.ReadAllText(versionFile).Trim() : "0.0.0";
        Stream output = Console.OpenStandardOutput();
        string command = args.Length > 0 ? args[0] : "";
        if (command == "version")
        {
            if (File.Exists(Path.Combine(folder, "crash")))
            {
                return 3;
            }
            Write(output, version + "\n");
            return 0;
        }
        if (command == "mcp")
        {
            StreamReader reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.Contains("\"initialize\""))
                {
                    Write(output, "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{},\"serverInfo\":{\"name\":\"fake-unilens\",\"version\":\"" + version + "\"}}}\n");
                }
            }
            return 0;
        }
        if (command == "hook")
        {
            Write(output, "fake-hook " + version + "\n");
            return 0;
        }
        if (command == "args")
        {
            StringBuilder text = new StringBuilder();
            for (int i = 1; i < args.Length; i++)
            {
                text.Append("<").Append(args[i]).Append(">\n");
            }
            text.Append("UNILENS_LAUNCHER=").Append(Environment.GetEnvironmentVariable("UNILENS_LAUNCHER")).Append("\n");
            Write(output, text.ToString());
            return 0;
        }
        if (command == "cat")
        {
            Console.OpenStandardInput().CopyTo(output);
            output.Flush();
            return 0;
        }
        if (command == "exit")
        {
            return int.Parse(args[1]);
        }
        if (command == "sleep")
        {
            Thread.Sleep(int.Parse(args[1]) * 1000);
            return 0;
        }
        Write(output, "fake-unilens " + version + " " + string.Join(" ", args) + "\n");
        return 0;
    }

    static void Write(Stream stream, string text)
    {
        byte[] bytes = new UTF8Encoding(false).GetBytes(text);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();
    }
}
'@

# jobrun LIMIT PROGRAM [ARGUMENT...]: runs PROGRAM in a new job of at most LIMIT processes, jobrun included, that allows
# no breakaway, with jobrun's standard handles and environment; exits with its exit code. The arguments are joined with
# spaces, unquoted.
$jobrunSource = @'
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

static class JobRun
{
    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateJobObjectW(IntPtr attributes, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref BasicLimits info, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll")]
    static extern IntPtr GetCurrentProcess();

    static int Main(string[] args)
    {
        IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
        BasicLimits limits = new BasicLimits();
        // JOB_OBJECT_LIMIT_ACTIVE_PROCESS, through JobObjectBasicLimitInformation.
        limits.LimitFlags = 0x8;
        limits.ActiveProcessLimit = uint.Parse(args[0]);
        if (job == IntPtr.Zero
            || !SetInformationJobObject(job, 2, ref limits, Marshal.SizeOf(typeof(BasicLimits)))
            || !AssignProcessToJobObject(job, GetCurrentProcess()))
        {
            Console.Error.WriteLine("jobrun: error " + Marshal.GetLastWin32Error());
            return 99;
        }
        string[] rest = new string[args.Length - 2];
        Array.Copy(args, 2, rest, 0, rest.Length);
        ProcessStartInfo start = new ProcessStartInfo(args[1], string.Join(" ", rest));
        start.UseShellExecute = false;
        Process child = Process.Start(start);
        child.WaitForExit();
        return child.ExitCode;
    }
}
'@

# The release server: serves ROOT on 127.0.0.1, logs "GET <path>" per request, sends /slow/... at about 100 KB/s and
# answers /redirect-http/PATH with a redirect to plain http://127.0.0.1:<port>/PATH.
$serverSource = @'
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

static class Server
{
    static string root;
    static string log;
    static int port;
    static readonly object gate = new object();

    static void Main(string[] args)
    {
        root = args[0];
        log = args[1];
        TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        File.WriteAllText(args[2] + ".tmp", port.ToString());
        File.Move(args[2] + ".tmp", args[2]);
        while (true)
        {
            TcpClient client = listener.AcceptTcpClient();
            Thread thread = new Thread(Serve);
            thread.IsBackground = true;
            thread.Start(client);
        }
    }

    static void Serve(object state)
    {
        using (TcpClient client = (TcpClient)state)
        {
            try
            {
                NetworkStream stream = client.GetStream();
                StringBuilder head = new StringBuilder();
                int b;
                while ((b = stream.ReadByte()) >= 0)
                {
                    head.Append((char)b);
                    if (head.Length >= 4 && head.ToString(head.Length - 4, 4) == "\r\n\r\n")
                    {
                        break;
                    }
                }
                string[] request = head.ToString().Split('\r')[0].Split(' ');
                if (request.Length < 2)
                {
                    return;
                }
                string path = request[1];
                lock (gate)
                {
                    File.AppendAllText(log, request[0] + " " + path + "\n");
                }
                if (path.StartsWith("/redirect-http/"))
                {
                    Send(stream, "302 Found", "Location: http://127.0.0.1:" + port + "/" + path.Substring(15) + "\r\n", new byte[0], false);
                    return;
                }
                string relative = Uri.UnescapeDataString(path.Split('?')[0]).TrimStart('/').Replace('/', '\\');
                string file = Path.Combine(root, relative);
                if (relative.Contains("..") || !File.Exists(file))
                {
                    Send(stream, "404 Not Found", "", Encoding.ASCII.GetBytes("not found"), false);
                    return;
                }
                Send(stream, "200 OK", "", File.ReadAllBytes(file), relative.StartsWith("slow\\"));
            }
            catch (IOException)
            {
            }
            catch (SocketException)
            {
            }
        }
    }

    static void Send(NetworkStream stream, string status, string headers, byte[] body, bool slow)
    {
        byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\n" + headers + "Content-Length: " + body.Length + "\r\nConnection: close\r\n\r\n");
        stream.Write(head, 0, head.Length);
        int chunk = slow ? 10240 : 65536;
        for (int offset = 0; offset < body.Length; offset += chunk)
        {
            stream.Write(body, offset, Math.Min(chunk, body.Length - offset));
            if (slow)
            {
                Thread.Sleep(100);
            }
        }
        stream.Flush();
    }
}
'@

function Build-CSharp([string]$Source, [string]$Output) {
    $file = "$Output.cs"
    [IO.File]::WriteAllText($file, $Source, $utf8)
    & $csc /nologo /optimize+ /target:exe "/out:$Output" $file | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "test-launcher.ps1: csc could not compile $file"
    }
}

New-Item -ItemType Directory -Force "$T\tools", "$T\www", "$T\plugins" | Out-Null
$fakeExe = "$T\tools\fake.exe"
Build-CSharp $fakeSource $fakeExe
Build-CSharp $serverSource "$T\tools\server.exe"
Build-CSharp $jobrunSource "$T\tools\jobrun.exe"

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class LauncherTestNative
{
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);

    [DllImport("kernel32.dll")]
    static extern IntPtr GetCurrentProcess();

    public static string Rid()
    {
        ushort process, native;
        try
        {
            if (!IsWow64Process2(GetCurrentProcess(), out process, out native))
            {
                return Environment.Is64BitOperatingSystem ? "win-x64" : "";
            }
        }
        catch (EntryPointNotFoundException)
        {
            return Environment.Is64BitOperatingSystem ? "win-x64" : "";
        }
        return native == 0x8664 ? "win-x64" : native == 0xAA64 ? "win-arm64" : "";
    }
}
'@

$rid = [LauncherTestNative]::Rid()
if (-not $rid) {
    throw 'test-launcher.ps1: no release platform for this computer'
}
$label = @{ 'win-x64' = 'Windows on x64'; 'win-arm64' = 'Windows on Arm64' }[$rid]
$asset = "unilens-0.1.0-$rid.zip"

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Add-ZipEntry($Zip, [string]$Name, [byte[]]$Bytes, [int]$Attributes = 0) {
    $entry = $Zip.CreateEntry($Name, [IO.Compression.CompressionLevel]::Optimal)
    if ($Attributes) {
        $entry.ExternalAttributes = $Attributes
    }
    if ($Bytes) {
        $stream = $entry.Open()
        $stream.Write($Bytes, 0, $Bytes.Length)
        $stream.Close()
    }
}

# archive SUBFOLDER VERSION KIND [FILLER_BYTES]: a fake release archive www\SUBFOLDER\vVERSION\unilens-VERSION-RID.zip.
function New-Archive([string]$Sub, [string]$Version, [string]$Kind, [int]$Filler = 0, [string]$ArchiveRid = $rid) {
    $folder = Join-Path "$T\www" (Join-Path $Sub "v$Version")
    New-Item -ItemType Directory -Force $folder | Out-Null
    $top = "unilens-$Version-$ArchiveRid"
    $path = Join-Path $folder "$top.zip"
    $zip = [IO.Compression.ZipFile]::Open($path, [IO.Compression.ZipArchiveMode]::Create)
    try {
        Add-ZipEntry $zip "$top/"
        if ($Kind -ne 'noexe') {
            Add-ZipEntry $zip "$top/unilens.exe" ([IO.File]::ReadAllBytes($fakeExe))
        }
        $reported = if ($Kind -eq 'wrongversion') { '9.9.9' } else { $Version }
        Add-ZipEntry $zip "$top/version.txt" ($utf8.GetBytes($reported))
        if ($Kind -eq 'crash') {
            Add-ZipEntry $zip "$top/crash" ($utf8.GetBytes('x'))
        }
        Add-ZipEntry $zip "$top/analyzers/"
        if ($Filler) {
            $bytes = New-Object byte[] $Filler
            (New-Object Random 7).NextBytes($bytes)
            Add-ZipEntry $zip "$top/filler.bin" $bytes
        }
        switch ($Kind) {
            'dotdot' { Add-ZipEntry $zip "$top/../../../evil-dotdot" ($utf8.GetBytes('x')) }
            'absolute' { Add-ZipEntry $zip ($T.Replace('\', '/') + '/evil-absolute') ($utf8.GetBytes('x')) }
            'second' { Add-ZipEntry $zip 'other/file' ($utf8.GetBytes('x')) }
            'stream' { Add-ZipEntry $zip "$top/unilens.exe:evil" ($utf8.GetBytes('x')) }
            'device' { Add-ZipEntry $zip "$top/nul.txt" ($utf8.GetBytes('x')) }
            'symlink' { Add-ZipEntry $zip "$top/outside" ($utf8.GetBytes('../../../../')) ([int]0xA1FF0000) }
            'backslash' { }
        }
    }
    finally {
        $zip.Dispose()
    }
    if ($Kind -eq 'backslash') {
        # Windows PowerShell's Compress-Archive writes \ as the separator; the launcher reads it as /.
        Remove-Item $path
        $zip = [IO.Compression.ZipFile]::Open($path, [IO.Compression.ZipArchiveMode]::Create)
        try {
            Add-ZipEntry $zip "$top\unilens.exe" ([IO.File]::ReadAllBytes($fakeExe))
            Add-ZipEntry $zip "$top\version.txt" ($utf8.GetBytes($Version))
        }
        finally {
            $zip.Dispose()
        }
    }
}

# sums SUBFOLDER [plain|star|broken|other]: writes SHA256SUMS for the archives in www\SUBFOLDER.
function New-Sums([string]$Sub, [string]$Form = 'plain') {
    $folder = Join-Path "$T\www" $Sub
    $lines = @()
    foreach ($file in Get-ChildItem $folder -Filter '*.zip' | Sort-Object Name) {
        $digest = (Get-FileHash -Algorithm SHA256 $file.FullName).Hash.ToLowerInvariant()
        switch ($Form) {
            'star' { $lines += "$($digest.ToUpperInvariant()) *$($file.Name)" }
            'broken' {
                $last = if ($digest[63] -eq [char]'0') { '1' } else { '0' }
                $lines += "$($digest.Substring(0, 63))$last  $($file.Name)"
            }
            'other' { $lines += "$digest  $($file.Name -replace '\.zip$', '-other.zip')" }
            default { $lines += "$digest  $($file.Name)" }
        }
    }
    [IO.File]::WriteAllText((Join-Path $folder 'SHA256SUMS'), (($lines -join "`n") + "`n"), $utf8)
}

foreach ($version in '0.1.0', '0.2.0', '0.3.0') {
    New-Archive '.' $version 'good'
    New-Sums "v$version"
}
New-Archive 'slow' '0.1.0' 'good' 1000000
New-Sums 'slow\v0.1.0'
New-Archive 'star' '0.1.0' 'good'
New-Sums 'star\v0.1.0' 'star'
New-Archive 'badsum' '0.1.0' 'good'
New-Sums 'badsum\v0.1.0' 'broken'
New-Archive 'trunc' '0.1.0' 'good' 200000
$truncPath = "$T\www\trunc\v0.1.0\$asset"
$truncBytes = [IO.File]::ReadAllBytes($truncPath)
[IO.File]::WriteAllBytes($truncPath, $truncBytes[0..99999])
New-Sums 'trunc\v0.1.0'
New-Archive 'noline' '0.1.0' 'good'
New-Sums 'noline\v0.1.0' 'other'
foreach ($kind in 'crash', 'wrongversion', 'noexe', 'dotdot', 'absolute', 'second', 'stream', 'device', 'symlink', 'backslash') {
    New-Archive $kind '0.1.0' $kind
    New-Sums "$kind\v0.1.0"
}
New-Item -ItemType Directory -Force "$T\www\none" | Out-Null

function New-Plugin([string]$Name, [string]$Version, [string]$Repository) {
    $folder = "$T\plugins\$Name"
    New-Item -ItemType Directory -Force "$folder\bin", "$folder\.claude-plugin" | Out-Null
    Copy-Item $Launcher "$folder\bin\unilens.exe"
    $json = "{`n  `"name`": `"unilens`",`n  `"version`": `"$Version`",`n"
    if ($Repository) {
        $json += "  `"repository`": `"$Repository`",`n  `"homepage`": `"$Repository`",`n"
    }
    $json += "  `"license`": `"MIT`"`n}`n"
    [IO.File]::WriteAllText("$folder\.claude-plugin\plugin.json", $json, $utf8)
}
New-Plugin 'p010' '0.1.0'
New-Plugin 'p020' '0.2.0'
New-Plugin 'p030' '0.3.0'
New-Plugin 'github' '0.1.0' 'https://github.com/Aleshmandr/unilens'

# A fake build of the user's own, whose `version` prints WORDS.
function New-Stub([string]$Folder, [string]$Words) {
    New-Item -ItemType Directory -Force $Folder | Out-Null
    Copy-Item $fakeExe "$Folder\unilens.exe"
    [IO.File]::WriteAllText("$Folder\version.txt", $Words, $utf8)
}

$serverLog = "$T\server.log"
[IO.File]::WriteAllText($serverLog, '', $utf8)
$serverStart = New-Object System.Diagnostics.ProcessStartInfo
$serverStart.FileName = "$T\tools\server.exe"
$serverStart.Arguments = "`"$T\www`" `"$serverLog`" `"$T\port`""
$serverStart.UseShellExecute = $false
$serverStart.CreateNoWindow = $true
$serverProcess = [Diagnostics.Process]::Start($serverStart)
[void]$background.Add($serverProcess)
for ($i = 0; $i -lt 100 -and -not (Test-Path "$T\port"); $i++) {
    Start-Sleep -Milliseconds 100
}
$port = [IO.File]::ReadAllText("$T\port")
$server = "http://127.0.0.1:$port"
$listener = New-Object System.Net.Sockets.TcpListener([Net.IPAddress]::Loopback, 0)
$listener.Start()
$closedPort = $listener.LocalEndpoint.Port
$listener.Stop()

$init = '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test-launcher","version":"0"}}}'
$initialized = '{"jsonrpc":"2.0","method":"notifications/initialized"}'
$list = '{"jsonrpc":"2.0","id":2,"method":"tools/list"}'
$call = '{"jsonrpc":"2.0","method":"tools/call","params":{"name":"workspace_status","arguments":{}},"id":3}'
$ping = '{"jsonrpc":"2.0","id":"four","method":"ping"}'
$other = '{"jsonrpc":"2.0","id":5,"method":"resources/list"}'
$discover = '{"jsonrpc":"2.0","id":0,"method":"server/discover","params":{}}'

# --- Running the launcher --------------------------------------------------------------------------------------------

$script:passes = 0
$script:failures = 0
$script:caseNumber = 0

# A new scratch environment for one case: a profile, a data folder (with a space), state, and the 0.1.0 plugin copy.
function Begin-Case([string]$Name) {
    $script:caseName = $Name
    $script:caseErrors = @()
    $script:caseNumber++
    $script:c = "$T\c$($script:caseNumber)"
    New-Item -ItemType Directory -Force "$c\home", "$c\empty", "$c\tmp" | Out-Null
    $script:caseHome = "$c\home"
    $script:data = "$c\data with space"
    $script:plugin = "$T\plugins\p010"
    $script:url = $server
    $script:lpath = $stdPath
    $script:mcpTimeout = '25000'
    $script:bin = ''
    $script:extra = @{}
    $script:logMark = Get-LogCount
}

function End-Case {
    Wait-Settled
    if ($script:caseErrors.Count -eq 0) {
        Write-Output "PASS $($script:caseName)"
        $script:passes++
    }
    else {
        Write-Output "FAIL $($script:caseName): $(($script:caseErrors | ForEach-Object { "[$_]" }) -join ' ')"
        $script:failures++
        if ($verbose) {
            foreach ($file in Get-ChildItem $c -File -ErrorAction SilentlyContinue) {
                Write-Output "  --- $($file.FullName)"
                Get-Content $file.FullName | ForEach-Object { Write-Output "  $_" }
            }
            if ($script:data -and (Test-Path -LiteralPath $script:data)) {
                Write-Output "  --- $($script:data)"
                Get-ChildItem -LiteralPath $script:data -Recurse -Force -Depth 2 | ForEach-Object { Write-Output "  $($_.FullName)" }
            }
        }
    }
}

function Check([string]$Description, [bool]$Condition) {
    if (-not $Condition) {
        $script:caseErrors += $Description
    }
}

# How long a run took, for the description of a timing check: one that fails says so.
function Seconds($Result) {
    return [Math]::Round($Result.Elapsed, 1)
}

function ConvertTo-Argument([string]$Text) {
    if ($Text.Length -gt 0 -and $Text.IndexOfAny([char[]]@(' ', "`t", "`n", [char]11, '"')) -lt 0) {
        return $Text
    }
    $line = New-Object System.Text.StringBuilder
    [void]$line.Append('"')
    $backslashes = 0
    foreach ($ch in $Text.ToCharArray()) {
        if ($ch -eq [char]'\') {
            $backslashes++
            continue
        }
        if ($ch -eq [char]'"') {
            [void]$line.Append([char]'\', 2 * $backslashes + 1)
        }
        else {
            [void]$line.Append([char]'\', $backslashes)
        }
        $backslashes = 0
        [void]$line.Append($ch)
    }
    [void]$line.Append([char]'\', 2 * $backslashes)
    [void]$line.Append('"')
    return $line.ToString()
}

# Starts the launcher of the case's plugin in the case's environment. Extra holds more variables; a value of $null
# removes one. INPUT, when given, is sent at once and standard input closed.
function Start-Launcher([string[]]$Arguments, [string]$Program, [byte[]]$InputBytes) {
    if (-not $Program) {
        $Program = "$($script:plugin)\bin\unilens.exe"
    }
    $start = New-Object System.Diagnostics.ProcessStartInfo
    $start.FileName = $Program
    $start.Arguments = (@($Arguments | ForEach-Object { ConvertTo-Argument $_ }) -join ' ')
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.WorkingDirectory = "$c\empty"
    $environment = $start.EnvironmentVariables
    $environment.Clear()
    $values = @{
        SystemRoot = $env:SystemRoot; windir = $env:windir; SystemDrive = $env:SystemDrive; ComSpec = $env:ComSpec
        PATHEXT = $env:PATHEXT; NUMBER_OF_PROCESSORS = $env:NUMBER_OF_PROCESSORS; OS = $env:OS
        PROCESSOR_ARCHITECTURE = $env:PROCESSOR_ARCHITECTURE
        PATH = $script:lpath; TEMP = "$c\tmp"; TMP = "$c\tmp"; USERPROFILE = $script:caseHome; CURL_HOME = $script:caseHome
        UNILENS_HOME = "$c\state"; CLAUDE_PROJECT_DIR = "$c\empty"
    }
    if ($script:data) { $values['CLAUDE_PLUGIN_DATA'] = $script:data }
    if ($script:url) { $values['UNILENS_RELEASE_URL'] = $script:url }
    if ($script:mcpTimeout) { $values['MCP_TIMEOUT'] = $script:mcpTimeout }
    if ($script:bin) { $values['UNILENS_BIN'] = $script:bin }
    foreach ($key in $script:extra.Keys) { $values[$key] = $script:extra[$key] }
    foreach ($key in $values.Keys) {
        if ($null -ne $values[$key]) {
            $environment[$key] = [string]$values[$key]
        }
    }
    $process = [Diagnostics.Process]::Start($start)
    $output = New-Object System.IO.MemoryStream
    $errorOutput = New-Object System.IO.MemoryStream
    $run = [pscustomobject]@{
        Process = $process
        Started = [DateTime]::UtcNow
        Output = $output
        Error = $errorOutput
        OutputTask = $null
        ErrorTask = $process.StandardError.BaseStream.CopyToAsync($errorOutput)
        InputClosed = $false
    }
    if ($null -ne $InputBytes) {
        Send-Input $run $InputBytes
    }
    return $run
}

function Send-Input($Run, [byte[]]$InputBytes) {
    try {
        if ($InputBytes) {
            $Run.Process.StandardInput.BaseStream.Write($InputBytes, 0, $InputBytes.Length)
        }
        $Run.Process.StandardInput.Close()
    }
    catch {
        # It has exited, or the input was closed already.
    }
    $Run.InputClosed = $true
}

# Sends INPUT, closes standard input and waits: the exit code, standard output and error as text, the seconds it ran,
# and whether its output closed with it (no process it started holds the pipe).
function Complete-Launcher($Run, [byte[]]$InputBytes, [int]$TimeoutSeconds = 150) {
    if (-not $Run.OutputTask) {
        $Run.OutputTask = $Run.Process.StandardOutput.BaseStream.CopyToAsync($Run.Output)
    }
    if (-not $Run.InputClosed) {
        Send-Input $Run $InputBytes
    }
    $exited = $Run.Process.WaitForExit($TimeoutSeconds * 1000)
    if (-not $exited) {
        Stop-Tree $Run.Process.Id
        $Run.Process.WaitForExit()
    }
    # From the process's own start and exit, so that waiting for other runs does not count.
    $elapsed = ($Run.Process.ExitTime - $Run.Process.StartTime).TotalSeconds
    $closed = $Run.OutputTask.Wait(5000) -and $Run.ErrorTask.Wait(5000)
    $Run.Process.WaitForExit()
    $bytes = $Run.Output.ToArray()
    return [pscustomobject]@{
        Code = $Run.Process.ExitCode
        Out = $utf8.GetString($bytes)
        OutBytes = $bytes
        Err = $utf8.GetString($Run.Error.ToArray())
        Elapsed = $elapsed
        Closed = $closed
        TimedOut = -not $exited
    }
}

function L([string[]]$Arguments, [string]$InputText, [byte[]]$InputBytes, [string]$Program) {
    $run = Start-Launcher $Arguments $Program
    if ($InputText) {
        $InputBytes = $utf8.GetBytes($InputText)
    }
    $result = Complete-Launcher $run $InputBytes
    Save-Result $result
    return $result
}

$script:saved = 0
function Save-Result($Result) {
    $script:saved++
    [IO.File]::WriteAllText("$c\run$($script:saved).out", $Result.Out, $utf8)
    [IO.File]::WriteAllText("$c\run$($script:saved).err", $Result.Err, $utf8)
}

# Whether OBJECT, from ConvertFrom-Json, has member NAME; strict mode refuses Properties.Name on an empty object.
function Test-Member($Object, [string]$Name) {
    return $null -ne $Object -and $null -ne $Object.PSObject.Properties[$Name]
}

# One summary line per JSON-RPC message, as test-launcher.sh's mcp.py: server, instructions, tools, text, result, error
# or invalid.
function Get-Summary([string]$Text) {
    $lines = @()
    foreach ($raw in ($Text -split "`n")) {
        if ($raw.Length -eq 0) {
            continue
        }
        try {
            $message = $raw | ConvertFrom-Json
            if ($message.jsonrpc -ne '2.0' -or -not (Test-Member $message 'id')) {
                throw 'not a response'
            }
            $id = if ($null -eq $message.id) { 'null' } else { ConvertTo-Json $message.id -Compress }
            $result = if (Test-Member $message 'result') { $message.result } else { $null }
            if ($null -ne $result -and (Test-Member $result 'serverInfo')) {
                $lines += "server $($result.serverInfo.name) $($result.serverInfo.version)"
                $instructions = if ((Test-Member $result 'instructions')) { $result.instructions } else { '' }
                $lines += 'instructions ' + ($instructions -replace "`n", '\n')
            }
            elseif ($null -ne $result -and (Test-Member $result 'tools')) {
                $names = foreach ($tool in $result.tools) {
                    $readOnly = (Test-Member $tool 'annotations') -and $tool.annotations.readOnlyHint
                    $tool.name + $(if ($readOnly) { '(read-only)' } else { '' })
                }
                $lines += 'tools ' + ($names -join ',')
            }
            elseif ($null -ne $result -and (Test-Member $result 'content')) {
                $lines += "text $id " + ($result.content[0].text -replace "`n", '\n')
            }
            elseif ($null -ne $result) {
                $lines += "result $id " + (ConvertTo-Json $result -Compress)
            }
            else {
                $lines += "error $id $($message.error.code) $($message.error.message)"
            }
        }
        catch {
            $lines += "invalid $raw"
        }
    }
    return $lines
}

# mcp MESSAGE...: sends the messages to `unilens mcp`; the summary lines are in .Summary.
function Invoke-Mcp([string[]]$Messages) {
    $result = L @('mcp') -InputText (($Messages -join "`n") + "`n")
    $summary = @(Get-Summary $result.Out)
    $result | Add-Member -NotePropertyName Summary -NotePropertyValue $summary
    [IO.File]::WriteAllText("$c\run$($script:saved).sum", ($summary -join "`n"), $utf8)
    return $result
}

# The next line from READER, or $null at its end or after SECONDS without one.
function Read-Answer($Reader, [int]$Seconds) {
    $task = $Reader.ReadLineAsync()
    if (-not $task.Wait($Seconds * 1000)) {
        return $null
    }
    return $task.Result
}

function Has($Lines, [string]$Text) {
    foreach ($line in @($Lines)) {
        if ($null -ne $line -and ([string]$line).Contains($Text)) {
            return $true
        }
    }
    return $false
}

# The server's log, read while the server may append to it.
function Read-Log {
    $stream = New-Object System.IO.FileStream($serverLog, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
    try {
        $text = (New-Object System.IO.StreamReader($stream, $utf8)).ReadToEnd()
    }
    finally {
        $stream.Dispose()
    }
    return @($text -split "`n" | Where-Object { $_ -ne '' })
}

function Get-LogCount {
    return @(Read-Log).Count
}

# The GETs of PATH since the case began.
function Get-Gets([string]$Path) {
    return @(Read-Log | Select-Object -Skip $script:logMark | Where-Object { $_ -eq "GET $Path" }).Count
}

function Test-NoGets {
    return @(Read-Log | Select-Object -Skip $script:logMark).Count -eq 0
}

function Test-Installed([string]$Data, [string]$Version) {
    return Test-Path -LiteralPath "$Data\builds\unilens-$Version-$rid\.unilens-download"
}

function Get-BuildsCount {
    if (-not (Test-Path -LiteralPath "$($script:data)\builds")) {
        return 0
    }
    return @(Get-ChildItem -LiteralPath "$($script:data)\builds" -Force).Count
}

# No lock, and no temporary, trash or stale-lock folder.
function Test-NoLeftovers {
    if (-not (Test-Path -LiteralPath $script:data)) {
        return $true
    }
    return @(Get-ChildItem -LiteralPath $script:data -Force | Where-Object { $_.Name -match '^(lock|tmp\..*|trash\..*|lock\..*)$' }).Count -eq 0
}

function Test-CleanFailure {
    return (Test-NoLeftovers) -and (Get-BuildsCount) -eq 0
}

function Wait-For([int]$Seconds, [scriptblock]$Condition) {
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    while (-not (& $Condition)) {
        if ([DateTime]::UtcNow -ge $deadline) {
            return $false
        }
        Start-Sleep -Milliseconds 250
    }
    return $true
}

# Wait-For may poll while the launcher is creating the owner file or handing it to the worker.
function Read-WorkerId {
    try {
        $line = [IO.File]::ReadAllText("$data\lock\owner")
        return ($line -split ' ')[0]
    } catch [IO.IOException] {
        # Missing or temporarily locked. The caller still requires the worker and its download within 20 s.
        return ''
    }
}

# Lets a download worker of the case finish before the next case counts requests.
function Wait-Settled {
    if ($script:data) {
        [void](Wait-For 60 { -not (Test-Path -LiteralPath "$($script:data)\lock") })
    }
}

function Start-Sleeper([string]$Program, [int]$Seconds) {
    $start = New-Object System.Diagnostics.ProcessStartInfo
    $start.FileName = $Program
    $start.Arguments = "sleep $Seconds"
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $process = [Diagnostics.Process]::Start($start)
    [void]$background.Add($process)
    return $process
}

function Stop-Tree([int]$ProcessId) {
    # Windows PowerShell 5.1 makes a redirected stderr line a terminating error under 'Stop'; taskkill writes one
    # when the process has exited.
    $ErrorActionPreference = 'Continue'
    & taskkill.exe /T /F /PID $ProcessId 2>&1 | Out-Null
}

function Get-Epoch {
    return [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
}

function Write-Text([string]$Path, [string]$Text) {
    New-Item -ItemType Directory -Force (Split-Path -Parent $Path) | Out-Null
    [IO.File]::WriteAllText($Path, $Text, $utf8)
}

try {

# --- No arguments ----------------------------------------------------------------------------------------------------

Begin-Case 'no arguments: one usage line, exit 0, no lookup, wait or download'
$script:bin = "$T\nowhere\unilens.exe"
New-Item -ItemType Directory -Force "$caseHome\.unilens\bin.old" | Out-Null
$r = L @()
Check 'exit 0' ($r.Code -eq 0)
Check 'one usage line' ($r.Out -match '^usage: unilens <command> \[arguments\]; .*\n$' -and @($r.Out -split "`n").Count -eq 2)
Check 'nothing on stderr' ($r.Err -eq '')
Check "at once, without the install wait (took $(Seconds $r) s)" ($r.Elapsed -lt 5)
Check 'no request' (Test-NoGets)
Check 'no data folder' (-not (Test-Path -LiteralPath $data))
End-Case

# --- The MCP path and the hook ---------------------------------------------------------------------------------------

Begin-Case 'mcp: a first start downloads, verifies and runs the build within the budget'
# The default 8 s, not the 3 s of test-launcher.sh: on Windows on Arm the launcher and the build run as emulated x64,
# and Defender scans every program the install writes and starts, which together take longer than 3 s there.
$script:mcpTimeout = ''
$r = Invoke-Mcp @($init)
Check 'the build answers initialize' (Has $r.Summary 'server fake-unilens 0.1.0')
Check "within the 8 s budget (took $(Seconds $r) s)" ($r.Elapsed -lt 10)
Check 'one GET of SHA256SUMS' ((Get-Gets '/v0.1.0/SHA256SUMS') -eq 1)
Check 'one GET of the archive' ((Get-Gets "/v0.1.0/$asset") -eq 1)
Check 'the build is marked' (Test-Installed $data '0.1.0')
$marker = "$data\builds\unilens-0.1.0-$rid\.unilens-download"
# A file that is not there fails the check rather than the script, as has does in test-launcher.sh.
Check 'the marker records the hash' ((Test-Path -LiteralPath $marker) -and [IO.File]::ReadAllText($marker).Contains('sha256='))
Check 'no lock or temporary folder' (Test-NoLeftovers)
Check 'nothing on stderr' ($r.Err -eq '')
$r = Invoke-Mcp @($init)
Check 'a second start makes no request' ((Get-Gets "/v0.1.0/$asset") -eq 1)
Check 'and runs the build' (Has $r.Summary 'server fake-unilens 0.1.0')
End-Case

Begin-Case 'hook: silent, exit 0, no download and no data folder without a build'
$r = L @('hook', 'claude-post-tool-use') -InputText '{"tool_input":{"file_path":"C:\\x\\A.cs"}}'
Check 'exit 0' ($r.Code -eq 0)
Check 'no output' ($r.Out -eq '' -and $r.Err -eq '')
Check 'no request' (Test-NoGets)
Check 'no data folder' (-not (Test-Path -LiteralPath $data))
End-Case

Begin-Case 'hook: runs the installed build'
[void](L @('launcher', 'fetch'))
$r = L @('hook', 'claude-post-tool-use')
Check 'exit 0' ($r.Code -eq 0)
Check 'the build ran' ($r.Out -eq "fake-hook 0.1.0`n")
Check 'nothing on stderr' ($r.Err -eq '')
End-Case

Begin-Case 'worker: runs when started by hand'
$r = L @('__fetch-worker')
Check 'exit 0' ($r.Code -eq 0)
Check 'no output' ($r.Out -eq '' -and $r.Err -eq '')
Check 'installed' (Test-Installed $data '0.1.0')
Check 'no lock or temporary folder' (Test-NoLeftovers)
End-Case

# --- Failures --------------------------------------------------------------------------------------------------------

# A failed download leaves nothing behind and says why on stderr and in the stand-in.
function Test-Failure([string]$Name, [string]$Url, [string]$Class, [string]$Reason) {
    Begin-Case "failure: $Name"
    $script:url = $Url
    $r = L @('version')
    Check 'exit 127' ($r.Code -eq 127)
    Check "stderr says: $Reason" ($r.Err.Contains($Reason))
    $failure = if (Test-Path -LiteralPath "$data\last-failure") { [IO.File]::ReadAllText("$data\last-failure") } else { '' }
    Check "recorded as $Class" ($failure.Contains(" 0.1.0-$rid $Class "))
    Check 'no lock, temporary folder or build' (Test-CleanFailure)
    $r = Invoke-Mcp @($init, $call)
    Check 'the stand-in answers initialize' (Has $r.Summary 'server unilens 0.1.0')
    Check 'its instructions say why' (Has $r.Summary "could not be installed: $Reason")
    Check 'workspace_status says why' (Has ($r.Summary | Where-Object { $_ -like 'text 3 *' }) $Reason)
    Check 'valid JSON-RPC' (-not (Has $r.Summary 'invalid'))
    Check 'no lock, temporary folder or build afterwards' (Test-CleanFailure)
    $script:standIn = $r
}

Test-Failure 'a SHA256SUMS that does not match' "$server/badsum" 'unusable' `
    'the download did not match the SHA-256 published with release v0.1.0; it was deleted and not run'
$script:logMark = Get-LogCount
[void](L @('version'))
Check 'a second automatic start makes no request (cooldown)' (Test-NoGets)
$r = L @('launcher', 'fetch')
Check 'launcher fetch ignores the cooldown' ((Get-Gets '/badsum/v0.1.0/SHA256SUMS') -eq 1)
Check 'launcher fetch exits 1' ($r.Code -eq 1)
Check 'launcher fetch says why' ($r.Err.Contains('did not match the SHA-256'))
$now = Get-Epoch
Write-Text "$data\last-failure" "$($now - 3700) 0.1.0-$rid unusable old reason`n"
$script:logMark = Get-LogCount
[void](L @('version'))
Check 'the cooldown ends after an hour' ((Get-Gets '/badsum/v0.1.0/SHA256SUMS') -eq 1)
Write-Text "$data\last-failure" "$now 0.0.9-$rid unusable other version`n"
$script:logMark = Get-LogCount
[void](L @('version'))
Check 'a failure of another version sets no cooldown' ((Get-Gets '/badsum/v0.1.0/SHA256SUMS') -eq 1)
End-Case

Test-Failure 'a truncated archive' "$server/trunc" 'unusable' "could not unpack $asset"
End-Case
Test-Failure 'no build for this platform' "$server/noline" 'unusable' "release v0.1.0 has no build for $rid"
Check 'the stand-in proposes a build of their own' (Has $script:standIn.Summary "A build of one's own runs instead: ``scripts/install.ps1`` in the Unilens repository makes one.")
End-Case
Test-Failure 'a build that does not run' "$server/crash" 'unusable' 'the build does not run on this computer (exit code 3)'
End-Case
Test-Failure 'a build of another version' "$server/wrongversion" 'unusable' 'the build reports version 9.9.9, not 0.1.0'
End-Case
Test-Failure 'an archive without the executable' "$server/noexe" 'unusable' `
    "could not unpack ${asset}: it holds no executable unilens-0.1.0-$rid/unilens.exe"
End-Case
Test-Failure 'an archive with a .. path' "$server/dotdot" 'unusable' `
    "could not unpack ${asset}: it holds more than the folder unilens-0.1.0-$rid"
Check 'nothing written above the data folder' (-not (Test-Path "$c\evil-dotdot") -and -not (Test-Path "$T\evil-dotdot"))
End-Case
Test-Failure 'an archive with an absolute path' "$server/absolute" 'unusable' `
    "could not unpack ${asset}: it holds more than the folder unilens-0.1.0-$rid"
Check 'nothing written at the absolute path' (-not (Test-Path "$T\evil-absolute"))
End-Case
Test-Failure 'an archive with a second top folder' "$server/second" 'unusable' `
    "could not unpack ${asset}: it holds more than the folder unilens-0.1.0-$rid"
End-Case
Test-Failure 'an archive with an alternate data stream name' "$server/stream" 'unusable' `
    "could not unpack ${asset}: it holds more than the folder unilens-0.1.0-$rid"
End-Case
Test-Failure 'an archive with a device name' "$server/device" 'unusable' `
    "could not unpack ${asset}: it holds more than the folder unilens-0.1.0-$rid"
End-Case
Test-Failure 'an archive with a symbolic link' "$server/symlink" 'unusable' `
    "could not unpack ${asset}: it holds more than the folder unilens-0.1.0-$rid of plain files"
End-Case
Test-Failure 'connection refused' "http://127.0.0.1:$closedPort" 'network' "could not connect to 127.0.0.1:$closedPort"
End-Case
Test-Failure 'a version that is not published' "$server/none" 'network' `
    "Unilens 0.1.0 is not published at $server/none/v0.1.0/SHA256SUMS yet"
$script:logMark = Get-LogCount
[void](L @('version'))
Check 'a network failure sets no cooldown' ((Get-Gets '/none/v0.1.0/SHA256SUMS') -eq 1)
End-Case

Begin-Case 'archive: \ as the separator, as Windows PowerShell writes it, installs'
$script:url = "$server/backslash"
$r = L @('version')
Check 'installed and run' ($r.Out -eq "0.1.0`n")
End-Case

Begin-Case 'release URL: anything but https, file and http to this computer is refused without a request'
foreach ($refused in 'http://example.com', "http://127.0.0.1.example.com:$port", "http://localhost@127.0.0.1:$port",
    "http://127.0.0.1:$port@example.com", 'ftp://127.0.0.1/', 'http://127.0.0.1:x', 'HTTPS://example.com') {
    $script:url = $refused
    $r = L @('version')
    Check "${refused}: exit 127" ($r.Code -eq 127)
    Check "${refused}: says so" ($r.Err.Contains('UNILENS_RELEASE_URL must start with https://, file://, or http:// to this computer'))
}
Check 'no request' (Test-NoGets)
Check 'no data folder' (-not (Test-Path -LiteralPath $data))
foreach ($accepted in "http://localhost:$closedPort", "http://[::1]:$closedPort/", 'https://mirror.example/releases') {
    $script:url = $accepted
    $r = L @('launcher')
    Check "${accepted}: accepted" ($r.Out.Contains("release: $($accepted.TrimEnd('/'))/v0.1.0/$asset"))
}
End-Case

Begin-Case 'release URL: a file:// folder and SHA256SUMS lines in binary-mode form install'
$script:url = 'file:///' + "$T\www".Replace('\', '/')
$r = L @('version')
Check 'file:// installs' ($r.Out -eq "0.1.0`n")
$script:data = "$c\data two"
$script:url = "$server/star"
$r = L @('version')
Check '*name lines with upper-case hex install' ($r.Out -eq "0.1.0`n")
New-Item -ItemType Directory -Force "$c\www with space" | Out-Null
Copy-Item -Recurse "$T\www\v0.1.0" "$c\www with space\"
$script:data = "$c\data three"
$script:url = 'file:///' + "$c\www with space".Replace('\', '/')
$r = L @('version')
Check 'a file:// folder with a space in its path installs' ($r.Out -eq "0.1.0`n")
$script:data = "$c\data four"
$script:url = 'file:///' + "$c\missing".Replace('\', '/')
$r = L @('version')
Check 'a missing file:// folder says so' ($r.Err.Contains(' ago: cannot read /'))
End-Case

Begin-Case 'release URL: a redirect to anything but https:// is refused'
$script:url = "$server/redirect-http"
$r = L @('version')
Check 'exit 127' ($r.Code -eq 127)
Check 'says so' ($r.Err.Contains("127.0.0.1:$port redirected the download to an address that is not https://"))
Check 'the redirect is not followed' ((Get-Gets '/v0.1.0/SHA256SUMS') -eq 0)
Check 'no lock, temporary folder or build' (Test-CleanFailure)
End-Case

Begin-Case 'release URL: a user name and password in it reach no message'
$script:url = "https://deploy:s3cr3t@127.0.0.1:$closedPort/unilens"
$r = L @('version')
Check 'says why without them' ($r.Err.Contains("could not connect to 127.0.0.1:$closedPort"))
Check 'not on stderr' (-not $r.Err.Contains('s3cr3t'))
$failure = if (Test-Path -LiteralPath "$data\last-failure") { [IO.File]::ReadAllText("$data\last-failure") } else { '' }
Check 'not in last-failure' (-not $failure.Contains('s3cr3t'))
$r = L @('launcher')
Check 'launcher shows the URL without them' ($r.Out.Contains("release: https://127.0.0.1:$closedPort/unilens/v0.1.0/$asset"))
Check 'nor anywhere else in launcher' (-not $r.Out.Contains('s3cr3t'))
$r = Invoke-Mcp @($init, $call)
Check 'nor in the stand-in' (-not $r.Out.Contains('s3cr3t'))
End-Case

# --- A slow download and the stand-in --------------------------------------------------------------------------------

Begin-Case 'stand-in: a slow download gives the downloading stand-in after 8 s, then the build'
$script:url = "$server/slow"
$script:mcpTimeout = ''
$run = Start-Launcher @('mcp')
$reader = New-Object System.IO.StreamReader($run.Process.StandardOutput.BaseStream, $utf8)
$writer = New-Object System.IO.StreamWriter($run.Process.StandardInput.BaseStream, $utf8)
$writer.NewLine = "`n"
foreach ($message in $init, $initialized, $list, $call, $ping, $other, $discover, '[{"jsonrpc":"2.0","id":8,"method":"ping"}]') {
    $writer.WriteLine($message)
}
$writer.Flush()
$answers = @()
$first = Read-Answer $reader 30
$answered = ([DateTime]::UtcNow - $run.Started).TotalSeconds
if ($null -ne $first) {
    $answers += $first
    for ($i = 0; $i -lt 6; $i++) {
        $answer = Read-Answer $reader 10
        if ($null -eq $answer) {
            break
        }
        $answers += $answer
    }
}
if ($answers.Count -eq 7) {
    [void](Wait-For 90 { Test-Installed $data '0.1.0' })
    $writer.WriteLine($call)
    $writer.Flush()
    $answer = Read-Answer $reader 10
    if ($null -ne $answer) {
        $answers += $answer
    }
}
else {
    # A missing answer: stop it rather than wait for the line forever.
    Stop-Tree $run.Process.Id
}
try {
    $writer.Close()
}
catch {
    # It was stopped above.
}
$run.InputClosed = $true
$run.OutputTask = $run.Process.StandardOutput.BaseStream.CopyToAsync($run.Output)
$r = Complete-Launcher $run
$summary = @(Get-Summary ($answers -join "`n"))
[IO.File]::WriteAllText("$c\slow.sum", ($summary -join "`n"), $utf8)
Check 'answers after the default 8 s budget' ($answered -ge 7 -and $answered -le 11)
Check 'serves as the stand-in' (Has $summary 'server unilens 0.1.0')
Check 'the instructions say it is downloading' (Has $summary "is downloading its build (version 0.1.0 for $label, about 40 MB) and has no code tools")
Check 'tools/list has workspace_status' (Has $summary 'tools workspace_status(read-only)')
Check 'workspace_status reports the progress' (Has $summary 'text 3 Unilens 0.1.0 is still downloading (')
Check 'ping' (Has $summary 'result "four" {}')
Check 'other requests get -32601' (Has $summary 'error 5 -32601 Unilens is not available')
Check 'server/discover gets -32601' (Has $summary 'error 0 -32601 Unilens is not available')
Check 'a batch gets -32600' (Has $summary 'error null -32600 Unilens does not answer batches')
Check 'workspace_status later says it is downloaded' (Has $summary 'text 3 Unilens 0.1.0 has been downloaded. Tell the user once to run /mcp and reconnect plugin:unilens:unilens')
Check 'no answer to the notification' ($summary.Count -eq 9)
Check 'valid JSON-RPC' (-not (Has $summary 'invalid'))
Check 'stderr says it is downloading' ($r.Err.Contains('unilens: Unilens 0.1.0 is still downloading'))
Check 'one GET of the archive' ((Get-Gets "/slow/v0.1.0/$asset") -eq 1)
$r = Invoke-Mcp @($init)
Check 'the next start runs the build' (Has $r.Summary 'server fake-unilens 0.1.0')
End-Case

Begin-Case 'stand-in: its output closes with it while the detached worker downloads on'
$script:url = "$server/slow"
$script:mcpTimeout = '23000'
$r = Invoke-Mcp @($init)
Check 'the downloading stand-in' (Has $r.Summary 'is downloading its build')
Check 'its output closed when it exited' ($r.Closed)
Check "within the 1 s budget (took $(Seconds $r) s)" ($r.Elapsed -lt 4)
Check 'while the download goes on' (Test-Path -LiteralPath "$data\lock")
Check 'which installs the build' (Wait-For 60 { Test-Installed $data '0.1.0' })
End-Case

Begin-Case 'stand-in: JSON-escapes every interpolated string, and non-ASCII text stays UTF-8'
$cyrillic = [string]([char]0x041F) + [char]0x0430 + [char]0x043F + [char]0x043A + [char]0x0430
$script:bin = "C:\no\such `"quoted`" back\slash`ttab`nnext line $cyrillic"
$r = Invoke-Mcp @($init, $call, $ping, $other)
Check 'valid JSON-RPC' (-not (Has $r.Summary 'invalid'))
Check 'one answer per request' ($r.Summary.Count -eq 5)
Check 'the problem is in the instructions' (Has $r.Summary "UNILENS_BIN is C:\no\such `"quoted`" back\slash tab\nnext line $cyrillic")
Check 'and in workspace_status' (Has $r.Summary 'text 3 Unilens is not available in this session: UNILENS_BIN is')
Check 'stderr is UTF-8 too' ($r.Err.Contains($cyrillic))
Check 'no byte order mark' ($r.OutBytes[0] -eq [byte][char]'{')
Check 'no carriage return' ($r.OutBytes -notcontains 13)
End-Case

Begin-Case 'stand-in: answers with the id of the request, also an escaped or negative one, and a batch with one error'
$script:extra = @{ UNILENS_DOWNLOAD = '0' }
$nested = '{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"workspace_status","arguments":{"id":"x"}}}'
$escaped = '{"jsonrpc":"2.0","id":"a\"b","method":"ping"}'
$negative = '{"jsonrpc":"2.0","id":-6,"method":"ping"}'
$batch = '[{"jsonrpc":"2.0","id":8,"method":"ping"},{"jsonrpc":"2.0","id":9,"method":"tools/list"}]'
$crlf = '{"jsonrpc":"2.0","id":10,"method":"ping"}' + "`r"
$r = Invoke-Mcp @($nested, $escaped, $negative, $batch, $crlf)
Check 'valid JSON-RPC' (-not (Has $r.Summary 'invalid'))
Check 'one answer per line' ($r.Summary.Count -eq 5)
Check 'an id inside the arguments is not the request id' (Has $r.Summary 'text 7 Unilens is not available')
Check 'an escaped string id' (Has $r.Summary 'result "a\"b" {}')
Check 'a negative id' (Has $r.Summary 'result -6 {}')
Check 'a batch gets one error' (Has $r.Summary 'error null -32600 Unilens does not answer batches')
Check 'a line with \r\n' (Has $r.Summary 'result 10 {}')
End-Case

# --- Concurrency -----------------------------------------------------------------------------------------------------

Begin-Case 'concurrency: 10 simultaneous starts make one download'
$script:url = "$server/slow"
$script:mcpTimeout = '24000'
$runs = @(1..10 | ForEach-Object { Start-Launcher @('mcp') -InputBytes ($utf8.GetBytes("$init`n")) })
$results = @($runs | ForEach-Object { Complete-Launcher $_ })
[void](Wait-For 90 { Test-Installed $data '0.1.0' })
Wait-Settled
$answeredCount = @($results | Where-Object { (Get-Summary $_.Out) -match '^server (fake-unilens|unilens) 0\.1\.0$' }).Count
Check 'every start answers initialize' ($answeredCount -eq 10)
Check 'exactly one GET of the archive' ((Get-Gets "/slow/v0.1.0/$asset") -eq 1)
Check 'one build' ((Get-BuildsCount) -eq 1)
Check 'no lock or temporary folder' (Test-NoLeftovers)
End-Case

# --- Locks -----------------------------------------------------------------------------------------------------------

Begin-Case 'lock: a live owner makes others wait; its death lets a waiting command take over'
New-Item -ItemType Directory -Force "$data\lock" | Out-Null
$holder = Start-Sleeper $fakeExe 120
Write-Text "$data\lock\owner" "$($holder.Id) $(Get-Epoch)`n"
$script:mcpTimeout = '23000'
$r = Invoke-Mcp @($init, $call)
Check 'mcp gives the downloading stand-in' (Has $r.Summary 'is downloading its build')
Check 'workspace_status says downloading' (Has $r.Summary 'Unilens 0.1.0 is still downloading (0 MB of about 40 MB)')
Check 'no request' (Test-NoGets)
$waiter = Start-Launcher @('version')
Start-Sleep -Seconds 3
Check 'version waits for the owner' (-not $waiter.Process.HasExited)
Stop-Tree $holder.Id
$r = Complete-Launcher $waiter
Check 'version then runs the build' ($r.Out -eq "0.1.0`n")
Check 'one GET of the archive' ((Get-Gets "/v0.1.0/$asset") -eq 1)
End-Case

Begin-Case 'lock: a dead owner, its id taken by a younger process, an owner line older than 30 min, and an old lock without owner are broken'
$dead = Start-Sleeper $fakeExe 0
$dead.WaitForExit()
New-Item -ItemType Directory -Force "$data\lock" | Out-Null
Write-Text "$data\lock\owner" "$($dead.Id) $(Get-Epoch)`n"
$r = L @('version')
Check 'dead owner: installs' ($r.Out -eq "0.1.0`n")
# Windows gives a dead owner's id to new processes within minutes: one created after the owner line is not its owner.
$script:data = "$c\data reused"
New-Item -ItemType Directory -Force "$data\lock" | Out-Null
$younger = Start-Sleeper $fakeExe 120
Write-Text "$data\lock\owner" "$($younger.Id) $((Get-Epoch) - 60)`n"
$r = L @('version')
Check 'owner id taken by a younger process: installs' ($r.Out -eq "0.1.0`n")
Stop-Tree $younger.Id
$script:data = "$c\data old"
New-Item -ItemType Directory -Force "$data\lock" | Out-Null
$old = Start-Sleeper $fakeExe 120
Write-Text "$data\lock\owner" "$($old.Id) $((Get-Epoch) - 3600)`n"
$r = L @('version')
Check 'old owner line: installs' ($r.Out -eq "0.1.0`n")
Stop-Tree $old.Id
$script:data = "$c\data ownerless"
New-Item -ItemType Directory -Force "$data\lock" | Out-Null
(Get-Item -LiteralPath "$data\lock").LastWriteTime = [DateTime]'2001-01-01'
$r = L @('version')
Check 'old lock without owner: installs' ($r.Out -eq "0.1.0`n")
End-Case

Begin-Case 'lock: a fresh lock without owner is left alone'
New-Item -ItemType Directory -Force "$data\lock" | Out-Null
$script:mcpTimeout = '22000'
$r = Invoke-Mcp @($init, $call)
Check 'mcp gives the downloading stand-in at once' (Has $r.Summary 'is downloading its build')
Check "without waiting, as MCP_TIMEOUT 22000 leaves none (took $(Seconds $r) s)" ($r.Elapsed -lt 3)
Check 'no request' (Test-NoGets)
Check 'the lock stays' (Test-Path -LiteralPath "$data\lock")
$r = L @('launcher')
Check 'launcher says downloading' ($r.Out.Contains('state: downloading (0 MB so far)'))
Remove-Item -LiteralPath "$data\lock" -Recurse -Force
End-Case

Begin-Case 'lock: waiting commands take over from a killed worker, download once more and all run the build'
$script:url = "$server/slow"
$runs = @(1..6 | ForEach-Object { Start-Launcher @('version') })
$worker = $null
[void](Wait-For 20 {
    $candidate = Read-WorkerId
    if ($candidate -and (Test-Path -LiteralPath "$data\tmp.$candidate\$asset")) {
        $script:worker = [int]$candidate
        return $true
    }
    return $false
})
if ($script:worker) {
    # Its curl would go on downloading on its own.
    $curls = @(Get-CimInstance Win32_Process -Filter "ParentProcessId = $($script:worker)" -ErrorAction SilentlyContinue)
    Stop-Process -Id $script:worker -Force -ErrorAction SilentlyContinue
    foreach ($curl in $curls) {
        Stop-Process -Id $curl.ProcessId -Force -ErrorAction SilentlyContinue
    }
}
$results = @($runs | ForEach-Object { Complete-Launcher $_ })
$ran = @($results | Where-Object { $_.Code -eq 0 -and $_.Out -eq "0.1.0`n" }).Count
Check 'a worker was killed while it downloaded' ($null -ne $script:worker)
Check 'every waiting command runs the build' ($ran -eq 6)
Check 'two GETs of the archive: the killed one and one more' ((Get-Gets "/slow/v0.1.0/$asset") -eq 2)
Wait-Settled
Check 'no lock or temporary folder' (Test-NoLeftovers)
$script:worker = $null
End-Case

Begin-Case 'worker: outlives a kill of the process tree of the command that started it, and holds no file of the plugin'
# A plugin copy of the case's own, which Claude Code would replace with another version while the download runs.
$script:plugin = "$c\plugin"
New-Item -ItemType Directory -Force $script:plugin | Out-Null
Copy-Item -Recurse "$T\plugins\p010\*" $script:plugin
$script:url = "$server/slow"
$run = Start-Launcher @('version')
$script:worker = $null
[void](Wait-For 20 {
    $candidate = Read-WorkerId
    if ($candidate -and $candidate -ne [string]$run.Process.Id -and (Test-Path -LiteralPath "$data\tmp.$candidate\$asset")) {
        $script:worker = [int]$candidate
        return $true
    }
    return $false
})
$image = if ($script:worker) { (Get-CimInstance Win32_Process -Filter "ProcessId = $($script:worker)").ExecutablePath } else { '' }
Stop-Tree $run.Process.Id
$r = Complete-Launcher $run
Check 'the command was stopped' ($r.Out -eq '')
Check 'a worker downloads' ($null -ne $script:worker)
Check 'the worker runs from the copy of the launcher in the data folder' ($image -eq "$data\launcher\unilens.exe")
Check 'the copy is this launcher' ((Get-FileHash -LiteralPath "$data\launcher\unilens.exe").Hash -eq (Get-FileHash -LiteralPath $Launcher).Hash)
$renamed = $true
try {
    Rename-Item -LiteralPath $script:plugin -NewName 'plugin-replaced' -ErrorAction Stop
}
catch {
    $renamed = $false
}
Check 'the plugin folder can be replaced while the download runs' $renamed
Check 'the download goes on and installs the build' (Wait-For 60 { Test-Installed $data '0.1.0' })
Check 'one GET of the archive' ((Get-Gets "/slow/v0.1.0/$asset") -eq 1)
Wait-Settled
Check 'no lock or temporary folder' (Test-NoLeftovers)
$script:worker = $null
End-Case

Begin-Case 'worker: a copy in the data folder that runs stays, and the plugin folder runs the worker; an unused one is replaced'
New-Item -ItemType Directory -Force "$data\launcher" | Out-Null
Copy-Item $fakeExe "$data\launcher\unilens.exe"
$user = Start-Sleeper "$data\launcher\unilens.exe" 120
$r = L @('version')
Check 'the build is installed and runs' ($r.Code -eq 0 -and $r.Out -eq "0.1.0`n")
Check 'the copy in use stays' ((Get-FileHash -LiteralPath "$data\launcher\unilens.exe").Hash -eq (Get-FileHash -LiteralPath $fakeExe).Hash)
Stop-Tree $user.Id
$user.WaitForExit()
Remove-Item -LiteralPath "$data\builds" -Recurse -Force
$r = L @('version')
Check 'installed again' ($r.Code -eq 0 -and $r.Out -eq "0.1.0`n")
Check 'the copy is now this launcher' ((Get-FileHash -LiteralPath "$data\launcher\unilens.exe").Hash -eq (Get-FileHash -LiteralPath $Launcher).Hash)
Wait-Settled
Check 'no lock, temporary file or folder' (Test-NoLeftovers)
End-Case

Begin-Case 'worker: one that cannot start is reported at once, and leaves no lock behind'
# A job without breakaway that allows jobrun and the command, or also the starter: either the starter or the worker
# cannot start.
foreach ($limit in 2, 3) {
    $run = Start-Launcher @([string]$limit, "$($script:plugin)\bin\unilens.exe", 'version') -Program "$T\tools\jobrun.exe"
    $r = Complete-Launcher $run
    Save-Result $r
    Check "limit ${limit}: exit 127" ($r.Code -eq 127)
    Check "limit ${limit}: at once, not after the 100 s wait (took $(Seconds $r) s)" ($r.Elapsed -lt 10)
    Check "limit ${limit}: says why" ($r.Err -match '^unilens: cannot start the download: .*\(error \d+\)')
    Check "limit ${limit}: no lock" (Test-NoLeftovers)
}
Check 'no request' (Test-NoGets)
End-Case

# --- Upgrade, fallback and cleanup -----------------------------------------------------------------------------------

Begin-Case 'upgrade: the previous build runs until the new one is installed; cleanup keeps two and any build in use'
$r = L @('launcher', 'fetch')
Check 'launcher fetch installs 0.1.0 and exits 0' ($r.Code -eq 0)
$script:plugin = "$T\plugins\p020"
$script:url = "$server/none"
$r = L @('version')
Check '0.2.0 not served: 0.1.0 runs' ($r.Out -eq "0.1.0`n")
Check 'with a note on stderr' ($r.Err.Contains('unilens: running Unilens 0.1.0 until Unilens 0.2.0 is installed'))
$r = L @('launcher')
Check 'launcher names the previous build' ($r.Out.Contains('source: previous release build'))
$script:extra = @{ UNILENS_DOWNLOAD = '0' }
$r = L @('version')
Check 'downloads off: 0.1.0 runs' ($r.Out -eq "0.1.0`n")
Check 'with a note that says why 0.2.0 does not come' ($r.Err.Contains('unilens: running Unilens 0.1.0; Unilens 0.2.0 is not downloaded, because UNILENS_DOWNLOAD=0'))
$r = L @('launcher')
Check 'launcher says so' ($r.Out.Contains('problem: downloads are turned off (UNILENS_DOWNLOAD=0), so Unilens 0.2.0 is not downloaded'))
$script:extra = @{}
$r = Invoke-Mcp @($init)
Check 'mcp runs it too' (Has $r.Summary 'server fake-unilens 0.1.0')
$r = L @('hook', 'claude-post-tool-use')
Check 'the hook runs it without a note' ($r.Code -eq 0 -and $r.Out -eq "fake-hook 0.1.0`n" -and $r.Err -eq '')
$script:url = $server
# With an older build to fall back on, `version` waits only as long as mcp; an antivirus scan of the new build can take
# longer than the 3 s of MCP_TIMEOUT=25000.
$script:mcpTimeout = '60000'
$r = L @('version')
Check '0.2.0 served: installed and run' ($r.Out -eq "0.2.0`n")
Check '0.1.0 kept' (Test-Installed $data '0.1.0')
$script:plugin = "$T\plugins\p030"
$user = Start-Sleeper "$data\builds\unilens-0.1.0-$rid\unilens.exe" 120
$r = L @('version')
Check '0.3.0 installed and run' ($r.Out -eq "0.3.0`n")
Check '0.2.0 kept as the fallback' (Test-Installed $data '0.2.0')
Check '0.1.0 kept while a process runs from it' (Test-Installed $data '0.1.0')
Stop-Tree $user.Id
$user.WaitForExit()
Remove-Item -LiteralPath "$data\builds\unilens-0.3.0-$rid" -Recurse -Force -ErrorAction SilentlyContinue
$r = L @('version')
Check '0.3.0 reinstalled' ($r.Out -eq "0.3.0`n")
Check '0.1.0 removed once unused' (-not (Test-Path -LiteralPath "$data\builds\unilens-0.1.0-$rid"))
Check '0.2.0 kept' (Test-Installed $data '0.2.0')
Check 'no trash or temporary folder' (Test-NoLeftovers)
$script:mcpTimeout = '25000'
$script:plugin = "$T\plugins\p010"
$script:url = "$server/none"
$r = L @('version')
Check 'back at 0.1.0: the newest other build, 0.3.0, runs' ($r.Out -eq "0.3.0`n")
Check 'with a note on stderr' ($r.Err.Contains('unilens: running Unilens 0.3.0 until Unilens 0.1.0 is installed'))
End-Case

# --- Precedence ------------------------------------------------------------------------------------------------------

Begin-Case 'precedence: %USERPROFILE%\.unilens\bin, PATH and UNILENS_BIN come first and never download'
New-Stub "$caseHome\.unilens\bin" 'home-stub'
$r = L @('version')
Check 'the build in %USERPROFILE%\.unilens\bin runs' ($r.Out -eq "home-stub`n")
$r = L @('launcher')
Check 'launcher names it' ($r.Out.Contains('source: %USERPROFILE%\.unilens\bin'))
$r = L @('launcher', 'fetch')
Check 'launcher fetch exits 2 with a build of your own' ($r.Code -eq 2)
Check 'and says so' ($r.Err.Contains('unilens: a build of your own runs here (%USERPROFILE%\.unilens\bin: '))
New-Stub "$c\pathbin" 'path-stub'
$script:lpath = "$c\pathbin;$stdPath"
$r = L @('version')
Check 'the build in %USERPROFILE%\.unilens\bin goes before PATH' ($r.Out -eq "home-stub`n")
Remove-Item -LiteralPath "$caseHome\.unilens" -Recurse -Force
$r = L @('version')
Check 'PATH runs' ($r.Out -eq "path-stub`n")
$r = L @('launcher')
Check 'launcher names PATH' ($r.Out.Contains('source: PATH'))
New-Stub "$c\own" 'own-stub'
$script:bin = "$c\own\unilens.exe"
$r = L @('version')
Check 'UNILENS_BIN runs first' ($r.Out -eq "own-stub`n")
$r = L @('launcher')
Check 'launcher names UNILENS_BIN' ($r.Out.Contains('source: UNILENS_BIN'))
$script:bin = "$c\nonexistent\unilens.exe"
$r = L @('version')
Check 'UNILENS_BIN nonexistent: exit 127' ($r.Code -eq 127)
Check 'and says so' ($r.Err.Contains("unilens: UNILENS_BIN is $c\nonexistent\unilens.exe, which is not the unilens executable"))
$r = Invoke-Mcp @($init)
Check 'the stand-in says so' (Has $r.Summary 'which is not the unilens executable (unilens.exe). This matters only')
$r = L @('hook', 'claude-post-tool-use')
Check 'the hook stays silent' ($r.Code -eq 0 -and $r.Out -eq '' -and $r.Err -eq '')
Check 'no request' (Test-NoGets)
Check 'no data folder' (-not (Test-Path -LiteralPath $data))
End-Case

Begin-Case 'precedence: UNILENS_USE_RELEASE=1 and UNILENS_LAUNCHER skip the own builds; no launcher copy runs from PATH'
New-Stub "$caseHome\.unilens\bin" 'home-stub'
New-Stub "$c\pathbin" 'path-stub'
$script:lpath = "$c\pathbin;$stdPath"
$script:extra = @{ UNILENS_USE_RELEASE = '1' }
$r = L @('version')
Check 'UNILENS_USE_RELEASE=1 takes the release path' ($r.Out -eq "0.1.0`n")
$r = L @('launcher', 'fetch')
Check 'launcher fetch applies with UNILENS_USE_RELEASE=1' ($r.Code -eq 0)
Remove-Item -LiteralPath "$caseHome\.unilens" -Recurse -Force
$script:extra = @{ UNILENS_LAUNCHER = '1' }
$r = L @('version')
Check 'UNILENS_LAUNCHER skips PATH' ($r.Out -eq "0.1.0`n")
$script:extra = @{}
$script:lpath = "$($script:plugin)\bin;$stdPath"
$r = L @('version')
Check 'the launcher never runs itself from PATH' ($r.Out -eq "0.1.0`n")
$script:lpath = "$T\plugins\p020\bin;$stdPath"
$r = L @('version')
Check 'nor another copy, of another version' ($r.Out -eq "0.1.0`n")
$r = L @('launcher')
Check 'launcher names the release build' ($r.Out.Contains('source: release build'))
End-Case

Begin-Case 'precedence: an incomplete %USERPROFILE%\.unilens\bin waits 10 s, mcp as long as for a download, and never downloads'
$script:caseHome = "$c\empty-bin"
New-Item -ItemType Directory -Force "$caseHome\.unilens\bin" | Out-Null
$script:mcpTimeout = ''
$first = Start-Launcher @('mcp') -InputBytes ($utf8.GetBytes("$init`n"))
$script:caseHome = "$c\both"
New-Item -ItemType Directory -Force "$caseHome\.unilens\bin", "$caseHome\.unilens\bin.old" | Out-Null
$script:mcpTimeout = '10000'
$second = Start-Launcher @('mcp') -InputBytes ($utf8.GetBytes("$init`n"))
$script:mcpTimeout = ''
$script:caseHome = "$c\old-only"
New-Item -ItemType Directory -Force "$caseHome\.unilens\bin.old" | Out-Null
$third = Start-Launcher @('version')
$script:caseHome = "$c\swapping"
New-Item -ItemType Directory -Force "$caseHome\.unilens\bin.old" | Out-Null
New-Stub "$caseHome\.unilens\bin" 'new-build'
$fourth = Start-Launcher @('version')
Start-Sleep -Seconds 2
Write-Text "$caseHome\.unilens\bin\.unilens-install" ''
$r1 = Complete-Launcher $first
$r2 = Complete-Launcher $second
$r3 = Complete-Launcher $third
$r4 = Complete-Launcher $fourth
$s1 = @(Get-Summary $r1.Out)
$s2 = @(Get-Summary $r2.Out)
Check "an empty bin: mcp gives the stand-in after its 8 s budget (took $(Seconds $r1) s)" ($r1.Elapsed -ge 7 -and $r1.Elapsed -le 11)
Check 'it says so' (Has $s1 'not available in this session: %USERPROFILE%\.unilens\bin holds no complete Unilens build; rerun scripts/install.ps1')
Check "MCP_TIMEOUT 10000 leaves mcp no time to wait (took $(Seconds $r2) s)" ($r2.Elapsed -lt 3)
Check 'it names both folders' (Has $s2 '%USERPROFILE%\.unilens\bin holds no complete Unilens build, and %USERPROFILE%\.unilens\bin.old is left from an unfinished scripts/install.ps1')
Check "only bin.old: exit 127 after about 10 s (took $(Seconds $r3) s)" ($r3.Elapsed -ge 9 -and $r3.Elapsed -le 13)
Check 'with exit 127' ($r3.Code -eq 127)
Check 'it names bin.old' ($r3.Err.Contains('unilens: %USERPROFILE%\.unilens\bin.old is left from an unfinished scripts/install.ps1'))
Check 'a swap that completes: the new build runs' ($r4.Out -eq "new-build`n")
Check "as soon as its marker is written (took $(Seconds $r4) s)" ($r4.Elapsed -ge 1 -and $r4.Elapsed -le 5)
Check 'no request' (Test-NoGets)
Check 'no data folder' (-not (Test-Path -LiteralPath $data))
End-Case

Begin-Case 'precedence: UNILENS_DOWNLOAD=0 never downloads'
$script:extra = @{ UNILENS_DOWNLOAD = '0' }
$r = Invoke-Mcp @($init, $call)
Check 'the stand-in says downloads are off' (Has $r.Summary 'not available in this session: downloads are turned off (UNILENS_DOWNLOAD=0); set UNILENS_BIN or build with scripts/install.ps1')
Check 'and does not ask Claude to tell the user, who chose it' (-not (Has $r.Summary 'tell the user'))
$r = L @('launcher', 'fetch')
Check 'launcher fetch exits 2' ($r.Code -eq 2)
Check 'no request' (Test-NoGets)
$script:extra = @{}
[void](L @('launcher', 'fetch'))
$script:extra = @{ UNILENS_DOWNLOAD = '0' }
$r = L @('version')
Check 'an installed build still runs' ($r.Out -eq "0.1.0`n")
End-Case

# --- The data folder -------------------------------------------------------------------------------------------------

Begin-Case 'data folder: derived from a plugin cache path when CLAUDE_PLUGIN_DATA is unset (Claude''s Bash tool)'
New-Item -ItemType Directory -Force "$c\claude\plugins\cache\unilens\unilens" | Out-Null
Copy-Item -Recurse "$T\plugins\p010" "$c\claude\plugins\cache\unilens\unilens\0.1.0"
$script:plugin = "$c\claude\plugins\cache\unilens\unilens\0.1.0"
$script:data = ''
$r = L @('launcher')
Check 'launcher names the derived folder' ($r.Out.Contains("data: $c\claude\plugins\data\unilens-unilens"))
$r = L @('version')
Check 'installs there' (Test-Installed "$c\claude\plugins\data\unilens-unilens" '0.1.0')
Check 'and runs' ($r.Out -eq "0.1.0`n")
New-Item -ItemType Directory -Force "$c\claude\plugins\cache\my.market\unilens" | Out-Null
Copy-Item -Recurse "$T\plugins\p010" "$c\claude\plugins\cache\my.market\unilens\0.1.0"
$script:plugin = "$c\claude\plugins\cache\my.market\unilens\0.1.0"
$r = L @('launcher')
Check 'other characters become -' ($r.Out.Contains("data: $c\claude\plugins\data\unilens-my-market"))
$script:data = "$c\claude\plugins\data\unilens-unilens"
End-Case

Begin-Case 'data folder: <config>\plugins\data\<plugin>-<marketplace> for a copy in a marketplace folder (loaded in place)'
Write-Text "$c\checkout\.claude-plugin\marketplace.json" "{`n  `"name`": `"my.market`",`n  `"owner`": { `"name`": `"Someone`" },`n  `"plugins`": []`n}`n"
Copy-Item -Recurse "$T\plugins\p010" "$c\checkout\plugin"
$script:plugin = "$c\checkout\plugin"
$script:data = ''
$r = L @('launcher')
Check 'in %USERPROFILE%\.claude' ($r.Out.Contains("data: $caseHome\.claude\plugins\data\unilens-my-market"))
$script:extra = @{ CLAUDE_CONFIG_DIR = "$c\config" }
$r = L @('launcher')
Check 'in CLAUDE_CONFIG_DIR' ($r.Out.Contains("data: $c\config\plugins\data\unilens-my-market"))
$r = L @('version')
Check 'installs there' (Test-Installed "$c\config\plugins\data\unilens-my-market" '0.1.0')
Check 'and runs' ($r.Out -eq "0.1.0`n")
$script:data = "$c\config\plugins\data\unilens-my-market"
End-Case

Begin-Case 'data folder: unknown outside a plugin cache and a marketplace folder without CLAUDE_PLUGIN_DATA'
$script:data = ''
$r = L @('version')
Check 'exit 127' ($r.Code -eq 127)
Check 'says so' ($r.Err.Contains("unilens: this plugin copy has no data folder: CLAUDE_PLUGIN_DATA is not set, and the copy is neither in Claude Code's plugin cache nor in a marketplace folder; set CLAUDE_PLUGIN_DATA or UNILENS_BIN"))
$r = Invoke-Mcp @($init)
Check 'the stand-in says so' (Has $r.Summary 'this plugin copy has no data folder')
$r = L @('hook', 'claude-post-tool-use')
Check 'the hook stays silent' ($r.Code -eq 0 -and $r.Out -eq '' -and $r.Err -eq '')
$r = L @('launcher', 'fetch')
Check 'launcher fetch exits 2' ($r.Code -eq 2)
Check 'no request' (Test-NoGets)
End-Case

# --- Platforms -------------------------------------------------------------------------------------------------------

Begin-Case 'platform: from IsWow64Process2, and UNILENS_RID'
$r = L @('launcher')
Check "this computer: $rid" ($r.Out.Contains("platform: $rid ($label)"))
$script:extra = @{ UNILENS_RID = 'win-arm64' }
$r = L @('launcher')
Check 'UNILENS_RID wins' ($r.Out.Contains('platform: win-arm64 (Windows on Arm64)'))
Check 'and names the archive' ($r.Out.Contains("release: $server/v0.1.0/unilens-0.1.0-win-arm64.zip"))
$other = if ($rid -eq 'win-x64') { 'win-arm64' } else { 'win-x64' }
$script:extra = @{ UNILENS_RID = $other }
$r = L @('version')
Check 'a platform the release lacks fails' ($r.Err.Contains("release v0.1.0 has no build for $other"))
$r = Invoke-Mcp @($init, $call)
Check 'the stand-in proposes a build of their own, not another try' (Has $r.Summary "A build of one's own runs instead: ``scripts/install.ps1`` in the Unilens repository makes one.")
Check 'in workspace_status too' (Has $r.Summary 'text 3 Unilens 0.1.0 could not be installed')
Check 'without another try' (-not (Has $r.Summary 'launcher fetch'))
End-Case

# --- unilens launcher ------------------------------------------------------------------------------------------------

Begin-Case 'launcher: diagnostics for every state, without starting a download'
$r = L @('launcher')
Check 'exit 0' ($r.Code -eq 0)
Check 'version and root' ($r.Out.Contains("plugin: Unilens 0.1.0 in $T\plugins\p010"))
Check 'platform' ($r.Out.Contains("platform: $rid ($label)"))
Check 'no executable' ($r.Out.Contains('source: none'))
Check 'release URL' ($r.Out.Contains("release: $server/v0.1.0/$asset"))
Check 'data folder' ($r.Out.Contains("data: $data"))
Check 'not downloaded' ($r.Out.Contains('state: not downloaded'))
Check 'what to do' ($r.Out.Contains('problem: Unilens 0.1.0 has not been downloaded yet; `unilens launcher fetch` downloads it'))
$which = L @('launcher', 'which')
Check 'launcher which is the same' ($which.Out -eq $r.Out)
Check 'no request' (Test-NoGets)
Check 'no data folder' (-not (Test-Path -LiteralPath $data))
$script:url = "$server/badsum"
$r = L @('launcher', 'fetch')
Check 'launcher fetch of a bad release exits 1' ($r.Code -eq 1)
$r = L @('launcher')
Check 'failed state' ($r.Out.Contains('state: failed '))
Check 'with the reason' ($r.Out.Contains(' ago: the download did not match the SHA-256 published with release v0.1.0'))
$script:url = $server
$r = L @('launcher', 'fetch')
Check 'launcher fetch exits 0' ($r.Code -eq 0)
Check 'and says where' ($r.Out.Contains("Unilens 0.1.0 is installed in $data\builds\unilens-0.1.0-$rid"))
$r = L @('launcher')
Check 'installed state' ($r.Out.Contains('state: installed'))
Check 'release build' ($r.Out.Contains('source: release build'))
Check 'its path' ($r.Out.Contains("executable: $data\builds\unilens-0.1.0-$rid\unilens.exe"))
$r = L @('launcher', 'fetch')
Check 'launcher fetch of an installed build exits 0' ($r.Code -eq 0)
$r = L @('launcher', 'frobnicate')
Check 'an unknown launcher command exits 2' ($r.Code -eq 2)
End-Case

Begin-Case 'launcher: the release URL comes from plugin.json repository, else there is no release build'
$script:plugin = "$T\plugins\github"
$script:url = ''
$r = L @('launcher')
Check 'repository gives the GitHub release URL' ($r.Out.Contains("release: https://github.com/Aleshmandr/unilens/releases/download/v0.1.0/$asset"))
$script:plugin = "$T\plugins\p010"
$r = L @('launcher')
Check 'no repository: release none' ($r.Out.Contains('release: none'))
Check 'and the problem' ($r.Out.Contains('problem: this plugin copy (version 0.1.0) has no release build'))
$r = Invoke-Mcp @($init)
Check 'the stand-in says so' (Has $r.Summary 'this plugin copy (version 0.1.0) has no release build')
$r = L @('launcher', 'fetch')
Check 'launcher fetch exits 2' ($r.Code -eq 2)
Check 'no request' (Test-NoGets)
End-Case

# --- The hand-over to the build --------------------------------------------------------------------------------------

Begin-Case 'hand-over: arguments arrive unchanged, with UNILENS_LAUNCHER=1'
New-Stub "$c\own" 'own-stub'
$script:bin = "$c\own\unilens.exe"
$smile = [string][char]0xD83D + [char]0xDE00
$cyrillic = [string]([char]0x041F) + [char]0x0440 + [char]0x043E + [char]0x0435 + [char]0x043A + [char]0x0442
$arguments = @(
    'args',
    '{"query": "List<int>", "q": "x\"y"}',
    'C:\path with space\',
    'a\\b\c',
    "tab`tinside",
    '',
    'quote"in the middle',
    '\\server\share\',
    "$cyrillic $smile",
    '--project',
    'C:/Users/x y/proj',
    '%PATH% ^ & | < >'
)
$r = L $arguments
$expected = (($arguments | Select-Object -Skip 1 | ForEach-Object { "<$_>" }) -join "`n") + "`nUNILENS_LAUNCHER=1`n"
Check 'every argument intact' ($r.Out -eq $expected)
Check 'exit 0' ($r.Code -eq 0)
End-Case

Begin-Case 'hand-over: the exit code passes through'
New-Stub "$c\own" 'own-stub'
$script:bin = "$c\own\unilens.exe"
foreach ($code in 0, 1, 3, 127, 255, -2) {
    $r = L @('exit', [string]$code)
    Check "exit $code" ($r.Code -eq $code)
}
End-Case

Begin-Case 'hand-over: standard input and output pass through byte for byte'
New-Stub "$c\own" 'own-stub'
$script:bin = "$c\own\unilens.exe"
$bytes = New-Object byte[] 1048576
(New-Object Random 11).NextBytes($bytes)
for ($i = 0; $i -lt 256; $i++) {
    $bytes[$i] = [byte]$i
}
$bytes[300] = 13
$bytes[301] = 10
$bytes[302] = 26
$r = L @('cat') -InputBytes $bytes
Check 'the same length' ($r.OutBytes.Length -eq $bytes.Length)
Check 'the same bytes' ([Convert]::ToBase64String($r.OutBytes) -eq [Convert]::ToBase64String($bytes))
Check 'nothing on stderr' ($r.Err -eq '')
$r = L @('mcp') -InputText "$init`n"
Check 'mcp messages reach the build and its answers come back' ((@(Get-Summary $r.Out)) -contains 'server fake-unilens own-stub')
End-Case

Begin-Case 'hand-over: a build Windows cannot start gives the stand-in for mcp and stays silent for the hook'
New-Item -ItemType Directory -Force "$c\bad" | Out-Null
Write-Text "$c\bad\unilens.exe" 'not a program'
$script:bin = "$c\bad\unilens.exe"
$r = L @('version')
Check 'exit 126' ($r.Code -eq 126)
Check 'says why' ($r.Err.Contains("unilens: cannot start $c\bad\unilens.exe: "))
$r = Invoke-Mcp @($init, $call)
Check 'the stand-in says so' (Has $r.Summary "not available in this session: cannot start $c\bad\unilens.exe: ")
$r = L @('hook', 'claude-post-tool-use')
Check 'the hook stays silent' ($r.Code -eq 0 -and $r.Out -eq '' -and $r.Err -eq '')
End-Case

}
finally {
    foreach ($process in $background) {
        if (-not $process.HasExited) {
            Stop-Tree $process.Id
        }
    }
    # Download workers and builds of the cases run from the scratch folder.
    foreach ($process in Get-Process -ErrorAction SilentlyContinue) {
        $path = $null
        try {
            $path = $process.Path
        }
        catch {
        }
        if ($path -and $path.StartsWith($T, [StringComparison]::OrdinalIgnoreCase)) {
            Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        }
    }
    for ($i = 0; $i -lt 20 -and (Test-Path $T); $i++) {
        Remove-Item -LiteralPath $T -Recurse -Force -ErrorAction SilentlyContinue
        if (Test-Path $T) {
            Start-Sleep -Milliseconds 500
        }
    }
}

Write-Output "$($PSVersionTable.PSEdition) $($PSVersionTable.PSVersion): $($script:passes) passed, $($script:failures) failed ($rid)"
if ($script:failures -ne 0) {
    exit 1
}
exit 0
