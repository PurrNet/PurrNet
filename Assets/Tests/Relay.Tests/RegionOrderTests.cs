using System;
using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using PurrNet.Transports;
using UnityEngine.TestTools;

namespace PurrNet.Relay.Tests
{
    public class RegionOrderTests
    {
        LocalDiscoveryBalancer _balancer;
        string _master;
#if UNITY_EDITOR
        UnityEditor.InsecureHttpOption _previousHttpOption;
#endif

        [SetUp]
        public void SetUp()
        {
            _balancer = new LocalDiscoveryBalancer("http://127.0.0.1:1/");
            // What is remembered is kept by the address, so each test has one of its own.
            _master = LocalDiscoveryBalancer.url + Guid.NewGuid().ToString("N") + "/";
#if UNITY_EDITOR
            _previousHttpOption = UnityEditor.PlayerSettings.insecureHttpOption;
            UnityEditor.PlayerSettings.insecureHttpOption = UnityEditor.InsecureHttpOption.AlwaysAllowed;
#endif
        }

        [TearDown]
        public void TearDown()
        {
#if UNITY_EDITOR
            UnityEditor.PlayerSettings.insecureHttpOption = _previousHttpOption;
#endif
            _balancer.Dispose();
        }

        Task<string[]> Regions()
        {
            var find = typeof(PurrTransportUtils).GetMethod("RegionsNearestFirst", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(find);
            return (Task<string[]>)find.Invoke(null, new object[] { _master, new CancellationTokenSource() });
        }

        static IEnumerator Until(Func<bool> done, float seconds = 10f)
        {
            var watch = Stopwatch.StartNew();
            while (!done() && watch.Elapsed.TotalSeconds < seconds)
                yield return null;
            Assert.IsTrue(done(), "timed out");
        }

        [UnityTest]
        public IEnumerator TheNearestIsTakenWithoutWaitingForTheFarthest()
        {
            _balancer.regions = new[] { "far-a", "near", "far-b" };
            _balancer.farMilliseconds = 3000;
            var watch = Stopwatch.StartNew();
            var finding = PurrTransportUtils.GetRelayServerAsync(_master, new CancellationTokenSource());
            yield return Until(() => finding.IsCompleted);

            Assert.AreEqual("near", finding.Result.region);
            Assert.Less(watch.Elapsed.TotalSeconds, 2.5, "a room waited for a region it doesn't use");
            Assert.AreEqual(3, _balancer.pings, "each region is asked once");
        }

        [UnityTest]
        public IEnumerator TheNextRoomKnowsTheOrderAndAsksNothingFirst()
        {
            _balancer.regions = new[] { "away-a", "far-b", "near" };
            var first = Regions();
            yield return Until(() => first.IsCompleted);
            Assert.AreEqual("near", first.Result[0]);
            CollectionAssert.AreEquivalent(_balancer.regions, first.Result, "every region can be asked for a room");

            yield return Until(() => Regions().Result[1] == "far-b");
            var pings = _balancer.pings;
            var next = Regions();
            Assert.IsTrue(next.IsCompleted, "the order was found again before the room was opened");
            CollectionAssert.AreEqual(new[] { "near", "far-b", "away-a" }, next.Result);
            Assert.AreEqual(pings, _balancer.pings);
        }

        [UnityTest]
        public IEnumerator OneThatDoesNotAnswerIsNeverFirst()
        {
            _balancer.regions = new[] { "away-a", "far-b", "away-c" };
            var finding = Regions();
            yield return Until(() => finding.IsCompleted);
            CollectionAssert.AreEqual(new[] { "far-b", "away-a", "away-c" }, finding.Result);
        }

        [UnityTest]
        public IEnumerator WithNoAnswerAtAllNothingIsRemembered()
        {
            _balancer.regions = new[] { "away-a", "away-b" };
            var finding = PurrTransportUtils.ActualGetRelayServerAsync(_master);
            yield return Until(() => finding.IsCompleted);
            Assert.IsTrue(finding.IsFaulted);

            _balancer.regions = new[] { "away-a", "near" };
            var again = PurrTransportUtils.ActualGetRelayServerAsync(_master);
            yield return Until(() => again.IsCompleted);
            Assert.AreEqual("near", again.Result.region);
        }
    }
}
