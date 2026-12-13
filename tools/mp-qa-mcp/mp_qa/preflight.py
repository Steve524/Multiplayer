"""Fast preflight & peer-parity manifest module.

Detects mod-source mismatches (local vs Workshop), DLL hash drift, missing SDKs,
and active RimWorld/GABS process locks before launching a test session.
"""

from __future__ import annotations

import concurrent.futures
import hashlib
import os
import subprocess
import xml.etree.ElementTree as ET
from pathlib import Path
from typing import Any

# Core mods whose local vs Workshop source must match between peers.
CORE_MOD_IDS = (
    "brrainz.harmony",
    "unlimitedhugs.hugslib",
    "rwmt.multiplayer",
    "unlimitedhugs.allowtool",
    "jaxe.rimhud",
    "dhultgren.smarterconstruction",
    "brrainz.rimbridgeserver",
)

# RimWorld 1.7 uses RimWorld.exe (Waylith); 1.6 used RimWorldWin64.exe (Unity).
RIMWORLD_PROCESS_NAMES = ("rimworld.exe", "rimworldwin64.exe")
QA_PROCESS_NAMES = RIMWORLD_PROCESS_NAMES + ("gabs.exe",)

# In-process stat cache: (abs_path, size, mtime_ns) -> sha256 hex
_HASH_CACHE: dict[tuple[str, int, int], str] = {}


def default_rimworld_dir() -> Path:
    return Path(
        os.environ.get(
            "RIMWORLD_DIR",
            r"C:\Program Files (x86)\Steam\steamapps\common\RimWorld",
        )
    )


def default_workshop_dir() -> Path:
    return Path(
        os.environ.get(
            "RIMWORLD_WORKSHOP_DIR",
            r"C:\Program Files (x86)\Steam\steamapps\workshop\content\294100",
        )
    )


def default_config_dir() -> Path:
    local_low = Path(os.environ.get("USERPROFILE", str(Path.home()))) / "AppData" / "LocalLow"
    return local_low / "Ludeon Studios" / "RimWorld by Ludeon Studios" / "Config"


def default_dotnet_exe() -> str:
    local_app = os.environ.get("LOCALAPPDATA", "")
    if local_app:
        candidate = Path(local_app) / "Microsoft" / "dotnet" / "dotnet.exe"
        if candidate.is_file():
            return str(candidate)
    return "dotnet"


def sha256_file(path: Path, use_cache: bool = True) -> str:
    st = path.stat()
    key = (str(path.resolve()), st.st_size, st.st_mtime_ns)
    if use_cache and key in _HASH_CACHE:
        return _HASH_CACHE[key]

    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 18), b""):
            h.update(chunk)
    digest = h.hexdigest()
    if use_cache:
        _HASH_CACHE[key] = digest
    return digest


def hash_files_parallel(paths: list[Path], use_cache: bool = True, max_workers: int = 8) -> dict[str, str]:
    existing = [p for p in paths if p.is_file()]
    if not existing:
        return {}
    if len(existing) <= 2:
        return {str(p): sha256_file(p, use_cache=use_cache) for p in existing}

    results: dict[str, str] = {}
    with concurrent.futures.ThreadPoolExecutor(max_workers=min(max_workers, len(existing))) as pool:
        future_map = {pool.submit(sha256_file, p, use_cache): p for p in existing}
        for fut in concurrent.futures.as_completed(future_map):
            p = future_map[fut]
            results[str(p)] = fut.result()
    return results


def parse_mods_config(mods_config_path: Path) -> list[str]:
    if not mods_config_path.is_file():
        return []
    tree = ET.parse(mods_config_path)
    root = tree.getroot()
    active = root.find("activeMods")
    if active is None:
        return []
    return [li.text.strip().lower() for li in active.findall("li") if li.text and li.text.strip()]


def _read_about_package_id(mod_dir: Path) -> str | None:
    about = mod_dir / "About" / "About.xml"
    if not about.is_file():
        return None
    try:
        tree = ET.parse(about)
        pkg = tree.getroot().find("packageId")
        if pkg is not None and pkg.text:
            return pkg.text.strip().lower()
    except ET.ParseError:
        return None
    return None


def index_mod_sources(rimworld_dir: Path, workshop_dir: Path | None = None) -> dict[str, list[dict[str, str]]]:
    """Map packageId -> list of {source: 'core'|'local'|'workshop', path: str}."""
    index: dict[str, list[dict[str, str]]] = {}

    def _scan(parent: Path, source: str) -> None:
        if not parent.is_dir():
            return
        for child in sorted(parent.iterdir(), key=lambda p: p.name.lower()):
            if not child.is_dir():
                continue
            pkg = _read_about_package_id(child)
            if not pkg:
                continue
            index.setdefault(pkg, []).append({"source": source, "path": str(child)})

    _scan(rimworld_dir / "Data", "core")
    _scan(rimworld_dir / "Mods", "local")
    if workshop_dir is not None:
        _scan(workshop_dir, "workshop")
    return index


def collect_mod_dll_manifest(mod_dir: Path, version: str = "1.7", use_cache: bool = True) -> dict[str, str]:
    """Collect relative-path -> sha256 for DLLs that Multiplayer verifies on join."""
    if not mod_dir.is_dir():
        return {}
    targets: list[Path] = []
    for sub in (
        f"{version}/Assemblies",
        f"{version}/AssembliesCustom",
        f"{version}/BridgeTools",
        "Assemblies",
        "AssembliesCustom",
    ):
        folder = mod_dir / sub
        if folder.is_dir():
            targets.extend(sorted(folder.rglob("*.dll")))

    hashed = hash_files_parallel(targets, use_cache=use_cache)
    manifest: dict[str, str] = {}
    for p in targets:
        rel = p.relative_to(mod_dir).as_posix()
        digest = hashed.get(str(p))
        if digest:
            manifest[rel] = digest
    return dict(sorted(manifest.items()))


def compute_parity_digest(
    rimworld_version: str,
    active_mods: list[str],
    mod_sources: dict[str, str],
    multiplayer_dlls: dict[str, str],
) -> str:
    """Canonical SHA-256 digest representing peer join-compatibility."""
    parts = [
        f"rw={rimworld_version}",
        "mods=" + ",".join(active_mods),
        "src=" + ",".join(f"{k}:{mod_sources[k]}" for k in sorted(mod_sources)),
        "dlls=" + ",".join(f"{k}:{multiplayer_dlls[k]}" for k in sorted(multiplayer_dlls)),
    ]
    return hashlib.sha256("\n".join(parts).encode("utf-8")).hexdigest()


def _git_head(repo_dir: Path) -> str:
    try:
        out = subprocess.check_output(
            ["git", "rev-parse", "--short", "HEAD"],
            cwd=str(repo_dir),
            stderr=subprocess.DEVNULL,
            text=True,
            timeout=5,
        )
        return out.strip()
    except Exception:
        return "unknown"


def _rimworld_version_text(rimworld_dir: Path) -> str:
    ver_file = rimworld_dir / "Version.txt"
    if ver_file.is_file():
        return ver_file.read_text(encoding="utf-8", errors="replace").strip().splitlines()[0]
    return "unknown"


def _process_image_name(entry: str) -> str:
    return entry.split(",", 1)[0].strip().strip('"').lower()


def is_rimworld_process(entry: str) -> bool:
    return _process_image_name(entry) in RIMWORLD_PROCESS_NAMES


def _running_qa_processes() -> list[str]:
    if os.name != "nt":
        return []
    try:
        out = subprocess.check_output(
            ["tasklist", "/FO", "CSV", "/NH"],
            stderr=subprocess.DEVNULL,
            text=True,
            timeout=5,
        )
        found: list[str] = []
        for line in out.splitlines():
            if _process_image_name(line) in QA_PROCESS_NAMES:
                found.append(line.strip())
        return found
    except Exception:
        return []


def run_preflight(
    repo_dir: Path,
    rimworld_dir: Path | None = None,
    workshop_dir: Path | None = None,
    mods_config_path: Path | None = None,
    version: str = "1.7",
    use_cache: bool = True,
) -> dict[str, Any]:
    rw_dir = rimworld_dir or default_rimworld_dir()
    ws_dir = workshop_dir if workshop_dir is not None else default_workshop_dir()
    cfg_path = mods_config_path or (default_config_dir() / "ModsConfig.xml")

    active_mods = parse_mods_config(cfg_path)
    source_index = index_mod_sources(rw_dir, ws_dir)

    resolved_sources: dict[str, str] = {}
    duplicate_mods: list[dict[str, Any]] = []
    for mod_id in active_mods:
        entries = source_index.get(mod_id, [])
        if not entries:
            resolved_sources[mod_id] = "missing"
        else:
            # RimWorld loads local before workshop when both exist unless disambiguated;
            # flag duplicates explicitly because mixed local/workshop causes NoMatchAsSets.
            resolved_sources[mod_id] = entries[0]["source"]
            if len(entries) > 1:
                duplicate_mods.append({"packageId": mod_id, "locations": entries})

    mp_dlls = collect_mod_dll_manifest(repo_dir, version=version, use_cache=use_cache)
    live_mp_dir = rw_dir / "Mods" / "Multiplayer"
    live_mp_dlls = (
        collect_mod_dll_manifest(live_mp_dir, version=version, use_cache=use_cache)
        if live_mp_dir.is_dir() and live_mp_dir.resolve() != repo_dir.resolve()
        else mp_dlls
    )
    rw_ver = _rimworld_version_text(rw_dir)
    procs = _running_qa_processes()

    parity_digest = compute_parity_digest(rw_ver, active_mods, resolved_sources, live_mp_dlls)

    warnings: list[str] = []
    if duplicate_mods:
        warnings.append(
            "Duplicate mod installations detected (e.g. local + Workshop). Peers must load from the same source."
        )
    if procs:
        warnings.append(f"Active RimWorld/GABS processes detected ({len(procs)}); close before building DLLs.")
    if mp_dlls != live_mp_dlls:
        warnings.append("Worktree 1.7 DLLs differ from live Mods/Multiplayer DLLs.")

    return {
        "ok": True,
        "code": "preflight_ok",
        "data": {
            "gitHead": _git_head(repo_dir),
            "rimworldVersion": rw_ver,
            "rimworldDir": str(rw_dir),
            "dotnetExe": default_dotnet_exe(),
            "activeMods": active_mods,
            "modSources": resolved_sources,
            "duplicateMods": duplicate_mods,
            "worktreeDlls": mp_dlls,
            "liveModDlls": live_mp_dlls,
            "runningProcesses": procs,
            "parityDigest": parity_digest,
            "warnings": warnings,
        },
        "next": (
            "Pass this manifest to mp_qa_compare_manifests with the peer manifest before launching RimWorld."
            if not warnings
            else "Resolve warnings before launching two-player QA."
        ),
    }


def compare_manifests(host: dict[str, Any], client: dict[str, Any]) -> dict[str, Any]:
    """Compare two preflight data payloads and return exact join-compatibility diffs."""
    h = host.get("data", host)
    c = client.get("data", client)

    mismatches: list[dict[str, Any]] = []

    if h.get("rimworldVersion") != c.get("rimworldVersion"):
        mismatches.append(
            {
                "kind": "rimworld_version",
                "host": h.get("rimworldVersion"),
                "client": c.get("rimworldVersion"),
            }
        )

    h_mods = list(h.get("activeMods") or [])
    c_mods = list(c.get("activeMods") or [])
    if h_mods != c_mods:
        h_set, c_set = set(h_mods), set(c_mods)
        mismatches.append(
            {
                "kind": "active_mods",
                "hostOnly": sorted(h_set - c_set),
                "clientOnly": sorted(c_set - h_set),
                "orderDiffers": h_set == c_set and h_mods != c_mods,
            }
        )

    h_src = h.get("modSources") or {}
    c_src = c.get("modSources") or {}
    for mod_id in sorted(set(h_src) | set(c_src)):
        if h_src.get(mod_id) != c_src.get(mod_id):
            mismatches.append(
                {
                    "kind": "mod_source",
                    "packageId": mod_id,
                    "host": h_src.get(mod_id),
                    "client": c_src.get(mod_id),
                }
            )

    h_dlls = h.get("liveModDlls") or h.get("worktreeDlls") or {}
    c_dlls = c.get("liveModDlls") or c.get("worktreeDlls") or {}
    for rel in sorted(set(h_dlls) | set(c_dlls)):
        if h_dlls.get(rel) != c_dlls.get(rel):
            mismatches.append(
                {
                    "kind": "dll_hash",
                    "file": rel,
                    "host": h_dlls.get(rel),
                    "client": c_dlls.get(rel),
                }
            )

    compatible = len(mismatches) == 0
    return {
        "ok": True,
        "code": "parity_matched" if compatible else "parity_mismatch",
        "data": {
            "compatible": compatible,
            "hostParityDigest": h.get("parityDigest"),
            "clientParityDigest": c.get("parityDigest"),
            "mismatchCount": len(mismatches),
            "mismatches": mismatches,
        },
        "next": (
            "Peers match; proceed to launch host and client."
            if compatible
            else "Fix listed mismatches (sync mod sources/DLLs) before launching RimWorld."
        ),
    }
