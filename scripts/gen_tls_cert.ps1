<#
.SYNOPSIS
    Generates a SAN-enabled self-signed TLS certificate pair (.pfx for Windows Agent, .pem for Linux clients).

.EXAMPLE
    .\scripts\gen_tls_cert.ps1 -DnsName "plcsim-agent.example.local" -IpAddress "192.0.2.50" -PfxPassword "<pfx-password>"
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$DnsName,

    [string]$IpAddress = "",

    [Parameter(Mandatory = $true)]
    [string]$PfxPassword,

    [string]$OutputDir = "certs",

    [int]$ValidDays = 730
)

$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$TargetDir = if ([System.IO.Path]::IsPathRooted($OutputDir)) { $OutputDir } else { Join-Path $RepoRoot $OutputDir }
New-Item -ItemType Directory -Path $TargetDir -Force | Out-Null

$sanParts = @("DNS=$DnsName", "DNS=localhost", "IPAddress=127.0.0.1")
if (-not [string]::IsNullOrWhiteSpace($IpAddress)) {
    $sanParts += "IPAddress=$IpAddress"
}
$sanExtension = "2.5.29.17={text}" + ($sanParts -join "&")

$cert = New-SelfSignedCertificate `
    -Subject "CN=$DnsName" `
    -TextExtension @($sanExtension) `
    -KeyAlgorithm RSA `
    -KeyLength 2048 `
    -HashAlgorithm SHA256 `
    -KeyExportPolicy Exportable `
    -NotAfter (Get-Date).AddDays($ValidDays) `
    -CertStoreLocation "Cert:\CurrentUser\My"

$pfxPath = Join-Path $TargetDir "agent.pfx"
$pemPath = Join-Path $TargetDir "agent-ca.pem"
$securePass = ConvertTo-SecureString $PfxPassword -Force -AsPlainText

Export-PfxCertificate -Cert $cert -FilePath $pfxPath -Password $securePass | Out-Null

$base64 = [Convert]::ToBase64String($cert.RawData, [Base64FormattingOptions]::InsertLineBreaks)
@(
    "-----BEGIN CERTIFICATE-----"
    $base64
    "-----END CERTIFICATE-----"
) | Set-Content -Path $pemPath -Encoding ascii

Write-Host "Generated TLS certificates:" -ForegroundColor Green
Write-Host "  Windows Agent PFX : $pfxPath  (keep private on Windows)"
Write-Host "  Client CA PEM     : $pemPath  (copy to Linux/CI and pass via --tls-ca)"
