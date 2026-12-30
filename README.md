<p align="center">
  <img src="docs/assets/logo.png" alt="TiaUnitTest logo" width="160" />
</p>

<h1 align="center">TiaUnitTest (<code>tiaut</code>)</h1>

<p align="center">
  Cross-platform (<strong>Linux &amp; Windows</strong>) open-source unit testing framework for <strong>Siemens SIMATIC S7-1500 &amp; S7-1200 G2</strong> PLCs backed by <strong>S7-PLCSIM Advanced V8.0+</strong> — designed as an open-source alternative to <strong>TIA Portal Test Suite</strong>.
</p>

<p align="center">
  <a href="https://github.com/LasseHedeby/TiaUnitTest/releases/latest"><img src="https://img.shields.io/github/v/release/LasseHedeby/TiaUnitTest?label=Release&color=009999" alt="Release" /></a>
  <a href="https://github.com/LasseHedeby/TiaUnitTest/actions/workflows/ci.yml"><img src="https://github.com/LasseHedeby/TiaUnitTest/actions/workflows/ci.yml/badge.svg" alt="CI" /></a>
  <img src="https://img.shields.io/badge/Platform-SIMATIC%20S7--1500%20%7C%20S7--1200%20G2-009999?logo=siemens&logoColor=white" alt="Platform: SIMATIC S7-1500 & S7-1200 G2" />
  <img src="https://img.shields.io/badge/PLCSIM%20Advanced-V8.0%2B-007d87" alt="PLCSIM Advanced V8.0+" />
  <img src="https://img.shields.io/badge/Python-3.11%2B-3776ab?logo=python&logoColor=white" alt="Python 3.11+" />
  <img src="https://img.shields.io/badge/.NET-11%20(x64)-512bd4?logo=dotnet&logoColor=white" alt=".NET 11 x64" />
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-blue.svg" alt="License: MIT" /></a>
</p>

---

> [!WARNING]
> **Proof of Concept (`< v1.0`):** TiaUnitTest is currently an early Proof of Concept (`v0.2.x`) and is **not production-ready** before the first full publish (`>= v1.0`). APIs, gRPC schemas, YAML DSL syntax, and PLCSIM Advanced / TIA Openness internals may change without notice, and it has not been qualified for live industrial or safety-relevant environments.

---

## Architecture

Because **S7-PLCSIM Advanced** is Windows-only, TiaUnitTest separates cross-platform test orchestration from Windows simulation execution over **gRPC / Protobuf (HTTP/2 + TLS + Bearer Auth)**:

```mermaid
flowchart LR
    subgraph Client ["Linux / Windows / macOS"]
        YAML["*.tiaut.yaml Suites"]
        PYTEST["pytest Suites"]
        CLI["tiaut CLI & PlcSession"]
        YAML --> CLI
        PYTEST --> CLI
    end

    CLI <== "gRPC / Protobuf\n(TLS + Bearer Auth)" ==> HOST

    subgraph Win ["Windows x64 Simulation Host"]
        HOST["TiaUt.Agent.Host.exe\n(.NET 11 Single-File)"]
        BUILD["TiaUt.Builder.Openness.exe\n(.NET Fx 4.8 x64, Optional)"]
        CACHE["SHA-256 VSMC & Build Cache\n& Isolated Sessions"]
        DRV["PlcSimAdvDriver\n(Dynamic V8.0+ API Loader)"]
        PLCSIM["S7-PLCSIM Advanced\nRuntime Manager (<= 16 PLCs)"]
        HOST --> BUILD
        HOST --> CACHE
        HOST --> DRV
        BUILD <--> PLCSIM
        DRV <--> PLCSIM
    end
```

* **Cross-platform Python CLI & SDK (`tiaut` + `pytest-tiaut`)** — Runs on Linux, Windows, and macOS. Supports both **declarative YAML suites** (`*.tiaut.yaml`, TIA Portal Test Suite-style) and **code-first `pytest` suites**, emitting live progress output, Rich console tables, **JUnit XML**, and JSON reports.
* **Standalone Windows x64 Simulation Agent (`TiaUt.Agent.Host.exe`)** — Built on **.NET 11**. Dynamically discovers and loads `Siemens.Simatic.Simulation.Runtime.Api.x64.dll` from your local PLCSIM Advanced V8.0+ installation (**zero proprietary Siemens DLLs are redistributed**), manages up to **16 concurrent isolated virtual PLC sessions** with TTL lease cleanup, and boots clean PLC state from cached **Virtual SIMATIC Memory Card (`.vsmc.zip`)** archives.

---

## Key Capabilities (PoC `v0.2.0`)

* **Automated Headless TIA Portal V20/V21 Openness Build Pipeline (`tiaut build`):**
  * Compiles standalone `.scl` / `.db` / `.udt` files (with optional `--auto-harness` generation) from **Linux or CI** via an isolated `.NET Framework 4.8` x64 Openness worker (`TiaUt.Builder.Openness.exe`) against read-only template projects.
  * Downloads Hardware + Software over **TCP/IP Single Adapter (`Siemens PLCSIM Virtual Ethernet Adapter`)** while keeping **Secure PG/PC & HMI communication enabled** (auto-handling `OnlineLegitimation` / `TlsVerificationConfiguration` TLS trust), flushes a clean VSMC snapshot, and caches builds by **Build-Input SHA-256** for instant repeat hits.
* **S7-1500 & S7-1200 G2 Support:** Native support via S7-PLCSIM Advanced V8.0+ (classic S7-1200 G1 is not supported by PLCSIM Advanced).
* **Fast VSMC Snapshot Caching:** SHA-256 content-addressed streaming upload, zip-slip-protected per-session `StoragePath` extraction, and `snapshot_restore` or `cold_restart` isolation between test cases—no TIA Portal needed at test runtime.
* **Deterministic Cycle & Virtual-Time Stepping:**
  * Boots virtual CPUs directly into `SingleStep_C` at **Cycle 0** before `Run()` so zero free-running OB1 scans leak before Step 1.
  * `run_cycles` steps exact OB1 scan cycles via `RunToNextSyncPoint()` + `OnSyncPointReached`.
  * `run_time` advances deterministic virtual time via `TimespanSynchronized_C` (`StartProcessing` + `in_TimeSinceLastSyncPoint_ns` accumulation + `ScaleFactor` acceleration)—immune to host CPU load even under parallel execution.
  * Batched `ExecuteStep` RPC (`Write -> Advance -> Read`) minimizes LAN latency.
* **Automatic Native PLC Type Coercion:** Reads authoritative tag metadata from `TagInfos` (`in_IsHMIVisibleOnly = false`) and automatically coerces YAML/Python literals to the compiled PLC type (`Bool`, `SInt`/`Int`/`DInt`/`LInt`, `USInt`/`UInt`/`UDInt`/`ULInt`, `Byte`/`Word`/`DWord`/`LWord`, `Real`/`LReal`, `Time`, `String`) while accepting both TIA-quoted (`"InstValve".openCmd`) and PLCSIM-unquoted (`InstValve.openCmd`) paths.
* **Both Test Authoring Styles on One Engine:**
  * **Declarative YAML (`*.tiaut.yaml`):** `$var` tag aliases, `approx` float tolerance matchers (`CC018` / `PLC-SE007`), live progress spinner, and parallel sharding (`-j 1..16`).
  * **Code-First `pytest` (`pytest-tiaut`):** `@pytest.mark.tiaut`, fast session-pooled `plc` fixture (`--tiaut-session-scope=pool|function`, `--tiaut-reset`), parameterization, `wait_until`, and `pytest-xdist` (`-n auto`) compatibility.
* **Cross-Platform SCL Test Harness Generator (`tiaut gen-harness`):** Parses standalone `.scl` `FB` and pure `FC` interfaces and emits pure 7-bit ASCII, Siemens Style Guide V2.1.0 & Clean Code (`CC001`–`CC032`) compliant `TestControl.db`, `TestHarness.scl`, `InstTestHarness.db`, optional `Main [OB1]`, and starter YAML suites without modifying production blocks (`PLC-RU003`, `CC026`).
* **Security & Linux-First Dev/CI:** Loopback-by-default binding, mandatory Bearer token auth on non-loopback binds, end-to-end TLS (`--tls-pfx` / `--tls-ca`), and built-in Mock gRPC Agents (`MockPlcDriver` in C# and `--mock` / `--tiaut-mock` in Python) for offline Linux testing.

---

## Quick Start

### 1. Install the Python CLI & `pytest` Plugin (Linux / Windows / macOS)

Install from [GitHub Releases](https://github.com/LasseHedeby/TiaUnitTest/releases/latest) (`.whl`) or from source with `uv`:

```bash
git clone https://github.com/LasseHedeby/TiaUnitTest.git
cd TiaUnitTest
uv --project python sync --extra dev
source python/.venv/bin/activate   # or prefix commands with `uv --project python run`
```

### 2. Try Immediately on Linux (Offline Mock gRPC Agent)

```bash
# Pack the demo VSMC fixture once
tiaut pack-vsmc examples/valve_control/demo_vsmc_src -o examples/valve_control/demo_valve.vsmc.zip

# Check diagnostics against the mock gRPC agent
tiaut doctor --mock

# Run the declarative YAML example suite across 3 parallel mock PLCs
tiaut run examples/valve_control/test_valve.tiaut.yaml --mock -j 3 --junit report.xml

# Run the code-first pytest example suite
pytest examples/valve_control/test_valve_pytest.py --tiaut-mock -v

# Generate an isolated TIA Portal test harness from standalone .scl blocks
tiaut gen-harness examples/valve_control/ValveControl.scl examples/valve_control/ScaleLinear.scl \
  -o ./generated_harness --prefix DemoTest --with-ob1 --with-yaml
```

### 3. Run the Windows Simulation Agent (PLCSIM Advanced V8.0+)

Download `TiaUt.Agent.Host-win-x64.zip` from [GitHub Releases](https://github.com/LasseHedeby/TiaUnitTest/releases/latest) **or** build a standalone single-file `.exe` from source on Windows (`.NET 11 SDK x64`):

```powershell
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass
.\scripts\publish_agent_win.ps1 -CreateZip
.\scripts\gen_tls_cert.ps1 -DnsName "plcsim-agent.example.local" -PfxPassword "<pfx-password>"

# Run in the same Windows user session as PLCSIM Advanced Runtime Manager:
.\dist\win-x64\TiaUt.Agent.Host.exe `
  --listen 0.0.0.0:50051 `
  --driver plcsim `
  --auth-token "<strong-auth-token>" `
  --tls-pfx ".\certs\agent.pfx" `
  --tls-pfx-password "<pfx-password>"
```

Then verify and run tests remotely from Linux over TLS:

```bash
export TIAUT_AGENT="plcsim-agent.example.local:50051"
export TIAUT_AUTH_TOKEN="<strong-auth-token>"
export TIAUT_TLS_CA="./certs/agent-ca.pem"

# 1. Verify connectivity & build a VSMC headlessly from raw .scl files via TIA Portal V21 Openness
tiaut doctor
tiaut build examples/valve_control/ValveControl.scl examples/valve_control/ScaleLinear.scl \
  --auto-harness --prefix DemoTest --template Empty_S7_1500 --cpu S7_1500 \
  -o ./generated_harness/demo_built.vsmc.zip

# 2. Run YAML & pytest suites remotely over TLS
tiaut run examples/valve_control/test_demo_openness.tiaut.yaml --vsmc ./generated_harness/demo_built.vsmc.zip
tiaut run examples/valve_control/test_valve.tiaut.yaml -j 3 --junit junit.xml
pytest examples/valve_control/test_valve_pytest.py --tiaut-reset cold_restart -v
```

---

## Documentation

* [examples/HOW_TO_EXPORT_VSMC.md](examples/HOW_TO_EXPORT_VSMC.md) — Step-by-step guide to capturing a `.vsmc.zip` from PLCSIM Advanced V8.0 and importing `tiaut gen-harness` sources into TIA Portal.
* [docs/TLS_AND_PACKAGING.md](docs/TLS_AND_PACKAGING.md) — Building the single-file Windows `TiaUt.Agent.Host.exe`, generating SAN TLS certificates, Windows Firewall setup, and interactive CI logon notes.
* [docs/OPENNESS_BUILD.md](docs/OPENNESS_BUILD.md) — Automated headless TIA Portal V20/V21 Openness build, PLCSIM Advanced V8.0 download, and cached VSMC snapshots (`tiaut build`).

---

## Repository Structure

```text
TiaUnitTest/
├── proto/tiaut/v1/sim_agent.proto       # Shared gRPC / Protobuf contract
├── agent/                               # C# Simulation Agent (.NET 11) & Openness worker (.NET Fx 4.8)
│   ├── src/TiaUt.Agent.Core/            # IPlcDriver, IPlcBuilder, SessionManager (<= 16 PLCs), VSMC & Build Cache
│   ├── src/TiaUt.Agent.Driver.PlcSimAdv/# PLCSIM Advanced V8.0+ driver (dynamic x64 DLL loader)
│   ├── src/TiaUt.Agent.Driver.Mock/     # Cross-platform mock PLC driver
│   ├── src/TiaUt.Agent.Host/            # gRPC Kestrel server, TLS & Bearer auth
│   ├── src/TiaUt.Builder.Openness/      # Isolated .NET Fx 4.8 x64 TIA Portal V20/V21 Openness worker
│   └── tests/TiaUt.Agent.Tests/         # xUnit tests
├── python/                              # Python 3.11+ `tiaut` CLI, YAML runner, pytest plugin & SCL harness gen
├── examples/                            # ValveControl.scl, ScaleLinear.scl, YAML & pytest suites, VSMC guide
├── docs/                                # Assets, Openness build guide, and TLS/packaging documentation
├── scripts/                             # gen_proto.sh, publish_agent_win.ps1, gen_tls_cert.ps1, register_openness_whitelist.ps1
└── .github/workflows/                   # CI (Linux & Windows) and automated Release asset builds
```

---

## License

Released under the [MIT License](LICENSE).

*Siemens, SIMATIC, S7-1200, S7-1500, S7-PLCSIM, STEP 7, TIA Portal, and WinCC Unified are registered trademarks of Siemens AG. This repository is an independent engineering project and is not affiliated with, endorsed by, or sponsored by Siemens AG.*
