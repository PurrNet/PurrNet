using System.Collections.Generic;
using UnityEngine;

namespace PurrNet.Relay.Tests
{
    /// <summary>A networked object for <see cref="PurrTransportSessionTests"/>: its owner pings the server, which answers everyone.</summary>
    public class RelaySessionPlayer : NetworkIdentity
    {
        public static readonly List<(NetworkManager manager, int value, double time)> answers =
            new List<(NetworkManager, int, double)>();

        protected override void OnEarlySpawn() => gameObject.SetActive(true);

        [ServerRpc]
        public void Ask(int value) => Answer(value);

        [ObserversRpc]
        void Answer(int value) => answers.Add((networkManager, value, Time.realtimeSinceStartupAsDouble));
    }
}
