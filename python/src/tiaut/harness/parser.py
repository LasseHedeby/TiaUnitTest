"""Pure-Python parser for Siemens SIMATIC TIA Portal SCL block interfaces (FB & FC)."""

from __future__ import annotations

import re
from dataclasses import dataclass, field
from pathlib import Path
from typing import Literal

BlockKind = Literal["FB", "FC"]


@dataclass(frozen=True)
class SclParameter:
    name: str
    data_type: str
    default_value: str | None = None
    is_array_star: bool = False


@dataclass(frozen=True)
class SclBlockInterface:
    kind: BlockKind
    name: str
    return_type: str | None = None
    inputs: tuple[SclParameter, ...] = field(default_factory=tuple)
    outputs: tuple[SclParameter, ...] = field(default_factory=tuple)
    in_outs: tuple[SclParameter, ...] = field(default_factory=tuple)
    source_path: Path | None = None


_BLOCK_HEADER_RE = re.compile(
    r'\b(?P<kind>FUNCTION_BLOCK|FUNCTION)\s+(?:"(?P<qname>[^"]+)"|(?P<uname>[A-Za-z_][A-Za-z0-9_]*))'
    r'(?:\s*:\s*(?P<ret>"[^"]+"|[A-Za-z_][A-Za-z0-9_\[\]]*))?',
    re.IGNORECASE,
)

_VAR_SECTION_RE = re.compile(
    r"\b(?P<sec>VAR_INPUT|VAR_OUTPUT|VAR_IN_OUT)\b(?P<body>.*?)\bEND_VAR\b",
    re.IGNORECASE | re.DOTALL,
)

_ARRAY_STAR_RE = re.compile(r"\bARRAY\s*\[\s*\*\s*\]\s*OF\s+(.+)", re.IGNORECASE)


def parse_scl_file(path: Path) -> list[SclBlockInterface]:
    """Parse all FUNCTION_BLOCK and FUNCTION interfaces from a .scl file."""
    text = path.read_text(encoding="utf-8-sig")
    blocks = parse_scl_source(text)
    return [
        SclBlockInterface(
            kind=b.kind,
            name=b.name,
            return_type=b.return_type,
            inputs=b.inputs,
            outputs=b.outputs,
            in_outs=b.in_outs,
            source_path=path,
        )
        for b in blocks
    ]


def parse_scl_source(source: str) -> list[SclBlockInterface]:
    """Parse all FUNCTION_BLOCK and FUNCTION interfaces from raw SCL source text."""
    cleaned = _strip_comments(source)
    blocks: list[SclBlockInterface] = []

    matches = list(_BLOCK_HEADER_RE.finditer(cleaned))
    for idx, m in enumerate(matches):
        raw_kind = m.group("kind").upper()
        kind: BlockKind = "FB" if raw_kind == "FUNCTION_BLOCK" else "FC"
        name = m.group("qname") or m.group("uname")
        ret_raw = m.group("ret")
        ret_type = ret_raw.strip() if ret_raw else ("Void" if kind == "FC" else None)

        end_marker = "END_FUNCTION_BLOCK" if kind == "FB" else "END_FUNCTION"
        next_start = matches[idx + 1].start() if idx + 1 < len(matches) else len(cleaned)
        chunk = cleaned[m.end() : next_start]

        # Extract declaration section (everything before BEGIN or END_FUNCTION[_BLOCK])
        begin_match = re.search(r"\bBEGIN\b", chunk, re.IGNORECASE)
        end_match = re.search(rf"\b{end_marker}\b", chunk, re.IGNORECASE)
        decl_end = begin_match.start() if begin_match else (end_match.start() if end_match else len(chunk))
        decl_region = chunk[:decl_end]

        inputs: list[SclParameter] = []
        outputs: list[SclParameter] = []
        in_outs: list[SclParameter] = []

        for sec_match in _VAR_SECTION_RE.finditer(decl_region):
            sec_name = sec_match.group("sec").upper()
            params = _parse_var_section_body(sec_match.group("body"))
            if sec_name == "VAR_INPUT":
                inputs.extend(params)
            elif sec_name == "VAR_OUTPUT":
                outputs.extend(params)
            elif sec_name == "VAR_IN_OUT":
                in_outs.extend(params)

        blocks.append(
            SclBlockInterface(
                kind=kind,
                name=name,
                return_type=ret_type,
                inputs=tuple(inputs),
                outputs=tuple(outputs),
                in_outs=tuple(in_outs),
            )
        )

    return blocks


def _strip_comments(text: str) -> str:
    """Remove // line comments and (* ... *) block comments while preserving '...' strings."""
    out: list[str] = []
    i = 0
    n = len(text)
    in_single = False
    in_double = False

    while i < n:
        ch = text[i]
        if in_single:
            out.append(ch)
            if ch == "'" and (i == 0 or text[i - 1] != "$"):
                in_single = False
            i += 1
            continue
        if in_double:
            out.append(ch)
            if ch == '"':
                in_double = False
            i += 1
            continue

        if ch == "'":
            in_single = True
            out.append(ch)
            i += 1
            continue
        if ch == '"':
            in_double = True
            out.append(ch)
            i += 1
            continue
        if ch == "/" and i + 1 < n and text[i + 1] == "/":
            while i < n and text[i] != "\n":
                i += 1
            continue
        if ch == "(" and i + 1 < n and text[i + 1] == "*":
            i += 2
            while i + 1 < n and not (text[i] == "*" and text[i + 1] == ")"):
                if text[i] == "\n":
                    out.append("\n")
                i += 1
            i += 2
            continue

        out.append(ch)
        i += 1

    return "".join(out)


def _strip_pragmas(text: str) -> str:
    """Remove TIA Portal attribute pragmas `{ ... }` outside string literals."""
    out: list[str] = []
    depth = 0
    in_single = False
    for i, ch in enumerate(text):
        if ch == "'" and (i == 0 or text[i - 1] != "$"):
            in_single = not in_single
            if depth == 0:
                out.append(ch)
            continue
        if not in_single:
            if ch == "{":
                depth += 1
                continue
            if ch == "}" and depth > 0:
                depth -= 1
                continue
        if depth == 0:
            out.append(ch)
    return "".join(out)


def _parse_var_section_body(body: str) -> list[SclParameter]:
    """Parse declarations inside a VAR_INPUT / VAR_OUTPUT / VAR_IN_OUT block."""
    no_pragmas = _strip_pragmas(body)
    # Strip leading section qualifiers like RETAIN / NON_RETAIN
    no_pragmas = re.sub(r"^\s*(?:NON_RETAIN|RETAIN)\b", "", no_pragmas, flags=re.IGNORECASE)

    params: list[SclParameter] = []
    for stmt in _split_top_level_statements(no_pragmas):
        cleaned = stmt.strip()
        if not cleaned or ":" not in cleaned:
            continue

        lhs, rhs = cleaned.split(":", 1)
        names = [n.strip().strip('"') for n in lhs.split(",") if n.strip()]
        if not names:
            continue

        rhs_stripped = rhs.strip()
        # Separate optional `:= default` (only when not inside a STRUCT ... END_STRUCT)
        if re.match(r"^STRUCT\b", rhs_stripped, re.IGNORECASE):
            data_type = rhs_stripped
            default_val = None
        else:
            default_val = None
            assign_idx = rhs_stripped.find(":=")
            if assign_idx != -1:
                data_type = rhs_stripped[:assign_idx].strip()
                default_val = rhs_stripped[assign_idx + 2 :].strip()
            else:
                data_type = rhs_stripped

        is_star = bool(_ARRAY_STAR_RE.match(data_type))
        for param_name in names:
            params.append(
                SclParameter(
                    name=param_name,
                    data_type=data_type,
                    default_value=default_val,
                    is_array_star=is_star,
                )
            )

    return params


def _split_top_level_statements(text: str) -> list[str]:
    """Split semicolon-delimited declarations while keeping STRUCT ... END_STRUCT intact."""
    statements: list[str] = []
    buf: list[str] = []
    struct_depth = 0
    in_single = False
    i = 0
    n = len(text)

    while i < n:
        ch = text[i]
        if ch == "'" and (i == 0 or text[i - 1] != "$"):
            in_single = not in_single
            buf.append(ch)
            i += 1
            continue

        if not in_single:
            # Track STRUCT / END_STRUCT boundaries
            rest = text[i:]
            if re.match(r"\bEND_STRUCT\b", rest, re.IGNORECASE) and (i == 0 or not text[i - 1].isalnum()):
                struct_depth = max(0, struct_depth - 1)
                buf.append(rest[:10])
                i += 10
                continue
            if re.match(r"\bSTRUCT\b", rest, re.IGNORECASE) and (i == 0 or not text[i - 1].isalnum()):
                struct_depth += 1
                buf.append(rest[:6])
                i += 6
                continue
            if ch == ";" and struct_depth == 0:
                statements.append("".join(buf))
                buf = []
                i += 1
                continue

        buf.append(ch)
        i += 1

    if buf:
        trailing = "".join(buf).strip()
        if trailing:
            statements.append(trailing)

    return statements
