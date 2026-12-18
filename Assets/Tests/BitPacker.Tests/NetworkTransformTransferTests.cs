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

public class NetworkTransformTransferProbe : NetworkIdentity { }

/// <summary>
/// A client that moves to a promoted host must take the new host's movement at once, although the new host counts its
/// packets from the start again.
/// </summary>
public class NetworkTransformTransferTests
{
    const ushort FirstPort = 27435;
    const ushort SecondPort = 27436;

    readonly List<Object> _created = new();
    readonly List<NetworkManager> _managers = new();
    GameObject _prefab;

    [SetUp]
    public void SetUp()
    {
        // Outside the managers' scene, or they would take it for a scene object.
        _prefab = new GameObject("NetworkTransformTransferProbe");
        _prefab.AddComponent<NetworkTransformTransferProbe>();
        _prefab.AddComponent<NetworkTransform>();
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

    static NetworkTransformTransferProbe[] FindProbes() =>
        Object.FindObjectsByType<NetworkTransformTransferProbe>(FindObjectsInactive.Include, FindObjectsSortMode.None);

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
        manager.cookieScope = CookieScope.LiveWithConnection;

        var rules = ScriptableObject.CreateInstance<NetworkRules>();
        _created.Add(rules);
        manager.SetNetworkRules(rules);

        var prefabs = ScriptableObject.CreateInstance<NetworkPrefabs>();
        prefabs.autoGenerate = false;
        prefabs.AddRuntimePrefab("network-transform-transfer-probe", _prefab);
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

    static NetworkTransformTransferProbe CopyOf(NetworkManager manager)
    {
        foreach (var probe in FindProbes())
        {
            if (probe.isSpawned && probe.networkManager == manager)
                return probe;
        }

        return null;
    }

    static IEnumerator MoveFor(Transform moved, float seconds)
    {
        var until = Time.realtimeSinceStartupAsDouble + seconds;
        var x = 0f;
        while (Time.realtimeSinceStartupAsDouble < until)
        {
            x += 0.05f;
            moved.position = new Vector3(x % 10f, 0f, 0f);
            yield return null;
        }
    }

    [UnityTest]
    public IEnumerator TransferredClient_FollowsThePromotedHostsMovementAtOnce()
    {
        var first = CreateManager("FirstServer", FirstPort);
        var mover = CreateManager("Mover", FirstPort);
        var promoted = CreateManager("Promoted", FirstPort);

        first.StartServer();
        yield return WaitUntil(() => first.isServer);
        mover.StartClient();
        yield return WaitUntil(() => mover.isLocalPlayerReady);
        promoted.StartClient();
        yield return WaitUntil(() => promoted.isLocalPlayerReady && promoted.playerCount == 2);
        Assert.That(promoted.playerCount, Is.EqualTo(2), "the clients did not join");

        var go = Object.Instantiate(_prefab);
        UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(go,
            UnityEngine.SceneManagement.SceneManager.GetActiveScene());
        var original = go.GetComponent<NetworkTransformTransferProbe>();
        if (!original.isSpawned)
            original.Spawn(_prefab, first);
        yield return WaitUntil(() => CopyOf(mover) && CopyOf(promoted));
        var moverCopy = CopyOf(mover);
        var promotedCopy = CopyOf(promoted);
        Assert.That(moverCopy && promotedCopy, Is.True, "the clients never received the object");

        // Long enough that the old server's movement packets count far past a fresh start.
        yield return MoveFor(original.transform, 4f);
        original.transform.position = Vector3.zero;
        yield return WaitUntil(() => moverCopy.transform.position.sqrMagnitude < 0.01f, 3f);
        Assert.That(moverCopy.transform.position.sqrMagnitude, Is.LessThan(0.01f), "movement never reached the client");

        ((UDPTransport)promoted.transport).serverPort = SecondPort;
        promoted.PromoteToServer();
        yield return WaitUntil(() => promoted.isHost && !promoted.isPromotingToServer);
        Assert.That(promoted.isHost, Is.True, "the client was not promoted to host");

        ((UDPTransport)mover.transport).serverPort = SecondPort;
        mover.TransferToNewServer();
        yield return WaitUntil(() => !mover.isTranferingToNewServer && mover.isLocalPlayerReady);
        Assert.That(mover.isLocalPlayerReady, Is.True, "the client did not reach the promoted host");
        first.StopServer();

        yield return WaitUntil(() => CopyOf(mover));
        moverCopy = CopyOf(mover);
        Assert.That(moverCopy, Is.Not.Null, "the client lost the object in the transfer");
        for (int i = 0; i < 30; i++)
            yield return null;

        promotedCopy.transform.position = new Vector3(100f, 0f, 0f);
        yield return WaitUntil(() => moverCopy.transform.position.x > 90f, 1.5f);
        Assert.That(moverCopy.transform.position.x, Is.GreaterThan(90f),
            "the client ignored the new host's movement");
    }
}
