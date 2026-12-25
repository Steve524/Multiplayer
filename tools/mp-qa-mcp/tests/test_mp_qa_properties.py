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

from mp_qa import logs, peers, preflight, profiles, scenarios  # noqa: E402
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


class PeerComparisonPropertyTests(unittest.TestCase):
    @staticmethod
    def _make_status(rng: random.Random) -> dict:
        wt = rng.randint(100, 50000)
        mc0 = rng.randint(100, 50000)
        mc1 = rng.randint(100, 50000)
        return {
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
            self.assertFalse(peers.compare_peers(a, b)["data"]["inSync"])

            c = json.loads(json.dumps(a))
            skew = rng.randint(1, 500)
            c["worldTicks"] += skew
            self.assertFalse(peers.compare_peers(a, c, max_tick_skew=0)["data"]["inSync"])
            self.assertTrue(peers.compare_peers(a, c, max_tick_skew=skew)["data"]["inSync"])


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
                        "hostSteamId": "76561198012345678",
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
                        "hostSteamId": "76561198012345678",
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
        handoff_res = responses[4]["result"]["structuredContent"]
        self.assertNotIn("idempotentReplay", handoff_res)
        self.assertEqual(handoff_res["data"]["packet"]["transport"], "steam")
        self.assertEqual(handoff_res["data"]["packet"]["hostSteamId"], "76561198012345678")
        self.assertTrue(responses[5]["result"]["structuredContent"].get("idempotentReplay"))

    def test_all_scenarios_plan_cleanly(self) -> None:
        for name, meta in scenarios.SCENARIO_CATALOG.items():
            res = scenarios.plan_scenario(name, host_steam_id="76561198012345678")
            self.assertTrue(res["ok"], f"scenario {name} failed to plan")
            self.assertGreater(len(res["data"]["hostSteps"]), 0)
            expected_transport = "steam" if meta["peers"] >= 2 else "direct"
            self.assertEqual(res["data"]["transport"], expected_transport)
            host_step = next(s for s in res["data"]["hostSteps"] if s["tool"] == "mp_qa/host")
            self.assertEqual(host_step["args"]["steam"], expected_transport == "steam")
            if meta["peers"] >= 2:
                join_steps = [s for s in res["data"]["clientSteps"] if s["tool"] == "mp_qa/join"]
                self.assertGreater(len(join_steps), 0)
                for js in join_steps:
                    self.assertEqual(js["args"]["steamId"], "76561198012345678")
                    self.assertNotIn("address", js["args"])
                # Client peer is passive: never drives gameplay actions (read-only waits only).
                for cs in res["data"]["clientSteps"]:
                    self.assertIn(cs["tool"], ("mp_qa/join", "mp_qa/leave", "mp_qa/wait_until", "mp_qa/status"))

    def test_steam_handoff_is_passive_and_launch_first(self) -> None:
        res = peers.create_handoff_packet(commit="abc1234", host_steam_id="76561198012345678", scenario="colony_work_and_build")
        self.assertTrue(res["ok"])
        packet = res["data"]["packet"]
        self.assertEqual(packet["role"], "passive_client_peer")
        self.assertNotIn("preflight parityDigest matches host", packet["assertions"])

    def test_build_scenarios_unforbid_all_initial_quicktest_supplies(self) -> None:
        for name in ("solo_smoke", "colony_work_and_build"):
            res = scenarios.plan_scenario(name, host_steam_id="76561198012345678")
            self.assertTrue(res["ok"])
            unforbid_step = next(
                s for s in res["data"]["hostSteps"]
                if s["tool"] == "mp_qa/action" and s["args"].get("action") == "unforbid_supplies"
            )
            self.assertGreaterEqual(unforbid_step["args"]["limit"], 200)

    def test_steam_handoff_rejects_non_numeric_steam_id(self) -> None:
        bad = peers.create_handoff_packet(commit="abc1234", host_steam_id="not-a-steam-id", parity_digest="a" * 64)
        self.assertFalse(bad["ok"])
        self.assertEqual(bad["code"], "invalid_steam_id")


if __name__ == "__main__":
    unittest.main()
