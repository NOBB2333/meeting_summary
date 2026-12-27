#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Publish and optionally archive self-contained OpenCap Desktop packages for Windows and macOS (.NET 11 + AwAUI).
.EXAMPLE
    pwsh -File scripts/package-release.ps1 -Rid win-x64 -Version 3.0.0
    pwsh -File scripts/package-release.ps1 -Rid win-arm64 -Version 3.0.0
    pwsh -File scripts/package-release.ps1 -Rid win-x64 -OutputDir release -FolderName OpenCap -ModelsSourceDir models -SkipArchive
#>
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('win-x64', 'win-arm64', 'osx-arm64', 'osx-x64')]
    [string]$Rid,
    [string]$Version = '3.0.1',
    [ValidateSet('Development', 'Production')]
    [string]$Flavor = 'Production',
    [string]$OutputDir = 'dist',
    [string]$FolderName = '',
    [string]$ModelsSourceDir = '',
    [switch]$SkipArchive
)

$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

$Version = $Version.Trim().TrimStart('v')
if ([string]::IsNullOrWhiteSpace($Version)) {
    throw 'Version cannot be empty.'
}

$root = Split-Path -Parent $PSScriptRoot
$dist = if ([IO.Path]::IsPathRooted($OutputDir)) { $OutputDir } else { Join-Path $root $OutputDir }

Push-Location $root
try {
    if ($Rid.StartsWith('osx-')) {
        $macArgs = @()
        if ($SkipArchive) { $macArgs += '--no-archive' }
        $macArgs += @($Rid, $Version, $Flavor, $dist)
        & bash (Join-Path $root 'scripts/package-macos-app.sh') @macArgs
        if ($LASTEXITCODE -ne 0) { throw "package-macos-app.sh failed with exit code $LASTEXITCODE" }
        return
    }

    $resolvedFolderName = if ([string]::IsNullOrWhiteSpace($FolderName)) { "OpenCap-$Version-$Rid" } else { $FolderName.Trim() }
    if ([string]::IsNullOrWhiteSpace($resolvedFolderName) -or $resolvedFolderName.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0) {
        throw "Invalid FolderName: '$FolderName'"
    }

    $stageBase = Join-Path $root "artifacts/publish/$Rid"
    $stageDir = if ($SkipArchive) { Join-Path $dist $resolvedFolderName } else { Join-Path $stageBase $resolvedFolderName }

    if ($SkipArchive) {
        if (Test-Path $stageDir) {
            Get-ChildItem -Path $stageDir -Force | Where-Object {
                -not ([string]::IsNullOrWhiteSpace($ModelsSourceDir) -and $_.Name -eq 'models')
            } | Remove-Item -Recurse -Force
        }
    }
    else {
        if (Test-Path $stageBase) { Remove-Item $stageBase -Recurse -Force }
    }

    New-Item -ItemType Directory -Force -Path $dist | Out-Null
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

    # Enable NativeAOT automatically for native-arch Windows builds (0 managed DLLs, ~35% smaller ZIP).
    # Cross-arch builds (e.g. win-arm64 on win-x64 runner) fall back to PublishTrimmed=partial.
    $hostArch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
    $targetArch = if ($Rid -eq 'win-arm64') { 'arm64' } else { 'x64' }
    $aotSetting = if ([string]::IsNullOrWhiteSpace($env:OPENCAP_AOT)) { 'auto' } else { $env:OPENCAP_AOT.Trim().ToLowerInvariant() }
    $useAot = if ($aotSetting -eq 'auto') { $hostArch -eq $targetArch } else { $aotSetting -eq 'true' }
    $publishMode = if ($useAot) { 'NativeAOT' } else { 'self-contained+trimmed' }

    Write-Host "==> Publishing OpenCap Release ($Rid, v$Version, $Flavor, $publishMode)..."
    # Pass OpenCapTargetOS and OpenCapFFmpegRid globally so ProjectReferences (OpenCap.Platform / OpenCap.Media)
    # compile and bundle the exact target architecture (including win-arm64 cross-builds on win-x64 runners).
    $publishArgs = @(
        'publish', 'src/OpenCap.App/OpenCap.App.csproj',
        '-c', 'Release',
        '-r', $Rid,
        '--self-contained', 'true',
        '-p:OpenCapTargetOS=Windows',
        "-p:OpenCapBuildFlavor=$Flavor",
        "-p:OpenCapFFmpegRid=$Rid",
        "-p:Version=$Version",
        '-p:DebugType=None',
        '-p:DebugSymbols=false'
    )
    if ($useAot) {
        $publishArgs += @(
            '-p:PublishAot=true',
            '-p:StripSymbols=true',
            '-p:IlcGenerateStackTraceData=false',
            '-p:IlcOptimizationPreference=Size'
        )
    }
    else {
        $publishArgs += @(
            '-p:PublishTrimmed=true',
            '-p:TrimMode=partial'
        )
    }
    $publishArgs += @('-o', $stageDir)
    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

    $exePath = Join-Path $stageDir 'OpenCap.exe'
    if (-not (Test-Path $exePath -PathType Leaf)) {
        throw "Expected published executable not found: $exePath"
    }

    Get-ChildItem -Path $stageDir -Include '*.pdb', '*.dbg', '*.xml' -Recurse -File | Remove-Item -Force

    if (-not [string]::IsNullOrWhiteSpace($ModelsSourceDir)) {
        $resolvedModelsDir = if ([IO.Path]::IsPathRooted($ModelsSourceDir)) { $ModelsSourceDir } else { Join-Path $root $ModelsSourceDir }
        if (-not (Test-Path $resolvedModelsDir -PathType Container)) {
            throw "ModelsSourceDir not found: $resolvedModelsDir"
        }
        $targetModelsDir = Join-Path $stageDir 'models'
        New-Item -ItemType Directory -Force -Path $targetModelsDir | Out-Null
        Copy-Item -Path (Join-Path $resolvedModelsDir '*') -Destination $targetModelsDir -Recurse -Force
        Write-Host "Copied models to: $targetModelsDir"
    }

    if ($SkipArchive) {
        Write-Host "Published standalone folder: $stageDir"
        return
    }

    $zipPath = Join-Path $dist "$resolvedFolderName.zip"
    $shaPath = "$zipPath.sha256"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    if (Test-Path $shaPath) { Remove-Item $shaPath -Force }

    Compress-Archive -Path $stageDir -DestinationPath $zipPath -CompressionLevel Optimal
    $hash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $zipName = Split-Path -Leaf $zipPath
    [IO.File]::WriteAllText($shaPath, "$hash  $zipName`n", [Text.UTF8Encoding]::new($false))

    Write-Host "Packaged: $zipPath"
    Write-Host "Checksum: $shaPath ($hash)"
}
finally {
    Pop-Location
}
