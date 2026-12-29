using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using JamesFrowen.SimpleWeb;
using NUnit.Framework;
using UnityEngine;

namespace PurrNet.Tests
{
    /// <summary>
    /// A connection is nearly always closed while its receive thread waits for data. What that read then throws is how
    /// the thread ends, not an error. Over wss Mono's SslStream throws it wrapped in an AggregateException, which was
    /// logged as an error each time a game stopped with a lobby or a relay connection open.
    /// </summary>
    public class WebSocketCloseTests
    {
        const int Clients = 8;

        readonly ConcurrentQueue<string> _logged = new ConcurrentQueue<string>();

        [SetUp]
        public void Listen()
        {
            while (_logged.TryDequeue(out _)) { }
            Application.logMessageReceivedThreaded += OnLog;
        }

        [TearDown]
        public void StopListening() => Application.logMessageReceivedThreaded -= OnLog;

        void OnLog(string message, string stackTrace, LogType type)
        {
            if (type != LogType.Log)
                _logged.Enqueue($"{type}: {message}");
        }

        // The threads of a closed connection end a moment after it, and log as they do.
        void AssertNothingLogged()
        {
            Thread.Sleep(500);
            Assert.IsEmpty(_logged, string.Join("\n", _logged));
        }

        sealed class Client
        {
            public readonly SimpleWebClient client =
                SimpleWebClient.Create(16384, 100, new TcpConfig(true, 30000, 30000), allowSSLErrors: true);
            public readonly List<Exception> errors = new List<Exception>();
            public bool connected, disconnected;

            public Client(Uri uri)
            {
                client.onConnect += () => connected = true;
                client.onDisconnect += () => disconnected = true;
                client.onError += errors.Add;
                client.Connect(uri);
            }
        }

        static Client[] Connect(WebSocketServerFixture fixture)
        {
            var clients = Enumerable.Range(0, Clients).Select(_ => new Client(fixture.uri)).ToArray();
            Assert.IsTrue(WaitFor(clients, c => c.connected), "the clients never connected");
            Assert.IsTrue(WebSocketServerFixture.WaitUntil(() => fixture.connected.Count == Clients, 10),
                $"{fixture.connected.Count} of {Clients} connections reported");
            return clients;
        }

        static bool WaitFor(Client[] clients, Func<Client, bool> condition) => WebSocketServerFixture.WaitUntil(() =>
        {
            foreach (var c in clients)
                c.client.ProcessMessageQueue();
            return clients.All(condition);
        }, 10);

        void AssertClosedQuietly(Client[] clients)
        {
            Assert.IsTrue(WaitFor(clients, c => c.disconnected), "a closed client never reported its disconnect");
            AssertNothingLogged();
            foreach (var c in clients)
            {
                c.client.ProcessMessageQueue();
                Assert.IsEmpty(c.errors, "closing a connection is not an error of it");
            }
        }

        [Test, Timeout(60000)]
        public void ClosingAClientIsQuiet([Values(true, false)] bool secure)
        {
            using var fixture = new WebSocketServerFixture(secure);
            var clients = Connect(fixture);

            foreach (var c in clients)
                c.client.Disconnect();

            AssertClosedQuietly(clients);
            Assert.IsTrue(WebSocketServerFixture.WaitUntil(() => fixture.connected.IsEmpty, 10),
                $"{fixture.connected.Count} closed connections were never reported gone");
        }

        [Test, Timeout(60000)]
        public void ClosingAClientDuringItsHandshakeIsQuiet()
        {
            using var certificate = new TestCertificate();
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int asked = 0;
            var held = new ConcurrentQueue<Connection>();
            var accepting = new Thread(() =>
            {
                // A server that sets up TLS, reads the start of the request and never answers it
                var ssl = new ServerSslHelper(certificate.config);
                for (int i = 0; i < Clients; i++)
                {
                    var conn = new Connection(listener.AcceptTcpClient(), _ => { });
                    held.Enqueue(conn);
                    if (ssl.TryCreateStream(conn) && conn.stream.ReadByte() >= 0)
                        Interlocked.Increment(ref asked);
                }
            }) { IsBackground = true };
            accepting.Start();

            try
            {
                var uri = new Uri($"wss://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
                var clients = Enumerable.Range(0, Clients).Select(_ => new Client(uri)).ToArray();
                Assert.IsTrue(WebSocketServerFixture.WaitUntil(() => Volatile.Read(ref asked) == Clients, 20),
                    $"{asked} of {Clients} clients began a handshake");
                Thread.Sleep(50); // each has sent its request, and now waits for the answer

                foreach (var c in clients)
                    c.client.Disconnect();

                AssertClosedQuietly(clients);
            }
            finally
            {
                listener.Stop();
                foreach (var conn in held)
                    conn.Dispose();
            }
        }

        [Test, Timeout(60000)]
        public void StoppingAServerIsQuiet([Values(true, false)] bool secure)
        {
            Client[] clients;
            using (var fixture = new WebSocketServerFixture(secure))
                clients = Connect(fixture);

            Assert.IsTrue(WaitFor(clients, c => c.disconnected), "a client never noticed the server stop");
            AssertNothingLogged();
        }

        [Test, Timeout(60000)]
        public void AClientThatVanishesIsReportedGoneQuietly([Values(true, false)] bool secure)
        {
            using var fixture = new WebSocketServerFixture(secure);
            var sockets = ConnectSockets(fixture, secure,
                "GET / HTTP/1.1\r\nHost: 127.0.0.1\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n");
            Assert.IsTrue(WebSocketServerFixture.WaitUntil(() => fixture.connected.Count == Clients, 10),
                $"{fixture.connected.Count} of {Clients} connections reported");

            Vanish(sockets);

            Assert.IsTrue(WebSocketServerFixture.WaitUntil(() => fixture.connected.IsEmpty, 10),
                $"{fixture.connected.Count} vanished clients were never reported gone");
            AssertNothingLogged();
        }

        // Where the server's handshake waits for the client: for the first bytes, and for the rest of the request
        [Test, Timeout(60000)]
        public void AClientThatVanishesDuringItsHandshakeIsQuiet([Values(true, false)] bool secure, [Values("", "GET / HT")] string sent)
        {
            using var fixture = new WebSocketServerFixture(secure);
            var sockets = ConnectSockets(fixture, secure, sent);
            Thread.Sleep(50);

            Vanish(sockets);

            AssertNothingLogged();
        }

        [Test, Timeout(60000)]
        public void StoppingAServerDuringAHandshakeIsQuiet([Values(true, false)] bool secure, [Values("", "GET / HT")] string sent)
        {
            List<TcpClient> sockets;
            using (var fixture = new WebSocketServerFixture(secure))
            {
                sockets = ConnectSockets(fixture, secure, sent);
                Thread.Sleep(50);
            }

            AssertNothingLogged();
            Vanish(sockets);
        }

        // Clients of no WebSocket library, which send `text` and nothing more
        static List<TcpClient> ConnectSockets(WebSocketServerFixture fixture, bool secure, string text)
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            var sockets = new List<TcpClient>();
            for (int i = 0; i < Clients; i++)
            {
                var socket = new TcpClient();
                sockets.Add(socket);
                socket.Connect(IPAddress.Loopback, fixture.port);
                Stream stream = socket.GetStream();
                if (secure)
                {
                    var ssl = new SslStream(stream, true, (sender, certificate, chain, errors) => true);
                    ssl.AuthenticateAsClient("127.0.0.1");
                    stream = ssl;
                }
                if (bytes.Length > 0)
                    stream.Write(bytes, 0, bytes.Length);
            }
            return sockets;
        }

        // Resets the connections, with no goodbye
        static void Vanish(List<TcpClient> sockets)
        {
            foreach (var socket in sockets)
            {
                socket.LingerState = new LingerOption(true, 0);
                socket.Client.Close();
            }
        }
    }
}
