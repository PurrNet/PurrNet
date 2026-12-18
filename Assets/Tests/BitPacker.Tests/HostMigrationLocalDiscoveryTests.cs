using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Reflection;
using System.Threading;
using NUnit.Framework;
using PurrNet;
using PurrNet.Modules;
using PurrNet.Transports;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

/// <summary>
/// A client that moves to the promoted host of its relay room goes back to that room. Local Discovery could hand it
/// another room this machine's tag has, a different match.
/// </summary>
public class HostMigrationLocalDiscoveryTests
{
    const string BalancerUrl = "http://127.0.0.1:18183/";
    const string Room = "the-room-of-this-match";

    // Answers "no room" to everything and remembers what was asked: path and room name.
    sealed class RecordingBalancer : IDisposable
    {
        readonly HttpListener _listener = new HttpListener();
        readonly List<string> _requests = new List<string>();

        public RecordingBalancer()
        {
            _listener.Prefixes.Add(BalancerUrl);
            _listener.Start();
            new Thread(Serve) { IsBackground = true, Name = "RecordingBalancer" }.Start();
        }

        public List<string> requests
        {
            get
            {
                lock (_requests)
                    return new List<string>(_requests);
            }
        }

        void Serve()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = _listener.GetContext();
                }
                catch
                {
                    return;
                }

                lock (_requests)
                    _requests.Add($"{context.Request.Url.AbsolutePath} {context.Request.Headers["name"]}");
                // As the hosted balancer answers while this machine hosts no room yet; a join of a room it does
                // not know gets the same 404.
                var body = System.Text.Encoding.UTF8.GetBytes("{\"error\":\"PurrBalancer: No room found\",\"code\":\"no_room\"}");
                context.Response.StatusCode = 404;
                context.Response.ContentType = "application/json";
                context.Response.OutputStream.Write(body, 0, body.Length);
                context.Response.Close();
            }
        }

        public void Dispose() => _listener.Close();
    }

    readonly List<Object> _created = new();
    RecordingBalancer _balancer;
    NetworkManager _manager;

    [UnityTearDown]
    public IEnumerator TearDown()
    {
        if (_manager)
        {
            _manager.CancelHostMigration();
            _manager.StopClient();
        }

        for (int i = 0; i < 10; i++)
            yield return null;

        _balancer?.Dispose();
        _balancer = null;
        for (int i = _created.Count - 1; i >= 0; i--)
        {
            if (_created[i])
                Object.DestroyImmediate(_created[i]);
        }

        _created.Clear();
        _manager = null;
    }

    static IEnumerator WaitUntil(Func<bool> condition, float timeout)
    {
        var deadline = Time.realtimeSinceStartupAsDouble + timeout;
        while (!condition() && Time.realtimeSinceStartupAsDouble < deadline)
            yield return null;
    }

    [UnityTest]
    public IEnumerator TransferringClient_RejoinsItsRoom_WithoutLocalDiscovery()
    {
        _balancer = new RecordingBalancer();
        // No relay answers here, so the join itself fails and logs; only what the client asked for matters.
        LogAssert.ignoreFailingMessages = true;

        var go = new GameObject("TransferringClient");
        go.SetActive(false);
        _created.Add(go);

        var transport = go.AddComponent<PurrTransport>();
        transport.masterServer = BalancerUrl;
        transport.localDiscovery = true;
        // The room Local Discovery found when this client joined the match.
        typeof(PurrTransport).GetField("_roomName", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(transport, Room);
        typeof(PurrTransport).GetField("_localRoom", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(transport, Room);
        Assert.That(transport.localDiscovery, Is.True);

        _manager = go.AddComponent<NetworkManager>();
        _manager.startServerFlags = StartFlags.None;
        _manager.startClientFlags = StartFlags.None;
        _manager.cookieScope = CookieScope.LiveWithConnection;
        var rules = ScriptableObject.CreateInstance<NetworkRules>();
        _created.Add(rules);
        _manager.SetNetworkRules(rules);
        var prefabs = ScriptableObject.CreateInstance<NetworkPrefabs>();
        prefabs.autoGenerate = false;
        _created.Add(prefabs);
        _manager.SetPrefabProvider(prefabs);
        _manager.transport = transport;
        go.SetActive(true);

        _manager.TransferToNewServer();
        yield return WaitUntil(() => _balancer.requests.Exists(r => r.StartsWith("/join")), 5f);

        var asked = _balancer.requests;
        Assert.That(asked.Exists(r => r.StartsWith("/discovery/")), Is.False,
            "the transfer asked Local Discovery for a room: " + string.Join(", ", asked));
        Assert.That(asked, Has.Member("/join " + Room), "the transfer did not rejoin its room: " + string.Join(", ", asked));
    }
}
