# Multiplayer

Multiplayer is a co-op mod for RimWorld. Every player runs the same deterministic simulation; only commands travel over the network. This repo is Steven's fork of [rwmt/Multiplayer](https://github.com/rwmt/Multiplayer), maintained on RimWorld 1.7, and the folder is both the git repo and the live mod RimWorld loads.

Read `..\AGENTS.md` (the `Mods` folder doc) first. It covers the game version, paths, MCP servers, core mods and frameworks. This file covers only what's specific to this repo.

## What makes this fork special?

A desync ends the session for everyone, so the bar here is correctness across every peer. Here's what we never compromise on.

### 1. Determinism above all

Any change to game state goes through a synced command. Randomness uses the game's `Rand`, never `System.Random`. If two peers can reach different states, the change is not done.

### 2. Close to upstream

Pull from `upstream` when it's worth it, never blindly. A small diff keeps those merges cheap, so prefer new files and narrow patches over rewriting upstream code. The old `whydew/RimworldMP` fork is retired; its two ports (`port/hyperspeed`, `port/wild-animal-doors`) live only as local branches.

### 3. One build per session

Every peer runs the same build. Changes to the wire format or command layout break mixed versions, so call them out in the commit.

### 4. Plays well with the core mods

Allow Tool, RimHUD and Smarter Construction must keep working in a session.

## A note from Steven

I like big ideas and small diffs. The smallest change that fully solves the problem wins. Deleting beats adding.

Channel both "measure twice, cut once" and "yagni". Fight scope creep. Honor what I asked for in a way that's both minimal and realistic.

The rest of this document is good defaults, not hard rules. If one is in the way, say so in one line and propose the exception.

## Terminology

- **upstream**: `rwmt/Multiplayer`, remote `upstream`, branch `master` (their PRs target `dev`).
- **host / client**: the player running the server, and everyone who joins.
- **sync**: turning a local action into a command every peer executes on the same tick (`[SyncMethod]`, `SyncField`, `MP.RegisterSync*`).
- **desync**: peers' game states diverge. Detected by comparing state hashes (`Client/Desyncs`).
- **async time**: per-map time speeds (`Client/AsyncTime`).
- **toolbox**: `C:\Users\Steven\Desktop\projects\RimWorldModToolbox`. Its kit puts the MCP servers and skills in this folder.

## The three ways to hurt yourself

1. **Two Multiplayers enabled at once.** This folder and Workshop item `2606448745` share packageId `rwmt.Multiplayer`. Enable only one in `ModsConfig.xml`, and confirm which one loaded in `Player.log` before trusting a test.
2. **Writing a vanilla `static readonly` field via reflection.** Mono can bake the old value into compiled code, so some readers never see the change (the old fork hit this with speed-button textures). Use your own field or a Harmony patch.
3. **Replacing DLLs while RimWorld runs.** DLLs load at startup, so overwriting them mid-session does nothing or fails on a lock. Close the game, build, restart.

## Hit every surface

The most common defect is a change that works on the path you tested and is missing everywhere else. Before calling work done, walk this list and say which entries applied:

- **Host and client.** Same behavior on both? Who runs it, and is it synced?
- **Dedicated server.** `Source/Server` runs `Common` without RimWorld, so `Common` stays free of RimWorld references.
- **Save and load.** New state needs `Scribe` support, and joining mid-game must rebuild it.
- **Async time on and off.** Global speed and per-map speed are separate paths.
- **Wire format.** New or changed commands, enums or packet fields mean a version bump in `Common/Version.cs`.
- **Languages.** UI strings go in `Languages` (a git submodule, `rwmt/Multiplayer-Locale`). English keys only, unless asked.
- **Docs.** Update this file when a rule or layout changes.

## Verifying

```powershell
python tools/check.py   # builds the 1.7 mod into 1.7\ and runs every test, side by side
```

- Needs .NET SDK 10. If `dotnet` on PATH is older, use `%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe`.
- Build output lands in the live mod folder. No copy step.
- `Source/Tests` covers `Common`. `Source/GameTests` runs Client code against the installed RimWorld 1.7 without starting it: every patch class and synced member must still match the game. It can't load defs or maps.
- A fixed bug gets a test for the rule it broke. Put the bug back once and watch the test fail.
- Every Client change gets an in-game check through `gabs`: close the game, build, start it, host a session (Server browser → Host → pick a save), and read `Player.log` for desync warnings as well as errors.
- For fast solo or two-machine (host + client) real-gameplay QA, see [`docs/qa/INSTALL.md`](docs/qa/INSTALL.md), [`docs/qa/HOW-TO.md`](docs/qa/HOW-TO.md), and [`docs/qa/PROTOCOL.md`](docs/qa/PROTOCOL.md) using `tools/mp-qa-mcp/server.py` (`mp_qa_*`) and the `mp_qa/*` RimBridge companion (`Source/QaBridgeTools`).
- Keep in-game runs short. Long soak tests only when asked.

## Pull requests

- Commit, push and open PRs only when Steven asks.
- Remotes: `origin` (`Steve524/Multiplayer`, push here) and `upstream` (rwmt, fetch only).
- Conventional commit titles: `feat: hyperspeed tier`, `fix: animal door desync`. One feature per commit.
- Kit files (`.claude/`, `.agents/`, `.codex/`, `.cursor/`, `.mcp.json`, `opencode.json`) are generated by the toolbox and excluded through `.git/info/exclude`. Change them in the toolbox and run `python kit.py --refresh`; leave them out of commits.

## Documentation

Design notes for a feature go in `docs/<feature>.md`. Keep them short: what, why, where the code lives.

## Where code lives

| Path | What |
|---|---|
| `About/` | `About.xml`: packageId, supported versions, per-version dependencies (Harmony on 1.7, Prepatcher on 1.5/1.6) |
| `Source/Client/` | Runs inside RimWorld. Builds `Multiplayer.dll`. Harmony patches (`Patches/`, `EarlyPatches/`), sync (`Syncing/`), async time (`AsyncTime/`), desync detection (`Desyncs/`), session and UI (`Session/`, `UI/`, `Windows/`) |
| `Source/Common/` | Shared client and server code, no RimWorld references. Builds `MultiplayerCommon.dll`. Networking, command serialization, server loop, `Version.cs` |
| `Source/Server/` | Standalone dedicated server |
| `Source/MultiplayerLoader/` | Loader shim |
| `Source/Tests/`, `Source/TestsOnMono/` | NUnit tests against `Common`. Properties use CsCheck |
| `Source/GameTests/` | Client code against the installed game, headless. 1.7 only, not in the solution |
| `Defs/`, `Textures/`, `Languages/` | Mod content. `Languages` is a submodule |

## Taste

- Match upstream's style in files you touch, and leave untouched code as it is; reformatting bloats merges.
- Magic numbers live in one named constant (e.g. `MpTimeSpeed.HyperspeedMultiplier`).
- Comments explain why, not what.
- Check vanilla behavior with `decompiler` before patching it. Memory is from older game versions.
- If a rule here fights the task in front of you, say so loudly and get Steven's sign-off before breaking it.
