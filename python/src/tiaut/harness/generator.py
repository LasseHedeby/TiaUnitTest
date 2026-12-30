"""Style-compliant SIMATIC SCL Test Harness Generator (Tier 2 Style Guide V2.1.0 & CC001-CC032).

Generates disposable TIA Portal external source files for isolated unit testing of FBs & FCs:
  - <Prefix>Control.db    : Optimized Global DB holding inputs, inOuts, outputs, retVal & callCount
  - <Prefix>Harness.scl   : Optimized FB dispatching target FBs (multi-instance) & FCs via CASE..ELSE
  - <Prefix>Main.scl      : Optional disposable OB1 invoking "Inst<Prefix>Harness"()
  - test_<prefix>.tiaut.yaml : Optional starter YAML suite pre-populated with tag aliases
"""

from __future__ import annotations

import re
from dataclasses import dataclass, field
from datetime import date
from pathlib import Path

from tiaut.harness.parser import SclBlockInterface, SclParameter

_ARRAY_STAR_RE = re.compile(r"^\s*ARRAY\s*\[\s*\*\s*\]\s*OF\s+(.+)$", re.IGNORECASE)
_UNBOUNDED_STRING_RE = re.compile(r"^(W?STRING)$", re.IGNORECASE)


@dataclass(frozen=True)
class HarnessOptions:
    prefix: str = "Test"
    with_ob1: bool = False
    with_yaml: bool = False
    cpu_type: str = "S7_1500"
    array_star_length: int = 16
    string_default_length: int = 254


@dataclass
class GeneratedHarness:
    files: dict[str, str] = field(default_factory=dict)
    warnings: list[str] = field(default_factory=list)

    def write_to(self, output_dir: Path) -> list[Path]:
        output_dir.mkdir(parents=True, exist_ok=True)
        written: list[Path] = []
        for filename, content in self.files.items():
            # Enforce pure 7-bit ASCII for TIA Portal external source import (TIA-ASCII)
            content.encode("ascii")
            target = output_dir / filename
            target.write_text(content, encoding="ascii", newline="\n")
            written.append(target)
        return written


def generate_harness(
    blocks: list[SclBlockInterface],
    options: HarnessOptions | None = None,
) -> GeneratedHarness:
    """Generate TIA Portal test harness sources for one or more parsed FB/FC interfaces."""
    if not blocks:
        raise ValueError("No FUNCTION_BLOCK or FUNCTION interfaces were provided to generate_harness.")

    opts = options or HarnessOptions()
    prefix = _to_upper_camel(opts.prefix)
    control_db = f"{prefix}Control"
    harness_fb = f"{prefix}Harness"
    harness_inst_db = f"Inst{harness_fb}"

    warnings: list[str] = []
    files: dict[str, str] = {}

    files[f"{control_db}.db"] = _render_control_db(blocks, control_db, opts, warnings)
    files[f"{harness_fb}.scl"] = _render_harness_fb(blocks, control_db, harness_fb, opts)

    if opts.with_ob1:
        files[f"{harness_inst_db}.db"] = _render_instance_db(harness_fb, harness_inst_db)
        files[f"{prefix}Main.scl"] = _render_ob1(harness_fb, harness_inst_db)

    if opts.with_yaml:
        files[f"test_{prefix.lower()}.tiaut.yaml"] = _render_starter_yaml(blocks, control_db, opts)

    return GeneratedHarness(files=files, warnings=warnings)


def _render_control_db(
    blocks: list[SclBlockInterface],
    db_name: str,
    opts: HarnessOptions,
    warnings: list[str],
) -> str:
    lines: list[str] = [
        f'DATA_BLOCK "{db_name}"',
        "{ S7_Optimized_Access := 'TRUE' }",
        "VERSION : 0.1",
        "NON_RETAIN",
        "  STRUCT",
        "    activeBlockId : UInt := 0;",
    ]

    for blk in blocks:
        field_name = _to_lower_camel(blk.name)
        lines.append(f"    {field_name} : STRUCT")
        lines.append("      enable : Bool := TRUE;")
        lines.append("      callCount : DInt := 0;")

        if blk.inputs:
            lines.append("      in : STRUCT")
            for p in blk.inputs:
                lines.append(_format_db_member(p, blk.name, opts, warnings, indent="        "))
            lines.append("      END_STRUCT;")

        if blk.in_outs:
            lines.append("      inOut : STRUCT")
            for p in blk.in_outs:
                lines.append(_format_db_member(p, blk.name, opts, warnings, indent="        "))
            lines.append("      END_STRUCT;")

        if blk.outputs:
            lines.append("      out : STRUCT")
            for p in blk.outputs:
                lines.append(_format_db_member(p, blk.name, opts, warnings, indent="        "))
            lines.append("      END_STRUCT;")

        if blk.kind == "FC" and blk.return_type and blk.return_type.upper() != "VOID":
            ret_type = _normalize_db_type(blk.return_type, f"{blk.name}.retVal", opts, warnings)
            lines.append(f"      retVal : {ret_type};")

        lines.append("    END_STRUCT;")

    lines.extend(
        [
            "  END_STRUCT;",
            "",
            "BEGIN",
            "END_DATA_BLOCK",
            "",
        ]
    )
    return "\n".join(lines)


def _render_harness_fb(
    blocks: list[SclBlockInterface],
    control_db: str,
    harness_fb: str,
    opts: HarnessOptions,
) -> str:
    today = date.today().isoformat()
    fb_blocks = [b for b in blocks if b.kind == "FB"]

    lines: list[str] = [
        f'FUNCTION_BLOCK "{harness_fb}"',
        "{ S7_Optimized_Access := 'TRUE' }",
        "VERSION : 0.1",
    ]

    if fb_blocks:
        lines.append("  VAR")
        for blk in fb_blocks:
            lines.append(f'    inst{_to_upper_camel(blk.name)} : "{blk.name}";')
        lines.append("  END_VAR")
        lines.append("")

    lines.append("  VAR CONSTANT")
    lines.append("    BLOCK_ID_ALL : UInt := 0;")
    for idx, blk in enumerate(blocks, start=1):
        lines.append(f"    BLOCK_ID_{_to_upper_snake(blk.name)} : UInt := {idx};")
    lines.append("  END_VAR")
    lines.append("")
    lines.append("BEGIN")
    lines.extend(
        [
            "  REGION Description header",
            "    //=========================================================================",
            "    // TiaUnitTest Auto-Generated Test Harness",
            "    //-------------------------------------------------------------------------",
            f"    // Target CPU:     {opts.cpu_type} (PLCSIM Advanced V8.0+)",
            f"    // Control DB:     {control_db}",
            f"    // Blocks covered: {', '.join(b.name for b in blocks)}",
            "    //-------------------------------------------------------------------------",
            "    // Change log table:",
            "    // Version  Date        Expert in charge  Changes applied",
            f"    // 01.00.00 {today}  TiaUnitTest       Auto-generated test harness",
            "    //=========================================================================",
            "  END_REGION",
            "",
            "  REGION Dispatch unit under test",
            f'    CASE "{control_db}".activeBlockId OF',
            "      #BLOCK_ID_ALL:",
        ]
    )

    for blk in blocks:
        field_name = _to_lower_camel(blk.name)
        lines.append(f'        IF "{control_db}".{field_name}.enable THEN')
        lines.extend(_render_block_invocation(blk, control_db, indent="          "))
        lines.append("        END_IF;")

    for blk in blocks:
        const_name = f"#BLOCK_ID_{_to_upper_snake(blk.name)}"
        lines.append("")
        lines.append(f"      {const_name}:")
        lines.extend(_render_block_invocation(blk, control_db, indent="        "))

    lines.extend(
        [
            "",
            "      ELSE",
            "        ; // Unknown activeBlockId: intentionally do nothing (PLC-DA017)",
            "    END_CASE;",
            "  END_REGION",
            "END_FUNCTION_BLOCK",
            "",
        ]
    )
    return "\n".join(lines)


def _render_block_invocation(
    blk: SclBlockInterface,
    control_db: str,
    *,
    indent: str,
) -> list[str]:
    field_name = _to_lower_camel(blk.name)
    base = f'"{control_db}".{field_name}'
    args: list[str] = []

    for p in blk.inputs:
        args.append(f"{p.name} := {base}.in.{p.name}")
    for p in blk.in_outs:
        args.append(f"{p.name} := {base}.inOut.{p.name}")
    for p in blk.outputs:
        args.append(f"{p.name} => {base}.out.{p.name}")

    lines: list[str] = []
    if blk.kind == "FB":
        callee = f"#inst{_to_upper_camel(blk.name)}"
        prefix = f"{indent}{callee}"
    else:
        has_ret = bool(blk.return_type and blk.return_type.upper() != "VOID")
        prefix = f'{indent}{base}.retVal := "{blk.name}"' if has_ret else f'{indent}"{blk.name}"'

    if not args:
        lines.append(f"{prefix}();")
    else:
        lines.append(f"{prefix}(")
        for idx, arg in enumerate(args):
            comma = "," if idx < len(args) - 1 else ""
            lines.append(f"{indent}  {arg}{comma}")
        lines.append(f"{indent});")

    lines.append(f"{indent}{base}.callCount := {base}.callCount + 1;")
    return lines


def _render_instance_db(harness_fb: str, harness_inst_db: str) -> str:
    return "\n".join(
        [
            f'DATA_BLOCK "{harness_inst_db}"',
            "{ S7_Optimized_Access := 'TRUE' }",
            "VERSION : 0.1",
            "NON_RETAIN",
            f'"{harness_fb}"',
            "",
            "BEGIN",
            "END_DATA_BLOCK",
            "",
        ]
    )


def _render_ob1(harness_fb: str, harness_inst_db: str) -> str:
    today = date.today().isoformat()
    return "\n".join(
        [
            'ORGANIZATION_BLOCK "Main"',
            "{ S7_Optimized_Access := 'TRUE' }",
            "VERSION : 0.1",
            "BEGIN",
            "  REGION Description header",
            "    //=========================================================================",
            "    // TiaUnitTest Disposable Test OB1",
            "    //-------------------------------------------------------------------------",
            f"    // Calls {harness_fb} via single-instance DB {harness_inst_db}.",
            f"    // Generated: {today}",
            "    //=========================================================================",
            "  END_REGION",
            "",
            "  REGION Execute test harness",
            f'    "{harness_inst_db}"();',
            "  END_REGION",
            "END_ORGANIZATION_BLOCK",
            "",
        ]
    )


def _render_starter_yaml(
    blocks: list[SclBlockInterface],
    control_db: str,
    opts: HarnessOptions,
) -> str:
    lines: list[str] = [
        "schema_version: 1",
        f"suite: {opts.prefix}Suite",
        "",
        "target:",
        "  vsmc: ./artifacts/test_harness.vsmc.zip",
        f"  cpu_type: {opts.cpu_type}",
        f'  dbs: ["{control_db}"]',
        "  include_non_hmi_tags: true",
        "  reset_between_tests: snapshot_restore",
        "",
        "vars:",
        f'  active_block_id: \'"{control_db}".activeBlockId\'',
    ]

    for blk in blocks:
        field_name = _to_lower_camel(blk.name)
        prefix = _to_lower_snake(blk.name)
        lines.append(f'  {prefix}_call_count: \'"{control_db}".{field_name}.callCount\'')
        for p in blk.inputs:
            lines.append(f'  {prefix}_{_to_lower_snake(p.name)}: \'"{control_db}".{field_name}.in.{p.name}\'')
        for p in blk.outputs:
            lines.append(f'  {prefix}_{_to_lower_snake(p.name)}: \'"{control_db}".{field_name}.out.{p.name}\'')
        if blk.kind == "FC" and blk.return_type and blk.return_type.upper() != "VOID":
            lines.append(f'  {prefix}_ret_val: \'"{control_db}".{field_name}.retVal\'')

    lines.extend(["", "tests:"])
    for idx, blk in enumerate(blocks, start=1):
        prefix = _to_lower_snake(blk.name)
        lines.extend(
            [
                f'  - name: "Smoke test {blk.name} executes one scan"',
                "    steps:",
                "      - write:",
                f"          $active_block_id: {idx}",
                "        run_cycles: 1",
                "        assert:",
                f"          ${prefix}_call_count: 1",
            ]
        )

    lines.append("")
    return "\n".join(lines)


def _format_db_member(
    param: SclParameter,
    block_name: str,
    opts: HarnessOptions,
    warnings: list[str],
    *,
    indent: str,
) -> str:
    db_type = _normalize_db_type(param.data_type, f"{block_name}.{param.name}", opts, warnings)
    if param.default_value is not None:
        return f"{indent}{param.name} : {db_type} := {param.default_value};"
    return f"{indent}{param.name} : {db_type};"


def _normalize_db_type(
    raw_type: str,
    qualified_name: str,
    opts: HarnessOptions,
    warnings: list[str],
) -> str:
    stripped = raw_type.strip()

    # Unsized String / WString on FC formal params must be bounded in DBs (PLC-AL004 / TIA-FC-STR)
    m_str = _UNBOUNDED_STRING_RE.match(stripped)
    if m_str:
        canonical = "WString" if m_str.group(1).upper() == "WSTRING" else "String"
        return f"{canonical}[{opts.string_default_length}]"

    # ARRAY[*] OF T cannot be allocated in a Global DB; materialize fixed test buffer
    m_arr = _ARRAY_STAR_RE.match(stripped)
    if m_arr:
        elem = m_arr.group(1).strip()
        upper = max(0, opts.array_star_length - 1)
        warnings.append(
            f"{qualified_name}: converted variable-length 'ARRAY[*] OF {elem}' to 'ARRAY[0..{upper}] OF {elem}' in Control DB."
        )
        return f"ARRAY[0..{upper}] OF {elem}"

    return stripped


def _to_upper_camel(name: str) -> str:
    parts = [p for p in re.split(r"[^A-Za-z0-9]+", name) if p]
    if not parts:
        return "Block"
    return "".join(p[0].upper() + p[1:] for p in parts)


def _to_lower_camel(name: str) -> str:
    uc = _to_upper_camel(name)
    return uc[0].lower() + uc[1:]


def _to_upper_snake(name: str) -> str:
    s1 = re.sub(r"([A-Z]+)([A-Z][a-z])", r"\1_\2", name)
    s2 = re.sub(r"([a-z0-9])([A-Z])", r"\1_\2", s1)
    s3 = re.sub(r"[^A-Za-z0-9]+", "_", s2).strip("_")
    return s3.upper()


def _to_lower_snake(name: str) -> str:
    return _to_upper_snake(name).lower()
