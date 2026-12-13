using System.Diagnostics;
using LiteNetLib;
using Multiplayer.Common;
using Multiplayer.Common.Networking.Packet;

namespace Tests;

[NonParallelizable]
public class DisconnectedRecipientSendTest
{
    private readonly List<Action> teardownActions = [];
    private Action<string>? previousErrorLogger;
    private readonly List<string> loggedErrors = [];

    [SetUp]
    public void SetUp()
    {
        loggedErrors.Clear();
        previousErrorLogger = ServerLog.error;
        ServerLog.error = msg =>
        {
            lock (loggedErrors)
                loggedErrors.Add(msg);
        };
    }

    [TearDown]
    public void TearDown()
    {
        for (int i = teardownActions.Count - 1; i >= 0; i--)
            teardownActions[i]();
        teardownActions.Clear();

        ServerLog.error = previousErrorLogger;
        MultiplayerServer.instance = null;
    }

    [Test]
    public void HandleCursor_SkipsStalePeerWhileStillDeliveringToActivePeer()
    {
        var (server, liteNet, hostPlayer, stalePlayer, staleConn, staleClient, _) = SetupHostAndRemotePeer();

        var activeConn = new RecordingConnection("ActivePeer");
        activeConn.ChangeState(ConnectionStateEnum.ServerPlaying);
        var activePlayer = server.playerManager.OnConnected(activeConn);
        activePlayer.hasJoined = true;
        activePlayer.status = PlayerStatus.Playing;

        staleClient.DisconnectAll();
        WaitUntil(() => staleConn.peer.ConnectionState == ConnectionState.Disconnected, "stale peer did not disconnect");

        hostPlayer.conn.GetState<ServerPlayingState>()!.HandleCursor(new ClientCursorPacket(1) { map = 0, x = 10f, z = 20f });

        Assert.That(loggedErrors, Is.Empty);
        Assert.That(activeConn.SentPackets, Is.EqualTo(new[] { Packets.Server_Cursor }));

        liteNet.Tick();
        Assert.That(staleConn.State, Is.EqualTo(ConnectionStateEnum.Disconnected));
        Assert.That(server.playerManager.Players, Does.Not.Contain(stalePlayer));
        Assert.That(server.playerManager.Players, Does.Contain(activePlayer));
    }

    [Test]
    public void ReliableSend_ToDisconnectedLiteNetPeer_StillLogsSendRawError()
    {
        var (_, _, _, _, remoteConn, client, _) = SetupHostAndRemotePeer();

        client.DisconnectAll();
        WaitUntil(() => remoteConn.peer.ConnectionState == ConnectionState.Disconnected, "peer did not enter Disconnected");

        remoteConn.Send(ServerChatPacket.Create("important"), reliable: true);

        Assert.That(loggedErrors, Has.Count.EqualTo(1));
        Assert.That(loggedErrors[0], Does.Contain("SendRaw() called with invalid connection state"));
        Assert.That(loggedErrors[0], Does.Contain("Disconnected"));
    }

    [Test]
    public void UnreliableSend_ToOutgoingLiteNetPeer_StillLogsSendRawError()
    {
        var (_, _, _, _, _, _, serverPort) = SetupHostAndRemotePeer();

        var client = new NetManager(new EventBasedNetListener()) { IPv6Enabled = false };
        Assert.That(client.Start(), Is.True);
        teardownActions.Add(() => client.Stop());

        // Server is not polled after Connect, so the new client peer stays in Outgoing state.
        var peer = client.Connect("127.0.0.1", serverPort, "");
        Assert.That(peer.ConnectionState, Is.EqualTo(ConnectionState.Outgoing));

        var conn = new LiteNetConnection(peer) { username = "OutgoingPeer" };
        conn.ChangeState(ConnectionStateEnum.ServerPlaying);

        conn.Send(new ServerKeepAlivePacket(1), reliable: false);

        Assert.That(loggedErrors, Has.Count.EqualTo(1));
        Assert.That(loggedErrors[0], Does.Contain("SendRaw() called with invalid connection state"));
        Assert.That(loggedErrors[0], Does.Contain("Outgoing"));
    }

    private (MultiplayerServer server, LiteNetManager liteNet, ServerPlayer host, ServerPlayer remote, LiteNetConnection remoteConn, NetManager client, int port)
        SetupHostAndRemotePeer()
    {
        var server = MultiplayerServer.instance = new MultiplayerServer(new ServerSettings
        {
            gameName = "Test",
            direct = true,
            directAddress = "127.0.0.1:0",
            lan = false
        })
        {
            hostUsername = "Host",
            running = true
        };
        server.worldData.savedGame = [];

        Assert.That(server.settings.TryParseEndpoints(out var endpoints), Is.Null);
        Assert.That(LiteNetManager.Create(server, endpoints, out var liteNet), Is.True);
        server.netManagers.Add(liteNet);
        teardownActions.Add(() => liteNet.Stop());

        int port = liteNet.netManagers[0].manager.LocalPort;

        var hostPlayer = server.playerManager.OnConnected(new DummyConnection("Host"));
        server.playerManager.MakeHost(hostPlayer);

        var client = new NetManager(new EventBasedNetListener()) { IPv6Enabled = false };
        Assert.That(client.Start(), Is.True);
        teardownActions.Add(() => client.Stop());
        client.Connect("127.0.0.1", port, "");

        LiteNetConnection? remoteConn = null;
        ServerPlayer? remotePlayer = null;
        WaitUntil(() =>
        {
            liteNet.Tick();
            client.PollEvents();
            remotePlayer = server.playerManager.Players.FirstOrDefault(p => p.conn is LiteNetConnection);
            remoteConn = remotePlayer?.conn as LiteNetConnection;
            return remoteConn != null && remoteConn.peer.ConnectionState == ConnectionState.Connected;
        }, "remote peer did not connect");

        remoteConn!.username = "RemotePeer";
        remotePlayer!.hasJoined = true;
        remoteConn.ChangeState(ConnectionStateEnum.ServerPlaying);
        remotePlayer.status = PlayerStatus.Playing;

        loggedErrors.Clear();
        return (server, liteNet, hostPlayer, remotePlayer, remoteConn, client, port);
    }

    private static void WaitUntil(Func<bool> predicate, string failureMessage, int timeoutMs = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (!predicate())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                Assert.Fail(failureMessage);
            Thread.Sleep(10);
        }
    }
}
