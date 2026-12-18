using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PurrNet;
using UnityEngine;
using Object = UnityEngine.Object;

/// <summary>
/// The promoted host's roster of players it waits for settles once, also when a game confirms a departure from inside
/// a roster event.
/// </summary>
public class HostMigrationRosterTests
{
    GameObject _go;

    [TearDown]
    public void TearDown()
    {
        if (_go)
            Object.DestroyImmediate(_go);
    }

    NetworkManager CreateWaitingFor(params PlayerID[] players)
    {
        _go = new GameObject("PromotedHost");
        _go.SetActive(false);
        var manager = _go.AddComponent<NetworkManager>();
        var pending = (List<PlayerID>)typeof(NetworkManager)
            .GetField("_hostMigrationPendingPlayers", BindingFlags.Instance | BindingFlags.NonPublic)
            .GetValue(manager);
        pending.AddRange(players);
        return manager;
    }

    [Test]
    public void DepartureConfirmedInsideADepartedEvent_SettlesTheRosterOnce()
    {
        var c = new PlayerID(3, false);
        var d = new PlayerID(4, false);
        var manager = CreateWaitingFor(c, d);

        var settled = 0;
        manager.onHostMigrationRosterSettled += () => settled++;
        // The game asks its lobby when one player leaves, and learns the other left too.
        manager.onHostMigrationPlayerDeparted += player =>
        {
            if (player == c)
                manager.ConfirmHostMigrationPlayerDeparture(d);
        };

        Assert.That(manager.ConfirmHostMigrationPlayerDeparture(c), Is.True);
        Assert.That(manager.isHostMigrationRosterPending, Is.False);
        Assert.That(settled, Is.EqualTo(1), "the roster settled more than once");
    }

    [Test]
    public void DepartureConfirmedInsideAReturnedEvent_SettlesTheRosterOnce()
    {
        var c = new PlayerID(3, false);
        var d = new PlayerID(4, false);
        var manager = CreateWaitingFor(c, d);

        var settled = 0;
        manager.onHostMigrationRosterSettled += () => settled++;
        manager.onHostMigrationPlayerReturned += player =>
        {
            if (player == c)
                manager.ConfirmHostMigrationPlayerDeparture(d);
        };

        typeof(NetworkManager).GetMethod("NoteHostMigrationPlayerJoined", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(manager, new object[] { c });

        Assert.That(manager.isHostMigrationRosterPending, Is.False);
        Assert.That(settled, Is.EqualTo(1), "the roster settled more than once");
    }
}
