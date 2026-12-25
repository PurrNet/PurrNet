using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JamesFrowen.SimpleWeb;
using JetBrains.Annotations;
using LiteNetLib;
using PurrNet.Logging;
using UnityEngine;

namespace PurrNet.Transports
{
    [AddComponentMenu("PurrNet/Transport/Purr Transport")]
    public partial class PurrTransport : GenericTransport, ITransport
    {
        enum SERVER_PACKET_TYPE : byte
        {
            SERVER_CLIENT_CONNECTED = 0,
            SERVER_CLIENT_DISCONNECTED = 1,
            SERVER_CLIENT_DATA = 2,
            SERVER_AUTHENTICATED = 3,
            SERVER_AUTHENTICATION_FAILED = 4,
            SERVER_PIPE_AUTHENTICATED = 5,
            SERVER_NAT_INTRODUCE = 6,
            SERVER_WEBRTC_SIGNAL = 7,
            SERVER_HOST_VIEW = 8
        }

        enum HOST_PACKET_TYPE : byte
        {
            SEND_KEEPALIVE = 0,
            SEND_ONE = 1,
            KICK_PLAYER = 2,
            WEBRTC_SIGNAL = 3,
            RECORD_ONE = 4,
            /// <summary>
            /// What the host's own client sends its server, for the relay to keep and nobody to receive:
            /// [source int32][delivery][payload]. Sent only to a relay whose SERVER_HOST_VIEW says it takes it.
            /// </summary>
            RECORD_FROM = 5
        }

        [Serializable, UsedImplicitly]
        private struct ClientAuthenticate
        {
            public string roomName;
            public string clientSecret;
            public bool nat;
            public bool webRtcP2P;
            public string build;
            public string tag;
            public bool hostView;
        }

        /// <summary>
        /// Which build of the game this process is, as it tells the relay when it signs in to a room. Tools that read
        /// relay data (PurrServices) set it; PurrNet only passes it on. Empty tells the relay nothing.
        /// </summary>
        public static string relaySignInBuild { get; set; }

        /// <summary>
        /// A name for this process's relay connections, sent with every sign-in next to
        /// <see cref="relaySignInBuild"/>, so a tool can tell which connection of a room was this process.
        /// Empty tells the relay nothing.
        /// </summary>
        public static string relaySignInTag { get; set; }

        static string SignInValue(string value) =>
            string.IsNullOrWhiteSpace(value) ? null : value.Length > 64 ? value.Substring(0, 64) : value;

        private enum HostingMode { PlayerHosted = 0, Consensus = 1 }
#if PURRNET_CHEETAH || PURRNET_SIMULATION
        private const HostingMode NewHostingMode = HostingMode.Consensus;
#else
        private const HostingMode NewHostingMode = HostingMode.PlayerHosted;
#endif
        // Leave the serialized default at zero. Old scenes and prefabs with no
        // _hostingMode must deserialize as Player Hosted, even with Cheetah.
        [SerializeField, HideInInspector] private HostingMode _hostingMode;
        [NonSerialized] private bool _hasHostingMode;

        // Leave the serialized default off, like the hosting mode's: a scene saved before
        // Local Discovery keeps hosting and joining the Room Name it has.
        [SerializeField, HideInInspector] private bool _localDiscovery;
        // The room Local Discovery made up or found for this transport, still found for it while it exists.
        [NonSerialized] private string _localRoom;
        // Set by NetworkManager while this client moves to a new host of its room. Discovery could find another room
        // this machine's tag has, a different match, so the client goes back to the room it was in.
        [NonSerialized] internal bool keepRoomForTransfer;
        // The Room Name as it was before Local Discovery wrote over it, for a balancer that has no discovery.
        [NonSerialized] private string _namedRoom;

        // Runtime AddComponent skips Reset. Commit the new-component default
        // when enabled or first serialized (including an inactive GameObject).
        private void InitializeHostingMode()
        {
            if (_hasHostingMode) return;
            _hostingMode = NewHostingMode;
            _localDiscovery = true;
            _hasHostingMode = true;
        }

        /// <summary>
        /// Hosts and clients started on this machine find each other with no room name: each host makes
        /// up a new room, and a client joins the room this machine hosts now, waiting for it if it starts
        /// first. A build looks for the rooms of the machine that built it. On for a new PurrTransport;
        /// setting <see cref="roomName"/> turns it off, since a name you choose is used as it is.
        /// With a direct local Consensus address there is no balancer to ask and Room Name is used, as it
        /// is with a balancer from before Local Discovery.
        /// </summary>
        public bool localDiscovery
        {
            get => !_hasHostingMode || _localDiscovery;
            set
            {
                InitializeHostingMode();
                _localDiscovery = value;
            }
        }

        private static string _localDiscoveryTag;

        /// <summary>
        /// What the balancer knows this machine's rooms by: the developer's own tag in the editor, the
        /// tag of the machine that made it in a build, and the device's where a build carries none.
        /// </summary>
        private static string LocalDiscoveryTag()
        {
            if (_localDiscoveryTag != null) return _localDiscoveryTag;
#if UNITY_EDITOR
            string tag = PurrNet.Utils.PurrLocalMachine.Tag();
#else
            PurrNet.Utils.ApplicationConstants.TryGet(PurrNet.Utils.PurrLocalMachine.ConstantKey, out string tag);
#endif
            if (string.IsNullOrEmpty(tag))
                tag = Hash128.Compute("PurrNet Local Discovery " + SystemInfo.deviceUniqueIdentifier).ToString();
            return _localDiscoveryTag = tag;
        }

        private void KeepNamedRoom()
        {
            if (_roomName != _localRoom) _namedRoom = _roomName;
        }

        /// <summary>A host with Local Discovery never reuses a name: its room can't collide with one that lingers.</summary>
        internal string NewLocalRoom()
        {
            KeepNamedRoom();
            return _roomName = _localRoom = Guid.NewGuid().ToString("N");
        }

        /// <summary>
        /// Tells the balancer which room this machine is about to host, and answers the room to host: the one
        /// made up, or with a balancer from before Local Discovery the Room Name, as hosts used then.
        /// </summary>
        internal async Task<string> AnnounceLocalRoom(CancellationTokenSource cancellation)
        {
            var room = _roomName;
            try
            {
                await PurrTransportUtils.AnnounceRoom(_masterServer, LocalDiscoveryTag(), room, cancellation, projectKey);
            }
            catch (RelayRefusedException e) when (e.code == PurrTransportUtils.NoLocalDiscoveryCode)
            {
                if (string.IsNullOrEmpty(_namedRoom) || cancellation.IsCancellationRequested || _roomName != room)
                    return room;
                _localRoom = null;
                return _roomName = _namedRoom;
            }
            return room;
        }

        /// <summary>
        /// Waits for the room this machine hosts now and makes it this transport's room. With a balancer
        /// from before Local Discovery that is the Room Name, as clients used then.
        /// </summary>
        internal async Task<string> FindLocalRoom(Func<bool> waiting)
        {
            KeepNamedRoom();
            string found;
            try
            {
                found = await PurrTransportUtils.FindRoom(_masterServer, LocalDiscoveryTag(), _localRoom, consensus, waiting, projectKey);
                if (waiting()) _roomName = _localRoom = found;
            }
            catch (RelayRefusedException e) when (e.code == PurrTransportUtils.NoLocalDiscoveryCode && !string.IsNullOrEmpty(_namedRoom))
            {
                found = _namedRoom;
                if (waiting())
                {
                    _localRoom = null;
                    _roomName = found;
                }
            }
            return found;
        }

        internal const string DefaultBalancerUrl = "https://purrtransport.purrservers.com/";
        internal const string ConsensusSetup = "Hosted consensus requires a project outside the editor. Link a free one in Tools/PurrNet/PurrServices " +
            "and build again, or set PurrTransport.projectKey to its public key (pk_pub_) before StartHost or StartClient.";
        internal const string ConsensusKey = "PurrTransport.projectKey isn't a public project key. Set it to the key that starts with pk_pub_ " +
            "on the project's page, or clear it to use the project linked in Tools/PurrNet/PurrServices.";
        internal const string ConsensusEndpoint = "Set Master Server under Advanced to the HTTPS balancer origin or http://127.0.0.1:<port>/ for local Consensus play.";

        internal static bool ConsensusAddress(string value, out Uri url, out bool routed)
        {
            routed = false;
            if (!Uri.TryCreate(value, UriKind.Absolute, out url) || url.Port <= 0 ||
                url.UserInfo.Length != 0 || url.Fragment.Length != 0 || url.Query.Length != 0 ||
                !url.IsWellFormedOriginalString()) return false;
            if (url.Scheme == "https")
            {
                routed = true;
                return url.AbsolutePath == "/";
            }
            if (url.Scheme != "http" || url.Host != "127.0.0.1") return false;
#if UNITY_EDITOR || PURR_CONSENSUS_PLAYER_TRIAL
            // Only the isolated batch fixture has a cleartext admission handler.
            if (Application.isBatchMode && url.AbsolutePath == "/consensus/")
            {
                routed = true;
                return true;
            }
#endif
            return url.AbsolutePath == "/";
        }

        internal static bool PublicProject(string key)
        {
            if (key == null || key.Length != 71 || !key.StartsWith("pk_pub_", StringComparison.Ordinal)) return false;
            for (int i = 7; i < key.Length; ++i)
                if (!(key[i] >= '0' && key[i] <= '9' || key[i] >= 'a' && key[i] <= 'f')) return false;
            return true;
        }

        internal bool ConsensusRoute(bool create, out int port, out (Uri balancer, string project, string region) route)
        {
            port = 0;
            route = default;
            if (!ConsensusAddress(_masterServer, out var url, out bool routed))
            {
                PurrLogger.LogError(ConsensusEndpoint);
                return false;
            }
            port = url.Port;
            if (!routed) return true;

            // With no project linked the editor still has rooms, apart from every project's. A build has none.
            var key = projectKey?.Trim() ?? "";
            if (key.Length == 0 ? !Application.isEditor : !PublicProject(key))
            {
                PurrLogger.LogError(key.Length == 0 ? ConsensusSetup : ConsensusKey);
                return false;
            }
#if UNITY_EDITOR || PURR_CONSENSUS_PLAYER_TRIAL
            var fixture = Environment.GetEnvironmentVariable("PURR_CONSENSUS_TEST_PROJECT");
            if (url.Scheme == "http" && (string.IsNullOrEmpty(fixture) || key.Length != 0 && key != fixture))
            {
                PurrLogger.LogError(ConsensusEndpoint);
                return false;
            }
#endif
            var selected = create ? _region?.Trim() : null;
            // Empty is Auto: the region that answers first is found as the room is created.
            if (!string.IsNullOrEmpty(selected) && !ValidConsensusRegion(selected))
            {
                PurrLogger.LogError("Region on PurrTransport isn't a region's name. Choose one from its list, or Auto (best region).");
                return false;
            }
            route = (url, key, selected);
            return true;
        }

        internal async Task<string[]> ConsensusRegions(CancellationTokenSource cancellation)
        {
            var regions = Array.FindAll(await PurrTransportUtils.RegionsNearestFirst(_masterServer, cancellation), ValidConsensusRegion);
            if (regions.Length == 0) throw new Exception("The master server returned no relay servers.");
            return regions;
        }

        static bool ValidConsensusRegion(string value)
        {
            if (value.Length > 128) return false;
            foreach (char c in value) if (c < ' ' || c > '~') return false;
            return true;
        }
        internal bool consensus => (_hasHostingMode ? _hostingMode : NewHostingMode) == HostingMode.Consensus;
        internal Action stopSimulation;
        // Existing adapters always used WebSocket. Newer ones report the
        // negotiated connection before raising the connected event.
        private ConnectionProtocol _consensusProtocol = ConnectionProtocol.WebSocket;

        internal void SimulationState(ConnectionState state)
        {
            if (state == ConnectionState.Connecting) _consensusProtocol = ConnectionProtocol.WebSocket;
            clientState = state;
        }

        [UnityEngine.Scripting.Preserve]
        private void ReportConsensusProtocol(int protocol)
        {
            if (consensus && _clientState == ConnectionState.Connecting && protocol is >= 1 and <= 3)
                _consensusProtocol = (ConnectionProtocol)protocol;
        }

        [SerializeField, HideInInspector] private string _masterServer = DefaultBalancerUrl;
        [SerializeField, HideInInspector] private string _roomName;
        [SerializeField, HideInInspector] private string _region;
        [SerializeField, HideInInspector] private string _host;
        private string _relayRoomName;
        [NonSerialized] private string _projectKeyOverride;

        [Header("Shared Settings")]
        [Tooltip("The amount of time in seconds before socket is disconnected due to no data being received.")]
        [SerializeField, HideInInspector] private float _timeoutInSeconds = 5f;

        // Keep the serialized name so existing scenes and prefab overrides retain their setting.
        [Tooltip("Connect players straight to the host when possible, so game traffic skips the relay. " +
                 "If a direct connection cannot be made, use the relay automatically.")]
        [SerializeField, HideInInspector] private bool _useNat;
        [SerializeField, HideInInspector] private float _natResolveTimeout = 8f;

        [SerializeField, HideInInspector] private NetworkSimulation _networkSimulation = NetworkSimulation.@default;

        public string region
        {
            get => _region;
            [Obsolete("Use SetServer() instead")]
            set => _region = value;
        }

        public string host
        {
            get => _host;
            [Obsolete("Use SetServer() instead")]
            set => _host = value;
        }

        /// <summary>The balancer URL shared by Player Hosted and Consensus. Local Consensus can use a direct loopback URL.</summary>
        public string masterServer
        {
            get => _masterServer;
            set => _masterServer = value;
        }

        /// <summary>
        /// The room to host or join. Setting a name turns <see cref="localDiscovery"/> off, so the name is
        /// used as it is on every machine. With Local Discovery on, this reads the room the last start
        /// made up or found.
        /// </summary>
        public string roomName
        {
            get => _roomName;
            set
            {
                InitializeHostingMode();
                _roomName = value;
                if (!string.IsNullOrEmpty(value)) _localDiscovery = false;
            }
        }

        /// <summary>
        /// The project key sent to the relay balancer. By default this is the project linked through
        /// PurrServices (Tools → PurrNet → PurrServices), the same project-wide setting every other
        /// PurrNet service uses: the Player Builds profile, or the Unity Editor override while it is
        /// enabled in the editor. Setting this property overrides it for this transport at runtime.
        /// With Player Hosted, an unlinked profile uses the shared test relay. Link a project in Player Builds
        /// for free production relay. Hosted consensus requires a public project key. Direct loopback consensus
        /// never reads a project key.
        /// </summary>
        public string projectKey
        {
            get => string.IsNullOrWhiteSpace(_projectKeyOverride) ? PurrServicesProjectLink.projectKey : _projectKeyOverride;
            set => _projectKeyOverride = value;
        }

        /// <summary>True when rooms will be opened under a PurrNet project rather than the anonymous relay.</summary>
        public bool hasProjectKey => !string.IsNullOrWhiteSpace(projectKey);

        /// <summary>The relay-side name of the current room (namespaced when a project key is set).</summary>
        public string relayRoomName => string.IsNullOrEmpty(_relayRoomName) ? _roomName : _relayRoomName;

        /// <summary>
        /// The linked project's player count, relay traffic and any configured limits as the
        /// balancer last reported it when this transport opened or joined a room.
        /// Null on the anonymous relay and before the first answer. Also set when
        /// the balancer refuses a room for being over a cap.
        /// </summary>
        public RelayUsage relayUsage { get; private set; }

        private void NoteRelayUsage(RelayUsage usage)
        {
            if (usage == null || !usage.isValid) return;
            relayUsage = usage;
            var players = usage.players;
            var traffic = usage.traffic;
            if (traffic.allowedBytes > 0 && traffic.usedBytes >= traffic.allowedBytes * 0.8)
                PurrLogger.LogError($"[PurrTransport] Relay traffic is near the configured limit for {traffic.month}: {usage}. Check your project's relay usage in the dashboard.");
            else if (players.allowed > 0 && players.used >= players.allowed * 0.8)
                PurrLogger.LogWarning($"[PurrTransport] Relay players near the project's limit: {usage}.");
        }

        private static string RelayNameOf(string returned, string requested) =>
            string.IsNullOrEmpty(returned) ? requested : returned;

        /// <summary>Attempt a direct connection when both players enable it. Configure before connecting.</summary>
        public bool attemptDirectConnection
        {
            get => _useNat;
            set => _useNat = value;
        }

        /// <summary>Compatibility alias for <see cref="attemptDirectConnection"/>.</summary>
        public bool useNat
        {
            get => attemptDirectConnection;
            set => attemptDirectConnection = value;
        }

        /// <summary>Whether a session uses the relay or a direct P2P connection.</summary>
        public enum SessionLink
        {
            /// <summary>No active session.</summary>
            None,
            /// <summary>Waiting for direct connection setup to choose P2P or relay.</summary>
            Resolving,
            /// <summary>Session is running over the relay.</summary>
            Relay,
            /// <summary>Session is running over a direct P2P link.</summary>
            P2P
        }

        public enum ConnectionProtocol
        {
            None,
            UDP,
            WebSocket,
            WebRTC
        }

        /// <summary>Client protocol, or None unless connected.</summary>
        public ConnectionProtocol clientConnectionProtocol => _clientState == ConnectionState.Connected
            ? (consensus ? _consensusProtocol : clientUsesDirectWebRtc ? ConnectionProtocol.WebRTC
                : GetConnectionProtocol(_clientP2pSession ? _p2pHostPeer : _relayClientPeer, _client))
            : ConnectionProtocol.None;

        /// <summary>Protocol of the local host-to-relay link, or None unless connected.</summary>
        public ConnectionProtocol hostConnectionProtocol => _listenerState == ConnectionState.Connected
            ? GetConnectionProtocol(_relayServerPeer, _server)
            : ConnectionProtocol.None;

        private ConnectionProtocol GetConnectionProtocol(NetPeer udpPeer, PurrWebClient webClient)
        {
            if (_isUsingUDP)
                return udpPeer?.ConnectionState == LiteNetLib.ConnectionState.Connected
                    ? ConnectionProtocol.UDP : ConnectionProtocol.None;
            if (webClient?.ConnectionState != ClientState.Connected)
                return ConnectionProtocol.None;
            return webClient.isWebRtc ? ConnectionProtocol.WebRTC : ConnectionProtocol.WebSocket;
        }

        /// <summary>Which link the local client's session is running over (relay vs direct P2P).</summary>
        public SessionLink clientSessionLink
        {
            get
            {
                if (_clientConnPending || (_webRtcHost != null && !_webRtcHost.decided))
                    return SessionLink.Resolving;
                if (_clientState != ConnectionState.Connected)
                    return SessionLink.None;
                return _clientP2pSession || clientUsesDirectWebRtc ? SessionLink.P2P : SessionLink.Relay;
            }
        }

        /// <summary>Number of host-side connections currently running over a direct P2P link.</summary>
        public int p2pConnectionCount => _p2pSessionConns.Count + WebRtcP2pConnectionCount;

        /// <summary>Remote endpoint of a native UDP P2P link to the host, or null for other routes.</summary>
        public string p2pHostEndpoint =>
            _clientP2pSession && _p2pHostPeer != null ? _p2pHostPeer.ToString() : null;

        /// <summary>Remote endpoint of a host-side native UDP P2P link, or null for other routes.</summary>
        public string GetP2pEndpoint(Connection conn)
        {
            return _p2pSessionConns.Contains(conn.connectionId) &&
                   _p2pPeersByConnId.TryGetValue(conn.connectionId, out var peer)
                ? peer.ToString()
                : null;
        }

        public void SetServer(RelayServer server)
        {
            _region = server.region;
            _host = server.host;
        }

        private bool _hasPreparedHostMigration;
        private string _lastListenFailure;
        private RelayServer _preparedHostMigrationServer;
        private HostJoinInfo _preparedHostMigrationJoinInfo;
        private string _preparedHostMigrationRoomName;

        public void PrepareHostMigration(RelayServer server, HostJoinInfo joinInfo, string roomName = null)
        {
            _preparedHostMigrationServer = server;
            _preparedHostMigrationJoinInfo = joinInfo;
            _preparedHostMigrationRoomName = string.IsNullOrWhiteSpace(roomName) ? _roomName : roomName;
            _hasPreparedHostMigration = true;
        }

        /// <summary>True when a host migration claim is waiting for the next StartServer.</summary>
        public bool hasPreparedHostMigration => _hasPreparedHostMigration;

        /// <summary>Drops a prepared host migration that will not be used.</summary>
        public void CancelPreparedHostMigration()
        {
            _hasPreparedHostMigration = false;
        }

        // The secret this peer joined the room with; the relay accepts it as proof of membership for a claim.
        private string currentRoomSecret =>
            !string.IsNullOrEmpty(_clientJoinInfo.secret) ? _clientJoinInfo.secret : _hostJoinInfo.secret;

        private int? _migrationGeneration;

        /// <summary>
        /// The room's host migration generation as last seen when joining or claiming, or null when the relay does
        /// not report one. <see cref="ClaimHostMigrationAsync"/> passes it on by default, so a claim fails if
        /// someone else claimed the room in between.
        /// </summary>
        public int? migrationGeneration => _migrationGeneration;

        /// <summary>
        /// True once the relay of this room reported a migration generation, which relays with the host-connected
        /// claim guard and /migration/authorize do. Older relays still allow a lost-host claim but cannot
        /// authorize a handoff.
        /// </summary>
        public bool relaySupportsHandoffAuthorization => _migrationGeneration.HasValue;

        /// <summary>Formats a player for the relay's promoted player field: the raw numeric id.</summary>
        public static string RelayPlayerId(PlayerID player) => player.id.value.ToString();

        /// <summary>
        /// Graceful handoff over the relay, on the current host: authorizes <paramref name="nominatedPlayer"/> to
        /// claim the room while this host is still connected. Send the returned authorization to that player, who
        /// passes it to <see cref="ClaimHostMigrationAsync"/>. It works once and expires after about a minute.
        /// </summary>
        public async Task<string> AuthorizeHostMigrationAsync(PlayerID nominatedPlayer,
            CancellationToken cancellationToken = default)
        {
            if (consensus) throw new InvalidOperationException("Consensus rooms have no player host to transfer.");
            if (string.IsNullOrEmpty(_hostJoinInfo.secret))
                throw new InvalidOperationException("Only the host of a relay room can authorize a handoff.");

            try
            {
                var authorized = await PurrTransportUtils.AuthorizeMigration(_masterServer, relayRoomName,
                    _hostJoinInfo.secret, RelayPlayerId(nominatedPlayer), cancellationToken, projectKey);
                _migrationGeneration = authorized.generation;
                return authorized.authorization;
            }
            catch (RelayMigrationRejectedException rejected) when (rejected.generation.HasValue)
            {
                _migrationGeneration = rejected.generation;
                throw;
            }
        }

        /// <summary>
        /// Reads the room's migration state from the relay, including the <see cref="MigrationJoinInfo.generation"/>
        /// to pass to <see cref="ClaimHostMigrationAsync"/>.
        /// </summary>
        public Task<MigrationJoinInfo> GetHostMigrationStateAsync()
        {
            if (consensus) return Task.FromException<MigrationJoinInfo>(
                new InvalidOperationException("Consensus rooms have no player host to transfer."));
            return PurrTransportUtils.GetMigrationState(_masterServer, relayRoomName, projectKey);
        }

        /// <summary>
        /// Fetches the room's current secret and <see cref="migrationGeneration"/> from the relay. Every claim rotates
        /// them, so a client that joined before the last one needs this before it can claim the room itself. Call it
        /// while the client is disconnected; connecting fetches them anyway.
        /// </summary>
        public async Task RefreshHostMigrationCredentialsAsync(CancellationToken cancellationToken = default)
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var joined = await PurrTransportUtils.Join(_masterServer, _roomName, cancellation, projectKey);
            cancellationToken.ThrowIfCancellationRequested();

            _clientJoinInfo = joined;
            _migrationGeneration = joined.hasMigrationGeneration ? joined.migrationGeneration : null;
            _relayRoomName = RelayNameOf(joined.roomName, _roomName);
        }

        /// <summary>
        /// Host migration over the relay: claims the room so this peer becomes its host, and prepares the next
        /// StartServer (NetworkManager.PromoteToServer) to take it over. Call it on the elected client only, while
        /// it still knows the room it joined. Every room secret rotates; the other clients reconnect with
        /// NetworkManager.TransferToNewServer, which fetches fresh join details.
        /// <para>Without <paramref name="authorization"/> the claim only succeeds once the old host is gone (a lost
        /// host); a graceful handoff passes the authorization from <see cref="AuthorizeHostMigrationAsync"/>.
        /// <paramref name="expectedGeneration"/> defaults to <see cref="migrationGeneration"/>, so the claim fails if
        /// someone else claimed first. Refusals throw <see cref="RelayMigrationRejectedException"/>.</para>
        /// </summary>
        public async Task<MigrationJoinInfo> ClaimHostMigrationAsync(PlayerID promotedPlayer, int? expectedGeneration = null,
            string authorization = null, CancellationToken cancellationToken = default)
        {
            if (consensus) throw new InvalidOperationException("Consensus rooms have no player host to transfer.");
            var secret = string.IsNullOrEmpty(authorization) ? currentRoomSecret : authorization;
            if (string.IsNullOrEmpty(secret))
                throw new InvalidOperationException("This PurrTransport never joined a relay room, so it cannot claim one.");

            var roomName = _roomName;
            MigrationJoinInfo claimed;
            try
            {
                claimed = await PurrTransportUtils.ClaimMigration(_masterServer, relayRoomName, secret,
                    RelayPlayerId(promotedPlayer), expectedGeneration ?? _migrationGeneration, cancellationToken, projectKey);
            }
            catch (RelayMigrationRejectedException rejected) when (rejected.generation.HasValue)
            {
                // A refusal still tells the current generation, so a retry fences against the right one.
                _migrationGeneration = rejected.generation;
                throw;
            }
            _migrationGeneration = claimed.generation;

            PrepareHostMigration(
                new RelayServer { host = string.IsNullOrEmpty(claimed.host) ? _host : claimed.host, region = _region },
                new HostJoinInfo
                {
                    ssl = claimed.ssl,
                    secret = claimed.secret,
                    port = claimed.port,
                    roomName = string.IsNullOrEmpty(claimed.roomName) ? relayRoomName : claimed.roomName,
                    udpPortV2 = claimed.udpPortV2
                },
                roomName);
            return claimed;
        }

        public bool hasRegionAndHost => !string.IsNullOrEmpty(_region) && !string.IsNullOrEmpty(_host);

        public NetworkSimulation networkSimulation
        {
            get => _networkSimulation;
            set
            {
                _networkSimulation = value;
                ApplySimulationSettings();
            }
        }

        public override bool isSupported => true;

        public override ITransport transport => this;

        private bool _isPipeMode;
        private int _pipeConnId;

        /// <summary>
        /// This client's connection ID on the relay (pipe mode only).
        /// </summary>
        public int pipeConnId => _pipeConnId;

        /// <summary>
        /// Whether this transport is connected in pipe mode.
        /// </summary>
        public bool isPipeMode => _isPipeMode;

        /// <summary>
        /// Data received from a pipe peer. Args: senderConnId, data.
        /// </summary>
        public event Action<int, ByteData> onPipeDataReceived;

        public event OnConnected onConnected;
        public event OnDisconnected onDisconnected;
        public event OnDataReceived onDataReceived;
        public event OnDataSent onDataSent;
        public event OnConnectionState onConnectionState;

        private ConnectionState _listenerState = ConnectionState.Disconnected;
        private ConnectionState _clientState = ConnectionState.Disconnected;

        public bool shouldServerSendKeepAlive => true;

        public bool shouldClientSendKeepAlive => true;

        public ConnectionState listenerState
        {
            get => _listenerState;
            private set
            {
                if (_listenerState == value)
                    return;

                _listenerState = value;
                onConnectionState?.Invoke(value, true);
            }
        }

        public ConnectionState clientState
        {
            get => _clientState;
            private set
            {
                if (_clientState == value)
                    return;

                _clientState = value;
                onConnectionState?.Invoke(value, false);
            }
        }

        public bool SupportsChannel(Channel channel)
        {
            return true;
        }

        public int GetMTU(Connection target, Channel channel, bool asServer)
        {
            if (asServer ? hostUsesWebRtc : clientUsesWebRtc)
                return channel == Channel.ReliableOrdered ? 8192 * 2 : 1024;

            if (_isUsingUDP)
            {
                var peer = asServer ? _udpServer?.FirstPeer : _udpClient?.FirstPeer;
                if (peer != null)
                {
                    var method = UDPTransport.ToDeliveryMethod(channel);
                    return peer.GetMaxSinglePacketSize(method) - 16; // give the relay some space for metadata
                }
                return 1024;
            }

            return 8192 * 2;
        }


        public bool measuresRoundTripTime => _isUsingUDP && !clientUsesDirectWebRtc;

        public int GetRoundTripTime(Connection conn, bool asServer)
        {
            if (asServer ? IsLoopbackConnection(conn.connectionId) && _loopbackUploads : _loopbackClientLive && _loopbackUploads)
                return 0;
            if (asServer ? HostUsesDirectWebRtc(conn.connectionId) : clientUsesDirectWebRtc)
                return -1;
            if (asServer)
                return _p2pPeersByConnId.TryGetValue(conn.connectionId, out var p2p) ? GetRoundTripTime(p2p) : -1;

            var peer = _clientP2pSession && _p2pHostPeer != null ? _p2pHostPeer : _relayClientPeer;
            return GetRoundTripTime(peer);
        }

        /// <summary>
        /// Pinging a PurrTransport joins the room as a throwaway client when a host is running it, which measures
        /// the real link (direct P2P or relay). Without a room it pings the relay of the configured region over HTTP.
        /// </summary>
        protected override async Task<PingResult> PingInternal(string address, ushort port, bool useAddress, float timeoutSeconds, CancellationToken token)
        {
            if (consensus) return PingResult.Failed("The consensus service does not support ping probes.");
            if (!string.IsNullOrEmpty(_roomName))
            {
                var (checkedRoom, roomExists) = await WithDeadline(PurrTransportUtils.RoomExistsAsync(_masterServer, _roomName, projectKey), timeoutSeconds);

                if (checkedRoom && roomExists)
                    return await ProbeConnection(address, port, useAddress, timeoutSeconds, token);
            }

            return await PingRelay(timeoutSeconds);
        }

        private async Task<PingResult> PingRelay(float timeoutSeconds)
        {
            try
            {
                var (found, server) = await WithDeadline(FindRelayServer(), timeoutSeconds);

                if (!found)
                    return PingResult.Failed($"Timed out after {timeoutSeconds:0.#}s while looking up relay servers.");

                if (string.IsNullOrEmpty(server.apiEndpoint))
                    return PingResult.Failed("No relay server available.");

                var (pinged, ms) = await WithDeadline(PurrTransportUtils.PingRelayAsync(server), timeoutSeconds);

                if (!pinged)
                    return PingResult.Failed($"Timed out after {timeoutSeconds:0.#}s while pinging relay {server.region}.");

                int rtt = Mathf.RoundToInt(ms);
                return new PingResult(rtt, rtt, $"Relay {server.region} (HTTP)");
            }
            catch (Exception e)
            {
                return PingResult.Failed(e.Message);
            }
        }

        private async Task<RelayServer> FindRelayServer()
        {
            var relayers = await PurrTransportUtils.GetRelayServersAsync(_masterServer);
            var servers = relayers.servers;

            if (servers == null || servers.Length == 0)
                return default;

            if (!string.IsNullOrEmpty(_region))
            {
                for (int i = 0; i < servers.Length; i++)
                {
                    if (servers[i].region == _region)
                        return servers[i];
                }
            }

            return await PurrTransportUtils.ActualGetRelayServerAsync(_masterServer);
        }

        private static async Task<(bool completed, T result)> WithDeadline<T>(Task<T> task, float seconds)
        {
            var winner = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(seconds)));

            if (winner != task)
                return (false, default);

            return (true, await task);
        }

        /// <summary>Client route and protocol, Connecting while pending, or null when inactive.</summary>
        public string clientLinkDescription
        {
            get
            {
                if (_clientState == ConnectionState.Connecting)
                    return _webRtcHost != null ? "Resolving P2P (WebRTC)"
                        : _clientConnPending ? "Resolving NAT punch (UDP)" : "Connecting";
                var protocol = clientConnectionProtocol;
                if (protocol == ConnectionProtocol.None)
                    return null;
                if (consensus) return $"Consensus via PurrLay ({_consensusProtocol})";
                if (clientUsesDirectWebRtc)
                    return "P2P (WebRTC)";
                if (_clientP2pSession && _p2pHostPeer != null)
                    return $"P2P {_p2pHostPeer} (UDP)";
                if (_isPipeMode)
                    return $"Pipe relay ({protocol})";
                var relay = string.IsNullOrEmpty(_region) ? "Relay" : $"Relay {_region}";
                return $"{relay} ({protocol})";
            }
        }

        /// <summary>Local host-to-relay route and protocol, Connecting while pending, or null when inactive.</summary>
        public string hostLinkDescription
        {
            get
            {
                if (_listenerState == ConnectionState.Connecting)
                    return "Connecting";
                var protocol = hostConnectionProtocol;
                if (protocol == ConnectionProtocol.None)
                    return null;
                var relay = string.IsNullOrEmpty(_region) ? "Relay" : $"Relay {_region}";
                return $"{relay} ({protocol})";
            }
        }

        /// <summary>Round trip time in ms between the local host and the relay, or -1 when not hosting over UDP.</summary>
        public int hostRelayRoundTripTime => GetRoundTripTime(_relayServerPeer);

        /// <summary>Round trip time in ms between the local client and the relay, or -1 when not connected over UDP.</summary>
        public int clientRelayRoundTripTime => GetRoundTripTime(_relayClientPeer);

        private static int GetRoundTripTime(NetPeer peer)
        {
            return peer != null && peer.HasRoundTripTime ? peer.RoundTripTime : -1;
        }

        public IReadOnlyList<Connection> connections => _connections;
        private readonly List<Connection> _connections = new List<Connection>();
        private readonly HashSet<int> _connectionIds = new HashSet<int>();

        private bool HasConnection(int connectionId) => _connectionIds.Contains(connectionId);

        private bool AddConnection(Connection conn)
        {
            if (!_connectionIds.Add(conn.connectionId))
                return false;
            _connections.Add(conn);
            return true;
        }

        private bool RemoveConnection(Connection conn)
        {
            if (!_connectionIds.Remove(conn.connectionId))
                return false;
            _connections.Remove(conn);
            return true;
        }

        private void ClearConnections()
        {
            _connections.Clear();
            _connectionIds.Clear();
        }

        private void Reset()
        {
            _hostingMode = NewHostingMode;
            _localDiscovery = true;
            _hasHostingMode = true;
            // Shown, ready to share, when Local Discovery is turned off.
            _roomName = Guid.NewGuid().ToString().Replace("-", "");
        }

#if UNITY_EDITOR
        private void OnValidate()
        {
            if (_masterServer == "https://purrbalancer.riten.dev:8080/")
            {
                _masterServer = DefaultBalancerUrl;
                UnityEditor.EditorUtility.SetDirty(this);
                UnityEditor.AssetDatabase.SaveAssets();
                UnityEditor.AssetDatabase.Refresh();
            }

            ApplySimulationSettings();
        }
#endif

        readonly List<CancellationTokenSource> _cancellationTokenSourcesServer = new List<CancellationTokenSource>();
        readonly List<CancellationTokenSource> _cancellationTokenSourcesClient = new List<CancellationTokenSource>();

        private void CancelAll(bool asServer)
        {
            var sources = asServer ? _cancellationTokenSourcesServer : _cancellationTokenSourcesClient;
            for (var i = 0; i < sources.Count; i++)
                sources[i].Cancel();
            sources.Clear();
        }

        private void AddCancellation(CancellationTokenSource token, bool asServer)
        {
            if (asServer)
                _cancellationTokenSourcesServer.Add(token);
            else _cancellationTokenSourcesClient.Add(token);
        }

        protected override void StartClientInternal()
        {
            Connect(null, 0);
        }

        private EventBasedNetListener _serverListener;
        private EventBasedNetListener _clientListener;
        private NetManager _udpClient;
        private NetManager _udpServer;

        private bool _isUsingUDP;

        private NetPeer _relayServerPeer;
        private NetPeer _relayClientPeer;
        private NetPeer _p2pHostPeer;

        private EventBasedNatPunchListener _clientNatListener;
        private EventBasedNatPunchListener _serverNatListener;
        private IPEndPoint _relayUdpEndPoint;

        private readonly Dictionary<int, NetPeer> _p2pPeersByConnId = new();
        private readonly Dictionary<NetPeer, int> _connIdByP2pPeer = new();

        private readonly Dictionary<string, PunchSession> _serverPunches = new();
        private PunchSession _clientPunch;
        private readonly List<string> _punchScratch = new();

        private bool _clientConnPending;
        private bool _clientP2pSession;
        private bool _p2pHostEstablished;
        private float _clientConnDeadline;

        private readonly Dictionary<int, float> _pendingHostConns = new();
        private readonly HashSet<int> _p2pSessionConns = new();
        private readonly List<int> _hostConnScratch = new();

        /// <summary>
        /// How long to wait for a NAT punch to produce a usable P2P link before falling back
        /// to relay. Inspector-configurable via <see cref="_natResolveTimeout"/>; clamped to a
        /// sane minimum so a punch always gets a few retries.
        /// </summary>
        private float P2PResolveTimeout => Mathf.Max(1f, _natResolveTimeout);

        // On the relay and trying a direct connection, which falls back to the relay when it takes too long.
        internal override bool isFinishingConnection => clientSessionLink == SessionLink.Resolving;

        /// <summary>NAT punching is only relevant on the (non-pipe) UDP transport.</summary>
        private bool clientNatEnabled => _isUsingUDP && !_isPipeMode && _udpClient?.NatPunchEnabled == true;
        private bool serverNatEnabled => _isUsingUDP && !_isPipeMode && _udpServer?.NatPunchEnabled == true;

        /// <summary>Tracks an in-flight NAT introduce handshake keyed by the relay-issued token.</summary>
        private sealed class PunchSession
        {
            public string token;
            public int clientConnId;
            public float nextSendTime;
            public float deadline;
            public bool done;
        }

        /// <summary>True if a server-side punch handshake is currently expecting the given connId.</summary>
        private bool HasServerPunchFor(int connId)
        {
            foreach (var s in _serverPunches.Values)
                if (s.clientConnId == connId)
                    return true;
            return false;
        }

        /// <summary>Host-side: commit a pending connection to the relay and raise onConnected.</summary>
        private void ResolveHostConnAsRelay(int connId)
        {
            _pendingHostConns.Remove(connId);
            DropP2pPeer(connId);

            var conn = new Connection(connId);
            AddConnection(conn);
            onConnected?.Invoke(conn, true);
        }

        /// <summary>Host-side: commit a pending connection to its direct P2P link and raise onConnected.</summary>
        private void ResolveHostConnAsP2p(int connId)
        {
            _pendingHostConns.Remove(connId);
            _p2pSessionConns.Add(connId);

            var conn = new Connection(connId);
            AddConnection(conn);
            onConnected?.Invoke(conn, true);
        }

        /// <summary>Drops and disconnects the direct P2P peer for the given connId, if any.</summary>
        private void DropP2pPeer(int connId)
        {
            if (_p2pPeersByConnId.Remove(connId, out var peer))
            {
                _connIdByP2pPeer.Remove(peer);
                peer.Disconnect();
            }
        }

        /// <summary>Client-side: commit the pending session to P2P or relay and raise onConnected.</summary>
        private void ResolveClientConn(bool p2p)
        {
            if (!_clientConnPending)
                return;

            _clientConnPending = false;
            _clientP2pSession = p2p;

            clientState = ConnectionState.Connected;
            onConnected?.Invoke(new Connection(0), false);
        }

        private void OnEnable()
        {
            InitializeHostingMode();
            if (Application.platform == RuntimePlatform.WebGLPlayer)
                return;

            _serverListener = new EventBasedNetListener();
            _clientListener = new EventBasedNetListener();

            _udpClient = new NetManager(_clientListener)
            {
                UnreliableQueueCacheSize = 32,
                PacketPoolSize = 2048,
                UnconnectedMessagesEnabled = true,
                PingInterval = 900,
                AutoRecycle = true,
                EnableStatistics = false,
                IPv6Enabled = false,
                ReliableRepairs = true,
                UseNativeSockets = true,
                DisconnectTimeout = Mathf.RoundToInt(_timeoutInSeconds * 1000)
            };

            _udpServer = new NetManager(_serverListener)
            {
                UnreliableQueueCacheSize = 32,
                PacketPoolSize = 4096,
                UnconnectedMessagesEnabled = true,
                PingInterval = 900,
                AutoRecycle = true,
                EnableStatistics = false,
                IPv6Enabled = false,
                ReliableRepairs = true,
                UseNativeSockets = true,
                DisconnectTimeout = Mathf.RoundToInt(_timeoutInSeconds * 1000)
            };

            _clientListener.PeerConnectedEvent += OnClientOrPipeConnectedUDP;
            _clientListener.PeerDisconnectedEvent += OnClientOrPipeDisconnectedUDP;
            _clientListener.NetworkReceiveEvent += OnClientOrPipeDataUDP;

            _serverListener.PeerConnectedEvent += OnHostConnectedUDP;
            _serverListener.PeerDisconnectedEvent += OnHostDisconnectedUDP;
            _serverListener.NetworkReceiveEvent += OnHostDataUDP;
            _serverListener.ConnectionRequestEvent += OnServerConnectionRequestUDP;

            _clientNatListener = new EventBasedNatPunchListener();
            _clientNatListener.NatIntroductionSuccess += OnClientNatPunchSuccess;
            _udpClient.NatPunchModule.UnsyncedEvents = false;
            _udpClient.NatPunchModule.Init(_clientNatListener);

            _serverNatListener = new EventBasedNatPunchListener();
            _serverNatListener.NatIntroductionSuccess += OnServerNatPunchSuccess;
            _udpServer.NatPunchModule.UnsyncedEvents = false;
            _udpServer.NatPunchModule.Init(_serverNatListener);

            ApplySimulationSettings();
        }

        private void ApplySimulationSettings()
        {
            bool apply = _networkSimulation.ShouldApply();

            if (_udpClient != null)
            {
                _udpClient.SimulateLatency = apply && _networkSimulation.simulateLatency;
                _udpClient.SimulationMinLatency = _networkSimulation.minLatency;
                _udpClient.SimulationMaxLatency = _networkSimulation.maxLatency;
                _udpClient.SimulatePacketLoss = apply && _networkSimulation.simulatePacketLoss;
                _udpClient.SimulationPacketLossChance = _networkSimulation.packetLossChance;
            }

            if (_udpServer != null)
            {
                _udpServer.SimulateLatency = apply && _networkSimulation.simulateLatency;
                _udpServer.SimulationMinLatency = _networkSimulation.minLatency;
                _udpServer.SimulationMaxLatency = _networkSimulation.maxLatency;
                _udpServer.SimulatePacketLoss = apply && _networkSimulation.simulatePacketLoss;
                _udpServer.SimulationPacketLossChance = _networkSimulation.packetLossChance;
            }
        }

        private void CleanupUdp()
        {
            _udpClient?.Stop();
            _udpServer?.Stop();
        }

        private PurrWebClient _server;
        private PurrWebClient _client;
        private readonly WebRtcHostInbox _webRtcHostInbox = new();

        /// <summary>Whether the local host's connection to the relay uses WebRTC.</summary>
        public bool hostUsesWebRtc => _server?.isWebRtc == true;

        /// <summary>Whether the local client's connection to the relay uses WebRTC.</summary>
        public bool clientUsesWebRtc => consensus ? clientConnectionProtocol == ConnectionProtocol.WebRTC : _client?.isWebRtc == true;
        private HostJoinInfo _hostJoinInfo;
        private string _hostJoinKey;
        private int _listenAttempts;
        // The relay has the room this transport is starting to host, so its own client can ask to join it.
        private bool _hostRoomOpen;
        private string hostJoinKey => $"{_host}|{_roomName}|{projectKey}";
        readonly TcpConfig _tcpConfig = new(noDelay: true, sendTimeout: 0, receiveTimeout: 0);

        [StripInClientOnlyBuild]
        protected override void StartServerInternal()
        {
            Listen(0);
        }

        private void OnHostDataUDP(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod deliveryMethod)
        {
            var data = new ByteData(reader.RawData, reader.UserDataOffset, reader.UserDataSize);

            // Any non-relay peer is a P2P peer. If it is still mapped, deliver its game
            // data; if it was already dropped (relay won the race, or the session ended)
            // ignore the stale packets — raw P2P bytes must never reach OnHostData, which
            // would misparse them as a relay control frame.
            if (serverNatEnabled && !ReferenceEquals(peer, _relayServerPeer))
            {
                if (_connIdByP2pPeer.TryGetValue(peer, out var p2pConnId))
                {
                    if (_pendingHostConns.ContainsKey(p2pConnId))
                        ResolveHostConnAsP2p(p2pConnId);

                    RaiseDataReceived(new Connection(p2pConnId), data, true);
                }
                return;
            }

            OnHostData(data.segment);
        }

        private void OnHostData(ArraySegment<byte> data)
        {
            if (data.Array == null || data.Count == 0 || listenerState == ConnectionState.Disconnected ||
                listenerState == ConnectionState.Disconnecting)
                return;

            var type = (SERVER_PACKET_TYPE)data.Array[data.Offset];

            switch (type)
            {
                case SERVER_PACKET_TYPE.SERVER_AUTHENTICATED:
                    _hasPreparedHostMigration = false;
                    _lastListenFailure = null;
                    listenerState = ConnectionState.Connected;
                    break;
                case SERVER_PACKET_TYPE.SERVER_AUTHENTICATION_FAILED:
                    StopListening();
                    break;
                case SERVER_PACKET_TYPE.SERVER_CLIENT_CONNECTED:
                {
                    int connectionCount = (data.Count - 1) / 4;
                    int readOffset = data.Offset + 1;

                    for (var i = 0; i < connectionCount; i++)
                    {
                        int clientId = ReadInt32LittleEndian(data.Array, readOffset + i * 4);
                        if (_rejectedWebRtcPeers.Count > 0 && _rejectedWebRtcPeers.Contains(clientId))
                            continue;

                        if (serverNatEnabled && !HostUsesDirectWebRtc(clientId) &&
                            (HasServerPunchFor(clientId) || _p2pPeersByConnId.ContainsKey(clientId)))
                        {
                            if (_p2pPeersByConnId.TryGetValue(clientId, out var p2p) &&
                                p2p.ConnectionState == LiteNetLib.ConnectionState.Connected)
                            {
                                ResolveHostConnAsP2p(clientId);
                            }
                            else
                            {
                                _pendingHostConns[clientId] =
                                    Time.realtimeSinceStartup + P2PResolveTimeout;
                            }
                        }
                        else
                        {
                            var conn = new Connection(clientId);
                            var pending = TakePendingHostWebRtcData(clientId);
                            AddConnection(conn);
                            onConnected?.Invoke(conn, true);
                            if (pending != null)
                            {
                                foreach (var packet in pending)
                                {
                                    if (!HasConnection(clientId))
                                        break;
                                    RaiseDataReceived(conn, new ByteData(packet), true);
                                }
                            }
                        }
                    }

                    break;
                }
                case SERVER_PACKET_TYPE.SERVER_CLIENT_DISCONNECTED:
                {
                    if (data.Count < 5)
                        return;

                    int clientId = ReadInt32LittleEndian(data.Array, data.Offset + 1);
                    var conn = new Connection(clientId);

                    if (IsLoopbackConnection(clientId))
                    {
                        _loopbackConnId = -1;
                        ClearLoopbackQueue(_loopbackToServer);
                    }

                    if (hostUsesWebRtc || HostUsesDirectWebRtc(clientId))
                        _webRtcHostInbox.MarkDisconnected(clientId);
                    RemoveHostWebRtcPeer(clientId);
                    _rejectedWebRtcPeers.Remove(clientId);

                    if (RemoveConnection(conn))
                        onDisconnected?.Invoke(conn, DisconnectReason.ClientRequest, true);

                    _pendingHostConns.Remove(clientId);
                    _p2pSessionConns.Remove(clientId);
                    DropP2pPeer(clientId);
                    break;
                }
                case SERVER_PACKET_TYPE.SERVER_CLIENT_DATA:
                {
                    if (data.Count <= 5)
                        return;

                    int connId = ReadInt32LittleEndian(data.Array, data.Offset + 1);

                    var conn = new Connection(connId);
                    if (HostUsesDirectWebRtc(connId) || (_rejectedWebRtcPeers.Count > 0 && _rejectedWebRtcPeers.Contains(connId)))
                        return;
                    var payload = new ArraySegment<byte>(data.Array, data.Offset + 5, data.Count - 5);

                    // This process's own client says which connection it is: from now on it is not sent through the relay.
                    if (_loopbackConnId < 0 && _ownHostClient && IsLoopbackPacket(payload, _loopbackHelloMagic))
                    {
                        AcceptLoopbackClient(connId);
                        return;
                    }

                    if (hostUsesWebRtc && !HasConnection(connId))
                    {
                        // Data channels can overtake join notifications; buffer reliable data until onConnected.
                        if (_webRtcHostInbox.TryQueue(connId, payload, _server.receivedDeliveryMethod) ==
                            WebRtcHostInbox.QueueResult.Overflow)
                        {
                            PurrLogger.LogError("WebRTC received too much reliable data before client join notifications.");
                            StopListening();
                        }
                        return;
                    }

                    if (serverNatEnabled && _pendingHostConns.Count > 0 && _pendingHostConns.ContainsKey(connId))
                        ResolveHostConnAsRelay(connId);

                    RaiseDataReceived(conn, new ByteData(payload), true);
                    break;
                }
                case SERVER_PACKET_TYPE.SERVER_WEBRTC_SIGNAL:
                    HandleWebRtcSignal(data, true);
                    break;
                case SERVER_PACKET_TYPE.SERVER_HOST_VIEW:
                    _relayKeepsHostView = data.Count > 1 && data.Array[data.Offset + 1] != 0;
                    // A second byte, from a relay that knows RECORD_FROM: it keeps the host's client's uploads too.
                    _relayKeepsHostUploads = _relayKeepsHostView && data.Count > 2 && data.Array[data.Offset + 2] != 0;
                    break;
                case SERVER_PACKET_TYPE.SERVER_NAT_INTRODUCE:
                {
                    if (serverNatEnabled && data.Count > 1)
                    {
                        var token = Encoding.UTF8.GetString(data.Array, data.Offset + 1, data.Count - 1);
                        int underscore = token.LastIndexOf('_');
                        if (underscore >= 0 && underscore < token.Length - 1 &&
                            int.TryParse(token.Substring(underscore + 1), out var clientConnId))
                        {
                            BeginPunch(token, true, clientConnId);
                        }
                    }
                    break;
                }
                default:
                    PurrLogger.LogError($"Unexpected packet type {type} from server");
                    break;
            }
        }

        private void OnClientOrPipeConnectedUDP(NetPeer peer)
        {
            if (_isPipeMode)
            {
                OnPipeConnected();
                return;
            }

            if (clientNatEnabled && ReferenceEquals(peer, _p2pHostPeer))
            {
                _clientPunch = null;

                if (_clientConnPending)
                {
                    _p2pHostEstablished = true;
                    ResolveClientConn(true);
                }
                else
                {
                    var stale = _p2pHostPeer;
                    _p2pHostPeer = null;
                    stale.Disconnect();
                }
                return;
            }

            OnClientConnectedUDP(peer);
        }

        private void OnClientOrPipeDisconnectedUDP(NetPeer peer, DisconnectInfo info)
        {
            if (_isPipeMode)
            {
                OnPipeDisconnectedUDP();
                return;
            }

            if (clientNatEnabled && !ReferenceEquals(peer, _relayClientPeer))
            {
                if (!ReferenceEquals(peer, _p2pHostPeer))
                    return;

                _p2pHostPeer = null;

                if (_p2pHostEstablished)
                {
                    _p2pHostEstablished = false;
                    Disconnect();
                }
                else if (_clientConnPending)
                {
                    ResolveClientConn(false);
                }
                return;
            }

            OnClientDisconnectedUDP();
        }

        private void OnClientOrPipeDataUDP(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod deliveryMethod)
        {
            var data = reader.GetRemainingBytesSegment();
            if (_isPipeMode)
            {
                OnPipeData(data);
                return;
            }

            // Any non-relay peer is the P2P link. Deliver while it is the live host
            // peer; ignore stale packets from a dropped P2P peer so they never reach
            // OnClientData and get misparsed as a relay control frame.
            if (clientNatEnabled && !ReferenceEquals(peer, _relayClientPeer))
            {
                if (ReferenceEquals(peer, _p2pHostPeer))
                {
                    if (_clientConnPending)
                    {
                        _p2pHostEstablished = true;
                        ResolveClientConn(true);
                    }

                    if (clientState == ConnectionState.Connected)
                        RaiseDataReceived(new Connection(0), new ByteData(data.Array, data.Offset, data.Count), false);
                }
                return;
            }

            OnClientData(data);
        }

        private void OnClientData(ArraySegment<byte> data)
        {
            if (data.Array == null || data.Count == 0 || clientState == ConnectionState.Disconnected ||
                clientState == ConnectionState.Disconnecting)
                return;

            if (_clientConnPending)
                ResolveClientConn(false);

            if (clientState == ConnectionState.Connected)
            {
                if (clientUsesDirectWebRtc)
                    return;
                if (_loopbackToken != null && !_loopbackClientLive && IsLoopbackPacket(data, _loopbackSwitchMagic))
                {
                    // The server's last packet through the relay: what it queued since may be read now.
                    _loopbackClientLive = true;
                    return;
                }
                var bdata = new ByteData(data.Array, data.Offset, data.Count);
                RaiseDataReceived(new Connection(0), bdata, false);
                return;
            }

            var type = (SERVER_PACKET_TYPE)data.Array[data.Offset];

            switch (type)
            {
                case SERVER_PACKET_TYPE.SERVER_AUTHENTICATED:
                    if (clientNatEnabled && !clientUsesDirectWebRtc && _clientPunch != null && !isPinging)
                    {
                        _clientConnPending = true;
                        _clientConnDeadline = Time.realtimeSinceStartup + P2PResolveTimeout;
                    }
                    else
                    {
                        // Before anything else this client sends: the server must know it before its first message.
                        if (_ownHostClient)
                            BeginLoopbackHandshake();
                        clientState = ConnectionState.Connected;
                        onConnected?.Invoke(new Connection(0), false);
                        if (clientUsesDirectWebRtc)
                            DeliverPendingWebRtcClientData();
                    }
                    break;
                case SERVER_PACKET_TYPE.SERVER_AUTHENTICATION_FAILED:
                    Disconnect();
                    break;
                case SERVER_PACKET_TYPE.SERVER_WEBRTC_SIGNAL:
                    HandleWebRtcSignal(data, false);
                    break;
                case SERVER_PACKET_TYPE.SERVER_NAT_INTRODUCE:
                    if (clientNatEnabled && data.Count > 1)
                    {
                        var token = Encoding.UTF8.GetString(data.Array, data.Offset + 1, data.Count - 1);
                        BeginPunch(token, false, 0);
                    }
                    break;
                default:
                    PurrLogger.LogError($"Unexpected packet type {type} from server");
                    break;
            }
        }

        private void OnHostConnected()
        {
            var authenticate = new ClientAuthenticate()
            {
                roomName = relayRoomName,
                clientSecret = _hostJoinInfo.secret,
                webRtcP2P = webRtcP2PAvailable && hostUsesWebRtc,
                build = SignInValue(relaySignInBuild),
                tag = SignInValue(relaySignInTag),
                hostView = true
            };

            string json = JsonUtility.ToJson(authenticate);
            var data = Encoding.UTF8.GetBytes(json);

            _server.Send(data);
        }

        private void OnHostConnectedUDP(NetPeer peer)
        {
            if (serverNatEnabled && !ReferenceEquals(peer, _relayServerPeer))
            {
                if (_connIdByP2pPeer.TryGetValue(peer, out var p2pConnId))
                {
                    if (_pendingHostConns.ContainsKey(p2pConnId))
                        ResolveHostConnAsP2p(p2pConnId);
                    else if (!_p2pSessionConns.Contains(p2pConnId) &&
                             HasConnection(p2pConnId))
                        DropP2pPeer(p2pConnId);
                }
                return;
            }

            var authenticate = new ClientAuthenticate()
            {
                roomName = relayRoomName,
                clientSecret = _hostJoinInfo.secret,
                nat = serverNatEnabled,
                webRtcP2P = webRtcP2PAvailable,
                build = SignInValue(relaySignInBuild),
                tag = SignInValue(relaySignInTag),
                hostView = true
            };

            string json = JsonUtility.ToJson(authenticate);
            var data = Encoding.UTF8.GetBytes(json);

            peer.Send(data, DeliveryMethod.ReliableOrdered);
        }

        private void OnClientConnected()
        {
            var authenticate = new ClientAuthenticate()
            {
                roomName = relayRoomName,
                clientSecret = _clientJoinInfo.secret,
                webRtcP2P = webRtcP2PAvailable && clientUsesWebRtc && !_ownHostClient,
                build = SignInValue(relaySignInBuild),
                tag = SignInValue(relaySignInTag)
            };

            string json = JsonUtility.ToJson(authenticate);
            var data = Encoding.UTF8.GetBytes(json);

            _client.Send(data);
        }

        private void OnClientConnectedUDP(NetPeer peer)
        {
            var authenticate = new ClientAuthenticate
            {
                roomName = relayRoomName,
                clientSecret = _clientJoinInfo.secret,
                nat = clientNatEnabled,
                webRtcP2P = webRtcP2PAvailable && !_ownHostClient,
                build = SignInValue(relaySignInBuild),
                tag = SignInValue(relaySignInTag)
            };

            string json = JsonUtility.ToJson(authenticate);
            var data = Encoding.UTF8.GetBytes(json);

            peer.Send(data, DeliveryMethod.ReliableOrdered);
        }

        private void OnHostDisconnectedUDP(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            if (serverNatEnabled && !ReferenceEquals(peer, _relayServerPeer))
            {
                if (!_connIdByP2pPeer.Remove(peer, out var p2pConnId))
                    return;

                _p2pPeersByConnId.Remove(p2pConnId);

                if (_p2pSessionConns.Remove(p2pConnId))
                {
                    var conn = new Connection(p2pConnId);
                    if (RemoveConnection(conn))
                        onDisconnected?.Invoke(conn, DisconnectReason.Timeout, true);
                    CloseConnection(conn);
                }
                else if (_pendingHostConns.ContainsKey(p2pConnId))
                {
                    ResolveHostConnAsRelay(p2pConnId);
                }
                return;
            }

            RaiseHostConnectionsLost();
            StopListening();
        }

        private void OnHostDisconnected()
        {
            RaiseHostConnectionsLost();
            StopListening();
        }

        /// <summary>
        /// The host's own link to the relay dropped (a timeout, e.g. a long main-thread stall), so every connection
        /// that came through it is gone too. <see cref="StopListening"/> clears <c>_connections</c> without raising
        /// <see cref="onDisconnected"/>, which leaves the NetworkManager (and a CompositeTransport parent) holding
        /// those players for good. Report each one as disconnected first.
        /// </summary>
        private void RaiseHostConnectionsLost()
        {
            if (_connections.Count == 0)
                return;

            var lost = new List<Connection>(_connections);
            _connections.Clear();
            for (int i = 0; i < lost.Count; i++)
                onDisconnected?.Invoke(lost[i], DisconnectReason.Timeout, true);
        }

        private void OnClientDisconnected()
        {
            Disconnect();
        }

        private void OnClientDisconnectedUDP()
        {
            Disconnect();
        }

        [StripInClientOnlyBuild]
        public async void Listen(ushort port)
        {
            if (consensus)
            {
                PurrLogger.LogError("Consensus has no server. Create the room with NetworkManager.StartHost().");
                return;
            }

            // StopListening cancels this: an attempt that finishes after that must not touch the one that replaced it.
            var token = new CancellationTokenSource();
            var attempt = ++_listenAttempts;
            try
            {
                if (listenerState != ConnectionState.Disconnected)
                    StopListening();

                listenerState = ConnectionState.Connecting;
                bool native = Application.platform != RuntimePlatform.WebGLPlayer;
                Task<IPAddress[]> addressing = null;

                // Made up before anything is waited for, so roomName already says it when Listen returns.
                bool discovered = localDiscovery && !_hasPreparedHostMigration;
                if (discovered)
                    NewLocalRoom();

                try
                {
                    AddCancellation(token, true);

                    if (_hasPreparedHostMigration)
                    {
                        if (!string.IsNullOrWhiteSpace(_preparedHostMigrationRoomName))
                            _roomName = _preparedHostMigrationRoomName;

                        SetServer(_preparedHostMigrationServer);
                        _hostJoinInfo = _preparedHostMigrationJoinInfo;
                        _relayRoomName = RelayNameOf(_hostJoinInfo.roomName, _roomName);
                        NoteRelayUsage(_hostJoinInfo.usage);
                    }
                    else
                    {
                        // Which room is told while the region is found, and while the room is opened there.
                        var announcing = discovered ? AnnounceLocalRoom(token) : null;

                        if (!hasRegionAndHost)
                        {
                            var relayServer = await PurrTransportUtils.GetRelayServerAsync(_masterServer, token);
                            if (token.IsCancellationRequested)
                                return;
                            _region = relayServer.region;
                            _host = relayServer.host;
                        }

                        if (native)
                            addressing = Dns.GetHostAddressesAsync(_host);

                        var opening = _hostJoinKey != hostJoinKey ? OpenRoom(token) : null;

                        if (announcing != null)
                        {
                            var made = _roomName;
                            await announcing;
                            if (token.IsCancellationRequested)
                                return;
                            // A balancer from before Local Discovery: the room to host is the Room Name.
                            if (_roomName != made)
                                opening = null;
                        }

                        bool roomExists = opening == null && _hostJoinKey == hostJoinKey &&
                                          await PurrTransportUtils.RoomExistsAsync(_masterServer, _roomName, projectKey);
                        if (token.IsCancellationRequested)
                            return;

                        if (!roomExists)
                        {
                            var joinKey = hostJoinKey;
                            var joinInfo = await (opening ?? OpenRoom(token));
                            if (token.IsCancellationRequested)
                            {
                                // Stopped but not replaced: remember the room, so the next attempt reuses it.
                                if (attempt == _listenAttempts && joinKey == hostJoinKey)
                                {
                                    _hostJoinInfo = joinInfo;
                                    _hostJoinKey = joinKey;
                                    if (clientState == ConnectionState.Disconnected)
                                        _migrationGeneration = joinInfo.hasMigrationGeneration ? joinInfo.migrationGeneration : null;
                                }
                                return;
                            }

                            _hostJoinInfo = joinInfo;
                            _migrationGeneration = _hostJoinInfo.hasMigrationGeneration
                                ? _hostJoinInfo.migrationGeneration
                                : null;
                            NoteRelayUsage(_hostJoinInfo.usage);
                        }

                        _relayRoomName = RelayNameOf(_hostJoinInfo.roomName, _roomName);
                    }

                    _hostJoinKey = hostJoinKey;

                    if (token.IsCancellationRequested)
                        return;

                    _hostRoomOpen = !_hasPreparedHostMigration;

                    if (native)
                    {
                        _isUsingUDP = true;

                        _udpServer.NatPunchEnabled = attemptDirectConnection;
                        _udpServer.StartInManualMode(0);
                        var addresses = await (addressing ?? Dns.GetHostAddressesAsync(_host));
                        if (token.IsCancellationRequested)
                            return;
                        var ipv4 = addresses.FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork)
                                   ?? IPAddress.Any;
                        _relayUdpEndPoint = new IPEndPoint(ipv4, _hostJoinInfo.udpPortV2);
                        _relayServerPeer = _udpServer.Connect(_relayUdpEndPoint, "PurrNet");
                    }
                    else
                    {
                        _isUsingUDP = false;
                        _server = PurrWebClient.Create(ushort.MaxValue, 5000, _tcpConfig);
                        _server.onConnect += OnHostConnected;
                        _server.onData += OnHostData;
                        _server.onDisconnect += OnHostDisconnected;
                        _server.onError += OnError;

                        var builder = new UriBuilder
                        {
                            Scheme = _hostJoinInfo.ssl ? "wss" : "ws",
                            Host = _host,
                            Port = _hostJoinInfo.port,
                            Query = string.Empty,
                            Path = string.Empty
                        };

                        _server.Connect(builder.Uri, _hostJoinInfo.webRtcUrl);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception) when (token.IsCancellationRequested)
                {
                }
                catch (RelayRefusedException e)
                {
                    StopListening();
                    if (e.usage != null && e.usage.isValid) relayUsage = e.usage;
                    PurrLogger.LogError(e.Message);
                }
                catch (Exception e)
                {
                    StopListening();
                    ReportListenFailure(e);
                }
            }
            catch (Exception e)
            {
                StopListening();
                ReportListenFailure(e);
            }
        }

        private Task<HostJoinInfo> OpenRoom(CancellationTokenSource token) =>
            PurrTransportUtils.Alloc(_masterServer, _region, _roomName, token, projectKey);

        private void ReportListenFailure(Exception e)
        {
            if (e.Message == _lastListenFailure)
                return;

            _lastListenFailure = e.Message;
            PurrLogger.LogException(e);
        }

        private static void OnError(Exception obj)
        {
            PurrLogger.LogException(obj);
        }

        public void StopListening()
        {
            ClearWebRtcPeers(true);
            ClearConnections();
            _webRtcHostInbox.Clear();
            CancelAll(true);
            _hostRoomOpen = false;

            if (_server != null)
            {
                _server.onConnect -= OnHostConnected;
                _server.onData -= OnHostData;
                _server.onDisconnect -= OnHostDisconnected;
                _server.onError -= OnError;
                _server.Disconnect();
            }

            _udpServer?.Stop();

            _server = null;
            _relayServerPeer = null;
            _relayKeepsHostView = false;
            ResetLoopbackServer();
            _p2pPeersByConnId.Clear();
            _connIdByP2pPeer.Clear();
            _serverPunches.Clear();
            _pendingHostConns.Clear();
            _p2pSessionConns.Clear();

            if (listenerState is ConnectionState.Connecting or ConnectionState.Connected)
                listenerState = ConnectionState.Disconnecting;
            listenerState = ConnectionState.Disconnected;
        }

        public void Disconnect()
        {
            if (consensus)
            {
                stopSimulation?.Invoke();
                return;
            }
            ClearWebRtcPeers(false);
            if (clientState != ConnectionState.Disconnected)
                onDisconnected?.Invoke(default, DisconnectReason.ClientRequest, false);

            CancelAll(false);

            if (_client != null)
            {
                _client.onConnect -= OnClientConnected;
                _client.onData -= OnClientData;
                _client.onDisconnect -= OnClientDisconnected;
                _client.onError -= OnError;
                _client.Disconnect();
            }

            _udpClient?.Stop();

            _client = null;
            _relayClientPeer = null;
            _p2pHostPeer = null;
            _clientPunch = null;
            _clientConnPending = false;
            _clientP2pSession = false;
            _p2pHostEstablished = false;
            ResetLoopbackClient();

            if (clientState is ConnectionState.Connecting or ConnectionState.Connected)
                clientState = ConnectionState.Disconnecting;
            clientState = ConnectionState.Disconnected;
        }

        private ClientJoinInfo _clientJoinInfo;

        public async void Connect(string ip, ushort port)
        {
            if (consensus)
            {
                PurrLogger.LogError("Join a consensus room through NetworkManager.StartClient().");
                return;
            }

            // Disconnect cancels this: an attempt that finishes after that must not touch the one that replaced it.
            var token = new CancellationTokenSource();
            try
            {
                if (clientState != ConnectionState.Disconnected)
                    Disconnect();

                AddCancellation(token, false);
                clientState = ConnectionState.Connecting;

                // The host's own client asks to join as soon as the room is open, while its host signs in.
                Task<ClientJoinInfo> joining = null;
                while (listenerState == ConnectionState.Connecting)
                {
                    if (joining == null && _hostRoomOpen)
                        joining = PurrTransportUtils.Join(_masterServer, _roomName, token, projectKey);
                    await UnityLatestUpdate.NextUpdate();
                    if (token.IsCancellationRequested)
                        return;
                }

                if (listenerState != ConnectionState.Connected)
                    joining = null;

                if (token.IsCancellationRequested)
                    return;

                // The client of the room this transport hosts: it signs in to the relay, but its traffic stays here.
                _ownHostClient = listenerState == ConnectionState.Connected && !isPinging;

                // A host's own client is in the room it just made; any other asks which room this machine hosts.
                bool rejoinRoom = keepRoomForTransfer && !string.IsNullOrEmpty(_roomName);
                if (localDiscovery && listenerState != ConnectionState.Connected && !rejoinRoom)
                {
                    await FindLocalRoom(() => !token.IsCancellationRequested);
                    if (token.IsCancellationRequested)
                        return;
                }

                var joinInfo = await (joining ?? PurrTransportUtils.Join(_masterServer, _roomName, token, projectKey));
                if (token.IsCancellationRequested)
                    return;

                _clientJoinInfo = joinInfo;
                _migrationGeneration = _clientJoinInfo.hasMigrationGeneration ? _clientJoinInfo.migrationGeneration : null;
                _relayRoomName = RelayNameOf(_clientJoinInfo.roomName, _roomName);
                NoteRelayUsage(_clientJoinInfo.usage);

                if (Application.platform != RuntimePlatform.WebGLPlayer)
                {
                    _isUsingUDP = true;
                    // A direct link to its own process gains nothing over the loopback.
                    _udpClient.NatPunchEnabled = attemptDirectConnection && !_ownHostClient;
                    _udpClient.StartInManualMode(0);

                    // The host has just looked its relay up.
                    var addresses = _ownHostClient && _clientJoinInfo.host == _host && _relayUdpEndPoint != null
                        ? new[] { _relayUdpEndPoint.Address }
                        : await Dns.GetHostAddressesAsync(_clientJoinInfo.host);
                    if (token.IsCancellationRequested)
                        return;

                    var ipv4 = addresses.FirstOrDefault(ipArd => ipArd.AddressFamily == AddressFamily.InterNetwork)
                               ?? IPAddress.Any;

                    _relayUdpEndPoint = new IPEndPoint(ipv4, _clientJoinInfo.udpPortV2);
                    _relayClientPeer = _udpClient.Connect(_relayUdpEndPoint, "PurrNet");
                }
                else
                {
                    _isUsingUDP = false;
                    _client = PurrWebClient.Create(ushort.MaxValue, 5000, _tcpConfig);
                    _client.onConnect += OnClientConnected;
                    _client.onData += OnClientData;
                    _client.onDisconnect += OnClientDisconnected;
                    _client.onError += OnError;

                    var builder = new UriBuilder
                    {
                        Scheme = _clientJoinInfo.ssl ? "wss" : "ws",
                        Host = _clientJoinInfo.host,
                        Port = _clientJoinInfo.port
                    };

                    _client.Connect(builder.Uri, _clientJoinInfo.webRtcUrl);
                }
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
            }
            catch (OperationCanceledException)
            {
                Disconnect();
            }
            catch (Exception e)
            {
                Disconnect();
                PurrLogger.LogException(e.Message);
            }
        }

        public void RaiseDataReceived(Connection conn, ByteData data, bool asServer)
        {
            onDataReceived?.Invoke(conn, data, asServer);
        }

        public void RaiseDataSent(Connection conn, ByteData data, bool asServer)
        {
            onDataSent?.Invoke(conn, data, asServer);
        }

        private static readonly ArraySegment<byte> _keepAlivePacket =
            new ArraySegment<byte>(new[] { (byte)HOST_PACKET_TYPE.SEND_KEEPALIVE });

        private byte[] _sendScratch;
        private byte[] _kickScratch;

        private static int ReadInt32LittleEndian(byte[] buffer, int offset) =>
            buffer[offset] |
            (buffer[offset + 1] << 8) |
            (buffer[offset + 2] << 16) |
            (buffer[offset + 3] << 24);

        private static void WriteInt32LittleEndian(Span<byte> buffer, int offset, int value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
            buffer[offset + 2] = (byte)(value >> 16);
            buffer[offset + 3] = (byte)(value >> 24);
        }

        private ArraySegment<byte> FrameScratch(ReadOnlySpan<byte> prefix, ByteData payload)
        {
            int total = prefix.Length + payload.length;
            if (_sendScratch == null || _sendScratch.Length < total)
            {
                int capacity = _sendScratch == null ? 256 : _sendScratch.Length;
                while (capacity < total)
                    capacity *= 2;
                _sendScratch = new byte[capacity];
            }
            prefix.CopyTo(_sendScratch);
            if (payload.length > 0)
                Buffer.BlockCopy(payload.data, payload.offset, _sendScratch, prefix.Length, payload.length);
            return new ArraySegment<byte>(_sendScratch, 0, total);
        }

        public void SendServerKeepAlive()
        {
            if (_server == null)
                return;

            _server.Send(_keepAlivePacket);
        }

        public void SendToClient(Connection target, ByteData odata, Channel method = Channel.ReliableOrdered)
        {
            if (listenerState != ConnectionState.Connected)
                return;

            if (!target.isValid)
                return;

            if (IsLoopbackConnection(target.connectionId))
            {
                EnqueueLoopback(_loopbackToClient, odata, method);
                SendForRelayToKeep(target, odata, method);
                RaiseDataSent(target, odata, true);
                return;
            }

            if (HostUsesDirectWebRtc(target.connectionId))
            {
                var session = _webRtcPeers[target.connectionId];
                if (!session.peer.isConnected)
                {
                    FailWebRtcSession(session);
                    return;
                }
                session.peer.Send(odata.segment, (byte)UDPTransport.ToDeliveryMethod(method));
                RaiseDataSent(target, odata, true);
                return;
            }

            if (serverNatEnabled && _p2pSessionConns.Count > 0 && _p2pSessionConns.Contains(target.connectionId))
            {
                if (_p2pPeersByConnId.TryGetValue(target.connectionId, out var p2pPeer))
                    p2pPeer.Send(odata.data, odata.offset, odata.length, UDPTransport.ToDeliveryMethod(method));
                RaiseDataSent(target, odata, true);
                return;
            }

            SendToClientThroughRelay(target, odata, method);
            RaiseDataSent(target, odata, true);
        }

        private void SendToClientThroughRelay(Connection target, ByteData odata, Channel method)
        {
            var deliveryMethod = UDPTransport.ToDeliveryMethod(method);
            Span<byte> prefix = stackalloc byte[6];
            prefix[0] = (byte)HOST_PACKET_TYPE.SEND_ONE;
            WriteInt32LittleEndian(prefix, 1, target.connectionId);

            if (_isUsingUDP)
            {
                prefix[5] = (byte)deliveryMethod;
                _relayServerPeer?.Send(prefix, odata.span, deliveryMethod);
            }
            else if (hostUsesWebRtc)
            {
                prefix[5] = (byte)deliveryMethod;
                _server?.Send(FrameScratch(prefix, odata), (byte)deliveryMethod);
            }
            else
            {
                _server?.Send(FrameScratch(prefix.Slice(0, 5), odata), (byte)deliveryMethod);
            }
        }

        private bool _relayKeepsHostView;

        internal bool relayKeepsHostView => _relayKeepsHostView && listenerState == ConnectionState.Connected;

        internal void SendForRelayToKeep(Connection target, ByteData odata, Channel method)
        {
            if (!relayKeepsHostView || !target.isValid)
                return;

            Span<byte> prefix = stackalloc byte[6];
            prefix[0] = (byte)HOST_PACKET_TYPE.RECORD_ONE;
            WriteInt32LittleEndian(prefix, 1, target.connectionId);
            prefix[5] = (byte)UDPTransport.ToDeliveryMethod(method);

            if (_isUsingUDP)
                _relayServerPeer?.Send(prefix, odata.span, DeliveryMethod.ReliableOrdered);
            else _server?.Send(FrameScratch(prefix, odata), (byte)DeliveryMethod.ReliableOrdered);
        }

        public void SendToServer(ByteData data, Channel method = Channel.ReliableOrdered)
        {
            if (consensus)
            {
                PurrLogger.LogError("Consensus has no server. Send simulation commands or switch to Player Hosted.");
                return;
            }
            if (clientState != ConnectionState.Connected)
                return;

            if (sendsUploadsThroughLoopback)
            {
                EnqueueLoopback(_loopbackToServer, data, method);
                RaiseDataSent(default, data, false);
                return;
            }

            if (clientUsesDirectWebRtc)
            {
                var session = _webRtcHost;
                if (!session.peer.isConnected)
                {
                    FailWebRtcSession(session);
                    return;
                }
                session.peer.Send(data.segment, (byte)UDPTransport.ToDeliveryMethod(method));
                RaiseDataSent(default, data, false);
                return;
            }

            if ((_isUsingUDP || clientUsesWebRtc) && clientNatEnabled && _clientP2pSession)
            {
                if (_p2pHostPeer != null)
                    _p2pHostPeer.Send(data.data, data.offset, data.length, UDPTransport.ToDeliveryMethod(method));
                RaiseDataSent(default, data, false);
                return;
            }

            SendToServerThroughRelay(data, method);
            RaiseDataSent(default, data, false);
        }

        private void SendToServerThroughRelay(ByteData data, Channel method)
        {
            if (_isUsingUDP || clientUsesWebRtc)
            {
                var deliveryMethod = UDPTransport.ToDeliveryMethod(method);
                Span<byte> prefix = stackalloc byte[1];
                prefix[0] = (byte)deliveryMethod;
                if (_isUsingUDP)
                    _relayClientPeer?.Send(prefix, data.span, deliveryMethod);
                else
                    _client?.Send(FrameScratch(prefix, data), (byte)deliveryMethod);
            }
            else
            {
                _client?.Send(new ArraySegment<byte>(data.data, data.offset, data.length));
            }
        }

        /// <summary>
        /// Connect to a relay server in pipe mode. No rooms, no host — just
        /// connId-based forwarding. Use SendPipeData to send to specific peers.
        /// </summary>
        public void ConnectAsPipe(string relayHost, int udpPort, int wsPort)
        {
            ConnectAsPipe(relayHost, udpPort, wsPort, null);
        }

        /// <summary>Connect in pipe mode with optional WebRTC and WebSocket fallback for browsers.</summary>
        public async void ConnectAsPipe(string relayHost, int udpPort, int wsPort, string webRtcUrl)
        {
            if (consensus)
            {
                PurrLogger.LogError("A consensus room cannot use pipe mode. Use NetworkManager.StartClient() to join.");
                return;
            }
            try
            {
                if (_isPipeMode && clientState != ConnectionState.Disconnected)
                    DisconnectPipe();

                _isPipeMode = true;
                clientState = ConnectionState.Connecting;

                var token = new CancellationTokenSource();
                AddCancellation(token, false);

                if (Application.platform != RuntimePlatform.WebGLPlayer)
                {
                    _isUsingUDP = true;
                    _udpClient.NatPunchEnabled = false;
                    _udpClient.StartInManualMode(0);

                    var addresses = await Dns.GetHostAddressesAsync(relayHost);
                    var ipv4 = addresses.FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork)
                               ?? IPAddress.Any;

                    if (token.IsCancellationRequested)
                        return;

                    _relayUdpEndPoint = new IPEndPoint(ipv4, udpPort);
                    _relayClientPeer = _udpClient.Connect(_relayUdpEndPoint, "PurrNet");
                }
                else
                {
                    _isUsingUDP = false;
                    _client = PurrWebClient.Create(ushort.MaxValue, 5000, _tcpConfig);
                    _client.onConnect += OnPipeConnected;
                    _client.onData += OnPipeData;
                    _client.onDisconnect += OnPipeDisconnected;
                    _client.onError += OnError;

                    var builder = new UriBuilder
                    {
                        Scheme = Uri.TryCreate(webRtcUrl, UriKind.Absolute, out var rtcUri) &&
                                 rtcUri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
                        Host = relayHost,
                        Port = wsPort
                    };
                    _client.Connect(builder.Uri, webRtcUrl);
                }
            }
            catch (Exception e)
            {
                DisconnectPipe();
                PurrLogger.LogException(e.Message);
            }
        }

        private void OnPipeConnected()
        {
            string json = "{\"pipe\":true}";
            var data = Encoding.UTF8.GetBytes(json);

            if (_isUsingUDP)
                _udpClient.SendToAll(data, DeliveryMethod.ReliableOrdered);
            else
                _client.Send(data);
        }

        private void OnPipeData(ArraySegment<byte> data)
        {
            if (data.Array == null || data.Count == 0)
                return;

            if (clientState != ConnectionState.Connected)
            {
                var type = (SERVER_PACKET_TYPE)data.Array[data.Offset];

                if (type == SERVER_PACKET_TYPE.SERVER_PIPE_AUTHENTICATED && data.Count >= 5)
                {
                    _pipeConnId = data.Array[data.Offset + 1]
                                | data.Array[data.Offset + 2] << 8
                                | data.Array[data.Offset + 3] << 16
                                | data.Array[data.Offset + 4] << 24;

                    clientState = ConnectionState.Connected;
                    onConnected?.Invoke(new Connection(_pipeConnId), false);
                }
                else if (type == SERVER_PACKET_TYPE.SERVER_AUTHENTICATION_FAILED)
                {
                    DisconnectPipe();
                }
            }
            else
            {
                if (data.Count < 5) return;

                int senderConnId = data.Array[data.Offset]
                                 | data.Array[data.Offset + 1] << 8
                                 | data.Array[data.Offset + 2] << 16
                                 | data.Array[data.Offset + 3] << 24;

                var payload = new ByteData(data.Array, data.Offset + 4, data.Count - 4);
                onPipeDataReceived?.Invoke(senderConnId, payload);
            }
        }

        private void OnPipeDisconnected()
        {
            if (clientState != ConnectionState.Disconnected)
            {
                clientState = ConnectionState.Disconnecting;
                onDisconnected?.Invoke(new Connection(_pipeConnId), DisconnectReason.ServerRequest, false);
                clientState = ConnectionState.Disconnected;
            }
        }

        private void OnPipeDisconnectedUDP()
        {
            OnPipeDisconnected();
        }

        /// <summary>
        /// Send data to a specific peer via the relay (pipe mode only).
        /// </summary>
        public void SendPipeData(int targetConnId, ByteData data, Channel channel = Channel.ReliableOrdered)
        {
            if (!_isPipeMode || clientState != ConnectionState.Connected)
                return;

            var deliveryMethod = UDPTransport.ToDeliveryMethod(channel);
            if (_isUsingUDP)
            {
                Span<byte> prefix = stackalloc byte[5];
                prefix[0] = (byte)deliveryMethod;
                WriteInt32LittleEndian(prefix, 1, targetConnId);
                _relayClientPeer?.Send(prefix, data.span, deliveryMethod);
            }
            else if (clientUsesWebRtc)
            {
                Span<byte> prefix = stackalloc byte[5];
                prefix[0] = (byte)deliveryMethod;
                WriteInt32LittleEndian(prefix, 1, targetConnId);
                _client?.Send(FrameScratch(prefix, data), (byte)deliveryMethod);
            }
            else
            {
                Span<byte> prefix = stackalloc byte[4];
                WriteInt32LittleEndian(prefix, 0, targetConnId);
                _client?.Send(FrameScratch(prefix, data), (byte)deliveryMethod);
            }
        }

        /// <summary>
        /// Disconnect from pipe mode.
        /// </summary>
        public void DisconnectPipe()
        {
            if (consensus) return;
            _isPipeMode = false;
            _pipeConnId = 0;

            CancelAll(false);

            if (_client != null)
            {
                _client.onConnect -= OnPipeConnected;
                _client.onData -= OnPipeData;
                _client.onDisconnect -= OnPipeDisconnected;
                _client.onError -= OnError;
                _client.Disconnect();
            }

            _udpClient?.Stop();
            _client = null;
            _relayClientPeer = null;

            if (clientState is ConnectionState.Connecting or ConnectionState.Connected)
                clientState = ConnectionState.Disconnecting;
            clientState = ConnectionState.Disconnected;
        }

        public void CloseConnection(Connection conn)
        {
            if (consensus) return;
            if (_webRtcPeers.ContainsKey(conn.connectionId))
                _rejectedWebRtcPeers.Add(conn.connectionId);
            RemoveHostWebRtcPeer(conn.connectionId);
            if (serverNatEnabled && _p2pPeersByConnId.Remove(conn.connectionId, out var kickP2pPeer))
            {
                _connIdByP2pPeer.Remove(kickP2pPeer);
                kickP2pPeer.Disconnect();
            }

            _kickScratch ??= new byte[5];
            _kickScratch[0] = (byte)HOST_PACKET_TYPE.KICK_PLAYER;
            WriteInt32LittleEndian(_kickScratch, 1, conn.connectionId);

            if (_isUsingUDP)
                _relayServerPeer?.Send(_kickScratch, 0, 5, DeliveryMethod.ReliableOrdered);
            else _server?.Send(new ArraySegment<byte>(_kickScratch, 0, 5));
            RaiseDataSent(conn, new ByteData(_kickScratch, 0, 5), true);
        }

        /// <summary>
        /// Host-side accept handler for inbound P2P connections. A punched client connects
        /// using the relay-issued token as the connection key; we accept only tokens we are
        /// expecting and map the resulting peer to that client's relay connection ID.
        /// </summary>
        private void OnServerConnectionRequestUDP(ConnectionRequest request)
        {
            string token = null;
            try { token = request.Data.GetString(); }
            catch { /* ignored */ }

            if (!string.IsNullOrEmpty(token) &&
                _serverPunches.TryGetValue(token, out var session))
            {
                var peer = request.Accept();
                _p2pPeersByConnId[session.clientConnId] = peer;
                _connIdByP2pPeer[peer] = session.clientConnId;
                _serverPunches.Remove(token);
            }
            else
            {
                request.Reject();
            }
        }

        /// <summary>
        /// Starts (or no-ops if already running) a NAT introduce handshake for the given token.
        /// PollNatPunch resends the introduce request until it succeeds or the deadline passes;
        /// failure is harmless — the relay link keeps carrying the traffic.
        /// </summary>
        private void BeginPunch(string token, bool isServer, int clientConnId)
        {
            if (!(isServer ? serverNatEnabled : clientNatEnabled) || string.IsNullOrEmpty(token))
                return;

            var session = new PunchSession
            {
                token = token,
                clientConnId = clientConnId,
                nextSendTime = 0f,
                deadline = Time.realtimeSinceStartup + 6f
            };

            if (isServer)
            {
                _serverPunches.TryAdd(token, session);
            }
            else
            {
                _clientPunch ??= session;
            }
        }

        /// <summary>Client side of a successful NAT introduction — connect directly to the host.</summary>
        private void OnClientNatPunchSuccess(IPEndPoint targetEndPoint, NatAddressType type, string token)
        {
            if (!clientNatEnabled || _clientPunch == null || _clientPunch.token != token ||
                Time.realtimeSinceStartup >= _clientPunch.deadline || _p2pHostPeer != null)
                return;

            _clientPunch.done = true;
            _p2pHostPeer = _udpClient.Connect(targetEndPoint, token);
        }

        /// <summary>
        /// Host side of a successful NAT introduction. The punch opened our NAT mapping;
        /// we simply wait for the client's inbound connection (OnServerConnectionRequestUDP).
        /// </summary>
        private void OnServerNatPunchSuccess(IPEndPoint targetEndPoint, NatAddressType type, string token)
        {
            if (_serverPunches.TryGetValue(token, out var session))
                session.done = true;
        }

        /// <summary>
        /// Pumps NAT punch events and resends pending introduce requests to the relay mediator.
        /// </summary>
        private void PollNatPunch()
        {
            if (!clientNatEnabled && !serverNatEnabled)
                return;

            var clientNat = clientNatEnabled && _udpClient.IsRunning ? _udpClient.NatPunchModule : null;
            var serverNat = serverNatEnabled && _udpServer.IsRunning ? _udpServer.NatPunchModule : null;
            clientNat?.PollEvents();
            serverNat?.PollEvents();

            float now = Time.realtimeSinceStartup;

            if (_clientConnPending && now >= _clientConnDeadline)
                ResolveClientConn(false);

            if (_pendingHostConns.Count > 0)
            {
                _hostConnScratch.Clear();
                foreach (var kv in _pendingHostConns)
                    if (now >= kv.Value)
                        _hostConnScratch.Add(kv.Key);

                for (var i = 0; i < _hostConnScratch.Count; i++)
                    ResolveHostConnAsRelay(_hostConnScratch[i]);
            }

            if (_relayUdpEndPoint == null)
                return;

            if (_serverPunches.Count > 0)
            {
                _punchScratch.Clear();

                foreach (var kv in _serverPunches)
                {
                    var session = kv.Value;

                    if (now >= session.deadline)
                    {
                        _punchScratch.Add(kv.Key);
                        continue;
                    }

                    if (session.done || now < session.nextSendTime)
                        continue;

                    serverNat?.SendNatIntroduceRequest(_relayUdpEndPoint, kv.Key);
                    session.nextSendTime = now + 0.5f;
                }

                for (var i = 0; i < _punchScratch.Count; i++)
                    _serverPunches.Remove(_punchScratch[i]);
            }

            if (_clientPunch != null)
            {
                if (now >= _clientPunch.deadline)
                {
                    _clientPunch = null;
                }
                else if (!_clientPunch.done && now >= _clientPunch.nextSendTime)
                {
                    clientNat?.SendNatIntroduceRequest(_relayUdpEndPoint, _clientPunch.token);
                    _clientPunch.nextSendTime = now + 0.5f;
                }
            }
        }

        public void ReceiveMessages(float delta)
        {
            if (_isUsingUDP)
            {
                if (_udpClient is { IsRunning: true })
                    _udpClient.PollEvents();
                if (_udpServer is { IsRunning: true })
                    _udpServer.PollEvents();
                PollNatPunch();
            }
            else
            {
                _server?.ProcessMessageQueue();
                _client?.ProcessMessageQueue();
            }
            PollWebRtcPeers();
            PumpLoopback();
        }

        public void UnityUpdate(float delta)
        {
            ReceiveMessages(delta);
        }

        public void SendMessages(float delta)
        {
            if (_isUsingUDP)
            {
                var dInMs = delta * 1000f;

                if (_udpClient is { IsRunning: true })
                    _udpClient.ManualUpdate(dInMs);
                if (_udpServer is { IsRunning: true })
                    _udpServer.ManualUpdate(dInMs);
            }
        }

        public bool FlushConnection(Connection conn, bool asServer)
        {
            if (asServer)
            {
                if (listenerState != ConnectionState.Connected)
                    return false;

                if (!_isUsingUDP)
                    return true;

                if (serverNatEnabled && _p2pSessionConns.Contains(conn.connectionId))
                {
                    if (_p2pPeersByConnId.TryGetValue(conn.connectionId, out var p2pPeer))
                        p2pPeer.FlushSends();
                    return true;
                }

                _relayServerPeer?.FlushSends();
                return true;
            }

            if (clientState != ConnectionState.Connected)
                return false;

            if (!_isUsingUDP)
                return true;

            if (clientNatEnabled && _clientP2pSession && _p2pHostPeer != null)
            {
                _p2pHostPeer.FlushSends();
                return true;
            }

            _relayClientPeer?.FlushSends();
            return true;
        }

        private void OnDisable()
        {
            StopListening();
            Disconnect();
            CleanupUdp();
        }
    }
}
