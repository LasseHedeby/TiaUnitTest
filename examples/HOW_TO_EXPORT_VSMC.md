# Exporting a Virtual SIMATIC Memory Card (VSMC) from PLCSIM Advanced V8.0

TiaUnitTest's PoC runs tests directly from a **Virtual SIMATIC Memory Card (VSMC)** snapshot so that Linux and CI runners never need TIA Portal installed or open during test execution.

## Step 1: Prepare & Download Your PLC Project Once (Windows)

1. Open your S7-1500 or S7-1200 G2 project in **TIA Portal**.
2. In your **CPU Properties -> Protection & Security -> Connection mechanisms** (or **Project Properties -> Protection**), ensure **Support simulation during block compilation** is enabled.
3. Open **S7-PLCSIM Advanced V8.0 Control Panel**:
   * Set a custom **Virtual Memory Card path** (for example `C:\VsmcExports\ValveDemo`).
   * Start a virtual PLC instance matching your target CPU family (**S7-1500** or **S7-1200 G2**).
4. In TIA Portal, compile and download your program (including the test OB / instance DBs) into the running PLCSIM Advanced instance.
5. Verify the PLC enters **RUN** mode, then **Power Off** the instance in PLCSIM Advanced Control Panel so all memory-card files are flushed cleanly to disk.

## Step 2: Pack the VSMC Folder into a `.vsmc.zip`

The instance directory (e.g., `C:\VsmcExports\ValveDemo\<InstanceName>`) contains a `SIMATIC.S7S` folder alongside the instance configuration files.

Package it into a deterministic, SHA-256-hashed archive:

```bash
tiaut pack-vsmc C:\VsmcExports\ValveDemo\<InstanceName> -o ./artifacts/valve_demo.vsmc.zip
```

## Step 3: Run Tests from Linux or Windows

Start the C# Simulation Agent on your Windows host (same user session as PLCSIM Advanced):

```powershell
# Local Windows only (loopback):
TiaUt.Agent.Host.exe --listen 127.0.0.1:50051 --driver plcsim

# Shared Windows VM / CI host (accessible from Linux):
TiaUt.Agent.Host.exe --listen 0.0.0.0:50051 --driver plcsim --auth-token "<secret-token>"
```

Run tests from **Linux** (or Windows):

```bash
# Declarative YAML suite
tiaut run examples/valve_control/test_valve.tiaut.yaml \
  --agent <windows-host>:50051 \
  --token "<secret-token>" \
  --junit junit.xml

# Code-first pytest suite
pytest examples/valve_control/test_valve_pytest.py \
  --tiaut-agent <windows-host>:50051 \
  --tiaut-token "<secret-token>" \
  --junitxml=pytest-junit.xml
```

> **Tip:** The VSMC archive is content-addressed by SHA-256. After the first run uploads it to the Windows Agent, subsequent runs skip the upload completely unless the PLC program changes.
