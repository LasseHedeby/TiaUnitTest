"""Cross-platform Typer CLI (`tiaut`) for TiaUnitTest."""

from __future__ import annotations

import os
import sys
import threading
import time
from pathlib import Path
from typing import Annotated

import typer
from rich.console import Console
from rich.table import Table

from tiaut import __version__
from tiaut.client.session import AgentClient, LocalAgentProcess, find_local_agent_executable
from tiaut.client.types import CpuType
from tiaut.dsl.runner import CaseResult, SuiteResult, run_yaml_suite
from tiaut.harness import HarnessOptions, generate_harness, parse_scl_file
from tiaut.mock_agent.server import InProcessMockAgent
from tiaut.proto.tiaut.v1 import sim_agent_pb2 as pb
from tiaut.reporting.reporters import render_console_report, write_json_report, write_junit_xml
from tiaut.vsmc.packer import pack_vsmc_directory

app = typer.Typer(
    name="tiaut",
    help="Cross-platform unit testing CLI for Siemens SIMATIC S7-1500 & S7-1200 G2 PLCs.",
    no_args_is_help=True,
)
sessions_app = typer.Typer(help="Inspect and manage leased PLC sessions on the Agent.")
app.add_typer(sessions_app, name="sessions")

console = Console()


def _resolve_agent(
    agent: str | None,
    *,
    use_mock: bool,
    token: str | None,
) -> tuple[str, InProcessMockAgent | LocalAgentProcess | None]:
    if use_mock:
        mock = InProcessMockAgent(auth_token=token)
        return mock.start(), mock

    addr = agent or os.environ.get("TIAUT_AGENT")
    if addr:
        return addr, None

    # Zero-config local Windows UX: auto-spawn local C# Agent if available
    if sys.platform == "win32":
        exe = find_local_agent_executable()
        if exe is not None:
            proc = LocalAgentProcess(exe, driver="plcsim")
            return proc.start(), proc

    console.print(
        "[red]No agent specified.[/red] Pass [bold]--agent <host:port>[/bold] "
        "(or set TIAUT_AGENT), or pass [bold]--mock[/bold] for offline mock testing."
    )
    raise typer.Exit(code=2)


def _discover_yaml_suites(paths: list[Path]) -> list[Path]:
    found: list[Path] = []
    for p in paths:
        if p.is_file():
            found.append(p)
        elif p.is_dir():
            found.extend(sorted(p.rglob("*.tiaut.yaml")))
            found.extend(sorted(p.rglob("*.tiaut.yml")))
        else:
            console.print(f"[red]Path not found:[/red] {p}")
            raise typer.Exit(code=2)
    return found


@app.command()
def version() -> None:
    """Print TiaUnitTest CLI version."""
    console.print(f"tiaut {__version__}")


@app.command()
def run(
    paths: Annotated[list[Path], typer.Argument(help="YAML test files or directories to run.")],
    agent: Annotated[str | None, typer.Option("--agent", "-a", help="Agent gRPC address (host:port).")] = None,
    token: Annotated[str | None, typer.Option("--token", envvar="TIAUT_AUTH_TOKEN", help="Bearer token.")] = None,
    tls_ca: Annotated[Path | None, typer.Option("--tls-ca", envvar="TIAUT_TLS_CA", help="PEM CA/server cert for TLS.")] = None,
    mock: Annotated[bool, typer.Option("--mock", help="Run against an in-process mock gRPC Agent.")] = False,
    vsmc: Annotated[Path | None, typer.Option("--vsmc", help="Override .vsmc.zip path from YAML.")] = None,
    filter_name: Annotated[str | None, typer.Option("-k", "--filter", help="Substring filter on test case name.")] = None,
    tag: Annotated[str | None, typer.Option("--tag", help="Only run test cases carrying this tag.")] = None,
    junit: Annotated[Path | None, typer.Option("--junit", help="Write JUnit XML report to path.")] = None,
    json_out: Annotated[Path | None, typer.Option("--json", help="Write JSON report to path.")] = None,
    jobs: Annotated[int, typer.Option("-j", "--jobs", min=1, max=16, help="Parallel virtual PLC instances (1-16).")] = 1,
    quiet: Annotated[bool, typer.Option("-q", "--quiet", help="Suppress live progress spinner.")] = False,
) -> None:
    """Execute declarative *.tiaut.yaml PLC unit test suites."""
    suites = _discover_yaml_suites(paths)
    if not suites:
        console.print("[yellow]No *.tiaut.yaml test suites found.[/yellow]")
        raise typer.Exit(code=1)

    address, managed = _resolve_agent(agent, use_mock=mock, token=token)
    results: list[SuiteResult] = []
    ui_lock = threading.Lock()
    try:
        with AgentClient(address, auth_token=token, tls_ca_cert=None if mock else tls_ca) as client:
            if quiet:
                for suite_path in suites:
                    results.append(
                        run_yaml_suite(
                            suite_path,
                            client,
                            name_filter=filter_name,
                            tag_filter=tag,
                            vsmc_override=vsmc,
                            jobs=jobs,
                        )
                    )
            else:
                jobs_note = f" (jobs={jobs})" if jobs > 1 else ""
                console.print(f"[bold cyan]Agent:[/bold cyan] {address}{jobs_note}")
                with console.status("[cyan]Connecting to agent...[/cyan]", spinner="dots") as spinner:
                    def _on_status(msg: str) -> None:
                        with ui_lock:
                            spinner.update(f"[cyan]{msg}[/cyan]")

                    def _on_session_ready(suite_name: str, inst_name: str, tag_count: int) -> None:
                        with ui_lock:
                            console.print(
                                f"  [dim]Session ready for [bold]{suite_name}[/bold]: "
                                f"{inst_name} ({tag_count} tags synced)[/dim]"
                            )

                    def _on_case_done(idx: int, total: int, case: CaseResult) -> None:
                        icon = {
                            "passed": "[green]PASS[/green]",
                            "failed": "[red]FAIL[/red]",
                            "error": "[bold red]ERR [/bold red]",
                            "skipped": "[yellow]SKIP[/yellow]",
                        }.get(case.status, case.status)
                        with ui_lock:
                            console.print(
                                f"  [{idx}/{total}] {icon} {case.name} "
                                f"[dim]({case.cycle_count} cycles, {case.plc_time_ms:.0f} ms PLC, "
                                f"{case.duration_s * 1000:.0f} ms wall)[/dim]"
                            )

                    for suite_path in suites:
                        results.append(
                            run_yaml_suite(
                                suite_path,
                                client,
                                name_filter=filter_name,
                                tag_filter=tag,
                                vsmc_override=vsmc,
                                jobs=jobs,
                                on_status=_on_status,
                                on_session_ready=_on_session_ready,
                                on_case_done=_on_case_done,
                            )
                        )
    finally:
        if managed is not None:
            managed.stop()

    render_console_report(results, console)
    if junit is not None:
        write_junit_xml(results, junit)
        console.print(f"[dim]JUnit XML report written to {junit}[/dim]")
    if json_out is not None:
        write_json_report(results, json_out)
        console.print(f"[dim]JSON report written to {json_out}[/dim]")

    all_ok = all(r.ok for r in results)
    raise typer.Exit(code=0 if all_ok else 1)


@app.command()
def doctor(
    agent: Annotated[str | None, typer.Option("--agent", "-a", help="Agent gRPC address (host:port).")] = None,
    token: Annotated[str | None, typer.Option("--token", envvar="TIAUT_AUTH_TOKEN", help="Bearer token.")] = None,
    tls_ca: Annotated[Path | None, typer.Option("--tls-ca", envvar="TIAUT_TLS_CA", help="PEM CA/server cert for TLS.")] = None,
    mock: Annotated[bool, typer.Option("--mock", help="Check an in-process mock gRPC Agent.")] = False,
) -> None:
    """Verify connectivity, latency, PLCSIM Advanced version, and permissions on the Agent."""
    address, managed = _resolve_agent(agent, use_mock=mock, token=token)
    try:
        t0 = time.perf_counter()
        with AgentClient(address, auth_token=token, tls_ca_cert=None if mock else tls_ca) as client:
            info = client.get_info()
            try:
                tpl_info = client.list_templates()
            except Exception:
                tpl_info = None
        rtt_ms = (time.perf_counter() - t0) * 1000.0

        table = Table(title=f"TiaUnitTest Agent Diagnostics ({address})")
        table.add_column("Property", style="bold")
        table.add_column("Value")
        table.add_row("Status", "[green]ONLINE[/green]")
        table.add_row("Round-trip Latency", f"{rtt_ms:.1f} ms")
        table.add_row("Agent Version", info.agent_version)
        table.add_row("Driver", info.driver_name)
        table.add_row("PLCSIM API Version", info.plcsim_api_version)
        table.add_row("Host OS", info.os_description)
        table.add_row("Sessions (Active / Max)", f"{info.active_sessions} / {info.max_instances}")
        table.add_row("Elevated (Admin)", str(info.is_elevated))
        if tpl_info is not None:
            openness_val = (
                f"[green]ENABLED[/green] ({len(tpl_info.templates)} template(s))"
                if tpl_info.openness_enabled
                else "[dim]disabled[/dim]"
            )
            table.add_row("TIA Openness Build", openness_val)
        console.print(table)

        for warn in info.warnings:
            console.print(f"[yellow]Warning:[/yellow] {warn}")
    finally:
        if managed is not None:
            managed.stop()


@app.command("pack-vsmc")
def pack_vsmc(
    source_dir: Annotated[Path, typer.Argument(help="PLCSIM Advanced Virtual SIMATIC Memory Card directory.")],
    output: Annotated[Path, typer.Option("-o", "--output", help="Destination .vsmc.zip file path.")],
    allow_mock: Annotated[bool, typer.Option("--allow-mock", help="Allow packing folders without SIMATIC.S7S.")] = False,
) -> None:
    """Package a Virtual SIMATIC Memory Card folder into a deterministic .vsmc.zip archive."""
    out, digest, count = pack_vsmc_directory(
        source_dir,
        output,
        require_simatic_s7s=not allow_mock,
    )
    console.print(f"[green]Packed {count} files[/green] -> {out}")
    console.print(f"SHA-256: [bold]{digest}[/bold]")


@app.command("gen-harness")
def gen_harness(
    scl_paths: Annotated[list[Path], typer.Argument(help="SIMATIC .scl files or directories to inspect.")],
    output: Annotated[Path, typer.Option("-o", "--output", help="Output directory for generated harness files.")],
    prefix: Annotated[str, typer.Option("--prefix", help="UpperCamelCase prefix (e.g. Test -> TestHarness, TestControl).")] = "Test",
    with_ob1: Annotated[bool, typer.Option("--with-ob1", help="Also generate disposable Main [OB1] calling Inst<Prefix>Harness.")] = False,
    with_yaml: Annotated[bool, typer.Option("--with-yaml", help="Also generate a starter *.tiaut.yaml test suite.")] = False,
    cpu: Annotated[CpuType, typer.Option("--cpu", help="Target CPU family for generated headers/YAML.")] = CpuType.S7_1500,
    array_length: Annotated[int, typer.Option("--array-length", min=1, help="Fixed DB buffer length for ARRAY[*] params.")] = 16,
) -> None:
    """Generate TIA Portal TestHarness FB & TestControl DB from standalone .scl FB/FC files."""
    files_to_parse: list[Path] = []
    for p in scl_paths:
        if p.is_file():
            files_to_parse.append(p)
        elif p.is_dir():
            files_to_parse.extend(sorted(p.rglob("*.scl")))
        else:
            console.print(f"[red]Path not found:[/red] {p}")
            raise typer.Exit(code=2)

    blocks = []
    for f in files_to_parse:
        blocks.extend(parse_scl_file(f))

    if not blocks:
        console.print("[yellow]No FUNCTION_BLOCK or FUNCTION declarations found in provided .scl paths.[/yellow]")
        raise typer.Exit(code=1)

    opts = HarnessOptions(
        prefix=prefix,
        with_ob1=with_ob1,
        with_yaml=with_yaml,
        cpu_type=cpu.value,
        array_star_length=array_length,
    )
    generated = generate_harness(blocks, opts)
    written = generated.write_to(output)

    console.print(f"[green]Generated test harness for {len(blocks)} block(s):[/green] {', '.join(b.name for b in blocks)}")
    for path in written:
        console.print(f"  [bold]•[/bold] {path}")
    for warn in generated.warnings:
        console.print(f"[yellow]Warning:[/yellow] {warn}")


@app.command("build")
def build_vsmc_cmd(
    sources: Annotated[list[Path] | None, typer.Argument(help="Optional .udt/.db/.scl files or folders to import.")] = None,
    template: Annotated[str | None, typer.Option("--template", "-t", help="Whitelisted TIA template ID on the Windows Agent.")] = None,
    list_templates: Annotated[bool, typer.Option("--list-templates", help="List available TIA templates on the Agent and exit.")] = False,
    auto_harness: Annotated[bool, typer.Option("--auto-harness", help="Auto-generate TestControl/TestHarness/InstHarness/Main OB1 for provided .scl blocks.")] = False,
    prefix: Annotated[str, typer.Option("--prefix", help="Harness UpperCamelCase prefix when --auto-harness is set.")] = "Test",
    cpu: Annotated[CpuType, typer.Option("--cpu", help="Target CPU family (S7_1500 or S7_1200_G2).")] = CpuType.S7_1500,
    plc_name: Annotated[str, typer.Option("--plc-name", help="Optional PLC name inside the template project.")] = "",
    output: Annotated[Path | None, typer.Option("-o", "--output", help="Optional local path to save the built .vsmc.zip.")] = None,
    force: Annotated[bool, typer.Option("--force", help="Ignore build cache and force a fresh TIA Portal build.")] = False,
    agent: Annotated[str | None, typer.Option("--agent", "-a", help="Agent gRPC address (host:port).")] = None,
    token: Annotated[str | None, typer.Option("--token", envvar="TIAUT_AUTH_TOKEN", help="Bearer token.")] = None,
    tls_ca: Annotated[Path | None, typer.Option("--tls-ca", envvar="TIAUT_TLS_CA", help="PEM CA/server cert for TLS.")] = None,
    mock: Annotated[bool, typer.Option("--mock", help="Run against an in-process mock gRPC Agent.")] = False,
) -> None:
    """Compile SCL/DB/UDT sources via TIA Portal Openness on the Windows Agent and snapshot a .vsmc.zip."""
    address, managed = _resolve_agent(agent, use_mock=mock, token=token)
    try:
        with AgentClient(address, auth_token=token, tls_ca_cert=None if mock else tls_ca) as client:
            if list_templates:
                resp = client.list_templates()
                if not resp.openness_enabled:
                    console.print("[yellow]TIA Portal Openness build service is disabled on this agent.[/yellow]")
                    raise typer.Exit(code=1)
                table = Table(title=f"Registered TIA Portal Templates ({address})")
                table.add_column("Template ID", style="bold")
                table.add_column("Project File")
                table.add_column("TIA Version")
                for t in resp.templates:
                    table.add_row(t.template_id, t.filename, t.tia_version)
                console.print(table)
                return

            if not template:
                console.print("[red]Missing --template <id>.[/red] Run [bold]tiaut build --list-templates[/bold] to see available templates.")
                raise typer.Exit(code=2)

            bundled_sources: list[tuple[str, bytes, int]] = []
            scl_blocks = []
            for p in sources or []:
                files = [p] if p.is_file() else (sorted(p.rglob("*")) if p.is_dir() else [])
                if not files:
                    console.print(f"[red]Source path not found:[/red] {p}")
                    raise typer.Exit(code=2)
                for f in files:
                    if not f.is_file():
                        continue
                    ext = f.suffix.lower()
                    if ext not in {".udt", ".db", ".scl"}:
                        continue
                    order = 0 if ext == ".udt" else (5 if ext == ".db" else 10)
                    bundled_sources.append((f.name, f.read_bytes(), order))
                    if auto_harness and ext == ".scl":
                        scl_blocks.extend(parse_scl_file(f))

            if auto_harness:
                if not scl_blocks:
                    console.print("[red]--auto-harness requested, but no FUNCTION_BLOCK / FUNCTION found in provided .scl files.[/red]")
                    raise typer.Exit(code=2)
                harness = generate_harness(
                    scl_blocks,
                    HarnessOptions(prefix=prefix, with_ob1=True, with_yaml=False, cpu_type=cpu.value),
                )
                harness_order = {
                    f"{prefix}Control.db": 20,
                    f"{prefix}Harness.scl": 30,
                    f"Inst{prefix}Harness.db": 40,
                    f"{prefix}Main.scl": 50,
                }
                for fname, content in harness.files.items():
                    bundled_sources.append((fname, content.encode("ascii"), harness_order.get(fname, 60)))
                console.print(
                    f"[dim]Auto-generated harness ({prefix}Control/{prefix}Harness/OB1) for "
                    f"{', '.join(b.name for b in scl_blocks)}[/dim]"
                )

            console.print(f"[bold cyan]Building VSMC on {address}[/bold cyan] (template={template}, cpu={cpu.value}, files={len(bundled_sources)})")
            with console.status("[cyan]Starting remote TIA Openness build...[/cyan]", spinner="dots") as spinner:
                def _on_event(ev: pb.BuildEvent) -> None:
                    phase_name = pb.BuildPhase.Name(ev.phase).replace("BUILD_PHASE_", "")
                    spinner.update(f"[cyan][{phase_name}] {ev.message}[/cyan]")
                    if ev.message:
                        console.print(f"  [dim][{phase_name}][/dim] {ev.message}")
                    for d in ev.diagnostics:
                        sev = pb.DiagnosticSeverity.Name(d.severity).replace("DIAGNOSTIC_SEVERITY_", "")
                        color = {"ERROR": "red", "WARNING": "yellow", "INFO": "dim"}.get(sev, "white")
                        blk = f"{d.block_name}: " if d.block_name else ""
                        console.print(f"    [{color}][{sev}] {blk}{d.message}[/{color}]")

                final = client.build_vsmc(
                    template_id=template,
                    sources=bundled_sources,
                    cpu_type=cpu,
                    plc_name=plc_name,
                    force_rebuild=force,
                    on_event=_on_event,
                )

            if not final.success:
                console.print(f"[bold red]Build failed:[/bold red] {final.message}")
                raise typer.Exit(code=1)

            cache_note = " [cyan](cache hit)[/cyan]" if final.cache_hit else ""
            console.print(
                f"[bold green]VSMC ready[/bold green]{cache_note}: "
                f"SHA-256=[bold]{final.vsmc_sha256}[/bold] ({final.vsmc_size_bytes / 1024.0:.1f} KB)"
            )

            if output is not None:
                saved = client.download_artifact(final.vsmc_sha256, output)
                console.print(f"[green]Downloaded VSMC archive -> {saved}[/green]")
    finally:
        if managed is not None:
            managed.stop()


@sessions_app.command("list")
def list_sessions(
    agent: Annotated[str, typer.Option("--agent", "-a", envvar="TIAUT_AGENT", help="Agent gRPC address.")],
    token: Annotated[str | None, typer.Option("--token", envvar="TIAUT_AUTH_TOKEN", help="Bearer token.")] = None,
    tls_ca: Annotated[Path | None, typer.Option("--tls-ca", envvar="TIAUT_TLS_CA", help="PEM CA/server cert for TLS.")] = None,
) -> None:
    """List active leased virtual PLC sessions on the Agent."""
    with AgentClient(agent, auth_token=token, tls_ca_cert=tls_ca) as client:
        sessions = client.list_sessions()

    if not sessions:
        console.print("[dim]No active sessions.[/dim]")
        return

    table = Table(title=f"Active Sessions ({agent})")
    table.add_column("Session ID")
    table.add_column("Instance Name")
    table.add_column("CPU")
    table.add_column("State")
    for s in sessions:
        table.add_row(s.session_id, s.instance_name, str(s.cpu_type), str(s.state))
    console.print(table)


@sessions_app.command("kill")
def kill_session(
    session_id: Annotated[str, typer.Argument(help="Session ID to destroy.")],
    agent: Annotated[str, typer.Option("--agent", "-a", envvar="TIAUT_AGENT", help="Agent gRPC address.")],
    token: Annotated[str | None, typer.Option("--token", envvar="TIAUT_AUTH_TOKEN", help="Bearer token.")] = None,
    tls_ca: Annotated[Path | None, typer.Option("--tls-ca", envvar="TIAUT_TLS_CA", help="PEM CA/server cert for TLS.")] = None,
) -> None:
    """Forcefully terminate and clean up a leased virtual PLC session."""
    with AgentClient(agent, auth_token=token, tls_ca_cert=tls_ca) as client:
        client.destroy_session(session_id)
    console.print(f"[green]Destroyed session {session_id}[/green]")
