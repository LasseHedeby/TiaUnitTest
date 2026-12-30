"""Comprehensive unit and real gRPC end-to-end tests for TiaUnitTest."""

from __future__ import annotations

import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

import grpc
import pytest
from tiaut import AgentClient, CpuType, IecValue, ResetMode, Time, approx
from tiaut.assertions import evaluate_assertion
from tiaut.cli.main import app
from tiaut.dsl import run_yaml_suite
from tiaut.mock_agent import InProcessMockAgent
from tiaut.vsmc import pack_vsmc_directory, sha256_file, validate_vsmc_zip
from typer.testing import CliRunner

REPO_ROOT = Path(__file__).resolve().parents[2]
VALVE_YAML = REPO_ROOT / "examples" / "valve_control" / "test_valve.tiaut.yaml"


def _make_demo_vsmc(tmp_path: Path) -> Path:
    src = tmp_path / "vsmc_raw"
    (src / "SIMATIC.S7S").mkdir(parents=True)
    (src / "SIMATIC.S7S" / "S7_JOB.S7S").write_text("DEMO_JOB", encoding="utf-8")
    (src / "mock_plc.json").write_text('{"tags": {"\\"InstValve\\".timeoutMs": 5000}}', encoding="utf-8")
    out = tmp_path / "demo_valve.vsmc.zip"
    pack_vsmc_directory(src, out)
    return out


def test_time_parsing_and_formatting() -> None:
    assert Time.parse("5s").ns == 5_000_000_000
    assert Time.parse("250ms").ns == 250_000_000
    assert Time.parse("T#1m30s").ns == 90_000_000_000
    assert Time.parse("LT#500us").ns == 500_000
    assert str(Time.seconds(5)) == "5s"
    with pytest.raises(ValueError):
        Time.parse("not-a-duration")


def test_assertion_engine_exact_approx_and_strict_bool() -> None:
    assert evaluate_assertion("a", True, True) is None
    assert evaluate_assertion("a", 1, True) is not None  # strict bool check
    assert evaluate_assertion("pos", 99.995, approx(100.0, abs=0.01)) is None
    assert evaluate_assertion("pos", 99.0, {"approx": 100.0, "abs_tol": 0.01}) is not None
    assert evaluate_assertion("temp", 25.0, {"min": 20.0, "max": 30.0}) is None
    assert evaluate_assertion("temp", 35.0, {"min": 20.0, "max": 30.0}) is not None
    assert evaluate_assertion("cnt", 10, {"gt": 5}) is None


def test_vsmc_pack_deterministic_and_zip_slip_rejected(tmp_path: Path) -> None:
    v1 = _make_demo_vsmc(tmp_path / "a")
    v2 = _make_demo_vsmc(tmp_path / "b")
    assert sha256_file(v1) == sha256_file(v2)
    assert validate_vsmc_zip(v1) == 2

    evil_zip = tmp_path / "evil.vsmc.zip"
    with zipfile.ZipFile(evil_zip, "w") as zf:
        zf.writestr("../escape.txt", "boom")
    with pytest.raises(ValueError, match="Unsafe path entry"):
        validate_vsmc_zip(evil_zip)


def test_grpc_session_upload_cache_auth_and_stepping(tmp_path: Path) -> None:
    vsmc = _make_demo_vsmc(tmp_path)
    agent = InProcessMockAgent(auth_token="secret-123")
    addr = agent.start()
    try:
        # Wrong token rejected
        with AgentClient(addr, auth_token="wrong") as bad_client:
            with pytest.raises(grpc.RpcError) as exc_info:
                bad_client.get_info()
            assert exc_info.value.code() == grpc.StatusCode.PERMISSION_DENIED

        # Correct token works end-to-end
        with AgentClient(addr, auth_token="secret-123") as client:
            info = client.get_info()
            assert info.driver_name == "mock-python"

            # First upload (miss) + second upload (cache hit)
            sha1 = client.ensure_vsmc_uploaded(vsmc)
            sha2 = client.ensure_vsmc_uploaded(vsmc)
            assert sha1 == sha2

            with client.create_session(
                vsmc=vsmc,
                cpu_type=CpuType.S7_1200_G2,
                dbs=["InstValve"],
                instance_name_hint="UnitTest",
            ) as plc:
                assert len(client.list_sessions()) == 1

                snap = plc.execute_step(
                    writes={
                        '"InstValve".openCmd': True,
                        '"InstValve".openedFeedback': False,
                        '"InstValve".timeoutMs': IecValue(5000, "DINT"),
                    },
                    cycles=2,
                    reads=['"InstValve".valveOutput', '"InstValve".faultActive', '"InstValve".cycleCounter'],
                )
                assert snap.values['"InstValve".valveOutput'] is True
                assert snap.values['"InstValve".faultActive'] is False
                assert snap.values['"InstValve".cycleCounter'] == 2

                plc.run_time("5s")
                assert plc.read('"InstValve".faultActive') is True
                assert plc.read('"InstValve".position') == approx(0.0, abs=0.01)

                plc.reset(ResetMode.SNAPSHOT_RESTORE)
                assert plc.read('"InstValve".faultActive') is False
                assert plc.cycle_count == 0

            assert len(client.list_sessions()) == 0
    finally:
        agent.stop()


def test_yaml_suite_and_cli_reports(tmp_path: Path) -> None:
    vsmc = _make_demo_vsmc(tmp_path)
    junit_path = tmp_path / "junit.xml"
    json_path = tmp_path / "report.json"

    # Direct runner API
    agent = InProcessMockAgent()
    addr = agent.start()
    try:
        with AgentClient(addr) as client:
            result = run_yaml_suite(VALVE_YAML, client, vsmc_override=vsmc)
            assert result.ok
            assert result.passed == 3
            assert result.failed == 0
    finally:
        agent.stop()

    # Typer CLI end-to-end (`tiaut doctor`, `tiaut run --mock --junit --json`)
    runner = CliRunner()
    res_doc = runner.invoke(app, ["doctor", "--mock"])
    assert res_doc.exit_code == 0, res_doc.output
    assert "ONLINE" in res_doc.output

    res_run = runner.invoke(
        app,
        [
            "run",
            str(VALVE_YAML),
            "--mock",
            "--vsmc",
            str(vsmc),
            "--junit",
            str(junit_path),
            "--json",
            str(json_path),
        ],
    )
    assert res_run.exit_code == 0, res_run.output
    assert junit_path.is_file()
    assert json_path.is_file()

    tree = ET.parse(junit_path)
    root = tree.getroot()
    assert root.attrib["tests"] == "3"
    assert root.attrib["failures"] == "0"
