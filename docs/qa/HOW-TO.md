# Multiplayer QA How-To Guide

Practical guide for **humans** and **LLMs** to run real, synced RimWorld Multiplayer gameplay tests — fast, repeatable, and without touching your normal saves.

Haven't installed the tools yet? Start with [`INSTALL.md`](INSTALL.md). For the terse agent checklist, see [`PROTOCOL.md`](PROTOCOL.md) and [`skills/mp-qa/SKILL.md`](../../skills/mp-qa/SKILL.md).

## Copy-Paste Prompts for Your LLM

- **Solo smoke test (1 machine):**
  > Use `mp-qa` to build 1.7 and run the `solo_smoke` scenario, then report `stateDigest` and `Player.log` status.
- **Two-machine real gameplay test (Host + Client):**
  > Use `mp-qa` to run `colony_work_and_build` (or `combat_raid` / `two_player_async_caravan` / `save_rejoin_parity`) with my linked client machine `<client-env>`. Launch and connect over Steam first (only run preflight if joining fails), keep the client peer passive while you drive all gameplay on host, then compare peer `stateDigest`, check both `Player.log` files, and clean up the isolated profiles.
- **Check why a join failed or desynced:**
  > Run `mp_qa_preflight` on both machines, compare them with `mp_qa_compare_manifests`, and scan both `Player.log` files with `mp_qa_analyze_logs`.

## Built-In Real Gameplay Scenarios

Every scenario drives **real native synced Multiplayer commands** (no mocked sync, no wire-protocol hacks) and uses server-side waiting (`mp_qa/wait_until`) so agents never burn turns polling.

| Scenario | Peers | Async Time | Dev Mode | Real Gameplay Exercised |
|---|---:|---|---|---|
| `solo_smoke` | 1 | Off | On | Dev Quicktest → host → unforbid supplies, place stockpile & wood walls, colonists build wall, draft/undraft → pause → native save → leave → reload replay |
| `colony_work_and_build` | 2 | Off | Off | Real colony hauling, stockpile & wall construction, draft/undraft sync across both peers |
| `combat_raid` | 2 | Off | On | Synced enemy raid via `DebugSync`, colonist drafting, live combat simulation across both peers |
| `two_player_async_caravan` | 2 | On | On | Headless `CaravanFormingSession` dispatch (no mouse clicks) → caravan travels & arrives → settle map 1 → independent map 0 / map 1 async speeds |
| `save_rejoin_parity` | 2 | On | On | Advance ticks → pause all clocks → native save → client leave & rejoin → identical `stateDigest` check |

## Walkthrough: Solo QA (1 Machine)

1. **Build & test:** Call `mp_qa_build(version="1.7", configuration="Release", includeQaBridge=true, runTests=true)`.
   - Refuses automatically if `RimWorldWin64.exe` is running and locking DLLs.
2. **Prepare isolated profile:** Call `mp_qa_profile(action="prepare", profileName="mp-qa-host")`.
   - Creates `%TEMP%\mp-qa-profiles\mp-qa-host` with a clean `ModsConfig.xml` (`brrainz.harmony`, `ludeon.rimworld`, `rwmt.multiplayer`, `brrainz.rimbridgeserver`). Your normal saves and mod list are never modified.
3. **Launch & drive gameplay:**
   - Start RimWorld with the `launchArgs` returned by `mp_qa_profile` (`RimWorldWin64.exe -savedatafolder=<profileDir>`, or a GABS profile configured with that launch arg), then attach GABS with `games_connect`.
   - Call `mp_qa_scenario(action="plan", name="solo_smoke")` to get the exact ordered `mp_qa/*` tool calls.
   - Execute each step via GABS `games_call_tool`. Calls like `mp_qa/quicktest`, `mp_qa/host`, and `mp_qa/wait_until` block inside RimWorld until ready.
4. **Verify & clean up:**
   - Stop RimWorld, call `mp_qa_analyze_logs` (`clean: true` required), and remove the temp profile with `mp_qa_profile(action="cleanup", profileDir="<profileDir>")`.

## Walkthrough: Two-Machine QA (Host + Client)

> **Launch first, host drives:** Start RimWorld and connect over Steam first — do **not** block on `mp_qa_preflight` / `mp_qa_compare_manifests` before launching (only run them if the client fails to connect or desyncs). The host drives all gameplay; the client peer only launches, joins, sits idle, and reports back. RimWorld connects directly through **Steam P2P** — never route gameplay, tunnels, or binaries over Tailscale.

1. **Build & stage isolated profiles:**
   - Pull the same git commit and run `mp_qa_build` locally if needed.
   - Stage an isolated profile (`mp_qa_profile(action="prepare", ...)`).
2. **Launch host RimWorld first (with Steam running):**
   - Launch host RimWorld with `-savedatafolder=<profileDir>` and attach GABS (`games_connect`).
3. **Host & connect passive client through Steam:**
   - Run `mp_qa/quicktest` and `mp_qa/host(steam=true, autoAcceptSteam=true, waitReadyMs=20000)`.
   - Read the host's 64-bit Steam ID from `status.steamId`.
   - Call `mp_qa_scenario(action="plan", name="<scenario>", hostSteamId="<hostSteamId>")` (two-player scenarios default to `transport="steam"`).
   - Call `mp_qa_handoff(action="create", commit="<sha>", hostSteamId="<hostSteamId>", scenario="<scenario>")` and send the returned `delegatePrompt` to the client machine.
   - The client launches RimWorld (with Steam running), joins via `mp_qa/join(steamId="<hostSteamId>", waitPlayingMs=30000)`, and sits passively.
   - **Only if joining fails:** run `mp_qa_preflight(modsConfigPath="<profile>/Config/ModsConfig.xml")` on both machines and compare with `mp_qa_compare_manifests(host=..., client=...)` to diagnose why.
4. **Host drives the QA scenario:**
   - Host executes all `hostSteps` via `mp_qa/action` and `mp_qa/wait_until`, then captures final `mp_qa/status`. The client peer never calls `mp_qa/action` or controls pawns.
5. **Collect client report over T3 / Tailscale & clean up:**
   - Client captures final `mp_qa/status`, leaves (`mp_qa/leave`), scans `Player.log` (`mp_qa_analyze_logs`), cleans up its profile, and returns its JSON report over T3/Tailscale.
   - Host validates the report with `mp_qa_handoff(action="validate", report=..., expectedCommit="<sha>")`, compares snapshots with `mp_qa_compare_peers` (`inSync: true`), runs `mp_qa_analyze_logs` on host `Player.log` (`clean: true`), cleans up its profile, and summarizes with [`templates/qa-report.md`](templates/qa-report.md).

## Custom Actions & Server-Wait Conditions

You can compose custom tests beyond the 5 built-in scenarios using `mp_qa/action` and `mp_qa/wait_until` through GABS:

- **`mp_qa/action` actions:** `set_speed` (`Paused`/`Normal`/`Fast`/`Superfast`/`Ultrafast`/`Hyperspeed`, optional `mapId`), `unforbid_supplies`, `place_stockpile`, `place_blueprint`, `draft_toggle`, `trigger_raid`, `caravan_start`, `caravan_dispatch`, `caravan_settle`, `save`, `load_replay`.
- **`mp_qa/wait_until` conditions:** `main_menu`, `playing_map`, `host_ready`, `players_playing`, `ticks_advanced` (pass `deltaTicks` for relative ticks), `all_paused`, `walls_built`, `caravan_session_open`, `caravan_active`, `caravan_arrived`, `map_count_reached`, `hostiles_present`, `desynced`.
- **`mp_qa/mouse` steps:** `move X Y; down; move X Y; up`, one per frame, for drag and drop and held-button painting (ritual roles, schedule hours) that `rimworld/click_ui_point` can't reach. The real mouse stays free.

## Troubleshooting

- **`NoMatchAsSets` on join:** Run `mp_qa_compare_manifests`. The most common cause is one peer loading Harmony, Multiplayer, or another shared mod from `Mods\` (local) while the other loads it from Steam Workshop.
- **Build fails with file-lock error:** RimWorld is still open. Close RimWorld before running `mp_qa_build`.
- **`QaBridgeTools` cannot find `RimBridgeServer.Sdk.dll`:** Set `$env:RIMWORLD_DIR` or pass `-p:RimBridgeSdkPath=<path-to-RimBridgeServer.Sdk.dll>`.
- **Steam host/join fails with `steam_not_initialized`:** Make sure the Steam client is running and signed in on both host and client before launching RimWorld.
- **Client join hangs waiting for approval:** Pass `autoAcceptSteam=true` to `mp_qa/host` (on by default) so the host accepts the Steam P2P session automatically.
