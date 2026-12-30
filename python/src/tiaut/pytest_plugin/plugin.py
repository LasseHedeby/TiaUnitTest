"""pytest plugin (`pytest11` entry point) providing pooled `plc` and `tiaut_agent` fixtures."""

from __future__ import annotations

import os
from collections.abc import Generator
from dataclasses import dataclass
from pathlib import Path
from typing import Any

import pytest

from tiaut.client.session import AgentClient, PlcSession
from tiaut.client.types import CpuType, ResetMode
from tiaut.mock_agent.server import InProcessMockAgent


@dataclass(frozen=True)
class _SessionKey:
    vsmc_path: str
    cpu_type: str
    dbs: tuple[str, ...]
    attach_instance: str
    include_non_hmi: bool


class _PlcSessionPool:
    """Reuses leased virtual PLC sessions across tests with deterministic reset between cases."""

    def __init__(self, agent: AgentClient) -> None:
        self._agent = agent
        self._sessions: dict[_SessionKey, PlcSession] = {}
        self._used: set[_SessionKey] = set()

    def acquire(
        self,
        key: _SessionKey,
        *,
        reset_mode: ResetMode,
        hint: str,
    ) -> PlcSession:
        session = self._sessions.get(key)
        if session is None:
            session = self._agent.create_session(
                vsmc=Path(key.vsmc_path) if key.vsmc_path else None,
                cpu_type=key.cpu_type,
                dbs=key.dbs,
                include_non_hmi_tags=key.include_non_hmi,
                instance_name_hint=hint,
                attach_existing_instance=key.attach_instance or None,
            )
            self._sessions[key] = session
            self._used.add(key)
            return session

        # Reuse already-booted PLC instance with clean reset between test functions
        if key in self._used and reset_mode is not ResetMode.NONE:
            session.reset(reset_mode)
        self._used.add(key)
        return session

    def close_all(self) -> None:
        for session in list(self._sessions.values()):
            session.close()
        self._sessions.clear()
        self._used.clear()


def pytest_addoption(parser: pytest.Parser) -> None:
    group = parser.getgroup("tiaut", "TiaUnitTest PLCSIM Advanced options")
    group.addoption(
        "--tiaut-agent",
        action="store",
        default=os.environ.get("TIAUT_AGENT", ""),
        help="gRPC address of the TiaUnitTest Agent (e.g. 192.168.1.50:50051).",
    )
    group.addoption(
        "--tiaut-token",
        action="store",
        default=os.environ.get("TIAUT_AUTH_TOKEN", ""),
        help="Optional Bearer auth token for remote TiaUnitTest Agent.",
    )
    group.addoption(
        "--tiaut-tls-ca",
        action="store",
        default=os.environ.get("TIAUT_TLS_CA", ""),
        help="Optional PEM CA/server certificate path for TLS gRPC connections.",
    )
    group.addoption(
        "--tiaut-vsmc",
        action="store",
        default=os.environ.get("TIAUT_VSMC", ""),
        help="Default .vsmc.zip archive path for tests that omit @pytest.mark.tiaut(vsmc=...).",
    )
    group.addoption(
        "--tiaut-cpu",
        action="store",
        default="S7_1500",
        choices=[c.value for c in CpuType],
        help="Default target CPU family (S7_1500 or S7_1200_G2).",
    )
    group.addoption(
        "--tiaut-reset",
        action="store",
        default=ResetMode.SNAPSHOT_RESTORE.value,
        choices=[r.value for r in ResetMode],
        help="Reset strategy applied between tests reusing a pooled PLC session.",
    )
    group.addoption(
        "--tiaut-session-scope",
        action="store",
        default="pool",
        choices=["pool", "function"],
        help="'pool' (default) reuses one booted PLC per target config and resets between tests; "
        "'function' boots and destroys a fresh PLC per test.",
    )
    group.addoption(
        "--tiaut-mock",
        action="store_true",
        default=False,
        help="Launch an in-process mock gRPC Agent automatically (for Linux/offline dev & CI).",
    )


def pytest_configure(config: pytest.Config) -> None:
    config.addinivalue_line(
        "markers",
        "tiaut(vsmc=..., cpu_type='S7_1500', dbs=[], reset='snapshot_restore', "
        "attach_instance=None, include_non_hmi_tags=True): "
        "Configure TiaUnitTest virtual PLC session for a test or module.",
    )


@pytest.fixture(scope="session")
def tiaut_agent(request: pytest.FixtureRequest) -> Generator[AgentClient, None, None]:
    """Session-scoped gRPC client connected to the Windows Agent (or in-process mock)."""
    use_mock: bool = bool(request.config.getoption("--tiaut-mock"))
    address: str = str(request.config.getoption("--tiaut-agent") or "")
    token: str | None = str(request.config.getoption("--tiaut-token") or "") or None
    tls_ca_raw: str = str(request.config.getoption("--tiaut-tls-ca") or "")
    tls_ca = Path(tls_ca_raw) if (tls_ca_raw and not use_mock) else None

    mock_server: InProcessMockAgent | None = None
    if use_mock:
        mock_server = InProcessMockAgent(auth_token=token)
        address = mock_server.start()
    elif not address:
        pytest.skip("No TiaUnitTest agent configured. Pass --tiaut-agent <host:port> or --tiaut-mock.")

    client = AgentClient(address, auth_token=token, tls_ca_cert=tls_ca)
    try:
        yield client
    finally:
        client.close()
        if mock_server is not None:
            mock_server.stop()


@pytest.fixture(scope="session")
def tiaut_session_pool(tiaut_agent: AgentClient) -> Generator[_PlcSessionPool, None, None]:
    """Session-scoped pool of virtual PLC instances shared across tests in this pytest worker."""
    pool = _PlcSessionPool(tiaut_agent)
    try:
        yield pool
    finally:
        pool.close_all()


@pytest.fixture(scope="function")
def plc(
    request: pytest.FixtureRequest,
    tiaut_agent: AgentClient,
    tiaut_session_pool: _PlcSessionPool,
) -> Generator[PlcSession, None, None]:
    """Function-scoped PLC handle backed by either the fast session pool or a fresh instance."""
    marker = request.node.get_closest_marker("tiaut")
    kwargs: dict[str, Any] = dict(marker.kwargs) if marker else {}

    vsmc_raw = kwargs.get("vsmc") or request.config.getoption("--tiaut-vsmc")
    attach_instance = str(kwargs.get("attach_instance") or "")
    cpu_type = str(kwargs.get("cpu_type") or request.config.getoption("--tiaut-cpu"))
    dbs = tuple(kwargs.get("dbs", ()))
    include_non_hmi = bool(kwargs.get("include_non_hmi_tags", True))
    reset_raw = kwargs.get("reset") or request.config.getoption("--tiaut-reset")
    reset_mode = reset_raw if isinstance(reset_raw, ResetMode) else ResetMode(str(reset_raw))
    scope_mode = str(request.config.getoption("--tiaut-session-scope"))

    vsmc_path: Path | None = None
    if vsmc_raw:
        p = Path(vsmc_raw)
        if not p.is_absolute():
            test_dir = Path(str(request.path)).parent
            candidate = test_dir / p
            p = candidate if candidate.exists() else p.resolve()
        vsmc_path = p.resolve()

    if scope_mode == "function":
        session = tiaut_agent.create_session(
            vsmc=vsmc_path,
            cpu_type=cpu_type,
            dbs=dbs,
            include_non_hmi_tags=include_non_hmi,
            instance_name_hint=request.node.name[:20],
            attach_existing_instance=attach_instance or None,
        )
        try:
            yield session
        finally:
            session.close()
        return

    key = _SessionKey(
        vsmc_path=str(vsmc_path) if vsmc_path else "",
        cpu_type=cpu_type,
        dbs=dbs,
        attach_instance=attach_instance,
        include_non_hmi=include_non_hmi,
    )
    hint = f"Py_{cpu_type}"
    session = tiaut_session_pool.acquire(key, reset_mode=reset_mode, hint=hint)
    yield session
