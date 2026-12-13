---
name: mp-qa
description: Drive fast, real-gameplay RimWorld Multiplayer QA (solo or two-machine host/client). Use when running live Multiplayer tests, checking peer mod/DLL parity, delegating client QA to a remote peer machine, or analyzing Player.log for desyncs.
---

# Multiplayer QA

Drive real synced RimWorld gameplay (hauling, building, combat, headless caravans, async multi-map, save/rejoin) with **parity** gating, **server-wait** execution, and **single-shot** peer delegation.

Reference and templates: [`INSTALL.md`](../../docs/qa/INSTALL.md), [`HOW-TO.md`](../../docs/qa/HOW-TO.md), [`PROTOCOL.md`](../../docs/qa/PROTOCOL.md), [`peer-handoff.md`](../../docs/qa/templates/peer-handoff.md), [`qa-report.md`](../../docs/qa/templates/qa-report.md).

## Steps

1. **Build and test.** Call `mp_qa_build(version="1.7", configuration="Release", includeQaBridge=true, runTests=true)`.
   - *Done when:* exit code 0 across client 1.7, `QaBridgeTools`, and `Source/Tests`, with updated `dllManifest`.
2. **Stage isolated profiles.** Call `mp_qa_profile(action="prepare", ...)` for each instance so normal saves remain untouched and both peers share the exact same QA `ModsConfig.xml`.
   - *Done when:* each profile directory exists with its `Config/ModsConfig.xml`.
3. **Gate on parity.** Run `mp_qa_preflight(modsConfigPath=<profile>/Config/ModsConfig.xml)` on each machine and compare with `mp_qa_compare_manifests`.
   - *Done when:* `compatible: true` (matching RimWorld version, active mod list/order, local-vs-Workshop mod sources, and 1.7 DLL hashes). Launch RimWorld with `-savedatafolder=<profile>` only after parity passes.
4. **Execute a real gameplay scenario.** Call `mp_qa_scenario(action="plan", name=...)` and drive the steps through GABS `games_call_tool` using `mp_qa/*`.
   - Use **server-wait** (`mp_qa/host` with `waitReadyMs`, `mp_qa/join` with `waitPlayingMs`, and `mp_qa/wait_until`) so the game blocks until ready in one call.
   - For two-machine runs, generate one **single-shot** brief with `mp_qa_handoff(action="create", ...)` and send it to the peer delegate once; wait for its single JSON result and validate with `mp_qa_handoff(action="validate", ...)`.
   - *Done when:* all scenario gameplay assertions complete (e.g., wall built, raid fought, caravan settled on map 1, or rejoin finished) and final `mp_qa/status` is captured on every peer.
5. **Verify sync, logs, and cleanup.**
   - Call `mp_qa_compare_peers` on host and client `mp_qa/status` snapshots (`inSync: true`, matching `stateDigest`, `desynced: false`).
   - Call `mp_qa_analyze_logs` on every peer's `Player.log` (`clean: true`).
   - Leave via `mp_qa/leave`, stop RimWorld, and remove isolated profiles via `mp_qa_profile(action="cleanup", ...)`.
   - *Done when:* every peer reports `inSync: true`, `clean: true`, and zero leftover QA processes or temp profiles.
