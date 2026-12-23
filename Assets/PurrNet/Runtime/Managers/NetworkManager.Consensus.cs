using System;
using System.Collections;
using System.Collections.Generic;
using PurrNet.Logging;
using PurrNet.Transports;
using UnityEngine.Scripting;

namespace PurrNet
{
    public sealed partial class NetworkManager
    {
        private bool ConsensusSelected => _transport is PurrTransport p && p.consensus;
        private PurrTransport _consensusTransport;
        private int _consensusSerial;
        private bool _claimed;
        private bool _createsRoom;
        // Local Discovery or an automatic region is still asking the balancer: the simulation has no room to take yet.
        private System.Threading.CancellationTokenSource _findingRoom;
        private string _consensusRoom;
        private int _consensusPort;
        private (Uri balancer, string project, string region) _consensusRoute;
        // The regions to ask for a new room, in order: the one chosen, or with Auto every one, nearest first.
        private string[] _consensusRegions;
        private PlayerID? _consensusPlayer;
        private List<PlayerID> _consensusPlayers;

        // Bind once at runner discovery. The signature uses only PurrNet and
        // BCL types so neither package needs a new assembly reference.
        [Preserve]
        private bool BindConsensus(out Func<(int serial, bool create, string room, int port)> request,
            out Action<int, uint, uint> applied, out Action<int, DisconnectReason> close)
            => BindConsensusV3(out request, out applied, out close);

        // Version 3 supports all eight bits of the roster and reconnect masks.
        // Keep the original entry point for older Simulation adapters.
        [Preserve]
        private bool BindConsensusV3(out Func<(int serial, bool create, string room, int port)> request,
            out Action<int, uint, uint> applied, out Action<int, DisconnectReason> close)
        {
            bool bound = BindConsensusClient(false, out request, out var seats, out close);
            applied = bound ? Narrow(Wide(seats)) : null;
            return bound;
        }

        [Preserve]
        private bool BindConsensusRouted(out Func<(int serial, bool create, string room, int port)> request,
            out Action<int, uint, uint> applied, out Action<int, DisconnectReason> close,
            out Func<(Uri balancer, string project, string region)> route)
        {
            applied = null;
            if (!BindConsensusWide(out request, out var wide, out close, out route)) return false;
            applied = Narrow(wide);
            return true;
        }

        // Rooms of up to 32 players, for an adapter that has no hook for 64: the two masks in 32 bits each.
        [Preserve]
        private bool BindConsensusWide(out Func<(int serial, bool create, string room, int port)> request,
            out Action<int, uint, uint, uint> applied, out Action<int, DisconnectReason> close,
            out Func<(Uri balancer, string project, string region)> route)
        {
            applied = null;
            if (!BindConsensusSeats(out request, out var seats, out close, out route)) return false;
            applied = Wide(seats);
            return true;
        }

        // Rooms of up to 64 players: who is in the room and who returns on this tick, a bit a seat
        // in 64 bits (the lowest is seat 0, player 1).
        [Preserve]
        private bool BindConsensusSeats(out Func<(int serial, bool create, string room, int port)> request,
            out Action<int, uint, ulong, ulong> applied, out Action<int, DisconnectReason> close,
            out Func<(Uri balancer, string project, string region)> route)
        {
            route = null;
            if (!BindConsensusClient(true, out request, out applied, out close)) return false;
            route = () => _consensusRoute;
            return true;
        }

        // The same with every region to ask for a new room, for an adapter that asks the next when one has no
        // Consensus. An adapter without this hook asks only the first.
        [Preserve]
        private bool BindConsensusRegions(out Func<(int serial, bool create, string room, int port)> request,
            out Action<int, uint, ulong, ulong> applied, out Action<int, DisconnectReason> close,
            out Func<(Uri balancer, string project, string[] regions)> route)
        {
            route = null;
            if (!BindConsensusClient(true, out request, out applied, out close)) return false;
            route = () => (_consensusRoute.balancer, _consensusRoute.project, _consensusRegions);
            return true;
        }

        private static Action<int, uint, uint, uint> Wide(Action<int, uint, ulong, ulong> seats) =>
            (serial, player, roster, back) => seats(serial, player, roster, back);

        // An adapter of rooms of up to 8 players passes the active mask in the first byte and
        // players returning on this tick in the second. Older ones send only the first.
        private static Action<int, uint, uint> Narrow(Action<int, uint, uint, uint> wide) =>
            (serial, player, roster) => wide(serial, player, roster & 0xffu, roster >> 8 & 0xffu);

        private bool BindConsensusClient(bool supportsRouting, out Func<(int serial, bool create, string room, int port)> request,
            out Action<int, uint, ulong, ulong> applied, out Action<int, DisconnectReason> close)
        {
            request = null;
            applied = null;
            close = null;
            if (!ConsensusSelected) return false;
            request = () =>
            {
                // A loopback-only adapter must never interpret a balancer port as a direct socket.
                if (_consensusTransport == null || _findingRoom != null || (!supportsRouting && _consensusRoute.balancer != null)) return default;
                _claimed = true;
                return (_consensusSerial, _createsRoom, _consensusRoom, _consensusPort);
            };
            applied = AppliedConsensus;
            close = EndConsensus;
            return true;
        }

#if PURRNET_CHEETAH || PURRNET_SIMULATION
        private static bool HasSimulation => true;
#else
        private static bool HasSimulation => false;
#endif

        private void StartConsensusClient(bool create)
        {
            if (!HasSimulation)
            {
                PurrLogger.LogError("Install PurrNet Cheetah to use Consensus or switch PurrTransport to Player Hosted.");
                return;
            }
            if (!_ready) Awake();
            if (!_ready || _consensusTransport != null || clientState != ConnectionState.Disconnected ||
                serverState != ConnectionState.Disconnected) return;
            var relay = (PurrTransport)_transport;
            if (!relay.isActiveAndEnabled || !isActiveAndEnabled)
            {
                PurrLogger.LogError("Enable NetworkManager and PurrTransport before starting a consensus room.");
                return;
            }
            if (authenticator != null)
            {
                PurrLogger.LogError("The consensus relay cannot run a server authenticator. Use Player Hosted for this game.");
                return;
            }
            if (!relay.ConsensusRoute(create, out int port, out var route)) return;
            // A direct local address has no balancer to ask: there the Room Name is used as it is.
            bool discover = relay.localDiscovery && route.balancer != null;
            string room = discover ? create ? relay.NewLocalRoom() : null : relay.roomName;
            if (create && string.IsNullOrEmpty(room)) room = relay.NewLocalRoom();
            if (!(discover && !create) && (string.IsNullOrEmpty(room) || room.Length > 64 || !ValidRoomName(room)))
            {
                PurrLogger.LogError(relay.localDiscovery
                    ? "Local Discovery needs the balancer, and Master Server is a direct local address. " +
                      "Set the same Room Name on the creator and on this client (1–64 letters, digits, underscores or hyphens)."
                    : "Set Room Name to 1–64 letters (A-Z, a-z), digits, underscores or hyphens.");
                return;
            }

            _createsRoom = create;
            bool pickRegion = create && route.balancer != null && string.IsNullOrEmpty(route.region);
            _findingRoom = discover || pickRegion ? new System.Threading.CancellationTokenSource() : null;
            _consensusRoom = room;
            _consensusPort = port;
            _consensusRoute = route;
            _consensusRegions = string.IsNullOrEmpty(route.region) ? null : new[] { route.region };
            if (unchecked(++_consensusSerial) == 0) ++_consensusSerial;
            _consensusPlayers = new List<PlayerID>(8);
            _consensusTransport = relay;
            _claimed = false;
            relay.stopSimulation = StopClient;
            int serial = _consensusSerial;
            relay.SimulationState(ConnectionState.Connecting);
            if (!CurrentConsensus(serial)) return;
            if (_findingRoom != null) FindConsensusRoom(serial, create, discover, pickRegion);
            else StartCoroutine(WaitForSimulation(serial));
        }

        // Local Discovery: the creator says which room it is about to make, a joiner waits for the
        // room this machine hosts now. With Region on Auto the creator also finds the nearest region.
        // The simulation is given the room only when that is done.
        private async void FindConsensusRoom(int serial, bool create, bool discover, bool pickRegion)
        {
            var relay = _consensusTransport;
            // Stopping cancels it, so an answer that comes late is never taken for the start that followed.
            var cancellation = _findingRoom;
            bool Waiting() => !cancellation.IsCancellationRequested && CurrentConsensus(serial);
            string found = _consensusRoom;
            string[] regions = null;
            try
            {
                // Which room is told while its region is found.
                var naming = !discover ? null : create ? relay.AnnounceLocalRoom(cancellation) : relay.FindLocalRoom(Waiting);
                if (pickRegion) regions = await relay.ConsensusRegions(cancellation);
                if (!Waiting()) return;
                if (naming != null) found = await naming;
            }
            catch (Exception e)
            {
                if (!Waiting()) return;
                EndConsensus(serial, DisconnectReason.ConnectionFailed);
                PurrLogger.LogError(e.Message);
                return;
            }
            if (!Waiting()) return;
            // Only a Room Name used with a balancer from before Local Discovery can be one the relay refuses.
            if (string.IsNullOrEmpty(found) || found.Length > 64 || !ValidRoomName(found))
            {
                EndConsensus(serial, DisconnectReason.ConnectionFailed);
                PurrLogger.LogError("Set Room Name to 1–64 letters (A-Z, a-z), digits, underscores or hyphens.");
                return;
            }
            _consensusRoom = found;
            if (pickRegion)
            {
                _consensusRegions = regions;
                _consensusRoute.region = regions[0];
            }
            _findingRoom = null;
            StartCoroutine(WaitForSimulation(serial));
        }

        // The runner may start later in this frame, or be finishing its previous game.
        // Once it takes this request the simulation owns all network timeouts.
        private IEnumerator WaitForSimulation(int serial)
        {
            yield return new UnityEngine.WaitForSecondsRealtime(5f);
            if (_claimed || !CurrentConsensus(serial)) yield break;
            bool routed = _consensusRoute.balancer != null;
            EndConsensus(serial, DisconnectReason.ConnectionFailed);
#if PURRNET_SIMULATION && !PURRNET_CHEETAH
            const string package = "PurrNet Simulation";
#else
            const string package = "PurrNet Cheetah";
#endif
            PurrLogger.LogError(routed
                ? "No simulation started. Enable PurrRunner and update " + package + " to a version with hosted consensus support."
                : "No simulation started. Use a scene with an active PurrRunner and a version of " + package + " that supports Consensus.");
        }

        static bool ValidRoomName(string room)
        {
            foreach (char ch in room)
                if (!(ch >= 'a' && ch <= 'z' || ch >= 'A' && ch <= 'Z' ||
                      ch >= '0' && ch <= '9' || ch == '-' || ch == '_')) return false;
            return true;
        }

        private bool CurrentConsensus(int serial) => _consensusSerial == serial && _consensusTransport != null &&
            _consensusTransport.clientState is ConnectionState.Connecting or ConnectionState.Connected;

        private void AppliedConsensus(int serial, uint player, ulong roster, ulong back)
        {
            if (!CurrentConsensus(serial) || player == 0 || player > 64 || (roster & (1ul << (int)(player - 1))) == 0) return;
            if (!_consensusPlayer.HasValue)
            {
                _consensusPlayer = new PlayerID(player, false);
                _consensusTransport.SimulationState(ConnectionState.Connected);
                if (!CurrentConsensus(serial)) return;
                OnLocalPlayerReceivedID(_consensusPlayer.Value);
            }
            for (uint slot = 0; slot < 64 && CurrentConsensus(serial); slot++)
            {
                var id = new PlayerID(slot + 1, false);
                var bit = 1ul << (int)slot;
                if ((roster & bit) != 0)
                {
                    bool returning = (back & bit) != 0;
                    // A leave and rejoin may be closed in the same tick.
                    if (returning && _consensusPlayers.Remove(id))
                    {
                        OnPlayerLeft(id, false);
                        if (!CurrentConsensus(serial)) return;
                    }
                    if (_consensusPlayers.Contains(id)) continue;
                    _consensusPlayers.Add(id);
                    onPlayerJoined?.Invoke(id, returning, false);
                }
                else if (_consensusPlayers.Remove(id)) OnPlayerLeft(id, false);
            }
        }

        private void EndConsensus(int serial, DisconnectReason reason)
        {
            if (!CurrentConsensus(serial)) return;
            var relay = _consensusTransport;
            try
            {
                relay.SimulationState(ConnectionState.Disconnecting);
                _consensusPlayer = null;
                while (_consensusPlayers.Count > 0)
                {
                    int last = _consensusPlayers.Count - 1;
                    var id = _consensusPlayers[last];
                    _consensusPlayers.RemoveAt(last);
                    OnPlayerLeft(id, false);
                }
            }
            finally
            {
                _consensusPlayers = null;
                _consensusPlayer = null;
                relay.stopSimulation = null;
                _consensusTransport = null;
                _findingRoom?.Cancel();
                _findingRoom = null;
                _consensusRoute = default;
                _consensusRegions = null;
                try { relay.SimulationState(ConnectionState.Disconnected); }
                finally
                {
                    _clientStopRequested = reason == DisconnectReason.ClientRequest;
                    RaiseClientDisconnected(default, reason);
                }
            }
        }
    }
}
