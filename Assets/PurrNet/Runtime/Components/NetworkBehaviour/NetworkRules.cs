using System;
using JetBrains.Annotations;
using PurrNet.Utils;
using UnityEngine;
using UnityEngine.Serialization;

namespace PurrNet
{

    [Serializable]
    public struct HostMigrationRules
    {
        [Tooltip("If enabled, new server will also start as client (server+client)")]
        [UsedImplicitly] public bool migrateAsHost;

        [Tooltip("Send every client a hash of each player's reconnect cookie, so a promoted host recognises returning players and they keep their PlayerID.")]
        [UsedImplicitly] public bool sharePlayerCookiesWithPeers;
    }

    public enum SceneCleanupMode
    {
        /// <summary>
        /// Do not cleanup any scenes or reload the starting scene on disconnect.
        /// </summary>
        Off,

        /// <summary>
        /// Cleanup scenes that were loaded through the network, and reload the starting scene additively.
        /// </summary>
        OnlineOnly,

        /// <summary>
        /// Cleanup all scenes and reload the starting scene in single mode.
        /// </summary>
        All
    }

    [Serializable]
    public struct VisibilityRules
    {
        [UsedImplicitly] public VisibilityMode visibilityMode;
    }

    [Serializable]
    public struct RpcRules
    {
        [UsedImplicitly]
        [Tooltip(
            "This allows client to call any ObserversRpc or TargetRpc without the need to set requireServer to false")]
        public bool ignoreRequireServerAttribute;

        [UsedImplicitly]
        [Tooltip("This allows client to call any OwnerRpc without the need to set requireOwner to false")]
        public bool ignoreRequireOwnerAttribute;

        [UsedImplicitly]
        [Tooltip("This allows client to use a TargetRpc as a ServerRpc")]
        public bool targetRpcsCanTargetServer;
    }

    [Serializable]
    public struct SpawnRules
    {
        public ConnectionAuth spawnAuth;
        public ActionAuth despawnAuth;

        [Tooltip("Who gains ownership upon spawning of the identity")]
        public DefaultOwner defaultOwner;

        [Tooltip("Propagate ownership to all children of the object")]
        public bool propagateOwnershipByDefault;

        [Tooltip("If owner disconnects, should the object despawn or stay in the scene?")]
        public bool despawnIfOwnerDisconnects;

        [Tooltip("On disconnect, despawn all objects that were spawned during the session")]
        public bool cleanupSpawnedObjects;

        [Tooltip("Include runtime-instantiated scene objects when collecting scene identities")]
        public bool includeInstantiatedSceneObjects;

        [Tooltip("Automatically spawn network prefabs created through Instantiate. " +
                 "Disable to spawn them yourself with Spawn()")]
        public bool autoSpawnOnInstantiate;

        [Tooltip("Automatically spawn network prefabs created through InstantiateAsync. " +
                 "Disable to spawn them yourself with Spawn()")]
        public bool autoSpawnOnInstantiateAsync;
    }

    [Serializable]
    public struct OwnershipRules
    {
        [Tooltip("Who can assign ownership to objects")]
        public ConnectionAuth assignAuth;

        [Tooltip("Who can transfer existing ownership from objects")]
        public ActionAuth transferAuth;

        [Tooltip("Who can remove ownership from objects")]
        public ActionAuth removeAuth;

        [Tooltip("If object already has an owner, should the new owner override the existing owner?")]
        public bool overrideWhenPropagating;
    }

    [Serializable]
    public struct NetworkSceneRules : ISerializationCallbackReceiver
    {
        [FormerlySerializedAs("cleanupScenesOnDisconnect")]
        [SerializeField, HideInInspector]
        private bool _cleanupScenesOnDisconnect;

        public bool removePlayerFromSceneOnDisconnect;

        [Tooltip("On disconnect, unload scenes and reload the starting scene based on the selected cleanup mode")]
        public SceneCleanupMode sceneCleanupModeOnDisconnect;

        public bool alwaysIncludeDontDestroyOnLoadScene;

        [Obsolete("Use sceneCleanupModeOnDisconnect instead.")]
        public bool cleanupScenesOnDisconnect
        {
            readonly get => sceneCleanupModeOnDisconnect == SceneCleanupMode.OnlineOnly;
            set => sceneCleanupModeOnDisconnect = value ? SceneCleanupMode.OnlineOnly : SceneCleanupMode.Off;
        }

        public readonly void OnBeforeSerialize() { }

        public void OnAfterDeserialize()
        {
            if (_cleanupScenesOnDisconnect && sceneCleanupModeOnDisconnect != SceneCleanupMode.OnlineOnly)
            {
                sceneCleanupModeOnDisconnect = SceneCleanupMode.OnlineOnly;
                _cleanupScenesOnDisconnect = false;
            }
        }
    }

    [Serializable]
    public struct NetworkIdentityRules
    {
        public bool receiveRpcsWhenDisabled;
    }

    [Serializable]
    public struct NetworkTransformRules
    {
        public ActionAuth changeParentAuth;
    }

    public enum VersionMismatchBehaviour
    {
        /// <summary>
        /// Log a warning but allow the connection.
        /// </summary>
        Warning,

        /// <summary>
        /// Deny the connection on version mismatch.
        /// </summary>
        Deny
    }

    [Serializable]
    public struct MiscRules
    {
        [Range(1, 10)] public int syncedTickUpdateInterval;

        [Tooltip("How to handle client/server version mismatches. Warning logs but allows connection; Deny rejects the connection.")]
        public VersionMismatchBehaviour versionMismatchBehaviour;
    }

#if ADDRESSABLES_PURRNET_SUPPORT
    [Serializable]
    public struct AddressableRules
    {
        [Tooltip("Sync Addressable load state (loaded/unloaded) with the server. Enables server to only add observers when clients have the prefab ready.")]
        public bool syncLoadState;

        [Tooltip("Only add as observer when client has reported the Addressable as loaded. Avoids RPCs arriving before the identity exists.")]
        public bool waitForLoadBeforeObserver;

        [Tooltip("Release Addressable from memory when the last spawned instance is despawned.")]
        public bool releaseWhenLastDespawned;

        [Tooltip("Seconds an unused Addressable stays loaded before it is released. Avoids reloading a prefab that is despawned and spawned again shortly after.")]
        [Min(0f)]
        public float releaseDelay;
    }
#endif

    [CreateAssetMenu(fileName = "NetworkRules", menuName = "PurrNet/Network Rules", order = -201)]
    public class NetworkRules : ScriptableObject, ISerializationCallbackReceiver
    {
        private const int CURRENT_RULES_VERSION = 1;

        [SerializeField, HideInInspector]
        private int _rulesVersion = CURRENT_RULES_VERSION;

        [SerializeField]
        private HostMigrationRules _hostMigrationRules = new HostMigrationRules
        {
            migrateAsHost = true
        };

        [SerializeField]
        private SpawnRules _defaultSpawnRules = new SpawnRules
        {
            despawnAuth = ActionAuth.Server | ActionAuth.Owner,
            spawnAuth = ConnectionAuth.Server,
            defaultOwner = DefaultOwner.SpawnerIfClientOnly,
            propagateOwnershipByDefault = true,
            despawnIfOwnerDisconnects = true,
            cleanupSpawnedObjects = true,
            includeInstantiatedSceneObjects = false,
            autoSpawnOnInstantiate = true,
            autoSpawnOnInstantiateAsync = true
        };

        [SerializeField]
        private RpcRules _defaultRpcRules = new RpcRules
        {
            ignoreRequireServerAttribute = false,
            ignoreRequireOwnerAttribute = false,
            targetRpcsCanTargetServer = false
        };

        [PurrReadOnly, UsedImplicitly]
        [SerializeField]
        private VisibilityRules _defaultVisibilityRules = new VisibilityRules
        {
            visibilityMode = VisibilityMode.SpawnDespawn
        };

        [SerializeField]
        private OwnershipRules _defaultOwnershipRules = new OwnershipRules
        {
            assignAuth = ConnectionAuth.Server,
            transferAuth = ActionAuth.Owner | ActionAuth.Server,
            overrideWhenPropagating = true
        };

        [SerializeField]
        private NetworkSceneRules _defaultSceneRules = new NetworkSceneRules
        {
            removePlayerFromSceneOnDisconnect = false,
            sceneCleanupModeOnDisconnect = SceneCleanupMode.OnlineOnly,
            alwaysIncludeDontDestroyOnLoadScene = false
        };

        [SerializeField]
        private NetworkIdentityRules _defaultIdentityRules = new NetworkIdentityRules
        {
            receiveRpcsWhenDisabled = true
        };

        [SerializeField]
        private NetworkTransformRules _defaultTransformRules = new NetworkTransformRules
        {
            changeParentAuth = ActionAuth.Server | ActionAuth.Owner
        };

        [SerializeField]
        private MiscRules _defaultMiscRules = new MiscRules
        {
            syncedTickUpdateInterval = 1
        };

#if ADDRESSABLES_PURRNET_SUPPORT
        [SerializeField]
        private AddressableRules _addressableRules = new AddressableRules
        {
            syncLoadState = true,
            waitForLoadBeforeObserver = true,
            releaseWhenLastDespawned = true,
            releaseDelay = 5f
        };

        public bool AddressablesSyncLoadState => _addressableRules.syncLoadState;
        public bool AddressablesWaitForLoadBeforeObserver => _addressableRules.waitForLoadBeforeObserver;
        public bool AddressablesReleaseWhenLastDespawned => _addressableRules.releaseWhenLastDespawned;
        public float AddressablesReleaseDelay => _addressableRules.releaseDelay;
#endif

        public void OnBeforeSerialize() { }

        public void OnAfterDeserialize()
        {
            if (_rulesVersion < 1)
            {
                _defaultSpawnRules.autoSpawnOnInstantiate = true;
                _defaultSpawnRules.autoSpawnOnInstantiateAsync = true;
            }

            _rulesVersion = CURRENT_RULES_VERSION;
        }

        public bool HasDespawnAuthority(NetworkIdentity identity, PlayerID player, bool asServer)
        {
            return HasAuthority(_defaultSpawnRules.despawnAuth, identity, player, asServer);
        }

        [UsedImplicitly]
        public bool HasSpawnAuthority(NetworkManager manager, bool asServer)
        {
            return HasAuthority(_defaultSpawnRules.spawnAuth, asServer);
        }

        [UsedImplicitly]
        public bool HasPropagateOwnershipAuthority(NetworkIdentity identity)
        {
            return true;
        }

        public bool HasChangeParentAuthority(NetworkIdentity identity, PlayerID? player, bool asServer)
        {
            return HasAuthority(_defaultTransformRules.changeParentAuth, identity, player, asServer);
        }

        static bool HasAuthority(ConnectionAuth connAuth, bool asServer)
        {
            return connAuth == ConnectionAuth.Everyone || asServer;
        }

        static bool HasAuthority(ActionAuth action, NetworkIdentity identity, PlayerID? player, bool asServer)
        {
            if (action.HasFlag(ActionAuth.Server) && asServer)
                return true;

            if (action.HasFlag(ActionAuth.Owner) && player.HasValue && identity.owner == player)
                return true;

            return identity.owner != player && action.HasFlag(ActionAuth.Observer);
        }

        public bool HasTransferOwnershipAuthority(NetworkIdentity networkIdentity, PlayerID? localPlayer, bool asServer)
        {
            return HasAuthority(_defaultOwnershipRules.transferAuth, networkIdentity, localPlayer, asServer);
        }

        public bool HasGiveOwnershipAuthority(NetworkIdentity networkIdentity, bool asServer)
        {
            return HasAuthority(_defaultOwnershipRules.assignAuth, asServer);
        }

        public bool HasRemoveOwnershipAuthority(NetworkIdentity networkIdentity, PlayerID? localPlayer, bool asServer)
        {
            return HasAuthority(_defaultOwnershipRules.removeAuth, networkIdentity, localPlayer, asServer);
        }

        public bool ShouldPropagateToChildren()
        {
            return _defaultSpawnRules.propagateOwnershipByDefault;
        }

        public bool ShouldOverrideExistingOwnership(NetworkIdentity networkIdentity, bool asServer)
        {
            return _defaultOwnershipRules.overrideWhenPropagating;
        }

        public bool ShouldRemovePlayerFromSceneOnLeave()
        {
            return _defaultSceneRules.removePlayerFromSceneOnDisconnect;
        }

        public bool ShouldDespawnOnOwnerDisconnect()
        {
            return _defaultSpawnRules.despawnIfOwnerDisconnects;
        }

        public bool ShouldClientGiveOwnershipOnSpawn()
        {
            return _defaultSpawnRules.defaultOwner == DefaultOwner.SpawnerIfClientOnly;
        }

        public bool ShouldPlayRPCsWhenDisabled()
        {
            return _defaultIdentityRules.receiveRpcsWhenDisabled;
        }

        public bool ShouldIgnoreRequireServer()
        {
            return _defaultRpcRules.ignoreRequireServerAttribute;
        }

        public bool ShouldIgnoreRequireOwner()
        {
            return _defaultRpcRules.ignoreRequireOwnerAttribute;
        }

        public float GetSyncedTickUpdateInterval()
        {
            return _defaultMiscRules.syncedTickUpdateInterval;
        }

        public VersionMismatchBehaviour GetVersionMismatchBehaviour()
        {
            return _defaultMiscRules.versionMismatchBehaviour;
        }

        public bool ShouldCleanupSpawnedObjectsOnDisconnect()
        {
            return _defaultSpawnRules.cleanupSpawnedObjects;
        }

        public bool ShouldCleanupScenesOnDisconnect()
        {
            return _defaultSceneRules.sceneCleanupModeOnDisconnect != SceneCleanupMode.Off;
        }

        public SceneCleanupMode SceneCleanupModeOnDisconnect()
        {
            return _defaultSceneRules.sceneCleanupModeOnDisconnect;
        }

        /// <summary>
        /// Sets what happens to scenes when a manager on these rules disconnects. The disconnect cleanup reads
        /// it each time it runs, so it also applies to a cleanup already under way.
        /// This changes the rules themselves, for every manager using them (and the asset, in the editor):
        /// to change one manager only, set it on a copy (<c>Instantiate(rules)</c>) and give the manager that
        /// copy with <see cref="NetworkManager.SetNetworkRules"/>.
        /// </summary>
        public void SetSceneCleanupModeOnDisconnect(SceneCleanupMode mode)
        {
            _defaultSceneRules.sceneCleanupModeOnDisconnect = mode;
        }

        public bool ShouldAlwaysIncludeDontDestroyOnLoadScene()
        {
            return _defaultSceneRules.alwaysIncludeDontDestroyOnLoadScene;
        }

        public bool CanTargetServerWithTargetRpc()
        {
            return _defaultRpcRules.targetRpcsCanTargetServer;
        }

        public bool ShouldMigrateAsHost()
        {
            return _hostMigrationRules.migrateAsHost;
        }

        public bool ShouldSharePlayerCookiesWithPeers()
        {
            return _hostMigrationRules.sharePlayerCookiesWithPeers;
        }

        public bool ShouldIncludeInstantiatedSceneObjects()
        {
            return _defaultSpawnRules.includeInstantiatedSceneObjects;
        }

        public bool ShouldAutoSpawnOnInstantiate()
        {
            return _defaultSpawnRules.autoSpawnOnInstantiate;
        }

        public bool ShouldAutoSpawnOnInstantiateAsync()
        {
            return _defaultSpawnRules.autoSpawnOnInstantiateAsync;
        }
    }
}
