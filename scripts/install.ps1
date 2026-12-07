# Builds Unilens from this source tree and installs it for the current user, on Windows.
#
# The build is self-contained (it carries its own .NET runtime), so the installed unilens.exe runs without a
# system-wide .NET and without DOTNET_ROOT. Building needs the .NET SDK that global.json names. Windows PowerShell 5.1
# or PowerShell 7; Windows PowerShell runs a script only with an execution policy that allows it, so start it as
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\install.ps1           install into %USERPROFILE%\.unilens\bin
#   $env:UNILENS_INSTALL_DIR = 'D:\Tools\unilens'; scripts\install.ps1                another folder
#   $env:UNILENS_RID = 'win-x64'; scripts\install.ps1                                 another runtime identifier
#
# The Windows counterpart of scripts/install.sh. The install folder is replaced as a whole on every install, so it must
# be a folder of its own: the script refuses a folder that is not empty and was not made by it. It stops every daemon
# with the new build, renames the folder to <folder>.old, copies the build, writes the marker .unilens-install last and
# deletes <folder>.old. A folder whose files are in use cannot be renamed: then it names the processes that run from it
# and asks to close the Claude Code sessions. A copy that fails is deleted and the previous install moved back. A
# <folder>.old still in use is left, with its marker, for the next install; the plugin's launcher takes the new folder
# once its marker is there.
#
# Afterwards it prints how to connect Unilens to Claude Code (the plugin in plugin\, or a registration by hand); it
# never changes the Claude Code configuration itself.
[CmdletBinding()]
param()

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$ProgressPreference = 'SilentlyContinue'

$repo = Split-Path -Parent $PSScriptRoot
$marker = '.unilens-install'

# C# 5, because Windows PowerShell compiles with the csc of .NET Framework.
if (-not ('UnilensInstall.Native' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace UnilensInstall
{
    public static class Native
    {
        private const uint ProcessQueryLimitedInformation = 0x1000;

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
        private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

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

        /// <summary>
        /// "name (pid N)" of every process whose executable lies in the folder, by the path it was started from, and that
        /// started before <paramref name="startedBeforeUtc"/>.
        /// </summary>
        public static string[] ProcessesUnder(string folder, DateTime startedBeforeUtc)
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
                        long creation;
                        long exit;
                        long kernel;
                        long user;
                        if (QueryFullProcessImageName(handle, 0, name, ref size) &&
                            name.ToString().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                            GetProcessTimes(handle, out creation, out exit, out kernel, out user) &&
                            DateTime.FromFileTimeUtc(creation) < startedBeforeUtc)
                        {
                            found.Add(name.ToString().Substring(prefix.Length) + " (pid " + process.Id + ")");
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
    }
}
'@
}

function Exit-Install([string] $Message) {
    [Console]::Error.WriteLine("install.ps1: $Message")
    exit 1
}

function Get-Rid {
    switch ([UnilensInstall.Native]::NativeMachine()) {
        0x8664 { return 'win-x64' }
        0xAA64 { return 'win-arm64' }
        default {
            $architecture = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }
            switch ($architecture) {
                'AMD64' { return 'win-x64' }
                'ARM64' { return 'win-arm64' }
            }
            Exit-Install "unsupported processor $architecture; set UNILENS_RID"
        }
    }
}

# Whether a folder may be replaced: missing, empty, or marked by an earlier install. Every Windows install has the
# marker, so unlike install.sh there is no rule for installs from before it.
function Test-Owned([string] $Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return $true }
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) { return $false }
    if (@(Get-ChildItem -LiteralPath $Path -Force).Count -eq 0) { return $true }
    return Test-Path -LiteralPath (Join-Path $Path $marker) -PathType Leaf
}

# Who holds a folder: the processes that run from it. A working directory inside it holds it too, but cannot be seen.
# A process keeps the path it was started from when its folder is renamed. So the processes that hold <folder>.old,
# such as the Claude Code sessions of the install before, show the install folder; they started before the install that
# renamed it wrote its marker.
function Format-Holders([string] $Path) {
    $holders = @([UnilensInstall.Native]::ProcessesUnder($Path, [DateTime]::MaxValue))
    $installMarker = Join-Path $installDir $marker
    if ($Path -eq $oldDir -and (Test-Path -LiteralPath $installMarker -PathType Leaf)) {
        $holders += @([UnilensInstall.Native]::ProcessesUnder($installDir, [IO.File]::GetLastWriteTimeUtc($installMarker)))
    }
    if ($holders.Count -eq 0) {
        return 'in use, but no process runs from it: a terminal or Explorer window open in it may hold it'
    }
    return 'in use by ' + ($holders -join ', ')
}

# Files of a process that has just exited may stay in use for a moment, and antivirus software may hold a new file.
function Invoke-Retried([scriptblock] $Action) {
    for ($attempt = 1; ; $attempt++) {
        try {
            & $Action
            return $true
        } catch {
            if ($attempt -ge 5) { return $false }
            Start-Sleep -Seconds 1
        }
    }
}

# Deletes a folder of an earlier install with its marker last. A delete that stops at a file in use has already removed
# some files; the marker keeps the rest known to the next install as its own (Test-Owned), which then deletes it.
function Remove-Owned([string] $Path) {
    $markerPath = Join-Path $Path $marker
    if (-not (Test-Path -LiteralPath $markerPath)) { [IO.File]::WriteAllBytes($markerPath, [byte[]]@()) }
    foreach ($entry in @(Get-ChildItem -LiteralPath $Path -Force)) {
        if ($entry.Name -ne $marker) { Remove-Item -LiteralPath $entry.FullName -Recurse -Force }
    }
    Remove-Item -LiteralPath $Path -Recurse -Force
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

# 0: off, 1: on, 2: evaluation (Windows may turn it on later); -1 where Windows has no Smart App Control.
function Get-SmartAppControl {
    $policy = Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\CI\Policy' -Name VerifiedAndReputablePolicyState -ErrorAction SilentlyContinue
    if ($null -eq $policy) { return -1 }
    return [int]$policy.VerifiedAndReputablePolicyState
}

$profileFolder = if ($env:USERPROFILE) { $env:USERPROFILE } else { [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile) }
$defaultInstallDir = Join-Path $profileFolder '.unilens\bin'
$installDir = if ($env:UNILENS_INSTALL_DIR) { $env:UNILENS_INSTALL_DIR } else { $defaultInstallDir }
if (-not $installDir.Trim()) { Exit-Install 'UNILENS_INSTALL_DIR is empty' }
$installDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($installDir).TrimEnd('\', '/')
$oldDir = "$installDir.old"
$exe = Join-Path $installDir 'unilens.exe'

# A copy stopped by Ctrl+C has no marker yet; the install it replaced is then <folder>.old, which has one.
if (-not (Test-Owned $installDir) -and -not (Test-Path -LiteralPath (Join-Path $oldDir $marker) -PathType Leaf)) {
    Exit-Install "$installDir is not empty and was not made by this installer; the install folder is replaced as a whole, so choose a folder of its own (for example $installDir\unilens)"
}
if (-not (Test-Owned $oldDir)) {
    Exit-Install "$oldDir exists and was not made by this installer; move it away first"
}

if (-not (Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue)) {
    Exit-Install 'the .NET SDK is needed to build Unilens (dotnet was not found on PATH)'
}

$rid = if ($env:UNILENS_RID) { $env:UNILENS_RID } else { Get-Rid }
$staging = Join-Path ([IO.Path]::GetTempPath()) ('unilens-install.' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$stagingBin = Join-Path $staging 'bin'
$newExe = Join-Path $stagingBin 'unilens.exe'
# global.json is found from the current folder.
Push-Location -LiteralPath $repo
try {
    Write-Host "Publishing Unilens (Release, self-contained, $rid)..."
    # Native programs report failures through their exit codes, which are checked; what they write on standard error
    # is not an error of this script.
    $ErrorActionPreference = 'Continue'
    & dotnet publish (Join-Path $repo 'src\Unilens\Unilens.csproj') --configuration Release --runtime $rid --self-contained true `
        --output $stagingBin --nologo --verbosity quiet
    $published = $LASTEXITCODE -eq 0
    $ErrorActionPreference = 'Stop'
    if (-not $published) { Exit-Install 'dotnet publish failed' }

    if (-not (Test-Path -LiteralPath $newExe -PathType Leaf)) { Exit-Install 'the publish produced no unilens.exe' }
    if (@(Get-ChildItem -LiteralPath (Join-Path $stagingBin 'analyzers') -Filter '*.dll' -ErrorAction SilentlyContinue).Count -eq 0) {
        Exit-Install 'the bundled analyzers folder is missing from the publish'
    }
    # Windows refuses to start a program that Smart App Control blocks, which this catches; the exit code says the rest.
    try {
        $version = [string](@(& $newExe version) + '')[0]
        $ran = $LASTEXITCODE -eq 0 -and $version
    } catch {
        $ran = $false
    }
    if (-not $ran) {
        if ((Get-SmartAppControl) -eq 1) {
            Exit-Install "Windows did not run the new build: Smart App Control is on, and it blocks builds that are not signed"
        }
        Exit-Install "the new build does not run on this computer: $newExe version failed"
    }

    # Running daemons were started from the old files: stop them all before the files change under them. The next MCP
    # client or hook call starts a daemon of the new version.
    if ((Test-Path -LiteralPath $exe -PathType Leaf) -or (Test-Path -LiteralPath $oldDir)) {
        $installed = '(unknown version)'
        if (Test-Path -LiteralPath $exe -PathType Leaf) {
            try {
                $output = [string](@(& $exe version) + '')[0]
                if ($LASTEXITCODE -eq 0 -and $output) { $installed = $output }
            } catch {
                # An install that does not run any more is replaced all the same.
            }
        }
        $ErrorActionPreference = 'Continue'
        Write-Host "Stopping the daemons of the installed Unilens $installed..."
        & $newExe stop --all
        $ErrorActionPreference = 'Stop'
    }

    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $installDir))
    if (Test-Path -LiteralPath $oldDir) {
        if (-not (Invoke-Retried { Remove-Owned $oldDir })) {
            Exit-Install "cannot delete $oldDir, left by the last install: it is $(Format-Holders $oldDir). Close the Claude Code sessions that use Unilens (and other programs named here), then run this script again."
        }
    }
    $moved = $false
    if (Test-Path -LiteralPath $installDir) {
        if (-not (Invoke-Retried { [IO.Directory]::Move($installDir, $oldDir) })) {
            Exit-Install "cannot replace $($installDir): it is $(Format-Holders $installDir). Close the Claude Code sessions that use Unilens (and other programs named here), then run this script again."
        }
        $moved = $true
    }
    try {
        Copy-Tree $stagingBin $installDir
        [IO.File]::WriteAllBytes((Join-Path $installDir $marker), [byte[]]@())
    } catch {
        # An incomplete copy must not stay: the launcher could run it, and the next install could refuse it as not its
        # own. The previous install goes back instead.
        $failure = "cannot copy the new build to $($installDir): $($_.Exception.GetBaseException().Message.Trim().TrimEnd('.'))."
        $removed = Invoke-Retried { if (Test-Path -LiteralPath $installDir) { Remove-Item -LiteralPath $installDir -Recurse -Force } }
        if (-not $removed) {
            Exit-Install "$failure The incomplete copy cannot be deleted: it is $(Format-Holders $installDir). Delete $installDir, then run this script again."
        }
        if (-not $moved) {
            Exit-Install "$failure Nothing was installed."
        }
        if (-not (Invoke-Retried { [IO.Directory]::Move($oldDir, $installDir) })) {
            Exit-Install "$failure The previous install is in $oldDir, which the next run of this script replaces."
        }
        Exit-Install "$failure The previous install is back in place."
    }
    $kept = ''
    if ((Test-Path -LiteralPath $oldDir) -and -not (Invoke-Retried { Remove-Owned $oldDir })) {
        $kept = "Kept $oldDir, the previous install: it is $(Format-Holders $oldDir). The next install deletes it."
    }
} finally {
    Pop-Location
    if (Test-Path -LiteralPath $staging) {
        [void](Invoke-Retried { Remove-Item -LiteralPath $staging -Recurse -Force })
    }
}

$analyzerCount = @(Get-ChildItem -LiteralPath (Join-Path $installDir 'analyzers') -Filter '*.dll').Count
Write-Host "Installed Unilens $version to $installDir ($analyzerCount bundled analyzer assemblies in $installDir\analyzers)."
if ($kept) { Write-Host $kept }
$claudeDir = if ($env:CLAUDE_CONFIG_DIR) { $env:CLAUDE_CONFIG_DIR } else { Join-Path $profileFolder '.claude' }
$claudeJson = Join-Path $(if ($env:CLAUDE_CONFIG_DIR) { $env:CLAUDE_CONFIG_DIR } else { $profileFolder }) '.claude.json'
$settings = Join-Path $claudeDir 'settings.json'

Write-Host @"

Next, connect it to Claude Code. Recommended: the Claude Code plugin in plugin\. Installed once for your user, it
works in every Unity project with nothing to set up per project: the MCP server, compiler diagnostics after each
edit, and a skill that tells Claude when to use which tool. Outside Unity projects it stays idle.

  claude plugin marketplace add "$repo"
  claude plugin install unilens@unilens --scope user

Then start a new Claude Code session, or run /reload-plugins in an open one. The plugin is loaded from this
checkout, so pulling a new version and running this script again updates both. Close the Claude Code sessions
before you pull, hidden ones in the desktop app included: Windows does not let git replace plugin\bin\unilens.exe
while a session runs it, and git pull then stops halfway ("unable to unlink old 'plugin/bin/unilens.exe'"). The
other files are updated by then, the commit is not, and later pulls refuse to run. To recover, close the sessions,
run git reset --hard '@{u}' in this checkout (it discards local changes to it) and run this script again.

If the plugin is already installed, for example from GitHub, leave the two commands out: it runs this build before
any release build.
"@

# The path goes into JSON, where backslashes start escapes and \u in \unilens.exe is an invalid one.
$jsonExe = $exe.Replace('\', '\\').Replace('"', '\"')
if ($installDir -ne $defaultInstallDir) {
    Write-Host @"

The plugin looks for $defaultInstallDir\unilens.exe. For this install folder, set UNILENS_BIN to $exe
in the environment of Claude Code, for example in the "env" object of $($settings):

  "env": { "UNILENS_BIN": "$jsonExe" }
"@
}

# A registration made by hand would run next to the plugin's: two servers, and the hook twice.
$manual = ''
if ((Test-Path -LiteralPath $claudeJson -PathType Leaf) -and ([IO.File]::ReadAllText($claudeJson) -match '"unilens"\s*:\s*\{')) {
    $manual += "`n  - an MCP server `"unilens`" in $($claudeJson): claude mcp remove unilens --scope user`n    (or --scope local or project, where it was added)"
}
# The hook's subcommand alone: its path may be quoted, or given in exec form with "args".
if ((Test-Path -LiteralPath $settings -PathType Leaf) -and ([IO.File]::ReadAllText($settings).Contains('claude-post-tool-use'))) {
    $manual += "`n  - a PostToolUse hook that runs 'unilens hook claude-post-tool-use' in $($settings): delete that entry"
}
if ($manual) {
    Write-Host @"

Your Claude Code configuration has a Unilens registration made by hand. Remove it before installing the plugin,
or Unilens starts twice and the hook runs twice:$manual
"@
}

Write-Host @"

Alternative for clients without plugins, not to be combined with the plugin: register the server for your user,

  claude mcp add --transport stdio --scope user unilens -- "$exe" mcp

and, for diagnostics after each edit, add this hook to $settings (merge it into an existing
"hooks" object; the exec form with "args" needs Claude Code 2.1.139 or later):

  {
    "hooks": {
      "PostToolUse": [
        {
          "matcher": "Edit|Write|MultiEdit",
          "hooks": [
            { "type": "command", "command": "$jsonExe", "args": ["hook", "claude-post-tool-use"], "timeout": 30 }
          ]
        }
      ]
    }
  }

Other MCP clients start "$exe" mcp in the Unity project folder (or a folder with one Unity project below it).
"@

$smartAppControl = Get-SmartAppControl
$note = 'The Windows builds of Unilens are not signed: Windows does not run them while Smart App Control is on.'
if ($smartAppControl -eq 2) {
    $note += ' Smart App Control is in evaluation mode on this computer, and Windows may turn it on.'
}
Write-Host "`n$note"
exit 0
