using System;
using System.Buffers;
using System.Collections.Generic;
using System.Security.Cryptography;
using LiteNetLib;

namespace PurrNet.Transports
{
    public partial class PurrTransport
    {
        // A host's own client still signs in to the room it hosts, so the relay counts it and can keep its view,
        // but its game traffic stays in this process. Through the relay every message between the host's client
        // and its server cost a relay round trip: the host played with twice the latency of anyone else.
        //
        // The relay never tells a client its connection id, so the server learns which connection is its own
        // client from a handshake. Before the client reports itself connected it sends a random token through
        // the relay; the server answers on that connection with a switch marker, the last thing it sends it
        // through the relay. From then on both directions go through the queues below. The client holds what the
        // server queued until the marker arrives, so nothing the server sent through the relay before is overtaken.
        //
        // While the relay keeps the host's view (SERVER_HOST_VIEW), each direction is also sent to it to be kept:
        // what the server sends its client as RECORD_ONE, what the client sends its server as RECORD_FROM.

        const int LOOPBACK_MAGIC_SIZE = 8;
        const int LOOPBACK_TOKEN_SIZE = 16;
        const int LOOPBACK_PACKET_SIZE = LOOPBACK_MAGIC_SIZE + LOOPBACK_TOKEN_SIZE;

        static readonly byte[] _loopbackHelloMagic = { (byte)'P', (byte)'U', (byte)'R', (byte)'R', (byte)'L', (byte)'B', (byte)'H', (byte)'I' };
        static readonly byte[] _loopbackSwitchMagic = { (byte)'P', (byte)'U', (byte)'R', (byte)'R', (byte)'L', (byte)'B', (byte)'S', (byte)'W' };

        readonly struct LoopbackPacket
        {
            public readonly byte[] data;
            public readonly int length;
            public readonly Channel channel;

            public LoopbackPacket(byte[] data, int length, Channel channel)
            {
                this.data = data;
                this.length = length;
                this.channel = channel;
            }
        }

        private readonly Queue<LoopbackPacket> _loopbackToServer = new Queue<LoopbackPacket>();
        private readonly Queue<LoopbackPacket> _loopbackToClient = new Queue<LoopbackPacket>();

        /// <summary>Client side: this client joined the room this same transport hosts.</summary>
        private bool _ownHostClient;

        /// <summary>Client side: the token of this client's handshake, null until it sent one.</summary>
        private byte[] _loopbackToken;

        /// <summary>Client side: the server's switch marker arrived; what it queued may be read.</summary>
        private bool _loopbackClientLive;

        /// <summary>Server side: the relay connection that is this process's own client, -1 until the handshake.</summary>
        private int _loopbackConnId = -1;

        /// <summary>The relay keeps what the host's client sends its server too (RECORD_FROM).</summary>
        private bool _relayKeepsHostUploads;

        /// <summary>
        /// Client side: what the client sends its server goes through the loopback too. Decided once, at the handshake:
        /// a relay that keeps the host's view but cannot keep its client's uploads (one from before RECORD_FROM)
        /// is still sent them the old way, through the relay, so recordings lose nothing.
        /// </summary>
        private bool _loopbackUploads;

        /// <summary>
        /// Whether this transport's own client talks to its own server inside this process instead of through the relay.
        /// </summary>
        public bool usesHostLoopback => _ownHostClient && _loopbackToken != null;

        private bool sendsUploadsThroughLoopback => usesHostLoopback && _loopbackUploads;

        private bool IsLoopbackConnection(int connId) => _loopbackConnId >= 0 && connId == _loopbackConnId;

        private void BeginLoopbackHandshake()
        {
            var token = new byte[LOOPBACK_TOKEN_SIZE];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(token);

            _loopbackToken = token;
            _loopbackClientLive = false;
            _loopbackUploads = !relayKeepsHostView || _relayKeepsHostUploads;

            var hello = LoopbackPacketBytes(_loopbackHelloMagic, token);
            SendToServerThroughRelay(new ByteData(hello, 0, hello.Length), Channel.ReliableOrdered);
        }

        private void AcceptLoopbackClient(int connId)
        {
            _loopbackConnId = connId;

            var marker = LoopbackPacketBytes(_loopbackSwitchMagic, _loopbackToken);
            SendToClientThroughRelay(new Connection(connId), new ByteData(marker, 0, marker.Length), Channel.ReliableOrdered);
        }

        private static byte[] LoopbackPacketBytes(byte[] magic, byte[] token)
        {
            var packet = new byte[LOOPBACK_PACKET_SIZE];
            Buffer.BlockCopy(magic, 0, packet, 0, LOOPBACK_MAGIC_SIZE);
            Buffer.BlockCopy(token, 0, packet, LOOPBACK_MAGIC_SIZE, LOOPBACK_TOKEN_SIZE);
            return packet;
        }

        private bool IsLoopbackPacket(ArraySegment<byte> data, byte[] magic)
        {
            var token = _loopbackToken;
            if (token == null || data.Array == null || data.Count != LOOPBACK_PACKET_SIZE)
                return false;

            var span = new ReadOnlySpan<byte>(data.Array, data.Offset, data.Count);
            return span.Slice(0, LOOPBACK_MAGIC_SIZE).SequenceEqual(magic) &&
                   span.Slice(LOOPBACK_MAGIC_SIZE).SequenceEqual(token);
        }

        private static void EnqueueLoopback(Queue<LoopbackPacket> queue, ByteData data, Channel channel)
        {
            var copy = ArrayPool<byte>.Shared.Rent(Math.Max(1, data.length));
            if (data.length > 0)
                Buffer.BlockCopy(data.data, data.offset, copy, 0, data.length);
            queue.Enqueue(new LoopbackPacket(copy, data.length, channel));
        }

        private static void ClearLoopbackQueue(Queue<LoopbackPacket> queue)
        {
            while (queue.Count > 0)
                ArrayPool<byte>.Shared.Return(queue.Dequeue().data);
        }

        /// <summary>The host's own client left or stopped: its server talks to that connection through the relay again.</summary>
        private void ResetLoopbackClient()
        {
            _ownHostClient = false;
            _loopbackToken = null;
            _loopbackClientLive = false;
            _loopbackUploads = false;
            _loopbackConnId = -1;
            ClearLoopbackQueue(_loopbackToServer);
            ClearLoopbackQueue(_loopbackToClient);
        }

        /// <summary>
        /// The server stopped. A client still connected goes on through the relay, to whichever host the room has next.
        /// </summary>
        private void ResetLoopbackServer()
        {
            _relayKeepsHostUploads = false;
            if (_ownHostClient || _loopbackConnId >= 0)
                ResetLoopbackClient();
        }

        private void PumpLoopback()
        {
            // Only what was queued before this pass: a reply queued while it runs waits for the next one.
            if (_loopbackConnId >= 0 && listenerState == ConnectionState.Connected && HasConnection(_loopbackConnId))
            {
                for (int n = _loopbackToServer.Count; n > 0 && _loopbackToServer.Count > 0 && _loopbackConnId >= 0; n--)
                {
                    var packet = _loopbackToServer.Dequeue();
                    try
                    {
                        var data = new ByteData(packet.data, 0, packet.length);
                        var conn = new Connection(_loopbackConnId);
                        SendUploadForRelayToKeep(conn, data, packet.channel);
                        RaiseDataReceived(conn, data, true);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(packet.data);
                    }
                }
            }

            if (_loopbackClientLive && clientState == ConnectionState.Connected)
            {
                for (int n = _loopbackToClient.Count; n > 0 && _loopbackToClient.Count > 0 && _loopbackClientLive; n--)
                {
                    var packet = _loopbackToClient.Dequeue();
                    try
                    {
                        RaiseDataReceived(new Connection(0), new ByteData(packet.data, 0, packet.length), false);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(packet.data);
                    }
                }
            }
        }

        /// <summary>
        /// What the host's own client sends its server, for a relay that keeps the host's view: the relay keeps it
        /// as that client's upload and forwards nothing.
        /// </summary>
        private void SendUploadForRelayToKeep(Connection source, ByteData odata, Channel method)
        {
            if (!relayKeepsHostView || !_relayKeepsHostUploads || !source.isValid)
                return;

            Span<byte> prefix = stackalloc byte[6];
            prefix[0] = (byte)HOST_PACKET_TYPE.RECORD_FROM;
            WriteInt32LittleEndian(prefix, 1, source.connectionId);
            prefix[5] = (byte)UDPTransport.ToDeliveryMethod(method);

            if (_isUsingUDP)
                _relayServerPeer?.Send(prefix, odata.span, DeliveryMethod.ReliableOrdered);
            else _server?.Send(FrameScratch(prefix, odata), (byte)DeliveryMethod.ReliableOrdered);
        }
    }
}
