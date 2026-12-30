"""Core IEC 61131-3 types, durations, tolerance helpers, and Protobuf mappers."""

from __future__ import annotations

import math
import re
from dataclasses import dataclass
from enum import StrEnum
from typing import Any

from tiaut.proto.tiaut.v1 import sim_agent_pb2 as pb

_DURATION_PART_RE = re.compile(r"(\d+(?:\.\d+)?)\s*(ns|us|µs|ms|s|m|h)", re.IGNORECASE)
_UNIT_TO_NS: dict[str, int] = {
    "ns": 1,
    "us": 1_000,
    "µs": 1_000,
    "ms": 1_000_000,
    "s": 1_000_000_000,
    "m": 60_000_000_000,
    "h": 3_600_000_000_000,
}


class CpuType(StrEnum):
    S7_1500 = "S7_1500"
    S7_1200_G2 = "S7_1200_G2"

    def to_proto(self) -> int:
        if self is CpuType.S7_1200_G2:
            return pb.CPU_TYPE_S7_1200_G2
        return pb.CPU_TYPE_S7_1500


class ResetMode(StrEnum):
    COLD_RESTART = "cold_restart"
    SNAPSHOT_RESTORE = "snapshot_restore"
    NONE = "none"

    def to_proto(self) -> int:
        if self is ResetMode.SNAPSHOT_RESTORE:
            return pb.RESET_MODE_SNAPSHOT_RESTORE
        if self is ResetMode.NONE:
            return pb.RESET_MODE_NONE
        return pb.RESET_MODE_COLD_RESTART


@dataclass(frozen=True)
class Time:
    """Represents an IEC 61131-3 TIME / LTIME duration with nanosecond precision."""

    ns: int

    @classmethod
    def nanoseconds(cls, value: int) -> Time:
        return cls(int(value))

    @classmethod
    def microseconds(cls, value: float) -> Time:
        return cls(int(round(value * 1_000)))

    @classmethod
    def ms(cls, value: float) -> Time:
        return cls(int(round(value * 1_000_000)))

    @classmethod
    def seconds(cls, value: float) -> Time:
        return cls(int(round(value * 1_000_000_000)))

    @classmethod
    def minutes(cls, value: float) -> Time:
        return cls(int(round(value * 60_000_000_000)))

    @classmethod
    def parse(cls, spec: Time | int | float | str) -> Time:
        if isinstance(spec, Time):
            return spec
        if isinstance(spec, (int, float)):
            # Bare numeric durations are interpreted as seconds
            return cls.seconds(float(spec))
        text = spec.strip()
        # Strip optional IEC literal prefix like T#5s or LT#250ms
        if text.upper().startswith(("T#", "TIME#", "LT#", "LTIME#")):
            text = text.split("#", 1)[1]
        pos = 0
        total_ns = 0
        for match in _DURATION_PART_RE.finditer(text):
            if text[pos : match.start()].strip(" _"):
                raise ValueError(f"Invalid duration syntax: '{spec}'")
            val = float(match.group(1))
            unit = match.group(2).lower()
            total_ns += int(round(val * _UNIT_TO_NS[unit]))
            pos = match.end()
        if pos == 0 or text[pos:].strip(" _"):
            raise ValueError(f"Invalid duration syntax: '{spec}'")
        return cls(total_ns)

    @property
    def total_ms(self) -> float:
        return self.ns / 1_000_000.0

    @property
    def total_seconds(self) -> float:
        return self.ns / 1_000_000_000.0

    def __str__(self) -> str:
        if self.ns == 0:
            return "0ms"
        if self.ns % 1_000_000_000 == 0:
            return f"{self.ns // 1_000_000_000}s"
        if self.ns % 1_000_000 == 0:
            return f"{self.ns // 1_000_000}ms"
        return f"{self.total_ms:.3f}ms"


@dataclass(frozen=True)
class IecValue:
    """Explicitly typed IEC 61131-3 scalar value (e.g. IecValue(42, 'INT'))."""

    value: Any
    iec_type: str


@dataclass(frozen=True)
class ApproxValue:
    """Tolerance-band comparison for REAL/LREAL PLC tags (SIMATIC CC018 / PLC-SE007)."""

    expected: float
    abs_tol: float = 1e-6
    rel_tol: float = 1e-6

    def matches(self, actual: Any) -> bool:
        if isinstance(actual, bool) or not isinstance(actual, (int, float)):
            return False
        return math.isclose(float(actual), self.expected, rel_tol=self.rel_tol, abs_tol=self.abs_tol)

    def __eq__(self, other: object) -> bool:
        return self.matches(other)

    def __repr__(self) -> str:
        return f"approx({self.expected}, abs_tol={self.abs_tol}, rel_tol={self.rel_tol})"


def approx(expected: float, *, abs: float = 1e-6, rel: float = 1e-6) -> ApproxValue:
    """Create a floating-point tolerance matcher for REAL/LREAL assertions."""
    return ApproxValue(expected=float(expected), abs_tol=abs, rel_tol=rel)


def to_proto_value(val: Any) -> pb.PlcValue:
    """Convert a Python scalar, Time, or IecValue into a Protobuf PlcValue."""
    hint = ""
    raw = val
    if isinstance(val, IecValue):
        raw = val.value
        hint = val.iec_type.upper()

    if isinstance(raw, bool):
        return pb.PlcValue(bool_val=raw, iec_type_hint=hint)
    if isinstance(raw, Time):
        return pb.PlcValue(duration_ns=raw.ns, iec_type_hint=hint)
    if isinstance(raw, int):
        if hint in {"BYTE", "WORD", "DWORD", "LWORD", "USINT", "UINT", "UDINT", "ULINT"}:
            return pb.PlcValue(uint_val=raw, iec_type_hint=hint)
        return pb.PlcValue(int_val=raw, iec_type_hint=hint)
    if isinstance(raw, float):
        return pb.PlcValue(float_val=raw, iec_type_hint=hint)
    if isinstance(raw, str):
        return pb.PlcValue(string_val=raw, iec_type_hint=hint)
    if isinstance(raw, (bytes, bytearray)):
        return pb.PlcValue(raw_bytes=bytes(raw), iec_type_hint=hint)

    raise TypeError(f"Unsupported PLC tag value type: {type(raw).__name__} ({raw!r})")


def from_proto_value(pv: pb.PlcValue) -> Any:
    """Convert a Protobuf PlcValue back to a native Python scalar or Time."""
    kind = pv.WhichOneof("value")
    if kind == "bool_val":
        return pv.bool_val
    if kind == "int_val":
        return pv.int_val
    if kind == "uint_val":
        return pv.uint_val
    if kind == "float_val":
        return pv.float_val
    if kind == "duration_ns":
        return Time.nanoseconds(pv.duration_ns)
    if kind == "string_val":
        return pv.string_val
    if kind == "raw_bytes":
        return pv.raw_bytes
    return None
