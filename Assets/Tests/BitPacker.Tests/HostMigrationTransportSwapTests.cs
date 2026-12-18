using System;
using NUnit.Framework;
using PurrNet;
using PurrNet.Transports;
using UnityEngine;
using Object = UnityEngine.Object;

/// <summary>
/// The client modules a host migration keeps send through the transport they were made with, so the transport cannot
/// be replaced while they are kept. Changing the endpoint of the same transport is the way to point it elsewhere.
/// </summary>
public class HostMigrationTransportSwapTests
{
    GameObject _go;
    GameObject _other;

    [TearDown]
    public void TearDown()
    {
        if (_go)
            Object.DestroyImmediate(_go);
        if (_other)
            Object.DestroyImmediate(_other);
    }

    [Test]
    public void ReplacingTheTransport_IsRefused_WhileAMigrationKeepsTheClientState()
    {
        _go = new GameObject("Manager");
        _go.SetActive(false);
        var first = _go.AddComponent<UDPTransport>();
        var manager = _go.AddComponent<NetworkManager>();
        manager.transport = first;

        _other = new GameObject("OtherTransport");
        var second = _other.AddComponent<UDPTransport>();

        // Outside a migration a stopped manager takes another transport.
        manager.transport = second;
        manager.transport = first;
        Assert.That(manager.transport, Is.SameAs(first));

        manager.PreserveClientStateForHostMigration();
        Assert.Throws<InvalidOperationException>(() => manager.transport = second);
        Assert.That(manager.transport, Is.SameAs(first));
    }
}
