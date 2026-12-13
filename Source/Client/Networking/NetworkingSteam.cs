using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Multiplayer.Common;
using Multiplayer.Common.Networking.Packet;
using Steamworks;
using Verse;
using Verse.Steam;

namespace Multiplayer.Client.Networking
{
    public abstract class SteamBaseConn(CSteamID remoteId, ushort recvChannel, ushort sendChannel) : ConnectionBase
    {
        public readonly CSteamID remoteId = remoteId;

        public readonly ushort recvChannel = recvChannel; // currently only for client
        public readonly ushort sendChannel = sendChannel; // currently only for server

        protected override void SendRaw(byte[] raw, bool reliable = true)
        {
            byte[] full = new byte[1 + raw.Length];
            full[0] = reliable ? (byte)2 : (byte)0;
            raw.CopyTo(full, 1);

            SendRawSteam(full, reliable);
        }

        public void SendRawSteam(byte[] raw, bool reliable)
        {
            var sent = SteamNetworking.SendP2PPacket(
                remoteId,
                raw,
                (uint)raw.Length,
                reliable ? EP2PSend.k_EP2PSendReliable : EP2PSend.k_EP2PSendUnreliable,
                sendChannel
            );
            if (sent) return;
            var hex = raw.SubArray(0, Math.Min(raw.Length, 128)).ToHexString();
            ServerLog.Error($"Failed to send packet (len: {raw.Length}): {hex}");
        }

        public abstract void OnError(EP2PSessionError error);

        protected override void OnClose(ServerDisconnectPacket? goodbye)
        {
            if (goodbye.HasValue) Send(goodbye.Value);
            // Do not call SteamNetworking.CloseP2PSessionWithUser here: it tears down the Steam session
            // immediately and can drop queued reliable goodbye/disconnect packets before Steam transmits them.
        }

        public override string ToString() => $"SteamP2P ({remoteId}:{username})";
    }

    public class SteamClientConn : SteamBaseConn, ITickableConnection
    {
        private bool closedFromError;

        public SteamClientConn(CSteamID remoteId, string username) : base(remoteId, RandomChannelId(), 0)
        {
            ChangeState(new ClientSteamState(this, username));
        }

        // Channel 0 is reserved for client -> server traffic; keep the client receive channel distinct
        // so closing recvChannel on teardown never tears down channel 0.
        static ushort RandomChannelId() => (ushort)new Random().Next(1, ushort.MaxValue + 1);

        public void Tick()
        {
            foreach (var packet in SteamP2PIntegration.ReadPackets(recvChannel))
            {
                // Note: receive can lead to disconnection
                if (State == ConnectionStateEnum.Disconnected) return;
                if (packet.remote == remoteId) HandleReceiveRaw(packet.data, packet.reliable);
            }
        }

        protected override void OnClose(ServerDisconnectPacket? goodbye)
        {
            base.OnClose(goodbye);

            if (!SteamManager.Initialized) return;

            if (closedFromError)
            {
                SteamNetworking.CloseP2PSessionWithUser(remoteId);
                return;
            }

            if (State != ConnectionStateEnum.Disconnected)
            {
                SendRawSteam(
                    ByteWriter.GetBytes(
                        (byte)(SteamP2PIntegration.FlagDisconnect | SteamP2PIntegration.FlagReliable | SteamP2PIntegration.FlagHasChannel),
                        recvChannel),
                    true);
            }

            SteamNetworking.CloseP2PChannelWithUser(remoteId, recvChannel);
        }

        public override void OnError(EP2PSessionError error)
        {
            closedFromError = true;
            var title = error == EP2PSessionError.k_EP2PSessionErrorTimeout
                ? "MpSteamTimedOut".Translate()
                : "MpSteamGenericError".Translate();
            ConnectionStatusListeners.TryNotifyAll_Disconnected(new SessionDisconnectInfo { titleTranslated = title });
            Multiplayer.StopMultiplayer();
        }
    }

    public class SteamServerConn(CSteamID remoteId, ushort clientChannel) : SteamBaseConn(remoteId, 0, clientChannel)
    {
        private readonly Stopwatch keepAliveTimer = new();

        protected override void Send(Packets id, byte[] message, bool reliable = true)
        {
            if (id == Packets.Server_KeepAlive) keepAliveTimer.Restart();
            base.Send(id, message, reliable);
        }

        public override void OnError(EP2PSessionError error)
        {
            OnDisconnect();
            if (SteamManager.Initialized)
                SteamNetworking.CloseP2PSessionWithUser(remoteId);
        }

        public override void OnKeepAliveArrived(bool idMatched)
        {
            if (!idMatched) return;
            // We are ticking network logic every ~30ms, which means that effectively the lowest ping achievable is
            // ~15ms.
            Latency = (Latency * 4 + (int)keepAliveTimer.ElapsedMilliseconds / 2) / 5;
            keepAliveTimer.Reset();
        }

        private void OnDisconnect()
        {
            serverPlayer.Server.playerManager.SetDisconnected(this, MpDisconnectReason.ClientLeft);
        }
    }

    public class SteamP2PNetManager : INetManager
    {
        private readonly MultiplayerServer server;

        private SteamP2PNetManager(MultiplayerServer server) => this.server = server;

        public static SteamP2PNetManager Create(MultiplayerServer server)
        {
            if (!SteamManager.Initialized) return null;
            return new SteamP2PNetManager(server);
        }

        public void Tick()
        {
            foreach (var packet in SteamP2PIntegration.ReadPackets(0))
            {
                var playerManager = server.playerManager;
                var player = playerManager.Players
                    .FirstOrDefault(p => p.conn is SteamBaseConn conn && conn.remoteId == packet.remote);

                if (packet.disconnectPacket)
                {
                    if (player?.conn is SteamBaseConn oldConn &&
                        (!packet.hasChannel || oldConn.sendChannel == packet.channel))
                    {
                        DisconnectExistingPlayer(playerManager, oldConn);
                    }
                    continue;
                }

                if (packet.joinPacket)
                {
                    if (player != null)
                    {
                        ServerLog.Log($"Replacing existing Steam connection for {packet.remote}: {player.conn}");
                        if (player.conn is SteamBaseConn oldConn)
                            DisconnectExistingPlayer(playerManager, oldConn);
                        else
                            playerManager.SetDisconnected(player.conn, MpDisconnectReason.ClientLeft);
                    }

                    ConnectionBase conn = new SteamServerConn(packet.remote, packet.channel);

                    var preConnect = playerManager.OnPreConnect(packet.remote);
                    if (preConnect != null)
                    {
                        ServerLog.Log($"Rejected incoming connection from {packet.remote}: {preConnect}");
                        conn.Close(preConnect.Value);
                        continue;
                    }

                    conn.ChangeState(ConnectionStateEnum.ServerJoining);
                    player = playerManager.OnConnected(conn);
                    player.type = PlayerType.Steam;

                    player.steamId = (ulong)packet.remote;
                    player.steamPersonaName = SteamFriends.GetFriendPersonaName(packet.remote);
                    if (player.steamPersonaName.Length == 0)
                        player.steamPersonaName = "[unknown]";

                    conn.Send(Packets.Server_SteamAccept);
                }
                else if (player != null)
                {
                    player.HandleReceive(packet.data, packet.reliable);
                }
                else
                {
                    ServerLog.Error(
                        $"Received a join packet: {packet.joinPacket} for player: {player} (player should only be null when joinPacket is true)");
                }
            }
        }

        private static void DisconnectExistingPlayer(PlayerManager playerManager, SteamBaseConn conn)
        {
            if (conn.sendChannel != 0)
                SteamNetworking.CloseP2PChannelWithUser(conn.remoteId, conn.sendChannel);
            playerManager.SetDisconnected(conn, MpDisconnectReason.ClientLeft);
        }

        public void Stop()
        {
            // Managed externally by Steamworks
        }

        public string GetDiagnosticsName() => "SteamP2P";

        public string GetDiagnosticsInfo() => null;
    }

    public static class SteamP2PIntegration
    {
        private static Callback<P2PSessionConnectFail_t> p2pFail;

        public static void InitCallbacks()
        {
            p2pFail = Callback<P2PSessionConnectFail_t>.Create(fail =>
            {
                var remoteId = fail.m_steamIDRemote;
                var error = (EP2PSessionError)fail.m_eP2PSessionError;
                ServerLog.Error($"Steam P2P session fail for {remoteId}: {error}");

                var session = Multiplayer.session;
                if (session == null) return;

                if (session.client is SteamBaseConn clientConn && clientConn.remoteId == remoteId)
                    clientConn.OnError(error);

                var server = Multiplayer.LocalServer;
                if (server == null) return;

                server.Enqueue(() =>
                {
                    var conn = server.playerManager.Players.Select(p => p.conn).OfType<SteamBaseConn>()
                        .FirstOrDefault(c => c.remoteId == remoteId);
                    conn?.OnError(error);
                });
            });
        }

        internal const byte FlagJoin = 1 << 0;
        internal const byte FlagReliable = 1 << 1;
        internal const byte FlagHasChannel = 1 << 2;
        internal const byte FlagDisconnect = 1 << 3;

        internal struct SteamPacket
        {
            public CSteamID remote;
            public ByteReader data;
            public bool joinPacket;
            public bool disconnectPacket;
            public bool reliable;
            public bool hasChannel;
            public ushort channel;
        }

        internal static IEnumerable<SteamPacket> ReadPackets(int recvChannel)
        {
            while (SteamNetworking.IsP2PPacketAvailable(out uint size, recvChannel))
            {
                byte[] data = new byte[size];

                if (!SteamNetworking.ReadP2PPacket(data, size, out uint sizeRead, out CSteamID remote, recvChannel)) continue;
                if (data.Length <= 0) continue;

                var reader = new ByteReader(data);
                byte flags = reader.ReadByte();
                bool joinPacket = (flags & FlagJoin) > 0;
                bool reliable = (flags & FlagReliable) > 0;
                bool hasChannel = (flags & FlagHasChannel) > 0;
                bool disconnectPacket = (flags & FlagDisconnect) > 0;
                ushort channel = hasChannel ? reader.ReadUShort() : (ushort)0;

                yield return new SteamPacket
                {
                    remote = remote,
                    data = reader,
                    joinPacket = joinPacket,
                    disconnectPacket = disconnectPacket,
                    reliable = reliable,
                    hasChannel = hasChannel,
                    channel = channel
                };
            }
        }
    }
}
