"""Build & test orchestration for Multiplayer 1.6/1.7 and QaBridgeTools."""

from __future__ import annotations

import subprocess
from pathlib import Path
from typing import Any

from .preflight import (
    _running_qa_processes,
    collect_mod_dll_manifest,
    default_dotnet_exe,
    is_rimworld_process,
)


def _run(cmd: list[str], cwd: Path, timeout: int = 300) -> tuple[int, str]:
    proc = subprocess.run(
        cmd,
        cwd=str(cwd),
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        timeout=timeout,
    )
    return proc.returncode, proc.stdout


def _tail_errors(output: str, limit: int = 25) -> list[str]:
    lines = [ln.strip() for ln in output.splitlines() if "error " in ln.lower() or "failed" in ln.lower()]
    return lines[-limit:]


def build_multiplayer(
    repo_dir: Path,
    version: str = "1.7",
    configuration: str = "Release",
    include_qa_bridge: bool = True,
    run_tests: bool = True,
    allow_running_game: bool = False,
) -> dict[str, Any]:
    if not allow_running_game:
        procs = _running_qa_processes()
        if any(is_rimworld_process(p) for p in procs):
            return {
                "ok": False,
                "code": "game_running",
                "data": {"processes": procs},
                "next": "Close RimWorld before building to avoid locked DLLs.",
            }

    dotnet = default_dotnet_exe()
    steps: list[dict[str, Any]] = []

    client_csproj = repo_dir / "Source" / "Client" / "Multiplayer.csproj"
    rc, out = _run(
        [dotnet, "build", str(client_csproj), "-c", configuration, f"-p:RimWorldVersion={version}", "--nologo"],
        cwd=repo_dir,
    )
    steps.append({"step": f"build_client_{version}", "exitCode": rc, "errors": _tail_errors(out) if rc != 0 else []})
    if rc != 0:
        return {
            "ok": False,
            "code": "build_failed",
            "data": {"steps": steps},
            "next": "Fix C# compilation errors in Client/Common and retry mp_qa_build.",
        }

    qa_bridge = repo_dir / "Source" / "QaBridgeTools" / "Multiplayer.QaBridgeTools.csproj"
    if include_qa_bridge and version == "1.7" and qa_bridge.is_file():
        rc_qa, out_qa = _run(
            [dotnet, "build", str(qa_bridge), "-c", configuration, "--nologo"],
            cwd=repo_dir,
        )
        steps.append({"step": "build_qa_bridge", "exitCode": rc_qa, "errors": _tail_errors(out_qa) if rc_qa != 0 else []})
        if rc_qa != 0:
            return {
                "ok": False,
                "code": "qa_bridge_build_failed",
                "data": {"steps": steps},
                "next": "Ensure RimBridgeServer.Sdk.dll is installed or pass RimBridgeSdkPath.",
            }

    if run_tests:
        tests_csproj = repo_dir / "Source" / "Tests" / "Tests.csproj"
        rc_t, out_t = _run(
            [dotnet, "test", str(tests_csproj), "--nologo", "--verbosity", "minimal"],
            cwd=repo_dir,
        )
        summary_lines = [ln.strip() for ln in out_t.splitlines() if "Passed!" in ln or "Failed!" in ln]
        steps.append(
            {
                "step": "dotnet_test",
                "exitCode": rc_t,
                "summary": summary_lines[-1] if summary_lines else "",
                "errors": _tail_errors(out_t) if rc_t != 0 else [],
            }
        )
        if rc_t != 0:
            return {
                "ok": False,
                "code": "tests_failed",
                "data": {"steps": steps},
                "next": "Fix failing Common NUnit tests before launching live QA.",
            }

    dlls = collect_mod_dll_manifest(repo_dir, version=version, use_cache=False)
    return {
        "ok": True,
        "code": "build_ok",
        "data": {
            "version": version,
            "configuration": configuration,
            "steps": steps,
            "dllManifest": dlls,
        },
        "next": "Run mp_qa_preflight on both peers to verify parityDigest before launch.",
    }
