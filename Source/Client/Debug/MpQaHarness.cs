using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using LudeonTK;
using Multiplayer.Client.AsyncTime;
using Multiplayer.Client.Persistent;
using Multiplayer.Client.Util;
using Multiplayer.Common;
using RimWorld;
using RimWorld.Planet;
using Steamworks;
using Verse;
using Verse.Steam;

namespace Multiplayer.Client
{
    /// <summary>
    /// In-game Multiplayer QA harness used by both the dev debug menu and the RimBridge QA companion.
    /// Every gameplay mutation goes through existing native/synced Multiplayer paths so wire protocol stays unchanged.
    /// </summary>
    public static class MpQaHarness
    {
        public sealed class Result
        {
            public bool Ok { get; set; }
            public string Code { get; set; } = "ok";
            public string Message { get; set; } = "";
            public Dictionary<string, object> Data { get; set; } = new();

            public static Result Success(string code, string message = "", Dictionary<string, object> data = null) =>
                new() { Ok = true, Code = code, Message = message, Data = data ?? new Dictionary<string, object>() };

            public static Result Fail(string code, string message, Dictionary<string, object> data = null) =>
                new() { Ok = false, Code = code, Message = message, Data = data ?? new Dictionary<string, object>() };
        }

        public static Dictionary<string, object> CaptureStatus()
        {
            var session = Multiplayer.session;
            var localServer = Multiplayer.LocalServer;
            var game = Multiplayer.game;
            var gameComp = game?.gameComp;
            var worldTime = game?.asyncWorldTimeComp;
            var maps = Current.Game != null ? Find.Maps : null;

            var players = session?.players?.Select(p => new Dictionary<string, object>
            {
                ["id"] = p.id,
                ["username"] = p.username,
                ["status"] = p.status.ToString(),
                ["type"] = p.type.ToString(),
                ["factionId"] = p.factionId
            }).ToList();

            var mapClocks = game?.asyncTimeComps?
                .OrderBy(c => c.map?.uniqueID ?? -1)
                .Select(c => new Dictionary<string, object>
                {
                    ["mapId"] = c.map?.uniqueID ?? -1,
                    ["ticks"] = c.mapTicks,
                    ["desiredTimeSpeed"] = c.DesiredTimeSpeed.ToString(),
                    ["rateMultiplier"] = c.TickRateMultiplier(c.DesiredTimeSpeed)
                }).ToList();

            var pawns = new List<Dictionary<string, object>>();
            int zonesCount = 0;
            int blueprintsCount = 0;
            int wallsCount = 0;
            int hostilePawnsCount = 0;

            if (maps != null)
            {
                foreach (var map in maps.OrderBy(m => m.uniqueID))
                {
                    zonesCount += map.zoneManager?.AllZones?.Count ?? 0;
                    blueprintsCount += map.listerThings?.ThingsInGroup(ThingRequestGroup.Blueprint)?.Count ?? 0;
                    wallsCount += map.listerBuildings?.allBuildingsColonist?.Count(b => b.def == ThingDefOf.Wall) ?? 0;

                    var mapPawns = map.mapPawns?.AllPawnsSpawned;
                    if (mapPawns == null) continue;

                    foreach (var p in mapPawns.OrderBy(x => x.thingIDNumber))
                    {
                        if (p.HostileTo(Faction.OfPlayer) && !p.Dead && !p.Downed)
                            hostilePawnsCount++;

                        if (!p.IsColonistPlayerControlled) continue;

                        pawns.Add(new Dictionary<string, object>
                        {
                            ["id"] = p.thingIDNumber,
                            ["name"] = p.LabelShortCap ?? p.ThingID,
                            ["mapId"] = map.uniqueID,
                            ["x"] = p.Position.x,
                            ["z"] = p.Position.z,
                            ["drafted"] = p.Drafted,
                            ["jobDef"] = p.CurJobDef?.defName ?? "",
                            ["downed"] = p.Downed,
                            ["dead"] = p.Dead
                        });
                    }
                }
            }

            var caravans = Current.Game != null && Find.WorldObjects != null
                ? Find.WorldObjects.Caravans
                    .Where(c => c.Faction == Faction.OfPlayer)
                    .OrderBy(c => c.ID)
                    .Select(c => new Dictionary<string, object>
                    {
                        ["id"] = c.ID,
                        ["tile"] = (int)c.Tile,
                        ["pawns"] = c.PawnsListForReading.Count,
                        ["moving"] = c.pather?.Moving == true
                    }).ToList()
                : new List<Dictionary<string, object>>();

            var desynced = session?.desynced;
            var worldTicks = worldTime?.worldTicks;
            var stateDigest = ComputeStateDigest(worldTicks, mapClocks, pawns, zonesCount, blueprintsCount, wallsCount, caravans, hostilePawnsCount, desynced);

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["protocolVersion"] = MpVersion.Protocol,
                ["version"] = MpVersion.Version,
                ["assemblyMvid"] = typeof(Multiplayer).Module.ModuleVersionId.ToString(),
                ["programState"] = Current.ProgramState.ToString(),
                ["pendingLongEvent"] = LongEventHandler.AnyEventNowOrWaiting,
                ["sessionActive"] = session != null,
                ["isReplay"] = session == null ? null : (object)Multiplayer.IsReplay,
                ["hosting"] = localServer != null,
                ["hostReady"] = localServer?.running == true && session?.dataSnapshot != null,
                ["steamInitialized"] = SteamManager.Initialized,
                ["steamId"] = SteamManager.Initialized ? SteamUser.GetSteamID().m_SteamID.ToString(CultureInfo.InvariantCulture) : null,
                ["desynced"] = desynced,
                ["playerId"] = session?.playerId,
                ["username"] = Multiplayer.username,
                ["myFactionId"] = session?.myFactionId,
                ["asyncTime"] = gameComp?.asyncTime,
                ["multifaction"] = gameComp?.multifaction,
                ["players"] = players,
                ["worldTicks"] = worldTicks,
                ["desiredTimeSpeed"] = worldTime?.DesiredTimeSpeed.ToString(),
                ["currentMapId"] = Current.Game?.CurrentMap?.uniqueID,
                ["mapCount"] = maps?.Count ?? 0,
                ["ticksGame"] = Current.Game != null ? Find.TickManager?.TicksGame : (int?)null,
                ["mapClocks"] = mapClocks,
                ["pawns"] = pawns,
                ["zonesCount"] = zonesCount,
                ["blueprintsCount"] = blueprintsCount,
                ["wallsCount"] = wallsCount,
                ["caravans"] = caravans,
                ["hostilePawnsCount"] = hostilePawnsCount,
                ["stateDigest"] = stateDigest,
                ["windows"] = Find.WindowStack?.Windows?.Select(w => w.GetType().FullName).ToList()
            };
        }

        public static Result QuickTestSetup()
        {
            if (LongEventHandler.AnyEventNowOrWaiting)
                return Result.Fail("busy_long_event", "A long event is still active; wait before starting quicktest.");

            if (Current.ProgramState == ProgramState.Playing && Find.Maps.Count > 0)
            {
                return Result.Success("already_playing", "Playable map already loaded.", new Dictionary<string, object>
                {
                    ["mapCount"] = Find.Maps.Count,
                    ["ticksGame"] = Find.TickManager?.TicksGame ?? 0
                });
            }

            if (Current.ProgramState != ProgramState.Entry || Current.Game != null)
                return Result.Fail("invalid_state", $"Expected Entry or Playing state, got {Current.ProgramState}.");

            LongEventHandler.QueueLongEvent(() =>
            {
                Root_Play.SetupForQuickTestPlay();
                PageUtility.InitGameStart();
            }, "GeneratingMap", doAsynchronously: true, exceptionHandler: GameAndMapInitExceptionHandlers.ErrorWhileGeneratingMap);

            return Result.Success("quicktest_started", "Queued vanilla quicktest colony generation.");
        }

        public static Result Host(
            string username = "MpQaHost",
            string bindAddress = "127.0.0.1",
            int port = 30502,
            bool asyncTime = false,
            bool multifaction = false,
            bool devMode = true,
            bool desyncTraces = false,
            bool syncConfigs = true,
            bool steam = false,
            bool autoAcceptSteam = true)
        {
            var err = steam
                ? ValidateUsername(username)
                : ValidateConnection(username, bindAddress, port);
            if (err != null) return Result.Fail("invalid_argument", err);

            if (steam && !SteamManager.Initialized)
                return Result.Fail("steam_not_initialized", "Steam must be running and initialized to host over Steam.");

            bool fromReplay = Multiplayer.IsReplay;
            if (Multiplayer.session != null && !fromReplay)
                return Result.Fail("session_active", "Leave the current Multiplayer session before hosting.");
            if (fromReplay && (Multiplayer.LocalServer != null || Multiplayer.session?.desynced != false))
                return Result.Fail("invalid_replay", "Load a non-desynced replay without a server before hosting.");
            if (Current.ProgramState != ProgramState.Playing || Find.Maps.Count == 0 || LongEventHandler.AnyEventNowOrWaiting)
                return Result.Fail("not_ready_to_host", "Wait until a playable map is loaded and no long event is active.");

            var settings = new ServerSettings
            {
                gameName = "MpQa Session",
                direct = !steam,
                directAddress = steam ? "" : $"{bindAddress}:{port}",
                lan = false,
                steam = steam,
                arbiter = false,
                syncConfigs = syncConfigs,
                asyncTime = asyncTime,
                multifaction = multifaction,
                desyncTraces = desyncTraces,
                debugMode = devMode,
                devModeScope = devMode ? DevModeScope.Everyone : DevModeScope.HostOnly,
                pauseOnJoin = true,
                pauseOnDesync = true
            };

            if (steam && autoAcceptSteam)
                Multiplayer.settings.autoAcceptSteam = true;

            Multiplayer.username = username;
            bool accepted;
            if (fromReplay)
            {
                // HostWindow.HostProgrammatically calls HostUtil.HostServer(settings, false);
                // for replays we use the same native replay-host path.
                accepted = HostReplayInternal(settings);
            }
            else
            {
                accepted = HostWindow.HostProgrammatically(settings);
            }

            if (!accepted)
            {
                var target = steam ? "Steam P2P" : $"{bindAddress}:{port}";
                return Result.Fail("hosting_rejected", $"Host rejected bind on {target}.");
            }

            string hostSteamId = steam ? SteamUser.GetSteamID().m_SteamID.ToString(CultureInfo.InvariantCulture) : null;
            var data = new Dictionary<string, object>
            {
                ["transport"] = steam ? "steam" : "direct",
                ["steam"] = steam,
                ["hostSteamId"] = hostSteamId,
                ["username"] = username,
                ["asyncTime"] = asyncTime,
                ["multifaction"] = multifaction,
                ["devMode"] = devMode,
                ["fromReplay"] = fromReplay
            };
            if (!steam)
            {
                data["address"] = bindAddress;
                data["port"] = port;
            }

            var message = steam
                ? $"Hosting started over Steam (hostSteamId={hostSteamId})."
                : $"Hosting started on {bindAddress}:{port}.";
            return Result.Success("hosting_started", message, data);
        }

        public static Result Join(string address = "127.0.0.1", int port = 30502, string username = "MpQaClient", string steamId = null)
        {
            if (TryParseSteamTarget(steamId, address, out ulong targetSteamId, out string steamErr))
            {
                if (steamErr != null)
                    return Result.Fail("invalid_argument", steamErr);

                var userErr = ValidateUsername(username);
                if (userErr != null) return Result.Fail("invalid_argument", userErr);

                if (!SteamManager.Initialized)
                    return Result.Fail("steam_not_initialized", "Steam must be running and initialized to join over Steam.");

                if (Multiplayer.session != null)
                    return Result.Fail("session_active", "Leave the current Multiplayer session before joining.");
                if (Current.ProgramState != ProgramState.Entry || Current.Game != null)
                    return Result.Fail("not_at_main_menu", "Return to the main menu before joining.");

                Multiplayer.username = username;
                var steamConnector = ConnectorRegistry.Steam(new CSteamID(targetSteamId));
                ClientUtil.TryConnectWithWindow(steamConnector, false);

                string steamIdStr = targetSteamId.ToString(CultureInfo.InvariantCulture);
                return Result.Success("joining_started", $"Connecting via Steam to {steamIdStr} as {username}.", new Dictionary<string, object>
                {
                    ["transport"] = "steam",
                    ["steamId"] = steamIdStr,
                    ["username"] = username
                });
            }

            var err = ValidateConnection(username, address, port);
            if (err != null) return Result.Fail("invalid_argument", err);

            if (Multiplayer.session != null)
                return Result.Fail("session_active", "Leave the current Multiplayer session before joining.");
            if (Current.ProgramState != ProgramState.Entry || Current.Game != null)
                return Result.Fail("not_at_main_menu", "Return to the main menu before joining.");

            Multiplayer.username = username;
            var connector = ConnectorRegistry.LiteNet(address, port);
            ClientUtil.TryConnectWithWindow(connector, false);

            return Result.Success("joining_started", $"Connecting to {address}:{port} as {username}.", new Dictionary<string, object>
            {
                ["transport"] = "direct",
                ["address"] = address,
                ["port"] = port,
                ["username"] = username
            });
        }

        public static Result Leave()
        {
            bool hasDisconnectWindow = Find.WindowStack?.Windows?.Any(w => w is DisconnectedWindow) == true;
            if (Multiplayer.session == null && Multiplayer.LocalServer == null && !hasDisconnectWindow)
                return Result.Success("already_idle", "No active Multiplayer session.");

            Multiplayer.StopMultiplayerAndClearAllWindows();
            GenScene.GoToMainMenu();
            return Result.Success("leaving_started", "Stopped Multiplayer session and returning to main menu.");
        }

        public static Result Save(string saveName)
        {
            if (!IsLivePlayingSession(out var reason))
                return Result.Fail("not_in_live_session", reason);
            if (!TryGetSaveFile(saveName, out var file, out var nameErr))
                return Result.Fail("invalid_save_name", nameErr);

            var game = Multiplayer.game;
            if (game.asyncWorldTimeComp.DesiredTimeSpeed != TimeSpeed.Paused)
                return Result.Fail("not_paused", "Pause world time before saving.");
            if (game.gameComp.asyncTime && game.asyncTimeComps.Any(c => c.DesiredTimeSpeed != TimeSpeed.Paused))
                return Result.Fail("map_not_paused", "Pause every async map clock before saving.");
            if (file.Exists || File.Exists(Path.Combine(file.DirectoryName ?? "", saveName + ".tmp.zip")))
                return Result.Fail("save_exists", $"Save '{saveName}' already exists.");

            Autosaving.SaveGameToFile_Overwrite(saveName, false);
            file.Refresh();

            if (!file.Exists || file.Length == 0)
                return Result.Fail("save_failed", $"Save '{saveName}' was not created.");

            return Result.Success("save_verified", $"Saved '{saveName}'.", new Dictionary<string, object>
            {
                ["saveName"] = saveName,
                ["path"] = file.FullName,
                ["bytes"] = file.Length
            });
        }

        public static Result LoadReplay(string saveName)
        {
            if (Multiplayer.session != null || Current.ProgramState != ProgramState.Entry || Current.Game != null)
                return Result.Fail("not_at_main_menu", "Return to the main menu with no active session before loading.");
            if (!TryGetSaveFile(saveName, out var file, out var nameErr))
                return Result.Fail("invalid_save_name", nameErr);
            if (!file.Exists)
                return Result.Fail("save_not_found", $"Save '{saveName}' does not exist.");

            Replay.LoadReplay(file, true, null, null, "MpLoading", false);
            return Result.Success("replay_loading", $"Loading replay '{saveName}'.", new Dictionary<string, object>
            {
                ["saveName"] = saveName,
                ["path"] = file.FullName
            });
        }

        public static Result RunAction(string action, Dictionary<string, object> args = null)
        {
            args ??= new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(action))
                return Result.Fail("invalid_action", "Action name is required.");

            switch (action.Trim().ToLowerInvariant())
            {
                case "set_speed":
                    return ActionSetSpeed(args);
                case "unforbid_supplies":
                    return ActionUnforbidSupplies(args);
                case "place_stockpile":
                    return ActionPlaceStockpile(args);
                case "place_blueprint":
                    return ActionPlaceBlueprint(args);
                case "draft_toggle":
                    return ActionDraftToggle(args);
                case "trigger_raid":
                    return ActionTriggerRaid(args);
                case "caravan_start":
                    return ActionCaravanStart(args);
                case "caravan_dispatch":
                    return ActionCaravanDispatch(args);
                case "caravan_settle":
                    return ActionCaravanSettle(args);
                default:
                    return Result.Fail("unknown_action", $"Unknown action '{action}'.");
            }
        }

        public static (bool Met, string Detail) EvaluateCondition(string condition, Dictionary<string, object> args = null)
        {
            args ??= new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            var key = (condition ?? "").Trim().ToLowerInvariant();
            var session = Multiplayer.session;
            var localServer = Multiplayer.LocalServer;
            var game = Multiplayer.game;

            switch (key)
            {
                case "main_menu":
                    return (Current.ProgramState == ProgramState.Entry && Current.Game == null && session == null,
                        $"programState={Current.ProgramState}, session={session != null}");
                case "playing_map":
                    return (Current.ProgramState == ProgramState.Playing && Find.Maps.Count > 0 && !LongEventHandler.AnyEventNowOrWaiting,
                        $"programState={Current.ProgramState}, maps={Find.Maps?.Count ?? 0}, longEvent={LongEventHandler.AnyEventNowOrWaiting}");
                case "host_ready":
                    bool ready = localServer?.running == true && session?.dataSnapshot != null && !LongEventHandler.AnyEventNowOrWaiting;
                    return (ready, $"serverRunning={localServer?.running == true}, snapshot={session?.dataSnapshot != null}, longEvent={LongEventHandler.AnyEventNowOrWaiting}");
                case "players_playing":
                    int minPlayers = GetInt(args, "minPlayers", 2);
                    int playing = session?.players?.Count(p => p.status == PlayerStatus.Playing) ?? 0;
                    return (playing >= minPlayers && session?.desynced == false, $"playing={playing}/{minPlayers}, desynced={session?.desynced}");
                case "ticks_advanced":
                    int mapId = GetInt(args, "mapId", -1);
                    int deltaTicks = GetInt(args, "deltaTicks", 0);
                    int baselineTicks = GetInt(args, "baselineTicks", 0);
                    int targetTicks = deltaTicks > 0 ? baselineTicks + deltaTicks : GetInt(args, "targetTicks", 1);
                    int curTicks = ReadCurrentTicks(mapId);
                    return (curTicks >= targetTicks, $"ticks={curTicks}/{targetTicks} (mapId={mapId})");
                case "all_paused":
                    bool worldPaused = game?.asyncWorldTimeComp?.DesiredTimeSpeed == TimeSpeed.Paused;
                    bool mapsPaused = game?.gameComp?.asyncTime != true || (game.asyncTimeComps?.All(c => c.DesiredTimeSpeed == TimeSpeed.Paused) ?? true);
                    return (worldPaused && mapsPaused, $"worldPaused={worldPaused}, mapsPaused={mapsPaused}");
                case "walls_built":
                    int minWalls = GetInt(args, "minWalls", 1);
                    int builtMapId = GetInt(args, "mapId", -1);
                    var wallMap = ResolveMap(builtMapId);
                    int wallCount = wallMap?.listerBuildings?.allBuildingsColonist?.Count(b => b.def == ThingDefOf.Wall) ?? 0;
                    return (wallCount >= minWalls, $"walls={wallCount}/{minWalls}");
                case "caravan_session_open":
                    var csMap = ResolveMap(GetInt(args, "mapId", -1));
                    bool open = csMap?.MpComp()?.sessionManager?.GetFirstOfType<CaravanFormingSession>() != null;
                    return (open, $"caravanSessionOpen={open}");
                case "caravan_active":
                    int caravanCount = Find.WorldObjects?.Caravans?.Count(c => c.Faction == Faction.OfPlayer) ?? 0;
                    return (caravanCount >= 1, $"playerCaravans={caravanCount}");
                case "caravan_arrived":
                    var arrived = Find.WorldObjects?.Caravans?
                        .FirstOrDefault(c => c.Faction == Faction.OfPlayer && c.pather?.Moving != true && TileFinder.IsValidTileForNewSettlement(c.Tile));
                    return (arrived != null, arrived != null ? $"caravan={arrived.ID} arrived at tile {(int)arrived.Tile}" : "no arrived settleable caravan");
                case "map_count_reached":
                    int minMaps = GetInt(args, "minMaps", 2);
                    int mapCount = Find.Maps?.Count ?? 0;
                    return (mapCount >= minMaps && !LongEventHandler.AnyEventNowOrWaiting, $"maps={mapCount}/{minMaps}");
                case "hostiles_present":
                    var hMap = ResolveMap(GetInt(args, "mapId", -1));
                    int hostiles = hMap?.mapPawns?.AllPawnsSpawned?.Count(p => p.HostileTo(Faction.OfPlayer) && !p.Dead) ?? 0;
                    return (hostiles >= 1, $"hostiles={hostiles}");
                case "desynced":
                    return (session?.desynced == true, $"desynced={session?.desynced}");
                default:
                    return (false, $"unknown condition '{condition}'");
            }
        }

        [DebugAction(MpDebugActions.MultiplayerCategory, "QA: Trigger small raid", actionType = DebugActionType.Action, allowedGameStates = AllowedGameStates.PlayingOnMap)]
        public static void DebugTriggerSmallRaid()
        {
            var map = Find.CurrentMap;
            if (map == null) return;

            var parms = StorytellerUtility.DefaultParmsNow(IncidentCategoryDefOf.ThreatBig, map);
            parms.points = Math.Max(parms.points, 350f);
            parms.forced = true;
            IncidentDefOf.RaidEnemy.Worker.TryExecute(parms);
        }

        private static Result ActionSetSpeed(Dictionary<string, object> args)
        {
            if (!IsLivePlayingSession(out var reason))
                return Result.Fail("not_in_live_session", reason);

            string speedStr = GetString(args, "speed", "Normal");
            int mapId = GetInt(args, "mapId", -1);

            if (!TryParseSpeed(speedStr, out var parsed))
                return Result.Fail("invalid_speed", "Use Paused, Normal, Fast, Superfast, Ultrafast, or Hyperspeed.");

            var gameComp = Multiplayer.game.gameComp;
            if (gameComp.IsLowestWins)
                return Result.Fail("lowest_wins_active", "Direct speed change requires lowest-wins voting disabled.");
            if (mapId >= 0 && !gameComp.asyncTime)
                return Result.Fail("async_time_disabled", "Explicit mapId requires asyncTime enabled.");

            ITickable tickable = mapId < 0
                ? Multiplayer.AsyncWorldTime
                : Multiplayer.game.asyncTimeComps.FirstOrDefault(c => c.map?.uniqueID == mapId);

            if (tickable == null)
                return Result.Fail("clock_not_found", $"Clock for mapId={mapId} not found.");

            MpTimeControls.SendTimeChange(tickable, parsed);
            return Result.Success("speed_submitted", $"Submitted speed {speedStr} for mapId={mapId}.", new Dictionary<string, object>
            {
                ["speed"] = speedStr,
                ["mapId"] = mapId
            });
        }

        private static Result ActionUnforbidSupplies(Dictionary<string, object> args)
        {
            var map = ResolveMap(GetInt(args, "mapId", -1));
            if (map == null) return Result.Fail("no_map", "No playable map.");

            int limit = Math.Max(1, GetInt(args, "limit", 12));
            var items = map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver)
                .Where(t => t.Spawned && t.IsForbidden(Faction.OfPlayer))
                .OrderBy(t => t.thingIDNumber)
                .Take(limit)
                .ToList();

            int count = 0;
            foreach (var item in items)
            {
                var comp = item.TryGetComp<CompForbiddable>();
                if (comp == null) continue;
                comp.Forbidden = false;
                count++;
            }

            return Result.Success("unforbid_submitted", $"Unforbade {count} items.", new Dictionary<string, object>
            {
                ["count"] = count,
                ["mapId"] = map.uniqueID
            });
        }

        private static Result ActionPlaceStockpile(Dictionary<string, object> args)
        {
            var map = ResolveMap(GetInt(args, "mapId", -1));
            if (map == null) return Result.Fail("no_map", "No playable map.");

            int width = Math.Max(1, Math.Min(10, GetInt(args, "width", 3)));
            int height = Math.Max(1, Math.Min(10, GetInt(args, "height", 3)));
            var designator = new Designator_ZoneAddStockpile_Resources();

            if (!TryFindClearRect(map, width, height, cell => designator.CanDesignateCell(cell).Accepted, out var cells))
                return Result.Fail("no_clear_rect", $"Could not find a {width}x{height} clear stockpile rect.");

            Current.Game.CurrentMap = map;
            designator.DesignateMultiCell(cells);

            var first = cells[0];
            return Result.Success("stockpile_submitted", $"Designated {cells.Count}-cell stockpile at ({first.x},{first.z}).", new Dictionary<string, object>
            {
                ["mapId"] = map.uniqueID,
                ["x"] = first.x,
                ["z"] = first.z,
                ["cells"] = cells.Count
            });
        }

        private static Result ActionPlaceBlueprint(Dictionary<string, object> args)
        {
            var map = ResolveMap(GetInt(args, "mapId", -1));
            if (map == null) return Result.Fail("no_map", "No playable map.");

            string defName = GetString(args, "defName", "Wall");
            string stuffName = GetString(args, "stuffDefName", "WoodLog");
            int count = Math.Max(1, Math.Min(10, GetInt(args, "count", 1)));

            var buildable = DefDatabase<BuildableDef>.GetNamedSilentFail(defName);
            if (buildable == null)
                return Result.Fail("unknown_def", $"Unknown BuildableDef '{defName}'.");

            var designator = new Designator_Build(buildable);
            if (buildable.MadeFromStuff)
            {
                var stuff = DefDatabase<ThingDef>.GetNamedSilentFail(stuffName) ?? ThingDefOf.WoodLog;
                designator.SetStuffDef(stuff);
            }

            if (!TryFindClearCells(map, count, cell => designator.CanDesignateCell(cell).Accepted, out var cells))
                return Result.Fail("no_buildable_cell", $"Could not find {count} buildable cells for {defName}.");

            Current.Game.CurrentMap = map;
            foreach (var cell in cells)
                designator.DesignateSingleCell(cell);

            return Result.Success("blueprint_submitted", $"Placed {cells.Count} blueprint(s) for {defName}.", new Dictionary<string, object>
            {
                ["mapId"] = map.uniqueID,
                ["defName"] = defName,
                ["count"] = cells.Count,
                ["cells"] = cells.Select(c => new Dictionary<string, object> { ["x"] = c.x, ["z"] = c.z }).ToList()
            });
        }

        private static Result ActionDraftToggle(Dictionary<string, object> args)
        {
            var map = ResolveMap(GetInt(args, "mapId", -1));
            if (map == null) return Result.Fail("no_map", "No playable map.");

            string pawnName = GetString(args, "pawnName", "");
            var pawn = map.mapPawns.FreeColonistsSpawned
                .Where(p => !p.Dead && !p.Downed && p.drafter != null)
                .OrderBy(p => p.thingIDNumber)
                .FirstOrDefault(p => string.IsNullOrEmpty(pawnName) || string.Equals(p.LabelShortCap, pawnName, StringComparison.OrdinalIgnoreCase));

            if (pawn == null)
                return Result.Fail("pawn_not_found", "No eligible colonist found for drafting.");

            bool target = args.TryGetValue("drafted", out var raw) && raw != null
                ? Convert.ToBoolean(raw, CultureInfo.InvariantCulture)
                : !pawn.Drafted;

            pawn.drafter.Drafted = target;
            return Result.Success("draft_submitted", $"Set {pawn.LabelShortCap} drafted={target}.", new Dictionary<string, object>
            {
                ["pawnId"] = pawn.thingIDNumber,
                ["pawnName"] = pawn.LabelShortCap,
                ["drafted"] = target
            });
        }

        private static Result ActionTriggerRaid(Dictionary<string, object> args)
        {
            var map = ResolveMap(GetInt(args, "mapId", -1));
            if (map == null) return Result.Fail("no_map", "No playable map.");

            if (Multiplayer.Client != null)
            {
                if (!Multiplayer.GameComp.debugMode)
                    return Result.Fail("dev_mode_required", "Triggering a raid in Multiplayer requires devMode enabled.");

                // Route through Multiplayer's native DebugSync so all peers execute the raid in lockstep.
                DebugSync.SendCmd(DebugSource.Tree, 0, "Actions@\\QA: Trigger small raid@Multiplayer", map);
                return Result.Success("raid_submitted", "Dispatched synced QA raid via DebugSync.", new Dictionary<string, object>
                {
                    ["mapId"] = map.uniqueID
                });
            }

            DebugTriggerSmallRaid();
            return Result.Success("raid_executed", "Executed local QA raid.");
        }

        private static Result ActionCaravanStart(Dictionary<string, object> args)
        {
            if (!IsLivePlayingSession(out var reason))
                return Result.Fail("not_in_live_session", reason);

            var map = ResolveMap(GetInt(args, "mapId", -1));
            if (map == null) return Result.Fail("no_map", "No playable map.");

            if (map.MpComp().sessionManager.GetFirstOfType<CaravanFormingSession>() != null)
                return Result.Success("caravan_session_exists", "CaravanFormingSession already active.", new Dictionary<string, object> { ["mapId"] = map.uniqueID });

            DialogFormCaravanCtorPatch.StartFormingCaravan(Faction.OfPlayer, map);
            return Result.Success("caravan_start_submitted", "Submitted native CaravanFormingSession start.", new Dictionary<string, object>
            {
                ["mapId"] = map.uniqueID
            });
        }

        private static Result ActionCaravanDispatch(Dictionary<string, object> args)
        {
            if (!IsLivePlayingSession(out var reason))
                return Result.Fail("not_in_live_session", reason);

            var map = ResolveMap(GetInt(args, "mapId", -1));
            if (map == null) return Result.Fail("no_map", "No playable map.");

            var session = map.MpComp().sessionManager.GetFirstOfType<CaravanFormingSession>();
            if (session == null)
                return Result.Fail("no_caravan_session", "Call caravan_start and wait for caravan_session_open first.");

            string pawnName = GetString(args, "pawnName", "");
            int destTileInt = GetInt(args, "destTile", -1);
            bool instant = GetBool(args, "instant", false);

            var pawnTransferable = session.transferables
                .Where(t => t.AnyThing is Pawn p && p.IsColonistPlayerControlled && !p.Dead && !p.Downed)
                .OrderBy(t => t.AnyThing.thingIDNumber)
                .FirstOrDefault(t => string.IsNullOrEmpty(pawnName) || string.Equals(t.AnyThing.LabelShortCap, pawnName, StringComparison.OrdinalIgnoreCase));

            if (pawnTransferable == null)
                return Result.Fail("no_eligible_colonist", "No eligible colonist found in caravan transferables.");

            SyncFields.SyncTradeableCount.DoSync(new MpTransferableReference(session, pawnTransferable), 1);

            PlanetTile destTile = destTileInt >= 0 ? (PlanetTile)destTileInt : FindWalkableNeighborTile(map.Tile);
            if (!destTile.Valid)
                return Result.Fail("no_destination_tile", "Could not find a walkable destination tile near the colony.");

            session.ChooseRoute(destTile);
            if (instant && Multiplayer.GameComp.debugMode)
                session.DebugTryFormCaravanInstantly();
            else
                session.TryFormAndSendCaravan();

            return Result.Success("caravan_dispatched", $"Dispatched caravan with {pawnTransferable.AnyThing.LabelShortCap} to tile {(int)destTile}.", new Dictionary<string, object>
            {
                ["mapId"] = map.uniqueID,
                ["pawnName"] = pawnTransferable.AnyThing.LabelShortCap,
                ["destTile"] = (int)destTile,
                ["instant"] = instant
            });
        }

        private static Result ActionCaravanSettle(Dictionary<string, object> args)
        {
            if (!IsLivePlayingSession(out var reason))
                return Result.Fail("not_in_live_session", reason);

            int caravanId = GetInt(args, "caravanId", -1);
            var caravan = Find.WorldObjects?.Caravans?
                .Where(c => c.Faction == Faction.OfPlayer)
                .OrderBy(c => c.ID)
                .FirstOrDefault(c => caravanId < 0 || c.ID == caravanId);

            if (caravan == null)
                return Result.Fail("no_caravan", "No active player caravan found.");

            var canSettle = TileFinder.IsValidTileForNewSettlement(caravan.Tile);
            if (!canSettle)
                return Result.Fail("tile_not_settleable", $"Caravan tile {(int)caravan.Tile} cannot be settled.");

            SettleInEmptyTileUtility.Settle(caravan);
            return Result.Success("caravan_settle_submitted", $"Submitted settle for caravan {caravan.ID} at tile {(int)caravan.Tile}.", new Dictionary<string, object>
            {
                ["caravanId"] = caravan.ID,
                ["tile"] = (int)caravan.Tile
            });
        }

        private static bool HostReplayInternal(ServerSettings settings)
        {
            if (settings.direct && settings.TryParseEndpoints(out _) != null)
                return false;

            var tryStart = typeof(HostWindow).GetMethod("TryStartLocalServer",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            if (tryStart == null || tryStart.Invoke(null, new object[] { settings }) is not true)
                return false;

            HostUtil.HostServer(settings, true);
            return true;
        }

        private static bool IsLivePlayingSession(out string reason)
        {
            var session = Multiplayer.session;
            if (session == null || Multiplayer.Client == null || Multiplayer.Client.State != ConnectionStateEnum.ClientPlaying)
            {
                reason = "Join a live Multiplayer session first.";
                return false;
            }
            if (session.desynced)
            {
                reason = "Session is desynced.";
                return false;
            }
            if (Multiplayer.IsReplay)
            {
                reason = "Cannot run live action during replay.";
                return false;
            }
            reason = null;
            return true;
        }

        private static Map ResolveMap(int mapId)
        {
            if (Current.Game == null || Find.Maps == null || Find.Maps.Count == 0)
                return null;
            if (mapId >= 0)
                return Find.Maps.FirstOrDefault(m => m.uniqueID == mapId);
            return Find.CurrentMap ?? Find.Maps[0];
        }

        public static int ReadCurrentTicks(int mapId)
        {
            if (Multiplayer.game != null)
            {
                if (mapId >= 0)
                {
                    var comp = Multiplayer.game.asyncTimeComps?.FirstOrDefault(c => c.map?.uniqueID == mapId);
                    if (comp != null) return comp.mapTicks;
                }
                return Multiplayer.game.asyncWorldTimeComp?.worldTicks ?? 0;
            }
            return Find.TickManager?.TicksGame ?? 0;
        }

        private static bool TryParseSpeed(string speed, out TimeSpeed parsed)
        {
            if (string.Equals(speed, "Hyperspeed", StringComparison.OrdinalIgnoreCase))
            {
                parsed = MpTimeSpeed.Hyperspeed;
                return true;
            }
            return Enum.TryParse(speed, true, out parsed) && parsed >= TimeSpeed.Paused && parsed <= MpTimeSpeed.Hyperspeed;
        }

        private static bool TryFindClearRect(Map map, int width, int height, Func<IntVec3, bool> predicate, out List<IntVec3> cells)
        {
            var center = map.mapPawns.FreeColonistsSpawned.FirstOrDefault()?.Position ?? map.Center;
            for (int radius = 3; radius <= 30; radius += 2)
            {
                for (int dx = -radius; dx <= radius; dx += 2)
                {
                    for (int dz = -radius; dz <= radius; dz += 2)
                    {
                        var origin = new IntVec3(center.x + dx, 0, center.z + dz);
                        var candidate = new List<IntVec3>(width * height);
                        bool ok = true;
                        for (int x = 0; x < width && ok; x++)
                        {
                            for (int z = 0; z < height && ok; z++)
                            {
                                var c = new IntVec3(origin.x + x, 0, origin.z + z);
                                if (!c.InBounds(map) || !predicate(c))
                                    ok = false;
                                else
                                    candidate.Add(c);
                            }
                        }
                        if (ok)
                        {
                            cells = candidate;
                            return true;
                        }
                    }
                }
            }
            cells = null;
            return false;
        }

        private static bool TryFindClearCells(Map map, int count, Func<IntVec3, bool> predicate, out List<IntVec3> cells)
        {
            var center = map.mapPawns.FreeColonistsSpawned.FirstOrDefault()?.Position ?? map.Center;
            var found = new List<IntVec3>(count);
            foreach (var cell in GenRadial.RadialCellsAround(center, 25f, useCenter: false))
            {
                if (!cell.InBounds(map)) continue;
                if (predicate(cell))
                {
                    found.Add(cell);
                    if (found.Count >= count)
                    {
                        cells = found;
                        return true;
                    }
                }
            }
            cells = null;
            return false;
        }

        private static PlanetTile FindWalkableNeighborTile(PlanetTile origin)
        {
            // BFS outward (distance >= 2) because TileFinder.IsValidTileForNewSettlement rejects
            // tiles adjacent to any existing settlement (distance 1).
            var visited = new HashSet<int> { (int)origin };
            var frontier = new Queue<(PlanetTile Tile, int Dist)>();
            frontier.Enqueue((origin, 0));
            var scratch = new List<PlanetTile>();
            PlanetTile fallback = PlanetTile.Invalid;

            while (frontier.Count > 0)
            {
                var (cur, dist) = frontier.Dequeue();
                if (dist >= 4) continue;

                scratch.Clear();
                Find.WorldGrid.GetTileNeighbors(cur, scratch);
                foreach (var n in scratch.OrderBy(t => (int)t))
                {
                    if (!visited.Add((int)n)) continue;
                    if (Find.World.Impassable(n)) continue;

                    int nextDist = dist + 1;
                    if (!fallback.Valid) fallback = n;
                    if (nextDist >= 2 && TileFinder.IsValidTileForNewSettlement(n))
                        return n;

                    frontier.Enqueue((n, nextDist));
                }
            }
            return fallback;
        }

        private static string ValidateUsername(string username)
        {
            if (string.IsNullOrWhiteSpace(username) || username.Length > 15 || username.Any(c => !char.IsLetterOrDigit(c) && c != '_'))
                return "Username must be 1..15 ASCII letters, numbers, or underscores.";
            return null;
        }

        private static string ValidateConnection(string username, string address, int port)
        {
            var userErr = ValidateUsername(username);
            if (userErr != null)
                return userErr;
            if (string.IsNullOrWhiteSpace(address) || address.Length > 64)
                return "Address must be non-empty.";
            if (port < 1024 || port > 65535)
                return "Port must be in 1024..65535.";
            return null;
        }

        private static bool TryParseSteamTarget(string steamId, string address, out ulong parsedSteamId, out string error)
        {
            parsedSteamId = 0;
            error = null;

            string raw = null;
            if (!string.IsNullOrWhiteSpace(steamId))
            {
                raw = steamId.Trim();
            }
            else if (!string.IsNullOrWhiteSpace(address) && address.TrimStart().StartsWith("steam:", StringComparison.OrdinalIgnoreCase))
            {
                raw = address.Trim();
            }
            else
            {
                return false;
            }

            if (raw.StartsWith("steam:", StringComparison.OrdinalIgnoreCase))
                raw = raw.Substring("steam:".Length).Trim();

            if (!ulong.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out parsedSteamId) || parsedSteamId == 0)
            {
                error = "Steam ID must be a positive 64-bit integer (for example '76561198012345678' or 'steam:76561198012345678').";
            }

            return true;
        }

        private static bool TryGetSaveFile(string name, out FileInfo file, out string error)
        {
            file = null;
            if (string.IsNullOrWhiteSpace(name) || name.Length > 30 ||
                name.Any(c => !(c >= 'a' && c <= 'z') && !(c >= 'A' && c <= 'Z') && !(c >= '0' && c <= '9') && c != '_' && c != '-'))
            {
                error = "Save name must be 1..30 ASCII letters, numbers, underscores, or hyphens.";
                return false;
            }
            file = new FileInfo(Path.Combine(Multiplayer.ReplaysDir, name + ".zip"));
            error = null;
            return true;
        }

        private static string ComputeStateDigest(
            int? worldTicks,
            List<Dictionary<string, object>> mapClocks,
            List<Dictionary<string, object>> pawns,
            int zonesCount,
            int blueprintsCount,
            int wallsCount,
            List<Dictionary<string, object>> caravans,
            int hostilePawnsCount,
            bool? desynced)
        {
            var sb = new StringBuilder(256);
            sb.Append("wt=").Append(worldTicks?.ToString(CultureInfo.InvariantCulture) ?? "null");
            sb.Append("|desync=").Append(desynced?.ToString() ?? "null");
            sb.Append("|z=").Append(zonesCount).Append("|bp=").Append(blueprintsCount).Append("|w=").Append(wallsCount).Append("|h=").Append(hostilePawnsCount);

            if (mapClocks != null)
            {
                foreach (var c in mapClocks)
                    sb.Append("|mc:").Append(c["mapId"]).Append('=').Append(c["ticks"]).Append(':').Append(c["desiredTimeSpeed"]);
            }
            foreach (var p in pawns)
                sb.Append("|p:").Append(p["id"]).Append('@').Append(p["mapId"]).Append(':').Append(p["x"]).Append(',').Append(p["z"]).Append(':').Append(p["drafted"]).Append(':').Append(p["jobDef"]);
            foreach (var cv in caravans)
                sb.Append("|cv:").Append(cv["id"]).Append('@').Append(cv["tile"]).Append(':').Append(cv["pawns"]);

            using var sha = SHA256.Create();
            var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
            var hex = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes)
                hex.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return hex.ToString();
        }

        private static int GetInt(Dictionary<string, object> args, string key, int fallback)
        {
            if (!args.TryGetValue(key, out var raw) || raw == null) return fallback;
            try { return Convert.ToInt32(raw, CultureInfo.InvariantCulture); }
            catch { return fallback; }
        }

        private static bool GetBool(Dictionary<string, object> args, string key, bool fallback)
        {
            if (!args.TryGetValue(key, out var raw) || raw == null) return fallback;
            try { return Convert.ToBoolean(raw, CultureInfo.InvariantCulture); }
            catch { return fallback; }
        }

        private static string GetString(Dictionary<string, object> args, string key, string fallback)
        {
            if (!args.TryGetValue(key, out var raw) || raw == null) return fallback;
            return Convert.ToString(raw, CultureInfo.InvariantCulture) ?? fallback;
        }
    }
}
