using System.Collections;
using System.Text.RegularExpressions;
using NUnit.Framework;
using PurrNet;
using PurrNet.Modules;
using PurrNet.Transports;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

public class SceneVisibilityChangeTests
{
    const string SceneName = "SceneMembershipTargetA";
    const string ScenePath = "Assets/PlayModeTests/SceneMembershipTargetA.unity";

    GameObject _go;
    NetworkManager _manager;
    NetworkRules _rules;
    NetworkPrefabs _prefabs;
    SceneID _sceneId;

    [UnityTearDown]
    public IEnumerator TearDown()
    {
        if (_manager)
        {
            _manager.StopClient();
            _manager.StopServer();
            for (int i = 0; i < 10; i++)
                yield return null;
        }

        var scene = SceneManager.GetSceneByName(SceneName);
        if (scene.IsValid() && scene.isLoaded)
        {
            var op = SceneManager.UnloadSceneAsync(scene);
            while (op != null && !op.isDone)
                yield return null;
        }

        if (_go)
            Object.DestroyImmediate(_go);
        if (_rules)
            Object.DestroyImmediate(_rules);
        if (_prefabs)
            Object.DestroyImmediate(_prefabs);
        _manager = null;
    }

    static IEnumerator WaitUntil(System.Func<bool> condition, float timeout = 10f)
    {
        var deadline = Time.realtimeSinceStartup + timeout;
        while (!condition() && Time.realtimeSinceStartup < deadline)
            yield return null;
    }

    static IEnumerator WaitFrames(int count)
    {
        for (int i = 0; i < count; i++)
            yield return null;
    }

    void CreateManager()
    {
        _go = new GameObject("TestNetworkManager");
        _go.SetActive(false);
        var transport = _go.AddComponent<LocalTransport>();
        _manager = _go.AddComponent<NetworkManager>();
        _manager.startServerFlags = StartFlags.None;
        _manager.startClientFlags = StartFlags.None;
        _rules = ScriptableObject.CreateInstance<NetworkRules>();
        _manager.SetNetworkRules(_rules);
        _prefabs = ScriptableObject.CreateInstance<NetworkPrefabs>();
        _prefabs.autoGenerate = false;
        _manager.SetPrefabProvider(_prefabs);
        _manager.transport = transport;
        _go.SetActive(true);
    }

    IEnumerator StartHost()
    {
        _manager.StartHost();
        yield return WaitUntil(() => _manager.isServer && _manager.isClient && _manager.isLocalPlayerReady);
        Assert.That(_manager.isLocalPlayerReady, Is.True, "host did not start");
    }

    IEnumerator LoadScene(bool isPublic)
    {
        var buildIndex = SceneUtility.GetBuildIndexByScenePath(ScenePath);
        Assert.That(buildIndex, Is.GreaterThanOrEqualTo(0), "test scene missing from build settings");

        var load = _manager.sceneModule.LoadSceneAsync(SceneName, new PurrSceneSettings
        {
            mode = LoadSceneMode.Additive,
            physicsMode = LocalPhysicsMode.None,
            isPublic = isPublic
        });
        Assert.That(load, Is.Not.Null);

        yield return WaitUntil(() => load.isDone && _manager.sceneModule.IsSceneLoaded(buildIndex));
        Assert.That(_manager.sceneModule.TryGetScene(buildIndex, out _sceneId), Is.True, "scene not registered");
        yield return WaitFrames(10);
    }

    [UnityTest]
    public IEnumerator PrivateToPublic_AddsTheHostOnce()
    {
        CreateManager();
        yield return StartHost();
        yield return LoadScene(false);

        var scenePlayers = _manager.GetModule<ScenePlayersModule>(true);
        var host = _manager.localPlayer;
        Assert.That(scenePlayers.IsPlayerInScene(host, _sceneId), Is.False, "host is in the private scene already");

        int joins = 0;
        scenePlayers.onPlayerJoinedScene += (_, scene, _) =>
        {
            if (scene == _sceneId)
                joins++;
        };

        _manager.sceneModule.UpdateSceneVisibility(_sceneId, true);
        yield return WaitFrames(10);

        Assert.That(scenePlayers.IsPlayerInScene(host, _sceneId), Is.True, "host was not added");
        Assert.That(scenePlayers.IsPlayerLoadedInScene(host, _sceneId), Is.True, "host was never marked as loaded");

        _manager.sceneModule.UpdateSceneVisibility(_sceneId, false);
        yield return WaitFrames(10);
        Assert.That(scenePlayers.IsPlayerInScene(host, _sceneId), Is.True, "host left a scene that was made private");

        _manager.sceneModule.UpdateSceneVisibility(_sceneId, true);
        yield return WaitFrames(10);
        Assert.That(joins, Is.EqualTo(1), "host did not join the scene exactly once");
    }

    [UnityTest]
    public IEnumerator PlayerWhoJoinsLater_GetsTheSceneOnlyIfItIsPublicNow([Values(true, false)] bool isPublicNow)
    {
        CreateManager();
        _manager.StartServer();
        yield return WaitUntil(() => _manager.isServer);
        yield return LoadScene(!isPublicNow);

        _manager.sceneModule.UpdateSceneVisibility(_sceneId, isPublicNow);

        _manager.StartClient();
        yield return WaitUntil(() => _manager.isClient && _manager.isLocalPlayerReady);
        Assert.That(_manager.isLocalPlayerReady, Is.True, "client did not start");
        yield return WaitFrames(20);

        var scenePlayers = _manager.GetModule<ScenePlayersModule>(true);
        Assert.That(scenePlayers.IsPlayerInScene(_manager.localPlayer, _sceneId), Is.EqualTo(isPublicNow));
    }

    [UnityTest]
    public IEnumerator Client_IsToldThatOnlyTheServerMayChangeIt()
    {
        CreateManager();
        yield return StartHost();
        yield return LoadScene(true);

        var clientScenes = _manager.GetModule<ScenesModule>(false);

        LogAssert.Expect(LogType.Error, new Regex("can only be called on the server"));
        clientScenes.UpdateSceneVisibility(_sceneId, false);

        Assert.That(_manager.sceneModule.TryGetSceneState(_sceneId, out var state), Is.True);
        Assert.That(state.settings.isPublic, Is.True, "a client changed the server's scene");
    }
}
