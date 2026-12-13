"""Property-based and integration tests for mp-qa-mcp (zero external dependencies)."""

from __future__ import annotations

import io
import json
import random
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from unittest import mock

from mp_qa import builder, logs, peers, preflight, profiles, scenarios  # noqa: E402
from mp_qa.mcp_server import TOOLS, MpQaMcpServer, serve_stdio  # noqa: E402


class ManifestParityPropertyTests(unittest.TestCase):
    def test_mod_source_mismatch_always_detected_and_changes_digest(self) -> None:
        rng = random.Random(20261212)
        sources = ("core", "local", "workshop", "missing")
        for trial in range(100):
            n = rng.randint(2, 12)
            mods = [f"author.mod{i}" for i in range(n)]
            host_src = {m: rng.choice(sources) for m in mods}
            client_src = dict(host_src)
            flipped = rng.choice(mods)
            client_src[flipped] = rng.choice([s for s in sources if s != host_src[flipped]])

            dlls = {f"1.7/Assemblies/Mod{i}.dll": f"{i:064x}" for i in range(3)}
            h_digest = preflight.compute_parity_digest("1.7.5028", mods, host_src, dlls)
            c_digest = preflight.compute_parity_digest("1.7.5028", mods, client_src, dlls)
            self.assertNotEqual(h_digest, c_digest, f"trial {trial}: digest collided on source flip")

            res = preflight.compare_manifests(
                {"rimworldVersion": "1.7.5028", "activeMods": mods, "modSources": host_src, "liveModDlls": dlls, "parityDigest": h_digest},
                {"rimworldVersion": "1.7.5028", "activeMods": mods, "modSources": client_src, "liveModDlls": dlls, "parityDigest": c_digest},
            )
            self.assertFalse(res["data"]["compatible"], f"trial {trial}: missed mod_source mismatch")
            self.assertTrue(
                any(m["kind"] == "mod_source" and m["packageId"] == flipped for m in res["data"]["mismatches"]),
                f"trial {trial}: missing mismatch entry for {flipped}",
            )

    def test_active_mod_order_permutation_detected(self) -> None:
        rng = random.Random(42)
        for trial in range(60):
            n = rng.randint(2, 10)
            mods = [f"pkg.m{i}" for i in range(n)]
            perm = list(mods)
            while perm == mods:
                rng.shuffle(perm)
            src = {m: "local" for m in mods}
            dlls = {"1.7/AssembliesCustom/Multiplayer.dll": "a" * 64}
            res = preflight.compare_manifests(
                {"rimworldVersion": "1.7.5028", "activeMods": mods, "modSources": src, "liveModDlls": dlls},
                {"rimworldVersion": "1.7.5028", "activeMods": perm, "modSources": src, "liveModDlls": dlls},
            )
            self.assertFalse(res["data"]["compatible"], f"trial {trial}: order diff missed")
            mod_diff = [m for m in res["data"]["mismatches"] if m["kind"] == "active_mods"][0]
            self.assertTrue(mod_diff["orderDiffers"])

    def test_identical_manifests_always_compatible(self) -> None:
        rng = random.Random(99)
        for _ in range(50):
            mods = [f"p.m{i}" for i in range(rng.randint(1, 8))]
            src = {m: rng.choice(("core", "local", "workshop")) for m in mods}
            dlls = {f"1.7/Assemblies/A{i}.dll": f"{rng.getrandbits(256):064x}" for i in range(4)}
            digest = preflight.compute_parity_digest("1.7.5028", mods, src, dlls)
            m = {"rimworldVersion": "1.7.5028", "activeMods": mods, "modSources": src, "liveModDlls": dlls, "parityDigest": digest}
            res = preflight.compare_manifests(m, dict(m))
            self.assertTrue(res["data"]["compatible"])
            self.assertEqual(res["data"]["mismatchCount"], 0)


class LogAnalyzerPropertyTests(unittest.TestCase):
    def test_injected_blocker_always_flagged_and_samples_bounded(self) -> None:
        rng = random.Random(777)
        injections = {
            "desync": "Desynced on tick 14256: SyncOpinion mismatch",
            "mod_mismatch": "Client join rejected: NoMatchAsSets",
            "disconnect_send": "SendTo failed on closed connection for peer 2",
            "harmony": "HarmonyException: Patching exception in RimWorld.TickManager",
            "fatal": "FATAL: Unhandled Exception in simulation thread",
            "error": "ERROR: NullReferenceException while ticking pawn 597",
        }
        for cat, bad_line in injections.items():
            for _ in range(25):
                benign_count = rng.randint(5, 60)
                lines = [f"[Info] Tick {i} normal simulation event" for i in range(benign_count)]
                repeat = rng.randint(1, 10)
                for r in range(repeat):
                    pos = rng.randint(0, len(lines))
                    lines.insert(pos, f"{bad_line} #{r}")
                max_samples = rng.randint(1, 4)
                res = logs.analyze_log_text("\n".join(lines), max_samples_per_category=max_samples)
                self.assertFalse(res["data"]["clean"])
                self.assertIn(cat, res["data"]["blockers"])
                self.assertGreaterEqual(res["data"]["counts"][cat], repeat)
                self.assertLessEqual(len(res["data"]["samples"][cat]), max_samples)

    def test_benign_logs_always_clean(self) -> None:
        text = "\n".join(f"Info: Loaded map {i}, tick={i * 100}, colonists=4" for i in range(200))
        res = logs.analyze_log_text(text)
        self.assertTrue(res["data"]["clean"])
        self.assertEqual(res["data"]["blockers"], [])

    def test_default_player_log_path_prefers_17_logs_dir_with_legacy_fallback(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            # Neither exists -> defaults to 1.7 Logs/Player.log
            self.assertEqual(logs.default_player_log_path(base_dir=root), root / "Logs" / "Player.log")

            # Only legacy Player.log exists -> falls back to legacy
            legacy = root / "Player.log"
            legacy.write_text("legacy", encoding="utf-8")
            self.assertEqual(logs.default_player_log_path(base_dir=root), legacy)

            # Both exist -> prefers 1.7 Logs/Player.log
            rw17 = root / "Logs" / "Player.log"
            rw17.parent.mkdir(parents=True, exist_ok=True)
            rw17.write_text("rw17", encoding="utf-8")
            self.assertEqual(logs.default_player_log_path(base_dir=root), rw17)

    def test_specific_categories_not_swallowed_by_leading_error_token_and_exceptions_caught(self) -> None:
        cases = [
            (
                "disconnect_send",
                "2026-12-12 17:52:12.881  INFO [UnityDebug] MpServerLog Error: SendRaw() called with invalid connection state (127.0.0.1:52052): Disconnected",
            ),
            (
                "mod_mismatch",
                "2026-12-12 17:52:12.881 ERROR [Verse] Client join rejected: NoMatchAsSets",
            ),
            (
                "mod_mismatch",
                "2026-12-12 17:52:12.881  INFO [Verse] Multiplayer: Mod mismatch window open (RW version match: True, Mod list diff: None, Files match: False, Config sync enabled: True, Configs match: True)",
            ),
            (
                "desync",
                "2026-12-12 17:52:12.881 ERROR [Multiplayer] Desynced on tick 14256",
            ),
            (
                "harmony",
                "2026-12-12 17:52:12.881 ERROR [Harmony] HarmonyException: Failed to patch",
            ),
            (
                "error",
                "System.InvalidOperationException: Sequence contains no elements",
            ),
            (
                "error",
                "System.Exception: sync failed",
            ),
            (
                "error",
                "Exception: failed to load",
            ),
            (
                "error",
                "Root level exception in Update(): something failed",
            ),
        ]
        for expected_cat, line in cases:
            res = logs.analyze_log_text(line)
            self.assertFalse(res["data"]["clean"], f"missed blocker for {expected_cat}: {line}")
            self.assertEqual(res["data"]["blockers"], [expected_cat], f"wrong category for: {line}")
            self.assertEqual(res["data"]["counts"][expected_cat], 1)


class ProcessGuardTests(unittest.TestCase):
    def test_rimworld_process_detection_covers_17_and_16_only(self) -> None:
        self.assertTrue(preflight.is_rimworld_process('"RimWorld.exe","1234","Console","1","500,000 K"'))
        self.assertTrue(preflight.is_rimworld_process('"RimWorldWin64.exe","5678","Console","1","500,000 K"'))
        self.assertFalse(preflight.is_rimworld_process('"gabs.exe","99","Console","1","20,000 K"'))
        self.assertFalse(preflight.is_rimworld_process('"RimWorldEditor.exe","55","Console","1","20,000 K"'))

    def test_build_refuses_when_rimworld_17_or_16_is_running(self) -> None:
        for proc_line in (
            '"RimWorld.exe","1234","Console","1","500,000 K"',
            '"RimWorldWin64.exe","5678","Console","1","500,000 K"',
        ):
            with mock.patch.object(builder, "_running_qa_processes", return_value=[proc_line]):
                res = builder.build_multiplayer(ROOT.parents[1], allow_running_game=False)
                self.assertFalse(res["ok"])
                self.assertEqual(res["code"], "game_running")


class PeerComparisonPropertyTests(unittest.TestCase):
    @staticmethod
    def _make_status(rng: random.Random) -> dict:
        wt = rng.randint(100, 50000)
        mc0 = rng.randint(100, 50000)
        mc1 = rng.randint(100, 50000)
        return {
            "sessionActive": True,
            "programState": "Playing",
            "protocolVersion": 65,
            "assemblyMvid": "18d03114-4d2d-438f-91bf-5fdf3f14ab65",
            "asyncTime": True,
            "multifaction": False,
            "mapCount": 2,
            "desynced": False,
            "worldTicks": wt,
            "mapClocks": [
                {"mapId": 0, "ticks": mc0, "desiredTimeSpeed": "Paused"},
                {"mapId": 1, "ticks": mc1, "desiredTimeSpeed": "Paused"},
            ],
            "zonesCount": rng.randint(0, 5),
            "wallsCount": rng.randint(0, 20),
            "stateDigest": f"{rng.getrandbits(256):064x}",
        }

    def test_reflexive_and_symmetric(self) -> None:
        rng = random.Random(12345)
        for _ in range(80):
            a = self._make_status(rng)
            b = self._make_status(rng)
            self.assertTrue(peers.compare_peers(a, a)["data"]["inSync"])
            ab = peers.compare_peers(a, b)["data"]["inSync"]
            ba = peers.compare_peers(b, a)["data"]["inSync"]
            self.assertEqual(ab, ba)

    def test_desync_or_tick_skew_always_diverges(self) -> None:
        rng = random.Random(54321)
        for _ in range(60):
            a = self._make_status(rng)
            b = json.loads(json.dumps(a))
            b["desynced"] = True
            desync_res = peers.compare_peers(a, b)
            self.assertFalse(desync_res["data"]["inSync"])
            self.assertEqual(desync_res["code"], "peers_diverged")
            self.assertTrue(any(d["field"] == "desynced" for d in desync_res["data"]["diffs"]))

            c = json.loads(json.dumps(a))
            skew = rng.randint(1, 500)
            c["worldTicks"] += skew
            self.assertFalse(peers.compare_peers(a, c, max_tick_skew=0)["data"]["inSync"])
            self.assertTrue(peers.compare_peers(a, c, max_tick_skew=skew)["data"]["inSync"])

    def test_empty_and_inactive_main_menu_snapshots_fail_closed(self) -> None:
        empty_res = peers.compare_peers({}, {})
        self.assertFalse(empty_res["data"]["inSync"])
        self.assertEqual(empty_res["code"], "peers_invalid_status")

        main_menu = {
            "sessionActive": False,
            "programState": "Entry",
            "protocolVersion": 65,
            "assemblyMvid": "18d03114-4d2d-438f-91bf-5fdf3f14ab65",
            "asyncTime": None,
            "multifaction": None,
            "mapCount": 0,
            "desynced": None,
            "worldTicks": None,
            "mapClocks": None,
            "zonesCount": 0,
            "wallsCount": 0,
            "stateDigest": "a" * 64,
        }
        menu_res = peers.compare_peers(main_menu, dict(main_menu))
        self.assertFalse(menu_res["data"]["inSync"])
        self.assertEqual(menu_res["code"], "peers_invalid_status")

        valid = self._make_status(random.Random(1))
        blank_digest = dict(valid, stateDigest="")
        self.assertFalse(peers.compare_peers(blank_digest, dict(blank_digest))["data"]["inSync"])
        missing_desync = dict(valid, desynced=None)
        self.assertFalse(peers.compare_peers(missing_desync, dict(missing_desync))["data"]["inSync"])


class ProfileAndMcpServerTests(unittest.TestCase):
    def test_profile_cleanup_refuses_paths_outside_mp_qa_profiles(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            p = Path(td) / "normal-saves"
            p.mkdir()
            res = profiles.cleanup_profile(p)
            self.assertFalse(res["ok"])
            self.assertEqual(res["code"], "unsafe_cleanup_path")
            self.assertTrue(p.exists())

    def test_profile_prepare_and_cleanup_roundtrip(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            base = Path(td) / "mp-qa-profiles"
            prep = profiles.prepare_profile("host-test", active_mods=["Ludeon.RimWorld", "rwmt.Multiplayer"], base_dir=base)
            self.assertTrue(prep["ok"])
            cfg = Path(prep["data"]["modsConfig"])
            self.assertEqual(preflight.parse_mods_config(cfg), ["ludeon.rimworld", "rwmt.multiplayer"])
            clean = profiles.cleanup_profile(Path(prep["data"]["profileDir"]))
            self.assertTrue(clean["ok"])
            self.assertFalse(Path(prep["data"]["profileDir"]).exists())

    def test_stdio_mcp_protocol_annotations_and_idempotency(self) -> None:
        server = MpQaMcpServer(default_repo_dir=ROOT.parents[1])
        requests = [
            {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {}},
            {"jsonrpc": "2.0", "method": "notifications/initialized"},
            {"jsonrpc": "2.0", "id": 2, "method": "ping"},
            {"jsonrpc": "2.0", "id": 3, "method": "tools/list"},
            {"jsonrpc": "2.0", "id": 4, "method": "tools/call", "params": {"name": "mp_qa_scenario", "arguments": {"action": "list"}}},
            {
                "jsonrpc": "2.0",
                "id": 5,
                "method": "tools/call",
                "params": {
                    "name": "mp_qa_handoff",
                    "arguments": {
                        "action": "create",
                        "commit": "05d36c7",
                        "hostAddress": "100.64.0.10",
                        "port": 30502,
                        "scenario": "two_player_async_caravan",
                        "parityDigest": "f" * 64,
                        "clientRequestId": "req-1",
                    },
                },
            },
            {
                "jsonrpc": "2.0",
                "id": 6,
                "method": "tools/call",
                "params": {
                    "name": "mp_qa_handoff",
                    "arguments": {
                        "action": "create",
                        "commit": "05d36c7",
                        "hostAddress": "100.64.0.10",
                        "port": 30502,
                        "scenario": "two_player_async_caravan",
                        "parityDigest": "f" * 64,
                        "clientRequestId": "req-1",
                    },
                },
            },
        ]
        stdin = io.StringIO("\n".join(json.dumps(r) for r in requests) + "\n")
        stdout = io.StringIO()
        serve_stdio(server, stdin=stdin, stdout=stdout)

        responses = [json.loads(line) for line in stdout.getvalue().splitlines() if line.strip()]
        # Notification produces no response -> 6 responses total.
        self.assertEqual(len(responses), 6)
        self.assertEqual(responses[0]["result"]["serverInfo"]["name"], "mp-qa-mcp")
        listed_tools = responses[2]["result"]["tools"]
        self.assertEqual(len(listed_tools), len(TOOLS))
        for t in listed_tools:
            self.assertIn("annotations", t)
            self.assertIn("readOnlyHint", t["annotations"])
        # Idempotent replay on req-1.
        self.assertNotIn("idempotentReplay", responses[4]["result"]["structuredContent"])
        self.assertTrue(responses[5]["result"]["structuredContent"].get("idempotentReplay"))

    def test_all_scenarios_plan_cleanly(self) -> None:
        for name in scenarios.SCENARIO_CATALOG:
            res = scenarios.plan_scenario(name)
            self.assertTrue(res["ok"], f"scenario {name} failed to plan")
            self.assertGreater(len(res["data"]["hostSteps"]), 0)

    def test_colony_work_and_build_requires_tick_progress_before_walls_and_pause(self) -> None:
        plan = scenarios.plan_scenario("colony_work_and_build")["data"]
        for side in ("hostSteps", "clientSteps"):
            conditions = [
                step["args"]["condition"]
                for step in plan[side]
                if step["tool"] == "mp_qa/wait_until"
            ]
            self.assertIn("ticks_advanced", conditions, f"{side} missing ticks_advanced gate")
            self.assertLess(
                conditions.index("ticks_advanced"),
                conditions.index("walls_built"),
                f"{side} must wait for ticks_advanced before walls_built",
            )
            self.assertLess(
                conditions.index("walls_built"),
                conditions.index("all_paused"),
                f"{side} must wait for walls_built before all_paused",
            )

    def test_two_player_client_scenarios_require_tick_progress_before_all_paused(self) -> None:
        raid_client = scenarios.plan_scenario("combat_raid")["data"]["clientSteps"]
        raid_waits = [s["args"] for s in raid_client if s["tool"] == "mp_qa/wait_until"]
        raid_conds = [w["condition"] for w in raid_waits]
        self.assertEqual(raid_conds, ["hostiles_present", "ticks_advanced", "all_paused"])

        caravan_client = scenarios.plan_scenario("two_player_async_caravan")["data"]["clientSteps"]
        caravan_waits = [s["args"] for s in caravan_client if s["tool"] == "mp_qa/wait_until"]
        self.assertEqual([w["condition"] for w in caravan_waits], ["map_count_reached", "ticks_advanced", "all_paused"])
        self.assertEqual(caravan_waits[1]["mapId"], 1)

        rejoin_client = scenarios.plan_scenario("save_rejoin_parity")["data"]["clientSteps"]
        rejoin_waits = [s["args"] for s in rejoin_client if s["tool"] == "mp_qa/wait_until"]
        self.assertEqual([w["condition"] for w in rejoin_waits], ["ticks_advanced", "all_paused"])


if __name__ == "__main__":
    unittest.main()
