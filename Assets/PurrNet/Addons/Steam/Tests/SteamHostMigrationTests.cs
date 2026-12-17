#if !(UNITY_STANDALONE_WIN || UNITY_STANDALONE_LINUX || UNITY_STANDALONE_OSX || STEAMWORKS_WIN || STEAMWORKS_LIN_OSX)
#define DISABLESTEAMWORKS
#endif

#if STEAMWORKS_NET
#define STEAMWORKS_NET_PACKAGE
#endif

#if STEAMWORKS_NET_PACKAGE && !DISABLESTEAMWORKS
using System.Reflection;
using NUnit.Framework;
using PurrNet.Transports;
using UnityEngine;

namespace PurrNet.Steam.Tests
{
    public sealed class SteamHostMigrationTests
    {
        GameObject _go;
        SteamTransport _transport;

        [SetUp]
        public void SetUp()
        {
            _go = new GameObject("SteamTransport");
            _transport = _go.AddComponent<SteamTransport>();
            _transport.peerToPeer = true;
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_go);

        void ReportClientState(ConnectionState state)
        {
            var method = typeof(SteamTransport).GetMethod("OnClientStateChanged", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null);
            method.Invoke(_transport, new object[] { state });
        }

        [Test]
        public void LostHost_IsAlreadyDisconnected_WhenTheDisconnectIsReported()
        {
            ReportClientState(ConnectionState.Connected);

            ConnectionState? seen = null;
            _transport.onDisconnected += (_, _, _) => seen = _transport.clientState;
            ReportClientState(ConnectionState.Disconnecting);
            ReportClientState(ConnectionState.Disconnected);

            Assert.That(seen, Is.EqualTo(ConnectionState.Disconnected));
        }

        [Test]
        public void PromotedHost_JoinsItsOwnServer_NotTheOldHosts()
        {
            _transport.address = "76561198000000001";

            var own = new PeerMigrationEndpoint("76561198000000002");
            Assert.That(_transport.TryPreparePeerMigrationEndpoint(own, true, out var failure), Is.True, failure);

            Assert.That(_transport.address, Is.EqualTo("localhost"));
        }
    }
}
#endif
