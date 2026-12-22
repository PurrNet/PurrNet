using System;
using System.Collections.Generic;
using PurrNet.Logging;
using PurrNet.Modules;
using PurrNet.Transports;
using PurrNet.Utils;
using UnityEngine;

namespace PurrNet
{
    /// <summary>
    /// How the client connection ended.
    /// </summary>
    public readonly struct ClientDisconnectInfo
    {
        /// <summary>The connection that ended.</summary>
        public Connection connection { get; }

        /// <summary>The reason reported by the transport.</summary>
        public DisconnectReason reason { get; }

        /// <summary>
        /// True when this process asked for the disconnect (StopClient, or a promotion or transfer that restarted
        /// the client). False when the server or the network ended the connection.
        /// </summary>
        public bool wasLocalRequest { get; }

        /// <summary>
        /// True when the server kicked this client (<see cref="PurrNet.Modules.PlayersManager.KickPlayer"/>) or
        /// refused its login: the host is still there, so this is not a host loss.
        /// </summary>
        public bool wasKicked { get; }

        public ClientDisconnectInfo(Connection connection, DisconnectReason reason, bool wasLocalRequest)
            : this(connection, reason, wasLocalRequest, false)
        {
        }

        public ClientDisconnectInfo(Connection connection, DisconnectReason reason, bool wasLocalRequest, bool wasKicked)
        {
            this.connection = connection;
            this.reason = reason;
            this.wasLocalRequest = wasLocalRequest;
            this.wasKicked = wasKicked;
        }
    }

    public sealed partial class NetworkManager
    {
        /// <summary>
        /// Fires when the client connection ends, with whether this process asked for it. A lost host shows up
        /// here with <see cref="ClientDisconnectInfo.wasLocalRequest"/> false.
        /// </summary>
        public event Action<ClientDisconnectInfo> onClientDisconnected;

        // Set by every local request to stop the client; consumed by the next client disconnect.
        private bool _clientStopRequested;

        // Set when the server says it kicked or refused this client; consumed by the next client disconnect.
        private bool _clientKicked;

        internal void MarkClientKicked()
        {
            _clientKicked = true;
        }

        private void RaiseClientDisconnected(Connection conn, DisconnectReason reason)
        {
            bool local = _clientStopRequested;
            bool kicked = _clientKicked;
            _clientStopRequested = false;
            _clientKicked = false;

            // The new server does not want this client, so the transfer must not connect it again.
            if (kicked && isTranferingToNewServer)
                LeaveHostMigration();

            try
            {
                onClientDisconnected?.Invoke(new ClientDisconnectInfo(conn, reason, local, kicked));
            }
            catch (Exception e)
            {
                PurrLogger.LogException(e);
            }
        }

        /// <summary>
        /// Fires when something calls <see cref="StopClient"/>, also when the client is not connected at that moment,
        /// or <see cref="StopServer"/> during a promotion, when this peer is between the two roles.
        /// The stops PurrNet makes itself during a promotion or transfer do not raise it, so a host migration system
        /// can tell that the player is leaving.
        /// </summary>
        public event Action onClientStopRequested;

        private void RaiseClientStopRequested()
        {
            try
            {
                onClientStopRequested?.Invoke();
            }
            catch (Exception e)
            {
                PurrLogger.LogException(e);
            }
        }

        // The player left, and the migration has not finished stopping yet. It does not keep the old session for
        // another attempt, and a start asked for meanwhile waits, or the migration would stop that one as well.
        private bool _isLeavingHostMigration;
        private bool _startClientAfterLeaving;
        private bool _startServerAfterLeaving;

        private void LeaveHostMigration()
        {
            _isLeavingHostMigration = true;
            CancelHostMigration();
        }

        private void FinishLeavingHostMigration()
        {
            _isLeavingHostMigration = false;
            bool startServer = _startServerAfterLeaving;
            bool startClient = _startClientAfterLeaving;
            _startServerAfterLeaving = false;
            _startClientAfterLeaving = false;

            if (!isActiveAndEnabled)
                return;
            if (startServer)
                StartServer();
            if (startClient)
                StartClient();
        }

        /// <summary>
        /// When true, a PromoteToServer or TransferToNewServer that gives up (time limit, CancelHostMigration, or
        /// an error) keeps the client state preserved as if <see cref="PreserveClientStateForHostMigration"/> had
        /// been called again, so another attempt can start from the same world. StopClient never keeps it. Call
        /// <see cref="ReleaseClientStateForHostMigration"/> to give up for good. False, the default, cleans the
        /// client up after a failed attempt.
        /// </summary>
        public bool keepClientStateOnFailedHostMigration { get; set; }

        /// <summary>True while client state is kept for a host migration that has not started or completed.</summary>
        public bool isClientStatePreservedForHostMigration => _preserveClientStateForHostMigration;

        // ---- Roster of the players a promoted host waits for ----

        private readonly List<PlayerID> _hostMigrationPendingPlayers = new List<PlayerID>();
        private double _hostMigrationRosterDeadline;
        private int _hostMigrationRosterVersion;
        // Each roster settles once: a departure confirmed from inside a roster event would settle it again.
        private bool _hostMigrationRosterSettled;

        /// <summary>
        /// On a promoted host: how long players from the old session have to reconnect before they count as
        /// departed, in seconds. 0 waits until each is confirmed with
        /// <see cref="ConfirmHostMigrationPlayerDeparture"/>. Defaults to 30.
        /// </summary>
        public float hostMigrationRejoinTimeout { get; set; } = 30f;

        /// <summary>
        /// On a promoted host: players from the old session that have not reconnected yet, the promoted player's
        /// own client included when it migrates as host. Empty once the roster settled, and on every other peer.
        /// A listen host's own player is in it too, since a client cannot tell which player hosted: a migration
        /// system that knows the old host is gone confirms it with <see cref="ConfirmHostMigrationPlayerDeparture"/>.
        /// </summary>
        public IReadOnlyList<PlayerID> hostMigrationPendingPlayers => _hostMigrationPendingPlayers;

        /// <summary>True on a promoted host while some players from the old session have not reconnected or departed.</summary>
        public bool isHostMigrationRosterPending => _hostMigrationPendingPlayers.Count > 0;

        /// <summary>
        /// On a promoted host: a player from the old session reconnected. Fires after the player joined event.
        /// </summary>
        public event Action<PlayerID> onHostMigrationPlayerReturned;

        /// <summary>
        /// On a promoted host: a player from the old session will not be waited for any longer, because the
        /// rejoin timeout passed or <see cref="ConfirmHostMigrationPlayerDeparture"/> was called.
        /// </summary>
        public event Action<PlayerID> onHostMigrationPlayerDeparted;

        /// <summary>
        /// On a promoted host: every player from the old session has returned or departed. Also fires right after
        /// the promotion when nobody else was in the session.
        /// </summary>
        public event Action onHostMigrationRosterSettled;

        /// <summary>
        /// True while this server is one a client became through <see cref="PromoteToServer"/>: the objects of the old
        /// session, players' avatars included, are still here. False once the server stops.
        /// </summary>
        public bool isPromotedHost { get; private set; }

        /// <summary>
        /// Fires once a promotion is through: the old session's objects belong to this server, so it can spawn.
        /// Server events are subscribed before that, while <see cref="isPromotingToServer"/> is still true.
        /// </summary>
        internal event Action onPromotedToServer;

        private void RaisePromotedToServer()
        {
            try
            {
                onPromotedToServer?.Invoke();
            }
            catch (Exception e)
            {
                PurrLogger.LogException(e);
            }
        }

        /// <summary>True when <paramref name="player"/> is from the old session and has not reconnected to this promoted host yet.</summary>
        public bool IsHostMigrationPlayerPending(PlayerID player) => _hostMigrationPendingPlayers.Contains(player);

        /// <summary>
        /// Stops waiting for <paramref name="player"/> on a promoted host, for example when the lobby says they left.
        /// Returns false when the player was not pending.
        /// </summary>
        public bool ConfirmHostMigrationPlayerDeparture(PlayerID player)
        {
            if (!_hostMigrationPendingPlayers.Remove(player))
                return false;

            RaiseRosterEvent(onHostMigrationPlayerDeparted, player);
            RemoveDepartedPlayersObjects(player);
            SettleRosterIfDone();
            return true;
        }

        // Taken while the promoted client still sees the old session's player list. The promoted player is
        // expected too when its own client reconnects as host.
        private void CaptureHostMigrationRoster(PlayerID? promotedLocalPlayer)
        {
            _hostMigrationPendingPlayers.Clear();
            _hostMigrationRosterVersion++;
            _hostMigrationRosterSettled = false;

            bool localRejoins = _networkRules && _networkRules.ShouldMigrateAsHost();
            var known = players;
            for (var i = 0; i < known.Count; i++)
            {
                var player = known[i];
                if (player.isBot || player.isServer)
                    continue;
                if (!localRejoins && promotedLocalPlayer.HasValue && player == promotedLocalPlayer.Value)
                    continue;
                if (!_hostMigrationPendingPlayers.Contains(player))
                    _hostMigrationPendingPlayers.Add(player);
            }

            // Players still on their way from an earlier migration of this session, which the last host had not seen.
            if (TryGetModule(out PlayersManager playersManager, false))
            {
                var carried = playersManager.carriedPlayers;
                for (var i = 0; i < carried.Count; i++)
                {
                    if (!_hostMigrationPendingPlayers.Contains(carried[i]))
                        _hostMigrationPendingPlayers.Add(carried[i]);
                }
            }
        }

        private void StartHostMigrationRoster()
        {
            if (_hostMigrationPendingPlayers.Count == 0)
            {
                RaiseRosterSettled();
                return;
            }

            _hostMigrationRosterDeadline = hostMigrationRejoinTimeout > 0
                ? Time.unscaledTimeAsDouble + hostMigrationRejoinTimeout
                : double.MaxValue;
            WatchHostMigrationRoster(_hostMigrationRosterVersion);
        }

        private async void WatchHostMigrationRoster(int version)
        {
            try
            {
                while (version == _hostMigrationRosterVersion && _hostMigrationPendingPlayers.Count > 0)
                {
                    if (!this || serverState != ConnectionState.Connected)
                    {
                        _hostMigrationPendingPlayers.Clear();
                        return;
                    }

                    if (Time.unscaledTimeAsDouble >= _hostMigrationRosterDeadline)
                    {
                        using var departed = Pooling.DisposableList<PlayerID>.Create(_hostMigrationPendingPlayers);
                        _hostMigrationPendingPlayers.Clear();
                        for (var i = 0; i < departed.Count; i++)
                        {
                            RaiseRosterEvent(onHostMigrationPlayerDeparted, departed[i]);
                            RemoveDepartedPlayersObjects(departed[i]);
                        }
                        RaiseRosterSettled();
                        return;
                    }

                    await UnityLatestUpdate.NextUpdate();
                }
            }
            catch (Exception e)
            {
                PurrLogger.LogException(e);
            }
        }

        // Server-side player joined: a returning player leaves the pending roster.
        private void NoteHostMigrationPlayerJoined(PlayerID player)
        {
            if (!_hostMigrationPendingPlayers.Remove(player))
                return;

            RaiseRosterEvent(onHostMigrationPlayerReturned, player);
            SettleRosterIfDone();
        }

        private void SettleRosterIfDone()
        {
            if (_hostMigrationPendingPlayers.Count == 0)
                RaiseRosterSettled();
        }

        private void RaiseRosterSettled()
        {
            if (_hostMigrationRosterSettled)
                return;

            _hostMigrationRosterSettled = true;
            _hostMigrationRosterVersion++;
            try
            {
                onHostMigrationRosterSettled?.Invoke();
            }
            catch (Exception e)
            {
                PurrLogger.LogException(e);
            }
        }

        private static void RaiseRosterEvent(Action<PlayerID> evt, PlayerID player)
        {
            try
            {
                evt?.Invoke(player);
            }
            catch (Exception e)
            {
                PurrLogger.LogException(e);
            }
        }

        // A promoted host's own client logs in with the cookie its player had, once, so it keeps its id when cookies
        // live with the connection and the old one went with it.
        private void CarryPromotedPlayersCookie(CookiesModule cookies)
        {
            if (!isPromotedHost || !TryGetModule(out PlayersManager serverPlayers, true))
                return;

            var cookie = serverPlayers.promotedLocalCookie;
            serverPlayers.promotedLocalCookie = null;
            if (!string.IsNullOrEmpty(cookie) && cookies.Get(AuthModule.CONNECTION_COOKIE_KEY) == null)
                cookies.Set(AuthModule.CONNECTION_COOKIE_KEY, cookie, false);
        }

        // The player left for good: what a disconnect would have removed under the rules goes now. Runs after the
        // departed event, so a game that hands the objects to someone else first keeps them.
        private void RemoveDepartedPlayersObjects(PlayerID player)
        {
            try
            {
                if (TryGetModule(out GlobalOwnershipModule ownership, true))
                    ownership.RemoveObjectsOfDepartedOwner(player);
            }
            catch (Exception e)
            {
                PurrLogger.LogException(e);
            }
        }

        private void ClearHostMigrationRoster()
        {
            _hostMigrationPendingPlayers.Clear();
            _hostMigrationRosterVersion++;
        }
    }
}
