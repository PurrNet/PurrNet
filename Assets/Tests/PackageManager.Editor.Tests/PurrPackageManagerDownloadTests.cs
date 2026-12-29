using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;

namespace PurrNet.Editor.Tests
{
    public class PurrPackageManagerDownloadTests
    {
        // Wide enough that a busy machine starving the local server is not taken for a stall.
        private const double StallSeconds = 3;

        private string _root;
        private string _destination;
        private FileServer _server;
        private InsecureHttpOption _insecureHttp;

        [OneTimeSetUp]
        public void AllowLocalHttp()
        {
            _insecureHttp = PlayerSettings.insecureHttpOption;
            PlayerSettings.insecureHttpOption = InsecureHttpOption.AlwaysAllowed;
        }

        [OneTimeTearDown]
        public void RestoreLocalHttp()
        {
            PlayerSettings.insecureHttpOption = _insecureHttp;
        }

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "PurrNetDownloadTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            _destination = Path.Combine(_root, "package.unitypackage");
            _server = new FileServer();
        }

        [TearDown]
        public void TearDown()
        {
            _server.Dispose();
            Directory.Delete(_root, true);
        }

        [Test]
        [Timeout(60000)]
        public async Task DownloadFile_SlowDownloadReportsProgressAndIsNotAStall()
        {
            ulong lastReceived = 0, lastTotal = 0;
            int updates = 0;
            var wentBackwards = false;

            // "slow" takes longer than the stall limit, but never stops for that long.
            var result = await PurrPackageManagerAPI.DownloadFile(_server.Url("slow"), _destination, null,
                (received, total) =>
                {
                    wentBackwards |= received < lastReceived;
                    if (received > lastReceived)
                        updates++;
                    lastReceived = received;
                    lastTotal = total;
                    return false;
                }, StallSeconds);

            Assert.That(result.Success, Is.True, result.Error);
            Assert.That(File.ReadAllBytes(_destination), Is.EqualTo(FileServer.payload));
            Assert.That(wentBackwards, Is.False);
            Assert.That(updates, Is.GreaterThan(1));
            Assert.That(lastTotal, Is.EqualTo(FileServer.payload.Length));
        }

        [TestCase("stall")]
        [TestCase("silent")]
        [Timeout(60000)]
        public async Task DownloadFile_GivesUpWhenNoDataArrives(string path)
        {
            var result = await PurrPackageManagerAPI.DownloadFile(_server.Url(path), _destination, null, null, StallSeconds);
            Assert.That(result.Success, Is.False);
            Assert.That(result.Error, Does.Contain("No data arrived"));
        }

        [Test]
        [Timeout(60000)]
        public async Task DownloadFile_CanBeCancelled()
        {
            var result = await PurrPackageManagerAPI.DownloadFile(_server.Url("stall"), _destination, null, (_, _) => true);
            Assert.That(result.Success, Is.False);
            Assert.That(result.Error, Does.Contain("cancelled"));
        }

        [TestCase("stall")]
        [TestCase("missing")]
        [Timeout(60000)]
        public async Task DownloadPackageFile_FallsBackAndKeepsTheKeyFromTheFirstHost(string path)
        {
            var result = await PurrPackageManagerInstaller.DownloadPackageFile(
                _server.Url(path), _server.Url("whole"), "pk_test", _destination, "Test", StallSeconds);

            Assert.That(result.Success, Is.True, result.Error);
            Assert.That(File.ReadAllBytes(_destination), Is.EqualTo(FileServer.payload));

            var requests = _server.requests.ToArray();
            Assert.That(requests.Length, Is.EqualTo(2));
            Assert.That(requests[0], Does.Not.Contain("pk_test"));
            Assert.That(requests[1], Does.Contain("Authorization: Bearer pk_test"));
        }

        [Test]
        [Timeout(60000)]
        public async Task DownloadPackageFile_DoesNotUseTheFallbackWhenTheFirstWorks()
        {
            var result = await PurrPackageManagerInstaller.DownloadPackageFile(
                _server.Url("whole"), _server.Url("missing"), "pk_test", _destination, "Test", StallSeconds);
            Assert.That(result.Success, Is.True, result.Error);
            Assert.That(_server.requests.Count, Is.EqualTo(1));
        }

        [Test]
        [Timeout(60000)]
        public async Task DownloadPackageFile_NamesBothFailures()
        {
            var result = await PurrPackageManagerInstaller.DownloadPackageFile(
                _server.Url("missing"), _server.Url("broken"), null, _destination, "Test", StallSeconds);
            Assert.That(result.Success, Is.False);
            Assert.That(result.Error, Does.Match("GitHub: .*404"));
            Assert.That(result.Error, Does.Match("purrnet.dev: .*503"));
        }

        /// <summary>
        /// One per test, so a request a busy machine serves late can never count for the next test.
        /// </summary>
        private sealed class FileServer : IDisposable
        {
            private const int ChunkSize = 64 * 1024;
            private const int ChunkCount = 12;

            public static readonly byte[] payload = CreatePayload();
            public readonly ConcurrentQueue<string> requests = new();

            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _stop = new();

            public FileServer()
            {
                _listener.Start();
                _ = Task.Run(AcceptLoop);
            }

            public string Url(string path) => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/{path}";

            public void Dispose()
            {
                _stop.Cancel();
                _listener.Stop();
            }

            private static byte[] CreatePayload()
            {
                var bytes = new byte[ChunkSize * ChunkCount];
                for (var i = 0; i < bytes.Length; i++)
                    bytes[i] = (byte)(i % 251);
                return bytes;
            }

            private async Task AcceptLoop()
            {
                try
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        var client = await _listener.AcceptTcpClientAsync();
                        _ = Task.Run(() => Serve(client));
                    }
                }
                catch
                {
                    // The listener was stopped.
                }
            }

            private async Task Serve(TcpClient client)
            {
                using var _ = client;
                try
                {
                    var stream = client.GetStream();
                    var request = await ReadRequest(stream);
                    requests.Enqueue(request);

                    var path = request.Split(' ')[1].TrimStart('/');
                    switch (path)
                    {
                        case "silent":
                            await Task.Delay(Timeout.Infinite, _stop.Token);
                            return;
                        case "missing":
                            await Write(stream, "HTTP/1.1 404 Not Found\r\nContent-Length: 4\r\nConnection: close\r\n\r\nnope");
                            return;
                        case "broken":
                            await Write(stream, "HTTP/1.1 503 Service Unavailable\r\nContent-Length: 4\r\nConnection: close\r\n\r\nnope");
                            return;
                    }

                    await Write(stream, $"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
                    for (var i = 0; i < ChunkCount; i++)
                    {
                        if (path == "stall" && i == 2)
                            await Task.Delay(Timeout.Infinite, _stop.Token);
                        if (path == "slow")
                            await Task.Delay(400, _stop.Token);
                        await stream.WriteAsync(payload, i * ChunkSize, ChunkSize, _stop.Token);
                    }
                }
                catch
                {
                    // The client gave up or the test ended.
                }
            }

            private static async Task<string> ReadRequest(Stream stream)
            {
                var text = new StringBuilder();
                var buffer = new byte[4096];
                while (!text.ToString().Contains("\r\n\r\n"))
                {
                    var read = await stream.ReadAsync(buffer, 0, buffer.Length);
                    if (read == 0)
                        break;
                    text.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                return text.ToString();
            }

            private static Task Write(Stream stream, string text)
            {
                var bytes = Encoding.ASCII.GetBytes(text);
                return stream.WriteAsync(bytes, 0, bytes.Length);
            }
        }
    }
}
