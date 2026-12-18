using System;
using System.Collections.Generic;
using PurrNet.Authentication;
using PurrNet.Logging;
using PurrNet.Packing;
using PurrNet.Pooling;
using PurrNet.Transports;
using UnityEngine;

namespace PurrNet.Modules
{
    [Serializable]
    public struct ServerLoginResponse : IPackedAuto
    {
        public PlayerID playerId { get; }

        public NetworkID lastNidId { get; }

        public string cookie { get; }

        public ServerLoginResponse(PlayerID playerId, NetworkID lastNidId, string cookie = null)
        {
            this.playerId = playerId;
            this.lastNidId = lastNidId;
            this.cookie = cookie;
        }
    }

    [Serializable]
    public struct PlayerJoinedEvent : IPackedAuto
    {
        public PlayerID playerId { get; }

        public Connection connection { get; }

        public NetworkID? lastNidId { get; }

        /// <summary>
        /// SHA-256 of the player's reconnect cookie, or null when the rules don't share cookies. Never the cookie
        /// itself: whoever has that can log in as the player.
        /// </summary>
        public string cookie { get; }

        public PlayerJoinedEvent(PlayerID playerId, Connection connection, NetworkID? lastNid, string cookie)
        {
            this.playerId = playerId;
            this.connection = connection;
            this.lastNidId = lastNid;
            this.cookie = cookie;
        }
    }

    [Serializable]
    public struct PlayerLeftEvent : IPackedAuto
    {
        public PlayerID playerId { get; }

        public PlayerLeftEvent(PlayerID playerId)
        {
            this.playerId = playerId;
        }
    }

    [Serializable]
    public struct PlayerSnapshotEvent : IPackedAuto
    {
        public DisposableList<PlayerJoinedEvent> events { get; }

        public PlayerSnapshotEvent(DisposableList<PlayerJoinedEvent> snapshot)
        {
            this.events = snapshot;
        }
    }

    /// <summary>
    /// Server -> client: the server kicked this client's player and is about to close the connection. The client
    /// acks with <see cref="PlayerKickedAck"/> and reports the disconnect that follows with
    /// <see cref="ClientDisconnectInfo.wasKicked"/>.
    /// </summary>
    public struct PlayerKickedPacket : IPackedAuto
    {
    }

    /// <summary>
    /// Client -> server ack of a <see cref="PlayerKickedPacket"/>, so the server can close the connection without
    /// waiting for the timeout.
    /// </summary>
    public struct PlayerKickedAck : IPackedAuto
    {
    }

    public delegate void OnPlayerJoinedEvent(PlayerID player, bool isReconnect, bool asServer);

    public delegate void OnPlayerLeftEvent(PlayerID player, bool asServer);

    public delegate void OnPlayerEvent(PlayerID player);

    [PackerDependencies]
    public class PlayersManager : INetworkModule, IConnectionListener, IConnectionStateListener, IPlayerBroadcaster, IPromoteToServerModule, ITransferToNewServer, IPostTransferToNewServer, IFixedUpdate
    {
        /// <summary>
        /// How long the server waits for a kicked client's <see cref="PlayerKickedAck"/> before it closes the
        /// connection anyway.
        /// </summary>
        public const float KICK_ACK_TIMEOUT = 2f;

        private struct PendingKick
        {
            public Connection conn;
            public float sentAt;
        }

        private readonly List<PendingKick> _pendingKicks = new List<PendingKick>();

        private readonly AuthModule _authModule;
        private readonly BroadcastModule _broadcastModule;
        private readonly ITransport _transport;
        private readonly NetworkManager _networkManager;

        private readonly Dictionary<string, PlayerID> _cookieToPlayerId = new Dictionary<string, PlayerID>();
        private readonly Dictionary<PlayerID, string> _playerIdToCookie = new Dictionary<PlayerID, string>();

        // What a client knows about the other players' cookies. Once promoted it recognises them by these.
        private readonly Dictionary<string, PlayerID> _cookieHashToPlayerId = new Dictionary<string, PlayerID>();
        private readonly Dictionary<PlayerID, string> _playerIdToCookieHash = new Dictionary<PlayerID, string>();

        // Players of this session the new host of a transfer had not seen back yet. Kept with their cookie hashes, so
        // this client still knows them if it has to take over as well before they arrive.
        private readonly List<PlayerID> _carriedPlayers = new List<PlayerID>();

        /// <summary>Players of this session a transfer left behind that the current host has not seen back yet.</summary>
        internal IReadOnlyList<PlayerID> carriedPlayers => _carriedPlayers;

        private string _localCookie;

        /// <summary>
        /// On a promoted host: the cookie its player logged in with as a client, for its own client to log in with
        /// again when cookies live with the connection and would otherwise be gone.
        /// </summary>
        internal string promotedLocalCookie { get; set; }

        private ulong _playerIdCounter;

        private readonly Dictionary<Connection, PlayerID>
            _connectionToPlayerId = new Dictionary<Connection, PlayerID>();

        private readonly Dictionary<PlayerID, Connection> _playerToConnection = new Dictionary<PlayerID, Connection>();

        private readonly List<PlayerID> _players = new List<PlayerID>();
        private readonly HashSet<PlayerID> _allSeenPlayers = new HashSet<PlayerID>();
        private readonly HashSet<int> _promotedStaleConnectionIds = new HashSet<int>();
        private PlayerID? _promotedLocalPlayerId;
        private bool _isPromotingToServer;

        public IReadOnlyList<PlayerID> players => _players;

        public PlayerID? localPlayerId { get; private set; }

        public NetworkID? lastNid { get; private set; }

        public MTUExceededBehaviour mtuExceededBehaviour => _networkManager.mtuExceededBehaviour;

        public int GetMTU(PlayerID player, Channel channel, bool asServer)
        {
            if (!asServer)
            {
                return _networkManager.rawTransport.GetMTU(default, channel, false);
            }

            if (_playerToConnection.TryGetValue(player, out var p))
                return _networkManager.rawTransport.GetMTU(p, channel, true);

            if (player == PlayerID.hostView)
                return ushort.MaxValue;

            return 500;
        }

        /// <summary>
        /// First callback for whne a new player has joined
        /// </summary>
        public event OnPlayerJoinedEvent onPrePlayerJoined;

        /// <summary>
        /// Callback for when a new player has joined
        /// </summary>
        public event OnPlayerJoinedEvent onPlayerJoined;

        /// <summary>
        /// Last callback for when a new player has joined
        /// </summary>
        public event OnPlayerJoinedEvent onPostPlayerJoined;

        /// <summary>
        /// First callback for when a player has left
        /// </summary>
        public event OnPlayerLeftEvent onPrePlayerLeft;

        /// <summary>
        /// Callback for when a player has left
        /// </summary>
        public event OnPlayerLeftEvent onPlayerLeft;

        /// <summary>
        /// Last callback for when a player has left
        /// </summary>
        public event OnPlayerLeftEvent onPostPlayerLeft;

        /// <summary>
        /// Callback for when the local player has received their PlayerID
        /// </summary>
        public event OnPlayerEvent onLocalPlayerReceivedID;

        public event Action<NetworkID> onNetworkIDReceived;

        private bool _asServer;

        private PlayersBroadcaster _playerBroadcaster;

        internal void SetBroadcaster(PlayersBroadcaster broadcaster)
        {
            _playerBroadcaster = broadcaster;
        }

        internal event Action onBeforeReliableOrderedSend
        {
            add => _playerBroadcaster.onBeforeReliableOrderedSend += value;
            remove => _playerBroadcaster.onBeforeReliableOrderedSend -= value;
        }

        public void Send<T>(PlayerID player, T data, Channel method = Channel.ReliableOrdered,
            MTUExceededBehaviour? mtuOverride = null)
            => _playerBroadcaster.Send(player, data, method, mtuOverride);

        public void Send<T>(IReadOnlyList<PlayerID> collection, T data, Channel method = Channel.ReliableOrdered,
            MTUExceededBehaviour? mtuOverride = null)
            => _playerBroadcaster.Send(collection, data, method, mtuOverride);

        public void SendList<T>(IList<PlayerID> collection, T data, Channel method = Channel.ReliableOrdered,
            MTUExceededBehaviour? mtuOverride = null)
            => _playerBroadcaster.Send(collection, data, method, mtuOverride);

        public void Send<T>(IEnumerable<PlayerID> collection, T data, Channel method = Channel.ReliableOrdered,
            MTUExceededBehaviour? mtuOverride = null)
            => _playerBroadcaster.Send(collection, data, method, mtuOverride);

        public void SendToServer<T>(T data, Channel method = Channel.ReliableOrdered,
            MTUExceededBehaviour? mtuOverride = null)
            => _playerBroadcaster.SendToServer(data, method, mtuOverride);

        internal bool keepsHostView => _playerBroadcaster != null && _playerBroadcaster.keepsHostView;

        internal void SendToHostView<T>(T data, Channel method = Channel.ReliableOrdered)
            => _playerBroadcaster.SendToHostView(data, method);

        internal bool TryGetHostViewConnection(out Connection conn)
        {
            var local = _networkManager.localPlayer;
            conn = default;
            return !local.isServer && TryGetConnection(local, out conn);
        }

        public void SendToAll<T>(T data, Channel method = Channel.ReliableOrdered,
            MTUExceededBehaviour? mtuOverride = null)
            => _playerBroadcaster.SendToAll(data, method, mtuOverride);

        public void Unsubscribe<T>(PlayerBroadcastDelegate<T> callback) where T : new()
            => _playerBroadcaster.Unsubscribe(callback);

        public void Subscribe<T>(PlayerBroadcastDelegate<T> callback) where T : new()
            => _playerBroadcaster.Subscribe(callback);

        internal void RegisterImmediateType<T>()
            => _broadcastModule.RegisterImmediateType<T>();

        internal void UnregisterImmediateType<T>()
            => _broadcastModule.UnregisterImmediateType<T>();

        public PlayersManager(NetworkManager nm, AuthModule auth, BroadcastModule broadcaster)
        {
            _networkManager = nm;
            _transport = nm.transport.transport;
            _authModule = auth;
            _broadcastModule = broadcaster;
        }

        /// <summary>
        /// Try to get the connection of a playerId.
        /// For bots, this will always return false.
        /// </summary>
        /// <param name="playerId"></param>
        /// <param name="conn"></param>
        /// <returns>The network connection tied to this player</returns>
        public bool TryGetConnection(PlayerID playerId, out Connection conn)
        {
            if (playerId.isBot)
            {
                conn = default;
                return false;
            }

            return _playerToConnection.TryGetValue(playerId, out conn);
        }

        /// <summary>
        /// Check if a playerId is connected to the server.
        /// </summary>
        /// <param name="playerId">PlayerID to check</param>
        /// <returns>Whether the player is connected</returns>
        public bool IsPlayerConnected(PlayerID playerId)
        {
            return _playerToConnection.ContainsKey(playerId);
        }

        /// <summary>
        /// Try to get the playerId of a connection.
        /// </summary>
        public bool TryGetPlayer(Connection conn, out PlayerID playerId)
        {
            return _connectionToPlayerId.TryGetValue(conn, out playerId);
        }

        internal bool TryGetAuthenticatedPlayer(Connection conn, out PlayerID playerId)
        {
            if (_asServer && !_isPromotingToServer &&
                _connectionToPlayerId.TryGetValue(conn, out playerId) && !playerId.isServer)
                return true;

            playerId = default;
            return false;
        }

        /// <summary>
        /// Check if a playerId is the local player.
        /// </summary>
        public bool IsLocalPlayer(PlayerID playerId)
        {
            return localPlayerId == playerId;
        }

        /// <summary>
        /// Check if a playerId is the local player.
        /// </summary>
        public bool IsLocalPlayer(PlayerID? playerId)
        {
            return localPlayerId == playerId;
        }

        /// <summary>
        /// Check if a playerId is a valid player.
        /// A valid player is a player that is connected to the server.
        /// </summary>
        public bool IsValidPlayer(PlayerID playerId)
        {
            return _players.Contains(playerId);
        }

        /// <summary>
        /// Check if a playerId is a valid player.
        /// A valid player is a player that is connected to the server.
        /// </summary>
        public bool IsValidPlayer(PlayerID? playerId)
        {
            if (!playerId.HasValue)
                return false;
            return _players.Contains(playerId.Value);
        }

        /// <summary>
        /// Create a new bot player and add it to the connected players list.
        /// </summary>
        /// <returns>The playerId of the new bot player</returns>
        public PlayerID CreateBot()
        {
            if (!_asServer)
                throw new InvalidOperationException("Cannot create a bot from a client.");

            var playerId = new PlayerID(++_playerIdCounter, true);
            if (RegisterPlayer(default, playerId, out var isReconnect))
            {
                SendNewUserToAllClients(default, playerId);
                TriggerOnJoinedEvent(playerId, isReconnect);
            }
            return playerId;
        }

        /// <summary>
        /// Kick a player from the server.
        /// The player leaves at once. If the user has a connection, the client is told it was kicked
        /// (<see cref="ClientDisconnectInfo.wasKicked"/>) and the connection is closed when it acks, or after
        /// <see cref="KICK_ACK_TIMEOUT"/> seconds.
        /// </summary>
        /// <param name="playerId"></param>
        public void KickPlayer(PlayerID playerId)
        {
            if (_playerToConnection.TryGetValue(playerId, out var conn))
                CloseKickedConnection(conn);
            UnregisterPlayer(playerId);
            SendUserLeftToAllClients(playerId);
        }

        private void CloseKickedConnection(Connection conn)
        {
            // Closing at once would drop the packet: the transport stops sending once it starts disconnecting.
            try
            {
                _broadcastModule.Send(conn, new PlayerKickedPacket());
            }
            catch (Exception e)
            {
                PurrLogger.LogException(e);
                _transport.CloseConnection(conn);
                return;
            }

            for (int i = 0; i < _pendingKicks.Count; i++)
            {
                if (_pendingKicks[i].conn == conn)
                    return;
            }

            _pendingKicks.Add(new PendingKick
            {
                conn = conn,
                sentAt = Time.unscaledTime
            });
        }

        private void OnPlayerKickedAck(Connection conn, PlayerKickedAck _, bool asServer)
        {
            if (!asServer)
                return;

            for (int i = _pendingKicks.Count - 1; i >= 0; i--)
            {
                if (_pendingKicks[i].conn != conn)
                    continue;

                _pendingKicks.RemoveAt(i);
                _transport.CloseConnection(conn);
                return;
            }
        }

        private void OnPlayerKicked(Connection conn, PlayerKickedPacket _, bool asServer)
        {
            if (asServer)
                return;

            _networkManager.MarkClientKicked();

            try
            {
                _broadcastModule.SendToServer(new PlayerKickedAck());
            }
            catch (Exception e)
            {
                PurrLogger.LogException(e);
            }
        }

        public void FixedUpdate()
        {
            if (_pendingKicks.Count == 0)
                return;

            float now = Time.unscaledTime;
            for (int i = _pendingKicks.Count - 1; i >= 0; i--)
            {
                var pending = _pendingKicks[i];
                if (now - pending.sentAt <= KICK_ACK_TIMEOUT)
                    continue;

                _pendingKicks.RemoveAt(i);
                _transport.CloseConnection(pending.conn);
            }
        }

        public void PromoteToServerModule()
        {
            _isPromotingToServer = true;
            _promotedLocalPlayerId = localPlayerId;

            // Its own client logs in to this server next, and keeps its id whether or not the rules share cookies.
            if (localPlayerId.HasValue && !string.IsNullOrEmpty(_localCookie))
                RememberCookieHash(localPlayerId.Value, HashCookie(_localCookie));
            promotedLocalCookie = _localCookie;
            _localCookie = null;

            Disable(false);
            _asServer = true;
            Enable(true);

            lastNid = null;
            localPlayerId = null;
        }

        public void TransferToNewServer()
        {
            for (var i = 0; i < _players.Count; i++)
            {
                var player = _players[i];
                if (!player.isBot && !player.isServer && player != localPlayerId && !_carriedPlayers.Contains(player))
                    _carriedPlayers.Add(player);
            }

            if (localPlayerId.HasValue)
                _carriedPlayers.Remove(localPlayerId.Value);

            // The new server sends its own, for the players it has. Players still on their way keep theirs.
            using (var known = DisposableList<PlayerID>.Create(_playerIdToCookieHash.Keys))
            {
                for (var i = 0; i < known.Count; i++)
                {
                    if (!_carriedPlayers.Contains(known[i]))
                        ForgetCookieHash(known[i]);
                }
            }

            _localCookie = null;
            lastNid = null;
            localPlayerId = null;
            for (var i = _players.Count - 1; i >= 0; i--)
                UnregisterPlayer(_players[i]);
        }

        public void PostTransferToNewServer()
        {
            /*for (var i = _players.Count - 1; i >= 0; i--)
                UnregisterPlayer(_players[i]);*/
        }

        public void PostPromoteToServerModule()
        {
            using var keys = DisposableList<Connection>.Create(_connectionToPlayerId.Keys);
            for (var i = 0; i < keys.Count; i++)
            {
                if (_promotedLocalPlayerId.HasValue &&
                    _connectionToPlayerId.TryGetValue(keys[i], out var playerId) &&
                    playerId == _promotedLocalPlayerId.Value)
                {
                    _connectionToPlayerId.Remove(keys[i]);
                    _playerToConnection.Remove(playerId);
                    _promotedStaleConnectionIds.Add(keys[i].connectionId);
                    continue;
                }

                try
                {
                    _networkManager.TriggerConnectionLeft(keys[i], true);
                }
                catch (Exception e) { PurrLogger.LogException(e); }
            }

            _connectionToPlayerId.Clear();
            _promotedLocalPlayerId = null;
            _isPromotingToServer = false;
        }

        public void Enable(bool asServer)
        {
            _asServer = asServer;

            if (asServer)
            {
                _authModule.onConnection += OnClientAuthed;
                _broadcastModule.Subscribe<PlayerKickedAck>(OnPlayerKickedAck);
            }
            else
            {
                _broadcastModule.Subscribe<PlayerKickedPacket>(OnPlayerKicked);
                _broadcastModule.Subscribe<ServerLoginResponse>(OnClientLoginResponse);
                _broadcastModule.Subscribe<PlayerSnapshotEvent>(OnPlayerSnapshotEvent);
                _broadcastModule.Subscribe<PlayerJoinedEvent>(OnPlayerJoinedEvent);
                _broadcastModule.Subscribe<PlayerLeftEvent>(OnPlayerLeftEvent);
            }
        }

        public void Disable(bool asServer)
        {
            if (asServer)
            {
                _authModule.onConnection -= OnClientAuthed;
                _broadcastModule.Unsubscribe<PlayerKickedAck>(OnPlayerKickedAck);
                _pendingKicks.Clear();
            }
            else
            {
                _broadcastModule.Unsubscribe<PlayerKickedPacket>(OnPlayerKicked);
                _broadcastModule.Unsubscribe<ServerLoginResponse>(OnClientLoginResponse);
                _broadcastModule.Unsubscribe<PlayerSnapshotEvent>(OnPlayerSnapshotEvent);
                _broadcastModule.Unsubscribe<PlayerJoinedEvent>(OnPlayerJoinedEvent);
                _broadcastModule.Unsubscribe<PlayerLeftEvent>(OnPlayerLeftEvent);
            }
        }

        /// <summary>
        /// Try to get the cookie of a playerId.
        /// Good for session management. Only the server knows the cookies of other players.
        /// </summary>
        public bool TryGetCookie(PlayerID playerId, out string cookie)
        {
            return _playerIdToCookie.TryGetValue(playerId, out cookie);
        }

        private static string HashCookie(string cookie)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(cookie)));
        }

        private void ForgetCookieHash(PlayerID playerId)
        {
            if (!_playerIdToCookieHash.TryGetValue(playerId, out var hash))
                return;

            _playerIdToCookieHash.Remove(playerId);
            if (_cookieHashToPlayerId.TryGetValue(hash, out var mapped) && mapped == playerId)
                _cookieHashToPlayerId.Remove(hash);
        }

        private void RememberCookieHash(PlayerID playerId, string hash)
        {
            _playerIdToCookieHash[playerId] = hash;
            _cookieHashToPlayerId[hash] = playerId;
        }

        private bool TryGetPlayerOfCookie(string cookie, out PlayerID playerId)
        {
            if (cookie == null)
            {
                playerId = default;
                return false;
            }

            if (_cookieToPlayerId.TryGetValue(cookie, out playerId))
                return true;

            if (_cookieHashToPlayerId.Count == 0 || !_cookieHashToPlayerId.TryGetValue(HashCookie(cookie), out playerId))
                return false;

            _cookieToPlayerId[cookie] = playerId;
            _playerIdToCookie[playerId] = cookie;
            return true;
        }

        private void OnClientAuthed(Connection conn, AuthenticationResponse data)
        {
            for (int i = 0; i < _pendingKicks.Count; i++)
            {
                if (_pendingKicks[i].conn == conn)
                    return;
            }

            if (!_isPromotingToServer && _connectionToPlayerId.TryGetValue(conn, out var registered) &&
                (!TryGetPlayerOfCookie(data.cookie, out var claimed) || claimed != registered))
                return;

            if (!TryGetPlayerOfCookie(data.cookie, out var playerId))
            {
                playerId = new PlayerID(++_playerIdCounter, false);

                if (data.cookie != null)
                {
                    _cookieToPlayerId.Add(data.cookie, playerId);
                    _playerIdToCookie.Add(playerId, data.cookie);
                }
            }

            if (_players.Contains(playerId))
            {
                if (_playerToConnection.TryGetValue(playerId, out var oldConn) && oldConn != conn)
                {
                    PurrLogger.LogWarning(
                        "Client reconnected with the cookie of a still-connected player; closing their previous connection.");
                    UnregisterPlayer(playerId);
                    SendUserLeftToAllClients(playerId);
                    _transport.CloseConnection(oldConn);
                }
                else if (_playerToConnection.ContainsKey(playerId))
                {
                    _transport.CloseConnection(conn);
                    PurrLogger.LogError(
                        "Client connected using a cookie from an already connected player; closing their connection.");
                    return;
                }
            }

            var lastNidId = new NetworkID(0, playerId);
            if (_lastNidId.TryGetValue(playerId, out var lastNidRes))
                lastNidId = lastNidRes;

            _broadcastModule.Send(conn, new ServerLoginResponse(playerId, lastNidId, data.cookie));

            SendSnapshotToClient(conn);
            if (IsPlayerConnection(conn, playerId))
            {
                SendNewUserToAllClients(conn, playerId);
                TriggerOnJoinedEvent(playerId, true);
            }
            else if (RegisterPlayer(conn, playerId, out var isReconnect))
            {
                SendNewUserToAllClients(conn, playerId);
                TriggerOnJoinedEvent(playerId, isReconnect);
            }
        }

        private void OnPlayerJoinedEvent(Connection conn, PlayerJoinedEvent data, bool asServer)
        {
            if (RegisterPlayer(data.connection, data.playerId, out var isReconnect))
            {
                _carriedPlayers.Remove(data.playerId);
                if (data.cookie != null)
                    RememberCookieHash(data.playerId, data.cookie);

                if (data.lastNidId.HasValue)
                    _lastNidId[data.playerId] = data.lastNidId.Value;

                _playerIdCounter = Math.Max(_playerIdCounter, data.playerId.id.value);

                TriggerOnJoinedEvent(data.playerId, isReconnect);
            }
        }

        private void OnPlayerLeftEvent(Connection conn, PlayerLeftEvent data, bool asServer)
        {
            if (_carriedPlayers.Remove(data.playerId))
                ForgetCookieHash(data.playerId);
            UnregisterPlayer(data.playerId);
        }

        private void OnPlayerSnapshotEvent(Connection conn, PlayerSnapshotEvent data, bool asServer)
        {
            using (data.events)
            {
                for (var i = 0; i < data.events.Count; i++)
                {
                    var evt = data.events[i];
                    OnPlayerJoinedEvent(conn, evt, asServer);
                }
            }
        }

        private void OnClientLoginResponse(Connection conn, ServerLoginResponse data, bool asServer)
        {
            _networkManager.ResetClientForNewServer();

            if (!string.IsNullOrEmpty(data.cookie))
                _authModule.SetClientConnectionCookie(data.cookie);
            _localCookie = data.cookie;

            localPlayerId = data.playerId;
            lastNid = data.lastNidId;
            onLocalPlayerReceivedID?.Invoke(data.playerId);
            onNetworkIDReceived?.Invoke(data.lastNidId);
        }

        private void SendNewUserToAllClients(Connection conn, PlayerID playerId)
        {
            SendToLoggedIn(GetPlayerJoinEvent(playerId, conn));
        }

        private readonly List<Connection> _loggedInConnections = new List<Connection>();

        // Connections that have not logged in get the whole roster when they do.
        private void SendToLoggedIn<T>(T data, Connection? except = null)
        {
            _loggedInConnections.Clear();
            foreach (var conn in _connectionToPlayerId.Keys)
            {
                if (conn != except)
                    _loggedInConnections.Add(conn);
            }

            _broadcastModule.Send(_loggedInConnections, data);
        }

        private PlayerJoinedEvent GetPlayerJoinEvent(PlayerID playerId, Connection conn)
        {
            string cookie = null;
            NetworkID? playerLastNid = null;

            if (_networkManager.networkRules && _networkManager.networkRules.ShouldSharePlayerCookiesWithPeers())
            {
                if (!_playerIdToCookieHash.TryGetValue(playerId, out cookie) &&
                    _playerIdToCookie.TryGetValue(playerId, out var playerCookie))
                {
                    cookie = HashCookie(playerCookie);
                    RememberCookieHash(playerId, cookie);
                }

                if (_lastNidId.TryGetValue(playerId, out var lastNidId))
                    playerLastNid = lastNidId;
            }

            return new PlayerJoinedEvent(playerId, conn, playerLastNid, cookie);
        }

        private void SendUserLeftToAllClients(PlayerID playerId)
        {
            Connection? left = _playerToConnection.TryGetValue(playerId, out var conn) ? conn : null;
            SendToLoggedIn(new PlayerLeftEvent(playerId), left);
        }

        private void SendSnapshotToClient(Connection conn)
        {
            using var batch = DisposableList<PlayerJoinedEvent>.Create(_players.Count);
            foreach (var (playerId, playerConn) in _playerToConnection)
                batch.Add(GetPlayerJoinEvent(playerId, playerConn));
            _broadcastModule.Send(conn, new PlayerSnapshotEvent(batch));
        }

        private bool IsPlayerConnection(Connection conn, PlayerID playerId)
        {
            return _connectionToPlayerId.TryGetValue(conn, out var registeredPlayer) &&
                   registeredPlayer == playerId;
        }

        private bool RegisterPlayer(Connection conn, PlayerID player, out bool isReconnect)
        {
            if (_connectionToPlayerId.ContainsKey(conn))
            {
                isReconnect = false;
                return false;
            }

            if (!_players.Contains(player))
                _players.Add(player);

            if (conn.isValid)
            {
                if (_playerToConnection.TryGetValue(player, out var staleConn) && staleConn != conn)
                    _connectionToPlayerId.Remove(staleConn);

                _connectionToPlayerId[conn] = player;
                _playerToConnection[player] = conn;
            }

            isReconnect = !_allSeenPlayers.Add(player);
            return true;
        }

        private void TriggerOnJoinedEvent(PlayerID player, bool isReconnect)
        {
            try
            {
                onPrePlayerJoined?.Invoke(player, isReconnect, _asServer);
            }
            catch (Exception e) { PurrLogger.LogException(e); }

            try
            {
                onPlayerJoined?.Invoke(player, isReconnect, _asServer);
            }
            catch (Exception e) { PurrLogger.LogException(e); }

            try
            {
                onPostPlayerJoined?.Invoke(player, isReconnect, _asServer);
            }
            catch (Exception e) { PurrLogger.LogException(e); }
        }

        private void UnregisterPlayer(Connection conn)
        {
            if (!_connectionToPlayerId.TryGetValue(conn, out var playerID))
                return;

            try
            {
                onPrePlayerLeft?.Invoke(playerID, _asServer);
            }
            catch (Exception e) { PurrLogger.LogException(e); }

            _players.Remove(playerID);
            _playerToConnection.Remove(playerID);
            _connectionToPlayerId.Remove(conn);

            try
            {
                onPlayerLeft?.Invoke(playerID, _asServer);
            }
            catch (Exception e) { PurrLogger.LogException(e); }

            try
            {
                onPostPlayerLeft?.Invoke(playerID, _asServer);
            }
            catch (Exception e) { PurrLogger.LogException(e); }
        }

        private void UnregisterPlayer(PlayerID playerId)
        {
            try
            {
                onPrePlayerLeft?.Invoke(playerId, _asServer);
            }
            catch (Exception e) { PurrLogger.LogException(e); }

            if (_playerToConnection.TryGetValue(playerId, out var conn))
                _connectionToPlayerId.Remove(conn);
            _players.Remove(playerId);
            _playerToConnection.Remove(playerId);

            try
            {
                onPlayerLeft?.Invoke(playerId, _asServer);
            }
            catch (Exception e) { PurrLogger.LogException(e); }

            try
            {
                onPostPlayerLeft?.Invoke(playerId, _asServer);
            }
            catch (Exception e) { PurrLogger.LogException(e); }
        }

        public void OnConnected(Connection conn, bool asServer)
        {
            if (asServer)
                _promotedStaleConnectionIds.Remove(conn.connectionId);
        }

        public void OnConnectionState(ConnectionState state, bool asServer)
        {
            if (!asServer || state != ConnectionState.Disconnected)
                return;

            _pendingKicks.Clear();

            for (var i = _players.Count - 1; i >= 0; i--)
                UnregisterPlayer(_players[i]);
        }

        public void OnDisconnected(Connection conn, bool asServer)
        {
            if (!asServer) return;

            for (int i = _pendingKicks.Count - 1; i >= 0; i--)
            {
                if (_pendingKicks[i].conn == conn)
                    _pendingKicks.RemoveAt(i);
            }

            if (_promotedStaleConnectionIds.Remove(conn.connectionId))
                return;

            if (_connectionToPlayerId.TryGetValue(conn, out var playerId))
                SendUserLeftToAllClients(playerId);

            UnregisterPlayer(conn);
        }

        readonly Dictionary<PlayerID, NetworkID> _lastNidId = new Dictionary<PlayerID, NetworkID>();

        /// <summary>Raises a player's last id to one of its objects' ids. Never lowers it.</summary>
        internal void RegisterKnownClientId(NetworkID nid)
        {
            if (!_lastNidId.TryGetValue(nid.scope, out var last) || last.id.value < nid.id.value)
                _lastNidId[nid.scope] = nid;
        }

        public void RegisterClientLastId(PlayerID player, NetworkID lastNidID)
        {
            _lastNidId[player] = lastNidID;
        }
    }
}
