using System;
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using PurrNet;
using PurrNet.Modules;
using PurrNet.Packing;
using PurrNet.Transports;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

public struct ReceiveNowImmediate : IPackedAuto
{
    public int value;
}

public struct ReceiveNowDeferred : IPackedAuto
{
    public int value;
}

public class ReceiveNowTests
{
    readonly List<Object> _created = new();
    readonly List<int> _received = new();
    NetworkManager _manager;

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

        for (int i = _created.Count - 1; i >= 0; i--)
        {
            if (_created[i])
                Object.DestroyImmediate(_created[i]);
        }

        _created.Clear();
        _received.Clear();
        _manager = null;
    }

    IEnumerator StartHost()
    {
        var go = new GameObject("ReceiveNowNetworkManager");
        go.SetActive(false);
        _created.Add(go);

        var transport = go.AddComponent<LocalTransport>();
        _manager = go.AddComponent<NetworkManager>();
        _manager.startServerFlags = StartFlags.None;
        _manager.startClientFlags = StartFlags.None;

        var rules = ScriptableObject.CreateInstance<NetworkRules>();
        _created.Add(rules);
        _manager.SetNetworkRules(rules);

        var provider = ScriptableObject.CreateInstance<NetworkPrefabs>();
        provider.autoGenerate = false;
        _created.Add(provider);
        _manager.SetPrefabProvider(provider);

        _manager.transport = transport;
        go.SetActive(true);
        _manager.StartHost();

        yield return WaitUntil(() => _manager.isLocalPlayerReady);
        Assert.That(_manager.isLocalPlayerReady, Is.True, "the test host did not start");

        Assert.That(_manager.TryGetModule<BroadcastModule>(true, out var server), Is.True);
        Assert.That(_manager.TryGetModule<BroadcastModule>(false, out var client), Is.True);
        server.RegisterImmediateType<ReceiveNowImmediate>();
        client.RegisterImmediateType<ReceiveNowImmediate>();
    }

    static IEnumerator WaitUntil(Func<bool> condition, float timeout = 10f)
    {
        var deadline = Time.realtimeSinceStartup + timeout;
        while (!condition() && Time.realtimeSinceStartup < deadline)
            yield return null;
    }

    [UnityTest]
    public IEnumerator ReceiveNow_DispatchesImmediateMessages_AndLeavesTheOthersForTheTick()
    {
        yield return StartHost();

        _manager.Subscribe<ReceiveNowImmediate>((_, data, _) => _received.Add(data.value), true);
        _manager.Subscribe<ReceiveNowDeferred>((_, data, _) => _received.Add(data.value), true);

        _manager.SendToServer(new ReceiveNowDeferred { value = 1 });
        _manager.SendToServer(new ReceiveNowImmediate { value = 2 });
        _manager.SendToServer(new ReceiveNowDeferred { value = 3 });
        Assert.That(_received, Is.Empty, "the messages were dispatched before anything was received");

        _manager.ReceiveNow();
        Assert.That(_received, Is.EqualTo(new[] { 2 }));

        _manager.ReceiveNow();
        Assert.That(_received, Is.EqualTo(new[] { 2 }), "a second call dispatched something again");

        yield return WaitUntil(() => _received.Count >= 3);
        Assert.That(_received, Is.EqualTo(new[] { 2, 1, 3 }));
    }

    [UnityTest]
    public IEnumerator ReceiveNow_FromAHandler_KeepsTheOrderAndTheDeferral()
    {
        yield return StartHost();

        _manager.Subscribe<ReceiveNowImmediate>((_, data, _) =>
        {
            _manager.ReceiveNow();
            _received.Add(data.value);
        }, true);
        _manager.Subscribe<ReceiveNowDeferred>((_, data, _) => _received.Add(data.value), true);

        _manager.SendToServer(new ReceiveNowImmediate { value = 1 });
        _manager.SendToServer(new ReceiveNowImmediate { value = 2 });
        _manager.SendToServer(new ReceiveNowDeferred { value = 3 });

        _manager.ReceiveNow();
        Assert.That(_received, Is.EqualTo(new[] { 1, 2 }));

        yield return WaitUntil(() => _received.Count >= 3);
        Assert.That(_received, Is.EqualTo(new[] { 1, 2, 3 }));
    }

    [Test]
    public void ReceiveNow_WithNoTransport_DoesNothing()
    {
        var go = new GameObject("ReceiveNowNoTransport");
        go.SetActive(false);
        _created.Add(go);
        Assert.DoesNotThrow(() => go.AddComponent<NetworkManager>().ReceiveNow());
    }
}
