# Windows Agent Packaging & TLS Setup Guide

This guide covers building `TiaUt.Agent.Host.exe` as a standalone single-file Windows x64 executable and securing Linux <-> Windows gRPC traffic with **TLS + Bearer token authentication**.

---

## 1. Build a Standalone Single-File `TiaUt.Agent.Host.exe`

On a Windows machine with the **.NET 11 SDK (x64)** installed, run:

```powershell
cd C:\TiaUnitTest
.\scripts\publish_agent_win.ps1 -CreateZip
```

What this produces:
* `dist\win-x64\TiaUt.Agent.Host.exe` — Self-contained single-file Windows x64 binary (no .NET runtime required on target PLCSIM hosts; IL trimming disabled so dynamic PLCSIM Advanced API loading works reliably).
* `dist\TiaUt.Agent.Host-win-x64.zip` + `.sha256` checksum (when `-CreateZip` is passed).

*(Need a smaller binary on hosts that already have the .NET 11 runtime? Pass `-FrameworkDependent`.)*

> **Note:** No Siemens proprietary DLLs are bundled. At runtime, `TiaUt.Agent.Host.exe` automatically discovers `Siemens.Simatic.Simulation.Runtime.Api.x64.dll` from `C:\Program Files (x86)\Common Files\Siemens\PLCSIMADV\API\` (or via `--plcsim-api-path` / `TIAUT_PLCSIM_API_PATH`).

---

## 2. Generate a TLS Certificate (SAN-Enabled)

Because `grpcio` validates the server certificate's **Subject Alternative Name (SAN)** against the hostname or IP you pass in `--agent <host>:50051`, include your Windows hostname (e.g. `win11-tia21.home`) and/or IP address in the SAN.

### Option A — Pure PowerShell on Windows (No OpenSSL Needed)

Replace `win11-tia21.home` and `192.168.1.50` with your Windows host's DNS name and/or IP, and pick a PFX password:

```powershell
$dnsName = "win11-tia21.home"
$ipAddr  = "192.168.1.50"
$pfxPass = ConvertTo-SecureString "change-me-pfx-pass" -Force -AsPlainText
$outDir  = "C:\TiaUnitTest\certs"
New-Item -ItemType Directory -Path $outDir -Force | Out-Null

# 1. Create a 2-year self-signed server cert with SAN (DNS + IP)
$cert = New-SelfSignedCertificate `
  -Subject "CN=$dnsName" `
  -TextExtension @("2.5.29.17={text}DNS=$dnsName&DNS=localhost&IPAddress=$ipAddr&IPAddress=127.0.0.1") `
  -KeyAlgorithm RSA -KeyLength 2048 -HashAlgorithm SHA256 `
  -KeyExportPolicy Exportable `
  -NotAfter (Get-Date).AddYears(2) `
  -CertStoreLocation "Cert:\CurrentUser\My"

# 2. Export PFX (private key + cert) for the Windows Agent (Kestrel)
Export-PfxCertificate -Cert $cert -FilePath "$outDir\agent.pfx" -Password $pfxPass | Out-Null

# 3. Export public PEM certificate for Linux clients (--tls-ca)
$base64 = [Convert]::ToBase64String($cert.RawData, [Base64FormattingOptions]::InsertLineBreaks)
@(
  "-----BEGIN CERTIFICATE-----"
  $base64
  "-----END CERTIFICATE-----"
) | Set-Content -Path "$outDir\agent-ca.pem" -Encoding ascii

Write-Host "Exported $outDir\agent.pfx (keep on Windows) and $outDir\agent-ca.pem (copy to Linux)."
```

### Option B — OpenSSL (on Ubuntu)

```bash
mkdir -p certs
openssl req -x509 -newkey rsa:2048 -nodes -days 730 \
  -keyout certs/agent.key -out certs/agent-ca.pem \
  -subj "/CN=win11-tia21.home" \
  -addext "subjectAltName=DNS:win11-tia21.home,DNS:localhost,IP:192.168.1.50,IP:127.0.0.1"

openssl pkcs12 -export \
  -out certs/agent.pfx \
  -inkey certs/agent.key \
  -in certs/agent-ca.pem \
  -passout pass:change-me-pfx-pass
```

Copy `agent.pfx` to Windows and keep `agent-ca.pem` on Ubuntu (never commit `.pfx` or `.key` files to Git!).

---

## 3. Start the Agent with TLS + Bearer Auth (Windows)

Open Windows Firewall once (Administrator PowerShell):

```powershell
New-NetFirewallRule -DisplayName "TiaUnitTest Agent (gRPC 50051)" `
  -Direction Inbound -Protocol TCP -LocalPort 50051 -Action Allow
```

Start the standalone executable in the **same Windows user session** as PLCSIM Advanced V8.0:

```powershell
$env:TIAUT_AUTH_TOKEN = "replace-with-strong-secret"

.\dist\win-x64\TiaUt.Agent.Host.exe `
  --listen 0.0.0.0:50051 `
  --driver plcsim `
  --tls-pfx "C:\TiaUnitTest\certs\agent.pfx" `
  --tls-pfx-password "change-me-pfx-pass"
```

---

## 4. Connect Over TLS from Linux / CI

Pass `--tls-ca` (or set `TIAUT_TLS_CA=/path/to/agent-ca.pem`):

```bash
export TIAUT_AGENT="win11-tia21.home:50051"
export TIAUT_AUTH_TOKEN="replace-with-strong-secret"
export TIAUT_TLS_CA="$HOME/certs/agent-ca.pem"

# Verify TLS + auth + PLCSIM Advanced V8.0 status
tiaut doctor

# Run declarative YAML suite
tiaut run examples/valve_control/test_valve.tiaut.yaml -j 3 --junit junit.xml

# Run pytest suite
pytest examples/valve_control/test_valve_pytest.py \
  --tiaut-agent "$TIAUT_AGENT" \
  --tiaut-token "$TIAUT_AUTH_TOKEN" \
  --tiaut-tls-ca "$TIAUT_TLS_CA" -v
```

---

## 5. Production Tip: Interactive Session vs. Windows Service

`Siemens.Simatic.Simulation.Runtime.Manager.exe` communicates via local Windows IPC tied to the **interactive user session** (not Session 0). For a dedicated Windows CI worker VM:
* Configure auto-logon for a dedicated CI user account and launch `TiaUt.Agent.Host.exe` via a **Windows Task Scheduler logon task** ("Run only when user is logged on") rather than a Session 0 Windows Service.
* Ensure both `TiaUt.Agent.Host.exe` and PLCSIM Advanced Runtime Manager run at the **same elevation level** (check `Elevated (Admin)` in `tiaut doctor`).
