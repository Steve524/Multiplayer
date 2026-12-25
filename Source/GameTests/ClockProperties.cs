using CsCheck;
using Multiplayer.Client;
using Multiplayer.Client.AsyncTime;
using Multiplayer.Client.Comp;
using Multiplayer.Common;
using RimWorld;
using Verse;
using MP = Multiplayer.Client.Multiplayer;

namespace GameTests;

[NonParallelizable] // The game keeps its state in statics
public class ClockProperties
{
    // A call tree: which map each context enters, how far its clock moves inside, and what runs nested in it.
    private record Visit(int Map, int Ticks, Visit[] Nested);

    private static readonly Gen<Visit> Visits = Gen.Recursive<Visit>((depth, nested) =>
        Gen.Select(Gen.Int[0, 1], Gen.Int[0, 50], depth >= 4 ? Gen.Const(Array.Empty<Visit>()) : nested.Array[0, 3],
            (map, ticks, inner) => new Visit(map, ticks, inner)));

    // fec5603: quest code entered a map's context again during that map's tick, which left the world on the map's clock.
    [Test]
    public void LeavingAMapContextRestoresTheClockItWasEnteredWith()
    {
        Gen.Select(Visits, Gen.Int[0, 1_000_000], Gen.Int[0, 1_000_000], Gen.Int[0, 1_000_000]).Sample((visit, world, first, second) =>
        {
            using var game = new HeadlessGame(maps: 2);
            game.Clock.ticksGameInt = world;
            MP.game.asyncTimeComps[0].mapTicks = first;
            MP.game.asyncTimeComps[1].mapTicks = second;

            Run(visit);
            Assert.That(game.Clock.ticksGameInt, Is.EqualTo(world));

            void Run(Visit v)
            {
                var time = MP.game.asyncTimeComps[v.Map];
                int outer = game.Clock.ticksGameInt;
                var outerSlower = game.Clock.slower;

                time.PreContext();
                Assert.That(game.Clock.ticksGameInt, Is.EqualTo(time.mapTicks), "the map's clock is current inside");
                time.mapTicks += v.Ticks;
                foreach (var nested in v.Nested) Run(nested);
                time.PostContext();

                Assert.That(game.Clock.ticksGameInt, Is.EqualTo(outer));
                Assert.That(game.Clock.slower, Is.SameAs(outerSlower));
            }
        }, iter: 500, threads: 1);
    }

    // A context that couldn't be entered must leave nothing behind: nobody will leave it.
    [Test]
    public void AContextThatFailsToOpenChangesNothing()
    {
        Gen.Select(Gen.Int[0, 1_000_000], Gen.Int[0, 1_000_000], Gen.Int[0, 3], Gen.UInt).Sample((world, mapTicks, depth, seed) =>
        {
            using var game = new HeadlessGame();
            game.Clock.ticksGameInt = world;
            var time = MP.game.asyncTimeComps[0];
            time.mapTicks = mapTicks;
            time.randState = seed;

            for (int i = 0; i < depth; i++) time.PreContext();
            int randDepth = Rand.stateStack.Count;

            HeadlessGame.SkyThrows = true;
            Assert.That(time.PreContext, Throws.InstanceOf<InvalidTimeZoneException>());
            HeadlessGame.SkyThrows = false;

            Assert.That(Rand.stateStack.Count, Is.EqualTo(randDepth));
            Assert.That(time.randState, Is.EqualTo((ulong)seed));
            Assert.That(game.Clock.ticksGameInt, Is.EqualTo(depth == 0 ? world : mapTicks));
            for (int i = 0; i < depth; i++) time.PostContext();
            Assert.That(game.Clock.ticksGameInt, Is.EqualTo(world));
        }, iter: 200, threads: 1);
    }

    // While the world ticks, an incident on one map can start another on any map. Each must return to the one before.
    [Test]
    public void NestedIncidentsReturnToTheOuterMap()
    {
        Gen.Select(Visits, Gen.Int[0, 1_000_000]).Sample((visit, world) =>
        {
            using var game = new HeadlessGame(maps: 2);
            game.Clock.ticksGameInt = world;
            AsyncWorldTimeComp.tickingWorld = true;

            Run(visit);
            Assert.That(AsyncTimeComp.tickingMap, Is.Null);
            Assert.That(game.Clock.ticksGameInt, Is.EqualTo(world));

            void Run(Visit v)
            {
                var outer = AsyncTimeComp.tickingMap;
                (Map, Map)? state = null;
                MapContextIncidentExecute.Prefix(new IncidentParms { target = game.Maps[v.Map] }, ref state);
                foreach (var nested in v.Nested)
                {
                    Assert.That(AsyncTimeComp.tickingMap, Is.SameAs(game.Maps[v.Map]));
                    Run(nested);
                }
                Assert.That(AsyncTimeComp.tickingMap, Is.SameAs(game.Maps[v.Map]));
                MapContextIncidentExecute.Finalizer(state);
                Assert.That(AsyncTimeComp.tickingMap, Is.SameAs(outer));
            }
        }, iter: 300, threads: 1);
    }

    // a54adf3: vanilla only knows speeds up to Ultrafast, so Hyperspeed must survive being stored on a TickManager.
    [Test]
    public void EverySpeedSurvivesTheTickManagerAndVotes()
    {
        using var game = new HeadlessGame();
        foreach (var speed in Enumerable.Range(0, (int)MpTimeSpeed.Hyperspeed + 1).Select(i => (TimeSpeed)i))
        {
            MpTimeSpeed.SetOn(game.Clock, speed);
            Assert.That(MpTimeSpeed.GetFrom(game.Clock), Is.EqualTo(speed));
            Assert.That(game.Clock.curTimeSpeed, Is.LessThanOrEqualTo(TimeSpeed.Ultrafast), "vanilla must be able to switch on it");
            Assert.That(MpTimeSpeed.FromVote(MpTimeSpeed.ToVote(speed)), Is.EqualTo(speed));
        }
    }

    // 48c0ede: a thing must leave the same tick list it joined, or it keeps ticking after it is gone.
    [Test]
    public void AThingLeavesTheTickListItJoined()
    {
        using var game = new HeadlessGame();
        var time = MP.game.asyncTimeComps[0];
        time.tickListNormal = new TickList(TickerType.Normal);
        time.tickListRare = new TickList(TickerType.Rare);
        time.tickListLong = new TickList(TickerType.Long);

        foreach (var ticker in Enum.GetValues<TickerType>())
        foreach (var thing in new Thing[] { HeadlessGame.Blank<ThingWithComps>(), HeadlessGame.Blank<MinifiedThing>() })
        {
            thing.def = HeadlessGame.Blank<ThingDef>();
            thing.def.tickerType = ticker;

            // Vanilla ticks holders on the normal list whatever their def says.
            var expected = thing is IThingHolder || ticker == TickerType.Normal ? time.tickListNormal
                : ticker == TickerType.Rare ? time.tickListRare
                : ticker == TickerType.Long ? time.tickListLong : null;
            Assert.That(TickListAdd.ListFor(time, thing), Is.SameAs(expected), $"{thing.GetType().Name} {ticker}");
        }
    }
}
