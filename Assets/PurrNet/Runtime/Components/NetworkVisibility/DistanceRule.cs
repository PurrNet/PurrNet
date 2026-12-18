using System.Collections.Generic;
using PurrNet.Pooling;
using UnityEngine;

namespace PurrNet
{
    internal static class DistanceRulePassCache
    {
        public readonly struct Anchor
        {
            public readonly Vector3 position;
            public readonly int layerMaskBit;

            public Anchor(Vector3 position, int layer)
            {
                this.position = position;
                layerMaskBit = 1 << layer;
            }
        }

        private static NetworkManager _activeManager;
        private static int _depth;
        private static readonly Dictionary<PlayerID, List<Anchor>> _anchorsByPlayer = new();

        public static void BeginPass(NetworkManager manager)
        {
            if (_depth == 0)
                _activeManager = manager;
            _depth++;
        }

        public static void EndPass()
        {
            if (_depth <= 0)
                return;

            _depth--;
            if (_depth == 0)
            {
                foreach (var list in _anchorsByPlayer.Values)
                    ListPool<Anchor>.Destroy(list);
                _anchorsByPlayer.Clear();
                _activeManager = null;
            }
        }

        public static bool TryGetAnchors(NetworkManager manager, PlayerID player, out List<Anchor> anchors)
        {
            if (_depth == 0 || !ReferenceEquals(_activeManager, manager))
            {
                anchors = null;
                return false;
            }

            if (_anchorsByPlayer.TryGetValue(player, out anchors))
                return true;

            anchors = ListPool<Anchor>.Instantiate();
            var owned = ListPool<NetworkIdentity>.Instantiate();
            try
            {
                if (manager.TryGetModule<Modules.GlobalOwnershipModule>(out var ownership, true))
                {
                    ownership.GetAllPlayerOwnedIds(player, owned);
                    for (int i = 0; i < owned.Count; i++)
                    {
                        var identity = owned[i];
                        if (!identity || !identity.isActiveAndEnabled)
                            continue;
                        anchors.Add(new Anchor(identity.transform.position, identity.layer));
                    }
                }
            }
            finally
            {
                ListPool<NetworkIdentity>.Destroy(owned);
            }

            _anchorsByPlayer.Add(player, anchors);
            return true;
        }
    }

    [CreateAssetMenu(menuName = "PurrNet/NetworkVisibility/DistanceRule")]
    public class DistanceRule : NetworkVisibilityRule
    {
        [SerializeField] private LayerMask _layerMask = ~0;
        [SerializeField, Min(0)] private float _distance = 30f;
        [SerializeField, Min(0)] private float _deadZone = 5f;

        public override int complexity => 100;

        public override bool CanSee(PlayerID player, NetworkIdentity networkIdentity)
        {
            var myPos = networkIdentity.transform.position;
            bool wasPreviouslyVisible = networkIdentity.IsObserverOrPending(player);
            float threshold = wasPreviouslyVisible ? _distance + _deadZone : _distance;
            float thresholdSqr = threshold * threshold;
            int mask = _layerMask.value;

            if (DistanceRulePassCache.TryGetAnchors(manager, player, out var anchors))
            {
                for (int i = 0; i < anchors.Count; i++)
                {
                    var anchor = anchors[i];
                    if ((mask & anchor.layerMaskBit) == 0)
                        continue;

                    if ((myPos - anchor.position).sqrMagnitude <= thresholdSqr)
                        return true;
                }

                return false;
            }

            if (!manager.TryGetModule<Modules.GlobalOwnershipModule>(out var ownership, true))
                return false;

            var owned = ListPool<NetworkIdentity>.Instantiate();
            try
            {
                ownership.GetAllPlayerOwnedIds(player, owned);
                for (int i = 0; i < owned.Count; i++)
                {
                    var playerIdentity = owned[i];
                    if (!playerIdentity || (mask & (1 << playerIdentity.layer)) == 0)
                        continue;

                    if (!playerIdentity.isActiveAndEnabled)
                        continue;

                    if ((myPos - playerIdentity.transform.position).sqrMagnitude <= thresholdSqr)
                        return true;
                }
            }
            finally
            {
                ListPool<NetworkIdentity>.Destroy(owned);
            }

            return false;
        }
    }
}
