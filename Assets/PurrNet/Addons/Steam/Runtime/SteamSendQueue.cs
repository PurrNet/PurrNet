#if !(UNITY_STANDALONE_WIN || UNITY_STANDALONE_LINUX || UNITY_STANDALONE_OSX || STEAMWORKS_WIN || STEAMWORKS_LIN_OSX)
#define DISABLESTEAMWORKS
#endif

#if STEAMWORKS_NET
#define STEAMWORKS_NET_PACKAGE
#endif

#if STEAMWORKS_NET_PACKAGE
#undef PURRNET_FACEPUNCH
#endif

#if (STEAMWORKS_NET_PACKAGE || PURRNET_FACEPUNCH) && !DISABLESTEAMWORKS
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PurrNet.Transports;
#if PURRNET_FACEPUNCH
using EResult = Steamworks.Result;
#else
using Steamworks;
#endif

namespace PurrNet.Steam
{
    // A false Send/Pump result requires disconnecting to avoid losing reliable data.
    internal sealed class SteamSendQueue
    {
        internal const int MaxQueuedBytes = 1024 * 1024;
        internal const int MaxQueuedMessages = 1024;
        internal const double MaxQueueAgeSeconds = 10;
        internal const double MaxCountedCheckGapSeconds = 0.5;

#if PURRNET_FACEPUNCH
        private const EResult Ok = EResult.OK;
        private const EResult LimitExceeded = EResult.LimitExceeded;
        private const EResult NoConnection = EResult.NoConnection;
        private const EResult Ignored = EResult.Ignored;
        private const int ReliableFlag = (int)Steamworks.Data.SendType.Reliable;
        private const int UnreliableFlag = (int)Steamworks.Data.SendType.Unreliable;
#else
        private const EResult Ok = EResult.k_EResultOK;
        private const EResult LimitExceeded = EResult.k_EResultLimitExceeded;
        private const EResult NoConnection = EResult.k_EResultNoConnection;
        private const EResult Ignored = EResult.k_EResultIgnored;
        private const int ReliableFlag = Constants.k_nSteamNetworkingSend_Reliable;
        private const int UnreliableFlag = Constants.k_nSteamNetworkingSend_Unreliable;
#endif

        internal delegate EResult NativeSend(IntPtr data, uint length, int flags);

        private readonly NativeSend _send;
        private readonly Func<double> _clock;
        private readonly Queue<PendingMessage> _pending = new Queue<PendingMessage>();
        private SteamSendStatistics _statistics;
        private double _blockedSeconds;
        private double _longestCheckGap;
        private double _lastCheckAt;

        private readonly struct PendingMessage
        {
            public readonly ByteData data;
            public readonly double queuedAt;

            public PendingMessage(ByteData data, double queuedAt)
            {
                this.data = data;
                this.queuedAt = queuedAt;
            }
        }

        public string failureReason { get; private set; }

        public SteamSendStatistics statistics => _statistics;

        /// <summary>
        /// True when the last failed send was refused with k_EResultNoConnection: Steam no longer has the connection
        /// open. It does not say which side closed it.
        /// </summary>
        public bool peerClosed => _statistics.lastSendResult == (int)NoConnection;

        public SteamSendQueue(NativeSend send, Func<double> clock)
        {
            _send = send;
            _clock = clock;
        }

        public bool Send(ByteData data, Channel channel, out bool accepted)
        {
            accepted = false;
            if (!CheckAge())
                return false;

            bool reliable = channel != Channel.Unreliable;
            if (reliable && _pending.Count > 0)
                return accepted = Enqueue(data);

            // Reserve capacity for reliable retries before accepting unreliable traffic.
            if (!reliable && _pending.Count > 0)
            {
                if (!Pump())
                    return false;
                if (_pending.Count > 0)
                {
                    _statistics.droppedUnreliableMessages++;
                    return true;
                }
            }

            var flags = reliable
                ? ReliableFlag
                : UnreliableFlag;
            var result = SendNative(data, flags);
            if (result == Ok)
                return accepted = true;

            if (reliable && result == LimitExceeded)
                return accepted = Enqueue(data);

            if (!reliable && (result == Ignored || result == LimitExceeded))
            {
                _statistics.droppedUnreliableMessages++;
                return true;
            }

            return Fail($"Steam rejected a send: {result}.");
        }

        public bool Pump()
        {
            if (!CheckAge())
                return false;

            while (_pending.Count > 0)
            {
                var next = _pending.Peek();
                var result = SendNative(next.data, ReliableFlag);
                if (result == LimitExceeded)
                    return true;
                if (result != Ok)
                    return Fail($"Steam rejected a reliable retry: {result}.");

                _pending.Dequeue();
                _statistics.queuedReliableBytes -= next.data.length;
                _statistics.queuedReliableMessages = _pending.Count;
                _blockedSeconds = 0;
                _longestCheckGap = 0;
            }

            return true;
        }

        private EResult SendNative(ByteData data, int flags)
        {
            var pin = GCHandle.Alloc(data.data, GCHandleType.Pinned);
            try
            {
                var result = _send(pin.AddrOfPinnedObject() + data.offset, (uint)data.length, flags);
                _statistics.lastSendResult = (int)result;
                if (result == Ok)
                    _statistics.acceptedMessages++;
                else
                    _statistics.rejectedSendAttempts++;
                return result;
            }
            finally
            {
                pin.Free();
            }
        }

        private bool Enqueue(ByteData data)
        {
            if (_pending.Count >= MaxQueuedMessages || data.length > MaxQueuedBytes - _statistics.queuedReliableBytes)
                return Fail("Steam reliable retry queue exceeded its 1 MiB / 1024 message limit.");

            // The caller may reuse the source buffer after Send.
            var copy = new byte[data.length];
            Array.Copy(data.data, data.offset, copy, 0, data.length);
            _pending.Enqueue(new PendingMessage(new ByteData(copy, 0, copy.Length), _clock()));
            _statistics.queuedReliableBytes += copy.Length;
            _statistics.queuedReliableMessages = _pending.Count;
            _statistics.deferredReliableMessages++;
            return true;
        }

        private bool CheckAge()
        {
            if (failureReason != null)
                return false;

            double now = _clock();
            if (_pending.Count == 0)
            {
                _blockedSeconds = 0;
                _longestCheckGap = 0;
                _lastCheckAt = now;
                return true;
            }

            double gap = now - _lastCheckAt;
            _lastCheckAt = now;
            if (gap > _longestCheckGap)
                _longestCheckGap = gap;
            _blockedSeconds += Math.Min(gap, MaxCountedCheckGapSeconds);

            if (_blockedSeconds >= MaxQueueAgeSeconds)
                return Fail($"Steam accepted none of the queued reliable messages for {MaxQueueAgeSeconds:0} seconds " +
                            $"({_pending.Count} queued, oldest {now - _pending.Peek().queuedAt:0.#} s ago, longest gap between sends {_longestCheckGap:0.##} s).");
            return true;
        }

        private bool Fail(string reason)
        {
            failureReason = reason;
            Clear();
            return false;
        }

        public void Clear()
        {
            _pending.Clear();
            _statistics.queuedReliableBytes = 0;
            _statistics.queuedReliableMessages = 0;
        }
    }

#if !PURRNET_FACEPUNCH
    internal static class SteamConnectionStatus
    {
        /// <summary>
        /// The reason to report when a failed send closes a connection. Only a status that already reads ClosedByPeer
        /// shows the other side chose to leave. A send can see a local problem before Steam posts the status callback,
        /// and neither a k_EResultNoConnection send nor a failed status lookup says who closed the connection, so
        /// anything else is a Timeout. Closing the handle drops the callback that would have said more.
        /// </summary>
        internal static DisconnectReason SendFailureReason(ESteamNetworkingConnectionState state,
            DisconnectReason peerRequest)
        {
            return state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer
                ? peerRequest
                : DisconnectReason.Timeout;
        }

        /// <summary>
        /// True when the other side closed the connection on purpose. Steam reads ClosedByPeer as soon as the close
        /// arrives, but posts the status callback only on the next SteamAPI.RunCallbacks, so sends in between fail.
        /// </summary>
        internal static bool PeerLeft(ESteamNetworkingConnectionState state)
        {
            return state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer;
        }

        internal static string Describe(ISteamSockets sockets, HSteamNetConnection conn, out bool peerGone,
            out ESteamNetworkingConnectionState state)
        {
            peerGone = false;
            state = ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_None;
            var status = new SteamNetConnectionRealTimeStatus_t();
            EResult result;
            try
            {
                result = sockets.GetConnectionRealTimeStatus(conn, ref status);
            }
            catch (Exception e)
            {
                return $"status unavailable ({e.Message})";
            }

            if (result != EResult.k_EResultOK)
            {
                peerGone = true;
                return $"status unavailable ({result})";
            }

            state = status.m_eState;
            peerGone = status.m_eState != ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected;
            return $"state {status.m_eState}, ping {status.m_nPing} ms, quality local {status.m_flConnectionQualityLocal:0.##} remote {status.m_flConnectionQualityRemote:0.##}, " +
                   $"out {status.m_flOutBytesPerSec / 1024f:0.#} KiB/s, in {status.m_flInBytesPerSec / 1024f:0.#} KiB/s, rate {status.m_nSendRateBytesPerSecond / 1024} KiB/s, " +
                   $"pending reliable {status.m_cbPendingReliable} B, unacked reliable {status.m_cbSentUnackedReliable} B";
        }
    }
#endif
}
#endif
