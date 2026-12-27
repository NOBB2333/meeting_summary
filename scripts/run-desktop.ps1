#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Build and launch OpenCap (AwAUI) Desktop locally.
.EXAMPLE
    pwsh -File scripts/run-desktop.ps1
    pwsh -File scripts/run-desktop.ps1 -Configuration Debug
    pwsh -File scripts/run-desktop.ps1 -Flavor Production
#>
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [ValidateSet('Development', 'Production')]
    [string]$Flavor = 'Development',
    [switch]$NoRestore,
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$AppArgs
)

$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src/OpenCap.App/OpenCap.App.csproj'

$buildArgs = @('run', '--project', $project, '-c', $Configuration, "-p:OpenCapBuildFlavor=$Flavor")
if ($IsMacOS) {
    $buildArgs += '-p:OpenCapTargetOS=macOS'
}
if ($NoRestore) {
    $buildArgs += '--no-restore'
}
if ($AppArgs -and $AppArgs.Count -gt 0) {
    $buildArgs += '--'
    $buildArgs += $AppArgs
}

Push-Location $root
try {
    & dotnet @buildArgs
    exit $LASTEXITCODE
}
finally {
    Pop-Location
}
