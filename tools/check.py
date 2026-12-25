"""Build the mod for RimWorld 1.7 and run every test. Usage: python tools/check.py

The mod with its game tests and the shared tests don't depend on each other, so they run side by side.
Close RimWorld first when this is the live mod folder: the build replaces the DLLs it has loaded.
"""

import os
import re
import subprocess
import sys
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

SOURCE = Path(__file__).resolve().parent.parent / "Source"
LOCAL_DOTNET = Path(os.environ.get("LOCALAPPDATA", "")) / "Microsoft/dotnet/dotnet.exe"
DOTNET = str(LOCAL_DOTNET) if LOCAL_DOTNET.is_file() else "dotnet"
RIMWORLD = Path(os.environ.get("RIMWORLD_DIR", r"C:\Program Files (x86)\Steam\steamapps\common\RimWorld"))
RELEASE_17 = ["-c", "Release", "-p:RimWorldVersion=1.7"]


def run(*args) -> tuple[bool, str]:
    result = subprocess.run([DOTNET, *map(str, args)], capture_output=True, text=True, encoding="utf-8", errors="replace")
    return result.returncode == 0, result.stdout + result.stderr


def restored(project: Path, version: str) -> bool:
    """Whether the packages were restored after the project files last changed."""
    assets = project.parent / "obj" / version / "project.assets.json"
    inputs = [SOURCE / "Directory.Build.props", *SOURCE.glob("*/*.csproj")]
    return assets.is_file() and assets.stat().st_mtime > max(p.stat().st_mtime for p in inputs)


def check(name: str, project: Path, version: str, flags: list[str], tests: Path | None) -> tuple[bool, str]:
    start = time.perf_counter()
    restore = ["--no-restore"] if restored(project, version) else []
    ok, output = run("build", project, *flags, *restore, "-nologo", "-clp:ErrorsOnly")
    summary = "built" if ok else "BUILD FAILED"
    if ok and tests:
        ok, output = run(tests)
        counts = dict(re.findall(r"^\s*(failed|succeeded|skipped): (\d+)", output, re.M))
        ok = ok and int(counts.get("succeeded", 0)) > 0 and counts.get("failed") == "0"
        summary = ", ".join(f"{count} {result}" for result, count in counts.items()) or "TESTS DID NOT RUN"
    line = f"{'ok  ' if ok else 'FAIL'} {name}: {summary} ({time.perf_counter() - start:.1f} s)"
    return ok, line if ok else f"{line}\n{output.strip()}"


def main() -> int:
    client = SOURCE / "Client/Multiplayer.csproj"
    game_tests = SOURCE / "GameTests/GameTests.csproj"
    shared_tests = SOURCE / "Tests/Tests.csproj"

    if (RIMWORLD / "Assembly-CSharp.dll").is_file():
        # Building the game tests builds the mod.
        mod = ("mod and game tests", game_tests, "1.7", RELEASE_17, game_tests.parent / "bin/1.7/Release/net10.0/GameTests.dll")
    else:
        print(f"RimWorld 1.7 not found in {RIMWORLD}, so the game tests are skipped. Set RIMWORLD_DIR to run them.")
        mod = ("mod", client, "1.7", RELEASE_17, None)
    shared = ("shared tests", shared_tests, "1.6", [], shared_tests.parent / "bin/1.6/Debug/net8.0/Tests.dll")

    with ThreadPoolExecutor() as pool:
        results = list(pool.map(lambda args: check(*args), [mod, shared]))
    for _, report in results:
        print(report)
    return 0 if all(ok for ok, _ in results) else 1


if __name__ == "__main__":
    sys.exit(main())
