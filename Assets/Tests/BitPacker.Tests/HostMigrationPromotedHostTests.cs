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

    [ServerRpc(Channel.Unreliable, requireOwnership: false, immediate: true)]
    public void TellServerNow(int value) { }

    public void OnPlayerConnected(PlayerID playerId, bool isReconnect, bool asServer)
    {
        if (asServer)
            serverJoins.Add(playerId);
    }

    public void OnPlayerDisconnected(PlayerID playerId, bool asServer) { }

    public bool pointed;
    public PromotedHostProbe pointedAt;

    [ObserversRpc]
    public void PointAt(PromotedHostProbe target)
    {
        pointed = true;
        pointedAt = target;
    }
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

    // LiveWithProcess is the default, but every manager here shares one process and so one cookie: only one client per
    // test can use it.
    NetworkManager CreateManager(string name, ushort port, CookieScope cookies = CookieScope.LiveWithProcess,
        bool shareCookies = false)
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
        manager.cookieScope = cookies;

        var rules = ScriptableObject.CreateInstance<NetworkRules>();
        _created.Add(rules);
        if (shareCookies)
            ShareCookies(rules);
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

    static void ShareCookies(NetworkRules rules)
    {
        var field = typeof(NetworkRules).GetField("_hostMigrationRules", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(field, Is.Not.Null);
        var migration = (HostMigrationRules)field.GetValue(rules);
        migration.sharePlayerCookiesWithPeers = true;
        field.SetValue(rules, migration);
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

        var late = CreateManager("LateClient", SecondPort, CookieScope.LiveWithConnection);
        late.StartClient();
        yield return WaitUntil(() => _carried.serverJoins.Count > 0);
        for (int i = 0; i < 10; i++)
            yield return null;

        Assert.That(_carried.serverJoins.Count, Is.EqualTo(1), "server join events for one joining player");
    }

    [UnityTest]
    public IEnumerator ObjectSpawnedAfterPromotion_ArrivesBeforeAMessageAboutIt()
    {
        yield return PromoteClientWithSpawnedObject();

        var late = CreateManager("LateClient", SecondPort, CookieScope.LiveWithConnection);
        late.StartClient();
        yield return WaitUntil(() => late.isLocalPlayerReady && CopyOf(late));
        var lateCopy = CopyOf(late);
        Assert.That(lateCopy, Is.Not.Null, "the late client never received the carried object");
        for (int i = 0; i < 10; i++)
            yield return null;

        // Spawn and tell everybody about it in the same tick, as a game firing a projectile does.
        var spawned = SpawnOn(_promoted);
        _carried.PointAt(spawned);

        yield return WaitUntil(() => lateCopy.pointed);
        Assert.That(lateCopy.pointed, Is.True, "the message never arrived");
        Assert.That(lateCopy.pointedAt, Is.Not.Null,
            "the message about the new object arrived before the object did");
    }

    [UnityTest]
    public IEnumerator PromotedHost_KeepsItsPlayerId_WithDefaultRules()
    {
        var first = CreateManager("FirstServer", FirstPort);
        var other = CreateManager("OtherClient", FirstPort, CookieScope.LiveWithConnection);
        var client = CreateManager("Client", FirstPort);

        first.StartServer();
        yield return WaitUntil(() => first.isServer);
        other.StartClient();
        yield return WaitUntil(() => other.isLocalPlayerReady);
        client.StartClient();
        yield return WaitUntil(() => client.isLocalPlayerReady);
        Assert.That(client.isLocalPlayerReady, Is.True, "the client did not join");
        var before = client.localPlayer;

        ((UDPTransport)client.transport).serverPort = SecondPort;
        client.PromoteToServer();
        yield return WaitUntil(() => client.isHost && client.isLocalPlayerReady && !client.isPromotingToServer);

        Assert.That(client.isHost && client.isLocalPlayerReady, Is.True, "the client was not promoted to host");
        Assert.That(client.localPlayer, Is.EqualTo(before));
    }

    [UnityTest]
    public IEnumerator PromotedHost_KeepsItsPlayerId_WithCookiesThatLiveWithTheConnection()
    {
        var first = CreateManager("FirstServer", FirstPort);
        var client = CreateManager("Client", FirstPort, CookieScope.LiveWithConnection);

        first.StartServer();
        yield return WaitUntil(() => first.isServer);
        client.StartClient();
        yield return WaitUntil(() => client.isLocalPlayerReady);
        Assert.That(client.isLocalPlayerReady, Is.True, "the client did not join");
        var before = client.localPlayer;

        ((UDPTransport)client.transport).serverPort = SecondPort;
        client.PromoteToServer();
        yield return WaitUntil(() => client.isHost && client.isLocalPlayerReady && !client.isPromotingToServer);

        Assert.That(client.isHost && client.isLocalPlayerReady, Is.True, "the client was not promoted to host");
        Assert.That(client.localPlayer, Is.EqualTo(before), "the promoted host's own client came back as somebody new");
    }

    [UnityTest]
    public IEnumerator SharedCookies_KeepAReturningPlayersId_WithoutRevealingTheCookie()
    {
        var first = CreateManager("FirstServer", FirstPort, shareCookies: true);
        var victim = CreateManager("Victim", FirstPort, shareCookies: true);
        var promoted = CreateManager("Promoted", FirstPort, CookieScope.LiveWithConnection, true);

        first.StartServer();
        yield return WaitUntil(() => first.isServer);
        victim.StartClient();
        yield return WaitUntil(() => victim.isLocalPlayerReady);
        promoted.StartClient();
        yield return WaitUntil(() => promoted.isLocalPlayerReady && promoted.playerCount == 2);
        Assert.That(promoted.playerCount, Is.EqualTo(2), "the clients did not join");

        var victimId = victim.localPlayer;
        Assert.That(first.GetModule<PlayersManager>(true).TryGetCookie(victimId, out var cookie), Is.True);
        promoted.GetModule<PlayersManager>(false).TryGetCookie(victimId, out var seenByPeer);
        Assert.That(seenByPeer, Is.Not.EqualTo(cookie), "a peer can read the cookie that proves who another player is");

        ((UDPTransport)promoted.transport).serverPort = SecondPort;
        promoted.PromoteToServer();
        yield return WaitUntil(() => promoted.isServer && !promoted.isPromotingToServer);

        ((UDPTransport)victim.transport).serverPort = SecondPort;
        victim.TransferToNewServer();
        yield return WaitUntil(() => !victim.isTranferingToNewServer && victim.isLocalPlayerReady);
        Assert.That(victim.isLocalPlayerReady, Is.True, "the player did not reach the promoted host");
        Assert.That(victim.localPlayer, Is.EqualTo(victimId), "the returning player was not recognised");
    }

    [UnityTest]
    public IEnumerator PlayerStillReturning_KeepsItsId_WhenTheNewHostIsLostToo()
    {
        const ushort ThirdPort = 27439;
        var first = CreateManager("FirstServer", FirstPort, shareCookies: true);
        var late = CreateManager("Late", FirstPort, shareCookies: true);
        var second = CreateManager("Second", FirstPort, CookieScope.LiveWithConnection, true);
        var third = CreateManager("Third", FirstPort, CookieScope.LiveWithConnection, true);

        first.StartServer();
        yield return WaitUntil(() => first.isServer);
        late.StartClient();
        yield return WaitUntil(() => late.isLocalPlayerReady);
        second.StartClient();
        yield return WaitUntil(() => second.isLocalPlayerReady);
        third.StartClient();
        yield return WaitUntil(() => third.isLocalPlayerReady && third.playerCount == 3);
        Assert.That(third.playerCount, Is.EqualTo(3), "the clients did not join");
        var lateId = late.localPlayer;

        // The host is lost: the second player takes over, the third follows, the late one is still on its way.
        first.StopServer();
        ((UDPTransport)second.transport).serverPort = SecondPort;
        second.PromoteToServer();
        yield return WaitUntil(() => second.isServer && !second.isPromotingToServer);
        ((UDPTransport)third.transport).serverPort = SecondPort;
        third.TransferToNewServer();
        yield return WaitUntil(() => !third.isTranferingToNewServer && third.isLocalPlayerReady);
        Assert.That(third.isLocalPlayerReady, Is.True, "the third player did not reach the second host");
        Assert.That(second.IsHostMigrationPlayerPending(lateId), Is.True, "the second host is not waiting for the late player");

        // That host is lost as well, before the late player arrived.
        second.StopServer();
        ((UDPTransport)third.transport).serverPort = ThirdPort;
        third.PromoteToServer();
        yield return WaitUntil(() => third.isServer && !third.isPromotingToServer);
        Assert.That(third.isServer, Is.True, "the third player was not promoted");
        Assert.That(third.IsHostMigrationPlayerPending(lateId), Is.True, "the third host forgot the late player");

        ((UDPTransport)late.transport).serverPort = ThirdPort;
        late.TransferToNewServer();
        yield return WaitUntil(() => !late.isTranferingToNewServer && late.isLocalPlayerReady);
        Assert.That(late.isLocalPlayerReady, Is.True, "the late player did not reach the third host");
        Assert.That(late.localPlayer, Is.EqualTo(lateId), "the late player came back as somebody new");
    }

    [UnityTest]
    public IEnumerator ReturningPlayer_ContinuesItsObjectIds()
    {
        var first = CreateManager("FirstServer", FirstPort, shareCookies: true);
        var spawner = CreateManager("Spawner", FirstPort, shareCookies: true);
        var promoted = CreateManager("Promoted", FirstPort, CookieScope.LiveWithConnection, true);

        first.StartServer();
        yield return WaitUntil(() => first.isServer);
        spawner.StartClient();
        yield return WaitUntil(() => spawner.isLocalPlayerReady);
        promoted.StartClient();
        yield return WaitUntil(() => promoted.isLocalPlayerReady && promoted.playerCount == 2);
        Assert.That(promoted.playerCount, Is.EqualTo(2), "the clients did not join");

        // Objects a client spawned after everybody joined, as the promoted client knows them.
        var id = new NetworkID(7, spawner.localPlayer);
        SpawnOn(first);
        yield return WaitUntil(() => CopyOf(promoted));
        Assert.That(CopyOf(promoted), Is.Not.Null, "the client never received the spawned object");
        CopyOf(promoted).SetID(id);

        ((UDPTransport)promoted.transport).serverPort = SecondPort;
        promoted.PromoteToServer();
        yield return WaitUntil(() => promoted.isServer && !promoted.isPromotingToServer);

        NetworkID? continuesAfter = null;
        ((UDPTransport)spawner.transport).serverPort = SecondPort;
        spawner.GetModule<PlayersManager>(false).onNetworkIDReceived += last => continuesAfter = last;
        spawner.TransferToNewServer();
        yield return WaitUntil(() => !spawner.isTranferingToNewServer && spawner.isLocalPlayerReady);

        Assert.That(continuesAfter, Is.EqualTo(id), "the player would hand out ids its objects already have");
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
