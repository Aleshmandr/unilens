# Builds the Windows release archive of Unilens for one runtime identifier and checks it the way users get it.
#
#   scripts\package.ps1                  the processor of this computer
#   scripts\package.ps1 -Rid win-arm64   another one: win-x64 or win-arm64
#
# The Windows counterpart of scripts/package.sh. It publishes src/Unilens self-contained in Release, as
# scripts\install.ps1 does, and writes dist\unilens-<version>-<rid>.zip: one folder unilens-<version>-<rid>\ with
# unilens.exe, the rest of the publish (analyzers\ included), LICENSE and THIRD-PARTY-NOTICES.md. The zip is
# reproducible: its entries are sorted, named with "/", and carry a fixed time and no attributes but the folder bit. It
# prints the archive's line of SHA256SUMS. When this computer can run the build (its own processor, or win-x64 on
# Windows 11 on Arm64, which emulates x64), scripts\check-install.ps1 then installs the archive through the plugin's
# launcher from a local file:// release and runs it. Building needs the .NET SDK that global.json names. Windows
# PowerShell 5.1 or PowerShell 7; the bytes of the zip depend on the deflate of the .NET that runs this script.
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet('win-x64', 'win-arm64')]
    [string] $Rid = ''
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$ProgressPreference = 'SilentlyContinue'

$repo = Split-Path -Parent $PSScriptRoot

# C# 5, because Windows PowerShell compiles with the csc of .NET Framework.
if (-not ('UnilensPackage.Native' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

namespace UnilensPackage
{
    public static class Native
    {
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
    }
}
'@
}
Add-Type -AssemblyName System.IO.Compression

function Exit-Package([string] $Message) {
    [Console]::Error.WriteLine("package.ps1: $Message")
    exit 1
}

# The launcher's rule: the processor of the computer, not of this process, so win-arm64 also under x64 emulation.
function Get-HostRid {
    switch ([UnilensPackage.Native]::NativeMachine()) {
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

function Get-FirstMatch([string] $Path, [string] $Pattern) {
    $match = [regex]::Match([IO.File]::ReadAllText($Path), $Pattern)
    if ($match.Success) { return $match.Groups[1].Value }
    return ''
}

function Get-Sha256([string] $Path) {
    $sha = [Security.Cryptography.SHA256]::Create()
    $stream = [IO.File]::OpenRead($Path)
    try {
        return ([BitConverter]::ToString($sha.ComputeHash($stream)) -replace '-', '').ToLowerInvariant()
    } finally {
        $stream.Dispose()
        $sha.Dispose()
    }
}

# Whether a file holds the text as UTF-8 or as UTF-16, the encodings in which paths end up in assemblies and PDBs.
function Test-Contains([string] $Path, [string] $Text) {
    $latin1 = [Text.Encoding]::GetEncoding(28591)
    $content = $latin1.GetString([IO.File]::ReadAllBytes($Path))
    foreach ($encoding in [Text.Encoding]::UTF8, [Text.Encoding]::Unicode) {
        if ($content.IndexOf($latin1.GetString($encoding.GetBytes($Text)), [StringComparison]::OrdinalIgnoreCase) -ge 0) {
            return $true
        }
    }
    return $false
}

$hostRid = Get-HostRid
if (-not $Rid) {
    if (-not $hostRid) { Exit-Package "no runtime identifier for this computer's processor ($env:PROCESSOR_ARCHITECTURE); pass one, for example -Rid win-x64" }
    $Rid = $hostRid
}

$version = Get-FirstMatch (Join-Path $repo 'Directory.Build.props') '<Version>(.*?)</Version>'
$pluginVersion = Get-FirstMatch (Join-Path $repo 'plugin\.claude-plugin\plugin.json') '"version"\s*:\s*"([^"]*)"'
if (-not $version) { Exit-Package 'Directory.Build.props has no <Version>' }
if ($version -ne $pluginVersion) {
    Exit-Package "<Version> in Directory.Build.props is $version, but version in plugin/.claude-plugin/plugin.json is $pluginVersion"
}

if (-not (Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue)) {
    Exit-Package 'the .NET SDK is needed to build Unilens (dotnet was not found on PATH)'
}

$work = Join-Path ([IO.Path]::GetTempPath()) ('unilens-package.' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
[void][IO.Directory]::CreateDirectory($work)
$name = "unilens-$version-$Rid"
$folder = Join-Path $work $name
# global.json is found from the current folder.
Push-Location -LiteralPath $repo
try {
    # Native programs report failures through their exit codes, which are checked; what they write on standard error
    # is not an error of this script.
    $ErrorActionPreference = 'Continue'
    $sdk = & dotnet --version
    Write-Host "Publishing Unilens $version for $Rid with .NET SDK $sdk..."
    # ContinuousIntegrationBuild maps the source paths in the binaries and PDBs to /_/ through Source Link's source
    # root. Without a commit Source Link finds none, so the paths of this computer are mapped by hand.
    $publish = @('publish', (Join-Path $repo 'src\Unilens\Unilens.csproj'), '--configuration', 'Release', '--runtime', $Rid,
        '--self-contained', 'true', '--output', $folder, '--nologo', '--verbosity', 'quiet', '-p:ContinuousIntegrationBuild=true')
    $hasCommit = $false
    if (Get-Command git -CommandType Application -ErrorAction SilentlyContinue) {
        & git -C $repo rev-parse --verify --quiet HEAD > $null 2> $null
        $hasCommit = $LASTEXITCODE -eq 0
    }
    if (-not $hasCommit) { $publish += "-p:PathMap=$repo\=/_/" }
    & dotnet @publish
    $published = $LASTEXITCODE -eq 0
    $ErrorActionPreference = 'Stop'
    if (-not $published) { Exit-Package 'dotnet publish failed' }

    $runtimeConfig = [IO.File]::ReadAllText((Join-Path $folder 'unilens.runtimeconfig.json')) | ConvertFrom-Json
    $runtime = @($runtimeConfig.runtimeOptions.includedFrameworks | ForEach-Object { "$($_.name) $($_.version)" }) -join ', '
    Write-Host "Bundled runtime: $(if ($runtime) { $runtime } else { 'unknown' })"

    if (-not (Test-Path -LiteralPath (Join-Path $folder 'unilens.exe') -PathType Leaf)) {
        Exit-Package 'the publish produced no unilens.exe'
    }
    if (@(Get-ChildItem -LiteralPath (Join-Path $folder 'analyzers') -Filter '*.dll' -ErrorAction SilentlyContinue).Count -eq 0) {
        Exit-Package 'the bundled analyzers folder is missing from the publish'
    }
    foreach ($file in 'unilens.dll', 'Unilens.Core.dll') {
        if (Test-Contains (Join-Path $folder $file) "$repo\") {
            [Console]::Error.WriteLine("package.ps1: warning: $folder\$file names $repo; the source paths were not mapped")
        }
    }

    Copy-Item -LiteralPath (Join-Path $repo 'LICENSE'), (Join-Path $repo 'THIRD-PARTY-NOTICES.md') -Destination $folder

    # Sorted entries with "/" and a fixed time make the zip depend on the files only. The time is a month after the
    # earliest DOS date, so no time zone takes it before 1980, and it is written as given (DOS times have no zone).
    $time = New-Object DateTimeOffset(1980, 2, 1, 0, 0, 0, [TimeSpan]::Zero)
    $entries = New-Object 'System.Collections.Generic.List[string]'
    $entries.Add("$name/")
    foreach ($directory in [IO.Directory]::GetDirectories($folder, '*', [IO.SearchOption]::AllDirectories)) {
        $entries.Add("$name/" + $directory.Substring($folder.Length + 1).Replace('\', '/') + '/')
    }
    foreach ($file in [IO.Directory]::GetFiles($folder, '*', [IO.SearchOption]::AllDirectories)) {
        $entries.Add("$name/" + $file.Substring($folder.Length + 1).Replace('\', '/'))
    }
    $entries.Sort([StringComparer]::Ordinal)
    $zipPath = Join-Path $work "$name.zip"
    $zipStream = [IO.File]::Open($zipPath, [IO.FileMode]::CreateNew)
    $zip = New-Object IO.Compression.ZipArchive($zipStream, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($entryName in $entries) {
            if ($entryName.EndsWith('/')) {
                $entry = $zip.CreateEntry($entryName)
                $entry.ExternalAttributes = 0x10
                $entry.LastWriteTime = $time
                continue
            }
            $entry = $zip.CreateEntry($entryName, [IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = $time
            $target = $entry.Open()
            $source = [IO.File]::OpenRead((Join-Path $work $entryName.Replace('/', '\')))
            try {
                $source.CopyTo($target)
            } finally {
                $source.Dispose()
                $target.Dispose()
            }
        }
    } finally {
        $zip.Dispose()
        $zipStream.Dispose()
    }

    $dist = Join-Path $repo 'dist'
    [void][IO.Directory]::CreateDirectory($dist)
    $archive = Join-Path $dist "$name.zip"
    if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive -Force }
    Move-Item -LiteralPath $zipPath -Destination $archive

    $hash = Get-Sha256 $archive
    Write-Host "$hash  dist/$name.zip"
    $archiveKb = [math]::Ceiling((Get-Item -LiteralPath $archive).Length / 1024)
    $files = @(Get-ChildItem -LiteralPath $folder -Recurse -File -Force)
    $folderKb = [math]::Ceiling(($files | Measure-Object -Property Length -Sum).Sum / 1024)
    Write-Host "Archive $([math]::Floor($archiveKb / 1024)) MB; unpacked $([math]::Floor($folderKb / 1024)) MB in $($files.Count) files."

    $emulated = $Rid -eq 'win-x64' -and $hostRid -eq 'win-arm64' -and [Environment]::OSVersion.Version.Build -ge 22000
    if ($Rid -ne $hostRid -and -not $emulated) {
        Write-Host "Not checked: this machine runs $(if ($hostRid) { $hostRid } else { $env:PROCESSOR_ARCHITECTURE })"
        exit 0
    }

    $release = Join-Path $work "release\v$version"
    [void][IO.Directory]::CreateDirectory($release)
    Copy-Item -LiteralPath $archive -Destination $release
    [IO.File]::WriteAllText((Join-Path $release 'SHA256SUMS'), "$hash  $name.zip`n", [Text.Encoding]::ASCII)
    $url = (New-Object Uri (Join-Path $work 'release')).AbsoluteUri
    $savedRid = $env:UNILENS_RID
    $env:UNILENS_RID = $Rid
    try {
        & (Join-Path $PSScriptRoot 'check-install.ps1') $url
        $checked = $LASTEXITCODE
    } finally {
        $env:UNILENS_RID = $savedRid
    }
    if ($checked -ne 0) { exit $checked }
    if ($Rid -eq $hostRid) {
        & dotnet run --file scripts/test-codex.cs -- $Rid
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
} finally {
    Pop-Location
    for ($attempt = 1; $attempt -le 5 -and (Test-Path -LiteralPath $work); $attempt++) {
        try {
            Remove-Item -LiteralPath $work -Recurse -Force
        } catch {
            if ($attempt -eq 5) { [Console]::Error.WriteLine("package.ps1: could not delete $($work): $_") }
            Start-Sleep -Seconds 1
        }
    }
}
exit 0
