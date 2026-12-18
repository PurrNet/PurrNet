using System;
using System.Collections.Generic;
using NUnit.Framework;
using PurrNet;
using PurrNet.Modules;
using PurrNet.Packing;
using PurrNet.Pooling;
using PurrNet.Transports;
using UnityEngine;

public class PerfAndBandwidthOptimizationTests
{
    [OneTimeSetUp]
    public void Init()
    {
        NetworkManager.LoadOrGenerateHashes();
        PackCollections.RegisterDisposableArray<byte>();
        PackCollections.RegisterDisposableDictionary<int, string>();
    }

    [Test]
    public void DeltaListAndArray_DistinctInstancesWithEqualContents_WriteSingleBit()
    {
        var listA = new List<int> { 10, 20, 30, 40, 50 };
        var listB = new List<int> { 10, 20, 30, 40, 50 };

        using (var packer = BitPackerPool.Get())
        {
            bool changed = DeltaPacker<List<int>>.Write(packer, listA, listB);
            Assert.That(changed, Is.False, "Distinct List<int> with equal contents must not re-serialize");
            Assert.That(packer.positionInBits, Is.EqualTo(1));

            packer.ResetPositionAndMode(true);
            List<int> output = null;
            DeltaPacker<List<int>>.Read(packer, listA, ref output);
            Assert.That(output, Is.EqualTo(listA));
        }

        var arrA = new[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var arrB = new[] { 1, 2, 3, 4, 5, 6, 7, 8 };

        using (var packer = BitPackerPool.Get())
        {
            bool changed = DeltaPacker<int[]>.Write(packer, arrA, arrB);
            Assert.That(changed, Is.False, "Distinct int[] with equal contents must not re-serialize");
            Assert.That(packer.positionInBits, Is.EqualTo(1));

            packer.ResetPositionAndMode(true);
            int[] output = null;
            DeltaPacker<int[]>.Read(packer, arrA, ref output);
            Assert.That(output, Is.EqualTo(arrA));
        }
    }

    [Test]
    public void ByteArrayAndDisposableByteArray_RoundTripAllAlignmentsAndLengths()
    {
        int[] lengths = { 0, 1, 2, 7, 8, 9, 15, 16, 17, 63, 64, 65, 257 };

        for (int align = 0; align < 8; align++)
        {
            foreach (int len in lengths)
            {
                var input = new byte[len];
                for (int i = 0; i < len; i++)
                    input[i] = (byte)(i * 37 + align * 13 + 7);

                using var packer = BitPackerPool.Get();
                if (align > 0)
                    packer.WriteBits((1UL << align) - 1, (byte)align);

                Packer<byte[]>.Write(packer, input);
                var dArr = DisposableArray<byte>.Create(len);
                try
                {
                    for (int i = 0; i < len; i++)
                        dArr[i] = input[i];
                    Packer<DisposableArray<byte>>.Write(packer, dArr);
                }
                finally
                {
                    dArr.Dispose();
                }

                packer.ResetPositionAndMode(true);
                if (align > 0)
                    Assert.That(packer.ReadBits((byte)align), Is.EqualTo((1UL << align) - 1));

                byte[] decodedArr = null;
                Packer<byte[]>.Read(packer, ref decodedArr);
                Assert.That(decodedArr, Is.EqualTo(input), $"byte[] mismatch align={align} len={len}");

                DisposableArray<byte> decodedDArr = default;
                Packer<DisposableArray<byte>>.Read(packer, ref decodedDArr);
                try
                {
                    Assert.That(decodedDArr.Count, Is.EqualTo(len));
                    for (int i = 0; i < len; i++)
                        Assert.That(decodedDArr[i], Is.EqualTo(input[i]), $"DisposableArray<byte> mismatch align={align} len={len} i={i}");
                }
                finally
                {
                    decodedDArr.Dispose();
                }
            }
        }
    }

    [Test]
    public void UnionRPCHeader_FlatDelta_RoundTripsAllKindsAndTransitions()
    {
        var sequence = new[]
        {
            default(UnionRPCHeader),
            new UnionRPCHeader(new NetworkIdentityRPCHeader
            {
                networkId = new NetworkID(1, new PlayerID(0, false)),
                sceneId = new SceneID(0),
                rpcId = new Size(3),
                senderId = new PlayerID(1, false),
                targetId = null
            }),
            // Identical repeat (should take 1 bit)
            new UnionRPCHeader(new NetworkIdentityRPCHeader
            {
                networkId = new NetworkID(1, new PlayerID(0, false)),
                sceneId = new SceneID(0),
                rpcId = new Size(3),
                senderId = new PlayerID(1, false),
                targetId = null
            }),
            // Next identity with bot sender + targetId
            new UnionRPCHeader(new NetworkIdentityRPCHeader
            {
                networkId = new NetworkID(2, new PlayerID(5, true)),
                sceneId = new SceneID(2),
                rpcId = new Size(4),
                senderId = new PlayerID(2, true),
                targetId = new PlayerID(9, false)
            }),
            // Module RPC with target changed to different bot
            new UnionRPCHeader(new NetworkModuleRPCHeader
            {
                networkId = new NetworkID(2, new PlayerID(5, true)),
                sceneId = new SceneID(2),
                childId = new Size(7),
                rpcId = new Size(5),
                senderId = new PlayerID(2, true),
                targetId = new PlayerID(9, true)
            }),
            // Module RPC with target cleared to null
            new UnionRPCHeader(new NetworkModuleRPCHeader
            {
                networkId = new NetworkID(3, new PlayerID(5, true)),
                sceneId = new SceneID(2),
                childId = new Size(8),
                rpcId = new Size(5),
                senderId = new PlayerID(2, false),
                targetId = null
            }),
            // Static RPC
            new UnionRPCHeader(new StaticRPCHeader
            {
                typeHash = 0xDEADBEEFu,
                rpcId = new Size(12),
                senderId = new PlayerID(4, false),
                targetId = new PlayerID(1, false)
            }),
            // Static RPC same kind
            new UnionRPCHeader(new StaticRPCHeader
            {
                typeHash = 0xDEADBEEFu,
                rpcId = new Size(13),
                senderId = new PlayerID(4, false),
                targetId = null
            }),
            // Back to default/empty
            default(UnionRPCHeader),
            // Back to Identity
            new UnionRPCHeader(new NetworkIdentityRPCHeader
            {
                networkId = new NetworkID(100, default),
                sceneId = new SceneID(1),
                rpcId = new Size(0),
                senderId = PlayerID.Server,
                targetId = null
            })
        };

        for (int align = 0; align < 8; align++)
        {
            using var packer = BitPackerPool.Get();
            if (align > 0)
                packer.WriteBits(0, (byte)align);

            var prev = default(UnionRPCHeader);
            for (int i = 0; i < sequence.Length; i++)
            {
                int before = packer.positionInBits;
                bool changed = DeltaPacker<UnionRPCHeader>.Write(packer, prev, sequence[i]);
                if (i == 0 || i == 2)
                {
                    Assert.That(changed, Is.False);
                    Assert.That(packer.positionInBits - before, Is.EqualTo(1));
                }
                prev = sequence[i];
            }

            packer.ResetPositionAndMode(true);
            if (align > 0)
                packer.ReadBits((byte)align);

            prev = default;
            for (int i = 0; i < sequence.Length; i++)
            {
                var decoded = default(UnionRPCHeader);
                DeltaPacker<UnionRPCHeader>.Read(packer, prev, ref decoded);
                Assert.That(decoded, Is.EqualTo(sequence[i]), $"Header mismatch at index {i} align={align}");
                Assert.That(decoded.senderId.isBot, Is.EqualTo(sequence[i].senderId.isBot), $"senderId.isBot mismatch at {i}");
                if (sequence[i].targetId.HasValue)
                    Assert.That(decoded.targetId.Value.isBot, Is.EqualTo(sequence[i].targetId.Value.isBot), $"targetId.isBot mismatch at {i}");
                prev = decoded;
            }
        }
    }

    [Test]
    public void UnionRPCHeader_ConsecutiveIdentityDelta_UsesCompactBitBudget()
    {
        var a = new UnionRPCHeader(new NetworkIdentityRPCHeader
        {
            networkId = new NetworkID(10, default),
            sceneId = new SceneID(0),
            rpcId = new Size(1),
            senderId = new PlayerID(1, false),
            targetId = null
        });
        var b = new UnionRPCHeader(new NetworkIdentityRPCHeader
        {
            networkId = new NetworkID(11, default),
            sceneId = new SceneID(0),
            rpcId = new Size(2),
            senderId = new PlayerID(2, false),
            targetId = null
        });

        using var packer = BitPackerPool.Get();
        DeltaPacker<UnionRPCHeader>.Write(packer, a, b);
        Assert.That(packer.positionInBits, Is.LessThanOrEqualTo(27),
            $"Expected flat UnionRPCHeader delta <= 27 bits, got {packer.positionInBits}");
    }

    [Test]
    public void PackedQuaternion_NonDeltaSmallest3_RoundTripsAndSavesBits()
    {
        var rng = new System.Random(42);
        long totalBits = 0;
        const int count = 1000;

        for (int i = 0; i < count; i++)
        {
            var q = (PackedQuaternion)Quaternion.Euler(rng.Next(-180, 180), rng.Next(-180, 180), rng.Next(-180, 180));
            using var packer = BitPackerPool.Get();
            Packer<PackedQuaternion>.Write(packer, q);
            totalBits += packer.positionInBits;

            packer.ResetPositionAndMode(true);
            var decoded = default(PackedQuaternion);
            Packer<PackedQuaternion>.Read(packer, ref decoded);
            Assert.That(decoded, Is.EqualTo(q));
        }

        double avgBits = (double)totalBits / count;
        Assert.That(avgBits, Is.LessThan(48.0), $"Expected smallest-3 average < 48 bits, got {avgBits:F1}");

        // Non-derivable fallback round-trip
        var nonDerivable = new PackedQuaternion
        {
            x = new NormalizedFloat(3),
            y = new NormalizedFloat(5),
            z = new NormalizedFloat(7),
            w = new NormalizedFloat(11)
        };
        using (var packer = BitPackerPool.Get())
        {
            Packer<PackedQuaternion>.Write(packer, nonDerivable);
            packer.ResetPositionAndMode(true);
            var decoded = default(PackedQuaternion);
            Packer<PackedQuaternion>.Read(packer, ref decoded);
            Assert.That(decoded, Is.EqualTo(nonDerivable));
        }
    }

    [Test]
    public void SizeAndPackedULong_RoundTripAllAlignmentsAndBoundaries()
    {
        uint[] sizeValues = { 0, 1, 2, 3, 4, 15, 16, 63, 64, 255, 256, 4095, 65535, 1000000, uint.MaxValue };
        ulong[] ulongValues = { 0, 1, 127, 128, 16383, 16384, (1UL << 21) - 1, 1UL << 21, uint.MaxValue, 1UL << 55, 1UL << 56, ulong.MaxValue - 1, ulong.MaxValue };

        for (int align = 0; align < 8; align++)
        {
            using var packer = BitPackerPool.Get();
            if (align > 0)
                packer.WriteBits(0, (byte)align);

            foreach (uint v in sizeValues)
                PackingIntegers.Write(packer, new Size(v));
            foreach (ulong v in ulongValues)
                PackingIntegers.Write(packer, new PackedULong(v));

            packer.ResetPositionAndMode(true);
            if (align > 0)
                packer.ReadBits((byte)align);

            foreach (uint expected in sizeValues)
            {
                Size actual = default;
                PackingIntegers.Read(packer, ref actual);
                Assert.That(actual.value, Is.EqualTo(expected), $"Size mismatch align={align} v={expected}");
            }

            foreach (ulong expected in ulongValues)
            {
                PackedULong actual = default;
                PackingIntegers.Read(packer, ref actual);
                Assert.That(actual.value, Is.EqualTo(expected), $"PackedULong mismatch align={align} v={expected}");
            }
        }
    }

    [Test]
    public void StringsAndUtf8_RoundTripAllAlignmentsAndLengths()
    {
        string[] cases =
        {
            null,
            string.Empty,
            "a",
            "hello",
            "01234567",
            "012345678",
            new string('x', 256),
            new string('y', 300)
        };

        for (int align = 0; align < 8; align++)
        {
            using var packer = BitPackerPool.Get();
            if (align > 0)
                packer.WriteBits(0, (byte)align);

            foreach (var s in cases)
                PackStrings.Write(packer, s);

            packer.ResetPositionAndMode(true);
            if (align > 0)
                packer.ReadBits((byte)align);

            foreach (var expected in cases)
            {
                string actual = "sentinel";
                PackStrings.Read(packer, ref actual);
                Assert.That(actual, Is.EqualTo(expected), $"PackStrings mismatch align={align} len={expected?.Length}");
            }
        }

        string[] utf8Cases = { null, string.Empty, "ASCII", "日本語テスト🚀", new string('é', 200) };
        for (int align = 0; align < 8; align++)
        {
            using var packer = BitPackerPool.Get();
            if (align > 0)
                packer.WriteBits(0, (byte)align);

            foreach (var s in utf8Cases)
                packer.WriteString(System.Text.Encoding.UTF8, s);

            packer.ResetPositionAndMode(true);
            if (align > 0)
                packer.ReadBits((byte)align);

            foreach (var expected in utf8Cases)
            {
                string actual = packer.ReadString(System.Text.Encoding.UTF8);
                Assert.That(actual, Is.EqualTo(expected), $"WriteString/ReadString mismatch align={align}");
            }
        }
    }

    [Test]
    public void NullablesDelta_And_DisposableDictionaryUnchangedPrecheck()
    {
        using (var packer = BitPackerPool.Get())
        {
            int? a = null, b = null, c = 42, d = 99;
            Assert.That(DeltaPacker<int?>.Write(packer, a, b), Is.False);
            Assert.That(packer.positionInBits, Is.EqualTo(1));
            Assert.That(DeltaPacker<int?>.Write(packer, a, c), Is.True);
            Assert.That(DeltaPacker<int?>.Write(packer, c, c), Is.False);
            Assert.That(DeltaPacker<int?>.Write(packer, c, d), Is.True);
            Assert.That(DeltaPacker<int?>.Write(packer, d, a), Is.True);

            packer.ResetPositionAndMode(true);
            int? r = 123;
            DeltaPacker<int?>.Read(packer, a, ref r); Assert.That(r, Is.Null);
            DeltaPacker<int?>.Read(packer, a, ref r); Assert.That(r, Is.EqualTo(42));
            DeltaPacker<int?>.Read(packer, c, ref r); Assert.That(r, Is.EqualTo(42));
            DeltaPacker<int?>.Read(packer, c, ref r); Assert.That(r, Is.EqualTo(99));
            DeltaPacker<int?>.Read(packer, d, ref r); Assert.That(r, Is.Null);
        }

        var dictA = DisposableDictionary<int, string>.Create();
        var dictB = DisposableDictionary<int, string>.Create();
        try
        {
            dictA[1] = "one"; dictA[2] = "two";
            dictB[2] = "two"; dictB[1] = "one";

            using (var packer = BitPackerPool.Get())
            {
                bool changed = DeltaPacker<DisposableDictionary<int, string>>.Write(packer, dictA, dictB);
                Assert.That(changed, Is.False);
                Assert.That(packer.positionInBits, Is.EqualTo(1));
            }
        }
        finally
        {
            dictA.Dispose();
            dictB.Dispose();
        }
    }

    [Test]
    public void NetworkTransformUnreliableDelta_Read_AllocatesZeroManagedBytes()
    {
        using var inner = BitPackerPool.Get();
        for (int i = 0; i < 64; i++)
            inner.WriteBits((ulong)(i * 7 + 3), 32);

        var outgoing = new NetworkTransformUnreliableDelta(new SceneID(1), 42, 100, inner);

        using var wire = BitPackerPool.Get();
        outgoing.Write(wire);
        var wireBytes = wire.ToByteData();

        // Warmup
        for (int i = 0; i < 16; i++)
        {
            using var reader = BitPackerPool.Get(wireBytes);
            var incoming = default(NetworkTransformUnreliableDelta);
            incoming.Read(reader);
            Assert.That(incoming.packet.length, Is.EqualTo(outgoing.packet.length));
        }

        GC.GetAllocatedBytesForCurrentThread();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            using var reader = BitPackerPool.Get(wireBytes);
            var incoming = default(NetworkTransformUnreliableDelta);
            incoming.Read(reader);
            if (incoming.packet.length != outgoing.packet.length)
                Assert.Fail("Packet length mismatch");
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.EqualTo(0), $"NetworkTransformUnreliableDelta.Read allocated {allocated} bytes");
    }

    [Test]
    public void ForceMode_BitPacker_RoundTripsAllValuesIn3Bits()
    {
        ForceMode[] modes = { ForceMode.Force, ForceMode.Impulse, ForceMode.VelocityChange, ForceMode.Acceleration };
        using var packer = BitPackerPool.Get();
        foreach (var m in modes)
            packer.Write(m);

        Assert.That(packer.positionInBits, Is.EqualTo(modes.Length * 3));
        packer.ResetPositionAndMode(true);
        foreach (var expected in modes)
        {
            ForceMode actual = default;
            packer.Read(ref actual);
            Assert.That(actual, Is.EqualTo(expected));
        }
    }

    [Test]
    public void BitData_Equals_AlignedAndUnaligned()
    {
        using var a = BitPackerPool.Get();
        using var b = BitPackerPool.Get();
        for (int i = 0; i < 10; i++)
        {
            a.WriteBits((ulong)(i * 12345 + 7), 37);
            b.WriteBits((ulong)(i * 12345 + 7), 37);
        }

        var da = new BitData(a);
        var db = new BitData(b);
        Assert.That(da.Equals(db), Is.True);

        // Unaligned slices
        var ua = new BitData(a, 3, 250);
        var ub = new BitData(b, 3, 250);
        Assert.That(ua.Equals(ub), Is.True);

        b.WriteAt(200, !((b.buffer[200 >> 3] & (1 << (200 & 7))) != 0));
        Assert.That(da.Equals(db), Is.False);
        Assert.That(ua.Equals(ub), Is.False);
    }
}
