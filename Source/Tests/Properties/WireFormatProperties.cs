using System.Net;
using CsCheck;
using Multiplayer.Client;
using Multiplayer.Common;
using Multiplayer.Common.Networking.Packet;
using Multiplayer.Common.Util;

namespace Tests.Properties;

/// Rules every byte on the wire relies on. Peers that disagree about any of these desync or disconnect.
public class WireFormatProperties
{
    private const int Iterations = 2000;

    private static readonly Gen<byte[]> Payload = Gen.Byte.Array[0, 64];
    private static readonly Gen<ScheduledCommand> Command =
        Gen.Select(Gen.Enum<CommandType>(), Gen.Int, Gen.Int, Gen.Int, Gen.Int, Payload,
            (type, ticks, faction, map, player, data) => new ScheduledCommand(type, ticks, faction, map, player, data));

    [Test]
    public void ScalarsRoundTripInAnyOrder()
    {
        Gen.Select(Gen.Int, Gen.ULong, Gen.Short, Gen.Double, Gen.String, Gen.Bool, Gen.Byte.Array).Sample(
            (i, ul, s, d, str, b, bytes) =>
            {
                var w = new ByteWriter();
                w.WriteBool(b);
                w.WriteString(str);
                w.WriteInt32(i);
                w.WriteULong(ul);
                w.WritePrefixedBytes(bytes);
                w.WriteShort(s);
                w.WriteDouble(d);

                var r = new ByteReader(w.ToArray());
                Assert.That(r.ReadBool(), Is.EqualTo(b));
                Assert.That(r.ReadString(maxLen: int.MaxValue), Is.EqualTo(ValidUtf16(str)));
                Assert.That(r.ReadInt32(), Is.EqualTo(i));
                Assert.That(r.ReadULong(), Is.EqualTo(ul));
                Assert.That(r.ReadPrefixedBytes(), Is.EqualTo(bytes));
                Assert.That(r.ReadShort(), Is.EqualTo(s));
                Assert.That(BitConverter.DoubleToInt64Bits(r.ReadDouble()), Is.EqualTo(BitConverter.DoubleToInt64Bits(d)));
                Assert.That(r.Left, Is.Zero);
            }, iter: Iterations);
    }

    [Test]
    public void CommandListsRoundTrip()
    {
        Command.List[0, 12].Sample(cmds =>
        {
            var result = ScheduledCommand.DeserializeCmds(ScheduledCommand.SerializeCmds(cmds));
            Assert.That(result.Select(Key), Is.EqualTo(cmds.Select(Key)));
        }, iter: Iterations);

        static string Key(ScheduledCommand c) =>
            $"{c.type}/{c.ticks}/{c.factionId}/{c.mapId}/{c.playerId}/{c.data.ToHexString()}";
    }

    // 44dee12 (#764): the disconnect data was written with a length prefix the reader didn't expect.
    [Test]
    public void DisconnectDataArrivesUnchanged()
    {
        Gen.Select(Gen.Enum<MpDisconnectReason>(), Payload).Sample((reason, data) =>
        {
            var raw = new ServerDisconnectPacket { reason = reason, data = data }.Serialize().data;
            Assert.That(raw, Has.Length.EqualTo(1 + data.Length), "only the reason precedes the data");

            var read = Read<ServerDisconnectPacket>(raw);
            Assert.That(read.reason, Is.EqualTo(reason));
            Assert.That(read.data, Is.EqualTo(data));
        }, iter: Iterations);
    }

    // 0230bce: the two ends disagreed about the width of the traces packet's mode.
    [Test]
    public void TracesPacketsRoundTripInBothModes()
    {
        Gen.Select(Gen.Bool, Gen.Int, Gen.Int, Payload, Payload).Sample((request, tick, player, traces, jitted) =>
        {
            var packet = request
                ? ServerTracesPacket.Request(tick, tick + 1, player)
                : ServerTracesPacket.Transfer(traces, jitted);
            var read = Read<ServerTracesPacket>(packet.Serialize().data);

            Assert.That(read.mode, Is.EqualTo(packet.mode));
            Assert.That((read.tick, read.diffAt, read.playerId), Is.EqualTo((packet.tick, packet.diffAt, packet.playerId)));
            Assert.That(read.rawTraces, Is.EqualTo(packet.rawTraces));
            Assert.That(read.rawJittedMethods, Is.EqualTo(packet.rawJittedMethods));
        }, iter: Iterations);
    }

    // The fragment id shares a byte with the fragment state, so ids must fit in six bits. The domain is finite.
    [Test]
    public void EveryPacketIdFitsBesideTheFragmentState()
    {
        Assert.That((int)Packets.Count, Is.LessThanOrEqualTo((int)Packets.Max + 1));
        foreach (var id in Enum.GetValues<Packets>().Where(p => p < Packets.Count))
            Assert.That((byte)id & 0x3F, Is.EqualTo((byte)id), id.ToString());
    }

    // A length read from the network must be checked against the bytes that are there before anything is allocated.
    [Test]
    public void ALengthLargerThanTheMessageIsRejectedWithoutAllocatingIt()
    {
        var readers = new (string, Action<ByteReader>)[]
        {
            ("raw", r => r.ReadRaw(r.ReadInt32())),
            ("bytes", r => r.ReadPrefixedBytes()),
            ("string", r => r.ReadString(int.MaxValue)),
            ("ints", r => r.ReadPrefixedInts()),
            ("uints", r => r.ReadPrefixedUInts()),
            ("ulongs", r => r.ReadPrefixedULongs()),
            ("strings", r => r.ReadPrefixedStrings()),
            ("BindBytes", r => { byte[] b = []; new PacketReader(r).BindBytes(ref b, -1); })
        };

        Gen.Select(Gen.OneOfConst(readers), Gen.OneOf(Gen.Int[int.MinValue, -2], Gen.Int[100, 50_000_000]), Payload).Sample(
            (reader, claimed, rest) =>
            {
                var w = new ByteWriter();
                w.WriteInt32(claimed);
                w.WriteRaw(rest);
                var data = new ByteReader(w.ToArray());

                long before = GC.GetAllocatedBytesForCurrentThread();
                Exception? thrown = null;
                try { reader.Item2(data); } catch (Exception e) { thrown = e; }
                Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.LessThan(1_000_000), $"bytes allocated by {reader.Item1}");
                Assert.That(thrown, Is.InstanceOf<ReaderException>(), reader.Item1);
            }, iter: 400, threads: 1);
    }

    // BindBytes took a maximum length and ignored it. Trace reports are the ones that may be any size.
    [Test]
    public void BoundBytesRespectTheirMaximumOnBothSides()
    {
        Gen.Select(Gen.Int[0, 80], Gen.Int[0, 80]).Sample((size, max) =>
        {
            byte[] data = new byte[size];
            var w = new ByteWriter();
            w.WriteInt32(size);
            w.WriteRaw(data);

            Action write = () => new PacketWriter(new ByteWriter()).BindBytes(ref data, max);
            Action read = () => { byte[] b = []; new PacketReader(new ByteReader(w.ToArray())).BindBytes(ref b, max); };
            Assert.That(() => write(), size > max ? NUnit.Framework.Throws.InstanceOf<WriterException>() : NUnit.Framework.Throws.Nothing);
            Assert.That(() => read(), size > max ? NUnit.Framework.Throws.InstanceOf<ReaderException>() : NUnit.Framework.Throws.Nothing);
        }, iter: 500);

        var big = ServerTracesPacket.Transfer(new byte[PacketBuffer.DefaultMaxLength * 3], []);
        Assert.That(Read<ServerTracesPacket>(big.Serialize().data).rawTraces, Has.Length.EqualTo(big.rawTraces.Length));
    }

    // WritePrefixedBytes(x) then ReadPrefixedBytes(maxLen: x.Length) must work, as it does for strings and ints.
    [Test]
    public void AMaximumLengthIsInclusiveForEveryPrefixedReader()
    {
        Gen.Int[1, 200].Sample(n =>
        {
            var w = new ByteWriter();
            w.WriteString(new string('a', n));
            w.WritePrefixedInts(new int[n]);
            w.WritePrefixedBytes(new byte[n]);

            var r = new ByteReader(w.ToArray());
            Assert.That(r.ReadString(maxLen: n), Has.Length.EqualTo(n));
            Assert.That(r.ReadPrefixedInts(maxLen: n), Has.Length.EqualTo(n));
            Assert.That(r.ReadPrefixedBytes(maxLen: n), Has.Length.EqualTo(n));
        }, iter: 200);
    }

    // 927c26f, d2510d8: direct hosting on IPv6 and on machines without it.
    [Test]
    public void EndpointsRoundTripThroughText()
    {
        var address = Gen.OneOf(Gen.Byte.Array[4], Gen.Byte.Array[16]).Select(b => new IPAddress(b));
        Gen.Select(address, Gen.Int[0, IPEndPoint.MaxPort], Gen.Int[0, IPEndPoint.MaxPort]).Sample((ip, port, fallback) =>
        {
            var endpoint = new IPEndPoint(ip, port);
            Assert.That(Endpoints.TryParse(endpoint.ToString(), (uint)fallback, out var parsed), Is.True, endpoint.ToString());
            Assert.That(parsed, Is.EqualTo(endpoint));

            Assert.That(Endpoints.TryParse(ip.ToString(), (uint)fallback, out var withDefault), Is.True, ip.ToString());
            Assert.That(withDefault, Is.EqualTo(new IPEndPoint(ip, fallback)));
        }, iter: Iterations);
    }

    // 7886a0e, 2ddf788, 925cb26: null and empty collections must stay distinct after syncing.
    [Test]
    public void NestedNullableCollectionsRoundTrip()
    {
        var serialization = new SyncSerialization(new EmptyTypeHelper());
        Gen.Select(Gen.String.Null().Array[0, 6].Null(), Gen.Int.List[0, 6].Null(), Gen.Int.Nullable()).Sample((strings, ints, number) =>
        {
            var w = new ByteWriter();
            serialization.WriteSync(w, strings);
            serialization.WriteSync(w, ints);
            serialization.WriteSync(w, number);

            var r = new ByteReader(w.ToArray());
            Assert.That(serialization.ReadSync<string?[]>(r), Is.EqualTo(strings?.Select(s => s == null ? null : ValidUtf16(s))));
            Assert.That(serialization.ReadSync<List<int>>(r), Is.EqualTo(ints));
            Assert.That(serialization.ReadSync<int?>(r), Is.EqualTo(number));
            Assert.That(r.Left, Is.Zero);
        }, iter: Iterations);
    }

    private class EmptyTypeHelper : SyncTypeHelper
    {
        public override List<Type> GetImplementations(Type baseType) => [];
    }

    private static T Read<T>(byte[] raw) where T : struct, IPacket
    {
        var packet = default(T);
        var reader = new ByteReader(raw);
        packet.Bind(new PacketReader(reader));
        Assert.That(reader.Left, Is.Zero, "bytes left over");
        return packet;
    }

    // UTF-8 can't carry unpaired surrogates; the encoder replaces them.
    private static string ValidUtf16(string s) => System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(s));
}
