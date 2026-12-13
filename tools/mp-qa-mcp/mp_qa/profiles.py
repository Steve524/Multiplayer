"""Isolated RimWorld QA profile staging & cleanup.

Uses a dedicated -savedatafolder directory so QA never mutates or hashes the
player's normal saves, ModsConfig.xml, or other mod setups.
"""

from __future__ import annotations

import shutil
import tempfile
import xml.etree.ElementTree as ET
from pathlib import Path
from typing import Any

from .preflight import default_config_dir

DEFAULT_QA_MODS = [
    "brrainz.harmony",
    "ludeon.rimworld",
    "rwmt.multiplayer",
    "brrainz.rimbridgeserver",
]


def _write_mods_config(dest: Path, active_mods: list[str], version_str: str = "1.7.5028 rev1") -> None:
    root = ET.Element("ModsConfigData")
    ver = ET.SubElement(root, "version")
    ver.text = version_str
    active = ET.SubElement(root, "activeMods")
    for mod_id in active_mods:
        li = ET.SubElement(active, "li")
        li.text = mod_id.strip().lower()
    ET.SubElement(root, "knownExpansions")
    tree = ET.ElementTree(root)
    ET.indent(tree, space="  ")
    dest.parent.mkdir(parents=True, exist_ok=True)
    tree.write(dest, encoding="utf-8", xml_declaration=True)


def prepare_profile(
    profile_name: str = "mp-qa-host",
    active_mods: list[str] | None = None,
    base_dir: Path | None = None,
    copy_prefs_from: Path | None = None,
) -> dict[str, Any]:
    safe_name = "".join(c for c in profile_name if c.isalnum() or c in ("-", "_"))
    if not safe_name:
        return {
            "ok": False,
            "code": "invalid_profile_name",
            "data": {},
            "next": "Provide an alphanumeric profile name.",
        }

    root = (base_dir or (Path(tempfile.gettempdir()) / "mp-qa-profiles")) / safe_name
    config_dir = root / "Config"
    config_dir.mkdir(parents=True, exist_ok=True)
    (root / "Saves").mkdir(parents=True, exist_ok=True)

    mods = [m.strip().lower() for m in (active_mods or DEFAULT_QA_MODS) if m.strip()]
    mods_cfg = config_dir / "ModsConfig.xml"
    _write_mods_config(mods_cfg, mods)

    src_cfg = copy_prefs_from or default_config_dir()
    prefs_src = src_cfg / "Prefs.xml"
    if prefs_src.is_file():
        shutil.copy2(prefs_src, config_dir / "Prefs.xml")

    return {
        "ok": True,
        "code": "profile_ready",
        "data": {
            "profileDir": str(root),
            "modsConfig": str(mods_cfg),
            "activeMods": mods,
            "launchArgs": [f"-savedatafolder={root}"],
        },
        "next": f"Launch RimWorld with -savedatafolder={root} (normal saves remain untouched).",
    }


def cleanup_profile(profile_dir: Path) -> dict[str, Any]:
    resolved = profile_dir.resolve()
    # Guardrail: only delete directories explicitly under a mp-qa-profiles root.
    if "mp-qa-profiles" not in [p.lower() for p in resolved.parts]:
        return {
            "ok": False,
            "code": "unsafe_cleanup_path",
            "data": {"profileDir": str(resolved)},
            "next": "Refused to delete a path outside mp-qa-profiles.",
        }

    if not resolved.exists():
        return {
            "ok": True,
            "code": "already_clean",
            "data": {"profileDir": str(resolved)},
            "next": "Profile directory already removed.",
        }

    shutil.rmtree(resolved)
    return {
        "ok": True,
        "code": "profile_removed",
        "data": {"profileDir": str(resolved)},
        "next": "Isolated QA profile cleaned up.",
    }
