"""gRPC AgentClient and PlcSession with background lease heartbeats."""

from __future__ import annotations

import hashlib
import os
import shutil
import socket
import subprocess
import sys
import threading
import time
from collections.abc import Callable, Iterable, Mapping
from dataclasses import dataclass
from pathlib import Path
from typing import Any

import grpc

from tiaut.client.types import CpuType, ResetMode, Time, from_proto_value, to_proto_value
from tiaut.proto.tiaut.v1 import sim_agent_pb2 as pb
from tiaut.proto.tiaut.v1 import sim_agent_pb2_grpc as pb_grpc
from tiaut.vsmc.packer import sha256_file, validate_vsmc_zip

_UPLOAD_CHUNK_BYTES = 256 * 1024


class TiaUtError(RuntimeError):
    """Base error for TiaUnitTest runtime / gRPC failures."""


@dataclass(frozen=True)
class StepSnapshot:
    plc_time: Time
    cycle_count: int
    state: str
    values: dict[str, Any]


class LocalAgentProcess:
    """Manages an auto-spawned local Windows Agent on 127.0.0.1 for zero-config Windows UX."""

    def __init__(self, executable: Path, driver: str = "plcsim") -> None:
        self._executable = executable
        self._driver = driver
        self._proc: subprocess.Popen[bytes] | None = None
        self.address: str = ""

    def start(self, startup_timeout_s: float = 15.0) -> str:
        port = _find_free_loopback_port()
        self.address = f"127.0.0.1:{port}"
        cmd = [str(self._executable), "--listen", self.address, "--driver", self._driver]
        self._proc = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE)

        deadline = time.monotonic() + startup_timeout_s
        while time.monotonic() < deadline:
            if self._proc.poll() is not None:
                stderr = self._proc.stderr.read().decode("utf-8", errors="replace") if self._proc.stderr else ""
                raise TiaUtError(f"Local agent exited prematurely (rc={self._proc.returncode}): {stderr}")
            try:
                with socket.create_connection(("127.0.0.1", port), timeout=0.25):
                    return self.address
            except OSError:
                time.sleep(0.1)

        self.stop()
        raise TiaUtError(f"Timed out waiting for local agent on {self.address}.")

    def stop(self) -> None:
        if self._proc is None:
            return
        if self._proc.poll() is None:
            self._proc.terminate()
            try:
                self._proc.wait(timeout=5.0)
            except subprocess.TimeoutExpired:
                self._proc.kill()
        self._proc = None


def find_local_agent_executable() -> Path | None:
    """Discover a local TiaUt.Agent.Host(.exe) binary if installed or built in this repo."""
    env_bin = os.environ.get("TIAUT_AGENT_BIN")
    if env_bin and Path(env_bin).is_file():
        return Path(env_bin)

    exe_name = "TiaUt.Agent.Host.exe" if sys.platform == "win32" else "TiaUt.Agent.Host"
    on_path = shutil.which(exe_name)
    if on_path:
        return Path(on_path)

    return None


def _find_free_loopback_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        s.bind(("127.0.0.1", 0))
        return int(s.getsockname()[1])


class AgentClient:
    """Cross-platform gRPC client to the TiaUnitTest Simulation Agent."""

    def __init__(
        self,
        address: str,
        *,
        auth_token: str | None = None,
        tls_ca_cert: Path | None = None,
        timeout_s: float = 30.0,
    ) -> None:
        self.address = address
        self._timeout_s = timeout_s
        self._metadata: list[tuple[str, str]] = []
        token = auth_token or os.environ.get("TIAUT_AUTH_TOKEN")
        if token:
            self._metadata.append(("authorization", f"Bearer {token}"))

        options = [
            ("grpc.max_receive_message_length", 64 * 1024 * 1024),
            ("grpc.max_send_message_length", 64 * 1024 * 1024),
        ]
        if tls_ca_cert is not None:
            creds = grpc.ssl_channel_credentials(root_certificates=tls_ca_cert.read_bytes())
            self._channel = grpc.secure_channel(address, creds, options=options)
        else:
            self._channel = grpc.insecure_channel(address, options=options)

        self._artifacts = pb_grpc.ArtifactServiceStub(self._channel)
        self._sessions = pb_grpc.SessionServiceStub(self._channel)
        self._sim = pb_grpc.SimulationServiceStub(self._channel)
        self._build = pb_grpc.BuildServiceStub(self._channel)

    def __enter__(self) -> AgentClient:
        return self

    def __exit__(self, *_: object) -> None:
        self.close()

    def close(self) -> None:
        self._channel.close()

    def get_info(self) -> pb.GetAgentInfoResponse:
        return self._sessions.GetAgentInfo(
            pb.GetAgentInfoRequest(),
            metadata=self._metadata,
            timeout=self._timeout_s,
        )

    def ensure_vsmc_uploaded(
        self,
        vsmc_path: Path,
        *,
        on_progress: Callable[[str], None] | None = None,
    ) -> str:
        """Hash and upload a .vsmc.zip if not already cached on the Agent. Returns SHA-256."""
        validate_vsmc_zip(vsmc_path)
        if on_progress:
            on_progress(f"Checking VSMC cache ({vsmc_path.name})...")
        digest = sha256_file(vsmc_path)
        check = self._artifacts.HasArtifact(
            pb.HasArtifactRequest(sha256=digest),
            metadata=self._metadata,
            timeout=self._timeout_s,
        )
        if check.exists:
            if on_progress:
                on_progress(f"VSMC cache hit ({digest[:10]}...)")
            return digest

        size_kb = vsmc_path.stat().st_size / 1024.0
        if on_progress:
            on_progress(f"Uploading {vsmc_path.name} ({size_kb:.1f} KB)...")

        def chunk_iter() -> Iterable[pb.UploadArtifactChunk]:
            with vsmc_path.open("rb") as fh:
                first = True
                while True:
                    buf = fh.read(_UPLOAD_CHUNK_BYTES)
                    if not buf:
                        break
                    yield pb.UploadArtifactChunk(
                        sha256=digest if first else "",
                        filename=vsmc_path.name if first else "",
                        data=buf,
                    )
                    first = False

        resp = self._artifacts.UploadArtifact(
            chunk_iter(),
            metadata=self._metadata,
            timeout=max(self._timeout_s, 120.0),
        )
        return resp.sha256

    def create_session(
        self,
        *,
        vsmc: Path | str | None = None,
        cpu_type: CpuType | str = CpuType.S7_1500,
        dbs: Iterable[str] = (),
        include_non_hmi_tags: bool = True,
        lease_ttl_seconds: int = 60,
        instance_name_hint: str = "TiaUt",
        attach_existing_instance: str | None = None,
        on_progress: Callable[[str], None] | None = None,
    ) -> PlcSession:
        cpu = cpu_type if isinstance(cpu_type, CpuType) else CpuType(cpu_type)
        vsmc_sha = ""
        if not attach_existing_instance:
            if vsmc is None:
                raise ValueError("Either 'vsmc' or 'attach_existing_instance' must be supplied.")
            vsmc_sha = self.ensure_vsmc_uploaded(Path(vsmc), on_progress=on_progress)

        if on_progress:
            target_desc = attach_existing_instance or f"{cpu.value} virtual PLC"
            on_progress(f"Booting {target_desc} & syncing tags...")

        resp = self._sessions.CreateSession(
            pb.CreateSessionRequest(
                vsmc_sha256=vsmc_sha,
                cpu_type=cpu.to_proto(),
                db_filters=list(dbs),
                include_non_hmi_tags=include_non_hmi_tags,
                lease_ttl_seconds=lease_ttl_seconds,
                instance_name_hint=instance_name_hint,
                attach_existing_instance=attach_existing_instance or "",
            ),
            metadata=self._metadata,
            timeout=max(self._timeout_s, 90.0),
        )

        return PlcSession(
            client=self,
            session_id=resp.session_id,
            instance_name=resp.instance_name,
            lease_ttl_seconds=lease_ttl_seconds,
            tag_count=resp.tag_count,
        )

    def list_sessions(self) -> list[pb.SessionSummary]:
        resp = self._sessions.ListSessions(
            pb.ListSessionsRequest(),
            metadata=self._metadata,
            timeout=self._timeout_s,
        )
        return list(resp.sessions)

    def destroy_session(self, session_id: str) -> None:
        self._sessions.DestroySession(
            pb.DestroySessionRequest(session_id=session_id),
            metadata=self._metadata,
            timeout=self._timeout_s,
        )

    def download_artifact(self, sha256: str, destination: Path) -> Path:
        """Stream a cached .vsmc.zip artifact from the Agent to a local file."""
        destination.parent.mkdir(parents=True, exist_ok=True)
        stream = self._artifacts.DownloadArtifact(
            pb.DownloadArtifactRequest(sha256=sha256),
            metadata=self._metadata,
            timeout=max(self._timeout_s, 180.0),
        )
        with destination.open("wb") as fh:
            for chunk in stream:
                if chunk.data:
                    fh.write(chunk.data)
        return destination

    def list_templates(self) -> pb.ListTemplatesResponse:
        return self._build.ListTemplates(
            pb.ListTemplatesRequest(),
            metadata=self._metadata,
            timeout=self._timeout_s,
        )

    def check_build_cache(self, build_key: str) -> pb.CheckBuildCacheResponse:
        return self._build.CheckBuildCache(
            pb.CheckBuildCacheRequest(build_key=build_key),
            metadata=self._metadata,
            timeout=self._timeout_s,
        )

    def build_vsmc(
        self,
        *,
        template_id: str,
        sources: Iterable[tuple[str, bytes, int]] = (),
        cpu_type: CpuType | str = CpuType.S7_1500,
        plc_name: str = "",
        force_rebuild: bool = False,
        on_event: Callable[[pb.BuildEvent], None] | None = None,
    ) -> pb.BuildEvent:
        """Trigger a remote TIA Portal Openness build & VSMC snapshot and stream progress events."""
        cpu = cpu_type if isinstance(cpu_type, CpuType) else CpuType(cpu_type)
        source_list = list(sources)
        build_key = compute_build_key(
            cpu_type=cpu.value,
            template_id=template_id,
            plc_name=plc_name,
            sources=source_list,
        )

        req = pb.BuildVsmcRequest(
            build_key=build_key,
            cpu_type=cpu.to_proto(),
            template_id=template_id,
            plc_name=plc_name,
            sources=[
                pb.BuildSourceFile(filename=name, content=data, import_order=order)
                for name, data, order in source_list
            ],
            force_rebuild=force_rebuild,
        )

        last_event: pb.BuildEvent | None = None
        stream = self._build.BuildVsmc(
            req,
            metadata=self._metadata,
            timeout=max(self._timeout_s, 600.0),
        )
        for ev in stream:
            last_event = ev
            if on_event is not None:
                on_event(ev)

        if last_event is None:
            raise TiaUtError("BuildVsmc stream ended without emitting any BuildEvent.")
        return last_event


def compute_build_key(
    *,
    cpu_type: str,
    template_id: str,
    plc_name: str,
    sources: Iterable[tuple[str, bytes, int]],
) -> str:
    """Compute a deterministic SHA-256 cache key for a remote TIA Openness build."""
    h = hashlib.sha256()
    h.update(f"cpu={cpu_type}\ntemplate={template_id}\nplc={plc_name}\n".encode())
    for name, data, order in sorted(sources, key=lambda x: (x[2], x[0].lower())):
        h.update(f"file={name}:{order}:{len(data)}\n".encode())
        h.update(data)
    return h.hexdigest()


class PlcSession:
    """High-level PLC test session shared by both the YAML DSL runner and pytest SDK."""

    def __init__(
        self,
        *,
        client: AgentClient,
        session_id: str,
        instance_name: str,
        lease_ttl_seconds: int,
        tag_count: int,
    ) -> None:
        self._client = client
        self.session_id = session_id
        self.instance_name = instance_name
        self.tag_count = tag_count
        self.plc_time = Time.nanoseconds(0)
        self.cycle_count = 0
        self._lease_ttl = lease_ttl_seconds
        self._stop_hb = threading.Event()
        self._closed = False

        interval = max(5.0, lease_ttl_seconds / 3.0)
        self._hb_thread = threading.Thread(
            target=self._heartbeat_loop,
            args=(interval,),
            name=f"tiaut-hb-{session_id}",
            daemon=True,
        )
        self._hb_thread.start()

    def __enter__(self) -> PlcSession:
        return self

    def __exit__(self, *_: object) -> None:
        self.close()

    def close(self) -> None:
        if self._closed:
            return
        self._closed = True
        self._stop_hb.set()
        self._hb_thread.join(timeout=2.0)
        try:
            self._client.destroy_session(self.session_id)
        except grpc.RpcError:
            pass

    def sync_tags(
        self,
        dbs: Iterable[str] = (),
        *,
        include_non_hmi_tags: bool = True,
        return_descriptors: bool = False,
    ) -> pb.SyncTagsResponse:
        resp = self._client._sim.SyncTags(
            pb.SyncTagsRequest(
                session_id=self.session_id,
                db_filters=list(dbs),
                include_non_hmi_tags=include_non_hmi_tags,
                return_descriptors=return_descriptors,
            ),
            metadata=self._client._metadata,
            timeout=self._client._timeout_s,
        )
        self.tag_count = resp.tag_count
        return resp

    def write(self, tags: Mapping[str, Any]) -> None:
        writes = [pb.TagWrite(path=k, value=to_proto_value(v)) for k, v in tags.items()]
        self._client._sim.WriteTags(
            pb.WriteTagsRequest(session_id=self.session_id, writes=writes),
            metadata=self._client._metadata,
            timeout=self._client._timeout_s,
        )

    def read(self, path_or_paths: str | Iterable[str]) -> Any:
        if isinstance(path_or_paths, str):
            res = self.read_many([path_or_paths])
            return res[path_or_paths]
        return self.read_many(list(path_or_paths))

    def read_many(self, paths: Iterable[str]) -> dict[str, Any]:
        path_list = list(paths)
        resp = self._client._sim.ReadTags(
            pb.ReadTagsRequest(session_id=self.session_id, paths=path_list),
            metadata=self._client._metadata,
            timeout=self._client._timeout_s,
        )
        self.plc_time = Time.nanoseconds(resp.plc_time_ns)
        self.cycle_count = resp.cycle_count
        return _unpack_tag_reads(resp.values)

    def run_cycles(self, cycles: int = 1) -> StepSnapshot:
        resp = self._client._sim.StepCycles(
            pb.StepCyclesRequest(session_id=self.session_id, cycles=int(cycles)),
            metadata=self._client._metadata,
            timeout=max(self._client._timeout_s, 60.0),
        )
        self.plc_time = Time.nanoseconds(resp.plc_time_ns)
        self.cycle_count = resp.cycle_count
        return StepSnapshot(
            plc_time=self.plc_time,
            cycle_count=self.cycle_count,
            state=pb.OperatingState.Name(resp.state),
            values={},
        )

    def run_time(self, duration: Time | int | float | str, *, scale_factor: float = 0.0) -> StepSnapshot:
        dur = Time.parse(duration)
        resp = self._client._sim.AdvanceTime(
            pb.AdvanceTimeRequest(
                session_id=self.session_id,
                duration_ns=dur.ns,
                scale_factor=float(scale_factor),
            ),
            metadata=self._client._metadata,
            timeout=max(self._client._timeout_s, 120.0),
        )
        self.plc_time = Time.nanoseconds(resp.plc_time_ns)
        self.cycle_count = resp.cycle_count
        return StepSnapshot(
            plc_time=self.plc_time,
            cycle_count=self.cycle_count,
            state=pb.OperatingState.Name(resp.state),
            values={},
        )

    def execute_step(
        self,
        *,
        writes: Mapping[str, Any] | None = None,
        cycles: int | None = None,
        duration: Time | int | float | str | None = None,
        scale_factor: float = 0.0,
        reads: Iterable[str] | None = None,
    ) -> StepSnapshot:
        """Atomic Write -> Advance -> Read in a single gRPC round-trip."""
        if cycles is not None and duration is not None:
            raise ValueError("Specify at most one of 'cycles' or 'duration'.")

        req = pb.ExecuteStepRequest(
            session_id=self.session_id,
            writes=[pb.TagWrite(path=k, value=to_proto_value(v)) for k, v in (writes or {}).items()],
            scale_factor=float(scale_factor),
            read_paths=list(reads or ()),
        )
        if cycles is not None:
            req.cycles = int(cycles)
        elif duration is not None:
            req.duration_ns = Time.parse(duration).ns

        resp = self._client._sim.ExecuteStep(
            req,
            metadata=self._client._metadata,
            timeout=max(self._client._timeout_s, 120.0),
        )
        self.plc_time = Time.nanoseconds(resp.plc_time_ns)
        self.cycle_count = resp.cycle_count
        return StepSnapshot(
            plc_time=self.plc_time,
            cycle_count=self.cycle_count,
            state=pb.OperatingState.Name(resp.state),
            values=_unpack_tag_reads(resp.values),
        )

    def wait_until(
        self,
        tag_or_predicate: str | Callable[[PlcSession], bool],
        expected: Any = True,
        *,
        timeout: Time | int | float | str = "5s",
        step_time: Time | int | float | str = "50ms",
    ) -> StepSnapshot:
        """Advance PLC virtual time in discrete increments until condition holds or timeout elapses."""
        budget_ns = Time.parse(timeout).ns
        inc = Time.parse(step_time)
        elapsed_ns = 0

        while True:
            if callable(tag_or_predicate):
                if tag_or_predicate(self):
                    return StepSnapshot(self.plc_time, self.cycle_count, "OPERATING_STATE_RUN", {})
            else:
                val = self.read(tag_or_predicate)
                if val == expected:
                    return StepSnapshot(self.plc_time, self.cycle_count, "OPERATING_STATE_RUN", {tag_or_predicate: val})

            if elapsed_ns >= budget_ns:
                raise TimeoutError(
                    f"Condition not met within {Time.nanoseconds(budget_ns)} "
                    f"(plc_time={self.plc_time}, cycle={self.cycle_count})."
                )

            step = Time.nanoseconds(min(inc.ns, budget_ns - elapsed_ns))
            self.run_time(step)
            elapsed_ns += step.ns

    def reset(self, mode: ResetMode | str = ResetMode.SNAPSHOT_RESTORE) -> StepSnapshot:
        m = mode if isinstance(mode, ResetMode) else ResetMode(mode)
        resp = self._client._sessions.ResetSession(
            pb.ResetSessionRequest(session_id=self.session_id, mode=m.to_proto()),
            metadata=self._client._metadata,
            timeout=max(self._client._timeout_s, 90.0),
        )
        self.plc_time = Time.nanoseconds(resp.plc_time_ns)
        self.cycle_count = resp.cycle_count
        return StepSnapshot(
            plc_time=self.plc_time,
            cycle_count=self.cycle_count,
            state=pb.OperatingState.Name(resp.state),
            values={},
        )

    def _heartbeat_loop(self, interval_s: float) -> None:
        while not self._stop_hb.wait(interval_s):
            try:
                self._client._sessions.Heartbeat(
                    pb.HeartbeatRequest(
                        session_id=self.session_id,
                        extend_ttl_seconds=self._lease_ttl,
                    ),
                    metadata=self._client._metadata,
                    timeout=5.0,
                )
            except grpc.RpcError:
                pass


def _unpack_tag_reads(reads: Iterable[pb.TagRead]) -> dict[str, Any]:
    out: dict[str, Any] = {}
    errors: list[str] = []
    for item in reads:
        if item.error:
            errors.append(f"{item.path}: {item.error}")
        else:
            out[item.path] = from_proto_value(item.value)
    if errors:
        raise TiaUtError("PLC tag read failed:\n  - " + "\n  - ".join(errors))
    return out
