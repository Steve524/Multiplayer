---
name: mp-qa
description: Drive fast, real-gameplay RimWorld Multiplayer QA (solo or two-machine host/client). Use when running live Multiplayer tests, handing off passive client startup/reporting to a remote peer, diagnosing failed joins, or analyzing Player.log for desyncs.
---

# Multiplayer QA

Drive real synced RimWorld gameplay (hauling, building, combat, headless caravans, async multi-map, save/rejoin) with **launch-first** connection, **server-wait** execution, and a **passive** remote client peer.

Reference and templates: [`INSTALL.md`](../../docs/qa/INSTALL.md), [`HOW-TO.md`](../../docs/qa/HOW-TO.md), [`PROTOCOL.md`](../../docs/qa/PROTOCOL.md), [`peer-handoff.md`](../../docs/qa/templates/peer-handoff.md), [`qa-report.md`](../../docs/qa/templates/qa-report.md).

## Core Rules

- **Launch and connect FIRST.** Do **not** run `mp_qa_preflight` / `mp_qa_compare_manifests` or stop for Harmony/mod-source/DLL differences before launching RimWorld. Multiplayer has its own connection check — if the client connects and reaches `Playing`, proceed. Only run `mp_qa_preflight` and `mp_qa_compare_manifests` as diagnostics **if the client cannot connect** or desyncs.
- **Host drives everything; client sits passively.** The initiating host agent drives 100% of gameplay (`mp_qa/action`, pawns, speeds, blueprints, raids, caravans). The second PC's LLM is only for low-level handoff: start RimWorld, join over Steam, sit idle while the host runs the test, and send back `mp_qa/status` + `Player.log` analysis.
- **Steam P2P for gameplay.** Tailscale / T3 Code is only for low-level peer handoff and returning reports — never route gameplay over Tailscale, open tunnels, or transfer binaries over Tailscale.

## Steps

1. **Build and prepare isolated profiles.**
   - Pull the same git commit and run `mp_qa_build(version="1.7", configuration="Release", includeQaBridge=true, runTests=true)` locally if needed.
   - Stage isolated profiles with `mp_qa_profile(action="prepare", ...)` so normal saves remain untouched.
2. **Launch RimWorld first (with Steam running).**
   - Launch RimWorld on host with `-savedatafolder=<profile>` and attach GABS (`games_connect`).
3. **Host and connect through Steam.**
   - Host runs `mp_qa/quicktest` and `mp_qa/host(steam=true, autoAcceptSteam=true, waitReadyMs=20000)`, then reads `status.steamId`.
   - Generate the passive client brief with `mp_qa_handoff(action="create", hostSteamId=<hostSteamId>, ...)` and send it to the client peer. The client launches RimWorld, attaches GABS, joins via `mp_qa/join(steamId=<hostSteamId>, waitPlayingMs=30000)`, and sits idle.
   - **Only if joining fails:** run `mp_qa_preflight(modsConfigPath=<profile>/Config/ModsConfig.xml)` on both machines and compare with `mp_qa_compare_manifests` to diagnose why.
   - *(Solo/local loopback tests use `steam=false` on `127.0.0.1`.)*
4. **Host drives the real gameplay scenario.**
   - Call `mp_qa_scenario(action="plan", name=..., hostSteamId=...)` and drive all `hostSteps` through GABS `games_call_tool` using `mp_qa/action` and **server-wait** (`mp_qa/wait_until`). The client peer does not run gameplay actions.
   - *Done when:* all scenario gameplay assertions complete (e.g., wall built, raid fought, caravan settled on map 1, or rejoin finished) and final `mp_qa/status` is captured on host.
5. **Collect passive client report & clean up.**
   - Client captures `mp_qa/status`, leaves (`mp_qa/leave`), scans `Player.log`, cleans up its profile, and returns its JSON report; validate with `mp_qa_handoff(action="validate", ...)`.
   - Call `mp_qa_compare_peers` on host and client `mp_qa/status` snapshots (`inSync: true`, matching `stateDigest`, `desynced: false`) and `mp_qa_analyze_logs` on host `Player.log` (`clean: true`).
   - Leave on host (`mp_qa/leave`), stop RimWorld, and remove isolated profiles via `mp_qa_profile(action="cleanup", ...)`.
   - *Done when:* every peer reports `inSync: true`, `clean: true`, and zero leftover QA processes or temp profiles.
