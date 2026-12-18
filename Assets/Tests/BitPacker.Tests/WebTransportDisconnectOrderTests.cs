using System.Reflection;
using NUnit.Framework;
using PurrNet.Transports;
using UnityEngine;
using Object = UnityEngine.Object;

/// <summary>
/// A lost connection is reported once the client state says Disconnected, as UDPTransport and SteamTransport do: a host
/// migration starts from that report and does not start for a client that still looks like it is disconnecting.
/// </summary>
public class WebTransportDisconnectOrderTests
{
    GameObject _go;

    [TearDown]
    public void TearDown()
    {
        if (_go)
            Object.DestroyImmediate(_go);
    }

    [Test]
    public void LostConnection_IsReportedAfterTheStateSaysDisconnected()
    {
        _go = new GameObject("WebTransport");
        _go.SetActive(false);
        var transport = _go.AddComponent<WebTransport>();
        typeof(WebTransport).GetProperty(nameof(WebTransport.clientState))
            .SetValue(transport, ConnectionState.Connected);

        var reported = false;
        var stateWhenReported = ConnectionState.Connected;
        transport.onDisconnected += (conn, reason, asServer) =>
        {
            reported = true;
            stateWhenReported = transport.clientState;
        };

        typeof(WebTransport).GetMethod("OnClientDisconnected", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(transport, null);

        Assert.That(reported, Is.True, "the lost connection was not reported");
        Assert.That(stateWhenReported, Is.EqualTo(ConnectionState.Disconnected));
    }
}
