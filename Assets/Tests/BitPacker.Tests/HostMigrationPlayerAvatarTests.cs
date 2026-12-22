using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PurrNet;
using PurrNet.Modules;
using PurrNet.Transports;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

public class HostMigrationAvatarProbe : NetworkIdentity { }

/// <summary>
/// Player avatars through a host migration, with the default rules (an owner's objects go when the owner disconnects):
/// a player keeps the avatar it had, and a player who never comes back loses it.
/// </summary>
public class HostMigrationPlayerAvatarTests
{
    const ushort FirstPort = 27437;
    const ushort SecondPort = 27438;

    static readonly FieldInfo PlayerPrefabField =
        typeof(PlayerSpawner).GetField("_playerPrefab", BindingFlags.Instance | BindingFlags.NonPublic);

    static readonly FieldInfo IgnoreNetworkRulesField =
        typeof(PlayerSpawner).GetField("_ignoreNetworkRules", BindingFlags.Instance | BindingFlags.NonPublic);

    static readonly MethodInfo OnPlayerLoadedSceneMethod =
        typeof(PlayerSpawner).GetMethod("OnPlayerLoadedScene", BindingFlags.Instance | BindingFlags.NonPublic);

    readonly List<Object> _created = new();
    readonly List<NetworkManager> _managers = new();
    GameObject _prefab;

    [SetUp]
    public void SetUp()
    {
        // Outside the managers' scene, or they would take it for a scene object.
        _prefab = new GameObject("HostMigrationAvatarProbe");
        _prefab.AddComponent<HostMigrationAvatarProbe>();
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
        SetMainManager(null);
    }

    static HostMigrationAvatarProbe[] FindProbes() =>
        Object.FindObjectsByType<HostMigrationAvatarProbe>(FindObjectsInactive.Include, FindObjectsSortMode.None);

    static IEnumerator WaitUntil(Func<bool> condition, float timeout = 10f)
    {
        var deadline = Time.realtimeSinceStartupAsDouble + timeout;
        while (!condition() && Time.realtimeSinceStartupAsDouble < deadline)
            yield return null;
    }

    NetworkManager CreateManager(string name, ushort port, CookieScope cookies = CookieScope.LiveWithConnection)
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
        manager.SetNetworkRules(rules);
        Assert.That(rules.ShouldDespawnOnOwnerDisconnect(), Is.True, "these tests are about the default rules");

        var prefabs = ScriptableObject.CreateInstance<NetworkPrefabs>();
        prefabs.autoGenerate = false;
        prefabs.AddRuntimePrefab("host-migration-avatar-probe", _prefab);
        _created.Add(prefabs);
        manager.SetPrefabProvider(prefabs);

        manager.transport = transport;
        SetMainManager(null);
        go.SetActive(true);
        _managers.Add(manager);
        return manager;
    }

    // A NetworkManager that wakes up next to NetworkManager.main destroys itself; these stand in for separate processes.
    static void SetMainManager(NetworkManager manager)
    {
        var setter = typeof(NetworkManager).GetProperty(nameof(NetworkManager.main), BindingFlags.Public | BindingFlags.Static)
            ?.GetSetMethod(true);
        Assert.That(setter, Is.Not.Null);
        setter.Invoke(null, new object[] { manager });
    }

    HostMigrationAvatarProbe SpawnAvatar(NetworkManager server, PlayerID owner)
    {
        var go = Object.Instantiate(_prefab);
        SceneManager.MoveGameObjectToScene(go, SceneManager.GetActiveScene());
        var probe = go.GetComponent<HostMigrationAvatarProbe>();
        if (!probe.isSpawned)
            probe.Spawn(_prefab, server);
        probe.GiveOwnership(owner);
        return probe;
    }

    static int AvatarsOwnedBy(NetworkManager manager, PlayerID player)
    {
        var count = 0;
        foreach (var probe in FindProbes())
        {
            if (probe && probe.isSpawned && probe.networkManager == manager && probe.owner == player)
                count++;
        }

        return count;
    }

    [UnityTest]
    public IEnumerator PromotedPlayer_KeepsItsAvatar_AndPlayerSpawnerAddsNoSecondOne()
    {
        var first = CreateManager("FirstServer", FirstPort);
        var promoted = CreateManager("Promoted", FirstPort);

        first.StartServer();
        yield return WaitUntil(() => first.isServer);
        promoted.StartClient();
        yield return WaitUntil(() => promoted.isLocalPlayerReady);
        Assert.That(promoted.isLocalPlayerReady, Is.True, "the client did not join");
        var player = promoted.localPlayer;

        SpawnAvatar(first, player);
        yield return WaitUntil(() => AvatarsOwnedBy(promoted, player) == 1);
        Assert.That(AvatarsOwnedBy(promoted, player), Is.EqualTo(1), "the client never received its avatar");

        ((UDPTransport)promoted.transport).serverPort = SecondPort;
        promoted.PromoteToServer();
        yield return WaitUntil(() => promoted.isHost && promoted.isLocalPlayerReady && !promoted.isPromotingToServer);
        Assert.That(promoted.isHost, Is.True, "the client was not promoted to host");
        first.StopServer();
        yield return WaitUntil(() => first.serverState == ConnectionState.Disconnected);
        Assert.That(AvatarsOwnedBy(promoted, player), Is.EqualTo(1), "the promotion lost the avatar");

        // The game's PlayerSpawner sees the promoted player load the scene, as it does when its client rejoins.
        var spawnerObject = new GameObject("PlayerSpawner");
        spawnerObject.SetActive(false);
        _created.Add(spawnerObject);
        var spawner = spawnerObject.AddComponent<PlayerSpawner>();
        PlayerPrefabField.SetValue(spawner, _prefab);
        Assert.That(promoted.GetModule<ScenesModule>(true).TryGetSceneID(spawnerObject.scene, out var scene), Is.True);

        SetMainManager(promoted);
        OnPlayerLoadedSceneMethod.Invoke(spawner, new object[] { player, scene, true });
        for (int i = 0; i < 10; i++)
            yield return null;

        Assert.That(AvatarsOwnedBy(promoted, player), Is.EqualTo(1), "the promoted player got a second avatar");
    }

    // Bots stay in the scene through the promotion, so a PlayerSpawner sees them as soon as it subscribes.
    [UnityTest]
    public IEnumerator PromotedHost_BotsHaveOneAvatarEach_WithAPlayerSpawnerInTheScene([Values] bool ignoreNetworkRules)
    {
        var first = CreateManager("FirstServer", FirstPort);
        var promoted = CreateManager("Promoted", FirstPort);

        first.StartServer();
        yield return WaitUntil(() => first.isServer);
        promoted.StartClient();
        yield return WaitUntil(() => promoted.isLocalPlayerReady);
        Assert.That(promoted.isLocalPlayerReady, Is.True, "the client did not join");

        var withAvatar = first.playerModule.CreateBot();
        var withoutAvatar = first.playerModule.CreateBot();
        SpawnAvatar(first, withAvatar);
        yield return WaitUntil(() => AvatarsOwnedBy(promoted, withAvatar) == 1 && promoted.playerCount == 3);
        Assert.That(AvatarsOwnedBy(promoted, withAvatar), Is.EqualTo(1), "the client never received the bot's avatar");
        Assert.That(promoted.playerCount, Is.EqualTo(3), "the client does not know the bots");

        SetMainManager(promoted);
        var spawnerObject = new GameObject("PlayerSpawner");
        spawnerObject.SetActive(false);
        _created.Add(spawnerObject);
        var spawner = spawnerObject.AddComponent<PlayerSpawner>();
        PlayerPrefabField.SetValue(spawner, _prefab);
        IgnoreNetworkRulesField.SetValue(spawner, ignoreNetworkRules);
        spawnerObject.SetActive(true);

        // The old host is gone first: still running in this process, it would take what the promoted one spawns.
        promoted.PreserveClientStateForHostMigration();
        first.StopServer();
        yield return WaitUntil(() => first.serverState == ConnectionState.Disconnected &&
                                     promoted.clientState == ConnectionState.Disconnected);

        // An error logged on the way, like a spawn before the hierarchy is the server's, fails the test.
        ((UDPTransport)promoted.transport).serverPort = SecondPort;
        promoted.PromoteToServer();
        yield return WaitUntil(() => promoted.isHost && promoted.isLocalPlayerReady && !promoted.isPromotingToServer);
        Assert.That(promoted.isHost, Is.True, "the client was not promoted to host");
        for (int i = 0; i < 10; i++)
            yield return null;

        Assert.That(AvatarsOwnedBy(promoted, withAvatar), Is.EqualTo(1), "the bot does not have exactly the avatar it had");
        Assert.That(AvatarsOwnedBy(promoted, withoutAvatar), Is.EqualTo(1), "the bot without an avatar did not get one");
        Assert.That(AvatarsOwnedBy(promoted, promoted.localPlayer), Is.EqualTo(1), "the promoted player did not get an avatar");
    }

    [UnityTest]
    public IEnumerator PlayerWhoNeverReturns_LosesItsAvatarWhenTheirDepartureIsConfirmed()
    {
        var first = CreateManager("FirstServer", FirstPort);
        var gone = CreateManager("Gone", FirstPort);
        var promoted = CreateManager("Promoted", FirstPort, CookieScope.LiveWithProcess);

        first.StartServer();
        yield return WaitUntil(() => first.isServer);
        gone.StartClient();
        yield return WaitUntil(() => gone.isLocalPlayerReady);
        promoted.StartClient();
        yield return WaitUntil(() => promoted.isLocalPlayerReady && promoted.playerCount == 2);
        Assert.That(promoted.playerCount, Is.EqualTo(2), "the clients did not join");
        var goneId = gone.localPlayer;

        SpawnAvatar(first, goneId);
        yield return WaitUntil(() => AvatarsOwnedBy(promoted, goneId) == 1);
        Assert.That(AvatarsOwnedBy(promoted, goneId), Is.EqualTo(1), "the client never received the other avatar");

        // The other player goes away with the old host and never reaches the new one.
        gone.StopClient();
        ((UDPTransport)promoted.transport).serverPort = SecondPort;
        promoted.PromoteToServer();
        yield return WaitUntil(() => promoted.isHost && !promoted.isPromotingToServer);
        Assert.That(promoted.isHost, Is.True, "the client was not promoted to host");
        first.StopServer();
        Assert.That(promoted.IsHostMigrationPlayerPending(goneId), Is.True, "the promoted host is not waiting for the player");

        Assert.That(promoted.ConfirmHostMigrationPlayerDeparture(goneId), Is.True);
        yield return WaitUntil(() => AvatarsOwnedBy(promoted, goneId) == 0, 2f);
        Assert.That(AvatarsOwnedBy(promoted, goneId), Is.EqualTo(0),
            "the avatar of a player who left stays, although the rules remove an owner's objects when they go");
    }
}
