# Windows Agent Packaging & TLS Setup Guide

This guide covers building (or downloading) `TiaUt.Agent.Host.exe` as a standalone single-file Windows x64 executable and securing Linux <-> Windows gRPC traffic with **TLS + Bearer token authentication**.

> [!NOTE]
> Pre-built `TiaUt.Agent.Host-win-x64.zip` binaries (+ SHA-256 checksums) are also attached to every tagged release on [GitHub Releases](https://github.com/LasseHedeby/TiaUnitTest/releases/latest).

---

## 1. Build a Standalone Single-File `TiaUt.Agent.Host.exe`

On a Windows machine with the **.NET 11 SDK (x64)** installed, open PowerShell in `C:\TiaUnitTest`:

```powershell
# Allow local .ps1 scripts in this PowerShell window only (Windows defaults to Restricted)
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass

.\scripts\publish_agent_win.ps1 -CreateZip
```

What this produces:
* `dist\win-x64\TiaUt.Agent.Host.exe` — Self-contained single-file Windows x64 binary (no .NET runtime required on target PLCSIM hosts; IL trimming disabled so dynamic PLCSIM Advanced V8.0 API loading works reliably).
* `dist\TiaUt.Agent.Host-win-x64.zip` + `.sha256` checksum (when `-CreateZip` is passed).

*(Need a smaller binary on hosts that already have the .NET 11 runtime? Pass `-FrameworkDependent`.)*

> **Note:** No Siemens proprietary DLLs are bundled. At runtime, `TiaUt.Agent.Host.exe` automatically discovers `Siemens.Simatic.Simulation.Runtime.Api.x64.dll` from `C:\Program Files (x86)\Common Files\Siemens\PLCSIMADV\API\` (or via `--plcsim-api-path` / `TIAUT_PLCSIM_API_PATH`).

---

## 2. Generate a TLS Certificate (SAN-Enabled)

Because `grpcio` validates the server certificate's **Subject Alternative Name (SAN)** against the hostname or IP you pass in `--agent <host>:50051`, include your Windows hostname (e.g. `plcsim-agent.example.local`) and/or IP address in the SAN.

### Option A — One-Command PowerShell Helper on Windows (No OpenSSL Needed)

```powershell
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass

.\scripts\gen_tls_cert.ps1 `
  -DnsName "plcsim-agent.example.local" `
  -IpAddress "192.0.2.50" `
  -PfxPassword "<pfx-password>"
```

This creates:
* `certs\agent.pfx` — Keep private on the Windows host.
* `certs\agent-ca.pem` — Copy to your Linux/CI machine at `./certs/agent-ca.pem`.

*(Both `certs/` and `*.pfx`/`*.key` are ignored in `.gitignore`.)*

### Option B — OpenSSL (on Ubuntu)

```bash
mkdir -p certs
openssl req -x509 -newkey rsa:2048 -nodes -days 730 \
  -keyout certs/agent.key -out certs/agent-ca.pem \
  -subj "/CN=plcsim-agent.example.local" \
  -addext "subjectAltName=DNS:plcsim-agent.example.local,DNS:localhost,IP:192.0.2.50,IP:127.0.0.1"

openssl pkcs12 -export \
  -out certs/agent.pfx \
  -inkey certs/agent.key \
  -in certs/agent-ca.pem \
  -passout pass:<pfx-password>
```

Copy `certs/agent.pfx` to Windows and keep `certs/agent-ca.pem` on Ubuntu (never commit `.pfx` or `.key` files to Git).

---

## 3. Start the Agent with TLS + Bearer Auth (Windows)

Open Windows Firewall once (Administrator PowerShell):

```powershell
New-NetFirewallRule -DisplayName "TiaUnitTest Agent (gRPC 50051)" `
  -Direction Inbound -Protocol TCP -LocalPort 50051 -Action Allow
```

Start the standalone executable in the **same Windows user session and elevation level** as PLCSIM Advanced V8.0:

```powershell
$env:TIAUT_AUTH_TOKEN = "<strong-auth-token>"

.\dist\win-x64\TiaUt.Agent.Host.exe `
  --listen 0.0.0.0:50051 `
  --driver plcsim `
  --tls-pfx ".\certs\agent.pfx" `
  --tls-pfx-password "<pfx-password>"
```

---

## 4. Connect Over TLS from Linux / CI

Copy `agent-ca.pem` to `./certs/agent-ca.pem` and pass `--tls-ca` (or export `TIAUT_TLS_CA`):

```bash
export TIAUT_AGENT="plcsim-agent.example.local:50051"
export TIAUT_AUTH_TOKEN="<strong-auth-token>"
export TIAUT_TLS_CA="./certs/agent-ca.pem"

# Verify TLS + Bearer auth + PLCSIM Advanced V8.0 API detection
tiaut doctor

# Run declarative YAML suite across 3 parallel virtual PLCs
tiaut run examples/valve_control/test_valve.tiaut.yaml -j 3 --junit junit.xml

# Run pooled pytest suite
pytest examples/valve_control/test_valve_pytest.py \
  --tiaut-agent "$TIAUT_AGENT" \
  --tiaut-token "$TIAUT_AUTH_TOKEN" \
  --tiaut-tls-ca "$TIAUT_TLS_CA" \
  --tiaut-reset cold_restart -v
```

---

## 5. Production Tip: Interactive Session vs. Windows Service

`Siemens.Simatic.Simulation.Runtime.Manager.exe` communicates via local Windows IPC tied to the **interactive user session** (not Session 0). For a dedicated Windows CI worker VM:
* Configure auto-logon for a dedicated CI user account and launch `TiaUt.Agent.Host.exe` via a **Windows Task Scheduler logon task** ("Run only when user is logged on") rather than a Session 0 Windows Service.
* Ensure both `TiaUt.Agent.Host.exe` and PLCSIM Advanced Runtime Manager run at the **same elevation level** (check `Elevated (Admin)` in `tiaut doctor`).
