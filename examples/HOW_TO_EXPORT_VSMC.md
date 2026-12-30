# Exporting a Virtual SIMATIC Memory Card (VSMC) from PLCSIM Advanced V8.0

TiaUnitTest runs tests directly from a **Virtual SIMATIC Memory Card (VSMC)** snapshot so that Linux and CI runners never need TIA Portal installed or open during test execution.

---

## Step 1: Prepare & Download Your PLC Project Once (Windows)

1. Open your **S7-1500** or **S7-1200 G2** project in **TIA Portal**.
2. In **Project Properties -> Protection** (or CPU compilation settings), ensure **Support simulation during block compilation** is enabled.
3. Add the block(s) you want to test:
   * **Option A (Direct FB instance):** Import `examples/valve_control/ValveControl.scl` and call `"InstValve"();` in `Main [OB1]` with unwired inputs.
   * **Option B (Auto-generated isolated harness for any `FB` or pure `FC`):** Generate a disposable harness on Linux/Windows first:
     ```bash
     tiaut gen-harness examples/valve_control/ValveControl.scl \
       -o ./generated_harness --prefix ValveTest --with-ob1 --with-yaml
     ```
     Then add the generated files under **External source files** in TIA Portal and run **Generate blocks from source** in dependency order:
     1. `ValveControl.scl` *(skip if already in project)*
     2. `ValveTestControl.db`
     3. `ValveTestHarness.scl`
     4. `InstValveTestHarness.db`
     5. `ValveTestMain.scl` *(replaces `Main [OB1]` in the disposable test PLC)*
4. Open **S7-PLCSIM Advanced V8.0 Control Panel**:
   * Set a custom **Virtual Memory Card path** (for example `C:\VsmcExports\ValveDemo`).
   * Start a virtual PLC instance matching your target CPU family (**S7-1500** or **S7-1200 G2**).
5. In TIA Portal, compile and download your program into the running PLCSIM Advanced instance.
6. Confirm the virtual PLC enters **RUN** mode, then **Power Off** the instance in PLCSIM Advanced Control Panel so all memory-card files are flushed cleanly to disk.

---

## Step 2: Pack the VSMC Folder into a `.vsmc.zip`

The instance directory (e.g. `C:\VsmcExports\ValveDemo\<InstanceName>`) contains a `SIMATIC.S7S` folder alongside the instance files.

### Option A — PowerShell on Windows (No Python Needed)

Note the trailing `\*` so `SIMATIC.S7S` is placed at the **root** of the archive:

```powershell
Compress-Archive `
  -Path "C:\VsmcExports\ValveDemo\<InstanceName>\*" `
  -DestinationPath "C:\VsmcExports\demo_valve.vsmc.zip" `
  -Force
```

Copy `demo_valve.vsmc.zip` to your Linux/CI machine (e.g. `examples/valve_control/demo_valve.vsmc.zip`).

### Option B — Deterministic Archive with `tiaut pack-vsmc` (Windows or Linux)

`tiaut pack-vsmc` validates `SIMATIC.S7S` and writes a deterministic, SHA-256-reproducible archive:

```bash
uv --project python run tiaut pack-vsmc /path/to/<InstanceName> -o examples/valve_control/demo_valve.vsmc.zip
```

---

## Step 3: Start the Windows Simulation Agent

Run `TiaUt.Agent.Host.exe` (built via `.\scripts\publish_agent_win.ps1` or downloaded from [GitHub Releases](https://github.com/LasseHedeby/TiaUnitTest/releases/latest)) in the **same Windows user session and elevation level** as PLCSIM Advanced V8.0:

```powershell
# Local Windows loopback only:
.\dist\win-x64\TiaUt.Agent.Host.exe --listen 127.0.0.1:50051 --driver plcsim

# Shared Windows VM / CI host (with TLS + Bearer auth — see docs/TLS_AND_PACKAGING.md):
.\dist\win-x64\TiaUt.Agent.Host.exe `
  --listen 0.0.0.0:50051 `
  --driver plcsim `
  --auth-token "<secret-token>" `
  --tls-pfx ".\certs\agent.pfx" `
  --tls-pfx-password "<pfx-password>"
```

---

## Step 4: Run Tests from Ubuntu / Linux (or Windows)

From the repository root (either prefix commands with `uv --project python run`, or activate once via `source python/.venv/bin/activate`):

```bash
source python/.venv/bin/activate

# Optional: configure once for the current shell
export TIAUT_AGENT="plcsim-agent.example.local:50051"
export TIAUT_AUTH_TOKEN="<secret-token>"
export TIAUT_TLS_CA="./certs/agent-ca.pem"   # omit if running plaintext on a trusted LAN

# 1. Verify connectivity & PLCSIM Advanced V8.0 API detection
tiaut doctor

# 2. Run declarative YAML suite (optionally sharded across 3 parallel PLCs with -j 3)
tiaut run examples/valve_control/test_valve.tiaut.yaml -j 3 --junit junit.xml

# 3. Run code-first pytest suite (reuses pooled PLC sessions with fast cold_restart between tests)
pytest examples/valve_control/test_valve_pytest.py \
  --tiaut-reset cold_restart \
  --junitxml=pytest-junit.xml -v
```

> [!TIP]
> The VSMC archive is content-addressed by **SHA-256**. After the first run uploads it to the Windows Agent, subsequent runs (and parallel `-j` workers) skip the upload completely unless the PLC program changes.
