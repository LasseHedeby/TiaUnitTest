"""End-to-end gRPC tests for Phase 3 BuildService, DownloadArtifact, and `tiaut build` CLI."""

from __future__ import annotations

import zipfile
from pathlib import Path

from tiaut import AgentClient, CpuType
from tiaut.cli.main import app
from tiaut.mock_agent import InProcessMockAgent
from tiaut.proto.tiaut.v1 import sim_agent_pb2 as pb
from typer.testing import CliRunner

REPO_ROOT = Path(__file__).resolve().parents[2]
VALVE_SCL = REPO_ROOT / "examples" / "valve_control" / "ValveControl.scl"
SCALE_SCL = REPO_ROOT / "examples" / "valve_control" / "ScaleLinear.scl"


def test_grpc_build_service_streams_caches_and_downloads_vsmc(tmp_path: Path) -> None:
    agent = InProcessMockAgent(auth_token="build-tok")
    addr = agent.start()
    try:
        with AgentClient(addr, auth_token="build-tok") as client:
            tpls = client.list_templates()
            assert tpls.openness_enabled is True
            assert any(t.template_id == "mock_s7_1500" for t in tpls.templates)

            phases: list[int] = []
            sources = [("ValveControl.scl", VALVE_SCL.read_bytes(), 10)]

            ev1 = client.build_vsmc(
                template_id="mock_s7_1500",
                sources=sources,
                cpu_type=CpuType.S7_1500,
                on_event=lambda e: phases.append(e.phase),
            )
            assert ev1.success is True
            assert ev1.cache_hit is False
            assert len(ev1.vsmc_sha256) == 64
            assert pb.BUILD_PHASE_COMPILING in phases
            assert pb.BUILD_PHASE_DOWNLOADING in phases

            # Second identical build hits build cache immediately
            ev2 = client.build_vsmc(
                template_id="mock_s7_1500",
                sources=sources,
                cpu_type=CpuType.S7_1500,
            )
            assert ev2.success is True
            assert ev2.cache_hit is True
            assert ev2.vsmc_sha256 == ev1.vsmc_sha256

            # DownloadArtifact streams the built .vsmc.zip cleanly
            out_zip = tmp_path / "downloaded.vsmc.zip"
            client.download_artifact(ev1.vsmc_sha256, out_zip)
            assert out_zip.is_file()
            with zipfile.ZipFile(out_zip, "r") as zf:
                names = set(zf.namelist())
                assert "SIMATIC.S7S/S7_JOB.S7S" in names
                assert "sources/ValveControl.scl" in names
    finally:
        agent.stop()


def test_cli_build_list_templates_and_auto_harness(tmp_path: Path) -> None:
    runner = CliRunner()

    res_list = runner.invoke(app, ["build", "--list-templates", "--mock"])
    assert res_list.exit_code == 0, res_list.output
    assert "mock_s7_1500" in res_list.output

    out_vsmc = tmp_path / "auto_built.vsmc.zip"
    res_build = runner.invoke(
        app,
        [
            "build",
            str(VALVE_SCL),
            str(SCALE_SCL),
            "--auto-harness",
            "--prefix",
            "Demo",
            "--template",
            "mock_s7_1500",
            "--mock",
            "-o",
            str(out_vsmc),
        ],
    )
    assert res_build.exit_code == 0, res_build.output
    assert "VSMC ready" in res_build.output
    assert out_vsmc.is_file()

    with zipfile.ZipFile(out_vsmc, "r") as zf:
        names = set(zf.namelist())
        assert "sources/ValveControl.scl" in names
        assert "sources/ScaleLinear.scl" in names
        assert "sources/DemoControl.db" in names
        assert "sources/DemoHarness.scl" in names
        assert "sources/InstDemoHarness.db" in names
        assert "sources/DemoMain.scl" in names
