"""Console (Rich), JUnit XML, and JSON test reporters."""

from __future__ import annotations

import json
import xml.etree.ElementTree as ET
from pathlib import Path

from rich.console import Console
from rich.table import Table

from tiaut.dsl.runner import SuiteResult


def render_console_report(results: list[SuiteResult], console: Console | None = None) -> None:
    con = console or Console()
    for suite in results:
        table = Table(title=f"Suite: {suite.suite_name} ({suite.duration_s:.2f}s)")
        table.add_column("Test Case", style="bold")
        table.add_column("Status", justify="center")
        table.add_column("Cycles", justify="right")
        table.add_column("PLC Time", justify="right")
        table.add_column("Wall Time", justify="right")

        for case in suite.cases:
            badge = {
                "passed": "[green]PASS[/green]",
                "failed": "[red]FAIL[/red]",
                "error": "[bold red]ERROR[/bold red]",
                "skipped": "[yellow]SKIP[/yellow]",
            }.get(case.status, case.status)
            table.add_row(
                case.name,
                badge,
                str(case.cycle_count),
                f"{case.plc_time_ms:.1f} ms",
                f"{case.duration_s * 1000:.1f} ms",
            )

        con.print(table)
        for case in suite.cases:
            if case.failures:
                con.print(f"[red]Failures in '{case.name}':[/red]")
                for msg in case.failures:
                    con.print(f"  [red]•[/red] {msg}")


def write_junit_xml(results: list[SuiteResult], output_path: Path) -> None:
    """Write CI-compatible JUnit XML report."""
    root = ET.Element(
        "testsuites",
        attrib={
            "tests": str(sum(len(s.cases) for s in results)),
            "failures": str(sum(s.failed for s in results)),
            "skipped": str(sum(s.skipped for s in results)),
            "time": f"{sum(s.duration_s for s in results):.4f}",
        },
    )

    for suite in results:
        ts = ET.SubElement(
            root,
            "testsuite",
            attrib={
                "name": suite.suite_name,
                "tests": str(len(suite.cases)),
                "failures": str(sum(1 for c in suite.cases if c.status == "failed")),
                "errors": str(sum(1 for c in suite.cases if c.status == "error")),
                "skipped": str(suite.skipped),
                "time": f"{suite.duration_s:.4f}",
            },
        )
        for case in suite.cases:
            tc = ET.SubElement(
                ts,
                "testcase",
                attrib={
                    "classname": suite.suite_name,
                    "name": case.name,
                    "time": f"{case.duration_s:.4f}",
                },
            )
            if case.status == "skipped":
                ET.SubElement(tc, "skipped", attrib={"message": case.skip_reason or "skipped"})
            elif case.status == "failed":
                fail_el = ET.SubElement(tc, "failure", attrib={"message": case.failures[0] if case.failures else "Assertion failed"})
                fail_el.text = "\n".join(case.failures)
            elif case.status == "error":
                err_el = ET.SubElement(tc, "error", attrib={"message": case.failures[0] if case.failures else "Runtime error"})
                err_el.text = "\n".join(case.failures)

    output_path.parent.mkdir(parents=True, exist_ok=True)
    tree = ET.ElementTree(root)
    ET.indent(tree, space="  ")
    tree.write(output_path, encoding="utf-8", xml_declaration=True)


def write_json_report(results: list[SuiteResult], output_path: Path) -> None:
    payload = {
        "suites": [
            {
                "suite": s.suite_name,
                "source": str(s.source_path),
                "duration_s": round(s.duration_s, 4),
                "passed": s.passed,
                "failed": s.failed,
                "skipped": s.skipped,
                "cases": [
                    {
                        "name": c.name,
                        "status": c.status,
                        "duration_s": round(c.duration_s, 4),
                        "plc_time_ms": round(c.plc_time_ms, 3),
                        "cycle_count": c.cycle_count,
                        "failures": c.failures,
                        "skip_reason": c.skip_reason,
                    }
                    for c in s.cases
                ],
            }
            for s in results
        ]
    }
    output_path.parent.mkdir(parents=True, exist_ok=True)
    output_path.write_text(json.dumps(payload, indent=2), encoding="utf-8")
