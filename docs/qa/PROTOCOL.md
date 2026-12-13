# Multiplayer QA Protocol

Fast, repeatable, real-gameplay QA for RimWorld 1.7 Multiplayer — solo or two-machine (host + client).

New to this stack? Start with [`INSTALL.md`](INSTALL.md) and [`HOW-TO.md`](HOW-TO.md).

## Architecture

| Layer | Path | Role |
|---|---|---|
| In-game harness | `Source/Client/Debug/MpQaHarness.cs` | Native synced gameplay actions (work, build, raid, headless caravan, settle, save/reload) + canonical `stateDigest`. Zero wire-protocol changes. |
| RimBridge companion | `Source/QaBridgeTools/` → `1.7/BridgeTools/MultiplayerQa/` | Auto-loaded by RimBridgeServer. Exposes `mp_qa/*` tools with **server-wait** (`mp_qa/wait_until`, `waitReadyMs`, `waitPlayingMs`) so agents never poll in a loop. |
| Repo MCP server | `tools/mp-qa-mcp/server.py` | Zero-dependency Python 3 stdio MCP server: preflight parity, build/test, isolated `-savedatafolder` profiles, real gameplay scenario plans, peer snapshot diff, streaming `Player.log` analysis, and single-shot peer handoffs. |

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

For two-machine QA, **Tailscale / T3 Code is only for agent coordination (Step 1) and reporting logs/digests (Step 5)**. RimWorld gameplay connects directly through **Steam P2P** — never route gameplay over Tailscale, open tunnels, or transfer binaries over Tailscale.

1. **Sync up over T3 / Tailscale (`mp_qa_build` + `mp_qa_profile` + `mp_qa_preflight` → `mp_qa_compare_manifests`)**
   - Both machines pull the same git commit and run `mp_qa_build` locally (close RimWorld first).
   - Prepare isolated `-savedatafolder` profiles under `%TEMP%\mp-qa-profiles\<name>` with the exact same `activeMods`.
   - Run `mp_qa_preflight(modsConfigPath=<profile>/Config/ModsConfig.xml)` on both machines and compare with `mp_qa_compare_manifests`. Proceed only when `compatible: true` (matching `parityDigest`).
2. **Open RimWorld (with Steam running)**
   - Launch RimWorld on each machine with the returned `launchArgs` (`RimWorldWin64.exe -savedatafolder=<profileDir>`) and attach GABS via `games_connect`.
3. **Connect through Steam (`mp_qa/host` → `mp_qa/join`)**
   - Host runs `mp_qa/quicktest` and `mp_qa/host(steam=true, autoAcceptSteam=true, waitReadyMs=20000)` and reads `status.steamId`.
   - Send **one** `mp_qa_handoff(action="create", hostSteamId="<hostSteamId>", ...)` packet over T3/Tailscale (`docs/qa/templates/peer-handoff.md`). Client joins via `mp_qa/join(steamId="<hostSteamId>", waitPlayingMs=30000)`.
   - *(Solo/local loopback tests still use `steam=false` on `127.0.0.1`.)*
4. **Run the QA scenario (`mp_qa_scenario` + GABS `mp_qa/*`)**
   - Pick a real scenario (`solo_smoke`, `colony_work_and_build`, `combat_raid`, `two_player_async_caravan`, `save_rejoin_parity`).
   - Drive actions with `mp_qa/action` and **server-wait** (`mp_qa/wait_until`). Capture final `mp_qa/status` on both peers.
5. **Report over T3 / Tailscale & clean up (`mp_qa_compare_peers` + `mp_qa_analyze_logs` + `mp_qa_profile` cleanup)**
   - Client leaves (`mp_qa/leave`), scans its `Player.log`, cleans up its profile, and returns one JSON report over T3/Tailscale.
   - Host compares peer `stateDigest` (`inSync: true`, `desynced: false`) and checks both `Player.log` files (`clean: true`). Record evidence using `docs/qa/templates/qa-report.md`.
