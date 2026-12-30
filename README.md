# TiaUnitTest

An open-source, cross-platform (**Linux & Windows**) unit testing framework for **Siemens SIMATIC S7-1500** and **S7-1200 G2** PLCs backed by **S7-PLCSIM Advanced V8.0+** — designed as an open-source alternative to **TIA Portal Test Suite**.

## Architecture

Because **PLCSIM Advanced** is Windows-only, TiaUnitTest splits test orchestration from simulation execution over **gRPC / Protobuf**:

* **Cross-platform Python CLI & SDK (`tiaut` + `pytest-tiaut`)** — Runs on Linux, Windows, and macOS. Supports both **declarative YAML suites** (`*.tiaut.yaml`, TIA Test Suite-style) and **code-first `pytest` suites**, emitting Rich console tables, **JUnit XML**, and JSON reports.
* **C# `.NET 11` Simulation Agent (`TiaUt.Agent.Host`)** — Runs on Windows x64 (locally on `localhost`, or on a shared Windows VM / CI worker). Dynamically loads `Siemens.Simatic.Simulation.Runtime.Api.x64.dll` from your local PLCSIM Advanced V8.0+ installation (no proprietary Siemens DLLs are redistributed), manages up to **16 isolated virtual PLC sessions** with TTL lease cleanup, and boots clean PLC state from cached **Virtual SIMATIC Memory Card (`.vsmc.zip`)** archives.

## Key Capabilities (PoC)

* **S7-1500 & S7-1200 G2** support via PLCSIM Advanced V8.0+.
* **Fast VSMC snapshot caching** (SHA-256 content-addressed upload + per-session isolated `StoragePath` + `snapshot_restore` or `cold_restart` between tests).
* **Deterministic stepping** (`run_cycles` via SyncPoint single-step, `run_time` via Virtual Time `ScaleFactor`, `wait_until`, and batched `ExecuteStep` RPCs for low LAN latency).
* **Both test authoring styles** sharing one core engine:
  * Declarative YAML (`*.tiaut.yaml`) with `$var` aliases, float tolerance matchers (`approx`), live progress output, and parallel sharding (`-j 4`).
  * Code-first Python (`pytest` plugin with `@pytest.mark.tiaut`, fast pooled `plc` fixture with automatic reset between tests, and `pytest-xdist` `-n auto` parallel support).
* **Isolated Block Unit Testing (`tiaut gen-harness`):** Cross-platform SIMATIC SCL parser & generator that creates style-compliant `TestControl.db`, `TestHarness.scl`, optional `Main [OB1]`, and starter YAML tests for any standalone `FB` or pure `FC`.
* **Linux-first development & CI**: includes a `MockPlcDriver` (C#) and `tiaut --mock` / `pytest --tiaut-mock` gRPC server so you can develop and test suites on Linux without a Windows VM.

## Quick Start

### 1. Install the Python CLI & `pytest` plugin (Linux or Windows)

```bash
cd python
uv sync --extra dev
```

### 2. Try it immediately on Linux (Mock gRPC Agent)

```bash
# Pack the demo VSMC fixture once
uv --project python run tiaut pack-vsmc examples/valve_control/demo_vsmc_src -o examples/valve_control/demo_valve.vsmc.zip

# Check diagnostics against the mock gRPC agent
uv --project python run tiaut doctor --mock

# Run the declarative YAML example suite
uv --project python run tiaut run examples/valve_control/test_valve.tiaut.yaml --mock --junit report.xml

# Run the code-first pytest example suite
uv --project python run pytest examples/valve_control/test_valve_pytest.py --tiaut-mock
```

### 3. Build & Run the C# Agent on Windows (with PLCSIM Advanced V8.0)

```powershell
dotnet build agent/TiaUt.Agent.sln -c Release -p:Platform=x64

# Run in the same Windows user session as PLCSIM Advanced Runtime Manager:
dotnet run --project agent/src/TiaUt.Agent.Host -c Release -- `
  --listen 0.0.0.0:50051 `
  --driver plcsim `
  --auth-token "replace-with-strong-token"
```

See [examples/HOW_TO_EXPORT_VSMC.md](examples/HOW_TO_EXPORT_VSMC.md) for capturing a `.vsmc.zip` from PLCSIM Advanced V8.0, and [docs/TLS_AND_PACKAGING.md](docs/TLS_AND_PACKAGING.md) for building a standalone single-file `TiaUt.Agent.Host.exe` (`scripts/publish_agent_win.ps1`) and enabling TLS.

## Repository Layout

* `proto/tiaut/v1/sim_agent.proto` — Shared gRPC / Protobuf contract.
* `agent/` — C# `.NET 11` Simulation Agent (`Core`, `Driver.PlcSimAdv`, `Driver.Mock`, `Host`, `Tests`).
* `python/` — Python `tiaut` CLI, gRPC client, YAML DSL runner, `pytest` plugin, and reporters.
* `examples/` — Sample SIMATIC SCL block (`ValveControl.scl`), YAML & `pytest` suites, and VSMC export guide.
* `scripts/gen_proto.sh` — Regenerates Python gRPC stubs from `sim_agent.proto`.

## License

MIT — see [LICENSE](LICENSE).
