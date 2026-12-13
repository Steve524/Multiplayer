# Multiplayer QA How-To Guide

Practical guide for **humans** and **LLMs** to run real, synced RimWorld Multiplayer gameplay tests — fast, repeatable, and without touching your normal saves.

Haven't installed the tools yet? Start with [`INSTALL.md`](INSTALL.md). For the terse agent checklist, see [`PROTOCOL.md`](PROTOCOL.md) and [`skills/mp-qa/SKILL.md`](../../skills/mp-qa/SKILL.md).

## Copy-Paste Prompts for Your LLM

- **Solo smoke test (1 machine):**
  > Use `mp-qa` to build 1.7 and run the `solo_smoke` scenario, then report `stateDigest` and `Player.log` status.
- **Two-machine real gameplay test (Host + Client):**
  > Use `mp-qa` to run `colony_work_and_build` (or `combat_raid` / `two_player_async_caravan` / `save_rejoin_parity`) with my linked client machine `<client-env>`. Verify manifest parity before launching, send one single-shot handoff, compare peer `stateDigest`, check both `Player.log` files, and clean up the isolated profiles.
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
   - Refuses automatically if `RimWorld.exe` (1.7) or `RimWorldWin64.exe` (1.6) is running and locking DLLs.
2. **Prepare isolated profile:** Call `mp_qa_profile(action="prepare", profileName="mp-qa-host")`.
   - Creates `%TEMP%\mp-qa-profiles\mp-qa-host` with a clean `ModsConfig.xml` (`brrainz.harmony`, `ludeon.rimworld`, `rwmt.multiplayer`, `brrainz.rimbridgeserver`). Your normal saves and mod list are never modified.
3. **Preflight check:** Call `mp_qa_preflight(modsConfigPath="<profile>/Config/ModsConfig.xml")`.
   - Confirms RimWorld version, DLL SHA-256 hashes, and warns on local+Workshop duplicates.
4. **Launch & drive gameplay:**
   - Start RimWorld with the `launchArgs` returned by `mp_qa_profile` (`RimWorld.exe -savedatafolder=<profileDir>` on 1.7, or a GABS profile configured with that launch arg), then attach GABS with `games_connect`.
   - Call `mp_qa_scenario(action="plan", name="solo_smoke")` to get the exact ordered `mp_qa/*` tool calls.
   - Execute each step via GABS `games_call_tool`. Calls like `mp_qa/quicktest`, `mp_qa/host`, and `mp_qa/wait_until` block inside RimWorld until ready.
5. **Verify & clean up:**
   - Stop RimWorld, call `mp_qa_analyze_logs` (`clean: true` required), and remove the temp profile with `mp_qa_profile(action="cleanup", profileDir="<profileDir>")`.

## Walkthrough: Two-Machine QA (Host + Client)

1. **Same commit & build on both peers:** Run `mp_qa_build` on both host and client (or copy the verified `1.7` DLLs).
2. **Stage isolated profiles on both peers:** Run `mp_qa_profile(action="prepare", ...)` with the exact same `activeMods` list.
3. **Parity gate before launch:**
   - Run `mp_qa_preflight(modsConfigPath="<profile>/Config/ModsConfig.xml")` on host and client.
   - Compare with `mp_qa_compare_manifests(host=..., client=...)`.
   - Only launch RimWorld when `compatible: true` (matching `parityDigest`).
4. **Plan & host:**
   - Call `mp_qa_scenario(action="plan", name="<scenario>", bindAddress="0.0.0.0", connectAddress="<host-lan-or-tailscale-ip>", port=30502)`.
   - Notice `bindAddress` (`0.0.0.0`) and `connectAddress` (your host's LAN/Tailscale IP) are separate so the client connects cleanly without a separate relay script.
   - Launch host RimWorld and run `mp_qa/quicktest` + `mp_qa/host(waitReadyMs=20000)`.
5. **Single-shot peer handoff:**
   - Call `mp_qa_handoff(action="create", commit="<sha>", hostAddress="<host-ip>", port=30502, scenario="<scenario>", parityDigest="<digest>")`.
   - Send the returned `delegatePrompt` in **one** delegate call to the client machine. The client runs preflight → joins → executes its scenario steps → captures final `mp_qa/status` → leaves → scans `Player.log` → cleans up → returns **one** JSON report.
6. **Verify parity & logs:**
   - Validate the peer report with `mp_qa_handoff(action="validate", report=..., expectedCommit="<sha>")`.
   - Compare final snapshots with `mp_qa_compare_peers(hostStatus=..., clientStatus=...)` — require `inSync: true` (matching `stateDigest`, `desynced: false`).
   - Run `mp_qa_analyze_logs` on host `Player.log` (`clean: true`).
   - Clean up host profile via `mp_qa_profile(action="cleanup", ...)` and summarize with [`templates/qa-report.md`](templates/qa-report.md).

## Custom Actions & Server-Wait Conditions

You can compose custom tests beyond the 5 built-in scenarios using `mp_qa/action` and `mp_qa/wait_until` through GABS:

- **`mp_qa/action` actions:** `set_speed` (`Paused`/`Normal`/`Fast`/`Superfast`/`Ultrafast`/`Hyperspeed`, optional `mapId`), `unforbid_supplies`, `place_stockpile`, `place_blueprint`, `draft_toggle`, `trigger_raid`, `caravan_start`, `caravan_dispatch`, `caravan_settle`, `save`, `load_replay`.
- **`mp_qa/wait_until` conditions:** `main_menu`, `playing_map`, `host_ready`, `players_playing`, `ticks_advanced` (pass `deltaTicks` for relative ticks), `all_paused`, `walls_built`, `caravan_session_open`, `caravan_active`, `caravan_arrived`, `map_count_reached`, `hostiles_present`, `desynced`.

## Troubleshooting

- **`NoMatchAsSets` on join:** Run `mp_qa_compare_manifests`. The most common cause is one peer loading Harmony, Multiplayer, or another shared mod from `Mods\` (local) while the other loads it from Steam Workshop.
- **Build fails with file-lock error:** RimWorld is still open. Close RimWorld before running `mp_qa_build`.
- **`QaBridgeTools` cannot find `RimBridgeServer.Sdk.dll`:** Set `$env:RIMWORLD_DIR` or pass `-p:RimBridgeSdkPath=<path-to-RimBridgeServer.Sdk.dll>`.
- **Client times out connecting over LAN/Tailscale:** Ensure the host used `bindAddress="0.0.0.0"` (or its LAN/Tailscale IP, not `127.0.0.1`) and UDP port `30502` is allowed through the host firewall.
