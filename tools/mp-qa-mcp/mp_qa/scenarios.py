"""Real RimWorld multiplayer gameplay QA scenarios.

Each scenario produces an ordered, zero-polling list of mp_qa/* RimBridge tool calls
that drive actual synced gameplay mechanics (work, hauling, building, combat, caravans,
multi-map async time, and save/reload/rejoin parity).
"""

from __future__ import annotations

from typing import Any

SCENARIO_CATALOG: dict[str, dict[str, Any]] = {
    "solo_smoke": {
        "summary": "Fast solo host smoke: quicktest colony -> host -> build & haul -> save -> reload -> leave.",
        "peers": 1,
        "asyncTime": False,
        "devMode": True,
    },
    "colony_work_and_build": {
        "summary": "Real colony work: unforbid supplies, place stockpile + wood wall blueprints, draft/undraft, verify wall built and ticks advance.",
        "peers": 2,
        "asyncTime": False,
        "devMode": False,
    },
    "combat_raid": {
        "summary": "Real combat sync: trigger synced enemy raid, draft colonists, advance simulation, verify zero desyncs.",
        "peers": 2,
        "asyncTime": False,
        "devMode": True,
    },
    "two_player_async_caravan": {
        "summary": "Async multi-map + headless caravan: form & dispatch caravan via CaravanFormingSession, settle map 1, run map 0 & map 1 at different speeds, verify parity.",
        "peers": 2,
        "asyncTime": True,
        "devMode": True,
    },
    "save_rejoin_parity": {
        "summary": "Pause all clocks, native save, client leave & rejoin, verify identical stateDigest.",
        "peers": 2,
        "asyncTime": True,
        "devMode": True,
    },
}


def list_scenarios() -> dict[str, Any]:
    return {
        "ok": True,
        "code": "scenarios_listed",
        "data": {"scenarios": SCENARIO_CATALOG},
        "next": "Call mp_qa_scenario with action='plan' and a scenario name to get exact mp_qa/* steps.",
    }


def plan_scenario(
    name: str,
    transport: str | None = None,
    host_steam_id: str | None = None,
    bind_address: str = "127.0.0.1",
    connect_address: str | None = None,
    port: int = 30502,
    host_username: str = "MpQaHost",
    client_username: str = "MpQaClient",
    save_name: str = "MpQaVerify01",
) -> dict[str, Any]:
    key = (name or "").strip().lower()
    if key not in SCENARIO_CATALOG:
        return {
            "ok": False,
            "code": "unknown_scenario",
            "data": {"available": sorted(SCENARIO_CATALOG)},
            "next": "Choose a scenario from available.",
        }

    meta = SCENARIO_CATALOG[key]
    effective_transport = (transport or ("steam" if meta["peers"] >= 2 else "direct")).strip().lower()
    if effective_transport not in ("steam", "direct"):
        return {
            "ok": False,
            "code": "invalid_transport",
            "data": {"transport": transport, "supported": ["steam", "direct"]},
            "next": "Use transport='steam' (default for two-machine QA) or 'direct' (local loopback).",
        }

    steam_target = (host_steam_id or "").strip()
    if steam_target.lower().startswith("steam:"):
        steam_target = steam_target[len("steam:"):].strip()
    if not steam_target:
        steam_target = "<HOST_STEAM_ID>"

    client_address = connect_address or ("127.0.0.1" if bind_address == "0.0.0.0" else bind_address)

    if effective_transport == "steam":
        host_args: dict[str, Any] = {
            "username": host_username,
            "steam": True,
            "autoAcceptSteam": True,
            "asyncTime": meta["asyncTime"],
            "devMode": meta["devMode"],
            "waitReadyMs": 20000,
        }
        join_args: dict[str, Any] = {
            "steamId": steam_target,
            "username": client_username,
            "waitPlayingMs": 30000,
            "minPlayers": 2,
        }
    else:
        host_args = {
            "username": host_username,
            "bindAddress": bind_address,
            "port": port,
            "steam": False,
            "asyncTime": meta["asyncTime"],
            "devMode": meta["devMode"],
            "waitReadyMs": 20000,
        }
        join_args = {
            "address": client_address,
            "port": port,
            "username": client_username,
            "waitPlayingMs": 30000,
            "minPlayers": 2,
        }

    host_steps: list[dict[str, Any]] = [
        {"tool": "mp_qa/quicktest", "args": {"waitMs": 30000}},
        {"tool": "mp_qa/host", "args": host_args},
    ]

    client_steps: list[dict[str, Any]] = []
    if meta["peers"] >= 2:
        host_steps.append({"tool": "mp_qa/wait_until", "args": {"condition": "players_playing", "minPlayers": 2, "timeoutMs": 60000}})
        client_steps.append({"tool": "mp_qa/join", "args": dict(join_args)})

    if key in ("solo_smoke", "colony_work_and_build"):
        host_steps.extend(
            [
                # Quicktest maps spawn ~55+ forbidden haulables (ordered by thingIDNumber); a small limit
                # like 12 can leave starting WoodLog stacks forbidden and stall blueprint construction.
                {"tool": "mp_qa/action", "args": {"action": "unforbid_supplies", "limit": 1000}},
                {"tool": "mp_qa/action", "args": {"action": "place_stockpile", "width": 3, "height": 3}},
                {"tool": "mp_qa/action", "args": {"action": "place_blueprint", "defName": "Wall", "stuffDefName": "WoodLog", "count": 2}},
                {"tool": "mp_qa/action", "args": {"action": "draft_toggle", "drafted": True}},
                {"tool": "mp_qa/action", "args": {"action": "draft_toggle", "drafted": False}},
                {"tool": "mp_qa/action", "args": {"action": "set_speed", "speed": "Fast"}},
                {"tool": "mp_qa/wait_until", "args": {"condition": "walls_built", "minWalls": 1, "timeoutMs": 60000}},
                {"tool": "mp_qa/action", "args": {"action": "set_speed", "speed": "Paused"}},
                {"tool": "mp_qa/wait_until", "args": {"condition": "all_paused", "timeoutMs": 10000}},
                {"tool": "mp_qa/status", "args": {}},
            ]
        )
        if key == "solo_smoke":
            host_steps.extend(
                [
                    {"tool": "mp_qa/action", "args": {"action": "save", "saveName": save_name}},
                    {"tool": "mp_qa/leave", "args": {"waitMenuMs": 15000}},
                    {"tool": "mp_qa/action", "args": {"action": "load_replay", "saveName": save_name}},
                    {"tool": "mp_qa/wait_until", "args": {"condition": "playing_map", "timeoutMs": 30000}},
                    {"tool": "mp_qa/status", "args": {}},
                    {"tool": "mp_qa/leave", "args": {"waitMenuMs": 15000}},
                ]
            )
        if meta["peers"] >= 2:
            client_steps.extend(
                [
                    {"tool": "mp_qa/wait_until", "args": {"condition": "walls_built", "minWalls": 1, "timeoutMs": 60000}},
                    {"tool": "mp_qa/wait_until", "args": {"condition": "all_paused", "timeoutMs": 15000}},
                    {"tool": "mp_qa/status", "args": {}},
                ]
            )
    elif key == "combat_raid":
        host_steps.extend(
            [
                {"tool": "mp_qa/action", "args": {"action": "trigger_raid"}},
                {"tool": "mp_qa/wait_until", "args": {"condition": "hostiles_present", "timeoutMs": 15000}},
                {"tool": "mp_qa/action", "args": {"action": "draft_toggle", "drafted": True}},
                {"tool": "mp_qa/action", "args": {"action": "set_speed", "speed": "Fast"}},
                {"tool": "mp_qa/wait_until", "args": {"condition": "ticks_advanced", "deltaTicks": 1500, "timeoutMs": 30000}},
                {"tool": "mp_qa/action", "args": {"action": "set_speed", "speed": "Paused"}},
                {"tool": "mp_qa/wait_until", "args": {"condition": "all_paused", "timeoutMs": 10000}},
                {"tool": "mp_qa/status", "args": {}},
            ]
        )
        client_steps.extend(
            [
                {"tool": "mp_qa/wait_until", "args": {"condition": "hostiles_present", "timeoutMs": 20000}},
                {"tool": "mp_qa/wait_until", "args": {"condition": "all_paused", "timeoutMs": 35000}},
                {"tool": "mp_qa/status", "args": {}},
            ]
        )
    elif key == "two_player_async_caravan":
        host_steps.extend(
            [
                {"tool": "mp_qa/action", "args": {"action": "caravan_start", "mapId": 0}},
                {"tool": "mp_qa/wait_until", "args": {"condition": "caravan_session_open", "mapId": 0, "timeoutMs": 10000}},
                {"tool": "mp_qa/action", "args": {"action": "caravan_dispatch", "mapId": 0, "instant": True}},
                {"tool": "mp_qa/wait_until", "args": {"condition": "caravan_active", "timeoutMs": 15000}},
                {"tool": "mp_qa/action", "args": {"action": "set_speed", "speed": "Ultrafast"}},
                {"tool": "mp_qa/wait_until", "args": {"condition": "caravan_arrived", "timeoutMs": 60000}},
                {"tool": "mp_qa/action", "args": {"action": "set_speed", "speed": "Paused"}},
                {"tool": "mp_qa/action", "args": {"action": "caravan_settle"}},
                {"tool": "mp_qa/wait_until", "args": {"condition": "map_count_reached", "minMaps": 2, "timeoutMs": 30000}},
                {"tool": "mp_qa/action", "args": {"action": "set_speed", "speed": "Paused", "mapId": 0}},
                {"tool": "mp_qa/action", "args": {"action": "set_speed", "speed": "Superfast", "mapId": 1}},
                {"tool": "mp_qa/wait_until", "args": {"condition": "ticks_advanced", "mapId": 1, "deltaTicks": 600, "timeoutMs": 20000}},
                {"tool": "mp_qa/action", "args": {"action": "set_speed", "speed": "Paused", "mapId": 1}},
                {"tool": "mp_qa/wait_until", "args": {"condition": "all_paused", "timeoutMs": 10000}},
                {"tool": "mp_qa/status", "args": {}},
            ]
        )
        client_steps.extend(
            [
                {"tool": "mp_qa/wait_until", "args": {"condition": "map_count_reached", "minMaps": 2, "timeoutMs": 45000}},
                {"tool": "mp_qa/wait_until", "args": {"condition": "all_paused", "timeoutMs": 30000}},
                {"tool": "mp_qa/status", "args": {}},
            ]
        )
    elif key == "save_rejoin_parity":
        host_steps.extend(
            [
                {"tool": "mp_qa/action", "args": {"action": "set_speed", "speed": "Fast"}},
                {"tool": "mp_qa/wait_until", "args": {"condition": "ticks_advanced", "deltaTicks": 500, "timeoutMs": 20000}},
                {"tool": "mp_qa/action", "args": {"action": "set_speed", "speed": "Paused"}},
                {"tool": "mp_qa/wait_until", "args": {"condition": "all_paused", "timeoutMs": 10000}},
                {"tool": "mp_qa/action", "args": {"action": "save", "saveName": save_name}},
                {"tool": "mp_qa/status", "args": {}},
            ]
        )
        client_steps.extend(
            [
                {"tool": "mp_qa/wait_until", "args": {"condition": "all_paused", "timeoutMs": 25000}},
                {"tool": "mp_qa/leave", "args": {"waitMenuMs": 15000}},
                {"tool": "mp_qa/join", "args": dict(join_args)},
                {"tool": "mp_qa/status", "args": {}},
            ]
        )

    return {
        "ok": True,
        "code": "scenario_planned",
        "data": {
            "scenario": key,
            "transport": effective_transport,
            "summary": meta["summary"],
            "hostSteps": host_steps,
            "clientSteps": client_steps,
        },
        "next": "Host drives all hostSteps via GABS games_call_tool. For 2-player scenarios, the client peer only launches, joins, waits passively via read-only mp_qa/wait_until, and returns mp_qa/status + logs; compare final status with mp_qa_compare_peers.",
    }
