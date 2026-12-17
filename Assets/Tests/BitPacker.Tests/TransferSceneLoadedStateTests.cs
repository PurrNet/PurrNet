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

/// <summary>
/// A client that moves to another server must tell it which scenes it has loaded. The scene its NetworkManager lives in
/// is never loaded by a scene action, so nothing else reports it.
/// </summary>
public class TransferSceneLoadedStateTests
{
    const ushort FirstPort = 27431;
    const ushort SecondPort = 27432;

    readonly List<Object> _created = new();
    readonly List<NetworkManager> _managers = new();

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

        for (int i = _created.Count - 1; i >= 0; i--)
        {
            if (_created[i])
                Object.DestroyImmediate(_created[i]);
        }

        _created.Clear();
        _managers.Clear();
    }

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

    static bool IsLoadedOn(NetworkManager server, NetworkManager client)
    {
        if (!client.isLocalPlayerReady || !server.TryGetModule<ScenePlayersModule>(true, out var scenePlayers) ||
            !server.TryGetModule<ScenesModule>(true, out var scenes) || scenes.scenes.Count == 0)
            return false;

        for (var i = 0; i < scenes.scenes.Count; i++)
        {
            if (!scenePlayers.IsPlayerLoadedInScene(client.localPlayer, scenes.scenes[i]))
                return false;
        }

        return true;
    }

    [UnityTest]
    public IEnumerator TransferredClient_IsLoadedInTheNetworkManagersScene_OnceOnEachServer()
    {
        var first = CreateManager("FirstServer", FirstPort);
        var second = CreateManager("SecondServer", SecondPort);
        var client = CreateManager("Client", FirstPort);

        first.StartServer();
        second.StartServer();
        yield return WaitUntil(() => first.isServer && second.isServer);
        Assert.That(first.isServer && second.isServer, Is.True, "the test servers did not start");

        client.StartClient();
        yield return WaitUntil(() => IsLoadedOn(first, client));
        Assert.That(IsLoadedOn(first, client), Is.True, "the client was not loaded on the server it joined first");

        var loadedOnSecond = new List<SceneID>();
        second.onPlayerLoadedScene += (_, scene, asServer) =>
        {
            if (asServer)
                loadedOnSecond.Add(scene);
        };

        yield return Transfer(client, SecondPort);
        yield return WaitUntil(() => IsLoadedOn(second, client), 3f);
        Assert.That(IsLoadedOn(second, client), Is.True,
            "the new server never counted the transferred client as loaded in the NetworkManager's scene");

        // late duplicates would spawn players twice
        for (int i = 0; i < 20; i++)
            yield return null;
        Assert.That(loadedOnSecond, Is.Unique, "a scene was reported loaded more than once");

        yield return Transfer(client, FirstPort);
        yield return WaitUntil(() => IsLoadedOn(first, client), 3f);
        Assert.That(IsLoadedOn(first, client), Is.True, "a second transfer did not report the loaded scene");
    }

    static IEnumerator Transfer(NetworkManager client, ushort port)
    {
        ((UDPTransport)client.transport).serverPort = port;
        client.TransferToNewServer();
        yield return WaitUntil(() => !client.isTranferingToNewServer && client.isLocalPlayerReady);
        Assert.That(client.isLocalPlayerReady, Is.True, "the client did not reach the new server");
    }
}
