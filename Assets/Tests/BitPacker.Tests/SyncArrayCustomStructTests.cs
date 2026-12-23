using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PurrNet;
using PurrNet.Modules;
using PurrNet.Packing;
using PurrNet.Transports;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

public struct SyncArrayTestItem : IPackedAuto
{
    public int id;
    public int quantity;
}

public class SyncArrayTestInventory : NetworkIdentity
{
    public SyncArray<SyncArrayTestItem> items = new SyncArray<SyncArrayTestItem>(10, true);

    protected override void OnEarlySpawn() => gameObject.SetActive(true);
}

/// <summary>
/// A SyncArray of a user struct sends its initial state as a T[]; that array type must be registered.
/// </summary>
public class SyncArrayCustomStructTests
{
    const float Timeout = 10f;

    static readonly FieldInfo DefaultSpawnRulesField =
        typeof(NetworkRules).GetField("_defaultSpawnRules", BindingFlags.Instance | BindingFlags.NonPublic);

    readonly List<Object> _created = new List<Object>();
    NetworkManager _server;
    NetworkManager _client;
    GameObject _prefab;
    NetworkManager _previousMain;
    bool _capturedMain;
    Scene _scene;
    Scene _previousActiveScene;

    [Test]
    public void ArrayOfTheStructIsRegistered()
    {
        NetworkManager.CallAllRegisters();
        using var packer = BitPackerPool.Get();
        var written = new[] { new SyncArrayTestItem { id = 7, quantity = 2 } };
        Assert.DoesNotThrow(() => Packer<SyncArrayTestItem[]>.Write(packer, written));

        packer.ResetPositionAndMode(true);
        SyncArrayTestItem[] read = null;
        Packer<SyncArrayTestItem[]>.Read(packer, ref read);
        Assert.That(read, Is.EqualTo(written));
    }

    [UnityTearDown]
    public IEnumerator TearDown()
    {
        if (_client)
            _client.StopClient();
        if (_server)
            _server.StopServer();
        for (int i = 0; i < 5; i++)
            yield return null;

#if UNITY_6000_4_OR_NEWER
        foreach (var identity in Object.FindObjectsByType<SyncArrayTestInventory>(FindObjectsInactive.Include))
#else
        foreach (var identity in Object.FindObjectsByType<SyncArrayTestInventory>(FindObjectsInactive.Include, FindObjectsSortMode.None))
#endif
        {
            if (identity)
                Object.DestroyImmediate(identity.gameObject);
        }

        for (int i = _created.Count - 1; i >= 0; i--)
        {
            if (_created[i])
                Object.DestroyImmediate(_created[i]);
        }

        _created.Clear();
        if (_capturedMain)
        {
            ClearMainInstance();
            NetworkManager.SetMainInstance(_previousMain);
        }
        _previousMain = null;
        _capturedMain = false;

        if (_previousActiveScene.IsValid() && _previousActiveScene.isLoaded)
            SceneManager.SetActiveScene(_previousActiveScene);
        _previousActiveScene = default;
        if (_scene.IsValid() && _scene.isLoaded)
            yield return SceneManager.UnloadSceneAsync(_scene);
        _scene = default;
        _server = null;
        _client = null;
        _prefab = null;
    }

    [UnityTest]
    public IEnumerator SpawnedInventorySyncsItsInitialItems()
    {
        yield return StartServerAndClient();

        var go = Object.Instantiate(_prefab);
        var inventory = go.GetComponent<SyncArrayTestInventory>();
        Assert.That(inventory.isSpawned, Is.False, "the inventory spawned before its items were set");
        inventory.items[3] = new SyncArrayTestItem { id = 7, quantity = 2 };
        _server.Spawn(go);

        yield return WaitUntil(() => ClientCopy() != null && ClientCopy().items[3].id == 7);

        var copy = ClientCopy();
        Assert.That(copy, Is.Not.Null, "the client never spawned the inventory");
        Assert.That(copy.items.Length, Is.EqualTo(10));
        Assert.That(copy.items[3].id, Is.EqualTo(7), "the client never got the initial items");
        Assert.That(copy.items[3].quantity, Is.EqualTo(2));
    }

    SyncArrayTestInventory ClientCopy()
    {
#if UNITY_6000_4_OR_NEWER
        foreach (var identity in Object.FindObjectsByType<SyncArrayTestInventory>(FindObjectsInactive.Include))
#else
        foreach (var identity in Object.FindObjectsByType<SyncArrayTestInventory>(FindObjectsInactive.Include, FindObjectsSortMode.None))
#endif
        {
            if (identity.gameObject != _prefab && identity.isSpawned && identity.networkManager == _client)
                return identity;
        }

        return null;
    }

    IEnumerator StartServerAndClient()
    {
        _previousMain = NetworkManager.main;
        _capturedMain = true;
        _previousActiveScene = SceneManager.GetActiveScene();
        _scene = SceneManager.CreateScene("SyncArrayCustomStructTestScene");
        SceneManager.SetActiveScene(_scene);

        _prefab = new GameObject("SyncArrayTestInventoryPrefab");
        _prefab.SetActive(false);
        Object.DontDestroyOnLoad(_prefab);
        _prefab.AddComponent<SyncArrayTestInventory>();
        _created.Add(_prefab);

        var clientTransport = CreateManager("SyncArrayClient", out _client);
        var serverTransport = CreateManager("SyncArrayServer", out _server);
        serverTransport.peer = clientTransport;
        clientTransport.peer = serverTransport;

        ClearMainInstance();
        _client.gameObject.SetActive(true);
        ClearMainInstance();
        _server.gameObject.SetActive(true);
        NetworkManager.SetMainInstance(_server);

        _server.StartServer();
        yield return WaitUntil(() => _server.serverState == ConnectionState.Connected);
        _client.StartClient();
        yield return WaitUntil(() => _client.isLocalPlayerReady && _server.players.Count == 1);
        Assert.That(_client.isLocalPlayerReady, Is.True, "the client did not join");
    }

    static void ClearMainInstance() =>
        typeof(NetworkManager).GetProperty(nameof(NetworkManager.main), BindingFlags.Public | BindingFlags.Static)!
            .GetSetMethod(true).Invoke(null, new object[] { null });

    PairedTestTransport CreateManager(string name, out NetworkManager manager)
    {
        var go = new GameObject(name);
        go.SetActive(false);
        _created.Add(go);

        var transport = go.AddComponent<PairedTestTransport>();
        manager = go.AddComponent<NetworkManager>();
        manager.startServerFlags = StartFlags.None;
        manager.startClientFlags = StartFlags.None;
        manager.cookieScope = CookieScope.LiveWithConnection;

        var rules = ScriptableObject.CreateInstance<NetworkRules>();
        _created.Add(rules);
        var spawnRules = (SpawnRules)DefaultSpawnRulesField.GetValue(rules);
        spawnRules.autoSpawnOnInstantiate = false;
        DefaultSpawnRulesField.SetValue(rules, spawnRules);
        manager.SetNetworkRules(rules);

        var provider = ScriptableObject.CreateInstance<NetworkPrefabs>();
        provider.autoGenerate = false;
        _created.Add(provider);
        manager.SetPrefabProvider(provider);
        provider.AddRuntimePrefab("sync-array-test", _prefab);

        manager.transport = transport;
        return transport;
    }

    static IEnumerator WaitUntil(System.Func<bool> condition)
    {
        var deadline = Time.realtimeSinceStartup + Timeout;
        while (!condition() && Time.realtimeSinceStartup < deadline)
            yield return null;
    }
}
