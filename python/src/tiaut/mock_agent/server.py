"""Pure-Python mock gRPC Agent implementing sim_agent.proto for Linux dev & CI testing.

Mirrors the exact gRPC contract, SHA-256 VSMC caching, zip-slip protection, Bearer auth,
lease management, and deterministic ValveControl behavior of the C# MockPlcDriver.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import platform
import shutil
import tempfile
import threading
import time
import uuid
import zipfile
from concurrent import futures
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

import grpc

from tiaut.client.types import from_proto_value, to_proto_value
from tiaut.proto.tiaut.v1 import sim_agent_pb2 as pb
from tiaut.proto.tiaut.v1 import sim_agent_pb2_grpc as pb_grpc

_SCAN_CYCLE_NS = 10_000_000  # 10 ms per scan


@dataclass
class _MockSessionState:
    session_id: str
    instance_name: str
    cpu_type: int
    vsmc_sha256: str
    working_dir: Path | None
    db_filters: list[str]
    created_ms: int
    expires_ms: int
    plc_time_ns: int = 0
    cycle_count: int = 0
    valve_timeout_accum_ns: int = 0
    tags: dict[str, Any] = field(default_factory=dict)
    lock: threading.Lock = field(default_factory=threading.Lock)

    def load_initial_tags(self) -> None:
        self.tags = {
            '"InstValve".openCmd': False,
            '"InstValve".openedFeedback': False,
            '"InstValve".resetCmd': False,
            '"InstValve".timeoutMs': 5000,
            '"InstValve".valveOutput': False,
            '"InstValve".faultActive': False,
            '"InstValve".position': 0.0,
            '"InstValve".cycleCounter': 0,
        }
        if self.working_dir:
            manifest = self.working_dir / "mock_plc.json"
            if manifest.is_file():
                data = json.loads(manifest.read_text(encoding="utf-8"))
                for k, v in data.get("tags", {}).items():
                    self.tags[k] = v

    def execute_scan(self, delta_ns: int) -> None:
        self.plc_time_ns += delta_ns
        self.cycle_count += 1

        open_cmd = bool(self.tags.get('"InstValve".openCmd', False))
        opened_fb = bool(self.tags.get('"InstValve".openedFeedback', False))
        reset_cmd = bool(self.tags.get('"InstValve".resetCmd', False))
        fault = bool(self.tags.get('"InstValve".faultActive', False))
        timeout_ns = int(self.tags.get('"InstValve".timeoutMs', 5000)) * 1_000_000

        if reset_cmd:
            fault = False
            self.valve_timeout_accum_ns = 0

        if open_cmd and not opened_fb and not fault:
            self.valve_timeout_accum_ns += delta_ns
            if self.valve_timeout_accum_ns >= timeout_ns:
                fault = True
        elif not open_cmd or opened_fb:
            self.valve_timeout_accum_ns = 0

        valve_out = open_cmd and not fault
        cur_pos = float(self.tags.get('"InstValve".position', 0.0))
        pos = 100.0 if opened_fb else (min(99.0, cur_pos + 1.0) if valve_out else 0.0)

        self.tags['"InstValve".faultActive'] = fault
        self.tags['"InstValve".valveOutput'] = valve_out
        self.tags['"InstValve".position'] = pos
        self.tags['"InstValve".cycleCounter'] = self.cycle_count


class _BearerInterceptor(grpc.ServerInterceptor):
    def __init__(self, expected_token: str | None) -> None:
        self._token = expected_token

    def intercept_service(self, continuation: Any, handler_call_details: grpc.HandlerCallDetails) -> Any:
        if not self._token:
            return continuation(handler_call_details)

        md = dict(handler_call_details.invocation_metadata or ())
        auth = md.get("authorization", "")
        if not auth.lower().startswith("bearer "):
            return _abort_handler(grpc.StatusCode.UNAUTHENTICATED, "Missing Bearer authorization token.")
        if auth[7:].strip() != self._token:
            return _abort_handler(grpc.StatusCode.PERMISSION_DENIED, "Invalid authorization token.")
        return continuation(handler_call_details)


def _abort_handler(code: grpc.StatusCode, detail: str) -> grpc.RpcMethodHandler:
    def _unary(request: Any, context: grpc.ServicerContext) -> None:
        context.abort(code, detail)

    return grpc.unary_unary_rpc_method_handler(_unary)


class _MockBackend:
    def __init__(self, data_dir: Path, max_instances: int = 16) -> None:
        self.artifacts_dir = data_dir / "artifacts"
        self.sessions_dir = data_dir / "sessions"
        self.artifacts_dir.mkdir(parents=True, exist_ok=True)
        self.sessions_dir.mkdir(parents=True, exist_ok=True)
        self.max_instances = max_instances
        self.sessions: dict[str, _MockSessionState] = {}
        self.build_cache: dict[str, str] = {}
        self.lock = threading.Lock()

    def artifact_path(self, sha256: str) -> Path:
        norm = sha256.strip().lower()
        if len(norm) != 64 or any(c not in "0123456789abcdef" for c in norm):
            raise ValueError(f"Invalid SHA-256 digest: '{sha256}'")
        return self.artifacts_dir / f"{norm}.vsmc.zip"

    def extract_clean(self, sha256: str, target_dir: Path) -> None:
        zip_path = self.artifact_path(sha256)
        if not zip_path.is_file():
            raise FileNotFoundError(f"VSMC artifact '{sha256}' not found in cache.")
        if target_dir.exists():
            shutil.rmtree(target_dir)
        target_dir.mkdir(parents=True, exist_ok=True)
        resolved_root = target_dir.resolve()
        with zipfile.ZipFile(zip_path, "r") as zf:
            for info in zf.infolist():
                dest = (resolved_root / info.filename).resolve()
                if not str(dest).startswith(str(resolved_root)):
                    raise ValueError(f"Zip-slip path traversal detected: {info.filename}")
                if info.is_dir():
                    dest.mkdir(parents=True, exist_ok=True)
                else:
                    dest.parent.mkdir(parents=True, exist_ok=True)
                    dest.write_bytes(zf.read(info))


class _ArtifactServicer(pb_grpc.ArtifactServiceServicer):
    def __init__(self, backend: _MockBackend) -> None:
        self._b = backend

    def HasArtifact(self, request: pb.HasArtifactRequest, context: grpc.ServicerContext) -> pb.HasArtifactResponse:
        try:
            path = self._b.artifact_path(request.sha256)
        except ValueError as exc:
            context.abort(grpc.StatusCode.INVALID_ARGUMENT, str(exc))
        if path.is_file():
            return pb.HasArtifactResponse(exists=True, size_bytes=path.stat().st_size)
        return pb.HasArtifactResponse(exists=False, size_bytes=0)

    def UploadArtifact(self, request_iterator: Any, context: grpc.ServicerContext) -> pb.UploadArtifactResponse:
        expected_sha = ""
        buf = bytearray()
        for chunk in request_iterator:
            if not expected_sha and chunk.sha256:
                expected_sha = chunk.sha256.strip().lower()
            buf.extend(chunk.data)

        actual_sha = hashlib.sha256(buf).hexdigest()
        if expected_sha and expected_sha != actual_sha:
            context.abort(
                grpc.StatusCode.INVALID_ARGUMENT,
                f"SHA-256 mismatch: expected {expected_sha}, got {actual_sha}",
            )

        out = self._b.artifact_path(actual_sha)
        out.write_bytes(bytes(buf))
        try:
            with zipfile.ZipFile(out, "r") as zf:
                if not zf.infolist():
                    raise ValueError("Empty zip archive.")
        except Exception as exc:
            out.unlink(missing_ok=True)
            context.abort(grpc.StatusCode.INVALID_ARGUMENT, f"Invalid VSMC zip: {exc}")

        return pb.UploadArtifactResponse(sha256=actual_sha, size_bytes=len(buf))

    def DownloadArtifact(self, request: pb.DownloadArtifactRequest, context: grpc.ServicerContext) -> Any:
        try:
            path = self._b.artifact_path(request.sha256)
        except ValueError as exc:
            context.abort(grpc.StatusCode.INVALID_ARGUMENT, str(exc))
        if not path.is_file():
            context.abort(grpc.StatusCode.NOT_FOUND, f"Artifact '{request.sha256}' not found.")
        with path.open("rb") as fh:
            while True:
                buf = fh.read(256 * 1024)
                if not buf:
                    break
                yield pb.DownloadArtifactChunk(data=buf)


class _BuildServicer(pb_grpc.BuildServiceServicer):
    def __init__(self, backend: _MockBackend) -> None:
        self._b = backend

    def ListTemplates(self, request: pb.ListTemplatesRequest, context: grpc.ServicerContext) -> pb.ListTemplatesResponse:
        return pb.ListTemplatesResponse(
            openness_enabled=True,
            templates=[
                pb.TemplateInfo(template_id="mock_s7_1500", filename="mock_s7_1500.ap21", tia_version="V21"),
                pb.TemplateInfo(template_id="mock_s7_1200_g2", filename="mock_s7_1200_g2.ap21", tia_version="V21"),
            ],
        )

    def CheckBuildCache(self, request: pb.CheckBuildCacheRequest, context: grpc.ServicerContext) -> pb.CheckBuildCacheResponse:
        sha = self._b.build_cache.get(request.build_key)
        if sha:
            path = self._b.artifact_path(sha)
            if path.is_file():
                return pb.CheckBuildCacheResponse(hit=True, vsmc_sha256=sha, size_bytes=path.stat().st_size)
        return pb.CheckBuildCacheResponse(hit=False, vsmc_sha256="", size_bytes=0)

    def BuildVsmc(self, request: pb.BuildVsmcRequest, context: grpc.ServicerContext) -> Any:
        if not request.force_rebuild:
            cached_sha = self._b.build_cache.get(request.build_key)
            if cached_sha:
                path = self._b.artifact_path(cached_sha)
                if path.is_file():
                    yield pb.BuildEvent(
                        phase=pb.BUILD_PHASE_DONE,
                        message=f"Build cache hit ({cached_sha[:12]}...)",
                        vsmc_sha256=cached_sha,
                        vsmc_size_bytes=path.stat().st_size,
                        cache_hit=True,
                        success=True,
                    )
                    return

        valid_templates = {"mock_s7_1500", "mock_s7_1200_g2"}
        if request.template_id not in valid_templates:
            yield pb.BuildEvent(
                phase=pb.BUILD_PHASE_FAILED,
                message=f"Template '{request.template_id}' not found. Available: {sorted(valid_templates)}",
                diagnostics=[pb.BuildDiagnostic(severity=pb.DIAGNOSTIC_SEVERITY_ERROR, message="Unknown template_id")],
                success=False,
            )
            return

        yield pb.BuildEvent(phase=pb.BUILD_PHASE_PREPARING, message=f"Copying template '{request.template_id}'...")
        yield pb.BuildEvent(phase=pb.BUILD_PHASE_BOOTING_PLCSIM, message="Starting temporary mock PLCSIM target...")
        yield pb.BuildEvent(phase=pb.BUILD_PHASE_OPENING_TIA, message="Opening TIA Portal Openness (mock)...")
        yield pb.BuildEvent(
            phase=pb.BUILD_PHASE_IMPORTING_SOURCES,
            message=f"Importing {len(request.sources)} source file(s)...",
        )
        yield pb.BuildEvent(
            phase=pb.BUILD_PHASE_COMPILING,
            message="Compiling PLC software (mock)...",
            diagnostics=[
                pb.BuildDiagnostic(
                    severity=pb.DIAGNOSTIC_SEVERITY_INFO,
                    block_name=request.plc_name or "PLC_1",
                    message="0 errors, 0 warnings (mock)",
                )
            ],
        )
        yield pb.BuildEvent(phase=pb.BUILD_PHASE_DOWNLOADING, message="Downloading HW+SW to PLCSIM (mock)...")
        yield pb.BuildEvent(phase=pb.BUILD_PHASE_PACKING_VSMC, message="Packing flushed VSMC snapshot...")

        # Create a deterministic .vsmc.zip in the mock artifact store
        tmp_zip = self._b.artifacts_dir / f"mockbuild-{uuid.uuid4().hex[:8]}.zip"
        with zipfile.ZipFile(tmp_zip, "w", compression=zipfile.ZIP_DEFLATED) as zf:
            zi = zipfile.ZipInfo("SIMATIC.S7S/S7_JOB.S7S", date_time=(2026, 1, 1, 0, 0, 0))
            zf.writestr(zi, f"MOCK_BUILT_{request.build_key}".encode())
            for src in request.sources:
                zi_s = zipfile.ZipInfo(f"sources/{src.filename}", date_time=(2026, 1, 1, 0, 0, 0))
                zf.writestr(zi_s, src.content)

        raw_bytes = tmp_zip.read_bytes()
        sha = hashlib.sha256(raw_bytes).hexdigest()
        final_path = self._b.artifact_path(sha)
        tmp_zip.replace(final_path)
        self._b.build_cache[request.build_key] = sha

        yield pb.BuildEvent(
            phase=pb.BUILD_PHASE_DONE,
            message=f"Mock VSMC build complete ({sha[:12]}...)",
            vsmc_sha256=sha,
            vsmc_size_bytes=len(raw_bytes),
            cache_hit=False,
            success=True,
        )


class _SessionServicer(pb_grpc.SessionServiceServicer):
    def __init__(self, backend: _MockBackend) -> None:
        self._b = backend

    def GetAgentInfo(self, request: pb.GetAgentInfoRequest, context: grpc.ServicerContext) -> pb.GetAgentInfoResponse:
        return pb.GetAgentInfoResponse(
            agent_version="0.2.1-pymock",
            driver_name="mock-python",
            plcsim_api_version="mock-1.0",
            os_description=f"{platform.system()} {platform.release()}",
            max_instances=self._b.max_instances,
            active_sessions=len(self._b.sessions),
            is_elevated=False,
            warnings=["Running Python Mock Agent (no PLCSIM Advanced attached)."],
        )

    def CreateSession(self, request: pb.CreateSessionRequest, context: grpc.ServicerContext) -> pb.CreateSessionResponse:
        with self._b.lock:
            if len(self._b.sessions) >= self._b.max_instances:
                context.abort(grpc.StatusCode.RESOURCE_EXHAUSTED, "Agent instance capacity reached.")

            sid = uuid.uuid4().hex[:12]
            working_dir: Path | None = None
            if not request.attach_existing_instance:
                if not request.vsmc_sha256:
                    context.abort(grpc.StatusCode.INVALID_ARGUMENT, "vsmc_sha256 or attach_existing_instance required.")
                working_dir = self._b.sessions_dir / f"sess-{sid}"
                try:
                    self._b.extract_clean(request.vsmc_sha256, working_dir)
                except FileNotFoundError as exc:
                    context.abort(grpc.StatusCode.FAILED_PRECONDITION, str(exc))
                except ValueError as exc:
                    context.abort(grpc.StatusCode.INVALID_ARGUMENT, str(exc))

            now_ms = int(time.time() * 1000)
            ttl_s = max(10, request.lease_ttl_seconds or 60)
            hint = request.instance_name_hint or "TiaUt"
            inst_name = request.attach_existing_instance or f"{hint}_{sid}"

            state = _MockSessionState(
                session_id=sid,
                instance_name=inst_name,
                cpu_type=request.cpu_type or pb.CPU_TYPE_S7_1500,
                vsmc_sha256=request.vsmc_sha256,
                working_dir=working_dir,
                db_filters=list(request.db_filters),
                created_ms=now_ms,
                expires_ms=now_ms + ttl_s * 1000,
            )
            state.load_initial_tags()
            self._b.sessions[sid] = state

            return pb.CreateSessionResponse(
                session_id=sid,
                instance_name=inst_name,
                state=pb.OPERATING_STATE_RUN,
                tag_count=len(state.tags),
            )

    def ResetSession(self, request: pb.ResetSessionRequest, context: grpc.ServicerContext) -> pb.ResetSessionResponse:
        s = self._require(request.session_id, context)
        with s.lock:
            if request.mode != pb.RESET_MODE_NONE:
                if request.mode == pb.RESET_MODE_SNAPSHOT_RESTORE and s.vsmc_sha256 and s.working_dir:
                    self._b.extract_clean(s.vsmc_sha256, s.working_dir)
                s.plc_time_ns = 0
                s.cycle_count = 0
                s.valve_timeout_accum_ns = 0
                s.load_initial_tags()
            return pb.ResetSessionResponse(
                state=pb.OPERATING_STATE_RUN,
                plc_time_ns=s.plc_time_ns,
                cycle_count=s.cycle_count,
            )

    def DestroySession(self, request: pb.DestroySessionRequest, context: grpc.ServicerContext) -> pb.DestroySessionResponse:
        with self._b.lock:
            s = self._b.sessions.pop(request.session_id, None)
        if s and s.working_dir and s.working_dir.exists():
            shutil.rmtree(s.working_dir, ignore_errors=True)
        return pb.DestroySessionResponse()

    def Heartbeat(self, request: pb.HeartbeatRequest, context: grpc.ServicerContext) -> pb.HeartbeatResponse:
        s = self._require(request.session_id, context)
        ttl_s = max(10, request.extend_ttl_seconds or 60)
        s.expires_ms = int(time.time() * 1000) + ttl_s * 1000
        return pb.HeartbeatResponse(expires_at_unix_ms=s.expires_ms)

    def ListSessions(self, request: pb.ListSessionsRequest, context: grpc.ServicerContext) -> pb.ListSessionsResponse:
        items = [
            pb.SessionSummary(
                session_id=s.session_id,
                instance_name=s.instance_name,
                cpu_type=s.cpu_type,
                state=pb.OPERATING_STATE_RUN,
                created_at_unix_ms=s.created_ms,
                expires_at_unix_ms=s.expires_ms,
            )
            for s in self._b.sessions.values()
        ]
        return pb.ListSessionsResponse(sessions=items)

    def _require(self, sid: str, context: grpc.ServicerContext) -> _MockSessionState:
        s = self._b.sessions.get(sid)
        if s is None:
            context.abort(grpc.StatusCode.NOT_FOUND, f"Session '{sid}' not found.")
        return s


class _SimulationServicer(pb_grpc.SimulationServiceServicer):
    def __init__(self, backend: _MockBackend) -> None:
        self._b = backend

    def SyncTags(self, request: pb.SyncTagsRequest, context: grpc.ServicerContext) -> pb.SyncTagsResponse:
        s = self._require(request.session_id, context)
        descs = (
            [pb.TagDescriptor(path=k, data_type=type(v).__name__, area="DB") for k, v in s.tags.items()]
            if request.return_descriptors
            else []
        )
        return pb.SyncTagsResponse(tag_count=len(s.tags), tags=descs)

    def ReadTags(self, request: pb.ReadTagsRequest, context: grpc.ServicerContext) -> pb.ReadTagsResponse:
        s = self._require(request.session_id, context)
        with s.lock:
            return pb.ReadTagsResponse(
                values=self._read_list(s, request.paths),
                plc_time_ns=s.plc_time_ns,
                cycle_count=s.cycle_count,
            )

    def WriteTags(self, request: pb.WriteTagsRequest, context: grpc.ServicerContext) -> pb.WriteTagsResponse:
        s = self._require(request.session_id, context)
        with s.lock:
            for w in request.writes:
                s.tags[w.path] = from_proto_value(w.value)
        return pb.WriteTagsResponse()

    def StepCycles(self, request: pb.StepCyclesRequest, context: grpc.ServicerContext) -> pb.StepResult:
        s = self._require(request.session_id, context)
        with s.lock:
            for _ in range(request.cycles):
                s.execute_scan(_SCAN_CYCLE_NS)
            return pb.StepResult(
                plc_time_ns=s.plc_time_ns,
                cycle_count=s.cycle_count,
                state=pb.OPERATING_STATE_RUN,
            )

    def AdvanceTime(self, request: pb.AdvanceTimeRequest, context: grpc.ServicerContext) -> pb.StepResult:
        s = self._require(request.session_id, context)
        with s.lock:
            self._advance_ns(s, request.duration_ns)
            return pb.StepResult(
                plc_time_ns=s.plc_time_ns,
                cycle_count=s.cycle_count,
                state=pb.OPERATING_STATE_RUN,
            )

    def ExecuteStep(self, request: pb.ExecuteStepRequest, context: grpc.ServicerContext) -> pb.ExecuteStepResponse:
        s = self._require(request.session_id, context)
        with s.lock:
            for w in request.writes:
                s.tags[w.path] = from_proto_value(w.value)

            adv = request.WhichOneof("advance")
            if adv == "cycles":
                for _ in range(request.cycles):
                    s.execute_scan(_SCAN_CYCLE_NS)
            elif adv == "duration_ns":
                self._advance_ns(s, request.duration_ns)

            reads = self._read_list(s, request.read_paths) if request.read_paths else []
            return pb.ExecuteStepResponse(
                values=reads,
                plc_time_ns=s.plc_time_ns,
                cycle_count=s.cycle_count,
                state=pb.OPERATING_STATE_RUN,
            )

    def _advance_ns(self, s: _MockSessionState, duration_ns: int) -> None:
        rem = duration_ns
        while rem > 0:
            step = min(rem, _SCAN_CYCLE_NS)
            s.execute_scan(step)
            rem -= step

    def _read_list(self, s: _MockSessionState, paths: Any) -> list[pb.TagRead]:
        out: list[pb.TagRead] = []
        for p in paths:
            if p in s.tags:
                out.append(pb.TagRead(path=p, value=to_proto_value(s.tags[p])))
            else:
                out.append(pb.TagRead(path=p, error=f"Tag '{p}' does not exist in mock PLC."))
        return out

    def _require(self, sid: str, context: grpc.ServicerContext) -> _MockSessionState:
        s = self._b.sessions.get(sid)
        if s is None:
            context.abort(grpc.StatusCode.NOT_FOUND, f"Session '{sid}' not found.")
        return s


class InProcessMockAgent:
    """Starts a real loopback gRPC mock agent in-process (for tests and `--mock` CLI runs)."""

    def __init__(self, *, auth_token: str | None = None, data_dir: Path | None = None) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="tiaut-mock-") if data_dir is None else None
        self._data_dir = data_dir or Path(self._tmp.name)  # type: ignore[union-attr]
        self._backend = _MockBackend(self._data_dir)
        interceptors = [_BearerInterceptor(auth_token)] if auth_token else []
        self._server = grpc.server(futures.ThreadPoolExecutor(max_workers=8), interceptors=interceptors)
        pb_grpc.add_ArtifactServiceServicer_to_server(_ArtifactServicer(self._backend), self._server)
        pb_grpc.add_SessionServiceServicer_to_server(_SessionServicer(self._backend), self._server)
        pb_grpc.add_SimulationServiceServicer_to_server(_SimulationServicer(self._backend), self._server)
        pb_grpc.add_BuildServiceServicer_to_server(_BuildServicer(self._backend), self._server)
        self.address = ""

    def start(self, listen: str = "127.0.0.1:0") -> str:
        port = self._server.add_insecure_port(listen)
        host = listen.rsplit(":", 1)[0]
        self.address = f"{host}:{port}"
        self._server.start()
        return self.address

    def stop(self) -> None:
        self._server.stop(grace=1.0).wait()
        if self._tmp is not None:
            self._tmp.cleanup()


def main() -> None:
    parser = argparse.ArgumentParser(description="TiaUnitTest Python Mock gRPC Agent")
    parser.add_argument("--listen", default="127.0.0.1:50051", help="Bind address (host:port)")
    parser.add_argument("--auth-token", default=None, help="Optional Bearer auth token")
    args = parser.parse_args()

    agent = InProcessMockAgent(auth_token=args.auth_token)
    addr = agent.start(args.listen)
    print(f"TiaUnitTest Python Mock Agent listening on {addr}", flush=True)
    try:
        while True:
            time.sleep(1.0)
    except KeyboardInterrupt:
        agent.stop()


if __name__ == "__main__":
    main()
