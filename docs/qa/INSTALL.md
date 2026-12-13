# Multiplayer QA Install Guide

Set up everything needed to run automated, real-gameplay RimWorld 1.7 Multiplayer QA on your own machine (solo or two-machine host + client).

## 1. Prerequisites

| Tool | Version | Why you need it |
|---|---|---|
| **RimWorld** | 1.7 (Steam) | Target game runtime |
| **.NET SDK** | 10.x (`dotnet --version`) | Builds Multiplayer 1.7, `QaBridgeTools`, and runs `Source/Tests` |
| **Python** | 3.11+ (`python --version`) | Runs `tools/mp-qa-mcp/server.py` (standard library only, zero `pip install`) |
| **Git** | Any recent | Clones/syncs the mod repo on host and client |

> **Non-default Steam library?** Set environment variables permanently on each machine (`setx` or Windows System Properties), then restart your terminal and AI harness so both `mp-qa` and MSBuild pick them up:
> ```powershell
> setx RIMWORLD_DIR "D:\SteamLibrary\steamapps\common\RimWorld"
> setx RIMWORLD_WORKSHOP_DIR "D:\SteamLibrary\steamapps\workshop\content\294100"
> ```

## 2. Required RimWorld Mods

Install these on **every** QA machine (if a join later fails with `NoMatchAsSets`, run `mp_qa_compare_manifests` to diagnose mod differences):

1. **Harmony** (`brrainz.harmony`) — RimWorld 1.7 compatible release.
2. **Multiplayer** (`rwmt.multiplayer`) — clone this repository with submodules into `<RimWorld>\Mods\Multiplayer`:
   ```powershell
   git clone --recurse-submodules https://github.com/Steve524/Multiplayer.git "<RimWorld>\Mods\Multiplayer"
   ```
   Unsubscribe from or remove Steam Workshop Multiplayer (`2606448745`) so local and Workshop copies do not collide or trip `NoMatchAsSets` (`mp_qa_preflight` flags duplicates).
3. **RimBridgeServer** (`brrainz.rimbridgeserver`, v2.8.1+ for RimWorld 1.7) — exposes live in-game controls and auto-loads `1.7/BridgeTools/MultiplayerQa/Multiplayer.QaBridgeTools.dll`:
   - Repository: [Steve524/RimBridgeServer](https://github.com/Steve524/RimBridgeServer) (or upstream RimBridgeServer 1.7 build).

## 3. MCP Servers

| Server | Required? | Purpose | Source |
|---|---|---|---|
| **`mp-qa`** | **Required** | Build/test, isolated `-savedatafolder` profiles, real gameplay scenario plans, passive peer handoffs, peer digest diff, fast `Player.log` analysis, on-demand preflight diagnostics | Included in this repo (`tools/mp-qa-mcp/server.py`) |
| **GABS** | **Required** for live game | Connects your LLM harness to RimBridgeServer inside RimWorld (`games_call_tool`) | [Steve524/GABS](https://github.com/Steve524/GABS) |
| **DecompilerServer** | Optional | Decompile vanilla RimWorld C# before patching or diagnosing desyncs | [Steve524/DecompilerServer](https://github.com/Steve524/DecompilerServer) |
| **RimWorldForge** | Optional | Def search and XML validation | [Steve524/RimWorldForge](https://github.com/Steve524/RimWorldForge) |

**Fastest install for GABS + DecompilerServer + RimWorldForge:** use [Steve524/RimWorldModToolbox](https://github.com/Steve524/RimWorldModToolbox) (`python kit.py --doctor` then `python kit.py Multiplayer`).

## 4. Install & Configure Your AI Harness

### Option A: T3 Code (Recommended for two-machine QA)

[T3 Code](https://github.com/pingdotgg/t3code) lets one coordinator thread delegate client QA directly to a second linked machine over one crisp handoff.

1. Install **T3 Code** from [github.com/pingdotgg/t3code](https://github.com/pingdotgg/t3code) on your host machine (and on your second machine if running two-machine QA).
2. Open your `Multiplayer` repository folder as a project in T3 Code.
3. Register the repo-local `mp-qa` MCP server for the project (using T3 Code's MCP settings or `t3_mcp_server_update`):
   - **Name:** `mp-qa`
   - **Command:** `python`
   - **Args:** `["<abs-path-to-repo>/tools/mp-qa-mcp/server.py"]` *(use an absolute path; `server.py` resolves the repo root from its own location, while a relative path only works if your harness starts MCP servers from the repo root)*
4. Register **GABS** (and optionally DecompilerServer / RimWorldForge) the same way, or via `RimWorldModToolbox`.
5. **For two-machine QA:**
   - Keep **Steam running** on both machines — RimWorld connects host and client directly through Steam P2P (no port forwarding, firewall rules, or Tailscale UDP routing needed).
   - Link the second machine in T3 Code (over Tailscale / T3 Connect / `t3_environment_link`) so the host agent can hand off startup/join to the passive client peer and collect its final status + `Player.log` report (and compare manifests only if joining fails).

### Option B: Any Other MCP Harness (Claude Code, Codex, Cursor, OpenCode, Antigravity)

Add `mp-qa` to your project's MCP config (prefer an absolute path to `server.py` so it works regardless of the harness's working directory):

```json
{
  "mcpServers": {
    "mp-qa": {
      "command": "python",
      "args": ["<abs-path-to-repo>/tools/mp-qa-mcp/server.py"]
    }
  }
}
```

Load the skill from [`skills/mp-qa/SKILL.md`](../../skills/mp-qa/SKILL.md) (or copy/symlink it into your harness's skills directory).

## 5. Build & Verify Installation

Close RimWorld first, then run from the `Multiplayer` repo root:

```powershell
# 1. Build Multiplayer 1.7 + QaBridgeTools companion + run Common NUnit tests
dotnet build Source/Client/Multiplayer.csproj -c Release -p:RimWorldVersion=1.7
dotnet build Source/QaBridgeTools/Multiplayer.QaBridgeTools.csproj -c Release
dotnet test Source/Tests/Tests.csproj

# 2. Run mp-qa MCP property & stdio tests
python -m unittest discover -s tools/mp-qa-mcp/tests -v

# 3. Smoke-test the MCP server against your local RimWorld install
'{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"mp_qa_preflight","arguments":{}}}' | python tools/mp-qa-mcp/server.py
```

Verify that builds and tests exit 0 and step 3 returns `"ok":true` in the JSON response (with your RimWorld version and `parityDigest`). Then follow [`HOW-TO.md`](HOW-TO.md).
