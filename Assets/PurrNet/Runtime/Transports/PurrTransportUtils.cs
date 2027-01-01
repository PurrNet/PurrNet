using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JetBrains.Annotations;
using UnityEngine;
#pragma warning disable CS1998 // Async method lacks 'await' operators and will run synchronously
#if UNITY_WEB
using UnityEngine.Networking;
#endif
using System.Diagnostics;
#if UNITY_WEBGL && !UNITY_EDITOR
using System.Runtime.InteropServices;
#endif

namespace PurrNet.Transports
{
    [UsedImplicitly]
    [Serializable]
    public struct RelayServer
    {
        public string apiEndpoint;
        public string host;
        public int restPort;
        [Obsolete("Use `udpPortV2` instead.")]
        public int udpPort;
        public int udpPortV2;
        public int webSocketsPort;
        public string region;
    }

    [UsedImplicitly]
    [Serializable]
    public struct Relayers
    {
        public RelayServer[] servers;
    }

    [UsedImplicitly]
    [Serializable]
    public class RelayUsage
    {
        [Serializable] public class Players { public int used; public int allowed; }
        [Serializable] public class Traffic { public long usedBytes; public long allowedBytes; public string month; }

        public Players players;
        public Traffic traffic;

        public bool isValid => players != null && traffic != null && !string.IsNullOrEmpty(traffic.month);

        public override string ToString()
        {
            if (!isValid) return "no budget";
            var playersText = players.allowed > 0 ? $"{players.used}/{players.allowed} players" : $"{players.used} players";
            var trafficText = traffic.allowedBytes > 0
                ? $"{Gigabytes(traffic.usedBytes)} / {Gigabytes(traffic.allowedBytes)} GB ({traffic.month})"
                : $"{Gigabytes(traffic.usedBytes)} GB ({traffic.month})";
            return $"{playersText} · {trafficText}";
        }

        static string Gigabytes(long bytes) => (bytes / 1073741824.0).ToString(bytes < 10L * 1073741824L ? "0.00" : "0.0");
    }

    public sealed class RelayRefusedException : Exception
    {
        public readonly string code;
        public readonly RelayUsage usage;

        public RelayRefusedException(string code, string message, RelayUsage usage) : base(message)
        {
            this.code = code;
            this.usage = usage;
        }
    }

    [UsedImplicitly]
    [Serializable]
    public struct HostJoinInfo
    {
        public bool ssl;
        public string secret;
        /// <summary>The address of the relay that has the room. Empty when it is the region's (<see cref="RelayServer.host"/>).</summary>
        public string host;
        public int port;
        public string roomName;
        public RelayUsage usage;
        /// <summary>Optional WebRTC signaling endpoint. Older relays leave this empty.</summary>
        public string webRtcUrl;
        [Obsolete]
        public int udpPort;
        public int udpPortV2;
        /// <summary>The room's host migration generation; see <see cref="hasMigrationGeneration"/>.</summary>
        public int migrationGeneration;
        /// <summary>False for relays that do not report a generation.</summary>
        [NonSerialized] public bool hasMigrationGeneration;
    }

    /// <summary>
    /// The relay refused a host migration request for a reason the caller can act on. Known codes:
    /// <c>host_connected</c> (a claim without authorization while the host is still connected; for a lost host the
    /// relay has not noticed yet), <c>generation_mismatch</c> (someone else claimed first), <c>invalid_secret</c>
    /// (not a secret of the room, or an authorization that was used, expired or issued for another player) and
    /// <c>invalid_host_secret</c>.
    /// </summary>
    public sealed class RelayMigrationRejectedException : Exception
    {
        public readonly string code;

        /// <summary>The room's migration generation when the relay refused, when it reported one.</summary>
        public readonly int? generation;

        public RelayMigrationRejectedException(string code, string message, int? generation = null) : base(message)
        {
            this.code = code;
            this.generation = generation;
        }
    }

    [UsedImplicitly]
    [Serializable]
    public struct ClientJoinInfo
    {
        public bool ssl;
        public string secret;
        public string host;
        public int port;
        /// <summary>See <see cref="HostJoinInfo.roomName"/>.</summary>
        public string roomName;
        public RelayUsage usage;
        /// <summary>Optional WebRTC signaling endpoint. Older relays leave this empty.</summary>
        public string webRtcUrl;
        [Obsolete]
        public int udpPort;
        public int udpPortV2;
        /// <summary>The room's host migration generation; see <see cref="hasMigrationGeneration"/>.</summary>
        public int migrationGeneration;
        /// <summary>False for relays that do not report a generation.</summary>
        [NonSerialized] public bool hasMigrationGeneration;
    }

    /// <summary>A relay room's host migration state, as the relay reports it.</summary>
    [UsedImplicitly]
    [Serializable]
    public struct MigrationJoinInfo
    {
        public bool ssl;
        /// <summary>The host secret after a claim; the client secret when read with the current state.</summary>
        public string secret;
        public string host;
        public int port;
        public int udpPortV2;
        public string roomName;
        /// <summary>Increases with every claim; pass the value you saw to make a claim fail if someone else claimed first.</summary>
        public int generation;
        public string fencingToken;
        public string promotedPlayerId;
    }

    public static class PurrTransportUtils
    {
        static async Task<string> Get([UsedImplicitly] string url)
        {
#if UNITY_WEB
            using var request = UnityWebRequest.Get(url);
            request.SetRequestHeader("Cache-Control", "no-cache");
            request.useHttpContinue = false;
            var response = await request.SendWebRequest();
            return response.webRequest.downloadHandler.text;

#else
            throw new NotSupportedException("You need the `com.unity.modules.unitywebrequest` package to use this.");
#endif
        }

        public static async Task<T> Retry<T>(int count, Func<Task<T>> action, CancellationTokenSource cts = null)
        {
            Exception lastException = null;
            for (var i = 0; i < count; i++)
            {
                if (cts is { IsCancellationRequested: true })
                    throw new OperationCanceledException(cts.Token);

                if (i > 0)
                    await UnityLatestUpdate.WaitSeconds(1f);
                try
                {
                    return await action();
                }
                catch (RelayRefusedException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    lastException = e;
                }
            }

            if (lastException == null)
                throw new Exception("Failed to retry.");
            throw lastException;
        }

        [Serializable]
        private class BalancerErrorBody
        {
            public string error;
            public string code;
            public RelayUsage usage;
        }

#if UNITY_WEB
        private static string FailureText(UnityWebRequest request)
        {
            string text = request.downloadHandler?.text;
            return string.IsNullOrEmpty(text) ? request.error : text;
        }
#endif

        private static Exception BalancerFailure(string what, string text, bool allocationConflict = false)
        {
            if (!string.IsNullOrEmpty(text) && text.TrimStart().StartsWith("{"))
            {
                try
                {
                    var body = JsonUtility.FromJson<BalancerErrorBody>(text);
                    if (body != null && !string.IsNullOrEmpty(body.error))
                    {
                        if (allocationConflict && (body.code == "room_in_use" || body.code == "room_already_registered"))
                            return new RelayRefusedException(body.code, $"{what}: {body.error}", null);
                        if (body.code == "players_exceeded" || body.code == "traffic_exceeded")
                            return new RelayRefusedException(body.code, $"{what}: {body.error}", body.usage);
                        return new Exception($"{what}: {body.error}");
                    }
                }
                catch
                {
                    // ignore
                }
            }
            return new Exception($"{what}: {text}");
        }

        internal static async Task<ClientJoinInfo> Join(string server, string roomName, CancellationTokenSource cts, string projectKey = null)
        {
            return await Retry<ClientJoinInfo>(10, () => ActualClientJoinInfo(server, roomName, projectKey), cts);
        }

        /// <summary>The balancer is one from before Local Discovery: a refusal with this code is not retried.</summary>
        internal const string NoLocalDiscoveryCode = "no_local_discovery";
        internal const string NoLocalDiscovery = "This Master Server has no Local Discovery, and this PurrTransport has no Room Name " +
            "to use instead. Set the same Room Name on the host and on its clients.";

        /// <summary>How long a client with Local Discovery waits for this machine's host to be in its room.</summary>
        internal const float LocalDiscoveryWaitSeconds = 60f;

        [Serializable]
        private struct DiscoveredRoom
        {
            public string name;
        }

        /// <summary>
        /// Local Discovery: tells the balancer which room this machine hosts now, so its clients find it
        /// without a name. Called before the room is allocated.
        /// </summary>
        internal static async Task AnnounceRoom(string server, string tag, string roomName, CancellationTokenSource cts, string projectKey = null)
        {
            await Retry<string>(10, () => DiscoveryRequest(server, "announce", tag, roomName, null, false, projectKey), cts);
        }

        /// <summary>
        /// Local Discovery: the room this machine hosts now, waiting for its host to be in it while
        /// <paramref name="waiting"/> answers true. <paramref name="last"/> is the room this client was in
        /// before, which is still found while it exists.
        /// </summary>
        internal static async Task<string> FindRoom(string server, string tag, string last, bool consensus, Func<bool> waiting, string projectKey = null)
        {
            Exception failure = null;
            for (float waited = 0f; waited < LocalDiscoveryWaitSeconds;)
            {
                if (!waiting())
                    throw new OperationCanceledException();

                try
                {
                    var found = await DiscoveryRequest(server, "find", tag, null, last, consensus, projectKey);
                    if (!string.IsNullOrEmpty(found))
                        return found;
                    failure = null;
                }
                catch (RelayRefusedException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    failure = e;
                }

                // Every second at first, for a host started a moment later; then half as often.
                float pause = waited < 10f ? 1f : 2f;
                await UnityLatestUpdate.WaitSeconds(pause);
                waited += pause;
            }

            if (!waiting())
                throw new OperationCanceledException();

            throw failure ?? new Exception(
                $"Local Discovery found no room hosted from this machine in {LocalDiscoveryWaitSeconds:0} seconds. " +
                "Start the host (StartHost or StartServer) in an editor or a build made on this machine, with the same " +
                "linked project and Hosting Mode. To join a room hosted elsewhere, turn Local Discovery off on " +
                "PurrTransport and set Room Name to the host's.");
        }

        /// <summary>Announce answers nothing; find answers the room's name, or null while there is none.</summary>
        private static async Task<string> DiscoveryRequest(string server, string what, string tag, string roomName,
            string last, bool consensus, string projectKey)
        {
#if UNITY_WEB
            if (!server.EndsWith("/"))
                server += "/";

            using var request = UnityWebRequest.Get($"{server}discovery/{what}");
            request.timeout = 10;
            request.useHttpContinue = false;
            request.SetRequestHeader("Cache-Control", "no-cache");
            request.SetRequestHeader("tag", tag);
            if (!string.IsNullOrEmpty(roomName))
                request.SetRequestHeader("name", roomName);
            if (!string.IsNullOrEmpty(last))
                request.SetRequestHeader("last", last);
            if (consensus)
                request.SetRequestHeader("hosting", "consensus");
            SetProjectKey(request, projectKey);
            await request.SendWebRequest();

            if (request.result == UnityWebRequest.Result.Success)
                return roomName == null ? JsonUtility.FromJson<DiscoveredRoom>(request.downloadHandler.text).name : null;

            if (request.responseCode == 404)
            {
                // The balancer says so when it simply has no room yet. Any other 404 is one without discovery.
                var text = request.downloadHandler?.text;
                if (roomName == null && text != null && text.Contains("\"no_room\""))
                    return null;
                throw new RelayRefusedException(NoLocalDiscoveryCode, NoLocalDiscovery, null);
            }

            throw BalancerFailure(roomName == null ? "Failed to find this machine's room" : "Failed to announce this machine's room",
                FailureText(request));
#else
            throw new NotSupportedException("You need the `com.unity.modules.unitywebrequest` package to use this.");
#endif
        }

        internal static async Task<bool> RoomExistsAsync(string server, string roomName, string projectKey = null)
        {
            try
            {
                await ActualClientJoinInfo(server, roomName, projectKey);
                return true;
            }
            catch
            {
                return false;
            }
        }

        static void SetProjectKey([UsedImplicitly] object request, string projectKey)
        {
#if UNITY_WEB
            if (!string.IsNullOrWhiteSpace(projectKey) && request is UnityWebRequest webRequest)
                webRequest.SetRequestHeader("project_key", projectKey.Trim());
#endif
        }

        private static async Task<ClientJoinInfo> ActualClientJoinInfo(string server, string roomName, string projectKey = null)
        {
#if UNITY_WEB
            if (!server.EndsWith("/"))
                server += "/";

            var url = $"{server}join";
            using var request = UnityWebRequest.Get(url);
            request.useHttpContinue = false;
            request.SetRequestHeader("name", roomName);
            request.SetRequestHeader("Cache-Control", "no-cache");
            SetProjectKey(request, projectKey);
            var response = await request.SendWebRequest();

            if (response.webRequest.result != UnityWebRequest.Result.Success)
                throw BalancerFailure("Failed to join room", FailureText(response.webRequest));

            var text = response.webRequest.downloadHandler.text;
            var res = JsonUtility.FromJson<ClientJoinInfo>(text);
            res.hasMigrationGeneration = text.Contains("\"migrationGeneration\"");
            return res;
#else
            throw new NotSupportedException("You need the `com.unity.modules.unitywebrequest` package to use this.");
#endif
        }

        /// <summary>
        /// Claims a relay room whose host is gone: the claimer becomes its host. Every secret of the room rotates, so
        /// the other clients rejoin with fresh join details. Fails when <paramref name="expectedGeneration"/> is
        /// given and another client claimed first.
        /// </summary>
        internal static Task<MigrationJoinInfo> ClaimMigration(string server, string relayRoomName, string claimSecret,
            string promotedPlayerId, int? expectedGeneration, CancellationToken cancellationToken = default,
            string projectKey = null)
        {
            return MigrationRequest<MigrationJoinInfo>(server, "migration/claim", relayRoomName, claimSecret, null,
                promotedPlayerId, expectedGeneration, cancellationToken, projectKey);
        }

        /// <summary>Reads a relay room's migration state.</summary>
        internal static Task<MigrationJoinInfo> GetMigrationState(string server, string relayRoomName, string projectKey = null)
        {
            return MigrationRequest<MigrationJoinInfo>(server, "migration/current", relayRoomName, null, null, null, null,
                default, projectKey);
        }

        [Serializable]
        internal struct MigrationAuthorization
        {
            public string authorization;
            public int generation;
            public int expiresInSeconds;
        }

        /// <summary>
        /// The room's host lets <paramref name="promotedPlayerId"/> claim the room once while the host is still
        /// connected (a graceful handoff). Relays without host migration support reject it.
        /// </summary>
        internal static Task<MigrationAuthorization> AuthorizeMigration(string server, string relayRoomName,
            string hostSecret, string promotedPlayerId, CancellationToken cancellationToken = default,
            string projectKey = null)
        {
            return MigrationRequest<MigrationAuthorization>(server, "migration/authorize", relayRoomName, null, hostSecret,
                promotedPlayerId, null, cancellationToken, projectKey);
        }

        [Serializable]
        private class MigrationErrorBody
        {
            public string error;
            public string code;
            public int generation;
        }

        private static Exception MigrationFailure(string path, string text)
        {
            if (!string.IsNullOrEmpty(text) && text.TrimStart().StartsWith("{"))
            {
                try
                {
                    var body = JsonUtility.FromJson<MigrationErrorBody>(text);
                    if (body != null && !string.IsNullOrEmpty(body.code))
                        return new RelayMigrationRejectedException(body.code, body.error ?? body.code,
                            text.Contains("\"generation\"") ? body.generation : (int?)null);
                }
                catch
                {
                    // ignore
                }
            }

            return BalancerFailure($"Relay {path} failed", text);
        }

        private static async Task<T> MigrationRequest<T>(string server, string path, string relayRoomName,
            string claimSecret, string hostSecret, string promotedPlayerId, int? expectedGeneration,
            CancellationToken cancellationToken = default, string projectKey = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
#if UNITY_WEB
            if (!server.EndsWith("/"))
                server += "/";

            using var request = UnityWebRequest.Get($"{server}{path}");
            request.useHttpContinue = false;
            request.SetRequestHeader("Cache-Control", "no-cache");
            request.SetRequestHeader("name", relayRoomName);
            SetProjectKey(request, projectKey);
            if (!string.IsNullOrEmpty(claimSecret))
                request.SetRequestHeader("migration_secret", claimSecret);
            if (!string.IsNullOrEmpty(hostSecret))
                request.SetRequestHeader("host_secret", hostSecret);
            if (!string.IsNullOrEmpty(promotedPlayerId))
                request.SetRequestHeader("promoted_player_id", promotedPlayerId);
            if (expectedGeneration.HasValue)
                request.SetRequestHeader("expected_generation", expectedGeneration.Value.ToString());

            // Aborting only stops waiting: a request the relay already received still takes effect there.
            UnityWebRequestAsyncOperation response;
            using (cancellationToken.Register(() => request.Abort()))
                response = await request.SendWebRequest();
            cancellationToken.ThrowIfCancellationRequested();

            if (response.webRequest.result != UnityWebRequest.Result.Success)
                throw MigrationFailure(path, response.webRequest.downloadHandler.text);

            return JsonUtility.FromJson<T>(response.webRequest.downloadHandler.text);
#else
            await Task.CompletedTask;
            throw new NotSupportedException("You need the `com.unity.modules.unitywebrequest` package to use this.");
#endif
        }

        // Only a typed allocation refusal ends retries. An older balancer's
        // response, a transport error or an unrelated 409 stays retryable.
        internal static Exception AllocationFailure(long status, string text) =>
            BalancerFailure("Failed to allocate room", text, status == 409);

        internal static async Task<HostJoinInfo> Alloc(string server, string region, string roomName, CancellationTokenSource cts, string projectKey = null)
        {
            return await Retry<HostJoinInfo>(10, () => ActualAlloc(server, region, roomName, projectKey), cts);
        }

        private static async Task<HostJoinInfo> ActualAlloc(string server, string region, string roomName, string projectKey = null)
        {
            if (!server.EndsWith("/"))
                server += "/";
#if UNITY_WEB
            var url = $"{server}allocate_ws";

            using var request = UnityWebRequest.Get(url);
            // The last type asks for the room's own host: a busy region has relays with an address of their own.
            request.SetRequestHeader("Accept", "application/json, application/vnd.purrnet.room-conflict+json, application/vnd.purrnet.relay-host+json");
            request.useHttpContinue = false;
            request.SetRequestHeader("Cache-Control", "no-cache");
            request.SetRequestHeader("region", region);
            request.SetRequestHeader("name", roomName);
            SetProjectKey(request, projectKey);
            var response = await request.SendWebRequest();

            if (response.webRequest.result != UnityWebRequest.Result.Success)
                throw AllocationFailure(response.webRequest.responseCode, FailureText(response.webRequest));

            var text = response.webRequest.downloadHandler.text;
            var res = JsonUtility.FromJson<HostJoinInfo>(text);
            res.hasMigrationGeneration = text.Contains("\"migrationGeneration\"");
            return res;
#else
            throw new NotSupportedException("You need the `com.unity.modules.unitywebrequest` package to use this.");
#endif
        }

        static async Task<float> PingInMS([UsedImplicitly] string url)
        {
            return await Retry<float>(10, () => ActualPing(url));
        }

        /// <summary>
        /// HTTP round trip to a relay's API endpoint in milliseconds, for comparing
        /// regions without allocating or joining a room.
        /// </summary>
        public static async Task<float> PingRelayAsync(RelayServer server)
        {
            var url = $"{server.apiEndpoint}/ping";
            await ActualPing(url);
            var first = await ActualPing(url);
            var second = await ActualPing(url);
            return Math.Min(first, second) * 1000f;
        }

        private static async Task<float> ActualPing(string url)
        {
#if UNITY_WEB
            using var request = UnityWebRequest.Get(url);
            request.timeout = 5;
            request.SetRequestHeader("Cache-Control", "no-cache");
            request.useHttpContinue = false;
            var watch = Stopwatch.StartNew();
            await request.SendWebRequest();
            watch.Stop();
            if (request.result != UnityWebRequest.Result.Success)
                throw new Exception($"Failed to ping relay '{url}': {request.error} (HTTP {request.responseCode}).");
            return (float)watch.Elapsed.TotalSeconds;
#else
            throw new NotSupportedException("You need the `com.unity.modules.unitywebrequest` package to use this.");
#endif
        }

        public static async Task<Relayers> GetRelayServersAsync(string server)
        {
            return await Retry<Relayers>(10, () => ActualGetRelayServersAsync(server));
        }

        public static async Task<Relayers> ActualGetRelayServersAsync(string server)
        {
            if (!server.EndsWith("/"))
                server += "/";

            string master = $"{server}servers";
            var response = await Get(master);
            if (string.IsNullOrEmpty(response))
                return default;
            return JsonUtility.FromJson<Relayers>(response);
        }

        const string REGION_ORDER_KEY = "PurrNet.RegionOrder.";
        static readonly Dictionary<string, RelayServer[]> _regionOrders = new Dictionary<string, RelayServer[]>();
        static readonly Dictionary<string, long> _refreshed = new Dictionary<string, long>();

        static bool TryRecallRegions(string masterServer, out RelayServer[] servers)
        {
            if (_regionOrders.TryGetValue(masterServer, out servers))
                return true;
#if UNITY_EDITOR
            var json = UnityEditor.SessionState.GetString(REGION_ORDER_KEY + masterServer, null);
            if (!string.IsNullOrEmpty(json))
            {
                servers = JsonUtility.FromJson<Relayers>(json).servers;
                if (servers != null && servers.Length > 0)
                {
                    _regionOrders[masterServer] = servers;
                    return true;
                }
            }
#endif
            return false;
        }

        static void RememberRegions(string masterServer, RelayServer[] servers)
        {
            _regionOrders[masterServer] = servers;
#if UNITY_EDITOR
            UnityEditor.SessionState.SetString(REGION_ORDER_KEY + masterServer,
                JsonUtility.ToJson(new Relayers { servers = servers }));
#endif
        }

        static void ForgetRegions(string masterServer)
        {
            _regionOrders.Remove(masterServer);
#if UNITY_EDITOR
            UnityEditor.SessionState.EraseString(REGION_ORDER_KEY + masterServer);
#endif
        }

        const double REFRESH_DELAY_SECONDS = 3;
        const double REFRESH_INTERVAL_SECONDS = 15;

        static async void RefreshRegions(string masterServer)
        {
            // A time rather than a flag: leaving play mode ends a refresh with nothing said.
            var now = Stopwatch.GetTimestamp();
            if (_refreshed.TryGetValue(masterServer, out var last) &&
                (now - last) / (double)Stopwatch.Frequency < REFRESH_INTERVAL_SECONDS)
                return;
            _refreshed[masterServer] = now;

            try
            {
                // A room is being opened in the remembered region meanwhile: it goes first.
                var waited = Stopwatch.StartNew();
                while (Application.isPlaying && waited.Elapsed.TotalSeconds < REFRESH_DELAY_SECONDS)
                    await UnityLatestUpdate.NextUpdate();
                await StartRegionRace(masterServer);
            }
            catch
            {
                ForgetRegions(masterServer);
            }
        }

        public static async Task<RelayServer> GetRelayServerAsync(string masterServer, CancellationTokenSource cts)
        {
            if (TryRecallRegions(masterServer, out var remembered))
            {
                RefreshRegions(masterServer);
                return remembered[0];
            }

            return await Retry<RelayServer>(10, () => ActualGetRelayServerAsync(masterServer), cts);
        }

        /// <summary>The relay of the region that answers first, asked now.</summary>
        public static async Task<RelayServer> ActualGetRelayServerAsync(string masterServer)
        {
            return (await StartRegionRace(masterServer)).order[0];
        }

        /// <summary>
        /// Every region is asked once, all at the same moment, so the first to answer is the nearest: a relay keeps
        /// no connection open after a ping, and each one takes the same few round trips. The others are heard
        /// as they come, for the next room.
        /// </summary>
        sealed class RegionRace
        {
            // After a frame this long several answers are waiting at once and their order says nothing.
            const float LONG_FRAME_SECONDS = 0.1f;

            readonly RelayServer[] _listed;
            readonly List<RelayServer> _answered = new List<RelayServer>();
            readonly TaskCompletionSource<bool> _first = new TaskCompletionSource<bool>();
            readonly Stopwatch _watch = Stopwatch.StartNew();
            double _firstSeconds;
            int _failed;

            public Action onFinished;

            public int answered => _answered.Count;
            public bool finished => _answered.Count + _failed == _listed.Length;

            /// <summary>The regions that answered, nearest first, then the others as listed.</summary>
            public RelayServer[] order
            {
                get
                {
                    var servers = new List<RelayServer>(_answered);
                    foreach (var server in _listed)
                    {
                        if (!_answered.Exists(other => other.apiEndpoint == server.apiEndpoint))
                            servers.Add(server);
                    }
                    return servers.ToArray();
                }
            }

            public RegionRace(RelayServer[] servers)
            {
                _listed = servers;
#if UNITY_WEBGL && !UNITY_EDITOR
                _ = HearInBrowser();
#else
                foreach (var server in servers)
                    _ = Hear(server);
#endif
            }

            void Answered(RelayServer server)
            {
                if (_answered.Count == 0) _firstSeconds = _watch.Elapsed.TotalSeconds;
                _answered.Add(server);
                _first.TrySetResult(true);
                if (finished) onFinished?.Invoke();
            }

            void Failed(Exception error)
            {
                ++_failed;
                if (!finished) return;
                if (_answered.Count == 0) _first.TrySetException(new Exception("No relay server answered a ping.", error));
                else onFinished?.Invoke();
            }

#if UNITY_WEBGL && !UNITY_EDITOR
            async Task HearInBrowser()
            {
                var heard = new bool[_listed.Length];
                try
                {
                    await PingInBrowserAsync(_listed, 1, (i, result) =>
                    {
                        heard[i] = true;
                        if (string.IsNullOrEmpty(result.error)) Answered(_listed[i]);
                        else Failed(new Exception(result.error));
                    });
                }
                catch (Exception e)
                {
                    foreach (var one in heard)
                        if (!one) Failed(e);
                }
            }
#else
            async Task Hear(RelayServer server)
            {
                try
                {
                    await ActualPing($"{server.apiEndpoint}/ping");
                }
                catch (Exception e)
                {
                    Failed(e);
                    return;
                }
                Answered(server);
            }
#endif

            public async Task FirstAnswer()
            {
                await _first.Task;
                if (!Application.isPlaying || Time.unscaledDeltaTime < LONG_FRAME_SECONDS)
                    return;

                await UnityLatestUpdate.NextUpdate();
                if (_answered.Count < 2)
                    return;

                var tied = _answered.ToArray();
                var again = new RegionRace(tied);
                try
                {
                    await again._first.Task;
                }
                catch
                {
                    return;
                }
                var nearest = again._answered[0];
                _answered.RemoveAll(server => server.apiEndpoint == nearest.apiEndpoint);
                _answered.Insert(0, nearest);
            }

            /// <summary>Waits for a second region, for as long again as the first took: where to go if that one is full.</summary>
            public async Task SecondAnswer()
            {
                while (_answered.Count < 2 && !finished && _watch.Elapsed.TotalSeconds < _firstSeconds * 2)
                    await UnityLatestUpdate.NextUpdate();
            }
        }

        static async Task<RegionRace> StartRegionRace(string masterServer)
        {
            var listed = (await ActualGetRelayServersAsync(masterServer)).servers;
            if (listed == null || listed.Length == 0)
                throw new Exception("The master server returned no relay servers.");

            // Until all have answered again, the others stand as they answered last.
            if (TryRecallRegions(masterServer, out var before))
            {
                int Place(RelayServer server)
                {
                    var at = Array.FindIndex(before, other => other.apiEndpoint == server.apiEndpoint);
                    return at < 0 ? before.Length : at;
                }
                listed = listed.OrderBy(Place).ToArray();
            }

            var race = new RegionRace(listed);
            await race.FirstAnswer();
            RememberRegions(masterServer, race.order);
            if (!race.finished)
                race.onFinished = () => RememberRegions(masterServer, race.order);
            return race;
        }

        public struct RelayMeasurement
        {
            public RelayServer server;
            public float milliseconds;
            public Exception error;
        }

        public static async Task<List<RelayMeasurement>> MeasureRelayServersAsync(string masterServer)
        {
            if (!masterServer.EndsWith("/"))
                masterServer += "/";

            var servers = await GetRelayServersAsync(masterServer);
            if (servers.servers == null || servers.servers.Length == 0)
                throw new Exception("The master server returned no relay servers.");

            return await MeasureRelayServersAsync(servers.servers);
        }

        /// <summary>
        /// Every region of the master server: the nearest first, then the others as they answered, then those not
        /// heard from yet as listed. The order found last is used while a new one is found for the next room.
        /// </summary>
        internal static async Task<string[]> RegionsNearestFirst(string masterServer, CancellationTokenSource cts)
        {
            if (TryRecallRegions(masterServer, out var servers))
            {
                RefreshRegions(masterServer);
            }
            else
            {
                servers = await Retry<RelayServer[]>(10, async () =>
                {
                    var race = await StartRegionRace(masterServer);
                    await race.SecondAnswer();
                    return race.order;
                }, cts);
            }

            var regions = new List<string>(servers.Length);
            foreach (var server in servers)
            {
                if (!string.IsNullOrEmpty(server.region) && !regions.Contains(server.region))
                    regions.Add(server.region);
            }
            return regions.ToArray();
        }

        static async Task<List<RelayMeasurement>> MeasureRelayServersAsync(RelayServer[] servers)
        {
#if !UNITY_WEBGL || UNITY_EDITOR
            var tasks = new List<Task<RelayMeasurement>>(servers.Length);
            foreach (var server in servers)
                tasks.Add(MeasureOneAsync(server));
            return new List<RelayMeasurement>(await Task.WhenAll(tasks));
#else
            var results = new List<RelayMeasurement>(servers.Length);
            foreach (var server in servers)
                results.Add(new RelayMeasurement { server = server });
            await PingInBrowserAsync(servers, 3, (i, result) =>
            {
                var entry = results[i];
                if (string.IsNullOrEmpty(result.error)) entry.milliseconds = result.ms;
                else entry.error = new Exception(result.error);
                results[i] = entry;
            });
            return results;
#endif
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport("__Internal")] private static extern int PurrRelayPing_Start(string urlsJson, int pings);
        [DllImport("__Internal")] private static extern IntPtr PurrRelayPing_Poll(int id);
        [DllImport("__Internal")] private static extern void PurrRelayPing_Free(IntPtr ptr);

        [Serializable] private class BrowserPingUrls { public string[] urls; }
        [Serializable] private class BrowserPingResult { public int index; public float ms; public string error; }
        [Serializable] private class BrowserPingResults { public BrowserPingResult[] results; }

        // Tells of each server's ping as it is answered, and returns when all have been.
        private static async Task PingInBrowserAsync(RelayServer[] servers, int pings, Action<int, BrowserPingResult> heard)
        {
            var urls = new string[servers.Length];
            for (var i = 0; i < servers.Length; i++)
                urls[i] = $"{servers[i].apiEndpoint}/ping";

            var id = PurrRelayPing_Start(JsonUtility.ToJson(new BrowserPingUrls { urls = urls }), pings);
            const double TIMEOUT_SECONDS = 15;
            var waited = Stopwatch.StartNew();
            for (var left = servers.Length; left > 0;)
            {
                var ptr = PurrRelayPing_Poll(id);
                if (ptr == IntPtr.Zero)
                {
                    if (waited.Elapsed.TotalSeconds > TIMEOUT_SECONDS)
                        throw new TimeoutException("Relay measurement did not complete in the browser.");
                    await UnityLatestUpdate.NextUpdate();
                    continue;
                }

                string json;
                try { json = Marshal.PtrToStringUTF8(ptr); }
                finally { PurrRelayPing_Free(ptr); }

                foreach (var result in JsonUtility.FromJson<BrowserPingResults>(json).results)
                {
                    --left;
                    heard(result.index, result);
                }
            }
        }
#endif

        static async Task<RelayMeasurement> MeasureOneAsync(RelayServer server)
        {
            var entry = new RelayMeasurement { server = server };
            try
            {
                entry.milliseconds = await PingRelayAsync(server);
            }
            catch (Exception e)
            {
                entry.error = e;
            }
            return entry;
        }
    }
}
