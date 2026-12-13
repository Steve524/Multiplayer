---
name: mp-qa
description: Drive fast, real-gameplay RimWorld Multiplayer QA (solo or two-machine host/client). Use when running live Multiplayer tests, checking peer mod/DLL parity, delegating client QA to a remote peer machine, or analyzing Player.log for desyncs.
---

# Multiplayer QA

Drive real synced RimWorld gameplay (hauling, building, combat, headless caravans, async multi-map, save/rejoin) with **parity** gating, **server-wait** execution, and **single-shot** peer delegation.

Reference and templates: [`INSTALL.md`](../../docs/qa/INSTALL.md), [`HOW-TO.md`](../../docs/qa/HOW-TO.md), [`PROTOCOL.md`](../../docs/qa/PROTOCOL.md), [`peer-handoff.md`](../../docs/qa/templates/peer-handoff.md), [`qa-report.md`](../../docs/qa/templates/qa-report.md).

## Steps

For two-machine QA: **Tailscale / T3 Code is only for syncing up before launch (Step 1) and reporting logs/digests after QA (Step 5).** RimWorld connects directly through **Steam P2P** — never route gameplay over Tailscale, never open tunnels, and never transfer binaries over Tailscale.

1. **Sync up over T3 / Tailscale (build, profile, parity).**
   - Both machines pull the same git commit and run `mp_qa_build(version="1.7", configuration="Release", includeQaBridge=true, runTests=true)` locally.
   - Stage isolated profiles with `mp_qa_profile(action="prepare", ...)` using the exact same `activeMods`.
   - Run `mp_qa_preflight(modsConfigPath=<profile>/Config/ModsConfig.xml)` on each machine and compare with `mp_qa_compare_manifests`.
   - *Done when:* `compatible: true` (matching RimWorld version, active mod list/order, local-vs-Workshop mod sources, and 1.7 DLL hashes).
2. **Open RimWorld (with Steam running).**
   - Launch RimWorld on each machine with `-savedatafolder=<profile>` and attach GABS (`games_connect`).
3. **Connect through Steam.**
   - Host runs `mp_qa/quicktest` and `mp_qa/host(steam=true, autoAcceptSteam=true, waitReadyMs=20000)`, then reads `status.steamId`.
   - Generate one **single-shot** brief with `mp_qa_handoff(action="create", hostSteamId=<hostSteamId>, ...)` and send it to the client delegate once; client joins via `mp_qa/join(steamId=<hostSteamId>, waitPlayingMs=30000)`.
   - *(Solo/local loopback tests use `steam=false` on `127.0.0.1`.)*
4. **Execute a real gameplay scenario.**
   - Call `mp_qa_scenario(action="plan", name=..., hostSteamId=...)` and drive the steps through GABS `games_call_tool` using `mp_qa/action` and **server-wait** (`mp_qa/wait_until`).
   - *Done when:* all scenario gameplay assertions complete (e.g., wall built, raid fought, caravan settled on map 1, or rejoin finished) and final `mp_qa/status` is captured on every peer.
5. **Report over T3 / Tailscale & clean up.**
   - Client leaves (`mp_qa/leave`), scans `Player.log`, cleans up its profile, and returns its single JSON result; validate with `mp_qa_handoff(action="validate", ...)`.
   - Call `mp_qa_compare_peers` on host and client `mp_qa/status` snapshots (`inSync: true`, matching `stateDigest`, `desynced: false`) and `mp_qa_analyze_logs` on host `Player.log` (`clean: true`).
   - Leave on host (`mp_qa/leave`), stop RimWorld, and remove isolated profiles via `mp_qa_profile(action="cleanup", ...)`.
   - *Done when:* every peer reports `inSync: true`, `clean: true`, and zero leftover QA processes or temp profiles.
