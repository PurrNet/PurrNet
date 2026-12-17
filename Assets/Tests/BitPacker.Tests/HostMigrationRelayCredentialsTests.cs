using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using PurrNet;
using PurrNet.Transports;
using UnityEngine;
using UnityEngine.TestTools;

/// <summary>
/// Every claim rotates the relay's room secrets, so a client that joined before one holds secrets that no longer work.
/// </summary>
public class HostMigrationRelayCredentialsTests
{
    const string Url = "http://127.0.0.1:27441/";

    HttpListener _relay;
    GameObject _go;
    volatile string _joinSecret;
    volatile int _generation;
    readonly List<string> _claims = new();

    [SetUp]
    public void SetUp()
    {
        _claims.Clear();
        _relay = new HttpListener();
        _relay.Prefixes.Add(Url);
        _relay.Start();
        _ = Serve(_relay);
        _go = new GameObject("relay credentials");
    }

    [TearDown]
    public void TearDown()
    {
        _relay.Close();
        Object.DestroyImmediate(_go);
    }

    Task Serve(HttpListener relay) => Task.Run(() =>
    {
        while (relay.IsListening)
        {
            HttpListenerContext request;
            try { request = relay.GetContext(); }
            catch { return; }

            if (request.Request.Url.AbsolutePath == "/migration/claim")
                _claims.Add($"{request.Request.Headers["migration_secret"]}@{request.Request.Headers["expected_generation"]}");

            var body = Encoding.UTF8.GetBytes(
                $"{{\"host\":\"127.0.0.1\",\"secret\":\"{_joinSecret}\",\"migrationGeneration\":{_generation},\"generation\":{_generation}}}");
            request.Response.OutputStream.Write(body, 0, body.Length);
            request.Response.Close();
        }
    });

    static IEnumerator Wait(Task task)
    {
        var until = Time.realtimeSinceStartup + 10f;
        while (!task.IsCompleted && Time.realtimeSinceStartup < until)
            yield return null;
        Assert.IsTrue(task.IsCompleted, "The relay stub never answered.");
        Assert.IsNull(task.Exception?.GetBaseException());
    }

    [UnityTest]
    public IEnumerator ClaimAfterARefreshUsesTheRotatedSecretAndGeneration()
    {
        var transport = _go.AddComponent<PurrTransport>();
        transport.masterServer = Url;
        transport.roomName = "room";

        _joinSecret = "before";
        _generation = 3;
        yield return Wait(transport.RefreshHostMigrationCredentialsAsync());

        // Another player became host and the relay rotated the secrets.
        _joinSecret = "after";
        _generation = 4;
        yield return Wait(transport.RefreshHostMigrationCredentialsAsync());
        yield return Wait(transport.ClaimHostMigrationAsync(new PlayerID(2, false)));

        CollectionAssert.AreEqual(new[] { "after@4" }, _claims);
    }
}
