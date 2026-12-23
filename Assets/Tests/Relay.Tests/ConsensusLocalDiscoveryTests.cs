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
    /// Consensus with Local Discovery, as far as PurrNet goes: which room the simulation is handed, and when,
    /// and the players it says are in one.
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
            _discovery.regions = null;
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

            _request = (Func<(int serial, bool create, string room, int port)>)Bind("BindConsensusSeats")[0];
        }

        // As Cheetah's adapter does: the newest of these that PurrNet has
        object[] Bind(string name)
        {
            var bind = typeof(NetworkManager).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(bind);
            var bound = new object[4];
            Assert.IsTrue((bool)bind.Invoke(_manager, bound), "a new PurrTransport beside Cheetah hosts with Consensus");
            return bound;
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

        [UnityTest]
        public IEnumerator WithNoRegionTheOneThatAnswersIsFirstAndTheOthersFollow()
        {
            _discovery.regions = new[] { "away-a", "near", "away-b" };
#pragma warning disable CS0618
            _transport.region = "";
#pragma warning restore CS0618
            _transport.roomName = "friends";
            _manager.StartHost();
            Assert.AreEqual(ConnectionState.Connecting, _manager.clientState);
            Assert.AreEqual(0, _request().serial, "the simulation was handed a room before its region was found");
            yield return WaitUntil(() => _request().serial != 0, 10f);

            Assert.AreNotEqual(0, _request().serial, "the simulation was handed no room");
            Assert.AreEqual("friends", _request().room);
            var every = (Func<(Uri balancer, string project, string[] regions)>)Bind("BindConsensusRegions")[3];
            CollectionAssert.AreEqual(new[] { "near", "away-a", "away-b" }, every().regions);
            var one = (Func<(Uri balancer, string project, string region)>)Bind("BindConsensusSeats")[3];
            Assert.AreEqual("near", one().region, "an adapter that asks one region asks the nearest");
            Assert.AreEqual("", _transport.region, "Region stays on Auto for the next room");
        }

        [Test]
        public void AChosenRegionIsTheOnlyOne()
        {
            _transport.roomName = "friends";
            _manager.StartHost();
            Assert.AreNotEqual(0, _request().serial);
            var every = (Func<(Uri balancer, string project, string[] regions)>)Bind("BindConsensusRegions")[3];
            CollectionAssert.AreEqual(new[] { "test" }, every().regions);
        }

        [Test]
        public void ARoomHasUpTo64Players()
        {
            _transport.roomName = "friends";
            _manager.StartClient();
            int serial = _request().serial;
            var applied = (Action<int, uint, ulong, ulong>)Bind("BindConsensusSeats")[1];
            var said = new List<string>();
            _manager.onPlayerJoined += (id, returning, _) => said.Add((returning ? "back " : "joined ") + id.id.value);
            _manager.onPlayerLeft += (id, _) => said.Add("left " + id.id.value);

            applied(serial, 64, 1ul << 63 | 1ul << 32 | 1, 0);
            Assert.AreEqual(ConnectionState.Connected, _manager.clientState);
            Assert.AreEqual(64, _manager.localPlayer.id.value);
            CollectionAssert.AreEqual(new[] { "joined 1", "joined 33", "joined 64" }, said);
            Assert.AreEqual(3, _manager.playerCount);

            said.Clear();
            applied(serial, 64, 1ul << 63 | 1ul << 32, 1ul << 32); // 1 left, and 33 left and came back in one tick
            CollectionAssert.AreEqual(new[] { "left 1", "left 33", "back 33" }, said);

            said.Clear();
            applied(serial, 65, 1ul << 63, 0); // No player 65: nothing is said
            CollectionAssert.IsEmpty(said);
        }

        // Cheetah 0.20 and 0.21 tell of rooms of up to 32, in 32 bits
        [Test]
        public void ARoomHasUpTo32Players()
        {
            _transport.roomName = "friends";
            _manager.StartClient();
            int serial = _request().serial;
            var applied = (Action<int, uint, uint, uint>)Bind("BindConsensusWide")[1];
            var said = new List<string>();
            _manager.onPlayerJoined += (id, returning, _) => said.Add((returning ? "back " : "joined ") + id.id.value);
            _manager.onPlayerLeft += (id, _) => said.Add("left " + id.id.value);

            applied(serial, 32, 1u << 31 | 1u << 11 | 1, 0);
            Assert.AreEqual(ConnectionState.Connected, _manager.clientState);
            Assert.AreEqual(32, _manager.localPlayer.id.value);
            CollectionAssert.AreEqual(new[] { "joined 1", "joined 12", "joined 32" }, said);
            Assert.AreEqual(3, _manager.playerCount);

            said.Clear();
            applied(serial, 32, 1u << 31 | 1u << 11, 1u << 11); // 1 left, and 12 left and came back in one tick
            CollectionAssert.AreEqual(new[] { "left 1", "left 12", "back 12" }, said);
        }

        [Test]
        public void AnAdapterOfRoomsOf8SaysBothMasksInOneNumber()
        {
            _transport.roomName = "friends";
            _manager.StartClient();
            int serial = _request().serial;
            var applied = (Action<int, uint, uint>)Bind("BindConsensusRouted")[1];
            var said = new List<string>();
            _manager.onPlayerJoined += (id, returning, _) => said.Add((returning ? "back " : "joined ") + id.id.value);

            applied(serial, 1, 0x8081);
            CollectionAssert.AreEqual(new[] { "joined 1", "back 8" }, said);
        }
    }
}
#endif
