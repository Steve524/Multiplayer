using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.Client;
using Multiplayer.Client.Patches;
using RimWorld;
using RimWorld.Planet;
using Verse;
using MP = Multiplayer.Client.Multiplayer;

namespace GameTests;

/// <summary>
/// Just enough of a running multiplayer game for code that reads clocks, maps and sessions.
/// Dispose it to leave no game behind. Objects are created without their constructors, which need loaded defs.
/// </summary>
internal sealed class HeadlessGame : IDisposable
{
    private static readonly Harmony Stubs = new("mp.headless");
    private static bool stubbed;

    public TickManager Clock { get; }
    public List<Map> Maps { get; } = [];

    public HeadlessGame(int maps = 1)
    {
        StubRendering();
        Prefs.data ??= new PrefsData();

        Clock = Blank<TickManager>();
        Clock.slower = new TimeSlower();
        var game = Blank<Game>();
        game.tickManager = Clock;
        game.maps = Maps;
        Current.gameInt = game;

        MP.game = Blank<MultiplayerGame>();
        MP.game.gameComp = Blank<Multiplayer.Client.Comp.MultiplayerGameComp>();
        MP.game.asyncTimeComps = [];
        MP.game.mapComps = [];

        for (int i = 0; i < maps; i++)
        {
            var map = Blank<Map>();
            map.uniqueID = i;
            map.info = new MapInfo();
            map.skyManager = Blank<SkyManager>();
            Maps.Add(map);

            var time = Blank<AsyncTimeComp>();
            time.map = map;
            time.slower = new TimeSlower();
            AccessTools.Field(typeof(AsyncTimeComp), "prevTimes")?.SetValue(time, new Stack<TimeSnapshot?>());
            MP.game.asyncTimeComps.Add(time);
        }
    }

    /// While set, entering a map's context fails halfway, as when a mod's weather code throws.
    public static bool SkyThrows;

    public void Dispose()
    {
        SkyThrows = false;
        AsyncTimeComp.tickingMap = null;
        Multiplayer.Client.AsyncTime.AsyncWorldTimeComp.tickingWorld = false;
        MP.game = null;
        Current.gameInt = null;
        MpTimeSpeed.ClearContext();
    }

    public static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    // Entering a map's context also refreshes its sky and switches factions, which need a generated map.
    private static void StubRendering()
    {
        if (stubbed) return;
        stubbed = true;

        var skip = new HarmonyMethod(typeof(HeadlessGame), nameof(Skip));
        Stubs.Patch(AccessTools.Method(typeof(SkyManager), nameof(SkyManager.CurrentSkyTarget)),
            prefix: new HarmonyMethod(typeof(HeadlessGame), nameof(Sky)));
        Stubs.Patch(AccessTools.Method(typeof(SimulationCaches), nameof(SimulationCaches.InvalidateFrameKeyed)), prefix: skip);
        Stubs.Patch(AccessTools.Method(typeof(Multiplayer.Client.Factions.FactionExtensions), "PushFaction",
            [typeof(Map), typeof(Faction), typeof(bool)]), prefix: skip);
        Stubs.Patch(AccessTools.Method(typeof(Multiplayer.Client.Factions.FactionExtensions), "PopFaction", [typeof(Map)]), prefix: skip);
        Stubs.Patch(AccessTools.PropertyGetter(typeof(Map), nameof(Map.ParentFaction)), prefix: skip);
        foreach (var play in AccessTools.GetDeclaredMethods(typeof(Verse.Sound.SoundStarter)).Where(m => m.Name == "PlayOneShotOnCamera"))
            Stubs.Patch(play, prefix: skip);
    }

    private static bool Skip() => false;
    private static bool Sky()
    {
        if (!SkyThrows) return false;
        Rand.Int.ToString(); // Use a random number first
        throw new InvalidTimeZoneException();
    }
}
