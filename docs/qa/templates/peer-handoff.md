# Passive Peer QA Handoff Template

Generate this with `mp_qa_handoff(action="create", ...)` and send it to the client peer machine. The client peer only starts RimWorld, connects over Steam, sits passively while the host drives all gameplay, and sends back reports.

## Prompt Payload

```text
Act as a passive Multiplayer client peer for commit `<COMMIT>`.
- Connection: `steam:<HOST_STEAM_ID>` as `<USERNAME>`
- Scenario: `<SCENARIO>` (driven entirely by the host)

Rules:
- Launch RimWorld and connect FIRST. Do NOT run `mp_qa_preflight` or stop for Harmony/mod-source/DLL differences before joining — if you can connect, it is fine.
- Passive peer only: NEVER call `mp_qa/action` or control pawns, speeds, blueprints, raids, or caravans. Just start up, join, wait passively via read-only `mp_qa/wait_until`, and send back reports.

Steps:
1. Prepare isolated QA profile (`mp_qa_profile` prepare), launch RimWorld (with Steam running) using `-savedatafolder=<profile>`, and attach GABS (`games_connect`).
2. Join immediately via `mp_qa/join(steamId="<HOST_STEAM_ID>", username="<USERNAME>", waitPlayingMs=30000)`. ONLY if joining fails, run `mp_qa_preflight(modsConfigPath=<profile>/Config/ModsConfig.xml)` and `mp_qa_analyze_logs`, clean up the profile, and return the failure report with the preflight manifest.
3. Once `Playing`, wait passively using the scenario's read-only `mp_qa/wait_until` steps while the host drives all gameplay. (For `save_rejoin_parity`, run `mp_qa/leave` and re-join after `all_paused`.)
4. Capture final `mp_qa/status`, leave cleanly (`mp_qa/leave`), run `mp_qa_analyze_logs`, and clean up the profile (`mp_qa_profile` cleanup).
5. Reply with JSON matching schemaVersion=1.
```

## Required Peer Return Schema (`schemaVersion: 1`)

```json
{
  "schemaVersion": 1,
  "commit": "<COMMIT>",
  "passed": true,
  "status": {},
  "logSummary": {},
  "blockers": []
}
```
