using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PurrNet.Modules;
using PurrNet.Transports;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace PurrNet.Relay.Tests
{
    /// <summary>
    /// A whole PurrNet session over PurrTransport: a host, its own client and a remote client, each with a
    /// NetworkManager and a StatisticsManager, objects spawned and owned, RPCs both ways and an ownership change.
    /// Runs against the local relay the other relay tests start, or against the production relay when
    /// PURR_SESSION_RELAY=production, where the host's latency to its own server can be told from a relay's.
    /// </summary>
    public class PurrTransportSessionTests
    {
        const float Timeout = 20f;
        const int Rounds = 15;

        readonly List<Object> _created = new List<Object>();
        NetworkManager _host;
        NetworkManager _client;
        StatisticsManager _hostStats;
        StatisticsManager _clientStats;
        GameObject _prefab;
        NetworkManager _previousMain;
        Scene _scene;
        Scene _previousActiveScene;
        bool _production;
        string _room;

        [OneTimeSetUp]
        public void StartRelay()
        {
            _production = Environment.GetEnvironmentVariable("PURR_SESSION_RELAY") == "production";
            if (!_production)
                LocalRelay.EnsureRunning();
#if UNITY_EDITOR
            UnityEditor.PlayerSettings.insecureHttpOption = UnityEditor.InsecureHttpOption.AlwaysAllowed;
#endif
        }

        [OneTimeTearDown]
        public void StopRelay()
        {
            if (!_production)
                LocalRelay.Stop();
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            if (_client)
                _client.StopClient();
            if (_host)
            {
                _host.StopClient();
                _host.StopServer();
            }

            for (int i = 0; i < 10; i++)
                yield return null;

#if UNITY_6000_4_OR_NEWER
            foreach (var player in Object.FindObjectsByType<RelaySessionPlayer>(FindObjectsInactive.Include))
#else
            foreach (var player in Object.FindObjectsByType<RelaySessionPlayer>(FindObjectsInactive.Include, FindObjectsSortMode.None))
#endif
            {
                if (player)
                    Object.DestroyImmediate(player.gameObject);
            }

            for (int i = _created.Count - 1; i >= 0; i--)
            {
                if (_created[i])
                    Object.DestroyImmediate(_created[i]);
            }

            _created.Clear();
            RelaySessionPlayer.answers.Clear();
            ClearMainInstance();
            NetworkManager.SetMainInstance(_previousMain);

            if (_previousActiveScene.IsValid() && _previousActiveScene.isLoaded)
                SceneManager.SetActiveScene(_previousActiveScene);
            if (_scene.IsValid() && _scene.isLoaded)
                yield return SceneManager.UnloadSceneAsync(_scene);
        }

        [UnityTest]
        public IEnumerator AHostAndARemoteClientPlayOverTheRelay()
        {
            Setup();

            _host.StartHost();
            yield return WaitUntil(() => _host.isServer && _host.isClient && _host.isLocalPlayerReady);
            Assert.IsTrue(_host.isLocalPlayerReady, "the host's own player did not join");
            var hostTransport = (PurrTransport)_host.transport;
            Assert.IsTrue(hostTransport.usesHostLoopback, "the host's own client went through the relay");

            _client.StartClient();
            yield return WaitUntil(() => _client.isLocalPlayerReady && _host.players.Count == 2);
            Assert.IsTrue(_client.isLocalPlayerReady, "the remote client did not join");
            Assert.IsFalse(((PurrTransport)_client.transport).usesHostLoopback);

            var hostObject = Spawn(_host.localPlayer);
            var clientObject = Spawn(_client.localPlayer);
            RelaySessionPlayer clientCopy = null;
            yield return WaitUntil(() => (clientCopy = CopyOn(_client, clientObject)) != null && clientCopy.isOwner &&
                                         CopyOn(_client, hostObject) != null && hostObject.isOwner);
            Assert.NotNull(clientCopy, "the remote client did not spawn its object");
            Assert.IsTrue(clientCopy.isOwner, "the remote client does not own its object");
            Assert.IsTrue(hostObject.isOwner, "the host does not own its object");

            // Each owner asks the server, which answers every observer: the asker times its own answer.
            var hostTimes = new List<double>();
            var clientTimes = new List<double>();
            for (int i = 0; i < Rounds; i++)
            {
                yield return Ask(hostObject, _host, 1000 + i, hostTimes);
                yield return Ask(clientCopy, _client, 2000 + i, clientTimes);
            }

            Assert.AreEqual(Rounds, hostTimes.Count, "the host lost answers");
            Assert.AreEqual(Rounds, clientTimes.Count, "the remote client lost answers");
            yield return WaitUntil(() => Seen(_client, 1000 + Rounds - 1) && Seen(_host, 2000 + Rounds - 1));
            Assert.IsTrue(Seen(_client, 1000 + Rounds - 1), "the remote client did not see the host's answers");
            Assert.IsTrue(Seen(_host, 2000 + Rounds - 1), "the host did not see the remote client's answers");

            // Ownership moves to the host and back, as the server decides.
            clientObject.GiveOwnership(_host.localPlayer);
            yield return WaitUntil(() => clientObject.isOwner && !clientCopy.isOwner);
            Assert.IsTrue(clientObject.isOwner, "the host's client did not learn it owns the object");
            Assert.IsFalse(clientCopy.isOwner, "the remote client still thinks it owns the object");
            clientObject.GiveOwnership(_client.localPlayer);
            yield return WaitUntil(() => !clientObject.isOwner && clientCopy.isOwner);
            Assert.IsTrue(clientCopy.isOwner, "the object did not come back to the remote client");

            yield return WaitUntil(() => _hostStats.hasPingEstimate && _clientStats.hasPingEstimate);
            Assert.IsTrue(_hostStats.hasPingEstimate && _clientStats.hasPingEstimate, "no ping estimate");
            yield return Seconds(3f);

            double hostMedian = Median(hostTimes), clientMedian = Median(clientTimes);
            Debug.Log($"[RelaySession] relay={(_production ? "production" : "local")} " +
                      $"host: ping {_hostStats.ping} ms, rpc round trip median {hostMedian:0.0} ms | " +
                      $"remote client: ping {_clientStats.ping} ms, rpc round trip median {clientMedian:0.0} ms | " +
                      $"frame {Time.unscaledDeltaTime * 1000f:0.0} ms");

            if (_production)
            {
                // The host is one process: what it measures is frames, the remote client a relay's round trip.
                Assert.Less(_hostStats.ping, 25, "the host's ping is a relay's");
                Assert.Less(hostMedian, clientMedian / 2, "the host's RPCs took as long as a remote client's");
            }
        }

        IEnumerator Ask(RelaySessionPlayer asker, NetworkManager manager, int value, List<double> times)
        {
            double sent = Time.realtimeSinceStartupAsDouble;
            asker.Ask(value);
            double deadline = sent + Timeout;
            while (Time.realtimeSinceStartupAsDouble < deadline)
            {
                foreach (var answer in RelaySessionPlayer.answers)
                {
                    if (answer.manager == manager && answer.value == value)
                    {
                        times.Add((answer.time - sent) * 1000.0);
                        yield break;
                    }
                }

                yield return null;
            }
        }

        static bool Seen(NetworkManager manager, int value)
        {
            foreach (var answer in RelaySessionPlayer.answers)
            {
                if (answer.manager == manager && answer.value == value)
                    return true;
            }

            return false;
        }

        static double Median(List<double> values)
        {
            var sorted = new List<double>(values);
            sorted.Sort();
            return sorted.Count == 0 ? double.NaN : sorted[sorted.Count / 2];
        }

        RelaySessionPlayer Spawn(PlayerID owner)
        {
            var go = Object.Instantiate(_prefab);
            _host.Spawn(go);
            var player = go.GetComponent<RelaySessionPlayer>();
            player.GiveOwnership(owner);
            return player;
        }

        static RelaySessionPlayer CopyOn(NetworkManager manager, RelaySessionPlayer original)
        {
            if (!original.id.HasValue)
                return null;

#if UNITY_6000_4_OR_NEWER
            foreach (var player in Object.FindObjectsByType<RelaySessionPlayer>(FindObjectsInactive.Include))
#else
            foreach (var player in Object.FindObjectsByType<RelaySessionPlayer>(FindObjectsInactive.Include, FindObjectsSortMode.None))
#endif
            {
                if (player.isSpawned && player.networkManager == manager && player.id == original.id)
                    return player;
            }

            return null;
        }

        void Setup()
        {
            _room = "relay-session-" + Guid.NewGuid().ToString("N");
            _previousMain = NetworkManager.main;
            _previousActiveScene = SceneManager.GetActiveScene();
            _scene = SceneManager.CreateScene("RelaySessionTestScene");
            SceneManager.SetActiveScene(_scene);

            _prefab = new GameObject("RelaySessionPrefab");
            _prefab.SetActive(false);
            Object.DontDestroyOnLoad(_prefab);
            _prefab.AddComponent<RelaySessionPlayer>();
            _created.Add(_prefab);

            _client = CreateManager("RelaySessionClient");
            _host = CreateManager("RelaySessionHost");

            ClearMainInstance();
            _client.gameObject.SetActive(true);
            NetworkManager.SetMainInstance(_client);
            _clientStats = AddStatistics("RelaySessionClientStats");

            ClearMainInstance();
            _host.gameObject.SetActive(true);
            NetworkManager.SetMainInstance(_host);
            _hostStats = AddStatistics("RelaySessionHostStats");
        }

        StatisticsManager AddStatistics(string name)
        {
            var go = new GameObject(name);
            _created.Add(go);
            return go.AddComponent<StatisticsManager>();
        }

        NetworkManager CreateManager(string name)
        {
            var go = new GameObject(name);
            go.SetActive(false);
            _created.Add(go);

            var transport = go.AddComponent<PurrTransport>();
            if (!_production)
                transport.masterServer = LocalRelay.balancerUrl;
            transport.roomName = _room;

            var manager = go.AddComponent<NetworkManager>();
            manager.startServerFlags = StartFlags.None;
            manager.startClientFlags = StartFlags.None;
            manager.cookieScope = CookieScope.LiveWithConnection;

            var rules = ScriptableObject.CreateInstance<NetworkRules>();
            _created.Add(rules);
            manager.SetNetworkRules(rules);

            var provider = ScriptableObject.CreateInstance<NetworkPrefabs>();
            provider.autoGenerate = false;
            _created.Add(provider);
            manager.SetPrefabProvider(provider);
            provider.AddRuntimePrefab("relay-session-player", _prefab);

            manager.transport = transport;
            return manager;
        }

        static void ClearMainInstance() =>
            typeof(NetworkManager).GetProperty(nameof(NetworkManager.main), BindingFlags.Public | BindingFlags.Static)!
                .GetSetMethod(true).Invoke(null, new object[] { null });

        static IEnumerator WaitUntil(Func<bool> condition)
        {
            var deadline = Time.realtimeSinceStartup + Timeout;
            while (!condition() && Time.realtimeSinceStartup < deadline)
                yield return null;
        }

        static IEnumerator Seconds(float seconds)
        {
            var until = Time.realtimeSinceStartup + seconds;
            while (Time.realtimeSinceStartup < until)
                yield return null;
        }
    }
}
