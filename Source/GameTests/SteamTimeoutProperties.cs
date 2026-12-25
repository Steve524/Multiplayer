using CsCheck;
using HarmonyLib;
using Multiplayer.Client.Networking;
using Multiplayer.Common;

namespace GameTests;

[NonParallelizable] // Steam and the frame time are faked
public class SteamTimeoutProperties
{
    private static readonly Harmony Fakes = new("mp.steam");
    private static float frame;
    private static bool hostTalks;
    private static bool gaveUp;
    private static ConnectionStateEnum state;

    [OneTimeSetUp]
    public void SetUp()
    {
        Fake(AccessTools.PropertyGetter(typeof(UnityEngine.Time), nameof(UnityEngine.Time.unscaledDeltaTime)), nameof(Frame));
        Fake(AccessTools.PropertyGetter(typeof(ConnectionBase), nameof(ConnectionBase.State)), nameof(State));
        Fake(AccessTools.Method(typeof(SteamP2PIntegration), nameof(SteamP2PIntegration.ReadPackets)), nameof(Packets));
        Fake(AccessTools.Method(typeof(ConnectionBase), nameof(ConnectionBase.HandleReceiveRaw)), nameof(Skip));
        Fake(AccessTools.Method(typeof(SteamClientConn), nameof(SteamClientConn.OnError)), nameof(GiveUp));

        void Fake(System.Reflection.MethodBase method, string prefix) =>
            Fakes.Patch(method, prefix: new HarmonyMethod(typeof(SteamTimeoutProperties), prefix));
    }

    [OneTimeTearDown]
    public void TearDown() => Fakes.UnpatchAll(Fakes.Id);

    // A restarted host never told the client, which stayed in the old session for good.
    [Test]
    public void APlayingClientLeavesASilentHostAndOnlyThen() =>
        Gen.Select(Gen.Int[0, 30], Gen.Float[0.001f, 60f], Gen.Bool, Gen.Bool).Sample((talkSeconds, longFrame, playing, hostStops) =>
        {
            var conn = HeadlessGame.Blank<SteamClientConn>();
            state = playing ? ConnectionStateEnum.ClientPlaying : ConnectionStateEnum.ClientJoining;
            gaveUp = false;

            Run(talkSeconds, talking: true);
            Assert.That(gaveUp, Is.False, "the host is talking");

            hostTalks = false;
            frame = longFrame;
            conn.Tick();
            Assert.That(gaveUp, Is.False, "one long frame of our own says nothing about the host");

            Run(15, talking: false);
            Assert.That(gaveUp, Is.False, "a short silence is fine");

            Run(10, talking: !hostStops);
            Assert.That(gaveUp, Is.EqualTo(playing && hostStops));

            void Run(int seconds, bool talking)
            {
                hostTalks = talking;
                frame = 0.05f;
                for (int i = 0; i < seconds * 20; i++) conn.Tick();
            }
        }, iter: 200, threads: 1);

    private static bool Frame(ref float __result)
    {
        __result = frame;
        return false;
    }

    private static bool Packets(ref IEnumerable<SteamP2PIntegration.SteamPacket> __result)
    {
        __result = hostTalks ? [new SteamP2PIntegration.SteamPacket { remote = default }] : [];
        return false;
    }

    private static bool State(ref ConnectionStateEnum __result)
    {
        __result = state;
        return false;
    }

    private static bool Skip() => false;

    private static bool GiveUp()
    {
        gaveUp = true;
        return false;
    }
}
