# Automated TIA Portal Openness Build & VSMC Pipeline (Phase 3)

Phase 3 lets you compile standalone `.scl` / `.db` / `.udt` files (or an existing TIA Portal project) headlessly via **TIA Portal V20/V21 Openness**, download to a temporary **S7-PLCSIM Advanced V8.0** instance, and snapshot a cached **`.vsmc.zip`**—all triggered from **Ubuntu Linux or CI** with `tiaut build`.

---

## 1. One-Time Windows Host Prerequisites

1. **Add your Windows user to the `Siemens TIA Openness` local group** (Administrator PowerShell, then sign out and back in once):
   ```powershell
   Add-LocalGroupMember -Group "Siemens TIA Openness" -Member $env:USERNAME
   ```
2. **Build the Agent + Openness Worker:**
   ```powershell
   Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass
   .\scripts\publish_agent_win.ps1
   ```
   This builds both `dist\win-x64\TiaUt.Agent.Host.exe` (`.NET 11`) and `dist\win-x64\TiaUt.Builder.Openness.exe` (`.NET Framework 4.8` x64, compatible with TIA V21 modular `PublicAPI\V21\net48\` and TIA V17–V20 monolithic `Siemens.Engineering.dll`).
3. **Whitelist `TiaUt.Builder.Openness.exe` in the TIA Openness Firewall** (Administrator PowerShell—re-run whenever you rebuild `TiaUt.Builder.Openness.exe`):
   ```powershell
   .\scripts\register_openness_whitelist.ps1 -TiaVersion "21.0"
   ```
4. **Create a Read-Only Template TIA Project (60 seconds, one time):**
   * Create a folder, e.g. `C:\TiaUnitTest\templates\`.
   * In TIA Portal V21, create a clean project `C:\TiaUnitTest\templates\Empty_S7_1500\Empty_S7_1500.ap21` containing one **standard (non-F) S7-1500 CPU** (e.g., `CPU 1515-2 PN` or `CPU 1511-1 PN`), and optionally `Empty_S7_1200_G2` for S7-1200 G2.
     > **Important (Fail-Safe CPUs):** Siemens TIA Portal Openness strictly prohibits downloading fail-safe (`S7-1500F` / `S7-1200F`) data via API (`"Loading or overloading fail-safe data in Openness is not permitted."`). Use a standard non-F CPU in your unit-test template project (or disable F-capability under **Device Configuration -> Properties -> Fail-safe -> F-activation**).
   * Configure `X1` IP address to `192.168.0.1` / `255.255.255.0` (matching `--plcsim-ip`).
   * Keep **"Only allow secure PG/PC and HMI communication" ENABLED** — `TiaUt.Builder.Openness` handles the TLS certificate trust handshake automatically via `ConnectionConfiguration.OnlineLegitimation` (`TlsVerificationConfigurationSelection.Trusted`).
   * Set Access Level to **Full access (no protection)** on the template CPU.
   * Enable **Project Properties -> Protection -> Support simulation during block compilation**.
   * Save and close TIA Portal. TiaUnitTest **never modifies** your template project—every build copies it into a disposable temp workspace and deletes the copy afterward.

---

## 2. Start the Windows Agent with Openness Enabled

`BuildService` is **disabled by default** and requires `--enable-openness` and `--template-dir`. By default, `TiaUnitTest` uses **TCP/IP Single Adapter (`Siemens PLCSIM Virtual Ethernet Adapter`)** (`--plcsim-interface tcpip`, `--plcsim-ip 192.168.0.1`) so TCP socket, MQTT, OPC UA, and WinCC Unified HMI simulations work seamlessly (pass `--plcsim-ip` matching your template CPU's IP, and ensure Windows' `Siemens PLCSIM Virtual Ethernet Adapter` shares that subnet):

```powershell
.\dist\win-x64\TiaUt.Agent.Host.exe `
  --listen 0.0.0.0:50051 `
  --driver plcsim `
  --auth-token "<strong-auth-token>" `
  --tls-pfx ".\certs\agent.pfx" `
  --tls-pfx-password "<pfx-password>" `
  --enable-openness `
  --template-dir "C:\TiaUnitTest\templates" `
  --plcsim-interface tcpip `
  --plcsim-ip "192.168.0.1"
```

---

## 3. Build & Test Remotely from Ubuntu Linux

```bash
export TIAUT_AGENT="plcsim-agent.example.local:50051"
export TIAUT_AUTH_TOKEN="<strong-auth-token>"
export TIAUT_TLS_CA="./certs/agent-ca.pem"

# 1. Verify Openness is enabled and inspect whitelisted templates
tiaut doctor
tiaut build --list-templates

# 2. Build a VSMC snapshot directly from standalone .scl files + auto-generated harness
tiaut build examples/valve_control/ValveControl.scl examples/valve_control/ScaleLinear.scl \
  --auto-harness --prefix DemoTest \
  --template Empty_S7_1500 \
  --cpu S7_1500 \
  -o ./generated_harness/demo_built.vsmc.zip

# 3. Execute the unit test suite against the Openness-built VSMC (both ScaleLinear FC & ValveControl FB)
tiaut run examples/valve_control/test_demo_openness.tiaut.yaml \
  --vsmc ./generated_harness/demo_built.vsmc.zip
```

### Build Caching
* Every build computes a deterministic **Build-Input SHA-256** across all source files, CPU family, template ID, and PLC name.
* If the sources have not changed, `tiaut build` hits the Windows Agent's `build-cache.json` and returns the cached `vsmc_sha256` in milliseconds without launching TIA Portal.
* Pass `--force` to bypass the cache and force a fresh TIA Portal compile & download.
