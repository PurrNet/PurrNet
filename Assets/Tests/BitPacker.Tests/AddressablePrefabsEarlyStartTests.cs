#if UNITY_EDITOR && ADDRESSABLES_PURRNET_SUPPORT
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PurrNet;
using PurrNet.Modules;
using PurrNet.Transports;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.AddressableAssets.ResourceLocators;
using UnityEngine.ResourceManagement.ResourceLocations;
using UnityEngine.ResourceManagement.ResourceProviders;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

/// <summary>
/// Going online before the addressable preload is done must not lose the addressable prefabs.
/// </summary>
public class AddressablePrefabsEarlyStartTests
{
    const string GUID_A = "0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a";
    const string GUID_B = "0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b";

    /// <summary>Loads of the test GUIDs stay pending until the test completes them.</summary>
    sealed class HeldProvider : ResourceProviderBase
    {
        public readonly List<ProvideHandle> pending = new();

        public HeldProvider() => m_ProviderId = nameof(HeldProvider) + Guid.NewGuid();

        public override void Provide(ProvideHandle provideHandle) => pending.Add(provideHandle);

        public bool IsPending(string guid) => pending.Exists(h => h.Location.InternalId == guid);
    }

    readonly List<Object> _created = new();
    readonly Dictionary<string, GameObject> _prefabs = new();
    HeldProvider _provider;
    ResourceLocationMap _locator;
    NetworkManager _manager;
    NetworkManager _client;
    NetworkManager _previousMain;
    Scene _scene;
    Scene _previousActiveScene;
    NetworkPrefabs _regular;
    GameObject _regularPrefab;
    AddressableNetworkPrefabs _addressables;
    float _now;

    [UnitySetUp]
    public IEnumerator SetUp()
    {
        yield return Addressables.InitializeAsync();

        _now = 0f;
        _provider = new HeldProvider();
        Addressables.ResourceManager.ResourceProviders.Add(_provider);
        _locator = new ResourceLocationMap(nameof(AddressablePrefabsEarlyStartTests));

        foreach (var guid in new[] { GUID_A, GUID_B })
        {
            _locator.Add(guid, new ResourceLocationBase(guid, guid, _provider.ProviderId, typeof(GameObject)));
            _prefabs[guid] = CreatePrefab(guid);
        }

        Addressables.AddResourceLocator(_locator);
    }

    [UnityTearDown]
    public IEnumerator TearDown()
    {
        CompleteLoad(GUID_A);
        CompleteLoad(GUID_B);

        if (_client)
            _client.StopClient();
        if (_manager)
            _manager.StopServer();
        yield return Frames(10);

        for (int i = _created.Count - 1; i >= 0; i--)
        {
            if (_created[i])
                Object.DestroyImmediate(_created[i]);
        }

        _created.Clear();
        _prefabs.Clear();
        Addressables.RemoveResourceLocator(_locator);
        Addressables.ResourceManager.ResourceProviders.Remove(_provider);
        _regular = null;

        _manager = null;
        _client = null;

        if (_scene.IsValid() && _scene.isLoaded)
        {
            SetMain(_previousMain);
            SceneManager.SetActiveScene(_previousActiveScene);
            yield return SceneManager.UnloadSceneAsync(_scene);
        }

        _scene = default;
    }

    GameObject CreatePrefab(string name)
    {
        var prefab = new GameObject(name);
        prefab.AddComponent<NetworkIdentity>();
        Object.DontDestroyOnLoad(prefab);
        _created.Add(prefab);
        return prefab;
    }

    void CompleteLoad(string guid)
    {
        for (int i = _provider.pending.Count - 1; i >= 0; i--)
        {
            var handle = _provider.pending[i];
            if (handle.Location.InternalId != guid)
                continue;

            _provider.pending.RemoveAt(i);
            handle.Complete(_prefabs[guid], true, null);
        }
    }

    static IEnumerator Frames(int count)
    {
        for (int i = 0; i < count; i++)
            yield return null;
    }

    bool IsLoaded(string guid) => _addressables.TryGetPrefabDataByGuid(guid, out var data) && data.prefab;

    static void SetField(object target, string name, object value)
    {
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(target, value);
    }

    static void SetMain(NetworkManager manager)
    {
        typeof(NetworkManager).GetProperty(nameof(NetworkManager.main), BindingFlags.Public | BindingFlags.Static)!
            .GetSetMethod(true).Invoke(null, new object[] { manager });
    }

    AddressableNetworkPrefabs CreateAddressables(bool preload)
    {
        var addressables = ScriptableObject.CreateInstance<AddressableNetworkPrefabs>();
        _created.Add(addressables);
        addressables.preloadAtStartup = preload;
        addressables.AddEntry(new AssetReferenceGameObject(GUID_A));
        addressables.AddEntry(new AssetReferenceGameObject(GUID_B));
        addressables.Refresh();
        return addressables;
    }

    T CreateInactiveManager<T>(AddressableNetworkPrefabs addressables, out NetworkManager manager)
        where T : GenericTransport
    {
        var rules = ScriptableObject.CreateInstance<NetworkRules>();
        _created.Add(rules);

        var go = new GameObject("TestNetworkManager");
        _created.Add(go);
        go.SetActive(false);
        var transport = go.AddComponent<T>();
        manager = go.AddComponent<NetworkManager>();
        manager.startServerFlags = StartFlags.None;
        manager.startClientFlags = StartFlags.None;
        manager.cookieScope = CookieScope.LiveWithConnection;
        manager.SetNetworkRules(rules);
        SetField(manager, "_addressableNetworkPrefabs", addressables);
        manager.transport = transport;
        return transport;
    }

    /// <summary>Returns right after the manager's Awake, before its Start.</summary>
    void CreateManager(bool preload, bool withRegularPrefabs)
    {
        _addressables = CreateAddressables(preload);
        CreateInactiveManager<LocalTransport>(_addressables, out _manager);

        if (withRegularPrefabs)
        {
            _regular = ScriptableObject.CreateInstance<NetworkPrefabs>();
            _regular.autoGenerate = false;
            _created.Add(_regular);
            _regularPrefab = CreatePrefab("Regular");
            _regular.AddRuntimePrefab("regular", _regularPrefab);
            SetField(_manager, "_networkPrefabs", _regular);
        }

        _manager.gameObject.SetActive(true);
        _manager.addressableUsage.clock = () => _now;
    }

    IEnumerator StartServer()
    {
        if (_manager.serverState == ConnectionState.Disconnected)
            _manager.StartServer();

        var deadline = Time.realtimeSinceStartup + 5f;
        while (!_manager.isServer && Time.realtimeSinceStartup < deadline)
            yield return null;

        Assert.That(_manager.isServer, Is.True, "server did not start");
    }

    int NetworkIdOf(string guid)
    {
        Assert.That(_manager.prefabProvider, Is.InstanceOf<CompositePrefabProvider>());
        Assert.That(((CompositePrefabProvider)_manager.prefabProvider)
            .TryGetPrefabDataByPersistentId(guid, out var data), Is.True, $"{guid} is not registered");
        return (int)data.prefabId;
    }

    void AssertSpawns(string guid)
    {
        var instance = _manager.SpawnAddressableByGuid(guid);
        Assert.That(instance, Is.Not.Null);
        _created.Add(instance);

        var identity = instance.GetComponent<NetworkIdentity>();
        Assert.That(identity.isSpawned, Is.True);
        Assert.That((int)identity.prefabId, Is.EqualTo(NetworkIdOf(guid)));
    }

    [UnityTest]
    public IEnumerator ServerStartedBeforeManagerStart_KeepsAddressablePrefabs([Values] bool preload,
        [Values] bool withRegularPrefabs)
    {
        CreateManager(preload, withRegularPrefabs);
        yield return StartServer();
        yield return Frames(3);

        if (!preload)
            _manager.LoadAddressablePrefabAsync(GUID_A);

        CompleteLoad(GUID_A);
        yield return Frames(3);
        CompleteLoad(GUID_B);
        yield return Frames(3);

        Assert.That(NetworkIdOf(GUID_A), Is.EqualTo(withRegularPrefabs ? 1 : 0));
        AssertSpawns(GUID_A);
        LogAssert.NoUnexpectedReceived();
    }

    [UnityTest]
    public IEnumerator ServerStartedWhilePreloading_KeepsAddressablePrefabs([Values] bool withRegularPrefabs)
    {
        CreateManager(true, withRegularPrefabs);
        yield return Frames(3);
        Assert.That(_provider.IsPending(GUID_A), Is.True, "the preload is not running");

        yield return StartServer();
        int id = NetworkIdOf(GUID_A);
        Assert.That(id, Is.EqualTo(withRegularPrefabs ? 1 : 0));

        CompleteLoad(GUID_A);
        yield return Frames(3);
        AssertSpawns(GUID_A);
        CompleteLoad(GUID_B);
        yield return Frames(3);

        Assert.That(_addressables.isLoaded, Is.True);
        Assert.That(NetworkIdOf(GUID_A), Is.EqualTo(id), "the id moved while online");
        AssertSpawns(GUID_B);
        LogAssert.NoUnexpectedReceived();
    }

    [UnityTest]
    public IEnumerator SpawnStartedBeforeManagerStart_SurvivesThePreload()
    {
        CreateManager(true, false);
        _manager.StartServer();
        var spawn = _manager.SpawnAddressableByGuidAsync(GUID_A);
        yield return StartServer();
        yield return Frames(3);

        CompleteLoad(GUID_A);
        yield return WaitUntil(() => spawn.IsCompleted, "the spawn did not finish");
        Assert.That(spawn.Result, Is.Not.Null, "the preload dropped the spawn's load");
        _created.Add(spawn.Result);
        Assert.That(spawn.Result.GetComponent<NetworkIdentity>().isSpawned, Is.True);

        yield return Frames(3);
        CompleteLoad(GUID_B);
        yield return WaitUntil(() => _addressables.isLoaded, "the preload did not finish");
        Assert.That(IsLoaded(GUID_A), Is.True);
        Assert.That(IsLoaded(GUID_B), Is.True);
        LogAssert.NoUnexpectedReceived();
    }

    static IEnumerator WaitUntil(Func<bool> condition, string message)
    {
        var deadline = Time.realtimeSinceStartup + 5f;
        while (!condition() && Time.realtimeSinceStartup < deadline)
            yield return null;
        Assert.That(condition(), Is.True, message);
    }

    bool ClientHasSpawned(int prefabId)
    {
#if UNITY_6000_4_OR_NEWER
        foreach (var identity in Object.FindObjectsByType<NetworkIdentity>(FindObjectsInactive.Include))
#else
        foreach (var identity in Object.FindObjectsByType<NetworkIdentity>(FindObjectsInactive.Include, FindObjectsSortMode.None))
#endif
        {
            if (identity.isSpawned && identity.networkManager == _client && identity.prefabId == prefabId)
                return true;
        }

        return false;
    }

    [UnityTest]
    public IEnumerator ClientJoiningWhilePreloading_ReceivesAddressableSpawns()
    {
        _previousMain = NetworkManager.main;
        _previousActiveScene = SceneManager.GetActiveScene();
        _scene = SceneManager.CreateScene(nameof(AddressablePrefabsEarlyStartTests));
        SceneManager.SetActiveScene(_scene);

        var clientPrefabs = CreateAddressables(true);
        _addressables = CreateAddressables(false);
        var clientTransport = CreateInactiveManager<PairedTestTransport>(clientPrefabs, out _client);
        var serverTransport = CreateInactiveManager<PairedTestTransport>(_addressables, out _manager);
        clientTransport.peer = serverTransport;
        serverTransport.peer = clientTransport;

        SetMain(null);
        _client.gameObject.SetActive(true);
        SetMain(null);
        _manager.gameObject.SetActive(true);
        yield return Frames(3);
        Assert.That(_provider.IsPending(GUID_A), Is.True, "the client's preload is not running");

        yield return StartServer();
        _client.StartClient();
        yield return WaitUntil(() => _client.isLocalPlayerReady, "the client did not join");

        // The preload is still waiting for A, so the client has to load B because the server spawned it.
        _manager.LoadAddressablePrefabAsync(GUID_B);
        yield return Frames(3);
        CompleteLoad(GUID_B);
        yield return Frames(3);
        Assert.That(clientPrefabs.TryGetPrefabDataByGuid(GUID_B, out var clientB) && clientB.prefab, Is.False);
        AssertSpawns(GUID_B);
        yield return WaitUntil(() => ClientHasSpawned(NetworkIdOf(GUID_B)), "the client did not spawn B");
        Assert.That(clientPrefabs.isLoaded, Is.False, "the preload ended too early for this test");

        CompleteLoad(GUID_A);
        yield return WaitUntil(() => clientPrefabs.isLoaded, "the client's preload did not finish");
        var spawn = _manager.SpawnAddressableByGuidAsync(GUID_A);
        yield return WaitUntil(() => spawn.IsCompleted, "the server did not load A");
        Assert.That(spawn.Result, Is.Not.Null);
        _created.Add(spawn.Result);
        yield return WaitUntil(() => ClientHasSpawned(NetworkIdOf(GUID_A)), "the client did not spawn A");
        LogAssert.NoUnexpectedReceived();
    }

    [UnityTest]
    public IEnumerator SlowPreload_KeepsWhatItAlreadyLoaded()
    {
        CreateManager(true, false);
        yield return Frames(3);

        CompleteLoad(GUID_A);
        yield return Frames(3);
        Assert.That(IsLoaded(GUID_A), Is.True);
        Assert.That(_provider.IsPending(GUID_B), Is.True, "the preload is not running");

        _now += 100f;
        yield return Frames(3);
        Assert.That(IsLoaded(GUID_A), Is.True, "released while the preload was still running");

        CompleteLoad(GUID_B);
        yield return Frames(3);
        _now += 100f;
        yield return Frames(3);
        Assert.That(IsLoaded(GUID_A), Is.True);
        Assert.That(IsLoaded(GUID_B), Is.True);
    }

    [UnityTest]
    public IEnumerator PrefabAddedToNetworkPrefabsWhilePreloading_IsRegistered()
    {
        CreateManager(true, true);
        yield return Frames(3);
        Assert.That(_provider.IsPending(GUID_A), Is.True, "the preload is not running");

        var late = CreatePrefab("Late");
        _regular.AddRuntimePrefab("late", late);

        CompleteLoad(GUID_A);
        yield return Frames(3);
        CompleteLoad(GUID_B);
        yield return Frames(3);
        yield return StartServer();

        Assert.That(_manager.prefabProvider.TryGetPrefabData(late, out var data), Is.True);
        Assert.That((int)data.prefabId, Is.EqualTo(1));
        Assert.That(NetworkIdOf(GUID_A), Is.EqualTo(2));
        LogAssert.NoUnexpectedReceived();
    }
}
#endif
