using System.Runtime.CompilerServices;
using PurrNet.Modules;
using UnityEngine;

namespace PurrNet.Packing
{
    public static class DeltaPackVectors
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe bool BitsEqual(float a, float b) => *(uint*)&a == *(uint*)&b;

        [UsedByIL]
        private static bool WriteVector2(BitPacker packer, Vector2 oldvalue, Vector2 newvalue)
        {
            if (BitsEqual(oldvalue.x, newvalue.x) && BitsEqual(oldvalue.y, newvalue.y))
            {
                packer.WriteBit(false);
                return false;
            }

            packer.WriteBit(true);
            FloatPacking.WriteSingle(packer, oldvalue.x, newvalue.x);
            FloatPacking.WriteSingle(packer, oldvalue.y, newvalue.y);
            return true;
        }

        [UsedByIL]
        private static void ReadVector2(BitPacker packer, Vector2 oldvalue, ref Vector2 value)
        {
            if (packer.ReadBit())
            {
                FloatPacking.ReadSingle(packer, oldvalue.x, ref value.x);
                FloatPacking.ReadSingle(packer, oldvalue.y, ref value.y);
            }
            else value = oldvalue;
        }

        [UsedByIL]
        private static bool WriteVector3(BitPacker packer, Vector3 oldvalue, Vector3 newvalue)
        {
            if (BitsEqual(oldvalue.x, newvalue.x) && BitsEqual(oldvalue.y, newvalue.y) && BitsEqual(oldvalue.z, newvalue.z))
            {
                packer.WriteBit(false);
                return false;
            }

            packer.WriteBit(true);
            FloatPacking.WriteSingle(packer, oldvalue.x, newvalue.x);
            FloatPacking.WriteSingle(packer, oldvalue.y, newvalue.y);
            FloatPacking.WriteSingle(packer, oldvalue.z, newvalue.z);
            return true;
        }

        [UsedByIL]
        private static void ReadVector3(BitPacker packer, Vector3 oldvalue, ref Vector3 value)
        {
            if (packer.ReadBit())
            {
                FloatPacking.ReadSingle(packer, oldvalue.x, ref value.x);
                FloatPacking.ReadSingle(packer, oldvalue.y, ref value.y);
                FloatPacking.ReadSingle(packer, oldvalue.z, ref value.z);
            }
            else value = oldvalue;
        }

        [UsedByIL]
        private static bool WriteVector3(BitPacker packer, Vector3Int oldvalue, Vector3Int newvalue)
        {
            if (oldvalue.x == newvalue.x && oldvalue.y == newvalue.y && oldvalue.z == newvalue.z)
            {
                packer.WriteBit(false);
                return false;
            }

            packer.WriteBit(true);
            DeltaPackInteger.WriteInt32(packer, oldvalue.x, newvalue.x);
            DeltaPackInteger.WriteInt32(packer, oldvalue.y, newvalue.y);
            DeltaPackInteger.WriteInt32(packer, oldvalue.z, newvalue.z);
            return true;
        }

        [UsedByIL]
        private static void ReadVector3(BitPacker packer, Vector3Int oldvalue, ref Vector3Int value)
        {
            if (packer.ReadBit())
            {
                int x = default, y = default, z = default;
                DeltaPackInteger.ReadInt32(packer, oldvalue.x, ref x);
                DeltaPackInteger.ReadInt32(packer, oldvalue.y, ref y);
                DeltaPackInteger.ReadInt32(packer, oldvalue.z, ref z);

                value = new Vector3Int(x, y, z);
            }
            else value = oldvalue;
        }

        [UsedByIL]
        private static bool WriteVector4(BitPacker packer, Vector4 oldvalue, Vector4 newvalue)
        {
            if (BitsEqual(oldvalue.x, newvalue.x) && BitsEqual(oldvalue.y, newvalue.y) &&
                BitsEqual(oldvalue.z, newvalue.z) && BitsEqual(oldvalue.w, newvalue.w))
            {
                packer.WriteBit(false);
                return false;
            }

            packer.WriteBit(true);
            FloatPacking.WriteSingle(packer, oldvalue.x, newvalue.x);
            FloatPacking.WriteSingle(packer, oldvalue.y, newvalue.y);
            FloatPacking.WriteSingle(packer, oldvalue.z, newvalue.z);
            FloatPacking.WriteSingle(packer, oldvalue.w, newvalue.w);
            return true;
        }

        [UsedByIL]
        private static void ReadVector4(BitPacker packer, Vector4 oldvalue, ref Vector4 value)
        {
            if (packer.ReadBit())
            {
                FloatPacking.ReadSingle(packer, oldvalue.x, ref value.x);
                FloatPacking.ReadSingle(packer, oldvalue.y, ref value.y);
                FloatPacking.ReadSingle(packer, oldvalue.z, ref value.z);
                FloatPacking.ReadSingle(packer, oldvalue.w, ref value.w);
            }
            else value = oldvalue;
        }

        [UsedByIL]
        private static bool WriteQuaternion(BitPacker packer, Quaternion oldvalue, Quaternion newvalue)
        {
            if (BitsEqual(oldvalue.x, newvalue.x) && BitsEqual(oldvalue.y, newvalue.y) &&
                BitsEqual(oldvalue.z, newvalue.z) && BitsEqual(oldvalue.w, newvalue.w))
            {
                packer.WriteBit(false);
                return false;
            }

            packer.WriteBit(true);
            FloatPacking.WriteSingle(packer, oldvalue.x, newvalue.x);
            FloatPacking.WriteSingle(packer, oldvalue.y, newvalue.y);
            FloatPacking.WriteSingle(packer, oldvalue.z, newvalue.z);
            FloatPacking.WriteSingle(packer, oldvalue.w, newvalue.w);
            return true;
        }

        [UsedByIL]
        private static void ReadQuaternion(BitPacker packer, Quaternion oldvalue, ref Quaternion value)
        {
            if (packer.ReadBit())
            {
                FloatPacking.ReadSingle(packer, oldvalue.x, ref value.x);
                FloatPacking.ReadSingle(packer, oldvalue.y, ref value.y);
                FloatPacking.ReadSingle(packer, oldvalue.z, ref value.z);
                FloatPacking.ReadSingle(packer, oldvalue.w, ref value.w);
            }
            else value = oldvalue;
        }
    }
}
