using System.Linq;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace PurrNet.Tests
{
    public class WebSocketServerDisconnectTests
    {
        /// <summary>
        /// Closing a connection interrupted its send and receive threads (Thread.Interrupt), the calling thread
        /// included. The interrupt is thrown at the thread's next wait or contended lock: inside the catch block
        /// logging the IOException of a client that just vanished, or inside Dispose while it queues the
        /// disconnect event. It then escaped the thread as an unhandled exception (which ends a .NET process),
        /// or swallowed the disconnect event and left a connection the server never reports gone.
        /// Here clients drop while the server is writing to them.
        /// </summary>
        [Test, Timeout(120000)]
        public void ClientsDroppingWhileTheServerWritesToThemAreAllReportedAndNothingEscapes()
        {
            // The IOExceptions of vanished clients are logged; they are expected here.
            LogAssert.ignoreFailingMessages = true;
            using var fixture = new WebSocketServerFixture { payloadToEveryone = new byte[8 * 1024] };

            for (var round = 0; round < 25; round++)
            {
                var sockets = Enumerable.Range(0, 24).Select(_ => new ClientWebSocket()).ToList();
                WebSocketServerFixture.Run(async () =>
                {
                    await Task.WhenAll(sockets.Select(s => s.ConnectAsync(fixture.uri, CancellationToken.None)));
                    return true;
                });
                Assert.IsTrue(WebSocketServerFixture.WaitUntil(() => fixture.connected.Count >= sockets.Count, 10),
                    $"round {round}: {fixture.connected.Count} of {sockets.Count} connections reported");
                Thread.Sleep(20); // let the server's writes pile up

                foreach (var s in sockets)
                {
                    s.Abort(); // the client's network goes away mid-write
                    s.Dispose();
                }

                Assert.IsTrue(WebSocketServerFixture.WaitUntil(() => fixture.connected.IsEmpty, 10),
                    $"round {round}: {fixture.connected.Count} dropped connections were never reported gone");
                Assert.IsEmpty(fixture.unhandled, string.Join("\n", fixture.unhandled));
            }
        }

        [Test]
        public void ToggleMaskMatchesReferenceAcrossAllLengthsOffsetsAndInPlace()
        {
            var mask = new byte[] { 0x00, 0xAA, 0x55, 0xC3, 0x3C, 0xFF };
            const int maskOffset = 1;

            for (int len = 0; len <= 65; len++)
            {
                for (int offset = 0; offset < 4; offset++)
                {
                    var src = new byte[offset + len + 3];
                    var expected = new byte[offset + len + 3];
                    var dst = new byte[offset + len + 3];
                    var inPlace = new byte[offset + len + 3];

                    for (int i = 0; i < len; i++)
                    {
                        byte v = (byte)(i * 37 + offset * 11 + 3);
                        src[offset + i] = v;
                        inPlace[offset + i] = v;
                        expected[offset + i] = (byte)(v ^ mask[maskOffset + (i % 4)]);
                    }

                    JamesFrowen.SimpleWeb.MessageProcessor.ToggleMask(src, offset, dst, offset, len, mask, maskOffset);
                    JamesFrowen.SimpleWeb.MessageProcessor.ToggleMask(inPlace, offset, len, mask, maskOffset);

                    CollectionAssert.AreEqual(expected, dst, $"copy len={len} offset={offset}");
                    CollectionAssert.AreEqual(expected, inPlace, $"in-place len={len} offset={offset}");
                }
            }
        }

        [Test]
        public void BufferPoolReleaseResetsReleaseCounterAcrossReuse()
        {
            var pool = new JamesFrowen.SimpleWeb.BufferPool(5, 20, 4096);
            var first = pool.Take(64);
            first.Release();

            // Repeated take/release must never leave releasesRequired negative or leak the buffer.
            for (int i = 0; i < 16; i++)
            {
                var reused = pool.Take(64);
                Assert.AreSame(first, reused);
                reused.Release();
            }

            var shared = pool.Take(64);
            Assert.AreSame(first, shared);
            shared.SetReleasesRequired(2);
            shared.Release();
            var other = pool.Take(64);
            Assert.AreNotSame(shared, other);
            other.Release();
            shared.Release();
            var returned = pool.Take(64);
            Assert.IsTrue(ReferenceEquals(returned, shared) || ReferenceEquals(returned, other));
            returned.Release();
        }
    }
}
