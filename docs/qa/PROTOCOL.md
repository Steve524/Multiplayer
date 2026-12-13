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

1. **Build & test (`mp_qa_build`)**
   - Close RimWorld first (`mp_qa_build` guards against locked DLLs).
   - Builds `1.7` Release + `QaBridgeTools` and runs `Source/Tests`.
2. **Isolated profile (`mp_qa_profile`)**
   - `prepare` creates a clean `-savedatafolder` under `%TEMP%\mp-qa-profiles\<name>` with the exact QA `ModsConfig.xml`. Your normal saves and mod list stay untouched.
   - Launch RimWorld using the returned `launchArgs` (`RimWorld.exe -savedatafolder=<profileDir>` on 1.7, or a GABS profile passing that arg), then attach GABS via `games_connect`.
3. **Parity gate (`mp_qa_preflight` → `mp_qa_compare_manifests`)**
   - Pass `modsConfigPath=<profile>/Config/ModsConfig.xml` to `mp_qa_preflight` so parity verifies the exact mod list RimWorld will launch with (RimWorld version, active mod order, **local vs Workshop mod sources**, and 1.7 DLL SHA-256 hashes).
   - Launch RimWorld only when `compatible: true` (matching `parityDigest`).
4. **Drive real gameplay (`mp_qa_scenario` + GABS `mp_qa/*`)**
   - Pick a real scenario (`solo_smoke`, `colony_work_and_build`, `combat_raid`, `two_player_async_caravan`, `save_rejoin_parity`).
   - Use `mp_qa/host` (`waitReadyMs`), `mp_qa/join` (`waitPlayingMs`), `mp_qa/action`, and `mp_qa/wait_until` (**server-wait**).
   - For two-machine QA, send **one** `mp_qa_handoff` packet to the peer machine (`docs/qa/templates/peer-handoff.md`). The peer runs end-to-end and returns one JSON report.
5. **Verify & clean up (`mp_qa_compare_peers` + `mp_qa_analyze_logs` + `mp_qa_profile` cleanup)**
   - Both peers must report `inSync: true` (`stateDigest` match, `desynced: false`) and `clean: true` on `Player.log`.
   - Record evidence using `docs/qa/templates/qa-report.md`.
