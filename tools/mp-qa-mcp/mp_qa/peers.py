"""Peer status comparison and single-shot remote-delegate handoff packets."""

from __future__ import annotations

from typing import Any


def _is_int(value: Any) -> bool:
    return isinstance(value, int) and not isinstance(value, bool)


def _validate_live_status(role: str, status: Any) -> list[dict[str, Any]]:
    """Fail-closed checks ensuring a snapshot came from an active, live playing session."""
    if not isinstance(status, dict):
        return [{"field": role, "reason": "status must be a JSON object", "value": status}]

    errors: list[dict[str, Any]] = []
    if status.get("sessionActive") is not True:
        errors.append({"field": f"{role}.sessionActive", "reason": "expected True (active session)", "value": status.get("sessionActive")})

    program_state = status.get("programState")
    if program_state is not None and program_state != "Playing":
        errors.append({"field": f"{role}.programState", "reason": "expected 'Playing'", "value": program_state})

    if not isinstance(status.get("desynced"), bool):
        errors.append({"field": f"{role}.desynced", "reason": "expected bool", "value": status.get("desynced")})

    if not _is_int(status.get("protocolVersion")) or status["protocolVersion"] <= 0:
        errors.append({"field": f"{role}.protocolVersion", "reason": "expected positive int", "value": status.get("protocolVersion")})

    if not isinstance(status.get("assemblyMvid"), str) or not status["assemblyMvid"].strip():
        errors.append({"field": f"{role}.assemblyMvid", "reason": "expected non-empty string", "value": status.get("assemblyMvid")})

    if not isinstance(status.get("stateDigest"), str) or not status["stateDigest"].strip():
        errors.append({"field": f"{role}.stateDigest", "reason": "expected non-empty string", "value": status.get("stateDigest")})

    for bool_field in ("asyncTime", "multifaction"):
        if not isinstance(status.get(bool_field), bool):
            errors.append({"field": f"{role}.{bool_field}", "reason": "expected bool", "value": status.get(bool_field)})

    if not _is_int(status.get("worldTicks")) or status["worldTicks"] < 0:
        errors.append({"field": f"{role}.worldTicks", "reason": "expected non-negative int", "value": status.get("worldTicks")})

    if not _is_int(status.get("mapCount")) or status["mapCount"] < 1:
        errors.append({"field": f"{role}.mapCount", "reason": "expected int >= 1", "value": status.get("mapCount")})

    map_clocks = status.get("mapClocks")
    if not isinstance(map_clocks, list) or len(map_clocks) == 0:
        errors.append({"field": f"{role}.mapClocks", "reason": "expected non-empty list", "value": map_clocks})

    for count_field in ("zonesCount", "wallsCount"):
        if not _is_int(status.get(count_field)) or status[count_field] < 0:
            errors.append({"field": f"{role}.{count_field}", "reason": "expected non-negative int", "value": status.get(count_field)})

    return errors


def compare_peers(host_status: dict[str, Any], client_status: dict[str, Any], max_tick_skew: int = 0) -> dict[str, Any]:
    """Compare Host and Client mp_qa/status snapshots for exact simulation parity."""
    h = host_status.get("status", host_status) if isinstance(host_status, dict) else host_status
    c = client_status.get("status", client_status) if isinstance(client_status, dict) else client_status

    diffs: list[dict[str, Any]] = []
    diffs.extend(_validate_live_status("host", h))
    diffs.extend(_validate_live_status("client", c))
    if diffs:
        return {
            "ok": True,
            "code": "peers_invalid_status",
            "data": {
                "inSync": False,
                "diffCount": len(diffs),
                "diffs": diffs,
                "hostDigest": h.get("stateDigest") if isinstance(h, dict) else None,
                "clientDigest": c.get("stateDigest") if isinstance(c, dict) else None,
            },
            "next": "Capture live Playing mp_qa/status snapshots from both peers before comparing.",
        }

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


def create_handoff_packet(
    commit: str,
    host_address: str,
    port: int,
    scenario: str,
    parity_digest: str,
    username: str = "MpQaClient",
    expected_assertions: list[str] | None = None,
) -> dict[str, Any]:
    """Generate a single-shot delegate brief for a remote client peer machine."""
    if not commit or not host_address:
        return {
            "ok": False,
            "code": "invalid_argument",
            "data": {},
            "next": "Provide non-empty commit and host_address.",
        }
    if not (1024 <= port <= 65535):
        return {
            "ok": False,
            "code": "invalid_port",
            "data": {"port": port},
            "next": "Use a port in 1024..65535.",
        }

    assertions = expected_assertions or [
        "preflight parityDigest matches host",
        "both players reach Playing with desynced=false",
        "stateDigest matches host after gameplay scenario",
        "Player.log clean (zero desync, disconnect_send, error, fatal)",
    ]

    packet = {
        "schemaVersion": 1,
        "role": "client_qa_delegate",
        "commit": commit,
        "parityDigest": parity_digest,
        "endpoint": f"{host_address}:{port}",
        "username": username,
        "scenario": scenario,
        "assertions": assertions,
        "rules": [
            "Single-shot execution: do not send interim status chatter.",
            "Run mp_qa_preflight first; abort immediately with diff if parityDigest mismatches.",
            "Use mp_qa/join (waitPlayingMs=25000) and mp_qa/wait_until instead of manual polling loops.",
            "Return exactly one JSON report matching schemaVersion=1.",
        ],
    }

    prompt = (
        f"Execute single-shot Multiplayer client QA for commit `{commit}`.\n"
        f"- Endpoint: `{host_address}:{port}` as `{username}`\n"
        f"- Scenario: `{scenario}`\n"
        f"- Expected host parityDigest: `{parity_digest}`\n"
        f"Steps:\n"
        f"1. Prepare isolated QA profile (`mp_qa_profile` prepare) and run `mp_qa_preflight(modsConfigPath=<profile>/Config/ModsConfig.xml)`; if `parityDigest` != `{parity_digest}`, stop and return the mismatch.\n"
        f"2. Launch RimWorld with `-savedatafolder=<profile>` and call `mp_qa/join` with `address='{host_address}', port={port}, username='{username}', waitPlayingMs=25000`.\n"
        f"3. Execute client steps of scenario `{scenario}` using `mp_qa/action` and `mp_qa/wait_until`.\n"
        f"4. Capture final `mp_qa/status`, leave cleanly (`mp_qa/leave`), run `mp_qa_analyze_logs`, cleanup profile.\n"
        f"5. Reply ONCE with JSON: `{{schemaVersion:1, commit, passed, parityDigest, status, logSummary, blockers}}`."
    )

    return {
        "ok": True,
        "code": "handoff_created",
        "data": {"packet": packet, "delegatePrompt": prompt},
        "next": "Send delegatePrompt in one delegate call to the peer machine and wait for its single JSON result.",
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
