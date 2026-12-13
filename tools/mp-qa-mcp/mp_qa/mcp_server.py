"""t3code-grade zero-dependency JSON-RPC 2.0 stdio MCP server for Multiplayer QA.

Design principles (matching pingdotgg/t3code MCP bar):
- Small, deep tool surface (8 tools).
- Explicit MCP tool annotations (readOnlyHint, destructiveHint, idempotentHint, openWorldHint).
- Structured {ok, code, data, next} results (failureMode='return').
- clientRequestId idempotency cache on mutating tools.
- Never prints non-protocol bytes to stdout.
"""

from __future__ import annotations

import json
import sys
from pathlib import Path
from typing import Any, Callable, TextIO

from . import builder, logs, peers, preflight, profiles, scenarios

SERVER_INFO = {"name": "mp-qa-mcp", "version": "1.0.0"}
PROTOCOL_VERSION = "2024-11-05"


def _tool_spec(
    name: str,
    title: str,
    description: str,
    properties: dict[str, Any],
    required: list[str] | None = None,
    *,
    read_only: bool = True,
    destructive: bool = False,
    idempotent: bool = True,
    open_world: bool = False,
) -> dict[str, Any]:
    return {
        "name": name,
        "description": description,
        "inputSchema": {
            "type": "object",
            "properties": properties,
            "required": required or [],
            "additionalProperties": False,
        },
        "annotations": {
            "title": title,
            "readOnlyHint": read_only,
            "destructiveHint": destructive,
            "idempotentHint": idempotent,
            "openWorldHint": open_world,
        },
    }


TOOLS: list[dict[str, Any]] = [
    _tool_spec(
        "mp_qa_preflight",
        "Diagnostic preflight and parity manifest",
        "Diagnostic tool: inspect git HEAD, RimWorld version, .NET SDK, active ModsConfig.xml, local-vs-Workshop mod sources, 1.7 DLL SHA-256 hashes, running RimWorld/GABS processes, and compute parityDigest. Read-only; run only if peers fail to connect or desync (do not gate game launch on it).",
        {
            "repoDir": {"type": "string"},
            "rimworldDir": {"type": "string"},
            "workshopDir": {"type": "string"},
            "modsConfigPath": {"type": "string"},
            "version": {"type": "string", "default": "1.7"},
        },
        read_only=True,
        idempotent=True,
    ),
    _tool_spec(
        "mp_qa_compare_manifests",
        "Compare Host and Client diagnostic manifests",
        "Diagnostic tool: compare two mp_qa_preflight results (host and client) for RimWorld version, active mod list/order, local-vs-Workshop source parity, and DLL hash parity when peers fail to connect or desync. Read-only.",
        {
            "host": {"type": "object"},
            "client": {"type": "object"},
        },
        required=["host", "client"],
        read_only=True,
        idempotent=True,
    ),
    _tool_spec(
        "mp_qa_build",
        "Build Multiplayer and run Common tests",
        "Build Multiplayer (1.6 or 1.7), optional QaBridgeTools companion, and run Source/Tests using .NET 10. Refuses if RimWorld is running unless allowRunningGame=true. Supports clientRequestId idempotency.",
        {
            "repoDir": {"type": "string"},
            "version": {"type": "string", "enum": ["1.6", "1.7"], "default": "1.7"},
            "configuration": {"type": "string", "enum": ["Debug", "Release"], "default": "Release"},
            "includeQaBridge": {"type": "boolean", "default": True},
            "runTests": {"type": "boolean", "default": True},
            "allowRunningGame": {"type": "boolean", "default": False},
            "clientRequestId": {"type": "string"},
        },
        read_only=False,
        destructive=False,
        idempotent=True,
    ),
    _tool_spec(
        "mp_qa_profile",
        "Prepare or clean up an isolated QA savedatafolder",
        "Create an isolated -savedatafolder profile (with clean ModsConfig.xml and copied Prefs.xml) without touching normal saves, or remove a previously created profile under mp-qa-profiles. Supports clientRequestId.",
        {
            "action": {"type": "string", "enum": ["prepare", "cleanup"]},
            "profileName": {"type": "string", "default": "mp-qa-host"},
            "activeMods": {"type": "array", "items": {"type": "string"}},
            "profileDir": {"type": "string"},
            "clientRequestId": {"type": "string"},
        },
        required=["action"],
        read_only=False,
        destructive=True,
        idempotent=True,
    ),
    _tool_spec(
        "mp_qa_scenario",
        "List or plan real gameplay QA scenarios",
        "List available real-gameplay scenarios (work/build, combat raid, async multi-map caravan, save/rejoin) or generate zero-polling mp_qa/* RimBridge step lists. The host drives all gameplay; the client peer only connects, sits passively, and returns status. Two-player scenarios default to Steam P2P (transport='steam'); solo scenarios default to local loopback ('direct').",
        {
            "action": {"type": "string", "enum": ["list", "plan"]},
            "name": {"type": "string"},
            "transport": {"type": "string", "enum": ["steam", "direct"]},
            "hostSteamId": {"type": "string"},
            "bindAddress": {"type": "string", "default": "127.0.0.1"},
            "connectAddress": {"type": "string"},
            "port": {"type": "integer", "default": 30502},
            "hostUsername": {"type": "string", "default": "MpQaHost"},
            "clientUsername": {"type": "string", "default": "MpQaClient"},
            "saveName": {"type": "string", "default": "MpQaVerify01"},
        },
        required=["action"],
        read_only=True,
        idempotent=True,
    ),
    _tool_spec(
        "mp_qa_compare_peers",
        "Compare Host and Client live status snapshots",
        "Compare two mp_qa/status snapshots across protocolVersion, assemblyMvid, desynced flag, worldTicks, mapClocks, zones, walls, and canonical stateDigest. Read-only.",
        {
            "hostStatus": {"type": "object"},
            "clientStatus": {"type": "object"},
            "maxTickSkew": {"type": "integer", "default": 0},
        },
        required=["hostStatus", "clientStatus"],
        read_only=True,
        idempotent=True,
    ),
    _tool_spec(
        "mp_qa_analyze_logs",
        "Analyze RimWorld Player.log for desyncs and errors",
        "Stream-scan Player.log (or provided logText) in a single pass for desyncs, mod mismatches, disconnect cursor errors, Harmony errors, exceptions, and fatal crashes. Returns deduplicated counts and samples. Read-only.",
        {
            "logPath": {"type": "string"},
            "logText": {"type": "string"},
            "maxSamplesPerCategory": {"type": "integer", "default": 5},
        },
        read_only=True,
        idempotent=True,
    ),
    _tool_spec(
        "mp_qa_handoff",
        "Create or validate a passive remote peer QA handoff",
        "Build a lightweight delegate prompt + JSON packet for a passive remote client peer (launches RimWorld, joins over Steam P2P or direct loopback, sits idle while the host drives all gameplay, and returns status/logs) or validate the peer's returned JSON report.",
        {
            "action": {"type": "string", "enum": ["create", "validate"]},
            "commit": {"type": "string"},
            "hostSteamId": {"type": "string"},
            "hostAddress": {"type": "string"},
            "port": {"type": "integer", "default": 30502},
            "scenario": {"type": "string", "default": "colony_work_and_build"},
            "parityDigest": {"type": "string"},
            "username": {"type": "string", "default": "MpQaClient"},
            "expectedAssertions": {"type": "array", "items": {"type": "string"}},
            "report": {"type": "object"},
            "expectedCommit": {"type": "string"},
            "clientRequestId": {"type": "string"},
        },
        required=["action"],
        read_only=True,
        idempotent=True,
    ),
]


class MpQaMcpServer:
    def __init__(self, default_repo_dir: Path | None = None) -> None:
        self.default_repo_dir = (default_repo_dir or Path(__file__).resolve().parents[3]).resolve()
        self._idempotency_cache: dict[str, dict[str, Any]] = {}
        self._handlers: dict[str, Callable[[dict[str, Any]], dict[str, Any]]] = {
            "mp_qa_preflight": self._handle_preflight,
            "mp_qa_compare_manifests": self._handle_compare_manifests,
            "mp_qa_build": self._handle_build,
            "mp_qa_profile": self._handle_profile,
            "mp_qa_scenario": self._handle_scenario,
            "mp_qa_compare_peers": self._handle_compare_peers,
            "mp_qa_analyze_logs": self._handle_analyze_logs,
            "mp_qa_handoff": self._handle_handoff,
        }

    def call_tool(self, name: str, arguments: dict[str, Any] | None = None) -> dict[str, Any]:
        args = arguments or {}
        handler = self._handlers.get(name)
        if handler is None:
            return {
                "ok": False,
                "code": "unknown_tool",
                "data": {"tool": name},
                "next": "Call tools/list to inspect available mp_qa_* tools.",
            }

        req_id = args.get("clientRequestId")
        if isinstance(req_id, str) and req_id:
            cache_key = f"{name}:{req_id}"
            if cache_key in self._idempotency_cache:
                cached = dict(self._idempotency_cache[cache_key])
                cached["idempotentReplay"] = True
                return cached
            result = handler(args)
            self._idempotency_cache[cache_key] = result
            return result

        return handler(args)

    def handle_rpc(self, msg: dict[str, Any]) -> dict[str, Any] | None:
        method = msg.get("method")
        msg_id = msg.get("id")
        params = msg.get("params") or {}

        # Notifications have no id and require no response.
        if msg_id is None:
            return None

        try:
            if method == "initialize":
                return self._rpc_ok(
                    msg_id,
                    {
                        "protocolVersion": PROTOCOL_VERSION,
                        "capabilities": {"tools": {"listChanged": False}},
                        "serverInfo": SERVER_INFO,
                    },
                )
            if method == "ping":
                return self._rpc_ok(msg_id, {})
            if method == "tools/list":
                return self._rpc_ok(msg_id, {"tools": TOOLS})
            if method == "tools/call":
                tool_name = params.get("name", "")
                tool_args = params.get("arguments") or {}
                res = self.call_tool(tool_name, tool_args)
                return self._rpc_ok(
                    msg_id,
                    {
                        "content": [{"type": "text", "text": json.dumps(res, separators=(",", ":"))}],
                        "structuredContent": res,
                        "isError": False,
                    },
                )
            return self._rpc_err(msg_id, -32601, f"Method not found: {method}")
        except Exception as exc:
            return self._rpc_err(msg_id, -32603, f"Internal error: {exc}")

    @staticmethod
    def _rpc_ok(msg_id: Any, result: Any) -> dict[str, Any]:
        return {"jsonrpc": "2.0", "id": msg_id, "result": result}

    @staticmethod
    def _rpc_err(msg_id: Any, code: int, message: str) -> dict[str, Any]:
        return {"jsonrpc": "2.0", "id": msg_id, "error": {"code": code, "message": message}}

    def _repo(self, args: dict[str, Any]) -> Path:
        raw = args.get("repoDir")
        return Path(raw).resolve() if raw else self.default_repo_dir

    def _handle_preflight(self, args: dict[str, Any]) -> dict[str, Any]:
        return preflight.run_preflight(
            repo_dir=self._repo(args),
            rimworld_dir=Path(args["rimworldDir"]) if args.get("rimworldDir") else None,
            workshop_dir=Path(args["workshopDir"]) if args.get("workshopDir") else None,
            mods_config_path=Path(args["modsConfigPath"]) if args.get("modsConfigPath") else None,
            version=str(args.get("version", "1.7")),
        )

    def _handle_compare_manifests(self, args: dict[str, Any]) -> dict[str, Any]:
        return preflight.compare_manifests(args["host"], args["client"])

    def _handle_build(self, args: dict[str, Any]) -> dict[str, Any]:
        return builder.build_multiplayer(
            repo_dir=self._repo(args),
            version=str(args.get("version", "1.7")),
            configuration=str(args.get("configuration", "Release")),
            include_qa_bridge=bool(args.get("includeQaBridge", True)),
            run_tests=bool(args.get("runTests", True)),
            allow_running_game=bool(args.get("allowRunningGame", False)),
        )

    def _handle_profile(self, args: dict[str, Any]) -> dict[str, Any]:
        action = args.get("action")
        if action == "prepare":
            return profiles.prepare_profile(
                profile_name=str(args.get("profileName", "mp-qa-host")),
                active_mods=args.get("activeMods"),
            )
        if action == "cleanup":
            raw = args.get("profileDir")
            if not raw:
                return {"ok": False, "code": "missing_profile_dir", "data": {}, "next": "Pass profileDir for cleanup."}
            return profiles.cleanup_profile(Path(raw))
        return {"ok": False, "code": "invalid_action", "data": {}, "next": "Use action='prepare' or 'cleanup'."}

    def _handle_scenario(self, args: dict[str, Any]) -> dict[str, Any]:
        action = args.get("action")
        if action == "list":
            return scenarios.list_scenarios()
        if action == "plan":
            return scenarios.plan_scenario(
                name=str(args.get("name", "")),
                transport=str(args["transport"]) if args.get("transport") else None,
                host_steam_id=str(args["hostSteamId"]) if args.get("hostSteamId") else None,
                bind_address=str(args.get("bindAddress", "127.0.0.1")),
                connect_address=str(args["connectAddress"]) if args.get("connectAddress") else None,
                port=int(args.get("port", 30502)),
                host_username=str(args.get("hostUsername", "MpQaHost")),
                client_username=str(args.get("clientUsername", "MpQaClient")),
                save_name=str(args.get("saveName", "MpQaVerify01")),
            )
        return {"ok": False, "code": "invalid_action", "data": {}, "next": "Use action='list' or 'plan'."}

    def _handle_compare_peers(self, args: dict[str, Any]) -> dict[str, Any]:
        return peers.compare_peers(
            args["hostStatus"],
            args["clientStatus"],
            max_tick_skew=int(args.get("maxTickSkew", 0)),
        )

    def _handle_analyze_logs(self, args: dict[str, Any]) -> dict[str, Any]:
        max_samples = int(args.get("maxSamplesPerCategory", 5))
        if args.get("logText") is not None:
            return logs.analyze_log_text(str(args["logText"]), max_samples_per_category=max_samples)
        log_path = Path(args["logPath"]) if args.get("logPath") else None
        return logs.analyze_log_file(log_path=log_path, max_samples_per_category=max_samples)

    def _handle_handoff(self, args: dict[str, Any]) -> dict[str, Any]:
        action = args.get("action")
        if action == "create":
            return peers.create_handoff_packet(
                commit=str(args.get("commit", "")),
                host_steam_id=str(args.get("hostSteamId", "")),
                host_address=str(args.get("hostAddress", "")),
                port=int(args.get("port", 30502)),
                scenario=str(args.get("scenario", "colony_work_and_build")),
                parity_digest=str(args.get("parityDigest", "")),
                username=str(args.get("username", "MpQaClient")),
                expected_assertions=args.get("expectedAssertions"),
            )
        if action == "validate":
            report = args.get("report")
            if not isinstance(report, dict):
                return {"ok": False, "code": "missing_report", "data": {}, "next": "Pass report object for validate."}
            return peers.validate_peer_report(report, expected_commit=args.get("expectedCommit"))
        return {"ok": False, "code": "invalid_action", "data": {}, "next": "Use action='create' or 'validate'."}


def serve_stdio(
    server: MpQaMcpServer | None = None,
    stdin: TextIO | None = None,
    stdout: TextIO | None = None,
) -> None:
    srv = server or MpQaMcpServer()
    inp = stdin or sys.stdin
    out = stdout or sys.stdout

    for raw_line in inp:
        line = raw_line.strip()
        if not line:
            continue
        try:
            msg = json.loads(line)
        except json.JSONDecodeError as exc:
            resp = MpQaMcpServer._rpc_err(None, -32700, f"Parse error: {exc}")
            out.write(json.dumps(resp, separators=(",", ":")) + "\n")
            out.flush()
            continue

        resp = srv.handle_rpc(msg)
        if resp is not None:
            out.write(json.dumps(resp, separators=(",", ":")) + "\n")
            out.flush()
