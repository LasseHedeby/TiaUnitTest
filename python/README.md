# `tiaut` — TiaUnitTest Python CLI & `pytest` Plugin

Cross-platform (**Linux, Windows, macOS**) Python CLI, declarative YAML runner, `pytest` plugin (`pytest-tiaut`), and SIMATIC SCL Test Harness Generator for **TiaUnitTest**.

> **Warning (PoC `< v1.0`):** `tiaut` is currently a Proof of Concept (`v0.2.x`) and is **not production-ready** until the first full release (`>= v1.0`).

## Install

```bash
# From a GitHub Release wheel:
pip install tiaut-0.2.1-py3-none-any.whl

# Or from source with uv:
uv --project python sync --extra dev
```

## Quick Commands

```bash
tiaut doctor --mock
tiaut build examples/valve_control/ValveControl.scl examples/valve_control/ScaleLinear.scl \
  --auto-harness --prefix DemoTest --template mock_s7_1500 --mock -o ./demo.vsmc.zip
tiaut run examples/valve_control/test_valve.tiaut.yaml --mock -j 3 --junit junit.xml
tiaut gen-harness examples/valve_control/ValveControl.scl -o ./generated_harness --with-ob1 --with-yaml
pytest examples/valve_control/test_valve_pytest.py --tiaut-mock -v
```

For full architecture, Windows `TiaUt.Agent.Host.exe` setup, VSMC export, and TLS instructions, see the [TiaUnitTest repository README](https://github.com/LasseHedeby/TiaUnitTest).
