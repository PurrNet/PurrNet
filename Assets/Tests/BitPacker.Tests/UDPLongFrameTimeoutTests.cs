using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using NUnit.Framework;
using PurrNet;
using PurrNet.Transports;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

public class UDPLongFrameTimeoutTests
{
    const float TimeoutSeconds = 2f;

    static readonly FieldInfo TimeoutField =
        typeof(UDPTransport).GetField("_timeoutInSeconds", BindingFlags.Instance | BindingFlags.NonPublic);

    static readonly FieldInfo ServerField =
        typeof(UDPTransport).GetField("_server", BindingFlags.Instance | BindingFlags.NonPublic);

    readonly List<Object> _created = new();
    NetworkManager _manager;
    UDPTransport _udp;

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
        _manager = null;
        _udp = null;
    }

    static IEnumerator WaitUntil(System.Func<bool> condition, float timeout)
    {
        var deadline = Time.realtimeSinceStartup + timeout;
        while (!condition() && Time.realtimeSinceStartup < deadline)
            yield return null;
    }

    void CreateManager(ushort port, float timeout)
    {
        var go = new GameObject("UDPLongFrameNetworkManager");
        go.SetActive(false);
        _created.Add(go);

        _udp = go.AddComponent<UDPTransport>();
        _udp.serverPort = port;
        TimeoutField.SetValue(_udp, timeout);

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

        _manager.transport = _udp;
        go.SetActive(true);
    }

    IEnumerator StartHost(ushort port)
    {
        CreateManager(port, TimeoutSeconds);
        _manager.StartHost();
        yield return WaitUntil(() => _manager.isServer && _manager.isClient && _manager.playerCount == 1, 10f);
        Assert.That(_manager.playerCount, Is.EqualTo(1), "host client did not join");

        for (int i = 0; i < 30; i++)
            yield return null;
    }

    [UnityTest]
    public IEnumerator SingleFrameLongerThanTimeout_ClientStaysConnected()
    {
        yield return StartHost(47920);

        Thread.Sleep((int)(TimeoutSeconds * 1000f * 1.5f));

        for (int i = 0; i < 10; i++)
            yield return null;

        Assert.That(_udp.clientState, Is.EqualTo(ConnectionState.Connected),
            "client timed out after a single long frame");
        Assert.That(_manager.playerCount, Is.EqualTo(1), "server lost the player after a single long frame");
    }

    [UnityTest]
    public IEnumerator ServerGoneWithoutNotice_ClientStillTimesOut()
    {
        yield return StartHost(47921);

        var server = ServerField.GetValue(_udp);
        server.GetType().GetMethod("Stop", new[] { typeof(bool) }).Invoke(server, new object[] { false });

        var start = Time.realtimeSinceStartup;
        yield return WaitUntil(() => _udp.clientState == ConnectionState.Disconnected, TimeoutSeconds * 4f);
        var elapsed = Time.realtimeSinceStartup - start;

        Assert.That(_udp.clientState, Is.EqualTo(ConnectionState.Disconnected),
            "client did not time out after the server went away");
        Assert.That(elapsed, Is.GreaterThan(TimeoutSeconds * 0.5f), "client disconnected too early");
    }

    [UnityTest]
    public IEnumerator ConsecutiveLongFrames_SilentServer_ClientStillTimesOut()
    {
        yield return StartHost(47922);

        var server = ServerField.GetValue(_udp);
        server.GetType().GetMethod("Stop", new[] { typeof(bool) }).Invoke(server, new object[] { false });

        for (int i = 0; i < 6 && _udp.clientState != ConnectionState.Disconnected; i++)
        {
            Thread.Sleep((int)(TimeoutSeconds * 1000f * 1.5f));
            yield return null;
        }

        Assert.That(_udp.clientState, Is.EqualTo(ConnectionState.Disconnected),
            "client did not time out during consecutive long frames after the server went away");
    }

    [UnityTest]
    public IEnumerator ZeroTimeout_SilentEndpoint_ConnectStillGivesUp()
    {
        using var silent = new UdpClient(new IPEndPoint(IPAddress.Loopback, 47923));

        CreateManager(47923, 0f);
        _manager.StartClient();

        yield return WaitUntil(() => _udp.clientState == ConnectionState.Connecting, 5f);
        Assert.That(_udp.clientState, Is.EqualTo(ConnectionState.Connecting), "client did not start connecting");

        yield return WaitUntil(() => _udp.clientState == ConnectionState.Disconnected, 15f);

        Assert.That(_udp.clientState, Is.EqualTo(ConnectionState.Disconnected),
            "client with a zero timeout never gave up connecting to a silent endpoint");
    }
}
