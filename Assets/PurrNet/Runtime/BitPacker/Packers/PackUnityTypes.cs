using System.Runtime.CompilerServices;
using JetBrains.Annotations;
using PurrNet.Modules;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PurrNet.Packing
{
    [UsedImplicitly]
    public static class BitPackerUnityExtensions
    {
        [RegisterPackers]
        static void RegisterEqualityOverrides()
        {
            PurrEquality<Quaternion>.OverrideDefault(new QuaternionEqualityComparer());
        }

        [UsedImplicitly]
        static ushort PackHalf(float value)
        {
            value = value switch
            {
                // clamp to -1 to 1
                < -1f => -1f,
                > 1f => 1f,
                _ => value
            };

            // map -1 to 1 to 0 to 1 and then to 0 to 65535
            return (ushort)((value * 0.5f + 0.5f) * 65535);
        }

        [UsedImplicitly]
        static float UnpackHalf(ushort value)
        {
            return value / 65535f * 2f - 1f;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(this BitPacker packer, ForceMode value)
        {
            packer.WriteBits((ulong)(uint)value, 3);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(this BitPacker packer, ref ForceMode value)
        {
            value = (ForceMode)(int)packer.ReadBits(3);
        }

        [UsedByIL]
        public static void Write(this BitPacker packer, LayerMask value)
        {
            packer.Write((int)value);
        }

        [UsedByIL]
        public static void Read(this BitPacker packer, ref LayerMask value)
        {
            int val = default;
            packer.Read(ref val);
            value = val;
        }

        [UsedByIL]
        public static unsafe void Write(this BitPacker packer, Vector2 value)
        {
            var x = value.x;
            var y = value.y;

            uint xbits = *(uint*)&x;
            uint ybits = *(uint*)&y;

            ulong xyBits = ((ulong)xbits << 32) | ybits;

            packer.EnsureBitsExist(64);
            packer.WriteBitsWithoutChecks(xyBits, 64);
        }

        [UsedByIL]
        public static unsafe void Read(this BitPacker packer, ref Vector2 value)
        {
            ulong xyBits = packer.ReadBits(64);

            uint xbits = (uint)(xyBits >> 32);
            uint ybits = (uint)(xyBits & 0xFFFFFFFF);

            value.x = *(float*)&xbits;
            value.y = *(float*)&ybits;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(this BitPacker packer, Ray value)
        {
            packer.Write(value.origin);
            packer.Write(value.direction);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(this BitPacker packer, ref Ray value)
        {
            Vector3 origin = default;
            Vector3 direction = default;

            packer.Read(ref origin);
            packer.Read(ref direction);

            value = new Ray(origin, direction);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(this BitPacker packer, Ray2D value)
        {
            packer.Write(value.origin);
            packer.Write(value.direction);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(this BitPacker packer, ref Ray2D value)
        {
            Vector2 origin = default;
            Vector2 direction = default;

            packer.Read(ref origin);
            packer.Read(ref direction);

            value = new Ray2D(origin, direction);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe void Write(this BitPacker packer, Vector3 value)
        {
            var x = value.x;
            var y = value.y;
            var z = value.z;

            uint xbits = *(uint*)&x;
            uint ybits = *(uint*)&y;
            uint zbits = *(uint*)&z;

            ulong xyBits = ((ulong)xbits << 32) | ybits;

            packer.EnsureBitsExist(64 + 32);
            packer.WriteBitsWithoutChecks(xyBits, 64);
            packer.WriteBitsWithoutChecks(zbits, 32);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe void Read(this BitPacker packer, ref Vector3 value)
        {
            packer.EnsureReadableBits(packer.positionInBits, 96);
            ulong xyBits = packer.ReadBitsCore(64);
            ulong zbits = packer.ReadBitsCore(32);

            uint xbits = (uint)(xyBits >> 32);
            uint ybits = (uint)(xyBits & 0xFFFFFFFF);

            value.x = *(float*)&xbits;
            value.y = *(float*)&ybits;
            value.z = *(float*)&zbits;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe void Write(this BitPacker packer, Vector4 value)
        {
            var x = value.x;
            var y = value.y;
            var z = value.z;
            var w = value.w;

            uint xbits = *(uint*)&x;
            uint ybits = *(uint*)&y;
            uint zbits = *(uint*)&z;
            uint wbits = *(uint*)&w;

            ulong xyBits = ((ulong)xbits << 32) | ybits;
            ulong zwBits = ((ulong)zbits << 32) | wbits;

            packer.EnsureBitsExist(128);
            packer.WriteBitsWithoutChecks(xyBits, 64);
            packer.WriteBitsWithoutChecks(zwBits, 64);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe void Read(this BitPacker packer, ref Vector4 value)
        {
            packer.EnsureReadableBits(packer.positionInBits, 128);
            ulong xyBits = packer.ReadBitsCore(64);
            ulong zwBits = packer.ReadBitsCore(64);

            uint xbits = (uint)(xyBits >> 32);
            uint ybits = (uint)(xyBits & 0xFFFFFFFF);
            uint zbits = (uint)(zwBits >> 32);
            uint wbits = (uint)(zwBits & 0xFFFFFFFF);

            value.x = *(float*)&xbits;
            value.y = *(float*)&ybits;
            value.z = *(float*)&zbits;
            value.w = *(float*)&wbits;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(this BitPacker packer, Vector2Int value)
        {
            ulong xyBits = ((ulong)(uint)value.y << 32) | (uint)value.x;
            packer.EnsureBitsExist(64);
            packer.WriteBitsWithoutChecks(xyBits, 64);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(this BitPacker packer, ref Vector2Int value)
        {
            ulong xyBits = packer.ReadBits(64);
            value = new Vector2Int((int)(uint)xyBits, (int)(uint)(xyBits >> 32));
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(this BitPacker packer, Vector3Int value)
        {
            ulong xyBits = ((ulong)(uint)value.y << 32) | (uint)value.x;
            packer.EnsureBitsExist(96);
            packer.WriteBitsWithoutChecks(xyBits, 64);
            packer.WriteBitsWithoutChecks((uint)value.z, 32);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(this BitPacker packer, ref Vector3Int value)
        {
            packer.EnsureReadableBits(packer.positionInBits, 96);
            ulong xyBits = packer.ReadBitsCore(64);
            uint z = (uint)packer.ReadBitsCore(32);
            value = new Vector3Int((int)(uint)xyBits, (int)(uint)(xyBits >> 32), (int)z);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe void Write(this BitPacker packer, Quaternion value)
        {
            var x = value.x;
            var y = value.y;
            var z = value.z;
            var w = value.w;

            uint xbits = *(uint*)&x;
            uint ybits = *(uint*)&y;
            uint zbits = *(uint*)&z;
            uint wbits = *(uint*)&w;

            ulong xyBits = ((ulong)xbits << 32) | ybits;
            ulong zwBits = ((ulong)zbits << 32) | wbits;

            packer.EnsureBitsExist(128);
            packer.WriteBitsWithoutChecks(xyBits, 64);
            packer.WriteBitsWithoutChecks(zwBits, 64);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe void Read(this BitPacker packer, ref Quaternion value)
        {
            packer.EnsureReadableBits(packer.positionInBits, 128);
            ulong xyBits = packer.ReadBitsCore(64);
            ulong zwBits = packer.ReadBitsCore(64);

            uint xbits = (uint)(xyBits >> 32);
            uint ybits = (uint)(xyBits & 0xFFFFFFFF);
            uint zbits = (uint)(zwBits >> 32);
            uint wbits = (uint)(zwBits & 0xFFFFFFFF);

            value.x = *(float*)&xbits;
            value.y = *(float*)&ybits;
            value.z = *(float*)&zbits;
            value.w = *(float*)&wbits;
        }

        #if UNITY_2017_3_OR_NEWER
        [UsedByIL]
        public static void Write(this BitPacker packer, Pose value)
        {
            packer.Write(value.position);
            packer.Write(value.rotation);
        }

        [UsedByIL]
        private static bool DeltaWritePose(BitPacker packer, Pose old, Pose newValue)
        {
            var delta = new DeltaWritingScope(packer);

            delta.Write(old.position, newValue.position);
            delta.Write(old.rotation, newValue.rotation);

            return delta.Complete();
        }

        [UsedByIL]
        public static void Read(this BitPacker packer, ref Pose value)
        {
            packer.Read(ref value.position);
            packer.Read(ref value.rotation);
        }

        [UsedByIL]
        private static void DeltaReadPose(BitPacker packer, Pose old, ref Pose value)
        {
            if (!packer.ReadBit())
            {
                value.position = old.position;
                value.rotation = old.rotation;
                return;
            }

            var position = old.position;
            var rotation = old.rotation;

            DeltaPacker<Vector3>.Read(packer, old.position, ref position);
            DeltaPacker<Quaternion>.Read(packer, old.rotation, ref rotation);

            value.position = position;
            value.rotation = rotation;
        }
        #endif

        [UsedByIL]
        public static void Write(this BitPacker packer, Color32 value)
        {
            uint packed = ((uint)value.r << 24) | ((uint)value.g << 16) | ((uint)value.b << 8) | value.a;

            packer.EnsureBitsExist(32);
            packer.WriteBitsWithoutChecks(packed, 32);
        }

        [UsedByIL]
        public static void Read(this BitPacker packer, ref Color32 value)
        {
            uint packed = (uint)packer.ReadBits(32);

            value = new Color32(
                (byte)(packed >> 24),
                (byte)(packed >> 16),
                (byte)(packed >> 8),
                (byte)packed
            );
        }

        [UsedByIL]
        public static void Write(this BitPacker packer, Color value)
        {
            Color32 color32 = value;
            packer.Write(color32);
        }

        [UsedByIL]
        public static void Read(this BitPacker packer, ref Color value)
        {
            Color32 color32 = default;
            packer.Read(ref color32);
            value = color32;
        }

        [UsedByIL]
        public static unsafe void Write(this BitPacker packer, Rect value)
        {
            var x = value.x;
            var y = value.y;
            var w = value.width;
            var h = value.height;

            uint xbits = *(uint*)&x;
            uint ybits = *(uint*)&y;
            uint wbits = *(uint*)&w;
            uint hbits = *(uint*)&h;

            ulong xyBits = ((ulong)xbits << 32) | ybits;
            ulong whBits = ((ulong)wbits << 32) | hbits;

            packer.EnsureBitsExist(128);
            packer.WriteBitsWithoutChecks(xyBits, 64);
            packer.WriteBitsWithoutChecks(whBits, 64);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe void Read(this BitPacker packer, ref Rect value)
        {
            packer.EnsureReadableBits(packer.positionInBits, 128);
            ulong xyBits = packer.ReadBitsCore(64);
            ulong whBits = packer.ReadBitsCore(64);

            uint xbits = (uint)(xyBits >> 32);
            uint ybits = (uint)(xyBits & 0xFFFFFFFF);
            uint wbits = (uint)(whBits >> 32);
            uint hbits = (uint)(whBits & 0xFFFFFFFF);

            value = new Rect(*(float*)&xbits, *(float*)&ybits, *(float*)&wbits, *(float*)&hbits);
        }

        [UsedByIL]
        public static void Write(this BitPacker packer, Bounds value)
        {
            packer.Write(value.center);
            packer.Write(value.size);
        }

        [UsedByIL]
        public static void Read(this BitPacker packer, ref Bounds value)
        {
            Vector3 center = default;
            Vector3 size = default;

            packer.Read(ref center);
            packer.Read(ref size);

            value = new Bounds(center, size);
        }

        [UsedByIL]
        public static void Write(this BitPacker packer, BoundsInt value)
        {
            packer.Write(value.center);
            packer.Write(value.size);
        }

        [UsedByIL]
        public static void Read(this BitPacker packer, ref BoundsInt value)
        {
            Vector3Int center = default;
            Vector3Int size = default;

            packer.Read(ref center);
            packer.Read(ref size);

            value = new BoundsInt(center, size);
        }


        [UsedByIL]
        public static void Write(this BitPacker packer, UnloadSceneOptions value)
        {
            packer.WriteInteger((int)value, 1);
        }

        [UsedByIL]
        public static void Read(this BitPacker packer, ref UnloadSceneOptions value)
        {
            long intValue = default;
            packer.ReadInteger(ref intValue, 1);
            value = (UnloadSceneOptions)intValue;
        }

        [UsedByIL]
        public static void Write(this BitPacker packer, LoadSceneMode value)
        {
            packer.WriteInteger((int)value, 1);
        }

        [UsedByIL]
        public static void Read(this BitPacker packer, ref LoadSceneMode value)
        {
            long intValue = default;
            packer.ReadInteger(ref intValue, 1);
            value = (LoadSceneMode)intValue;
        }

        [UsedByIL]
        public static void Write(this BitPacker packer, LocalPhysicsMode value)
        {
            packer.WriteInteger((int)value, 2);
        }

        [UsedByIL]
        public static void Read(this BitPacker packer, ref LocalPhysicsMode value)
        {
            long intValue = default;
            packer.ReadInteger(ref intValue, 2);
            value = (LocalPhysicsMode)intValue;
        }

        [UsedByIL]
        public static void Write(this BitPacker packer, LoadSceneParameters value)
        {
            Packer<LoadSceneMode>.Write(packer, value.loadSceneMode);
            Packer<LocalPhysicsMode>.Write(packer, value.localPhysicsMode);
        }

        [UsedByIL]
        public static void Read(this BitPacker packer, ref LoadSceneParameters value)
        {
            LoadSceneMode loadSceneMode = default;
            LocalPhysicsMode localPhysicsMode = default;

            Packer<LoadSceneMode>.Read(packer, ref loadSceneMode);
            Packer<LocalPhysicsMode>.Read(packer, ref localPhysicsMode);

            value = new LoadSceneParameters
            {
                loadSceneMode = loadSceneMode,
                localPhysicsMode = localPhysicsMode
            };
        }
    }
}
