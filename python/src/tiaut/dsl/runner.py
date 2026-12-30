"""Declarative YAML test suite executor built on PlcSession."""

from __future__ import annotations

import time
from collections.abc import Callable
from concurrent.futures import ThreadPoolExecutor, as_completed
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

from tiaut.assertions.engine import AssertionFailure, evaluate_assertion
from tiaut.client.session import AgentClient, PlcSession
from tiaut.client.types import ResetMode, Time
from tiaut.dsl.schema import StepSpec, SuiteSpec, TestCaseSpec, load_suite_yaml


@dataclass
class CaseResult:
    name: str
    status: str  # "passed" | "failed" | "skipped" | "error"
    duration_s: float
    plc_time_ms: float = 0.0
    cycle_count: int = 0
    failures: list[str] = field(default_factory=list)
    skip_reason: str | None = None


@dataclass
class SuiteResult:
    suite_name: str
    source_path: Path
    duration_s: float
    cases: list[CaseResult] = field(default_factory=list)

    @property
    def passed(self) -> int:
        return sum(1 for c in self.cases if c.status == "passed")

    @property
    def failed(self) -> int:
        return sum(1 for c in self.cases if c.status in {"failed", "error"})

    @property
    def skipped(self) -> int:
        return sum(1 for c in self.cases if c.status == "skipped")

    @property
    def ok(self) -> bool:
        return self.failed == 0


def run_yaml_suite(
    suite_path: Path,
    client: AgentClient,
    *,
    name_filter: str | None = None,
    tag_filter: str | None = None,
    vsmc_override: Path | None = None,
    jobs: int = 1,
    on_status: Callable[[str], None] | None = None,
    on_session_ready: Callable[[str, str, int], None] | None = None,
    on_case_done: Callable[[int, int, CaseResult], None] | None = None,
) -> SuiteResult:
    """Load and execute a single *.tiaut.yaml test suite against an AgentClient.

    When ``jobs > 1`` and the suite uses a VSMC artifact (not ``attach_instance``),
    test cases are sharded across up to ``jobs`` parallel isolated virtual PLC sessions.
    """
    spec = load_suite_yaml(suite_path)
    t0 = time.perf_counter()

    vsmc_path: Path | None = None
    if vsmc_override is not None:
        vsmc_path = vsmc_override.resolve()
    elif spec.target.vsmc:
        candidate = Path(spec.target.vsmc)
        vsmc_path = candidate if candidate.is_absolute() else (suite_path.parent / candidate).resolve()

    selected_cases = [
        c
        for c in spec.tests
        if (not name_filter or name_filter.lower() in c.name.lower())
        and (not tag_filter or tag_filter in c.tags)
    ]
    total = len(selected_cases)
    if total == 0:
        return SuiteResult(suite_name=spec.suite, source_path=suite_path, duration_s=0.0, cases=[])

    # Pre-upload VSMC once before fanning out parallel workers so they all hit the SHA-256 cache.
    effective_jobs = max(1, min(jobs, total))
    if spec.target.attach_instance:
        effective_jobs = 1
    elif effective_jobs > 1 and vsmc_path is not None:
        client.ensure_vsmc_uploaded(vsmc_path, on_progress=on_status)

    if effective_jobs == 1:
        case_results = _run_case_shard(
            client=client,
            spec=spec,
            vsmc_path=vsmc_path,
            indexed_cases=list(enumerate(selected_cases)),
            total=total,
            shard_id=None,
            on_status=on_status,
            on_session_ready=on_session_ready,
            on_case_done=on_case_done,
        )
    else:
        shards: list[list[tuple[int, TestCaseSpec]]] = [[] for _ in range(effective_jobs)]
        for i, case in enumerate(selected_cases):
            shards[i % effective_jobs].append((i, case))

        ordered: dict[int, CaseResult] = {}
        with ThreadPoolExecutor(max_workers=effective_jobs) as pool:
            futures = {
                pool.submit(
                    _run_case_shard,
                    client=client,
                    spec=spec,
                    vsmc_path=vsmc_path,
                    indexed_cases=shard,
                    total=total,
                    shard_id=shard_idx + 1,
                    on_status=on_status,
                    on_session_ready=on_session_ready,
                    on_case_done=on_case_done,
                ): shard
                for shard_idx, shard in enumerate(shards)
                if shard
            }
            for fut in as_completed(futures):
                shard_items = futures[fut]
                shard_results = fut.result()
                for (orig_idx, _), res in zip(shard_items, shard_results, strict=True):
                    ordered[orig_idx] = res

        case_results = [ordered[i] for i in range(total)]

    return SuiteResult(
        suite_name=spec.suite,
        source_path=suite_path,
        duration_s=time.perf_counter() - t0,
        cases=case_results,
    )


def _run_case_shard(
    *,
    client: AgentClient,
    spec: SuiteSpec,
    vsmc_path: Path | None,
    indexed_cases: list[tuple[int, TestCaseSpec]],
    total: int,
    shard_id: int | None,
    on_status: Callable[[str], None] | None,
    on_session_ready: Callable[[str, str, int], None] | None,
    on_case_done: Callable[[int, int, CaseResult], None] | None,
) -> list[CaseResult]:
    hint = f"{spec.suite}_w{shard_id}" if shard_id is not None else spec.suite
    results: list[CaseResult] = []
    with client.create_session(
        vsmc=vsmc_path,
        cpu_type=spec.target.cpu_type,
        dbs=spec.target.dbs,
        include_non_hmi_tags=spec.target.include_non_hmi_tags,
        lease_ttl_seconds=spec.target.lease_ttl_seconds,
        instance_name_hint=hint,
        attach_existing_instance=spec.target.attach_instance,
        on_progress=on_status,
    ) as session:
        if on_session_ready:
            on_session_ready(spec.suite, session.instance_name, session.tag_count)

        ran_any = False
        for orig_idx, case in indexed_cases:
            if case.skip:
                res = CaseResult(name=case.name, status="skipped", duration_s=0.0, skip_reason=case.skip)
                results.append(res)
                if on_case_done:
                    on_case_done(orig_idx + 1, total, res)
                continue

            if ran_any and spec.target.reset_between_tests is not ResetMode.NONE:
                if on_status:
                    on_status(
                        f"Resetting PLC ({spec.target.reset_between_tests.value}) before test {orig_idx + 1}/{total}..."
                    )
                session.reset(spec.target.reset_between_tests)

            res = _execute_case(session, spec, case, orig_idx + 1, total, on_status)
            ran_any = True
            results.append(res)
            if on_case_done:
                on_case_done(orig_idx + 1, total, res)

        if on_status:
            on_status(f"Cleaning up session {session.instance_name}...")

    return results


def _execute_case(
    session: PlcSession,
    spec: SuiteSpec,
    case: TestCaseSpec,
    index: int,
    total: int,
    on_status: Callable[[str], None] | None,
) -> CaseResult:
    t0 = time.perf_counter()
    failures: list[str] = []
    status = "passed"

    try:
        for step in spec.setup:
            _execute_step(session, step, spec.vars, failures)

        for step_idx, step in enumerate(case.steps, start=1):
            if on_status:
                detail = _describe_step(step)
                on_status(f"[{index}/{total}] {case.name} — step {step_idx}/{len(case.steps)} ({detail})")
            step_failures: list[str] = []
            _execute_step(session, step, spec.vars, step_failures)
            if step_failures:
                prefix = f"Step {step_idx}" + (f" ({step.description})" if step.description else "")
                failures.extend(
                    f"{prefix} [plc_time={session.plc_time}, cycle={session.cycle_count}]: {msg}"
                    for msg in step_failures
                )
                status = "failed"
                break
    except Exception as exc:
        status = "error"
        failures.append(f"{type(exc).__name__}: {exc}")
    finally:
        for step in spec.teardown:
            try:
                _execute_step(session, step, spec.vars, [])
            except Exception:
                pass

    return CaseResult(
        name=case.name,
        status=status,
        duration_s=time.perf_counter() - t0,
        plc_time_ms=session.plc_time.total_ms,
        cycle_count=session.cycle_count,
        failures=failures,
    )


def _describe_step(step: StepSpec) -> str:
    if step.description:
        return step.description
    parts: list[str] = []
    if step.write:
        parts.append(f"write {len(step.write)} tag(s)")
    if step.run_cycles is not None:
        parts.append(f"run_cycles {step.run_cycles}")
    if step.run_time is not None:
        parts.append(f"run_time {step.run_time}")
    if step.wait_until is not None:
        parts.append(f"wait_until {step.wait_until.tag}")
    if step.assert_:
        parts.append(f"assert {len(step.assert_)} tag(s)")
    if step.reset is not None:
        parts.append(f"reset {step.reset.value}")
    return ", ".join(parts) or "step"


def _execute_step(
    session: PlcSession,
    step: StepSpec,
    aliases: dict[str, str],
    failures: list[str],
) -> None:
    if step.reset is not None:
        session.reset(step.reset)

    resolved_writes = (
        {_resolve_tag(k, aliases): v for k, v in step.write.items()} if step.write else None
    )
    resolved_asserts = (
        {_resolve_tag(k, aliases): v for k, v in step.assert_.items()} if step.assert_ else None
    )

    # Use compound ExecuteStep RPC when write / advance / assert appear in the same step
    if step.wait_until is None:
        if resolved_writes or step.run_cycles is not None or step.run_time is not None or resolved_asserts:
            snap = session.execute_step(
                writes=resolved_writes,
                cycles=step.run_cycles,
                duration=step.run_time,
                scale_factor=step.scale_factor,
                reads=list(resolved_asserts.keys()) if resolved_asserts else None,
            )
            if resolved_asserts:
                _check_assertions(snap.values, resolved_asserts, failures)
        return

    # wait_until path: apply writes/advances first, then poll wait_until, then evaluate assertions
    if resolved_writes:
        session.write(resolved_writes)
    if step.run_cycles is not None:
        session.run_cycles(step.run_cycles)
    elif step.run_time is not None:
        session.run_time(step.run_time, scale_factor=step.scale_factor)

    wu = step.wait_until
    target_tag = _resolve_tag(wu.tag, aliases)
    session.wait_until(
        target_tag,
        wu.equals,
        timeout=Time.parse(wu.timeout),
        step_time=Time.parse(wu.step_time),
    )

    if resolved_asserts:
        values = session.read_many(resolved_asserts.keys())
        _check_assertions(values, resolved_asserts, failures)


def _check_assertions(
    actuals: dict[str, Any],
    expected_map: dict[str, Any],
    failures: list[str],
) -> None:
    for tag, spec in expected_map.items():
        res: AssertionFailure | None = evaluate_assertion(tag, actuals.get(tag), spec)
        if res is not None:
            failures.append(res.message)


def _resolve_tag(raw: str, aliases: dict[str, str]) -> str:
    if raw.startswith("$"):
        key = raw[1:]
        if key not in aliases:
            raise KeyError(f"Undefined tag variable alias '{raw}'. Declared vars: {sorted(aliases.keys())}")
        return aliases[key]
    return raw
