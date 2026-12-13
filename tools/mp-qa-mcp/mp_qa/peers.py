"""Peer status comparison and single-shot remote-delegate handoff packets."""

from __future__ import annotations

from typing import Any


def compare_peers(host_status: dict[str, Any], client_status: dict[str, Any], max_tick_skew: int = 0) -> dict[str, Any]:
    """Compare Host and Client mp_qa/status snapshots for exact simulation parity."""
    h = host_status.get("status", host_status)
    c = client_status.get("status", client_status)

    diffs: list[dict[str, Any]] = []

    for field in ("protocolVersion", "assemblyMvid", "asyncTime", "multifaction", "mapCount"):
        if h.get(field) != c.get(field):
            diffs.append({"field": field, "host": h.get(field), "client": c.get(field)})

    if h.get("desynced") is True or c.get("desynced") is True:
        diffs.append({"field": "desynced", "host": h.get("desynced"), "client": c.get("desynced")})

    h_wt, c_wt = h.get("worldTicks"), c.get("worldTicks")
    if isinstance(h_wt, int) and isinstance(c_wt, int):
        if abs(h_wt - c_wt) > max_tick_skew:
            diffs.append({"field": "worldTicks", "host": h_wt, "client": c_wt, "skew": abs(h_wt - c_wt)})
    elif h_wt != c_wt:
        diffs.append({"field": "worldTicks", "host": h_wt, "client": c_wt})

    h_clocks = {mc["mapId"]: mc for mc in (h.get("mapClocks") or []) if isinstance(mc, dict) and "mapId" in mc}
    c_clocks = {mc["mapId"]: mc for mc in (c.get("mapClocks") or []) if isinstance(mc, dict) and "mapId" in mc}
    for mid in sorted(set(h_clocks) | set(c_clocks)):
        hc = h_clocks.get(mid)
        cc = c_clocks.get(mid)
        if not hc or not cc:
            diffs.append({"field": f"mapClock[{mid}]", "host": hc, "client": cc})
            continue
        ht, ct = hc.get("ticks"), cc.get("ticks")
        if isinstance(ht, int) and isinstance(ct, int) and abs(ht - ct) > max_tick_skew:
            diffs.append({"field": f"mapClock[{mid}].ticks", "host": ht, "client": ct, "skew": abs(ht - ct)})
        if hc.get("desiredTimeSpeed") != cc.get("desiredTimeSpeed"):
            diffs.append(
                {
                    "field": f"mapClock[{mid}].desiredTimeSpeed",
                    "host": hc.get("desiredTimeSpeed"),
                    "client": cc.get("desiredTimeSpeed"),
                }
            )

    if max_tick_skew == 0 and h.get("stateDigest") != c.get("stateDigest"):
        diffs.append(
            {
                "field": "stateDigest",
                "host": h.get("stateDigest"),
                "client": c.get("stateDigest"),
            }
        )

    for count_field in ("zonesCount", "wallsCount"):
        if h.get(count_field) != c.get(count_field):
            diffs.append({"field": count_field, "host": h.get(count_field), "client": c.get(count_field)})

    matched = len(diffs) == 0
    return {
        "ok": True,
        "code": "peers_in_sync" if matched else "peers_diverged",
        "data": {
            "inSync": matched,
            "diffCount": len(diffs),
            "diffs": diffs,
            "hostDigest": h.get("stateDigest"),
            "clientDigest": c.get("stateDigest"),
        },
        "next": (
            "Peers are in sync; proceed to next gameplay phase or finalize report."
            if matched
            else "Inspect diffs and run mp_qa_analyze_logs on both peers."
        ),
    }


def _normalize_steam_id(raw: str) -> str | None:
    cleaned = (raw or "").strip()
    if cleaned.lower().startswith("steam:"):
        cleaned = cleaned[len("steam:"):].strip()
    if not cleaned or not cleaned.isascii() or not cleaned.isdigit() or int(cleaned) <= 0:
        return None
    return cleaned


def create_handoff_packet(
    commit: str,
    host_steam_id: str = "",
    host_address: str = "",
    port: int = 30502,
    scenario: str = "colony_work_and_build",
    parity_digest: str = "",
    username: str = "MpQaClient",
    expected_assertions: list[str] | None = None,
) -> dict[str, Any]:
    """Generate a single-shot delegate brief for a remote client peer machine."""
    if not commit:
        return {
            "ok": False,
            "code": "invalid_argument",
            "data": {},
            "next": "Provide non-empty commit.",
        }

    use_steam = bool((host_steam_id or "").strip())
    steam_id_clean = ""
    if use_steam:
        steam_id_clean = _normalize_steam_id(host_steam_id) or ""
        if not steam_id_clean:
            return {
                "ok": False,
                "code": "invalid_steam_id",
                "data": {"hostSteamId": host_steam_id},
                "next": "Provide a positive 64-bit Steam ID (for example '76561198012345678').",
            }
    else:
        if not host_address:
            return {
                "ok": False,
                "code": "invalid_argument",
                "data": {},
                "next": "Provide hostSteamId (recommended for two-machine QA) or hostAddress.",
            }
        if not (1024 <= port <= 65535):
            return {
                "ok": False,
                "code": "invalid_port",
                "data": {"port": port},
                "next": "Use a port in 1024..65535.",
            }

    assertions = expected_assertions or [
        "both players reach Playing with desynced=false",
        "stateDigest matches host after gameplay scenario",
        "Player.log clean (zero desync, disconnect_send, error, fatal)",
    ]

    if use_steam:
        endpoint_label = f"steam:{steam_id_clean}"
        join_instruction = f"mp_qa/join(steamId='{steam_id_clean}', username='{username}', waitPlayingMs=30000)"
        transport_rule = "Connect RimWorld through Steam only. Tailscale/T3 is only for low-level handoff and returning reports (never tunnels, relays, or binary transfers)."
    else:
        endpoint_label = f"{host_address}:{port}"
        join_instruction = f"mp_qa/join(address='{host_address}', port={port}, username='{username}', waitPlayingMs=30000)"
        transport_rule = "Use direct join only for local loopback testing."

    packet: dict[str, Any] = {
        "schemaVersion": 1,
        "role": "passive_client_peer",
        "transport": "steam" if use_steam else "direct",
        "commit": commit,
        "parityDigest": parity_digest,
        "endpoint": endpoint_label,
        "username": username,
        "scenario": scenario,
        "assertions": assertions,
        "rules": [
            "Passive peer only: never call mp_qa/action, never control pawns, speeds, blueprints, raids, or caravans. The host drives all gameplay.",
            "Launch RimWorld and join first. Do NOT run mp_qa_preflight or block on mod-source/DLL differences before attempting to connect.",
            "Only run mp_qa_preflight as a diagnostic if mp_qa/join fails to connect.",
            "Use read-only mp_qa/wait_until from the scenario plan to wait passively while the host drives gameplay.",
            transport_rule,
            "Return compact JSON matching schemaVersion=1.",
        ],
    }
    if use_steam:
        packet["hostSteamId"] = steam_id_clean

    rejoin_note = (
        " For `save_rejoin_parity`, run `mp_qa/leave` and re-join after `all_paused`."
        if scenario == "save_rejoin_parity"
        else ""
    )
    prompt = (
        f"Act as a passive Multiplayer client peer for commit `{commit}`.\n"
        f"- Connection: `{endpoint_label}` as `{username}`\n"
        f"- Scenario: `{scenario}` (driven entirely by the host)\n"
        f"Rules:\n"
        f"- Launch RimWorld and connect FIRST. Do NOT run `mp_qa_preflight` or stop for Harmony/mod-source/DLL differences before joining — if you can connect, it is fine.\n"
        f"- Passive peer only: NEVER call `mp_qa/action` or control pawns, speeds, blueprints, raids, or caravans. Just start up, join, wait passively via read-only `mp_qa/wait_until`, and send back reports.\n"
        f"Steps:\n"
        f"1. Prepare isolated QA profile (`mp_qa_profile` prepare), launch RimWorld (with Steam running) using `-savedatafolder=<profile>`, and attach GABS (`games_connect`).\n"
        f"2. Join immediately via `{join_instruction}`. ONLY if joining fails, run `mp_qa_preflight(modsConfigPath=<profile>/Config/ModsConfig.xml)` and `mp_qa_analyze_logs`, clean up the profile, and return the failure report with the preflight manifest.\n"
        f"3. Once `Playing`, wait passively using the scenario's read-only `mp_qa/wait_until` steps while the host drives all gameplay.{rejoin_note}\n"
        f"4. Capture final `mp_qa/status`, leave cleanly (`mp_qa/leave`), run `mp_qa_analyze_logs`, and clean up the profile (`mp_qa_profile` cleanup).\n"
        f"5. Reply with JSON: `{{schemaVersion:1, commit, passed, status, logSummary, blockers}}`."
    )

    return {
        "ok": True,
        "code": "handoff_created",
        "data": {"packet": packet, "delegatePrompt": prompt},
        "next": "Send delegatePrompt to the peer machine; the peer only launches, joins, sits passively while the host drives gameplay, and returns its JSON report.",
    }


def validate_peer_report(report: dict[str, Any], expected_commit: str | None = None) -> dict[str, Any]:
    required = ("schemaVersion", "commit", "passed", "status", "logSummary")
    missing = [k for k in required if k not in report]
    errors: list[str] = []
    if missing:
        errors.append(f"Missing required keys: {', '.join(missing)}")
    if report.get("schemaVersion") != 1:
        errors.append(f"Unsupported schemaVersion: {report.get('schemaVersion')}")
    if expected_commit and report.get("commit") != expected_commit:
        errors.append(f"Commit mismatch: expected {expected_commit}, got {report.get('commit')}")

    valid = len(errors) == 0
    return {
        "ok": True,
        "code": "report_valid" if valid else "report_invalid",
        "data": {"valid": valid, "errors": errors, "passed": bool(report.get("passed")) if valid else False},
        "next": (
            "Pass host and client status objects to mp_qa_compare_peers."
            if valid
            else "Peer report is malformed; request a corrected JSON report."
        ),
    }
