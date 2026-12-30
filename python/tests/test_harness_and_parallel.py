"""Tests for pytest session pooling, parallel sharding, and SIMATIC SCL harness generation."""

from __future__ import annotations

from pathlib import Path

from tiaut import AgentClient, ResetMode
from tiaut.cli.main import app
from tiaut.dsl import load_suite_yaml, run_yaml_suite
from tiaut.harness import HarnessOptions, generate_harness, parse_scl_file, parse_scl_source
from tiaut.mock_agent import InProcessMockAgent
from tiaut.pytest_plugin.plugin import _PlcSessionPool, _SessionKey
from tiaut.vsmc import pack_vsmc_directory
from typer.testing import CliRunner

REPO_ROOT = Path(__file__).resolve().parents[2]
VALVE_SCL = REPO_ROOT / "examples" / "valve_control" / "ValveControl.scl"
SCALE_SCL = REPO_ROOT / "examples" / "valve_control" / "ScaleLinear.scl"
VALVE_YAML = REPO_ROOT / "examples" / "valve_control" / "test_valve.tiaut.yaml"


def _make_demo_vsmc(tmp_path: Path) -> Path:
    src = tmp_path / "vsmc_raw"
    (src / "SIMATIC.S7S").mkdir(parents=True)
    (src / "SIMATIC.S7S" / "S7_JOB.S7S").write_text("DEMO_JOB", encoding="utf-8")
    out = tmp_path / "demo_valve.vsmc.zip"
    pack_vsmc_directory(src, out)
    return out


def test_pytest_session_pool_reuses_and_resets_instances(tmp_path: Path) -> None:
    vsmc = _make_demo_vsmc(tmp_path)
    agent = InProcessMockAgent()
    addr = agent.start()
    try:
        with AgentClient(addr) as client:
            pool = _PlcSessionPool(client)
            key_1500 = _SessionKey(str(vsmc), "S7_1500", ("InstValve",), "", True)
            key_1200 = _SessionKey(str(vsmc), "S7_1200_G2", ("InstValve",), "", True)

            s1 = pool.acquire(key_1500, reset_mode=ResetMode.SNAPSHOT_RESTORE, hint="Py_S7_1500")
            s1.write({'"InstValve".openCmd': True, '"InstValve".openedFeedback': False})
            s1.run_time("5s")
            assert s1.read('"InstValve".faultActive') is True

            # Second acquisition with identical key reuses the same session_id and resets clean state
            s2 = pool.acquire(key_1500, reset_mode=ResetMode.SNAPSHOT_RESTORE, hint="Py_S7_1500")
            assert s2.session_id == s1.session_id
            assert s2.read('"InstValve".faultActive') is False
            assert len(client.list_sessions()) == 1

            # Different CPU family allocates a separate pooled session
            s3 = pool.acquire(key_1200, reset_mode=ResetMode.COLD_RESTART, hint="Py_S7_1200_G2")
            assert s3.session_id != s1.session_id
            assert len(client.list_sessions()) == 2

            pool.close_all()
            assert len(client.list_sessions()) == 0
    finally:
        agent.stop()


def test_parallel_yaml_sharding_preserves_order(tmp_path: Path) -> None:
    vsmc = _make_demo_vsmc(tmp_path)
    agent = InProcessMockAgent()
    addr = agent.start()
    try:
        with AgentClient(addr) as client:
            res = run_yaml_suite(VALVE_YAML, client, vsmc_override=vsmc, jobs=3)
            assert res.ok
            assert len(res.cases) == 3
            assert [c.name for c in res.cases] == [
                "Faults when open feedback is missing after 5s timeout",
                "Opens cleanly when feedback arrives within timeout",
                "Resets latched fault when resetCmd is asserted",
            ]
            assert len(client.list_sessions()) == 0
    finally:
        agent.stop()

    runner = CliRunner()
    cli_res = runner.invoke(
        app,
        ["run", str(VALVE_YAML), "--mock", "--vsmc", str(vsmc), "-j", "2"],
    )
    assert cli_res.exit_code == 0, cli_res.output
    assert "jobs=2" in cli_res.output


def test_scl_parser_handles_fb_fc_pragmas_udts_and_array_star() -> None:
    fb_blocks = parse_scl_file(VALVE_SCL)
    assert len(fb_blocks) == 1
    fb = fb_blocks[0]
    assert fb.kind == "FB"
    assert fb.name == "ValveControl"
    assert [p.name for p in fb.inputs] == ["openCmd", "openedFeedback", "resetCmd", "timeoutMs"]
    assert fb.inputs[-1].default_value == "5000"
    assert [p.name for p in fb.outputs] == ["valveOutput", "faultActive", "position", "cycleCounter"]

    fc_blocks = parse_scl_file(SCALE_SCL)
    assert len(fc_blocks) == 1
    fc = fc_blocks[0]
    assert fc.kind == "FC"
    assert fc.name == "ScaleLinear"
    assert fc.return_type == "Real"
    assert [p.name for p in fc.outputs] == ["error"]

    # Synthetic FC testing comments, pragmas, unsized String (TIA-FC-STR), UDT, and ARRAY[*]
    complex_scl = """
    FUNCTION "LMyLib_CalcAvg" : LReal
    { S7_Optimized_Access := 'TRUE' }
      VAR_INPUT
        (* block comment with : and ; *)
        label { ExternalAccessible := 'True' } : String; // unsized FC string
        cfg : "LMyLib_typeConfig";
      END_VAR
      VAR_IN_OUT
        samples : ARRAY[*] OF LReal;
      END_VAR
      VAR_OUTPUT
        valid : Bool;
      END_VAR
    BEGIN
      #LMyLib_CalcAvg := 0.0;
    END_FUNCTION
    """
    parsed = parse_scl_source(complex_scl)
    assert len(parsed) == 1
    blk = parsed[0]
    assert blk.name == "LMyLib_CalcAvg"
    assert blk.inputs[0].data_type == "String"
    assert blk.inputs[1].data_type == '"LMyLib_typeConfig"'
    assert blk.in_outs[0].is_array_star is True


def test_harness_generator_produces_compliant_ascii_tia_sources_and_yaml(tmp_path: Path) -> None:
    blocks = parse_scl_file(VALVE_SCL) + parse_scl_file(SCALE_SCL)
    generated = generate_harness(
        blocks,
        HarnessOptions(prefix="Demo", with_ob1=True, with_yaml=True, cpu_type="S7_1500"),
    )
    written = generated.write_to(tmp_path)
    names = {p.name for p in written}
    assert names == {
        "DemoControl.db",
        "DemoHarness.scl",
        "InstDemoHarness.db",
        "DemoMain.scl",
        "test_demo.tiaut.yaml",
    }

    db_src = (tmp_path / "DemoControl.db").read_text(encoding="ascii")
    assert 'DATA_BLOCK "DemoControl"' in db_src
    assert "{ S7_Optimized_Access := 'TRUE' }" in db_src
    assert "activeBlockId : UInt := 0;" in db_src
    assert "valveControl : STRUCT" in db_src
    assert "scaleLinear : STRUCT" in db_src
    assert "retVal : Real;" in db_src

    fb_src = (tmp_path / "DemoHarness.scl").read_text(encoding="ascii")
    assert 'FUNCTION_BLOCK "DemoHarness"' in fb_src
    assert 'instValveControl : "ValveControl";' in fb_src
    assert "BLOCK_ID_VALVE_CONTROL : UInt := 1;" in fb_src
    assert "BLOCK_ID_SCALE_LINEAR : UInt := 2;" in fb_src
    assert 'CASE "DemoControl".activeBlockId OF' in fb_src
    assert "ELSE" in fb_src
    assert '"DemoControl".scaleLinear.retVal := "ScaleLinear"(' in fb_src

    ob_src = (tmp_path / "DemoMain.scl").read_text(encoding="ascii")
    assert '"InstDemoHarness"();' in ob_src

    # Starter YAML must validate cleanly against SuiteSpec!
    spec = load_suite_yaml(tmp_path / "test_demo.tiaut.yaml")
    assert spec.target.dbs == ["DemoControl"]
    assert len(spec.tests) == 2
    assert "valve_control_open_cmd" in spec.vars
    assert "scale_linear_ret_val" in spec.vars

    # CLI `tiaut gen-harness` end-to-end
    cli_out = tmp_path / "cli_out"
    runner = CliRunner()
    res = runner.invoke(
        app,
        ["gen-harness", str(VALVE_SCL), str(SCALE_SCL), "-o", str(cli_out), "--with-ob1", "--with-yaml"],
    )
    assert res.exit_code == 0, res.output
    assert (cli_out / "TestControl.db").is_file()
    assert (cli_out / "TestHarness.scl").is_file()
    assert (cli_out / "InstTestHarness.db").is_file()
    assert (cli_out / "TestMain.scl").is_file()
    assert (cli_out / "test_test.tiaut.yaml").is_file()
