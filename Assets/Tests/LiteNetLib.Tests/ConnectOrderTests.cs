using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Threading;
using LiteNetLib;
using NUnit.Framework;

namespace PurrNet.Tests
{
    public class ConnectOrderTests
    {
        private const string ConnectionKey = "connect-order-tests";

        /// <summary>Stands still while it accepts a client, as a busy machine can make it do at any point.</summary>
        private sealed class PausingServer : NetManager
        {
            public PausingServer(INetEventListener listener) : base(listener) { }

            protected override LiteNetPeer CreateIncomingPeer(LiteConnectionRequest request, int id)
            {
                var peer = base.CreateIncomingPeer(request, id);
                Thread.Sleep(300);
                return peer;
            }
        }

        // The client answers from its own thread the moment it is accepted, so its first message arrives as early as
        // it can. Like UDPTransport, the server ignores messages from peers it has not been told about yet.
        [TestCase(false)]
        [TestCase(true)]
        public void FirstMessage_ArrivesWhenTheServerPausesWhileAccepting(bool native)
        {
            var known = new HashSet<NetPeer>();
            int received = 0;
            string disconnected = null;

            var serverListener = new EventBasedNetListener();
            serverListener.ConnectionRequestEvent += request => request.AcceptIfKey(ConnectionKey);
            serverListener.PeerConnectedEvent += peer => known.Add(peer);
            serverListener.NetworkReceiveEvent += (peer, _, _, _) =>
            {
                if (known.Contains(peer))
                    received++;
            };

            var clientListener = new EventBasedNetListener();
            clientListener.PeerConnectedEvent += peer => peer.Send(new byte[] { 1 }, DeliveryMethod.ReliableOrdered);
            clientListener.PeerDisconnectedEvent += (_, info) => disconnected = info.Reason.ToString();

            var server = new PausingServer(serverListener) { AutoRecycle = true, UseNativeSockets = native };
            var client = new NetManager(clientListener)
                { AutoRecycle = true, UseNativeSockets = native, UnsyncedEvents = true };

            try
            {
                Assert.IsTrue(server.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), "Server failed to bind.");
                Assert.IsTrue(client.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), "Client failed to bind.");
                client.Connect(new IPEndPoint(IPAddress.Loopback, server.LocalPort), ConnectionKey);

                var time = Stopwatch.StartNew();
                while (received == 0 && disconnected == null && time.ElapsedMilliseconds < 3000)
                {
                    server.PollEvents();
                    Thread.Sleep(1);
                }

                Assert.IsNull(disconnected, "The client lost its new connection.");
                Assert.AreEqual(1, received, "The client's first message never reached the server.");
            }
            finally
            {
                client.Stop();
                server.Stop();
            }
        }
    }
}
