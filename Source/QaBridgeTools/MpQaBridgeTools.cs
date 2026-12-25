using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using RimBridgeServer.Sdk;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Multiplayer.QaBridgeTools;

/// <summary>
/// RimBridge companion adapter over Multiplayer.Client.MpQaHarness.
/// Automatically discovered by RimBridgeServer from 1.7/BridgeTools/MultiplayerQa/.
/// Built-in server-side waiting eliminates LLM polling loops.
/// </summary>
public sealed class MpQaBridgeTools
{
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private const int PollIntervalMs = 100;

    [Tool("mp_qa/status", Description = "Read compact Multiplayer QA status including players, clocks, pawns, zones, blueprints, caravans, desynced flag, and canonical stateDigest. Read-only.")]
    public static Task<object> Status(IRimBridgeContext ctx) =>
        ctx.MainThread.InvokeAsync<object>(ReadStatusCore);

    [Tool("mp_qa/quicktest", Description = "Start RimWorld's native Dev Quicktest colony from the main menu and optionally wait until a playable map is ready (waitMs=0 skips waiting).")]
    public static async Task<object> QuickTest(IRimBridgeContext ctx, int waitMs = 30000)
    {
        var start = await ctx.MainThread.InvokeAsync<object>(() => InvokeHarness("QuickTestSetup"));
        if (waitMs <= 0 || !IsResultOk(start))
            return start;

        return await WaitUntilCore(ctx, "playing_map", waitMs, null);
    }

    [Tool("mp_qa/host", Description = "Host the current map or loaded replay over Steam P2P (steam=true, recommended for two-machine QA) or direct bindAddress:port (local loopback). Waits server-side for host_ready when waitReadyMs > 0.")]
    public static async Task<object> Host(
        IRimBridgeContext ctx,
        string username = "MpQaHost",
        string bindAddress = "127.0.0.1",
        int port = 30502,
        bool asyncTime = false,
        bool multifaction = false,
        bool devMode = true,
        bool desyncTraces = false,
        bool syncConfigs = true,
        bool steam = false,
        bool autoAcceptSteam = true,
        int waitReadyMs = 20000)
    {
        var start = await ctx.MainThread.InvokeAsync<object>(() =>
            InvokeHarness("Host", username, bindAddress, port, asyncTime, multifaction, devMode, desyncTraces, syncConfigs, steam, autoAcceptSteam));

        if (waitReadyMs <= 0 || !IsResultOk(start))
            return start;

        return await WaitUntilCore(ctx, "host_ready", waitReadyMs, null);
    }

    [Tool("mp_qa/join", Description = "Join a Multiplayer host from the main menu over Steam P2P (pass steamId or address='steam:<id>', recommended for two-machine QA) or direct address:port. Waits server-side until minPlayers are Playing when waitPlayingMs > 0.")]
    public static async Task<object> Join(
        IRimBridgeContext ctx,
        string address = "127.0.0.1",
        int port = 30502,
        string username = "MpQaClient",
        string steamId = "",
        int waitPlayingMs = 25000,
        int minPlayers = 2)
    {
        var start = await ctx.MainThread.InvokeAsync<object>(() =>
            InvokeHarness("Join", address, port, username, steamId));

        if (waitPlayingMs <= 0 || !IsResultOk(start))
            return start;

        return await WaitUntilCore(ctx, "players_playing", waitPlayingMs, new Dictionary<string, object> { ["minPlayers"] = minPlayers });
    }

    [Tool("mp_qa/leave", Description = "Leave the current Multiplayer session via native cleanup and return to the main menu. Waits server-side for main_menu when waitMenuMs > 0.")]
    public static async Task<object> Leave(IRimBridgeContext ctx, int waitMenuMs = 15000)
    {
        var start = await ctx.MainThread.InvokeAsync<object>(() => InvokeHarness("Leave"));
        if (waitMenuMs <= 0 || !IsResultOk(start))
            return start;

        return await WaitUntilCore(ctx, "main_menu", waitMenuMs, null);
    }

    [Tool("mp_qa/action", Description = "Execute a real native synced gameplay action: set_speed, unforbid_supplies, place_stockpile, place_blueprint, draft_toggle, trigger_raid, caravan_start, caravan_dispatch, caravan_settle, save, or load_replay.")]
    public static Task<object> Action(
        IRimBridgeContext ctx,
        string action,
        int mapId = -1,
        string speed = "Normal",
        string defName = "Wall",
        string stuffDefName = "WoodLog",
        int count = 1,
        int width = 3,
        int height = 3,
        int limit = 12,
        string pawnName = "",
        bool? drafted = null,
        int destTile = -1,
        bool instant = false,
        int caravanId = -1,
        string saveName = "")
        => ctx.MainThread.InvokeAsync<object>(() =>
        {
            var key = (action ?? "").Trim().ToLowerInvariant();
            if (key == "save")
                return InvokeHarness("Save", saveName);
            if (key == "load_replay")
                return InvokeHarness("LoadReplay", saveName);

            var args = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["mapId"] = mapId,
                ["speed"] = speed,
                ["defName"] = defName,
                ["stuffDefName"] = stuffDefName,
                ["count"] = count,
                ["width"] = width,
                ["height"] = height,
                ["limit"] = limit,
                ["pawnName"] = pawnName,
                ["destTile"] = destTile,
                ["instant"] = instant,
                ["caravanId"] = caravanId
            };
            if (drafted.HasValue)
                args["drafted"] = drafted.Value;

            return InvokeHarness("RunAction", action, args);
        });

    [Tool("mp_qa/mouse", Description = "Feed the game's own input with mouse steps, one per frame: 'move X Y', 'down', 'up', 'rightdown', 'rightup', 'wait MS', separated by ';'. For drag and drop and held-button painting, which rimworld/click_ui_point can't reach. The real mouse isn't used, so it works in the background. X and Y are window pixels from the top left.")]
    public static async Task<object> Mouse(IRimBridgeContext ctx, string steps)
    {
        var at = Vector2.zero;
        var parsed = new List<(Action run, int waitMs)>();
        foreach (var text in (steps ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var step = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            switch (step)
            {
                case ["wait", var ms] when int.TryParse(ms, out var waitMs):
                    parsed.Add((null, Math.Clamp(waitMs, 0, 5000)));
                    break;
                case ["move", var x, var y] when int.TryParse(x, out var left) && int.TryParse(y, out var top):
                    // The game counts Y from the bottom
                    parsed.Add((() => InputSystem.QueueMouseMove(at = new Vector2(left, Screen.height - 1 - top)), 0));
                    break;
                case ["down" or "up" or "rightdown" or "rightup"]:
                    var button = step[0].StartsWith("right") ? 1 : 0;
                    var pressed = step[0].EndsWith("down");
                    parsed.Add((() => InputSystem.QueueMouseButton(button, pressed, at), 0));
                    break;
                default:
                    return new { ok = false, code = "invalid_step", message = $"Invalid step '{text}'. Nothing was sent." };
            }
        }

        // A button left down would swallow every later press
        parsed.Add((() => InputSystem.QueueMouseButton(0, false, at), 0));
        parsed.Add((() => InputSystem.QueueMouseButton(1, false, at), 0));

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await ctx.MainThread.InvokeAsync<object>(() =>
        {
            at = Input.mousePosition;
            var hand = new GameObject("MpQaMouse").AddComponent<MouseHand>();
            UnityEngine.Object.DontDestroyOnLoad(hand.gameObject); // A click can load a game
            hand.StartCoroutine(hand.Play(parsed, done));
            return null;
        });
        await done.Task;
        return new { ok = true, code = "sent", message = "Sent all steps." };
    }

    private sealed class MouseHand : MonoBehaviour
    {
        public IEnumerator Play(List<(Action run, int waitMs)> steps, TaskCompletionSource done)
        {
            Exception error = null;
            foreach (var (run, waitMs) in steps)
            {
                if (run == null)
                {
                    yield return new WaitForSecondsRealtime(waitMs / 1000f);
                    continue;
                }

                // The game reads the mouse right after this point, and forgets a press when the frame ends
                yield return new WaitForEndOfFrame();
                try { run(); }
                catch (Exception e) { error ??= e; } // Carry on, so the buttons are released
            }

            yield return new WaitForEndOfFrame(); // The game has handled the last step by now
            Destroy(gameObject);
            if (error == null) done.SetResult();
            else done.SetException(error);
        }
    }

    [Tool("mp_qa/wait_until", Description = "Block server-side until a condition is met (main_menu, playing_map, host_ready, players_playing, ticks_advanced, all_paused, walls_built, caravan_session_open, caravan_active, caravan_arrived, map_count_reached, hostiles_present, desynced) or timeoutMs expires. Use deltaTicks for relative ticks_advanced waits.")]
    public static Task<object> WaitUntil(
        IRimBridgeContext ctx,
        string condition,
        int timeoutMs = 20000,
        int mapId = -1,
        int minPlayers = 2,
        int targetTicks = 1,
        int deltaTicks = 0,
        int minWalls = 1,
        int minMaps = 2)
    {
        var args = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
        {
            ["mapId"] = mapId,
            ["minPlayers"] = minPlayers,
            ["targetTicks"] = targetTicks,
            ["deltaTicks"] = deltaTicks,
            ["minWalls"] = minWalls,
            ["minMaps"] = minMaps
        };
        return WaitUntilCore(ctx, condition, timeoutMs, args);
    }

    private static async Task<object> WaitUntilCore(
        IRimBridgeContext ctx,
        string condition,
        int timeoutMs,
        Dictionary<string, object> args)
    {
        timeoutMs = Math.Clamp(timeoutMs, 100, 120000);
        if (string.Equals(condition, "ticks_advanced", StringComparison.OrdinalIgnoreCase)
            && args != null
            && args.TryGetValue("deltaTicks", out var rawDelta)
            && Convert.ToInt32(rawDelta) > 0)
        {
            int mapId = args.TryGetValue("mapId", out var rawMap) ? Convert.ToInt32(rawMap) : -1;
            int baseline = await ctx.MainThread.InvokeAsync(() => ReadCurrentTicksCore(mapId));
            args["baselineTicks"] = baseline;
        }

        var sw = Stopwatch.StartNew();
        string lastDetail = "";

        while (true)
        {
            var (met, detail, available) = await ctx.MainThread.InvokeAsync(() => EvaluateConditionCore(condition, args));
            lastDetail = detail;

            if (!available)
                return new { ok = false, code = "harness_unavailable", message = detail, elapsedMs = sw.ElapsedMilliseconds };

            if (met)
            {
                var status = await ctx.MainThread.InvokeAsync<object>(ReadStatusCore);
                return new { ok = true, code = "condition_met", condition, detail, elapsedMs = sw.ElapsedMilliseconds, status };
            }

            if (sw.ElapsedMilliseconds >= timeoutMs)
            {
                var status = await ctx.MainThread.InvokeAsync<object>(ReadStatusCore);
                return new { ok = false, code = "timeout", condition, detail = lastDetail, elapsedMs = sw.ElapsedMilliseconds, status };
            }

            await Task.Delay(PollIntervalMs).ConfigureAwait(false);
        }
    }

    private static (bool Met, string Detail, bool Available) EvaluateConditionCore(string condition, Dictionary<string, object> args)
    {
        var harness = FindHarnessType();
        if (harness == null)
            return (false, "Multiplayer.Client.MpQaHarness is not loaded.", false);

        var method = harness.GetMethod("EvaluateCondition", Flags);
        if (method == null)
            return (false, "MpQaHarness.EvaluateCondition not found.", false);

        var raw = method.Invoke(null, new object[] { condition, args });
        if (raw == null)
            return (false, "EvaluateCondition returned null.", true);

        var t = raw.GetType();
        bool met = (bool)(t.GetField("Item1")?.GetValue(raw) ?? false);
        string detail = t.GetField("Item2")?.GetValue(raw)?.ToString() ?? "";
        return (met, detail, true);
    }

    private static int ReadCurrentTicksCore(int mapId)
    {
        var harness = FindHarnessType();
        var method = harness?.GetMethod("ReadCurrentTicks", Flags);
        return method?.Invoke(null, new object[] { mapId }) is int ticks ? ticks : 0;
    }

    private static object ReadStatusCore()
    {
        var harness = FindHarnessType();
        if (harness == null)
            return new { ok = false, available = false, code = "harness_unavailable", message = "Multiplayer.Client.MpQaHarness is not loaded." };

        var method = harness.GetMethod("CaptureStatus", Flags);
        if (method == null)
            return new { ok = false, available = false, code = "method_missing", message = "MpQaHarness.CaptureStatus not found." };

        return method.Invoke(null, null);
    }

    private static object InvokeHarness(string methodName, params object[] args)
    {
        var harness = FindHarnessType();
        if (harness == null)
            return new { ok = false, code = "harness_unavailable", message = "Multiplayer.Client.MpQaHarness is not loaded." };

        var method = harness.GetMethod(methodName, Flags);
        if (method == null)
            return new { ok = false, code = "method_missing", message = $"MpQaHarness.{methodName} not found." };

        var raw = method.Invoke(null, args);
        if (raw == null)
            return new { ok = false, code = "null_result", message = $"MpQaHarness.{methodName} returned null." };

        var t = raw.GetType();
        return new
        {
            ok = (bool)(t.GetProperty("Ok")?.GetValue(raw) ?? false),
            code = t.GetProperty("Code")?.GetValue(raw)?.ToString() ?? "unknown",
            message = t.GetProperty("Message")?.GetValue(raw)?.ToString() ?? "",
            data = t.GetProperty("Data")?.GetValue(raw)
        };
    }

    private static bool IsResultOk(object result)
    {
        if (result == null) return false;
        var prop = result.GetType().GetProperty("ok") ?? result.GetType().GetProperty("Ok");
        return prop?.GetValue(result) is true;
    }

    private static Type FindHarnessType() =>
        AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && a.GetName().Name == "Multiplayer")
            .Select(a => a.GetType("Multiplayer.Client.MpQaHarness", false))
            .FirstOrDefault(t => t != null);
}
