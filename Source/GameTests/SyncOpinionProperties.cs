using CsCheck;
using Multiplayer.Client;
using Multiplayer.Common;
using Multiplayer.Common.Networking.Packet;
using Verse;

namespace GameTests;

/// Opinions are how peers notice a desync. A false alarm ends a good session; a missed one lets a bad session go on.
public class SyncOpinionProperties
{
    private static readonly Gen<List<uint>> States = Gen.UInt.List[0, 6];
    private static readonly Gen<(int Timer, int Hash)[]> Traces = Gen.Select(Gen.Int[1, 5], Gen.Int).Array[0, 30];

    private static readonly Gen<ClientSyncOpinion> Opinion =
        Gen.Select(Gen.Int[0, 1_000_000], States, States, States.Array[0, 3], Traces, (start, commands, world, maps, traces) =>
        {
            var opinion = new ClientSyncOpinion(start) { commandRandomStates = commands, worldRandomStates = world };
            for (int i = 0; i < maps.Length; i++)
                opinion.GetRandomStatesForMap(i).AddRange(maps[i]);
            foreach (var (timer, hash) in traces.OrderBy(t => t.Timer))
                opinion.AddTraceHash(timer, hash);
            return opinion;
        });

    // 371fc63: the client decoded the opinions it got while joining with a different format than the server cached.
    [Test]
    public void AnOpinionAgreesWithItselfAfterTheNetwork()
    {
        Opinion.Sample(opinion =>
        {
            var packet = new ServerSyncInfoPacket { SyncOpinion = opinion.ToNet() };
            var joinData = new ByteWriter();
            joinData.WriteInt32(1);
            joinData.WritePrefixedBytes(packet.rawSyncOpinion);
            var received = ClientLoadingState.ReadInitialOpinions(new ByteReader(joinData.ToArray())).Single();

            Assert.That(opinion.CheckForDesync(received), Is.Null);
            Assert.That(received.CheckForDesync(opinion), Is.Null);
            Assert.That(received.startTick, Is.EqualTo(opinion.startTick));
            Assert.That(received.TraceCount, Is.EqualTo(opinion.TraceCount));
        }, iter: 1000);
    }

    // Any single changed random state must be noticed, and both peers must notice it.
    [Test]
    public void OneDifferentRandomStateIsAlwaysADesync()
    {
        Gen.Select(Opinion, Gen.Int[0, 1000], Gen.UInt[1, uint.MaxValue]).Sample((opinion, pick, change) =>
        {
            var other = ClientSyncOpinion.FromNet(new ServerSyncInfoPacket { SyncOpinion = opinion.ToNet() }.SyncOpinion);
            var lists = other.mapStates.Select(m => m.randomStates)
                .Append(other.worldRandomStates).Append(other.commandRandomStates).Where(l => l.Count > 0).ToList();
            if (lists.Count == 0) return;

            var list = lists[pick % lists.Count];
            list[pick % list.Count] ^= change;

            Assert.That(opinion.CheckForDesync(other), Is.Not.Null);
            Assert.That(other.CheckForDesync(opinion), Is.Not.Null);
        }, iter: 1000);
    }

    // 86caedb: peers exchange one hash per timer step. The step reported as different must contain the first different trace.
    [Test]
    public void TheReportedStepHoldsTheFirstDifferentTrace()
    {
        Gen.Select(Traces.Where(t => t.Length > 0), Gen.Int[0, 1000], Gen.Int[1, int.MaxValue]).Sample((traces, pick, change) =>
        {
            traces = traces.OrderBy(t => t.Timer).ToArray();
            int changed = pick % traces.Length;

            var local = new ClientSyncOpinion(0);
            var remote = new ClientSyncOpinion(0);
            for (int i = 0; i < traces.Length; i++)
            {
                local.AddTraceHash(traces[i].Timer, traces[i].Hash);
                remote.AddTraceHash(traces[i].Timer, i == changed ? traces[i].Hash ^ change : traces[i].Hash);
            }

            int at = SyncCoordinator.FindTraceDifference(local, remote, out bool found);
            int firstOfStep = Array.FindIndex(traces, t => t.Timer == traces[changed].Timer);
            Assert.That(found, Is.True);
            Assert.That(at, Is.EqualTo(firstOfStep));
        }, iter: 1000);
    }
}
