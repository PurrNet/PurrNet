using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using PurrNet;
using PurrNet.Modules;
using PurrNet.Transports;
using PurrNet.Utils;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

/// <summary>
/// Migrations that do not go to plan: slow connections, a new host that dies while a player logs in, players who leave
/// in the middle.
/// </summary>
public class HostMigrationRecoveryTests
{
    const ushort FirstPort = 27433;
    const ushort SecondPort = 27434;

    readonly List<Object> _created = new();
    readonly List<NetworkManager> _managers = new();
    readonly List<UDPTransport> _rawTransports = new();
    GameObject _prefab;

    [SetUp]
    public void SetUp()
    {
        _prefab = new GameObject("RecoveryProbe");
        _prefab.AddComponent<PromotedHostProbe>();
        Object.DontDestroyOnLoad(_prefab);
        _created.Add(_prefab);
    }

    [UnityTearDown]
    public IEnumerator TearDown()
    {
        foreach (var raw in _rawTransports)
        {
            raw.Disconnect();
            raw.StopListening();
        }

        for (int i = _managers.Count - 1; i >= 0; i--)
        {
            _managers[i].CancelHostMigration();
            _managers[i].ReleaseClientStateForHostMigration();
            _managers[i].StopClient();
            _managers[i].StopServer();
        }

        for (int i = 0; i < 20; i++)
            yield return null;

        foreach (var probe in FindProbes())
            Object.DestroyImmediate(probe.gameObject);

        for (int i = _created.Count - 1; i >= 0; i--)
        {
            if (_created[i])
                Object.DestroyImmediate(_created[i]);
        }

        _created.Clear();
        _managers.Clear();
        _rawTransports.Clear();
    }

    static PromotedHostProbe[] FindProbes() =>
        Object.FindObjectsByType<PromotedHostProbe>(FindObjectsInactive.Include, FindObjectsSortMode.None);

    static PromotedHostProbe CopyOf(NetworkManager manager) =>
        FindProbes().FirstOrDefault(probe => probe.isSpawned && probe.networkManager == manager);

    static IEnumerator WaitUntil(Func<bool> condition, float timeout = 10f)
    {
        var deadline = Time.realtimeSinceStartupAsDouble + timeout;
        while (!condition() && Time.realtimeSinceStartupAsDouble < deadline)
            yield return null;
    }

    static IEnumerator WaitSeconds(float seconds) => WaitUntil(() => false, seconds);

    NetworkManager CreateManager<T>(string name, Action<T> setUp) where T : GenericTransport
    {
        var go = new GameObject(name);
        go.SetActive(false);
        _created.Add(go);

        var transport = go.AddComponent<T>();
        setUp?.Invoke(transport);

        var manager = go.AddComponent<NetworkManager>();
        manager.startServerFlags = StartFlags.None;
        manager.startClientFlags = StartFlags.None;

        var rules = ScriptableObject.CreateInstance<NetworkRules>();
        _created.Add(rules);
        manager.SetNetworkRules(rules);

        var prefabs = ScriptableObject.CreateInstance<NetworkPrefabs>();
        prefabs.autoGenerate = false;
        prefabs.AddRuntimePrefab("recovery-probe", _prefab);
        _created.Add(prefabs);
        manager.SetPrefabProvider(prefabs);

        manager.transport = transport;

        // A NetworkManager that wakes up next to NetworkManager.main destroys itself.
        typeof(NetworkManager).GetProperty(nameof(NetworkManager.main), BindingFlags.Public | BindingFlags.Static)!
            .GetSetMethod(true).Invoke(null, new object[] { null });
        go.SetActive(true);
        _managers.Add(manager);
        return manager;
    }

    NetworkManager CreateUdpManager(string name, ushort port) => CreateManager<UDPTransport>(name, transport =>
    {
        transport.address = "127.0.0.1";
        transport.serverPort = port;
    });

    UDPTransport CreateRawTransport()
    {
        var go = new GameObject("RawTransport");
        _created.Add(go);
        var transport = go.AddComponent<UDPTransport>();
        _rawTransports.Add(transport);
        return transport;
    }

    static void Pump(UDPTransport transport)
    {
        transport.ReceiveMessages(Time.deltaTime);
        transport.SendMessages(Time.deltaTime);
        transport.UnityUpdate(Time.deltaTime);
    }

    NetworkManager _server;
    NetworkManager _client;

    IEnumerator JoinWithSpawnedObject()
    {
        _server = CreateUdpManager("Server", FirstPort);
        _client = CreateUdpManager("Client", FirstPort);
        _server.StartServer();
        yield return WaitUntil(() => _server.isServer);
        _client.StartClient();
        yield return WaitUntil(() => _client.isLocalPlayerReady);
        Assert.That(_client.isLocalPlayerReady, Is.True, "the client did not join");

        var go = Object.Instantiate(_prefab);
        UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(go,
            UnityEngine.SceneManagement.SceneManager.GetActiveScene());
        var probe = go.GetComponent<PromotedHostProbe>();
        if (!probe.isSpawned)
            probe.Spawn(_prefab, _server);
        yield return WaitUntil(() => CopyOf(_client));
        Assert.That(CopyOf(_client), Is.Not.Null, "the client never received the spawned object");
    }

    IEnumerator JoinOnTestTransport()
    {
        _client = CreateManager<HostMigrationTestTransport>("Client", null);
        _client.StartClient();
        yield return WaitUntil(() => _client.clientState == ConnectionState.Connected, 5f);
        Assert.That(_client.clientState, Is.EqualTo(ConnectionState.Connected));
    }

    [UnityTest]
    public IEnumerator Transfer_LetsASlowConnectionFinish()
    {
        yield return JoinOnTestTransport();
        var transport = (HostMigrationTestTransport)_client.transport;
        var before = transport.connectAttempts;

        transport.connectSeconds = 3f;
        _client.TransferToNewServer();
        yield return WaitUntil(() => transport.connectAttempts > before);
        yield return WaitUntil(() => transport.clientState == ConnectionState.Connected, 5f);

        Assert.That(transport.clientState, Is.EqualTo(ConnectionState.Connected), "the connection never finished");
        Assert.That(transport.connectAttempts - before, Is.EqualTo(1), "the connection was restarted half way");
    }

    [UnityTest]
    public IEnumerator StopClient_EndsARunningTransfer()
    {
        yield return JoinOnTestTransport();
        var transport = (HostMigrationTestTransport)_client.transport;
        var before = transport.connectAttempts;
        transport.clientConnects = false;
        _client.TransferToNewServer();
        yield return WaitUntil(() => transport.connectAttempts > before);

        _client.StopClient();
        var attempts = transport.connectAttempts;
        yield return WaitSeconds(2.5f);

        Assert.That(_client.isTranferingToNewServer, Is.False, "the transfer went on after the player left");
        Assert.That(transport.connectAttempts, Is.EqualTo(attempts), "the player was reconnected after leaving");
        Assert.That(_client.clientState, Is.EqualTo(ConnectionState.Disconnected));
    }

    [UnityTest]
    public IEnumerator StopClient_EndsARunningPromotion()
    {
        yield return JoinOnTestTransport();
        var transport = (HostMigrationTestTransport)_client.transport;
        transport.listenFailuresLeft = int.MaxValue;
        _client.PromoteToServer();
        yield return WaitUntil(() => transport.listenAttempts > 0);

        _client.StopClient();
        yield return WaitSeconds(0.5f);

        Assert.That(_client.isPromotingToServer, Is.False, "the promotion went on after the player left");
        Assert.That(_client.serverState, Is.EqualTo(ConnectionState.Disconnected));
    }

    [UnityTest]
    public IEnumerator PromoteDuringATransfer_IsRefused()
    {
        yield return JoinOnTestTransport();
        var transport = (HostMigrationTestTransport)_client.transport;
        transport.clientConnects = false;
        _client.TransferToNewServer();
        yield return null;

        LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("transfer"));
        _client.PromoteToServer();

        Assert.That(_client.isPromotingToServer, Is.False);
        Assert.That(_client.isTranferingToNewServer, Is.True);
        yield return WaitSeconds(0.3f);
        Assert.That(transport.listenAttempts, Is.Zero);
    }

    [UnityTest]
    public IEnumerator HostThatDiesDuringTheLogin_LeavesTheOldWorldInPlace()
    {
        yield return JoinWithSpawnedObject();
        var carried = CopyOf(_client);
        var players = _client.players.ToArray();
        var local = _client.localPlayer;

        // Accepts the connection and never answers the login.
        var silent = CreateRawTransport();
        silent.Listen(SecondPort);

        _client.keepClientStateOnFailedHostMigration = true;
        _client.hostMigrationTimeout = 1.5f;
        ((UDPTransport)_client.transport).serverPort = SecondPort;
        _client.TransferToNewServer();

        var accepted = false;
        yield return WaitUntil(() =>
        {
            Pump(silent);
            accepted |= _client.clientState == ConnectionState.Connected && silent.connections.Count > 0;
            return !_client.isTranferingToNewServer;
        }, 5f);
        yield return WaitUntil(() => _client.clientState == ConnectionState.Disconnected, 3f);

        Assert.That(accepted, Is.True, "the test never reached the half finished login");
        Assert.That(carried && carried.isSpawned, Is.True, "the old world was despawned");
        CollectionAssert.AreEquivalent(players, _client.players);

        ((UDPTransport)_client.transport).serverPort = SecondPort;
        silent.StopListening();
        _client.PromoteToServer();
        yield return WaitUntil(() => _client.isHost && !_client.isPromotingToServer);
        Assert.That(_client.isHost, Is.True, "the player could not host afterwards");
        yield return WaitUntil(() => carried && carried.IsSpawned(true));
        Assert.That(carried && carried.IsSpawned(true), Is.True, "the world was not promoted");
        yield return WaitUntil(() => _client.isLocalPlayerReady);
        Assert.That(_client.localPlayer, Is.EqualTo(local));
    }

    [UnityTest]
    public IEnumerator CompletedTransfer_ReplacesTheWorld_AndKeepsOneLoginCallbackPerScene()
    {
        yield return JoinWithSpawnedObject();
        var carried = CopyOf(_client);

        var second = CreateUdpManager("SecondServer", SecondPort);
        second.StartServer();
        yield return WaitUntil(() => second.isServer);

        ((UDPTransport)_client.transport).serverPort = SecondPort;
        _client.TransferToNewServer();
        yield return WaitUntil(() => !_client.isTranferingToNewServer);

        Assert.That(_client.isLocalPlayerReady, Is.True, "the client did not join the second server");
        yield return WaitUntil(() => !carried || !carried.isSpawned, 2f);
        Assert.That(carried && carried.isSpawned, Is.False, "an object of the old session survived");
        Assert.That(_client.players.Count, Is.EqualTo(1));

        Assert.That(_client.TryGetModule<PlayersManager>(false, out var players), Is.True);
        var handlers = (Delegate)typeof(PlayersManager).GetField("onLocalPlayerReceivedID",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(players);
        var hierarchies = handlers.GetInvocationList().Where(x => x.Target is HierarchyV2).Select(x => x.Target).ToArray();
        CollectionAssert.AllItemsAreUnique(hierarchies);
    }

    [UnityTest]
    public IEnumerator ClientOnlyHandler_IsNotCalledByThePromotedServer()
    {
        yield return JoinWithSpawnedObject();

        var clientOnly = new List<bool>();
        var both = new List<bool>();
        Hasher.PrepareType<int>();
        PlayerBroadcastDelegate<int> onClientOnly = (_, _, asServer) => clientOnly.Add(asServer);
        PlayerBroadcastDelegate<int> onBoth = (_, _, asServer) => both.Add(asServer);
        _client.Subscribe(onClientOnly, false);
        _client.Subscribe(onBoth);

        ((UDPTransport)_client.transport).serverPort = SecondPort;
        _client.PromoteToServer();
        yield return WaitUntil(() => _client.isHost && !_client.isPromotingToServer);
        Assert.That(_client.isHost, Is.True, "the client was not promoted to host");

        _client.SendToServer(1);
        yield return WaitUntil(() => both.Count > 0, 3f);
        yield return WaitSeconds(0.2f);
        Assert.That(both, Is.EqualTo(new[] { true }));
        Assert.That(clientOnly, Is.Empty);

        _client.Send(_client.localPlayer, 2);
        yield return WaitUntil(() => clientOnly.Count > 0, 3f);
        Assert.That(clientOnly, Is.EqualTo(new[] { false }), "the new client lost its handler");
    }

    [UnityTest]
    public IEnumerator ConnectionThatNeverLoggedIn_IsNotToldAboutPlayers()
    {
        _server = CreateUdpManager("Server", FirstPort);
        _server.StartServer();
        yield return WaitUntil(() => _server.isServer);

        var stranger = CreateRawTransport();
        var received = 0;
        stranger.onDataReceived += (_, _, _) => received++;
        stranger.Connect("127.0.0.1", FirstPort);
        yield return WaitUntil(() =>
        {
            Pump(stranger);
            return stranger.clientState == ConnectionState.Connected;
        });
        Assert.That(stranger.clientState, Is.EqualTo(ConnectionState.Connected));
        yield return WaitUntil(() => { Pump(stranger); return false; }, 0.3f);
        received = 0;

        _client = CreateUdpManager("Client", FirstPort);
        _client.StartClient();
        yield return WaitUntil(() => { Pump(stranger); return _client.isLocalPlayerReady; });
        Assert.That(_client.isLocalPlayerReady, Is.True);
        yield return WaitUntil(() => { Pump(stranger); return false; }, 0.5f);

        Assert.That(_client.players.Count, Is.EqualTo(1), "the joining player was not told about itself");
        Assert.That(received, Is.Zero);
    }

    [UnityTest]
    public IEnumerator UdpStopClient_IsReportedOnceAndAsLocal()
    {
        yield return JoinWithSpawnedObject();
        var reports = new List<ClientDisconnectInfo>();
        _client.onClientDisconnected += reports.Add;

        _client.StopClient();
        yield return WaitSeconds(0.3f);

        Assert.That(reports.Count, Is.EqualTo(1));
        Assert.That(reports[0].wasLocalRequest, Is.True);
    }

    [UnityTest]
    public IEnumerator CancelledRelayJoin_DoesNotStopTheNextOne([Values(true, false)] bool lateJoinFails)
    {
        const string url = "http://127.0.0.1:27442/";
        using var relay = new HttpListener();
        relay.Prefixes.Add(url);
        relay.Start();
        using var releaseFirst = new ManualResetEventSlim();
        var requests = 0;
        _ = Task.Run(() =>
        {
            while (relay.IsListening)
            {
                HttpListenerContext request;
                try { request = relay.GetContext(); }
                catch { return; }

                var index = Interlocked.Increment(ref requests);
                _ = Task.Run(() =>
                {
                    if (index == 1)
                        releaseFirst.Wait(10000);
                    if (index == 1 && lateJoinFails)
                        request.Response.StatusCode = 500;
                    var body = Encoding.UTF8.GetBytes(
                        $"{{\"host\":\"127.0.0.1\",\"secret\":\"join-{index}\",\"udpPortV2\":27443,\"migrationGeneration\":{index}}}");
                    request.Response.OutputStream.Write(body, 0, body.Length);
                    request.Response.Close();
                });
            }
        });

        var go = new GameObject("relay");
        _created.Add(go);
        var transport = go.AddComponent<PurrTransport>();
        transport.masterServer = url;
        transport.roomName = "room";

        transport.Connect(null, 0);
        yield return WaitUntil(() => requests == 1, 5f);
        transport.Disconnect();
        transport.Connect(null, 0);
        yield return WaitUntil(() => transport.migrationGeneration == 2, 5f);
        Assert.That(transport.migrationGeneration, Is.EqualTo(2), "the second join never finished");
        Assert.That(transport.clientState, Is.EqualTo(ConnectionState.Connecting));

        releaseFirst.Set();
        yield return WaitSeconds(1.5f);

        Assert.That(transport.clientState, Is.EqualTo(ConnectionState.Connecting), "the old join stopped the new one");
        Assert.That(transport.migrationGeneration, Is.EqualTo(2), "the old join replaced the new one's credentials");
        transport.Disconnect();
    }

    [UnityTest]
    public IEnumerator CancelledRelayRoom_DoesNotReplaceTheNextOne()
    {
        const string url = "http://127.0.0.1:27444/";
        using var relay = new HttpListener();
        relay.Prefixes.Add(url);
        relay.Start();
        using var releaseFirst = new ManualResetEventSlim();
        var firstAsked = false;
        _ = Task.Run(() =>
        {
            while (relay.IsListening)
            {
                HttpListenerContext request;
                try { request = relay.GetContext(); }
                catch { return; }

                _ = Task.Run(() =>
                {
                    var room = request.Request.Headers["name"];
                    if (room == "first")
                    {
                        firstAsked = true;
                        releaseFirst.Wait(10000);
                    }

                    var body = Encoding.UTF8.GetBytes(
                        $"{{\"secret\":\"{room}\",\"udpPortV2\":27445,\"migrationGeneration\":{(room == "first" ? 1 : 2)}}}");
                    request.Response.OutputStream.Write(body, 0, body.Length);
                    request.Response.Close();
                });
            }
        });

        var go = new GameObject("relay");
        _created.Add(go);
        var transport = go.AddComponent<PurrTransport>();
        transport.masterServer = url;
        transport.SetServer(new RelayServer { host = "127.0.0.1", region = "test" });

        transport.roomName = "first";
        transport.Listen(0);
        yield return WaitUntil(() => firstAsked, 5f);
        transport.StopListening();

        transport.roomName = "second";
        transport.Listen(0);
        yield return WaitUntil(() => transport.migrationGeneration == 2, 5f);
        Assert.That(transport.migrationGeneration, Is.EqualTo(2), "the second room was never allocated");
        yield return WaitSeconds(0.2f);
        transport.StopListening();

        releaseFirst.Set();
        yield return WaitSeconds(1.5f);

        var joinInfo = (HostJoinInfo)typeof(PurrTransport).GetField("_hostJoinInfo",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(transport);
        Assert.That(joinInfo.secret, Is.EqualTo("second"), "the old room replaced the new one's credentials");
    }

    [UnityTest]
    public IEnumerator UdpDisconnectInsideAMessage_IsReportedOnce()
    {
        var server = CreateRawTransport();
        var client = CreateRawTransport();
        server.Listen(FirstPort);
        client.Connect("127.0.0.1", FirstPort);
        yield return WaitUntil(() =>
        {
            Pump(server);
            Pump(client);
            return client.clientState == ConnectionState.Connected && server.connections.Count == 1;
        });
        Assert.That(client.clientState, Is.EqualTo(ConnectionState.Connected));

        var reports = 0;
        client.onDisconnected += (_, _, _) => reports++;
        client.onDataReceived += (_, _, _) => client.Disconnect();

        // The message and the end of the connection arrive together.
        var target = server.connections[0];
        server.SendToClient(target, new ByteData(new byte[] { 1 }, 0, 1));
        server.FlushConnection(target, true);
        server.CloseConnection(target);
        yield return WaitUntil(() => { Pump(server); return false; }, 0.2f);
        yield return WaitUntil(() => { Pump(server); Pump(client); return false; }, 0.3f);

        Assert.That(client.clientState, Is.EqualTo(ConnectionState.Disconnected));
        Assert.That(reports, Is.EqualTo(1));
    }

    [UnityTest]
    public IEnumerator UdpDisconnectInsideAMessage_DeliversNothingAfterIt()
    {
        var server = CreateRawTransport();
        var client = CreateRawTransport();
        server.Listen(FirstPort);
        client.Connect("127.0.0.1", FirstPort);
        yield return WaitUntil(() =>
        {
            Pump(server);
            Pump(client);
            return client.clientState == ConnectionState.Connected && server.connections.Count == 1;
        });
        Assert.That(client.clientState, Is.EqualTo(ConnectionState.Connected));

        var received = 0;
        var receivedAfterLeaving = 0;
        client.onDataReceived += (_, _, _) =>
        {
            received++;
            if (client.clientState == ConnectionState.Disconnected)
            {
                receivedAfterLeaving++;
                return;
            }

            client.Disconnect();
        };

        // Two messages that the client reads in the same poll.
        var target = server.connections[0];
        server.SendToClient(target, new ByteData(new byte[] { 1 }, 0, 1));
        server.SendToClient(target, new ByteData(new byte[] { 2 }, 0, 1));
        server.FlushConnection(target, true);
        yield return WaitUntil(() => { Pump(server); return false; }, 0.2f);
        yield return WaitUntil(() => { Pump(server); Pump(client); return received > 0; }, 1f);
        yield return WaitUntil(() => { Pump(server); Pump(client); return false; }, 0.2f);

        Assert.That(received, Is.GreaterThan(0), "the client got no message");
        Assert.That(receivedAfterLeaving, Is.Zero, "a message arrived after the client left");
    }

    [UnityTest]
    public IEnumerator RefusedLogin_EndsTheTransfer()
    {
        yield return JoinWithSpawnedObject();

        var second = CreateUdpManager("SecondServer", SecondPort);
        second.authenticator = second.gameObject.AddComponent<PurrNet.Authentication.SimpleAuthenticator>();
        second.StartServer();
        yield return WaitUntil(() => second.isServer);

        var reports = new List<ClientDisconnectInfo>();
        _client.onClientDisconnected += reports.Add;
        LogAssert.ignoreFailingMessages = true;
        ((UDPTransport)_client.transport).serverPort = SecondPort;
        _client.TransferToNewServer();
        yield return WaitUntil(() => !_client.isTranferingToNewServer, 5f);

        Assert.That(_client.isTranferingToNewServer, Is.False, "the refused player kept trying");
        Assert.That(reports.Count, Is.EqualTo(2), "the old server and one attempt on the new one");
        Assert.That(reports[1].wasKicked, Is.True, "a refusal looked like a lost host");
    }

    [UnityTest]
    public IEnumerator JoiningAgainRightAfterLeaving_Works([Values(true, false)] bool duringPromotion)
    {
        yield return JoinWithSpawnedObject();
        var old = CopyOf(_client);
        var second = CreateUdpManager("SecondServer", SecondPort);
        second.StartServer();
        yield return WaitUntil(() => second.isServer);

        // Nobody listens on the first port for the transfer, and the promotion cannot have it.
        var transport = (UDPTransport)_client.transport;
        if (duringPromotion)
        {
            LogAssert.ignoreFailingMessages = true;
            transport.serverPort = SecondPort;
            _client.PromoteToServer();
        }
        else
        {
            transport.serverPort = 27446;
            _client.TransferToNewServer();
        }
        yield return WaitSeconds(0.3f);

        _client.StopClient();
        transport.serverPort = SecondPort;
        _client.StartClient();
        yield return WaitUntil(() => _client.isLocalPlayerReady && _client.clientState == ConnectionState.Connected, 5f);

        Assert.That(_client.clientState, Is.EqualTo(ConnectionState.Connected), "the new join disappeared");
        Assert.That(second.players.Count, Is.EqualTo(1));
        Assert.That(_client.isServer, Is.False);
        Assert.That(old && old.isSpawned, Is.False, "an object of the match that was left survived");
    }

    [UnityTest]
    public IEnumerator RpcOfTheOldMatch_IsNotSentToAServerThatIsStillLoggingIn()
    {
        yield return JoinWithSpawnedObject();
        var carried = CopyOf(_client);
        var silent = CreateRawTransport();
        silent.Listen(SecondPort);
        var received = 0;
        silent.onDataReceived += (_, _, _) => received++;

        ((UDPTransport)_client.transport).serverPort = SecondPort;
        _client.TransferToNewServer();
        yield return WaitUntil(() => { Pump(silent); return _client.clientState == ConnectionState.Connected && received > 0; });
        Assert.That(received, Is.GreaterThan(0), "the test never reached the login");
        yield return WaitUntil(() => { Pump(silent); return false; }, 0.3f);

        received = 0;
        carried.TellServerNow(1);
        yield return WaitUntil(() => { Pump(silent); return false; }, 0.3f);
        Assert.That(received, Is.Zero);
    }

    [UnityTest]
    public IEnumerator Transfer_DoesNotRestartAConnectionThatIsNearlyThere()
    {
        yield return JoinOnTestTransport();
        var transport = (HostMigrationTestTransport)_client.transport;
        var before = transport.connectAttempts;
        transport.connectSeconds = 15f;
        transport.finishesConnecting = true;
        _client.TransferToNewServer();
        yield return WaitUntil(() => transport.connectAttempts > before);
        yield return WaitUntil(() => transport.clientState == ConnectionState.Connected, 17f);

        Assert.That(transport.clientState, Is.EqualTo(ConnectionState.Connected));
        Assert.That(transport.connectAttempts - before, Is.EqualTo(1));
    }

    [UnityTest]
    public IEnumerator StopServer_DuringAPromotion_CountsAsLeaving()
    {
        yield return JoinOnTestTransport();
        var transport = (HostMigrationTestTransport)_client.transport;
        transport.listenFailuresLeft = int.MaxValue;
        var requests = 0;
        _client.onClientStopRequested += () => requests++;
        _client.PromoteToServer();
        yield return WaitUntil(() => transport.listenAttempts > 0);
        Assert.That(requests, Is.Zero);

        _client.StopServer();
        Assert.That(requests, Is.EqualTo(1));
        yield return WaitUntil(() => !_client.isPromotingToServer, 2f);
        yield return WaitSeconds(0.3f);

        _client.StopServer();
        Assert.That(requests, Is.EqualTo(1), "an ordinary StopServer is not the client leaving");
    }
}
