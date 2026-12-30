using System.Collections.Generic;
using PurrNet.Packing;

namespace PurrNet.Modules
{
    internal sealed class NTEncodeCache
    {
        private struct Slot
        {
            public ushort baselineTick;
            public NetworkTransformVelocity baselineVelocity;
            public NetworkTransformVelocity derivedVelocity;
            public BitPacker bits;
        }

        private readonly Slot[] _slots = new Slot[3];
        private int _slotCount;
        private int _lastClaimed;
        private BitPacker _absolute;
        private bool _absoluteValid;
        private int _cachedTick = -1;

        public bool hasDelta => _slotCount > 0;

        // One state is a lot smaller than what the shared packers start with.
        private const int BUFFER_BYTES = 128;
        private static readonly Stack<BitPacker> _buffers = new();

        private static BitPacker RentBuffer()
        {
            lock (_buffers)
                return _buffers.Count > 0 ? _buffers.Pop() : new BitPacker(BUFFER_BYTES);
        }

        private static void ReturnBuffer(BitPacker buffer)
        {
            if (buffer == null)
                return;

            lock (_buffers)
                _buffers.Push(buffer);
        }

        public void Reserve()
        {
            _slots[0].bits ??= RentBuffer();
        }

        public void BeginTick(ushort tick)
        {
            if (_cachedTick == tick)
                return;

            _cachedTick = tick;
            _slotCount = 0;
            _absoluteValid = false;
        }

        public bool TryGetDelta(ushort baselineTick, in NetworkTransformVelocity baselineVelocity,
            out BitPacker bits, out NetworkTransformVelocity derivedVelocity)
        {
            for (int i = 0; i < _slotCount; i++)
            {
                ref var slot = ref _slots[i];
                if (slot.baselineTick != baselineTick || !VelocityEquals(slot.baselineVelocity, baselineVelocity))
                    continue;

                bits = slot.bits;
                derivedVelocity = slot.derivedVelocity;
                return true;
            }

            bits = null;
            derivedVelocity = default;
            return false;
        }

        public BitPacker ClaimDeltaSlot(ushort baselineTick, in NetworkTransformVelocity baselineVelocity)
        {
            _lastClaimed = _slotCount < _slots.Length ? _slotCount : _slots.Length - 1;
            ref var slot = ref _slots[_lastClaimed];
            slot.baselineTick = baselineTick;
            slot.baselineVelocity = baselineVelocity;
            slot.bits ??= RentBuffer();
            slot.bits.ResetPositionAndMode(false);
            return slot.bits;
        }

        public void CompleteDeltaSlot(in NetworkTransformVelocity derivedVelocity)
        {
            _slots[_lastClaimed].derivedVelocity = derivedVelocity;
            if (_lastClaimed == _slotCount)
                _slotCount++;
        }

        public BitPacker GetAbsolute(NetworkTransform nt)
        {
            if (!_absoluteValid)
            {
                _absolute ??= RentBuffer();
                _absolute.ResetPositionAndMode(false);
                nt.WriteAbsoluteState(_absolute);
                _absoluteValid = true;
            }

            return _absolute;
        }

        public void Dispose()
        {
            for (int i = 0; i < _slots.Length; i++)
            {
                ReturnBuffer(_slots[i].bits);
                _slots[i].bits = null;
            }

            ReturnBuffer(_absolute);
            _absolute = null;
            _slotCount = 0;
            _absoluteValid = false;
            _cachedTick = -1;
        }

        private static bool VelocityEquals(in NetworkTransformVelocity a, in NetworkTransformVelocity b)
        {
            return a.posX == b.posX && a.posY == b.posY && a.posZ == b.posZ &&
                   a.rotX == b.rotX && a.rotY == b.rotY && a.rotZ == b.rotZ && a.rotW == b.rotW &&
                   a.scaleX == b.scaleX && a.scaleY == b.scaleY && a.scaleZ == b.scaleZ;
        }
    }
}
