#if PURRNET_CHEETAH || PURRNET_SIMULATION
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PurrNet.Transports;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace PurrNet.Relay.Tests
{
    /// <summary>
    /// Consensus with Local Discovery, as far as PurrNet goes: which room the simulation is handed, and when.
    /// The test stands where the simulation does and asks for the room as its adapter would. It runs in a
    /// project that has PurrNet Cheetah, since Consensus exists only there, and in batch mode, where a
    /// balancer may be a local address.
    /// </summary>
    public class ConsensusLocalDiscoveryTests
    {
        const string Project = "pk_pub_0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        const string ProjectVariable = "PURR_CONSENSUS_TEST_PROJECT";

        readonly List<Object> _created = new List<Object>();
        LocalDiscoveryBalancer _discovery;
        string _previousProject;
        bool _exists;
        NetworkManager _manager;
        PurrTransport _transport;
        Func<(int serial, bool create, string room, int port)> _request;
#if UNITY_EDITOR
        UnityEditor.InsecureHttpOption _previousHttpOption;
#endif

        [OneTimeSetUp]
        public void StartBalancer()
        {
            if (!Application.isBatchMode)
                Assert.Ignore("A Consensus balancer at a local address is taken in batch mode only.");

            _previousProject = Environment.GetEnvironmentVariable(ProjectVariable);
            Environment.SetEnvironmentVariable(ProjectVariable, Project);
            // No rooms are made here: the test says which exist.
            _discovery = new LocalDiscoveryBalancer("http://127.0.0.1:1/") { roomExists = _ => _exists };
#if UNITY_EDITOR
            _previousHttpOption = UnityEditor.PlayerSettings.insecureHttpOption;
            UnityEditor.PlayerSettings.insecureHttpOption = UnityEditor.InsecureHttpOption.AlwaysAllowed;
#endif
        }

        [OneTimeTearDown]
        public void StopBalancer()
        {
            if (_discovery == null)
                return;
#if UNITY_EDITOR
            UnityEditor.PlayerSettings.insecureHttpOption = _previousHttpOption;
#endif
            Environment.SetEnvironmentVariable(ProjectVariable, _previousProject);
            _discovery.Dispose();
        }

        [SetUp]
        public void SetUp()
        {
            _discovery.Forget();
            _exists = false;

            var go = new GameObject("ConsensusLocalDiscovery");
            go.SetActive(false);
            _created.Add(go);

            _transport = go.AddComponent<PurrTransport>();
            _transport.masterServer = LocalDiscoveryBalancer.url + "consensus/";
            _transport.projectKey = Project;
#pragma warning disable CS0618 // The setter is what a script without a relay list has.
            _transport.region = "test";
#pragma warning restore CS0618

            _manager = go.AddComponent<NetworkManager>();
            _manager.startServerFlags = StartFlags.None;
            _manager.startClientFlags = StartFlags.None;

            var rules = ScriptableObject.CreateInstance<NetworkRules>();
            _created.Add(rules);
            _manager.SetNetworkRules(rules);

            var provider = ScriptableObject.CreateInstance<NetworkPrefabs>();
            provider.autoGenerate = false;
            _created.Add(provider);
            _manager.SetPrefabProvider(provider);

            _manager.transport = _transport;
            go.SetActive(true);

            var bind = typeof(NetworkManager).GetMethod("BindConsensusRouted", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(bind);
            var bound = new object[4];
            Assert.IsTrue((bool)bind.Invoke(_manager, bound), "a new PurrTransport beside Cheetah hosts with Consensus");
            _request = (Func<(int serial, bool create, string room, int port)>)bound[0];
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            if (_manager)
                _manager.StopClient();

            for (int i = _created.Count - 1; i >= 0; i--)
            {
                if (_created[i])
                    Object.Destroy(_created[i]);
            }

            _created.Clear();
            yield return null;
        }

        static IEnumerator WaitUntil(Func<bool> done, float seconds)
        {
            float deadline = Time.realtimeSinceStartup + seconds;
            while (!done() && Time.realtimeSinceStartup < deadline)
                yield return null;
        }

        IEnumerator CreateRoom()
        {
            _manager.StartHost();
            Assert.AreEqual(0, _request().serial, "the simulation was handed a room before the balancer was told which");
            yield return WaitUntil(() => _request().serial != 0, 5f);
        }

        [UnityTest]
        public IEnumerator TheCreatorIsHandedARoomNobodyNamed()
        {
            Assert.IsTrue(_transport.localDiscovery);
            yield return CreateRoom();

            var handed = _request();
            Assert.AreNotEqual(0, handed.serial, "the simulation was handed no room");
            Assert.IsTrue(handed.create);
            Assert.AreEqual(32, handed.room.Length);
            Assert.AreEqual(handed.room, _transport.roomName);
            Assert.AreEqual(handed.room, _discovery.announced, "the balancer was told of another room");
        }

        [UnityTest]
        public IEnumerator EveryCreationIsANewRoom()
        {
            yield return CreateRoom();
            string first = _request().room;
            _manager.StopClient();

            yield return CreateRoom();
            Assert.AreNotEqual(0, _request().serial);
            Assert.AreNotEqual(first, _request().room, "a creator asked for the room it had before");
        }

        [UnityTest]
        public IEnumerator AJoinerWaitsForTheRoomThisMachineHosts()
        {
            yield return CreateRoom();
            string room = _request().room;
            _manager.StopClient();
            Assert.AreEqual(ConnectionState.Disconnected, _manager.clientState);

            _manager.StartClient();
            yield return WaitUntil(() => false, 2.5f);
            Assert.AreEqual(0, _request().serial, "a joiner was handed a room nobody is in");
            Assert.AreEqual(ConnectionState.Connecting, _manager.clientState);
            Assert.GreaterOrEqual(_discovery.finds, 2, "a joiner with no room yet asks again");

            _exists = true;
            yield return WaitUntil(() => _request().serial != 0, 5f);
            var handed = _request();
            Assert.IsFalse(handed.create);
            Assert.AreEqual(room, handed.room);
            Assert.AreEqual(room, _transport.roomName);
        }

        [UnityTest]
        public IEnumerator StoppingWhileLookingHandsOverNothing()
        {
            yield return CreateRoom();
            _manager.StopClient();

            _manager.StartClient();
            yield return WaitUntil(() => false, 1.5f);
            _manager.StopClient();
            Assert.AreEqual(ConnectionState.Disconnected, _manager.clientState);

            _exists = true;
            int asked = _discovery.finds;
            yield return WaitUntil(() => false, 3f);
            Assert.AreEqual(0, _request().serial, "a stopped joiner was handed a room");
            Assert.LessOrEqual(_discovery.finds, asked + 1, "a stopped joiner kept asking for a room");
        }

        [UnityTest]
        public IEnumerator ARoomNameIsHandedOverAsItIs()
        {
            _transport.roomName = "friends";
            _manager.StartClient();

            var handed = _request();
            Assert.AreNotEqual(0, handed.serial, "a named room needs no asking");
            Assert.IsFalse(handed.create);
            Assert.AreEqual("friends", handed.room);
            Assert.AreEqual(0, _discovery.finds);
            yield return null;
        }
    }
}
#endif
