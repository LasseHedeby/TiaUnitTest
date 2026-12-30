"""Pydantic schema for declarative *.tiaut.yaml test suites."""

from __future__ import annotations

from pathlib import Path
from typing import Any

import yaml
from pydantic import BaseModel, ConfigDict, Field, model_validator

from tiaut.client.types import CpuType, ResetMode


class TargetConfig(BaseModel):
    model_config = ConfigDict(extra="forbid")

    vsmc: str | None = None
    attach_instance: str | None = None
    cpu_type: CpuType = CpuType.S7_1500
    dbs: list[str] = Field(default_factory=list)
    include_non_hmi_tags: bool = True
    reset_between_tests: ResetMode = ResetMode.SNAPSHOT_RESTORE
    lease_ttl_seconds: int = 60

    @model_validator(mode="after")
    def _validate_target_source(self) -> TargetConfig:
        if not self.vsmc and not self.attach_instance:
            raise ValueError("target must specify either 'vsmc' or 'attach_instance'.")
        return self


class WaitUntilConfig(BaseModel):
    model_config = ConfigDict(extra="forbid")

    tag: str
    equals: Any = True
    timeout: str | int | float = "5s"
    step_time: str | int | float = "50ms"


class StepSpec(BaseModel):
    model_config = ConfigDict(extra="forbid", populate_by_name=True)

    description: str | None = None
    write: dict[str, Any] | None = None
    run_cycles: int | None = Field(default=None, ge=0)
    run_time: str | int | float | None = None
    scale_factor: float = 0.0
    wait_until: WaitUntilConfig | None = None
    assert_: dict[str, Any] | None = Field(default=None, alias="assert")
    reset: ResetMode | None = None

    @model_validator(mode="after")
    def _validate_step(self) -> StepSpec:
        if self.run_cycles is not None and self.run_time is not None:
            raise ValueError("A single step cannot specify both 'run_cycles' and 'run_time'.")
        if not any(
            x is not None
            for x in (self.write, self.run_cycles, self.run_time, self.wait_until, self.assert_, self.reset)
        ):
            raise ValueError("Empty step: specify at least one action (write, run_cycles, run_time, wait_until, assert, reset).")
        return self


class TestCaseSpec(BaseModel):
    model_config = ConfigDict(extra="forbid")

    name: str
    description: str | None = None
    tags: list[str] = Field(default_factory=list)
    skip: str | None = None
    steps: list[StepSpec] = Field(min_length=1)


class SuiteSpec(BaseModel):
    model_config = ConfigDict(extra="forbid")

    schema_version: int = 1
    suite: str
    target: TargetConfig
    vars: dict[str, str] = Field(default_factory=dict)
    setup: list[StepSpec] = Field(default_factory=list)
    teardown: list[StepSpec] = Field(default_factory=list)
    tests: list[TestCaseSpec] = Field(min_length=1)


def load_suite_yaml(path: Path) -> SuiteSpec:
    """Parse and validate a *.tiaut.yaml file."""
    data = yaml.safe_load(path.read_text(encoding="utf-8"))
    if not isinstance(data, dict):
        raise ValueError(f"Invalid YAML test suite in {path}: expected mapping at root.")
    return SuiteSpec.model_validate(data)
