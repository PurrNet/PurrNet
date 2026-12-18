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

public class BufferedNameTestPlayer : NetworkIdentity
{
    public const string ServerName = "Server Player";
    public static readonly Dictionary<NetworkManager, string> namesByManager = new Dictionary<NetworkManager, string>();

    public string displayName = "USERNAME";

    protected override void OnEarlySpawn() => gameObject.SetActive(true);

    void Start()
    {
        if (isServer && !owner.HasValue)
            SetName(ServerName);
        else if (!isServer && isOwner)
        {
            displayName = namesByManager[networkManager];
            SetName(displayName);
        }
    }

    [ObserversRpc(bufferLast: true, requireServer: false)]
    void SetName(string value) => displayName = value;
}

/// <summary>
/// A server and two clients in one process. Each player object's owner sends its name in Start with a
/// buffered ObserversRpc; a client that joins later must read every name sent before it joined.
/// </summary>
public class BufferedStringRpcLateJoinTests
{
    const float Timeout = 10f;

    readonly List<Object> _created = new List<Object>();
    NetworkManager _server;
    NetworkManager _first;
    NetworkManager _late;
    GameObject _prefab;
    NetworkManager _previousMain;
    Scene _scene;
    Scene _previousActiveScene;
    readonly List<PlayerID> _pendingPlayers = new List<PlayerID>();

    [UnityTearDown]
    public IEnumerator TearDown()
    {
        if (_late)
            _late.StopClient();
        if (_first)
            _first.StopClient();
        if (_server)
        {
            _server.onPlayerJoined -= SpawnPlayer;
            _server.StopServer();
        }
        for (int i = 0; i < 5; i++)
            yield return null;

#if UNITY_6000_4_OR_NEWER
        foreach (var identity in Object.FindObjectsByType<BufferedNameTestPlayer>(FindObjectsInactive.Include))
#else
        foreach (var identity in Object.FindObjectsByType<BufferedNameTestPlayer>(FindObjectsInactive.Include, FindObjectsSortMode.None))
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
        _pendingPlayers.Clear();
        ClearMainInstance();
        NetworkManager.SetMainInstance(_previousMain);
        _previousMain = null;

        if (_previousActiveScene.IsValid() && _previousActiveScene.isLoaded)
            SceneManager.SetActiveScene(_previousActiveScene);
        _previousActiveScene = default;
        if (_scene.IsValid() && _scene.isLoaded)
            yield return SceneManager.UnloadSceneAsync(_scene);
        _scene = default;
        BufferedNameTestPlayer.namesByManager.Clear();
        _server = null;
        _first = null;
        _late = null;
        _prefab = null;
    }

    [UnityTest]
    public IEnumerator LateJoinerReadsEveryBufferedName()
    {
        yield return StartServerAndFirstClient();

        var serverObject = Object.Instantiate(_prefab);
        _server.Spawn(serverObject);

        _first.StartClient();
        yield return WaitUntil(() => _first.isLocalPlayerReady && _server.players.Count == 1);
        Assert.That(_first.isLocalPlayerReady, Is.True, "the first client did not join");
        SpawnPendingPlayers();
        yield return WaitUntil(() => NamesSeenBy(_server).Contains("Anderp") && NamesSeenBy(_first).Count == 2);
        Assert.That(NamesSeenBy(_first), Is.EquivalentTo(new[] { BufferedNameTestPlayer.ServerName, "Anderp" }),
            "the first client did not get the names before the second joined");
        yield return Ticks(_server, 5);

        _late.StartClient();
        yield return WaitUntil(() => _late.isLocalPlayerReady && _server.players.Count == 2);
        Assert.That(_late.isLocalPlayerReady, Is.True, "the late client did not join");
        SpawnPendingPlayers();
        yield return WaitUntil(() => CopiesOn(_late).Count == 3 &&
                                     !NamesSeenBy(_late).Contains("USERNAME"));

        Assert.That(CopiesOn(_late).Count, Is.EqualTo(3), "the late client did not spawn every object");
        Assert.That(NamesSeenBy(_late), Is.EquivalentTo(new[] { BufferedNameTestPlayer.ServerName, "Anderp", "Newcomer" }),
            "the late client did not read every buffered name");
        yield return WaitUntil(() => NamesSeenBy(_first).Contains("Newcomer"));
        Assert.That(NamesSeenBy(_first), Is.EquivalentTo(new[] { BufferedNameTestPlayer.ServerName, "Anderp", "Newcomer" }),
            "the first client did not get the late client's name");
    }

    // Spawned once the client is ready: until then its own hierarchy would try to spawn the instance too.
    void SpawnPlayer(PlayerID player, bool isReconnect, bool asServer)
    {
        if (asServer)
            _pendingPlayers.Add(player);
    }

    void SpawnPendingPlayers()
    {
        foreach (var player in _pendingPlayers)
        {
            var go = Object.Instantiate(_prefab);
            _server.Spawn(go);
            go.GetComponent<NetworkIdentity>().GiveOwnership(player);
        }

        _pendingPlayers.Clear();
    }

    List<BufferedNameTestPlayer> CopiesOn(NetworkManager manager)
    {
        var copies = new List<BufferedNameTestPlayer>();
#if UNITY_6000_4_OR_NEWER
        foreach (var identity in Object.FindObjectsByType<BufferedNameTestPlayer>(FindObjectsInactive.Include))
#else
        foreach (var identity in Object.FindObjectsByType<BufferedNameTestPlayer>(FindObjectsInactive.Include, FindObjectsSortMode.None))
#endif
        {
            if (identity.gameObject != _prefab && identity.isSpawned && identity.networkManager == manager)
                copies.Add(identity);
        }

        return copies;
    }

    List<string> NamesSeenBy(NetworkManager manager)
    {
        var names = new List<string>();
        foreach (var copy in CopiesOn(manager))
            names.Add(copy.displayName);
        return names;
    }

    IEnumerator StartServerAndFirstClient()
    {
        _previousMain = NetworkManager.main;
        _previousActiveScene = SceneManager.GetActiveScene();
        _scene = SceneManager.CreateScene("BufferedNameTestScene");
        SceneManager.SetActiveScene(_scene);

        _prefab =new GameObject("BufferedNameTestPrefab");
        _prefab.SetActive(false);
        Object.DontDestroyOnLoad(_prefab);
        _prefab.AddComponent<BufferedNameTestPlayer>();
        _created.Add(_prefab);

        var firstTransport = CreateManager("BufferedNameFirst", out _first);
        var lateTransport = CreateManager("BufferedNameLate", out _late);
        var serverTransport = CreateManager("BufferedNameServer", out _server);
        var secondServerTransport = _server.gameObject.AddComponent<PairedTestTransport>();
        serverTransport.peer = firstTransport;
        firstTransport.peer = serverTransport;
        secondServerTransport.peer = lateTransport;
        lateTransport.peer = secondServerTransport;

        var composite = _server.gameObject.AddComponent<CompositeTransport>();
        typeof(CompositeTransport).GetField("_transports", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(composite, new GenericTransport[] { serverTransport, secondServerTransport });
        _server.transport = composite;

        BufferedNameTestPlayer.namesByManager[_first] = "Anderp";
        BufferedNameTestPlayer.namesByManager[_late] = "Newcomer";

        ClearMainInstance();
        _first.gameObject.SetActive(true);
        ClearMainInstance();
        _late.gameObject.SetActive(true);
        ClearMainInstance();
        _server.gameObject.SetActive(true);
        NetworkManager.SetMainInstance(_server);

        _server.onPlayerJoined += SpawnPlayer;
        _server.StartServer();
        yield return WaitUntil(() => _server.serverState == ConnectionState.Connected);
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
        manager.SetNetworkRules(rules);

        var provider = ScriptableObject.CreateInstance<NetworkPrefabs>();
        provider.autoGenerate = false;
        _created.Add(provider);
        manager.SetPrefabProvider(provider);
        provider.AddRuntimePrefab("buffered-name-test", _prefab);

        manager.transport = transport;
        return transport;
    }

    static IEnumerator WaitUntil(System.Func<bool> condition)
    {
        var deadline = Time.realtimeSinceStartup + Timeout;
        while (!condition() && Time.realtimeSinceStartup < deadline)
            yield return null;
    }

    static IEnumerator Ticks(NetworkManager manager, int count)
    {
        var tickModule = manager.tickModule;
        uint until = tickModule.localTick + (uint)count;
        var deadline = Time.realtimeSinceStartup + Timeout;
        while (tickModule.localTick < until && Time.realtimeSinceStartup < deadline)
            yield return null;
    }
}
