# Single-Shot Peer QA Handoff Template

Generate this with `mp_qa_handoff(action="create", ...)` and send it in **one** delegate call to the client machine (e.g. `Matts_Heater`).

## Prompt Payload

```text
Execute single-shot Multiplayer client QA for commit `<COMMIT>`.
- Endpoint: `<HOST_ADDRESS>:<PORT>` as `<USERNAME>`
- Scenario: `<SCENARIO>`
- Expected host parityDigest: `<PARITY_DIGEST>`

Steps:
1. Prepare isolated profile (`mp_qa_profile` prepare) and run `mp_qa_preflight(modsConfigPath=<profile>/Config/ModsConfig.xml)`; if `parityDigest` != `<PARITY_DIGEST>`, stop immediately and return the mismatch diff.
2. Launch RimWorld with `-savedatafolder=<profile>`.
3. Join with `mp_qa/join(address="<HOST_ADDRESS>", port=<PORT>, username="<USERNAME>", waitPlayingMs=30000)`.
4. Execute client steps of `<SCENARIO>` using `mp_qa/action` and `mp_qa/wait_until` (server-wait only).
5. Capture final `mp_qa/status`, leave via `mp_qa/leave(waitMenuMs=15000)`, run `mp_qa_analyze_logs`, and clean up the profile.
6. Reply ONCE with JSON matching schemaVersion=1.
```

## Required Peer Return Schema (`schemaVersion: 1`)

```json
{
  "schemaVersion": 1,
  "commit": "<COMMIT>",
  "passed": true,
  "parityDigest": "<PARITY_DIGEST>",
  "status": {},
  "logSummary": {},
  "blockers": []
}
```
