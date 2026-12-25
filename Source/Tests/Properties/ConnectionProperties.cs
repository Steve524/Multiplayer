using CsCheck;
using Multiplayer.Common;
using Multiplayer.Common.Networking.Packet;

namespace Tests.Properties;

[NonParallelizable] // Packet handlers are registered statically
public class ConnectionProperties
{
    private const int Fragment = ConnectionBase.MaxFragmentPacketSize;

    // A state no other test implements: handlers can only be registered once per process.
    private const ConnectionStateEnum State = ConnectionStateEnum.ClientSteam;

    [OneTimeSetUp]
    public void SetUp() => MpConnectionState.SetImplementation(State, typeof(CapturingState));

    // Whatever is sent in fragments arrives whole, for every size around the fragment edges.
    [Test]
    public void FragmentedMessagesArriveWhole()
    {
        var nearEdge = Gen.Select(Gen.Int[0, 6], Gen.Int[-9, 9], (k, d) => Math.Max(0, k * (Fragment - 2) + d));
        Gen.OneOf(nearEdge, Gen.Int[0, 20_000]).Array[1, 4].Sample(sizes =>
        {
            var receiver = new PipeConnection();
            var sender = new PipeConnection { Other = receiver };
            receiver.ChangeState(State);
            sender.ChangeState(State);

            var messages = sizes.Select((size, i) => Enumerable.Range(0, size).Select(b => (byte)(b * 31 + i)).ToArray()).ToList();
            foreach (var message in messages)
                sender.SendFragmented(Packets.Server_JoinData, message);

            var received = ((CapturingState)receiver.StateObj!).Received;
            Assert.That(received, Has.Count.EqualTo(messages.Count));
            for (int i = 0; i < messages.Count; i++)
                Assert.That(received[i].AsSpan().SequenceEqual(messages[i]), $"message {i} of size {messages[i].Length}");
            Assert.That(sender.LargestPacket, Is.LessThanOrEqualTo(Fragment));
        }, iter: 300, threads: 1);
    }

    // 4ea8f3a: a failing handler must name the packet and state, whichever way the packet arrived.
    [Test]
    public void HandlerFailuresAlwaysNameThePacket()
    {
        Gen.Int[0, 5000].Sample(size =>
        {
            var receiver = new PipeConnection();
            var sender = new PipeConnection { Other = receiver };
            receiver.ChangeState(State);
            sender.ChangeState(State);
            ((CapturingState)receiver.StateObj!).Fail = true;

            Assert.That(() => sender.SendFragmented(Packets.Server_JoinData, new byte[size]),
                NUnit.Framework.Throws.InstanceOf<PacketReadException>()
                    .With.Message.Contains(nameof(Packets.Server_JoinData))
                    .And.InnerException.InstanceOf<InvalidTimeZoneException>());
        }, iter: 100, threads: 1);
    }

    // Actions run once each and in order, even when some of them throw.
    [Test]
    public void ActionQueueRunsEverythingOnceInOrder()
    {
        Gen.Bool.Array[0, 40].Sample(throws =>
        {
            var queue = new ActionQueue();
            var ran = new List<int>();
            int errors = 0;
            for (int i = 0; i < throws.Length; i++)
            {
                int id = i;
                queue.Enqueue(() =>
                {
                    ran.Add(id);
                    if (throws[id]) throw new Exception();
                });
            }

            for (int i = 0; i <= throws.Length; i++)
                queue.RunQueue(_ => errors++);

            Assert.That(ran, Is.EqualTo(Enumerable.Range(0, throws.Length)));
            Assert.That(errors, Is.EqualTo(throws.Count(t => t)));
        }, iter: 1000);
    }

    // 7fc5c16: while the host plays, the server is frozen whenever the host is, and thaws once everyone has.
    [Test]
    public void TheServerFollowsTheHostsFreeze()
    {
        // Each step changes one player's freeze flag, then ticks.
        Gen.Select(Gen.Int[0, 2], Gen.Bool).Array[1, 60].Sample(steps =>
        {
            var server = MultiplayerServer.instance = new MultiplayerServer(new ServerSettings { gameName = "Test", direct = false, lan = false });
            try
            {
                var players = Enumerable.Range(0, 3).Select(i =>
                {
                    var conn = new DummyConnection($"player{i}");
                    var player = new ServerPlayer(i, conn);
                    conn.serverPlayer = player;
                    conn.ChangeState(ConnectionStateEnum.ServerPlaying);
                    server.playerManager.Players.Add(player);
                    return player;
                }).ToArray();
                server.hostUsername = "player0";

                foreach (var (who, frozen) in steps)
                {
                    players[who].frozen = frozen;
                    players[who].unfrozenAt = server.NetTimer;
                    server.freezeManager.Tick();

                    if (players[0].frozen)
                        Assert.That(server.freezeManager.Frozen, Is.True, "the host is frozen");
                    if (players.All(p => !p.frozen))
                        Assert.That(server.freezeManager.Frozen, Is.False, "nobody is frozen");
                }
            }
            finally
            {
                MultiplayerServer.instance = null;
            }
        }, iter: 300, threads: 1);
    }

    private class PipeConnection : ConnectionBase
    {
        public PipeConnection? Other;
        public int LargestPacket;

        protected override void SendRaw(byte[] raw, bool reliable)
        {
            LargestPacket = Math.Max(LargestPacket, raw.Length);
            Other!.HandleReceiveRaw(new ByteReader(raw), reliable);
        }

        protected override void OnClose(ServerDisconnectPacket? goodbye) { }
    }

    private class CapturingState(ConnectionBase connection) : MpConnectionState(connection)
    {
        public readonly List<byte[]> Received = [];
        public bool Fail;

        [PacketHandler(Packets.Server_JoinData, allowFragmented: true)]
        public void Handle(ByteReader data)
        {
            if (Fail) throw new InvalidTimeZoneException();
            Received.Add(data.ReadRaw(data.Left));
        }
    }
}
