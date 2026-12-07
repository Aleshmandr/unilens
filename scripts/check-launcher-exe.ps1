<#
.SYNOPSIS
Checks that plugin\bin\unilens.exe is the build of src\Unilens.Launcher.

.DESCRIPTION
The plugin's Windows launcher is committed as a binary, so that the plugin needs no build. Its build is deterministic
and its compiler comes from the Microsoft.Net.Compilers.Toolset package pinned in Directory.Packages.props, not from the
SDK: this script builds src\Unilens.Launcher in Release and compares the bytes with the committed file. It prints the
SDK and the compiler it used, and exits with 1 when the bytes differ; -Update copies the build over
plugin\bin\unilens.exe instead. The build itself never writes into plugin\.

.PARAMETER Update
Copy the fresh build over plugin\bin\unilens.exe.

.EXAMPLE
scripts\check-launcher-exe.ps1
scripts\check-launcher-exe.ps1 -Update
#>
param(
    [switch]$Update
)

Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'src\Unilens.Launcher\Unilens.Launcher.csproj'
$committed = Join-Path $repo 'plugin\bin\unilens.exe'
$output = Join-Path ([IO.Path]::GetTempPath()) ('unilens-launcher.' + [guid]::NewGuid().ToString('N').Substring(0, 8))

function Get-Sha256([string]$Path) {
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

# The version of the compiler the build ran, from the package that supplied its build task: csc.dll beside the task.
function Get-CompilerVersion {
    $json = & dotnet msbuild $project -nologo -p:Configuration=Release -getProperty:RoslynTasksAssembly -getProperty:RoslynCompilerType
    if ($LASTEXITCODE -ne 0) {
        return 'unknown'
    }
    $properties = ($json -join "`n" | ConvertFrom-Json).Properties
    if ($properties.RoslynCompilerType -ne 'Custom' -or -not $properties.RoslynTasksAssembly) {
        return "the SDK's own ($($properties.RoslynCompilerType)), not Microsoft.Net.Compilers.Toolset"
    }
    $csc = Join-Path (Split-Path -Parent $properties.RoslynTasksAssembly) 'bincore\csc.dll'
    if (-not (Test-Path -LiteralPath $csc)) {
        $csc = Join-Path (Split-Path -Parent $properties.RoslynTasksAssembly) 'csc.exe'
    }
    if (-not (Test-Path -LiteralPath $csc)) {
        return "unknown, from $($properties.RoslynTasksAssembly)"
    }
    return [Diagnostics.FileVersionInfo]::GetVersionInfo($csc).ProductVersion
}

# The Microsoft.Net.Compilers.Toolset version Directory.Packages.props pins: the compiler of the committed file.
function Get-PinnedToolset {
    [xml]$packages = Get-Content -Raw -LiteralPath (Join-Path $repo 'Directory.Packages.props')
    $version = $packages.Project.ItemGroup.PackageVersion |
        Where-Object { $_.Include -eq 'Microsoft.Net.Compilers.Toolset' } |
        ForEach-Object { $_.Version }
    if ($version) {
        return $version
    }
    return 'none'
}

try {
    # Without incremental state: an output left by another compiler must not be copied as this build.
    & dotnet build $project -c Release --nologo -v quiet --no-incremental -o $output
    if ($LASTEXITCODE -ne 0) {
        Write-Error 'check-launcher-exe.ps1: the build of src\Unilens.Launcher failed'
    }
    $sdk = (& dotnet --version) -join ''
    $compiler = Get-CompilerVersion
    $pinned = Get-PinnedToolset
    Write-Output "SDK $sdk, compiler $compiler (Microsoft.Net.Compilers.Toolset $pinned)"
    $built = Join-Path $output 'unilens.exe'
    if ($Update) {
        Copy-Item -LiteralPath $built -Destination $committed -Force
        Write-Output "plugin\bin\unilens.exe updated: $(Get-Sha256 $committed)"
        exit 0
    }
    if (-not (Test-Path -LiteralPath $committed)) {
        Write-Output 'plugin\bin\unilens.exe is missing; run scripts\check-launcher-exe.ps1 -Update and commit it'
        exit 1
    }
    $builtHash = Get-Sha256 $built
    $committedHash = Get-Sha256 $committed
    if ($builtHash -ne $committedHash) {
        Write-Output "plugin\bin\unilens.exe ($committedHash) is not the build of src\Unilens.Launcher ($builtHash)."
        Write-Output "The committed file must be the build with Microsoft.Net.Compilers.Toolset $pinned, the compiler of Directory.Packages.props."
        Write-Output 'After a change of the launcher, its project or that package: run scripts\check-launcher-exe.ps1 -Update and commit plugin\bin\unilens.exe.'
        Write-Output 'Without one, the SDK changed the build: compare with the SDK of global.json.'
        exit 1
    }
    Write-Output "plugin\bin\unilens.exe is the build of src\Unilens.Launcher ($builtHash)"
    exit 0
}
finally {
    Remove-Item -LiteralPath $output -Recurse -Force -ErrorAction SilentlyContinue
}
