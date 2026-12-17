using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PurrNet;
using PurrNet.Modules;
using PurrNet.Transports;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

public class PromotedHostProbe : NetworkIdentity, ITick, IPlayerEvents
{
    public int ticks;
    public readonly List<PlayerID> serverJoins = new();

    public void OnTick(float delta) => ticks++;

    public void OnPlayerConnected(PlayerID playerId, bool isReconnect, bool asServer)
    {
        if (asServer)
            serverJoins.Add(playerId);
    }

    public void OnPlayerDisconnected(PlayerID playerId, bool asServer) { }
}

/// <summary>
/// What gameplay sees on a client that became the host: the same ticks and events as on a host that started as one.
/// </summary>
public class HostMigrationPromotedHostTests
{
    const ushort FirstPort = 27431;
    const ushort SecondPort = 27432;

    readonly List<Object> _created = new();
    readonly List<NetworkManager> _managers = new();
    GameObject _prefab;

    [SetUp]
    public void SetUp()
    {
        // Outside the managers' scene, or they would take it for a scene object.
        _prefab = new GameObject("PromotedHostProbe");
        _prefab.AddComponent<PromotedHostProbe>();
        Object.DontDestroyOnLoad(_prefab);
        _created.Add(_prefab);
    }

    [UnityTearDown]
    public IEnumerator TearDown()
    {
        for (int i = _managers.Count - 1; i >= 0; i--)
        {
            _managers[i].CancelHostMigration();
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
    }

    static PromotedHostProbe[] FindProbes() =>
        Object.FindObjectsByType<PromotedHostProbe>(FindObjectsInactive.Include, FindObjectsSortMode.None);

    static IEnumerator WaitUntil(Func<bool> condition, float timeout = 10f)
    {
        var deadline = Time.realtimeSinceStartupAsDouble + timeout;
        while (!condition() && Time.realtimeSinceStartupAsDouble < deadline)
            yield return null;
    }

    NetworkManager CreateManager(string name, ushort port)
    {
        var go = new GameObject(name);
        go.SetActive(false);
        _created.Add(go);

        var transport = go.AddComponent<UDPTransport>();
        transport.address = "127.0.0.1";
        transport.serverPort = port;

        var manager = go.AddComponent<NetworkManager>();
        manager.startServerFlags = StartFlags.None;
        manager.startClientFlags = StartFlags.None;

        var rules = ScriptableObject.CreateInstance<NetworkRules>();
        _created.Add(rules);
        manager.SetNetworkRules(rules);

        var prefabs = ScriptableObject.CreateInstance<NetworkPrefabs>();
        prefabs.autoGenerate = false;
        prefabs.AddRuntimePrefab("promoted-host-probe", _prefab);
        _created.Add(prefabs);
        manager.SetPrefabProvider(prefabs);

        manager.transport = transport;
        ClearMainManager();
        go.SetActive(true);
        _managers.Add(manager);
        return manager;
    }

    // A NetworkManager that wakes up next to NetworkManager.main destroys itself; these stand in for separate processes.
    static void ClearMainManager()
    {
        var setter = typeof(NetworkManager).GetProperty(nameof(NetworkManager.main), BindingFlags.Public | BindingFlags.Static)
            ?.GetSetMethod(true);
        Assert.That(setter, Is.Not.Null);
        setter.Invoke(null, new object[] { null });
    }

    PromotedHostProbe SpawnOn(NetworkManager server)
    {
        var go = Object.Instantiate(_prefab);
        UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(go,
            UnityEngine.SceneManagement.SceneManager.GetActiveScene());
        var probe = go.GetComponent<PromotedHostProbe>();
        if (!probe.isSpawned)
            probe.Spawn(_prefab, server);
        return probe;
    }

    static PromotedHostProbe CopyOf(NetworkManager manager)
    {
        foreach (var probe in FindProbes())
        {
            if (probe.isSpawned && probe.networkManager == manager)
                return probe;
        }

        return null;
    }

    NetworkManager _promoted;
    PromotedHostProbe _carried;

    // A client of one server that already has a spawned object, promoted to host on its own port.
    IEnumerator PromoteClientWithSpawnedObject()
    {
        var first = CreateManager("FirstServer", FirstPort);
        _promoted = CreateManager("Client", FirstPort);

        first.StartServer();
        yield return WaitUntil(() => first.isServer);
        _promoted.StartClient();
        yield return WaitUntil(() => _promoted.isLocalPlayerReady);
        Assert.That(_promoted.isLocalPlayerReady, Is.True, "the client did not join");

        SpawnOn(first);
        yield return WaitUntil(() => CopyOf(_promoted));
        _carried = CopyOf(_promoted);
        Assert.That(_carried, Is.Not.Null, "the client never received the spawned object");

        ((UDPTransport)_promoted.transport).serverPort = SecondPort;
        _promoted.PromoteToServer();
        yield return WaitUntil(() => _promoted.isHost && !_promoted.isPromotingToServer);
        Assert.That(_promoted.isHost, Is.True, "the client was not promoted to host");
        yield return WaitUntil(() => _carried.IsSpawned(true) && _carried.IsSpawned(false));

        // The old host is gone, and would otherwise claim what this process instantiates next.
        first.StopServer();
        yield return WaitUntil(() => first.serverState == ConnectionState.Disconnected);
        for (int i = 0; i < 5; i++)
            yield return null;
        Assert.That(_carried.isSpawned, Is.True, "the carried object went away with the old host");
    }

    static IEnumerator AssertTicksOncePerTick(NetworkManager host, PromotedHostProbe probe, string what)
    {
        yield return null;
        var ticker = host.GetModule<TickManager>(true);
        var startTick = ticker.localTick;
        var startCount = probe.ticks;
        yield return WaitUntil(() => ticker.localTick - startTick >= 20);

        var ticks = (int)(ticker.localTick - startTick);
        Assert.That(probe.ticks - startCount, Is.InRange(ticks - 2, ticks + 2), $"{what} over {ticks} ticks");
    }

    [UnityTest]
    public IEnumerator ObjectCarriedOver_TicksOncePerTick()
    {
        yield return PromoteClientWithSpawnedObject();
        yield return AssertTicksOncePerTick(_promoted, _carried, "an object from before the promotion");
    }

    [UnityTest]
    public IEnumerator ObjectSpawnedAfterPromotion_TicksOncePerTick()
    {
        yield return PromoteClientWithSpawnedObject();
        var probe = SpawnOn(_promoted);
        yield return WaitUntil(() => probe.IsSpawned(true) && probe.IsSpawned(false));
        Assert.That(probe.networkManager, Is.SameAs(_promoted));
        Assert.That(probe.IsSpawned(true) && probe.IsSpawned(false), Is.True, "the object did not spawn on both sides");
        yield return AssertTicksOncePerTick(_promoted, probe, "an object spawned after the promotion");
    }

    [UnityTest]
    public IEnumerator PlayerJoin_ReachesACarriedObjectOnce()
    {
        yield return PromoteClientWithSpawnedObject();
        _carried.serverJoins.Clear();

        var late = CreateManager("LateClient", SecondPort);
        late.StartClient();
        yield return WaitUntil(() => _carried.serverJoins.Count > 0);
        for (int i = 0; i < 10; i++)
            yield return null;

        Assert.That(_carried.serverJoins.Count, Is.EqualTo(1), "server join events for one joining player");
    }

    [UnityTest]
    public IEnumerator PromotedUdpHost_JoinsItsOwnServer_NotTheOldHosts()
    {
        var transport = (UDPTransport)CreateManager("Client", FirstPort).transport;
        transport.address = "192.168.1.20";

        var own = new PeerMigrationEndpoint("192.168.1.30", SecondPort);
        Assert.That(transport.TryPreparePeerMigrationEndpoint(own, true, out var failure), Is.True, failure);

        Assert.That(transport.address, Is.EqualTo("127.0.0.1"));
        Assert.That(transport.serverPort, Is.EqualTo(SecondPort));
        yield break;
    }
}
