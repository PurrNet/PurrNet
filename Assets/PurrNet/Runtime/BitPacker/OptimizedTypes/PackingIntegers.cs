using System.Runtime.CompilerServices;
using PurrNet.Modules;
#if NETCOREAPP3_0_OR_GREATER || NET5_0_OR_GREATER
using System.Numerics;
#endif

namespace PurrNet.Packing
{
    public static class PackingIntegers
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static byte ZigzagEncode(sbyte i) => (byte)(((uint)i >> 7) ^ ((uint)i << 1));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static sbyte ZigzagDecode(byte i) => (sbyte)((i >> 1) ^ -(i & 1));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ushort ZigzagEncode(short i) => (ushort)(((uint)i >> 15) ^ ((uint)i << 1));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static short ZigzagDecode(ushort i) => (short)((i >> 1) ^ -(i & 1));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint ZigzagEncode(int i) => (uint)((i >> 31) ^ (i << 1));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ulong ZigzagEncode(long i) => (ulong)((i >> 63) ^ (i << 1));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ZigzagDecode(uint i) => (int)(i >> 1) ^ -(int)(i & 1);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long ZigzagDecode(ulong i) => ((long)(i >> 1) & 0x7FFFFFFFFFFFFFFFL) ^ ((long)(i << 63) >> 63);

#if !(NETCOREAPP3_0_OR_GREATER || NET5_0_OR_GREATER)
        private static readonly byte[] DeBruijnClz64 =
        {
            63, 62, 15, 61,  6, 14, 35, 60,
             2,  5, 13, 21, 25, 34, 46, 59,
             1,  8,  4, 27, 10, 12, 20, 41,
            18, 24, 30, 33, 39, 45, 51, 58,
             0, 16,  7, 36,  3, 22, 26, 47,
             9, 28, 11, 42, 19, 31, 40, 52,
            17, 37, 23, 48, 29, 43, 32, 53,
            38, 49, 44, 54, 50, 55, 56, 57
        };
#endif

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int CountLeadingZeroBits(ulong value)
        {
#if NETCOREAPP3_0_OR_GREATER || NET5_0_OR_GREATER
            return BitOperations.LeadingZeroCount(value);
#else
            if (value == 0) return 64;
            value |= value >> 1;
            value |= value >> 2;
            value |= value >> 4;
            value |= value >> 8;
            value |= value >> 16;
            value |= value >> 32;
            ulong msb = value ^ (value >> 1);
            return DeBruijnClz64[(int)(unchecked(msb * 0x03F79D71B4CB0A89UL) >> 58)];
#endif
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int CountLeadingZeroBits32(uint value)
        {
#if NETCOREAPP3_0_OR_GREATER || NET5_0_OR_GREATER
            return BitOperations.LeadingZeroCount(value);
#else
            return CountLeadingZeroBits(value) - 32;
#endif
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte GetPrefixBits(byte maxBitCount)
        {
            return maxBitCount <= 1 ? (byte)0 : (byte)(64 - CountLeadingZeroBits((ulong)(maxBitCount - 1)));
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(BitPacker packer, PackedUInt value)
        {
            Write(packer, new PackedULong(value.value));
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(BitPacker packer, ref PackedUInt value)
        {
            PackedULong packed = default;
            Read(packer, ref packed);
            value = new PackedUInt((uint)packed.value);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(BitPacker packer, PackedInt value)
        {
            Write(packer, new PackedULong(ZigzagEncode(value.value)));
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(BitPacker packer, ref PackedInt value)
        {
            PackedULong packed = default;
            Read(packer, ref packed);
            value = new PackedInt(ZigzagDecode((uint)packed.value));
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(BitPacker packer, PackedUShort value)
        {
            Write(packer, new PackedULong(value.value));
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(BitPacker packer, ref PackedUShort value)
        {
            PackedULong packed = default;
            Read(packer, ref packed);
            value = new PackedUShort((ushort)packed.value);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(BitPacker packer, PackedShort value)
        {
            Write(packer, new PackedULong(ZigzagEncode(value.value)));
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(BitPacker packer, ref PackedShort value)
        {
            PackedULong packed = default;
            Read(packer, ref packed);
            value = new PackedShort(ZigzagDecode((ushort)packed.value));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WritePrefixed(BitPacker packer, long value, byte maxBitCount)
        {
            ulong packedValue = ZigzagEncode(value);
            WritePrefixed(packer, packedValue, maxBitCount);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadPrefixed(BitPacker packer, ref long value, byte maxBitCount)
        {
            ulong packedValue = 0;
            ReadPrefixed(packer, ref packedValue, maxBitCount);
            value = ZigzagDecode(packedValue);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WritePrefixed(BitPacker packer, ulong value, byte maxBitCount)
        {
            byte prefixBits = GetPrefixBits(maxBitCount);
            if (value == 0)
            {
                if (prefixBits > 0)
                    packer.WriteBits(0UL, prefixBits);
                return;
            }

            byte bitCount = (byte)(64 - CountLeadingZeroBits(value));
            int totalBits = prefixBits + bitCount;
            if (totalBits <= 64)
            {
                packer.WriteBits(bitCount | (value << prefixBits), (byte)totalBits);
            }
            else
            {
                packer.WriteBits(bitCount, prefixBits);
                packer.WriteBits(value, bitCount);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadPrefixed(BitPacker packer, ref ulong value, byte maxBitCount)
        {
            byte prefixBits = GetPrefixBits(maxBitCount);

            if (prefixBits == 0)
            {
                value = 0;
                return;
            }

            int maxWireBits = prefixBits + maxBitCount;
            if (maxWireBits <= 64 && packer.HasReadableBits(maxWireBits))
            {
                ulong word = packer.PeekBitsWithoutChecks((byte)maxWireBits);
                byte bitCount = (byte)(word & ((1UL << prefixBits) - 1));
                if (bitCount == 0)
                {
                    packer.SkipBitsWithoutChecks(prefixBits);
                    value = 0;
                    return;
                }

                if (prefixBits + bitCount <= maxWireBits)
                {
                    value = (word >> prefixBits) & (bitCount == 64 ? ~0UL : (1UL << bitCount) - 1);
                    packer.SkipBitsWithoutChecks(prefixBits + bitCount);
                    return;
                }
            }

            byte bc = (byte)packer.ReadBits(prefixBits);
            value = bc == 0 ? 0UL : packer.ReadBits(bc);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(BitPacker packer, PackedULong value)
        {
            ulong uvalue = value.value;
            if (uvalue < 0x80UL)
            {
                packer.WriteBits(uvalue, 8);
                return;
            }

            // Assemble up to eight wire bytes before touching the backing buffer.
            // A 64-bit value needs at most two further bytes after this block.
            do
            {
                ulong encoded = 0;
                byte bits = 0;
                do
                {
                    ulong chunk = uvalue & 0x7FUL;
                    uvalue >>= 7;
                    if (uvalue != 0) chunk |= 0x80UL;
                    encoded |= chunk << bits;
                    bits += 8;
                } while (uvalue != 0 && bits < 64);

                packer.WriteBits(encoded, bits);
            } while (uvalue != 0);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(BitPacker packer, ref PackedULong value)
        {
            if (packer.HasReadableBits(64))
            {
                ulong word = packer.PeekBitsWithoutChecks(64);
                ulong b0 = word & 0xFFUL;
                if (b0 < 0x80UL)
                {
                    packer.SkipBitsWithoutChecks(8);
                    value.value = b0;
                    return;
                }

                ulong res = b0 & 0x7FUL;
                int consumed = 8;
                int sh = 7;
                while (consumed < 64)
                {
                    ulong b = (word >> consumed) & 0xFFUL;
                    res |= (b & 0x7FUL) << sh;
                    consumed += 8;
                    sh += 7;
                    if (b < 0x80UL)
                    {
                        packer.SkipBitsWithoutChecks(consumed);
                        value.value = res;
                        return;
                    }
                }

                packer.SkipBitsWithoutChecks(64);
                while (sh < 64)
                {
                    ulong chunk = packer.ReadBits(8);
                    res |= (chunk & 0x7FUL) << sh;
                    sh += 7;
                    if (chunk < 0x80UL) break;
                }

                value.value = res;
                return;
            }

            ulong result = 0;
            int shift = 0;

            while (shift < 64)
            {
                ulong chunk = packer.ReadBits(8);
                bool cont = (chunk & 0x80UL) != 0;
                result |= (chunk & 0x7FUL) << shift;
                shift += 7;

                if (!cont) break;
            }

            value.value = result;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(BitPacker packer, Size value)
        {
            uint v = value.value;
            if (v < 4u)
            {
                packer.WriteBits(v, 3);
                return;
            }

            ulong encoded = 0;
            int shift = 0;
            while (true)
            {
                ulong chunk = v & 3UL;
                v >>= 2;
                if (v != 0)
                    chunk |= 4UL;
                encoded |= chunk << shift;
                shift += 3;
                if (v == 0)
                    break;
            }

            packer.WriteBits(encoded, (byte)shift);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(BitPacker packer, ref Size value)
        {
            if (packer.HasReadableBits(48))
            {
                ulong word = packer.PeekBitsWithoutChecks(48);
                if ((word & 4UL) == 0)
                {
                    packer.SkipBitsWithoutChecks(3);
                    value.value = (uint)(word & 3UL);
                    return;
                }

                uint res = (uint)(word & 3UL);
                int bitShift = 3;
                int valShift = 2;
                while (valShift < 32)
                {
                    ulong group = (word >> bitShift) & 7UL;
                    res |= (uint)(group & 3UL) << valShift;
                    bitShift += 3;
                    valShift += 2;
                    if ((group & 4UL) == 0)
                        break;
                }

                packer.SkipBitsWithoutChecks(bitShift);
                value.value = res;
                return;
            }

            uint result = 0;
            int pointer = 0;
            bool continueReading;

            do
            {
                ulong group = packer.ReadBits(3);
                result |= (uint)(group & 3UL) << pointer;
                pointer += 2;
                continueReading = (group & 4UL) != 0;
            } while (continueReading && pointer < 32);

            value.value = result;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(BitPacker packer, PackedLong value)
        {
            Write(packer, new PackedULong(ZigzagEncode(value.value)));
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(BitPacker packer, ref PackedLong value)
        {
            PackedULong packed = default;
            Read(packer, ref packed);
            value = new PackedLong(ZigzagDecode(packed.value));
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(BitPacker packer, PackedByte value)
        {
            Write(packer, new PackedULong(value.value));
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(BitPacker packer, ref PackedByte value)
        {
            PackedULong packed = default;
            Read(packer, ref packed);
            value = new PackedByte((byte)packed.value);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(BitPacker packer, PackedSByte value)
        {
            Write(packer, new PackedByte(ZigzagEncode(value.value)));
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(BitPacker packer, ref PackedSByte value)
        {
            PackedByte packed = default;
            Read(packer, ref packed);
            value = new PackedSByte(ZigzagDecode(packed.value));
        }
    }
}
