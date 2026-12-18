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

/// <summary>
/// A client promoted to host hands out scene ids from then on. It learned every id it has from the old server, so it must
/// not hand one of those out again.
/// </summary>
public class PromotedHostSceneIdTests
{
    const ushort FirstPort = 27433;
    const ushort SecondPort = 27434;
    const string SceneA = "SceneMembershipTargetA";
    const string ScenePathA = "Assets/PlayModeTests/SceneMembershipTargetA.unity";
    const string SceneB = "SceneMembershipTargetB";
    const string ScenePathB = "Assets/PlayModeTests/SceneMembershipTargetB.unity";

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

        for (int i = SceneManager.sceneCount - 1; i >= 0; i--)
        {
            var scene = SceneManager.GetSceneAt(i);
            if (scene.name == SceneA || scene.name == SceneB)
                yield return SceneManager.UnloadSceneAsync(scene);
        }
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
        Object.DontDestroyOnLoad(go);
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

    static PurrSceneSettings Additive() => new PurrSceneSettings
    {
        mode = LoadSceneMode.Additive,
        physicsMode = LocalPhysicsMode.None,
        isPublic = true
    };

    [UnityTest]
    public IEnumerator PromotedHost_GivesANewSceneAnIdNoOtherSceneHas()
    {
        var buildIndexA = SceneUtility.GetBuildIndexByScenePath(ScenePathA);
        var buildIndexB = SceneUtility.GetBuildIndexByScenePath(ScenePathB);
        Assert.That(buildIndexA, Is.GreaterThanOrEqualTo(0), "test scene A missing from build settings");
        Assert.That(buildIndexB, Is.GreaterThanOrEqualTo(0), "test scene B missing from build settings");

        var first = CreateManager("FirstServer", FirstPort);
        var client = CreateManager("Client", FirstPort);

        first.StartServer();
        yield return WaitUntil(() => first.isServer);
        client.StartClient();
        yield return WaitUntil(() => client.isLocalPlayerReady);
        Assert.That(client.isLocalPlayerReady, Is.True, "the client did not join");

        // The old server loads a scene the client then knows by the id the server gave it.
        var load = first.GetModule<ScenesModule>(true).LoadSceneAsync(SceneA, Additive());
        Assert.That(load, Is.Not.Null);
        var clientScenes = client.GetModule<ScenesModule>(false);
        yield return WaitUntil(() => clientScenes.IsSceneLoaded(buildIndexA));
        Assert.That(clientScenes.IsSceneLoaded(buildIndexA), Is.True, "the client never loaded the server's scene");

        ((UDPTransport)client.transport).serverPort = SecondPort;
        client.PromoteToServer();
        yield return WaitUntil(() => client.isHost && client.isLocalPlayerReady && !client.isPromotingToServer);
        Assert.That(client.isHost, Is.True, "the client was not promoted to host");
        first.StopServer();
        yield return WaitUntil(() => first.serverState == ConnectionState.Disconnected);

        var scenes = client.GetModule<ScenesModule>(true);
        var known = new List<SceneID>(scenes.scenes);
        Assert.That(scenes.TryGetScene(buildIndexA, out _), Is.True, "the promoted host forgot the scene it had");

        var next = scenes.LoadSceneAsync(SceneB, Additive());
        Assert.That(next, Is.Not.Null);
        yield return WaitUntil(() => next.isDone && scenes.IsSceneLoaded(buildIndexB));

        Assert.That(scenes.TryGetScene(buildIndexB, out var idB), Is.True, "the promoted host never tracked its new scene");
        Assert.That(known, Has.No.Member(idB),"the new scene got the id of a scene that was already loaded");
    }
}
