<#
.SYNOPSIS
    Registers TiaUt.Builder.Openness.exe in the Siemens TIA Portal Openness Firewall whitelist.

.DESCRIPTION
    Computes the Base64-encoded SHA-256 hash and UTC timestamp of TiaUt.Builder.Openness.exe
    and writes the registry entry under HKLM:\SOFTWARE\Siemens\Automation\Openness\<Version>\Whitelist\
    so headless CI builds do not block on the interactive TIA Portal Openness Firewall prompt.
    Requires Administrator privileges.

.EXAMPLE
    .\scripts\register_openness_whitelist.ps1 -ExePath "C:\TiaUnitTest\dist\win-x64\TiaUt.Builder.Openness.exe" -TiaVersion "21.0"
#>
[CmdletBinding()]
param(
    [string]$ExePath = "dist\win-x64\TiaUt.Builder.Openness.exe",

    [string]$TiaVersion = "21.0"
)

$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$FullExePath = if ([System.IO.Path]::IsPathRooted($ExePath)) { $ExePath } else { Join-Path $RepoRoot $ExePath }
if (-not (Test-Path $FullExePath)) {
    throw "Executable not found: $FullExePath. Run .\scripts\publish_agent_win.ps1 first."
}

$FullExePath = (Resolve-Path $FullExePath).Path
$FileName = Split-Path $FullExePath -Leaf

$sha256 = [System.Security.Cryptography.SHA256]::Create()
$stream = [System.IO.File]::OpenRead($FullExePath)
try {
    $hashBytes = $sha256.ComputeHash($stream)
} finally {
    $stream.Dispose()
    $sha256.Dispose()
}
$base64Hash = [Convert]::ToBase64String($hashBytes)
$utcModified = (Get-Item $FullExePath).LastWriteTimeUtc.ToString("yyyy/MM/dd HH:mm:ss.fff")

$regKey = "HKLM:\SOFTWARE\Siemens\Automation\Openness\$TiaVersion\Whitelist\$FileName\Entry"
New-Item -Path $regKey -Force | Out-Null
Set-ItemProperty -Path $regKey -Name "Path" -Value $FullExePath -Type String
Set-ItemProperty -Path $regKey -Name "DateModified" -Value $utcModified -Type String
Set-ItemProperty -Path $regKey -Name "FileHash" -Value $base64Hash -Type String

Write-Host "Whitelisted in TIA Portal Openness $TiaVersion Firewall:" -ForegroundColor Green
Write-Host "  Registry Key : $regKey"
Write-Host "  Path         : $FullExePath"
Write-Host "  DateModified : $utcModified"
Write-Host "  FileHash     : $base64Hash"
