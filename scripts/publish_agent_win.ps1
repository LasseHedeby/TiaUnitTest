<#
.SYNOPSIS
    Publishes TiaUt.Agent.Host as a standalone single-file Windows x64 executable.

.DESCRIPTION
    Builds a self-contained single-file TiaUt.Agent.Host.exe (win-x64) that runs on any
    Windows x64 machine with S7-PLCSIM Advanced V8.0+ without requiring a separate .NET
    runtime installation. Disables IL trimming to preserve reflection-based PLCSIM Advanced
    API loading and gRPC service activation.

.PARAMETER Configuration
    Build configuration (default: Release).

.PARAMETER OutputDir
    Output directory relative to repository root (default: dist\win-x64).

.PARAMETER FrameworkDependent
    If set, builds a smaller executable that requires the .NET 11 runtime on the target host.

.PARAMETER CreateZip
    If set, creates a versioned release zip and SHA-256 checksum alongside the executable.

.EXAMPLE
    .\scripts\publish_agent_win.ps1
    .\scripts\publish_agent_win.ps1 -CreateZip
    .\scripts\publish_agent_win.ps1 -FrameworkDependent
#>
[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",

    [string]$OutputDir = "dist\win-x64",

    [switch]$FrameworkDependent,

    [switch]$CreateZip
)

$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$ProjectPath = Join-Path $RepoRoot "agent\src\TiaUt.Agent.Host\TiaUt.Agent.Host.csproj"
$OpennessProjectPath = Join-Path $RepoRoot "agent\src\TiaUt.Builder.Openness\TiaUt.Builder.Openness.csproj"
$PublishPath = if ([System.IO.Path]::IsPathRooted($OutputDir)) {
    $OutputDir
} else {
    Join-Path $RepoRoot $OutputDir
}

if (-not (Test-Path $ProjectPath)) {
    throw "Project file not found: $ProjectPath"
}

$SelfContained = if ($FrameworkDependent) { "false" } else { "true" }
Write-Host "Publishing TiaUt.Agent.Host (win-x64, $Configuration, SelfContained=$SelfContained)..." -ForegroundColor Cyan

if (Test-Path $PublishPath) {
    Remove-Item -Path $PublishPath -Recurse -Force
}

$publishArgs = @(
    "publish", $ProjectPath,
    "-c", $Configuration,
    "-r", "win-x64",
    "--self-contained", $SelfContained,
    "-o", $PublishPath,
    "-p:PublishSingleFile=true",
    "-p:IncludeNativeLibrariesForSelfExtract=true",
    "-p:PublishTrimmed=false",
    "-p:DebugType=None",
    "-p:DebugSymbols=false"
)

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish (Host) failed with exit code $LASTEXITCODE"
}

if (Test-Path $OpennessProjectPath) {
    Write-Host "Building TiaUt.Builder.Openness (net48 x64) alongside Agent..." -ForegroundColor Cyan
    & dotnet build $OpennessProjectPath -c $Configuration -p:Platform=x64 -o $PublishPath
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build (Openness worker) failed with exit code $LASTEXITCODE"
    }
}

$ExePath = Join-Path $PublishPath "TiaUt.Agent.Host.exe"
if (-not (Test-Path $ExePath)) {
    throw "Expected executable not found at $ExePath"
}

$SizeMb = [Math]::Round((Get-Item $ExePath).Length / 1MB, 2)
$Hash = (Get-FileHash -Path $ExePath -Algorithm SHA256).Hash.ToLowerInvariant()

Write-Host ""
Write-Host "Publish succeeded!" -ForegroundColor Green
Write-Host "  Executable : $ExePath ($SizeMb MB)"
Write-Host "  SHA-256    : $Hash"

if ($CreateZip) {
    $ZipPath = Join-Path (Split-Path $PublishPath -Parent) "TiaUt.Agent.Host-win-x64.zip"
    if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }
    Compress-Archive -Path (Join-Path $PublishPath "*") -DestinationPath $ZipPath -Force
    $ZipHash = (Get-FileHash -Path $ZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    "$ZipHash  $(Split-Path $ZipPath -Leaf)" | Set-Content -Path "$ZipPath.sha256" -Encoding ascii
    Write-Host "  Release Zip: $ZipPath"
    Write-Host "  Zip SHA-256: $ZipHash"
}

Write-Host ""
Write-Host "Run on Windows (same user session as PLCSIM Advanced V8.0):" -ForegroundColor Yellow
Write-Host "  `"$ExePath`" --listen 0.0.0.0:50051 --driver plcsim --auth-token `"<secret>`""
