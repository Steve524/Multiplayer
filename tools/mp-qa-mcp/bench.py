#!/usr/bin/env python3
"""Empirical fast-poteto benchmark for mp-qa-mcp hot paths."""

from __future__ import annotations

import hashlib
import re
import statistics
import sys
import tempfile
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parent
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from mp_qa import logs, preflight  # noqa: E402

NAIVE_PATTERNS = {
    "desync": re.compile(r"Desynced|Desync detected|MpDesync|SyncOpinion.*mismatch", re.IGNORECASE),
    "mod_mismatch": re.compile(r"NoMatchAsSets|Mod list mismatch|Version mismatch", re.IGNORECASE),
    "disconnect_send": re.compile(r"SendTo.*closed|Sending packet.*disconnected|Exception.*Cursor|LiteNet.*not connected", re.IGNORECASE),
    "harmony": re.compile(r"HarmonyException|Error in Harmony|Patching exception", re.IGNORECASE),
    "fatal": re.compile(r"\bFATAL\b|Crash!!!|Unhandled Exception", re.IGNORECASE),
    "error": re.compile(r"\bERROR\b|\[Multiplayer\].*Exception|Exception ticking|NullReferenceException", re.IGNORECASE),
}


def naive_analyze_log(text: str) -> dict[str, int]:
    counts = {k: 0 for k in NAIVE_PATTERNS}
    for line in text.splitlines():
        for cat, pat in NAIVE_PATTERNS.items():
            if pat.search(line):
                counts[cat] += 1
                break
    return counts


def naive_hash_files(paths: list[Path]) -> dict[str, str]:
    out: dict[str, str] = {}
    for p in paths:
        h = hashlib.sha256()
        with p.open("rb") as f:
            for chunk in iter(lambda: f.read(8192), b""):
                h.update(chunk)
        out[str(p)] = h.hexdigest()
    return out


def bench(fn, runs: int = 9) -> tuple[float, float]:
    times = []
    for _ in range(runs):
        t0 = time.perf_counter()
        fn()
        times.append((time.perf_counter() - t0) * 1000.0)
    return statistics.median(times), max(times) - min(times)


def main() -> None:
    # 1. Log analyzer benchmark: 50,000-line Player.log (~4.5 MB)
    lines = [f"[RimWorld] Tick {i} map=0 pawns=4 speed=Fast mem=142MB status=Playing" for i in range(50_000)]
    lines[12345] = "SendTo failed on closed connection for peer 2"
    lines[40000] = "ERROR: NullReferenceException in TickManager"
    log_text = "\n".join(lines)

    naive_counts = naive_analyze_log(log_text)
    opt_counts = logs.analyze_log_text(log_text)["data"]["counts"]
    assert naive_counts == opt_counts, f"Mismatch: {naive_counts} != {opt_counts}"

    log_base_med, log_base_spread = bench(lambda: naive_analyze_log(log_text))
    log_opt_med, log_opt_spread = bench(lambda: logs.analyze_log_text(log_text))
    print(f"Log scan (50k lines): baseline={log_base_med:.2f}ms (±{log_base_spread:.2f}) -> single-pass={log_opt_med:.2f}ms (±{log_opt_spread:.2f}) | {log_base_med / log_opt_med:.2f}x")

    # 2. DLL manifest hashing benchmark: 24 x 1 MB synthetic DLLs
    with tempfile.TemporaryDirectory() as td:
        d = Path(td)
        payload = b"MZ" + (b"\x90\xAB\xCD\xEF" * (256 * 1024))
        files = []
        for i in range(24):
            p = d / f"ModAssembly{i:02d}.dll"
            p.write_bytes(payload)
            files.append(p)

        h_naive = naive_hash_files(files)
        h_cold = preflight.hash_files_parallel(files, use_cache=False)
        h_warm = preflight.hash_files_parallel(files, use_cache=True)
        assert h_naive == h_cold == h_warm

        hash_base_med, hash_base_spread = bench(lambda: naive_hash_files(files), runs=7)
        hash_par_med, hash_par_spread = bench(lambda: preflight.hash_files_parallel(files, use_cache=False), runs=7)
        # Prime cache then measure warm preflight re-check
        preflight.hash_files_parallel(files, use_cache=True)
        hash_warm_med, hash_warm_spread = bench(lambda: preflight.hash_files_parallel(files, use_cache=True), runs=15)

        print(f"DLL hash cold (24x1MB): baseline={hash_base_med:.2f}ms (±{hash_base_spread:.2f}) -> parallel={hash_par_med:.2f}ms (±{hash_par_spread:.2f}) | {hash_base_med / hash_par_med:.2f}x")
        print(f"DLL hash warm (24x1MB): baseline={hash_base_med:.2f}ms -> stat-cached={hash_warm_med:.3f}ms (±{hash_warm_spread:.3f}) | {hash_base_med / hash_warm_med:.1f}x")


if __name__ == "__main__":
    main()
