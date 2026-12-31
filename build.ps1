using namespace System.IO
using namespace System.Runtime.InteropServices

#Requires -Version 7.4

[CmdletBinding()]
param(
    [Parameter()]
    [ValidateSet('Debug', 'Release')]
    [string]
    $Configuration = 'Debug',

    [Parameter()]
    [ValidateSet('Build', 'BuildModule', 'BuildAdapter', 'Test')]
    [string]
    $Task = 'Build',

    [Parameter()]
    [Version]
    $PowerShellVersion = $PSVersionTable.PSVersion,

    [Parameter()]
    [Architecture]
    $PowerShellArch = [RuntimeInformation]::ProcessArchitecture,

    [Parameter()]
    [string]
    $ModuleNupkg,

    [Parameter()]
    [string]
    $AdapterBinary,

    # Builds the debug adapter for Linux in a container with the oldest version
    # of this libc that is supported, the default builds it on this machine.
    [Parameter()]
    [ValidateSet('glibc', 'musl')]
    [string]
    $AdapterLibc
)

$ErrorActionPreference = 'Stop'

. ([Path]::Combine($PSScriptRoot, "tools", "common.ps1"))

$manifestPath = ([Path]::Combine($PSScriptRoot, 'manifest.psd1'))
$Manifest = [Manifest]::new($Configuration, $PowerShellVersion, $PowerShellArch, $manifestPath)

if ($AdapterLibc) {
    $Manifest.SetAdapterLibc($AdapterLibc)
}

if ($ModuleNupkg) {
    # Only the nupkg contents should be present, not a previous build.
    Remove-Item -LiteralPath $Manifest.ReleasePath -Recurse -Force
    Write-Host "Expanding module nupkg to '$($Manifest.ReleasePath)'" -ForegroundColor Cyan
    Expand-Nupkg -Path $ModuleNupkg -DestinationPath $Manifest.ReleasePath
}

if ($AdapterBinary) {
    Write-Host "Copying debug adapter to '$($Manifest.AdapterPath)'" -ForegroundColor Cyan
    Copy-AdapterBinary -Path $AdapterBinary -DestinationPath $Manifest.AdapterPath
}

Write-Host "Installing PowerShell dependencies" -ForegroundColor Cyan
$deps = $Task -eq 'Test' ? $Manifest.TestRequirements : $Manifest.BuildRequirements
$deps | Install-BuildDependencies

$buildScript = [Path]::Combine($PSScriptRoot, "tools", "InvokeBuild.ps1")
$invokeBuildSplat = @{
    Task = $Task
    File = $buildScript
    Manifest = $manifest
}
Invoke-Build @invokeBuildSplat
