using System;
using System.Collections.Generic;
using PurrNet.Packing;
using PurrNet.Pooling;
using PurrNet.Transports;
using Unity.Mathematics;

namespace PurrNet.Modules
{
    /// <summary>
    /// Legacy NetworkTransform packet retained for source and binary compatibility.
    /// The built-in NetworkTransform module now uses the acknowledged unreliable stream below.
    /// </summary>
    public struct NetworkTransformDelta : IPackedAuto
    {
        public SceneID scene;
        public readonly ByteData packet;

        public NetworkTransformDelta(SceneID context, BitPacker packer)
        {
            scene = context;
            packet = packer.ToByteData();
        }
    }

    internal struct NetworkTransformUnreliableDelta : IPacked
    {
        public SceneID scene;
        public ushort seq;
        public ushort tick;
        public NetworkTransformUnreliableAckHeader? ack;
        public bool patch;
        public bool repair;
        public ByteData packet;

        public NetworkTransformUnreliableDelta(SceneID context, ushort seq, ushort tick, BitPacker packer)
        {
            scene = context;
            this.seq = seq;
            this.tick = tick;
            ack = null;
            patch = false;
            repair = false;
            packet = packer.ToByteData();
        }

        public void Write(BitPacker packer)
        {
            Packer<SceneID>.Write(packer, scene);
            Packer<ushort>.Write(packer, seq);
            Packer<ushort>.Write(packer, tick);
            packer.WriteBit(ack.HasValue);
            if (ack.HasValue)
            {
                Packer<ushort>.Write(packer, ack.Value.seq);
                Packer<uint>.Write(packer, ack.Value.ackBits);
            }

            packer.WriteBit(patch);
            packer.WriteBit(repair);
            Packer<Size>.Write(packer, packet.length);
            int pad = (8 - ((packer.positionInBits + 3) & 7)) & 7;
            packer.WriteBits((ulong)pad, 3);
            if (pad > 0)
                packer.WriteBits(0, (byte)pad);
            packer.WriteBytes(packet.span);
        }

        public void Read(BitPacker packer)
        {
            Packer<SceneID>.Read(packer, ref scene);
            Packer<ushort>.Read(packer, ref seq);
            Packer<ushort>.Read(packer, ref tick);
            if (packer.ReadBit())
            {
                var header = new NetworkTransformUnreliableAckHeader();
                Packer<ushort>.Read(packer, ref header.seq);
                Packer<uint>.Read(packer, ref header.ackBits);
                ack = header;
            }
            else ack = null;

            patch = packer.ReadBit();
            repair = packer.ReadBit();
            Size length = default;
            Packer<Size>.Read(packer, ref length);
            int pad = (int)packer.ReadBits(3);
            if (pad > 0)
                packer.SkipBits(pad);

            if (length.value == 0)
            {
                packet = new ByteData(Array.Empty<byte>(), 0, 0);
                return;
            }

            int byteLength = DeserializationLimits.ValidateByteLength(packer, length.value);
            packet = packer.ReadByteDataViewOrCopy(byteLength);
        }
    }

    internal struct NetworkTransformUnreliableAckHeader : IPackedAuto
    {
        public ushort seq;
        public uint ackBits;
    }

    internal struct NetworkTransformUnreliableAck : IPackedAuto
    {
        public SceneID scene;
        public ushort seq;
        public uint ackBits;
    }

    // Every transform the receiver could not record this tick, sent once per tick.
    internal struct NetworkTransformUnreliableNack : IPackedAuto
    {
        public SceneID scene;
        public DisposableList<NetworkID> ids;
        public DisposableList<ushort> ticks;
    }

    internal struct NetworkTransformInitialState : IPackedAuto
    {
        public SceneID scene;
        public NetworkID id;
        public NetworkTransformState state;
        public byte gen;
    }

    internal struct NTUnreliableEntry
    {
        public NetworkID nid;
        public NetworkTransformState state;
        public NetworkTransformVelocity velocity;
        public ushort tick;
        public byte gen;
        // Send-side only: non-wrapping epoch behind the byte gen.
        public uint genEpoch;
        // Send-side only: revision of the captured state, used for a cheap unchanged check.
        public uint revision;
        // Send-side only: the transform that wrote this entry, so ack adoption skips the registry search.
        public NetworkTransform transform;
        // Send-side only: the transform's registration count when this entry was written.
        public uint life;
        // Patch entry encoded against another baseline than the shared one.
        public bool own;
    }

    internal sealed class NTSharedEntries : List<NTUnreliableEntry>
    {
        public int refs;
        public bool hasAbsolute;

        private static readonly Stack<NTSharedEntries> _pool = new();

        public static NTSharedEntries Rent() => _pool.Count > 0 ? _pool.Pop() : new NTSharedEntries();

        public static void Retain(List<NTUnreliableEntry> entries)
        {
            if (entries is NTSharedEntries shared)
                shared.refs++;
        }

        public static void Release(List<NTUnreliableEntry> entries)
        {
            if (entries == null)
                return;

            if (entries is not NTSharedEntries shared)
            {
                ListPool<NTUnreliableEntry>.Destroy(entries);
                return;
            }

            if (--shared.refs > 0)
                return;

            shared.refs = 0;
            shared.hasAbsolute = false;
            shared.Clear();
            _pool.Push(shared);
        }
    }

    internal struct NTBaselineSlot
    {
        public bool has;
        public NetworkTransformState state;
        public NetworkTransformVelocity velocity;
        public ushort tick;
        public byte gen;
        public uint genEpoch;
        public uint revision;
        // Monotonic packet order — ushort seq wraps, so age math uses this instead.
        public uint order;
        // Set when the baseline was dropped (NACK, observer change): only entries sent after
        // floorTick may establish a new one, so a late ack cannot resurrect the dropped state.
        public bool hasFloor;
        public ushort floorTick;
        // Adopted from an own patch entry: same state as the shared copy, other velocity.
        public bool own;
    }

    internal enum NTWriteResult
    {
        Written,
        SkipAcked,
        Hold
    }

    internal class NTLastAdaptiveWrite
    {
        public ushort tick;
        public ushort prevTick;
        public ushort prevPrevTick;
        public uint revision;
        public NetworkTransformState state;
        public NetworkTransformState prevState;
        public NetworkTransformState prevPrevState;
        public byte refreshInterval;
        public bool hasPrev;
        public bool hasPrevPrev;
        public bool restConfirmed;
        public byte redundancy;
        public int refs;

        private static readonly Stack<NTLastAdaptiveWrite> _pool = new();

        public static NTLastAdaptiveWrite Rent() => _pool.Count > 0 ? _pool.Pop() : new NTLastAdaptiveWrite();

        public static void Release(NTLastAdaptiveWrite write)
        {
            if (write == null || --write.refs > 0)
                return;

            write.tick = 0;
            write.prevTick = 0;
            write.prevPrevTick = 0;
            write.revision = 0;
            write.state = default;
            write.prevState = default;
            write.prevPrevState = default;
            write.refreshInterval = 0;
            write.hasPrev = false;
            write.hasPrevPrev = false;
            write.restConfirmed = false;
            write.redundancy = 0;
            write.refs = 0;
            _pool.Push(write);
        }

        public bool ContentEquals(NTLastAdaptiveWrite other)
        {
            return tick == other.tick && prevTick == other.prevTick && prevPrevTick == other.prevPrevTick &&
                   revision == other.revision && refreshInterval == other.refreshInterval &&
                   hasPrev == other.hasPrev && hasPrevPrev == other.hasPrevPrev &&
                   restConfirmed == other.restConfirmed && redundancy == other.redundancy &&
                   state.Equals(other.state) && prevState.Equals(other.prevState) &&
                   prevPrevState.Equals(other.prevPrevState);
        }

        public void CopyFrom(NTLastAdaptiveWrite other)
        {
            tick = other.tick;
            prevTick = other.prevTick;
            prevPrevTick = other.prevPrevTick;
            revision = other.revision;
            state = other.state;
            prevState = other.prevState;
            prevPrevState = other.prevPrevState;
            refreshInterval = other.refreshInterval;
            hasPrev = other.hasPrev;
            hasPrevPrev = other.hasPrevPrev;
            restConfirmed = other.restConfirmed;
            redundancy = other.redundancy;
        }
    }

    internal struct NTUnreliableGeneration
    {
        public byte gen;
        public uint epoch;
    }

    internal struct NTUnreliableSlot
    {
        public bool used;
        public bool acked;
        public bool anchor;
        // Server fan-out: adopted at the common tick before its ack arrived.
        public bool optimistic;
        public ushort seq;
        public ushort tick;
        public uint order;
        public List<NTUnreliableEntry> entries;
        public bool patch;
    }

    internal class NTUnreliableSendStream
    {
        public bool asServer;
        public ushort nextSeq = 1;
        public uint nextOrder = 1;
        public long budgetBits;
        // Sorted by NetworkID. Once initialized, only transforms with an unacknowledged
        // revision remain here, avoiding a full visible-transform scan every tick.
        public bool pendingInitialized;
        public readonly List<NetworkTransform> pending = new();
        public NTBaselineSlot[] baselines = System.Array.Empty<NTBaselineSlot>();
        public bool[] pendingByIndex = System.Array.Empty<bool>();
        public bool[] ackCompleted = System.Array.Empty<bool>();
        public NTLastAdaptiveWrite[] adaptiveByIndex = System.Array.Empty<NTLastAdaptiveWrite>();

        public void EnsureBaselineCapacity(int count)
        {
            if (overrideByIndex.Length < baselines.Length)
                System.Array.Resize(ref overrideByIndex, baselines.Length);
            if (prevBaselines != null && prevBaselines.Length < baselines.Length)
                System.Array.Resize(ref prevBaselines, baselines.Length);
            if (baselines.Length >= count)
                return;
            int size = System.Math.Max(count, System.Math.Max(16, baselines.Length * 2));
            System.Array.Resize(ref baselines, size);
            System.Array.Resize(ref pendingByIndex, size);
            System.Array.Resize(ref ackCompleted, size);
            System.Array.Resize(ref adaptiveByIndex, size);
            System.Array.Resize(ref overrideByIndex, size);
            System.Array.Resize(ref ownTicks, size);
            if (prevBaselines != null)
                System.Array.Resize(ref prevBaselines, size);
        }

        // Global fan-out peer: transforms whose send state is this peer's own instead of the
        // shared stream's (it missed one of its baselines, or just started observing it).
        public bool[] overrideByIndex = new bool[0];
        public readonly List<int> overrides = new();
        // The last tick each transform was sent as an own patch entry.
        public ushort[] ownTicks = new ushort[0];

        public bool IsOverridden(int index) => index >= 0 && index < overrideByIndex.Length && overrideByIndex[index];

        // Shared stream only: the baseline each transform had before its latest adoption.
        public NTBaselineSlot[] prevBaselines;

        public NTLastAdaptiveWrite GetAdaptive(NetworkTransform nt)
        {
            int index = nt.GetNTIndex(asServer);
            return index >= 0 && index < adaptiveByIndex.Length ? adaptiveByIndex[index] : null;
        }

        public void SetAdaptive(NetworkTransform nt, NTLastAdaptiveWrite value)
        {
            int index = nt.GetNTIndex(asServer);
            if (index >= 0 && index < adaptiveByIndex.Length)
                SetAdaptiveAt(index, value);
        }

        public void SetAdaptiveAt(int index, NTLastAdaptiveWrite value)
        {
            var current = adaptiveByIndex[index];
            if (ReferenceEquals(current, value))
                return;

            if (value != null)
                value.refs++;
            adaptiveByIndex[index] = value;
            NTLastAdaptiveWrite.Release(current);
        }

        public void ReleaseAdaptive()
        {
            for (int i = 0; i < adaptiveByIndex.Length; i++)
                SetAdaptiveAt(i, null);
        }

        public bool IsPending(NetworkTransform nt)
        {
            int index = nt.GetNTIndex(asServer);
            return index >= 0 && index < pendingByIndex.Length && pendingByIndex[index];
        }

        public void SetPending(NetworkTransform nt, bool value)
        {
            int index = nt.GetNTIndex(asServer);
            if (index >= 0 && index < pendingByIndex.Length)
                pendingByIndex[index] = value;
        }
        // A targeted reliable reset advances the NetworkTransform's global generation, while
        // unaffected peers remain on their existing wire generation until the next global reset.
        public readonly Dictionary<NetworkID, NTUnreliableGeneration> generationOverrides = new();
        public readonly NTUnreliableSlot[] ring = new NTUnreliableSlot[NTUnreliable.RING_SIZE];
        // Sent anchor packets waiting for their common adoption tick, oldest first.
        public readonly List<NTDeferredAnchor> deferredAnchors = new();
        // Smoothed ticks between sending an anchor packet and its ack arriving.
        public float anchorAckLag;
        // Latest acknowledgement window, used to tell lost anchors from late ones.
        public bool hasAckWindow;
        public ushort lastAckSeq;
        public uint lastAckBits;

        // Follower state (see NetworkTransformModule): while leader is set, this stream's
        // per-transform arrays are stale and the leader's are authoritative.
        public NTUnreliableSendStream leader;
        public readonly List<NTUnreliableSendStream> followers = new();
        public ushort followRetryTick;
        public ushort lastSendTick;
        public bool hasSent;
        // This tick's packets, as indices into the module's share records.
        public readonly List<int> tickPackets = new();
        // Transforms invalidated since the last send pass (followers and leaders with followers).
        public readonly List<NetworkID> tickInvalidations = new();
        public bool tickFresh;
        public bool tickMixed;
        public bool tickShareable;
        public NTUnreliableSendStream tickOrigin;

        public void ReleaseDeferred()
        {
            for (int i = 0; i < deferredAnchors.Count; i++)
            {
                NTSharedEntries.Release(deferredAnchors[i].entries);
                if (deferredAnchors[i].excluded != null)
                    ListPool<NetworkID>.Destroy(deferredAnchors[i].excluded);
            }
            deferredAnchors.Clear();
        }
    }

    internal struct NTUnknownEntry
    {
        public NetworkID nid;
        public ushort tick;
        public byte gen;
        public long order;
        public bool absolute;
        public int dist;
        public int start;
        public bool patch;
        public bool own;
        public bool ownBase;
    }

    internal sealed class NTUnknownWait
    {
        // The latest entries, bodies appended in arrival order, replayed once the transform spawns.
        public readonly List<NTUnknownEntry> entries = new();
        public BitPacker body;
        public int bodyBits;
        // Arrived since the last flush (spawns are created after it), and flushes without news.
        public bool fresh;
        public int idle;
    }

    internal struct NTDeferredAnchor
    {
        public List<NTUnreliableEntry> entries;
        public bool patch;
        public List<NetworkID> excluded;
        public uint order;
        public ushort seq;
        public ushort tick;
        public byte repairs;
        // A peer's own copy of shared entries: its bytes, kept to resend the packet once if lost.
        public byte[] bytes;
        public int length;
    }

    // Receive-side baseline history, one state per sender tick. Entries name their baseline by
    // tick distance, so every peer that acknowledged the same tick decodes the same bytes.
    internal sealed class NTRecvHistory
    {
        // What usually changes from tick to tick.
        private struct Kept
        {
            public int posX, posY, posZ;
            public int velX, velY, velZ;
            public short rotX, rotY, rotZ, rotW;
            public short rotVelX, rotVelY, rotVelZ, rotVelW;
            public ushort tick;
            public byte gen;
            // Index into _rest plus one, 0 while the slot was never used.
            public byte rest;
        }

        // Past this many different ones there's nothing to share, so every slot gets its own.
        private const int MAX_SHARED_REST = 8;

        // What usually stays the same, kept once for all the states that share it.
        private struct Rest
        {
            public int uses;
            public bool hasPosition;
            public bool hasAbsolute;
            public NetworkTransformFrame frame;
            public NetworkID parentId;

            public bool Same(in Rest other)
            {
                return hasPosition == other.hasPosition && hasAbsolute == other.hasAbsolute &&
                       frame == other.frame && parentId.Equals(other.parentId) &&
                       parentId.scope.isBot == other.parentId.scope.isBot;
            }
        }

        private struct Scale
        {
            public CompressedVector3 value;
            public int velX, velY, velZ;

            public bool Same(in Scale other)
            {
                return value.x.rounded == other.value.x.rounded && value.y.rounded == other.value.y.rounded &&
                       value.z.rounded == other.value.z.rounded &&
                       velX == other.velX && velY == other.velY && velZ == other.velZ;
            }
        }

        private readonly Kept[] _kept = new Kept[NTUnreliable.MAX_BASELINE_AGE];
        private Rest[] _rest = new Rest[1];
        private int _lastRest;
        // One scale for all the states, until it changes for the first time.
        private Scale _scale;
        private bool _hasScale;
        private Scale[] _scales;
        // Only for transforms that use absolute positions.
        private double3[] _absolutes;
        // Only for rotations that don't fit in Kept, which a valid one always does.
        private PackedQuaternion[] _wide;

        // One bit per slot.
        private ulong _valid;
        private ulong _patched;
        private ulong _own;
        private ulong _isWide;

        // The sender adopts a patch entry over the shared packet's copy of the same tick.
        public void Store(in NTUnreliableEntry entry, bool patched)
        {
            int i = entry.tick % NTUnreliable.MAX_BASELINE_AGE;
            if (!patched && IsPatched(entry.tick))
                return;

            ref var kept = ref _kept[i];
            if (kept.rest != 0)
                _rest[kept.rest - 1].uses--;
            kept.rest = 0;

            var pos = entry.state.data.position.GetValueOrDefault();
            var vel = entry.velocity;
            kept.posX = pos.x.rounded;
            kept.posY = pos.y.rounded;
            kept.posZ = pos.z.rounded;
            kept.velX = vel.posX;
            kept.velY = vel.posY;
            kept.velZ = vel.posZ;
            kept.rotVelX = vel.rotX;
            kept.rotVelY = vel.rotY;
            kept.rotVelZ = vel.rotZ;
            kept.rotVelW = vel.rotW;
            kept.tick = entry.tick;
            kept.gen = entry.gen;
            kept.rest = (byte)(StoreRest(entry, i) + 1);
            StoreScale(entry, i);

            var absolute = entry.state.data.absolutePosition;
            if (absolute.HasValue)
            {
                _absolutes ??= new double3[NTUnreliable.MAX_BASELINE_AGE];
                _absolutes[i] = absolute.Value;
            }

            ulong bit = 1UL << i;
            var rot = entry.state.data.rotation;
            kept.rotX = (short)rot.x.value;
            kept.rotY = (short)rot.y.value;
            kept.rotZ = (short)rot.z.value;
            kept.rotW = (short)rot.w.value;

            if (kept.rotX != rot.x.value || kept.rotY != rot.y.value ||
                kept.rotZ != rot.z.value || kept.rotW != rot.w.value)
            {
                _wide ??= new PackedQuaternion[NTUnreliable.MAX_BASELINE_AGE];
                _wide[i] = rot;
                _isWide |= bit;
            }
            else _isWide &= ~bit;

            _valid |= bit;
            _patched = patched ? _patched | bit : _patched & ~bit;
            _own = entry.own ? _own | bit : _own & ~bit;
        }

        private void StoreScale(in NTUnreliableEntry entry, int slot)
        {
            var scale = new Scale
            {
                value = entry.state.data.scale,
                velX = entry.velocity.scaleX,
                velY = entry.velocity.scaleY,
                velZ = entry.velocity.scaleZ
            };

            if (_scales == null)
            {
                if (!_hasScale)
                {
                    _scale = scale;
                    _hasScale = true;
                    return;
                }

                if (_scale.Same(scale))
                    return;

                _scales = new Scale[NTUnreliable.MAX_BASELINE_AGE];
                for (int i = 0; i < _scales.Length; i++)
                    _scales[i] = _scale;
            }

            _scales[slot] = scale;
        }

        private int StoreRest(in NTUnreliableEntry entry, int slot)
        {
            var rest = new Rest
            {
                uses = 1,
                hasPosition = entry.state.data.position.HasValue,
                hasAbsolute = entry.state.data.absolutePosition.HasValue,
                frame = entry.state.frame,
                parentId = entry.state.parentId
            };

            if (_rest.Length > MAX_SHARED_REST)
            {
                _rest[slot] = rest;
                return slot;
            }

            if (_rest[_lastRest].uses > 0 && _rest[_lastRest].Same(rest))
            {
                _rest[_lastRest].uses++;
                return _lastRest;
            }

            int free = -1;
            for (int i = 0; i < _rest.Length; i++)
            {
                if (_rest[i].uses == 0)
                {
                    if (free < 0)
                        free = i;
                    continue;
                }

                if (_rest[i].Same(rest))
                {
                    _rest[i].uses++;
                    _lastRest = i;
                    return i;
                }
            }

            if (free < 0 && _rest.Length == MAX_SHARED_REST)
            {
                StopSharingRest();
                _rest[slot] = rest;
                return slot;
            }

            if (free < 0)
            {
                free = _rest.Length;
                Array.Resize(ref _rest, free * 2);
            }

            _rest[free] = rest;
            _lastRest = free;
            return free;
        }

        private void StopSharingRest()
        {
            var all = new Rest[NTUnreliable.MAX_BASELINE_AGE];
            for (int i = 0; i < _kept.Length; i++)
            {
                if (_kept[i].rest == 0)
                    continue;

                all[i] = _rest[_kept[i].rest - 1];
                all[i].uses = 1;
                _kept[i].rest = (byte)(i + 1);
            }

            _rest = all;
        }

        private static bool Has(ulong flags, int i) => (flags & (1UL << i)) != 0;

        public bool IsOwn(ushort tick)
        {
            int i = tick % NTUnreliable.MAX_BASELINE_AGE;
            return Has(_valid & _own, i) && _kept[i].tick == tick;
        }

        public bool IsPatched(ushort tick)
        {
            int i = tick % NTUnreliable.MAX_BASELINE_AGE;
            return Has(_valid & _patched, i) && _kept[i].tick == tick;
        }

        public void Invalidate(ushort tick)
        {
            int i = tick % NTUnreliable.MAX_BASELINE_AGE;
            if (_kept[i].tick == tick && !Has(_patched, i))
                _valid &= ~(1UL << i);
        }

        public bool TryGet(ushort tick, out NetworkTransformState state, out NetworkTransformVelocity velocity, out byte gen, bool own = false)
        {
            state = default;
            velocity = default;
            gen = 0;

            int i = tick % NTUnreliable.MAX_BASELINE_AGE;
            ref var kept = ref _kept[i];
            if (!Has(_valid, i) || kept.tick != tick || Has(_own, i) != own)
                return false;

            ref var rest = ref _rest[kept.rest - 1];
            if (rest.hasPosition)
            {
                state.data.position = new CompressedVector3(new CompressedFloat(kept.posX),
                    new CompressedFloat(kept.posY), new CompressedFloat(kept.posZ));
            }

            if (rest.hasAbsolute)
                state.data.absolutePosition = _absolutes[i];

            var scale = _scales != null ? _scales[i] : _scale;
            state.data.scale = scale.value;
            state.frame = rest.frame;
            state.parentId = rest.parentId;

            if (Has(_isWide, i))
            {
                state.data.rotation = _wide[i];
            }
            else
            {
                state.data.rotation.x.value = kept.rotX;
                state.data.rotation.y.value = kept.rotY;
                state.data.rotation.z.value = kept.rotZ;
                state.data.rotation.w.value = kept.rotW;
            }

            velocity.posX = kept.velX;
            velocity.posY = kept.velY;
            velocity.posZ = kept.velZ;
            velocity.scaleX = scale.velX;
            velocity.scaleY = scale.velY;
            velocity.scaleZ = scale.velZ;
            velocity.rotX = kept.rotVelX;
            velocity.rotY = kept.rotVelY;
            velocity.rotZ = kept.rotVelZ;
            velocity.rotW = kept.rotVelW;
            gen = kept.gen;
            return true;
        }

        public bool HasNewer(ushort tick)
        {
            for (int i = 0; i < _kept.Length; i++)
            {
                if (Has(_valid, i) && (short)(_kept[i].tick - tick) > 0)
                    return true;
            }

            return false;
        }

        public void Clear()
        {
            _valid = 0;
        }
    }

    internal class NTUnreliableRecvStream
    {
        public bool ackInit;
        public bool hasPatches;
        public ushort lastPatchTick;
        public ushort latestSeq;
        public long latestOrder;
        public uint ackBits;
        public bool ackDirty;
        public bool anchorUnacked;
        public byte ackDelayTicks;
        public byte packetsSinceAck;
        public bool offsetInit;
        public ushort offsetRef;
        public short devMaxA = short.MinValue;
        public short devMaxB = short.MinValue;
        public uint bucketStart;
        public short frozenDevMax;
        public bool hasFrozenDev;
        public ushort vouchedTick;
        public bool vouchedValid;
        // Transforms that entries arrived for before they were spawned here.
        public readonly Dictionary<NetworkID, NTUnknownWait> unknownWaiting = new();
        // Transforms whose deltas name a baseline that a repair may still bring.
        public readonly Dictionary<NetworkID, NTUnknownWait> baselineWaiting = new();
        public bool sendsRepairs;
        // Transforms to NACK at the end of this tick.
        public readonly Dictionary<NetworkID, ushort> pendingNacks = new();
        public readonly NTUnreliableSlot[] ring = new NTUnreliableSlot[NTUnreliable.RING_SIZE];
    }

    internal static class NTUnreliable
    {
        public const int RING_SIZE = 1024;
        // Entries reference their baseline by sender tick distance (1..MAX_BASELINE_AGE - 1), and
        // receivers keep one state per tick for MAX_BASELINE_AGE ticks. Prediction has a smaller bound:
        // beyond it, rotation extrapolation can overflow NormalizedFloat's delta prefix budget, so
        // both peers deterministically encode against the raw baseline instead.
        public const int DISTANCE_BITS = 6;
        public const int MAX_BASELINE_AGE = 1 << DISTANCE_BITS;
        public const int MAX_PREDICTED_BASELINE_AGE = 48;
        // Low-volume streams do not need an application-level ACK every network tick. High-volume
        // streams flush before the 32-packet selective-ACK window can leave a permanent blind spot.
        public const int ACK_INTERVAL_TICKS = 4;
        public const int ACK_PACKET_THRESHOLD = 24;
        public const int ACK_WINDOW = 32;

        /// <summary>
        /// Packets sent on ticks that are a multiple of this become the only ones that move a
        /// peer's delta baseline forward once it has one. Every peer therefore converges on the
        /// same baseline packet for every transform, so the per-peer share keys match and one
        /// encode serves the whole audience instead of one encode per peer. Acks arrive at
        /// most one ack interval after an anchor, so this equals the ack cadence.
        /// </summary>
        public const int BASELINE_ANCHOR_TICKS = ACK_INTERVAL_TICKS;

        public static bool IsAnchorTick(ushort tick) => tick % BASELINE_ANCHOR_TICKS == 0;

        // Held adaptive transforms still write on an anchor once their baseline is this old, so it
        // keeps moving forward and stays well inside MAX_BASELINE_AGE.
        public const int ANCHOR_REFRESH_AGE = 16;

        public const int ADAPTIVE_MAX_BACKFILL = 34;
        public const int ADAPTIVE_POS_TOLERANCE = 2;
        public const int ADAPTIVE_ROT_TOLERANCE = 4;
        public const int ADAPTIVE_SCALE_TOLERANCE = 2;

        public const byte BREAK_REDUNDANCY = 2;
        public const int REDUNDANCY_INTERVAL = 2;
        public const int VOUCH_SLACK_TICKS = 1;

        public static NetworkTransformState GetDeltaPrediction(in NetworkTransformState baseline,
            in NetworkTransformVelocity velocity, int distance)
        {
            return distance <= MAX_PREDICTED_BASELINE_AGE
                ? NetworkTransformVelocity.Predict(baseline, velocity, distance)
                : baseline;
        }

        public static bool ShouldApplyOrder(bool hasApplied, long lastApplied, long incoming)
        {
            return !hasApplied || incoming > lastApplied;
        }

        private static long ScaledTolerance(long baseTolerance, long velocityComponent, int shift, long capMultiplier,
            int driftSteps)
        {
            long scaled = (Math.Abs(velocityComponent) >> (NetworkTransformVelocity.FRACTION_BITS + shift)) *
                          driftSteps;

            if (capMultiplier > 0)
            {
                long cap = baseTolerance * capMultiplier;
                if (scaled > cap)
                    scaled = cap;
            }

            return scaled > baseTolerance ? scaled : baseTolerance;
        }

        public static bool PredictionMatches(in NetworkTransformState predicted, in NetworkTransformState current,
            in NetworkTransformVelocity velocity, int toleranceShift, long toleranceCap, int driftSteps = 1)
        {
            if (driftSteps < 1)
                driftSteps = 1;

            var p = predicted.data;
            var c = current.data;

            if (p.absolutePosition.HasValue || c.absolutePosition.HasValue)
            {
                if (!p.absolutePosition.HasValue || !c.absolutePosition.HasValue)
                    return false;
                if (!p.absolutePosition.Value.Equals(c.absolutePosition.Value))
                    return false;
            }
            else
            {
                if (p.position.HasValue != c.position.HasValue)
                    return false;

                if (p.position.HasValue)
                {
                    var pp = p.position.Value;
                    var cp = c.position.Value;
                    if (Math.Abs(pp.x.rounded - (long)cp.x.rounded) > ScaledTolerance(ADAPTIVE_POS_TOLERANCE, velocity.posX, toleranceShift, toleranceCap, driftSteps) ||
                        Math.Abs(pp.y.rounded - (long)cp.y.rounded) > ScaledTolerance(ADAPTIVE_POS_TOLERANCE, velocity.posY, toleranceShift, toleranceCap, driftSteps) ||
                        Math.Abs(pp.z.rounded - (long)cp.z.rounded) > ScaledTolerance(ADAPTIVE_POS_TOLERANCE, velocity.posZ, toleranceShift, toleranceCap, driftSteps))
                        return false;
                }
            }

            if (Math.Abs(p.rotation.x.value - (long)c.rotation.x.value) > ScaledTolerance(ADAPTIVE_ROT_TOLERANCE, velocity.rotX, toleranceShift, toleranceCap, driftSteps) ||
                Math.Abs(p.rotation.y.value - (long)c.rotation.y.value) > ScaledTolerance(ADAPTIVE_ROT_TOLERANCE, velocity.rotY, toleranceShift, toleranceCap, driftSteps) ||
                Math.Abs(p.rotation.z.value - (long)c.rotation.z.value) > ScaledTolerance(ADAPTIVE_ROT_TOLERANCE, velocity.rotZ, toleranceShift, toleranceCap, driftSteps) ||
                Math.Abs(p.rotation.w.value - (long)c.rotation.w.value) > ScaledTolerance(ADAPTIVE_ROT_TOLERANCE, velocity.rotW, toleranceShift, toleranceCap, driftSteps))
                return false;

            if (Math.Abs(p.scale.x.rounded - (long)c.scale.x.rounded) > ScaledTolerance(ADAPTIVE_SCALE_TOLERANCE, velocity.scaleX, toleranceShift, toleranceCap, driftSteps) ||
                Math.Abs(p.scale.y.rounded - (long)c.scale.y.rounded) > ScaledTolerance(ADAPTIVE_SCALE_TOLERANCE, velocity.scaleY, toleranceShift, toleranceCap, driftSteps) ||
                Math.Abs(p.scale.z.rounded - (long)c.scale.z.rounded) > ScaledTolerance(ADAPTIVE_SCALE_TOLERANCE, velocity.scaleZ, toleranceShift, toleranceCap, driftSteps))
                return false;

            return true;
        }

        public static void Release(NTUnreliableSlot[] ring)
        {
            for (int i = 0; i < ring.Length; i++)
            {
                if (ring[i].entries != null)
                    NTSharedEntries.Release(ring[i].entries);
                ring[i] = default;
            }
        }
    }
}
