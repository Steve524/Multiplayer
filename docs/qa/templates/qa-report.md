# Multiplayer QA Report Template

- **Commit:** `<sha>`
- **Protocol:** `<MpVersion.Protocol>`
- **Scenario:** `<scenario>` (`asyncTime=<bool>`, `devMode=<bool>`)
- **Peers:** Host (`<host-machine>`) / Client (`<client-machine-or-local-2>`)

## Parity Gate

| Check | Result | Evidence |
|---|---|---|
| `mp_qa_compare_manifests` | PASS / FAIL | `parityDigest=<sha256>` |
| `mp_qa_compare_peers` | PASS / FAIL | `stateDigest=<sha256>`, `desynced=false` |
| Host `mp_qa_analyze_logs` | CLEAN / ISSUES | `totalLines=<n>`, `blockers=[]` |
| Client `mp_qa_analyze_logs` | CLEAN / ISSUES | `totalLines=<n>`, `blockers=[]` |

## Real Gameplay Verified

- [ ] Colonists hauled supplies & completed construction (`wallsCount` increased)
- [ ] Draft / undraft synced across peers
- [ ] Combat raid or multi-map caravan/settle synced (`mapCount`, `caravans`, `hostilePawnsCount`)
- [ ] Save / leave / rejoin preserved identical `stateDigest`
- [ ] Isolated QA profiles cleaned up (`mp_qa_profile` cleanup)
