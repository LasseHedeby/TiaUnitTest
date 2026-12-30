"""Assertion engine supporting exact, floating-point tolerance (CC018), and range checks."""

from __future__ import annotations

from dataclasses import dataclass
from typing import Any

from tiaut.client.types import ApproxValue, Time


@dataclass(frozen=True)
class AssertionFailure:
    tag: str
    expected_desc: str
    actual: Any
    message: str


def evaluate_assertion(tag: str, actual: Any, expected_spec: Any) -> AssertionFailure | None:
    """Evaluate a single tag against an expected value or matcher dict.

    Returns None when the assertion passes, or an AssertionFailure when it fails.
    """
    if isinstance(expected_spec, ApproxValue):
        if expected_spec.matches(actual):
            return None
        return AssertionFailure(
            tag=tag,
            expected_desc=repr(expected_spec),
            actual=actual,
            message=f"{tag}: expected {expected_spec!r}, got {actual!r}",
        )

    if isinstance(expected_spec, dict):
        return _evaluate_dict_matcher(tag, actual, expected_spec)

    if isinstance(actual, Time) and isinstance(expected_spec, str):
        expected_time = Time.parse(expected_spec)
        if actual == expected_time:
            return None
        return AssertionFailure(
            tag=tag,
            expected_desc=str(expected_time),
            actual=actual,
            message=f"{tag}: expected {expected_time}, got {actual}",
        )

    # Strict bool check in Python (avoid True == 1 false positives)
    if isinstance(expected_spec, bool) or isinstance(actual, bool):
        if type(actual) is type(expected_spec) and actual == expected_spec:
            return None
        return AssertionFailure(
            tag=tag,
            expected_desc=repr(expected_spec),
            actual=actual,
            message=f"{tag}: expected {expected_spec!r}, got {actual!r}",
        )

    if actual == expected_spec:
        return None

    return AssertionFailure(
        tag=tag,
        expected_desc=repr(expected_spec),
        actual=actual,
        message=f"{tag}: expected {expected_spec!r}, got {actual!r}",
    )


def _evaluate_dict_matcher(tag: str, actual: Any, spec: dict[str, Any]) -> AssertionFailure | None:
    if "approx" in spec:
        matcher = ApproxValue(
            expected=float(spec["approx"]),
            abs_tol=float(spec.get("abs_tol", spec.get("tol", 1e-6))),
            rel_tol=float(spec.get("rel_tol", 1e-6)),
        )
        return evaluate_assertion(tag, actual, matcher)

    if "ne" in spec:
        if actual != spec["ne"]:
            return None
        return AssertionFailure(tag, f"!= {spec['ne']!r}", actual, f"{tag}: expected != {spec['ne']!r}, got {actual!r}")

    if "min" in spec or "max" in spec:
        lo = spec.get("min")
        hi = spec.get("max")
        if isinstance(actual, bool) or not isinstance(actual, (int, float)):
            return AssertionFailure(tag, f"in [{lo}, {hi}]", actual, f"{tag}: non-numeric value {actual!r}")
        if (lo is None or actual >= lo) and (hi is None or actual <= hi):
            return None
        return AssertionFailure(
            tag, f"in [{lo}, {hi}]", actual, f"{tag}: expected value in [{lo}, {hi}], got {actual!r}"
        )

    for op_key, op_label, fn in (
        ("gt", ">", lambda a, b: a > b),
        ("gte", ">=", lambda a, b: a >= b),
        ("lt", "<", lambda a, b: a < b),
        ("lte", "<=", lambda a, b: a <= b),
    ):
        if op_key in spec:
            bound = spec[op_key]
            if not isinstance(actual, bool) and isinstance(actual, (int, float)) and fn(actual, bound):
                return None
            return AssertionFailure(
                tag, f"{op_label} {bound!r}", actual, f"{tag}: expected {op_label} {bound!r}, got {actual!r}"
            )

    raise ValueError(f"Unknown assertion matcher keys for {tag}: {sorted(spec.keys())}")
