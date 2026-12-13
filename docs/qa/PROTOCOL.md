# Multiplayer QA Protocol

Fast, repeatable, real-gameplay QA for RimWorld 1.7 Multiplayer — solo or two-machine (host + client).

New to this stack? Start with [`INSTALL.md`](INSTALL.md) and [`HOW-TO.md`](HOW-TO.md).

## Architecture

| Layer | Path | Role |
|---|---|---|
| In-game harness | `Source/Client/Debug/MpQaHarness.cs` | Native synced gameplay actions (work, build, raid, headless caravan, settle, save/reload) + canonical `stateDigest`. Zero wire-protocol changes. |
| RimBridge companion | `Source/QaBridgeTools/` → `1.7/BridgeTools/MultiplayerQa/` | Auto-loaded by RimBridgeServer. Exposes `mp_qa/*` tools with **server-wait** (`mp_qa/wait_until`, `waitReadyMs`, `waitPlayingMs`) so agents never poll in a loop. |
| Repo MCP server | `tools/mp-qa-mcp/server.py` | Zero-dependency Python 3 stdio MCP server: build/test, isolated `-savedatafolder` profiles, real gameplay scenario plans, passive peer handoffs, peer snapshot diff, streaming `Player.log` analysis, and on-demand preflight diagnostics. |

## Registering `mp-qa-mcp`

Register as a project-local stdio MCP server (no packages to install):

```json
{
  "mp-qa": {
    "command": "python",
    "args": ["<abs-path-to-repo>/tools/mp-qa-mcp/server.py"]
  }
}
```

In T3 Code, add it via `t3_mcp_server_update` on both host and client machines.

## The Five-Step Loop

For two-machine QA:
- **Launch and connect first.** Do not gate game launch on `mp_qa_preflight` or `mp_qa_compare_manifests`. If the client connects cleanly, proceed; only run preflight/manifest comparison as a diagnostic if joining fails or desyncs.
- **Host drives everything; client sits passively.** The host agent drives all gameplay (`mp_qa/action`, pawns, speeds, raids, caravans). The client peer only launches RimWorld, joins over Steam, sits idle, and returns its `mp_qa/status` + `Player.log` report.
- **Steam P2P for gameplay.** Tailscale / T3 Code is only for low-level handoff and returning reports — never route gameplay over Tailscale, open tunnels, or transfer binaries over Tailscale.

1. **Build & stage isolated profiles (`mp_qa_build` + `mp_qa_profile`)**
   - Pull the same git commit and run `mp_qa_build` locally if needed (close RimWorld first).
   - Prepare isolated `-savedatafolder` profiles under `%TEMP%\mp-qa-profiles\<name>`.
2. **Open RimWorld first (with Steam running)**
   - Launch RimWorld on the host with `-savedatafolder=<profileDir>` and attach GABS via `games_connect`.
3. **Connect through Steam (`mp_qa/host` → `mp_qa/join`)**
   - Host runs `mp_qa/quicktest` and `mp_qa/host(steam=true, autoAcceptSteam=true, waitReadyMs=20000)` and reads `status.steamId`.
   - Send the passive client handoff (`mp_qa_handoff(action="create", hostSteamId="<hostSteamId>", ...)`, `docs/qa/templates/peer-handoff.md`) over T3/Tailscale. Client launches RimWorld, joins via `mp_qa/join(steamId="<hostSteamId>", waitPlayingMs=30000)`, and sits idle.
   - **Only if joining fails:** run `mp_qa_preflight(modsConfigPath=<profile>/Config/ModsConfig.xml)` on both machines and compare with `mp_qa_compare_manifests` to diagnose the connection error.
   - *(Solo/local loopback tests still use `steam=false` on `127.0.0.1`.)*
4. **Host drives the QA scenario (`mp_qa_scenario` + GABS `mp_qa/*`)**
   - Pick a real scenario (`solo_smoke`, `colony_work_and_build`, `combat_raid`, `two_player_async_caravan`, `save_rejoin_parity`).
   - Host drives all `hostSteps` with `mp_qa/action` and **server-wait** (`mp_qa/wait_until`) and captures final `mp_qa/status`. Client does not run gameplay actions.
5. **Report over T3 / Tailscale & clean up (`mp_qa_compare_peers` + `mp_qa_analyze_logs` + `mp_qa_profile` cleanup)**
   - Client captures `mp_qa/status`, leaves (`mp_qa/leave`), scans its `Player.log`, cleans up its profile, and returns one JSON report over T3/Tailscale.
   - Host compares peer `stateDigest` (`inSync: true`, `desynced: false`) and checks both `Player.log` files (`clean: true`). Record evidence using `docs/qa/templates/qa-report.md`.
