using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using PurrNet;
using PurrNet.Transports;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

public class UnresolvedNetworkPrefabWarningTests
{
    const string PREFAB_NAME = "BundledMonster";
    const string COPIED_PREFAB_NAME = "BundledLightFixture";
    const string SCENE_PREFAB_NAME = "BundledSceneFixture";
    const string UNREGISTERED_PREFAB_NAME = "UnregisteredLightFixture";

    readonly List<Object> _created = new();
    NetworkManager _manager;

    [SetUp]
    public void SetUp()
    {
        var go = new GameObject("TestNetworkManager");
        go.SetActive(false);
        _manager = go.AddComponent<NetworkManager>();
        _manager.SetNetworkRules(ScriptableObject.CreateInstance<NetworkRules>());
        go.SetActive(true);
        _created.Add(go);

        var provider = ScriptableObject.CreateInstance<NetworkPrefabs>();
        provider.autoGenerate = false;
        _created.Add(provider);
        _manager.SetPrefabProvider(provider);
    }

    [UnityTearDown]
    public IEnumerator TearDown()
    {
        if (_manager && _manager.serverState != ConnectionState.Disconnected)
        {
            _manager.StopServer();
            for (int i = 0; i < 10; i++)
                yield return null;
        }

        for (int i = 0; i < _created.Count; i++)
        {
            if (_created[i])
                Object.DestroyImmediate(_created[i]);
        }

        _created.Clear();
    }

    GameObject CreateNetworkedPrefab(string name)
    {
        var go = new GameObject(name);
        go.SetActive(false);
        go.AddComponent<NetworkIdentity>();
        _created.Add(go);
        return go;
    }

    [Test]
    public void InstantiatingUnregisteredNetworkedPrefabWarns()
    {
        var registered = CreateNetworkedPrefab(PREFAB_NAME);
        _manager.prefabProvider.AddRuntimePrefab("registered", registered);

        var bundleDuplicate = CreateNetworkedPrefab(PREFAB_NAME);

        LogAssert.Expect(LogType.Warning, new Regex(PREFAB_NAME));

        var instance = (GameObject)UnityProxy.Instantiate((Object)bundleDuplicate);
        _created.Add(instance);

        Assert.That(instance, Is.Not.Null);
    }

    GameObject CreatePrefabWithIdentityOnChild(string name)
    {
        var go = new GameObject(name);
        go.SetActive(false);
        var child = new GameObject("Child");
        child.transform.SetParent(go.transform);
        child.AddComponent<NetworkIdentity>();
        _created.Add(go);
        return go;
    }

    [Test]
    public void CopyOfRegisteredPrefabWarnsThatItMayBeADifferentCopy()
    {
        _manager.prefabProvider.AddRuntimePrefab("registered", CreatePrefabWithIdentityOnChild(COPIED_PREFAB_NAME));
        var bundleDuplicate = CreatePrefabWithIdentityOnChild(COPIED_PREFAB_NAME);

        LogAssert.Expect(LogType.Warning, RegisteredNameWarning(COPIED_PREFAB_NAME));

        _created.Add(UnityProxy.Instantiate((Object)bundleDuplicate));
        LogAssert.NoUnexpectedReceived();
    }

    static Regex RegisteredNameWarning(string name) =>
        new Regex($"`{name}`.*a prefab with this name is registered[\\s\\S]*may be a different copy");

    [UnityTest]
    public IEnumerator CopyOfPrefabRegisteredOnlyInSceneWarnsThatItMayBeADifferentCopy()
    {
        var registered = CreatePrefabWithIdentityOnChild(SCENE_PREFAB_NAME);
        var sceneProvider = ScriptableObject.CreateInstance<NetworkPrefabs>();
        sceneProvider.autoGenerate = false;
        sceneProvider.AddRuntimePrefab("registered-in-scene", registered);
        _created.Add(sceneProvider);

        var registry = new GameObject("ScenePrefabs");
        registry.SetActive(false);
        _created.Add(registry);
        typeof(NetworkScenePrefabs).GetField("_networkPrefabs", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(registry.AddComponent<NetworkScenePrefabs>(), sceneProvider);
        registry.SetActive(true);

        _manager.transport = _manager.gameObject.AddComponent<LocalTransport>();
        _manager.StartServer();
        var deadline = Time.realtimeSinceStartup + 10f;
        while (_manager.serverState != ConnectionState.Connected && Time.realtimeSinceStartup < deadline)
            yield return null;

        Assert.That(_manager.prefabResolver.TryGetPrefabData(registered, out var data), Is.True,
            "the scene registry isn't resolved");
        Assert.That(data.prefabId.scope.HasValue, Is.True);

        var bundleDuplicate = CreatePrefabWithIdentityOnChild(SCENE_PREFAB_NAME);
        LogAssert.Expect(LogType.Warning, RegisteredNameWarning(SCENE_PREFAB_NAME));

        _created.Add(UnityProxy.Instantiate((Object)bundleDuplicate));
        LogAssert.NoUnexpectedReceived();
    }

    [Test]
    public void PrefabMissingFromRegistryWarnsThatItIsNotRegistered()
    {
        _manager.prefabProvider.AddRuntimePrefab("registered", CreateNetworkedPrefab(PREFAB_NAME));
        var unregistered = CreatePrefabWithIdentityOnChild(UNREGISTERED_PREFAB_NAME);

        LogAssert.Expect(LogType.Warning, new Regex($"`{UNREGISTERED_PREFAB_NAME}`.*isn't a registered network prefab[\\s\\S]*may be a different copy"));

        _created.Add(UnityProxy.Instantiate((Object)unregistered));
        LogAssert.NoUnexpectedReceived();
    }

    [Test]
    public void InstantiatingNonNetworkedObjectStaysSilent()
    {
        var plain = new GameObject("PlainObject");
        plain.SetActive(false);
        _created.Add(plain);

        var instance = (GameObject)UnityProxy.Instantiate((Object)plain);
        _created.Add(instance);

        Assert.That(instance, Is.Not.Null);
        LogAssert.NoUnexpectedReceived();
    }

}
