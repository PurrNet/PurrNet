using System;
#if PURRNET_CHEETAH || PURRNET_SIMULATION
using System.Reflection;
using System.Threading.Tasks;
#endif
using PurrNet.Transports;
using UnityEditor;
using UnityEngine;

namespace PurrNet.Editor
{
    [CustomEditor(typeof(PurrTransport), true)]
    public class PurrTransportInspector : OptionalInspector
    {
        private static readonly string[] _editorAttributesExcludedProperties =
        {
            "_masterServer", "_roomName", "_region", "_host", "_timeoutInSeconds", "_useNat",
            "_natResolveTimeout", "_webRtcStunServer", "_networkSimulation", "_hostingMode", "_consensusUrl"
        };

        protected override string[] editorAttributesExcludedProperties => _editorAttributesExcludedProperties;

        private static readonly GUIContent _hostRelayLabel = new("Host relay", "This host's connection to the relay.");
        private static readonly GUIContent _relayUsageLabel = new("Relay usage",
            "Connected players and this month's traffic across all rooms in the linked project, " +
            "as last reported by the relay. PurrRelay is free in development and production.");

        private SerializedProperty _masterServer;
        private SerializedProperty _hostingMode;
        private SerializedProperty _roomName;
        private SerializedProperty _region;
        private SerializedProperty _host;
        private SerializedProperty _timeoutInSeconds;
        private SerializedProperty _attemptDirectConnection;
        private SerializedProperty _natResolveTimeout;
        private SerializedProperty _webRtcStunServer;
        private bool _showDirectConnectionSettings;
        private SerializedProperty _networkSimulation;

#if PURRNET_CHEETAH || PURRNET_SIMULATION
        // Cheetah references PurrNet. Resolve its optional Editor-only reader
        // once here so older packages and installations without it still work.
#if PURRNET_CHEETAH
        private const string RegistrationType = "PurrNet.Cheetah.Unity.PurrConsensusRegistration, PurrNet.Cheetah.Runtime";
#else
        private const string RegistrationType = "PurrNet.Simulation.Unity.PurrConsensusRegistration, PurrNet.Simulation.Runtime";
#endif
        private delegate Task<(bool? enabled, string url, string message)> ReadReplay(string project);
        private static readonly ReadReplay _readReplay = Type.GetType(RegistrationType)
            ?.GetMethod("ReadReplay", BindingFlags.Static | BindingFlags.NonPublic)
            ?.CreateDelegate(typeof(ReadReplay)) as ReadReplay;

        private sealed class ReplaySetting
        {
            private string _project;
            private Task<(bool? enabled, string url, string message)> _request;

            private static async Task<(bool? enabled, string url, string message)> Fetch(string project, PurrTransportInspector inspector)
            {
                try { return await _readReplay(project); }
                catch (Exception) { return (null, null, "Could not read the replay setting. Refresh to try again."); }
                finally { if (inspector) inspector.Repaint(); }
            }

            internal void Draw(string label, string project, PurrTransportInspector inspector)
            {
                if (project != _project)
                {
                    _project = project;
                    _request = PurrTransport.PublicProject(project) ? Fetch(project, inspector) : null;
                }
                if (_request == null) return;
                var pending = !_request.IsCompleted;
                var policy = pending ? default : _request.Result;
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField(label, pending ? "Checking…" : policy.enabled switch
                    {
                        true => "On", false => "Off", null => "Unknown"
                    });
                    using (new EditorGUI.DisabledScope(pending))
                        if (GUILayout.Button("Refresh", GUILayout.ExpandWidth(false))) _request = Fetch(project, inspector);
                }
                if (pending) return;
                EditorGUILayout.HelpBox(policy.message, policy.enabled.HasValue ? MessageType.Info : MessageType.Warning);
                if (policy.url != null && GUILayout.Button(policy.enabled == true ? "Manage replay or opt out" : "Manage replay"))
                    Application.OpenURL(policy.url);
            }
        }

        private readonly ReplaySetting _editorReplay = new();
        private readonly ReplaySetting _buildReplay = new();

        private void DrawReplay(PurrTransport transport)
        {
            if (_readReplay == null || Application.isBatchMode || EditorApplication.isPlayingOrWillChangePlaymode) return;
            var editor = transport.projectKey?.Trim();
            var build = PurrServicesProjectLink.buildProjectKey;
            var separate = editor != build && PurrTransport.PublicProject(build);
            _editorReplay.Draw(separate ? "Editor replay" : "Independent replay", editor, this);
            _buildReplay.Draw("Player build replay", separate ? build : null, this);
        }
#endif

        private bool _lookingForBestRegion;
        string[] _regions = Array.Empty<string>();
        string[] _hosts = Array.Empty<string>();

        void OnEnable()
        {
            _masterServer = serializedObject.FindProperty("_masterServer");
            _hostingMode = serializedObject.FindProperty("_hostingMode");
            _roomName = serializedObject.FindProperty("_roomName");
            _region = serializedObject.FindProperty("_region");
            _host = serializedObject.FindProperty("_host");
            _timeoutInSeconds = serializedObject.FindProperty("_timeoutInSeconds");
            _attemptDirectConnection = serializedObject.FindProperty("_useNat");
            _natResolveTimeout = serializedObject.FindProperty("_natResolveTimeout");
            _webRtcStunServer = serializedObject.FindProperty("_webRtcStunServer");
            _networkSimulation = serializedObject.FindProperty("_networkSimulation");

            if (!EditorApplication.isPlayingOrWillChangePlaymode && _hostingMode.intValue == 0)
                LoadRegions();
        }

        bool _loadingRegions;

        async void LoadRegions()
        {
            try
            {
                if (_loadingRegions)
                    return;

                _loadingRegions = true;
                var servers = await PurrTransportUtils.ActualGetRelayServersAsync(_masterServer.stringValue);

                if (servers.servers == null)
                {
                    _loadingRegions = false;
                    return;
                }

                _hosts = new string[servers.servers.Length];
                _regions = new string[servers.servers.Length];

                for (var i = 0; i < servers.servers.Length; i++)
                {
                    _hosts[i] = servers.servers[i].host;
                    _regions[i] = servers.servers[i].region;
                }

                _loadingRegions = false;
            }
            catch (Exception e)
            {
                _loadingRegions = false;
                Debug.LogException(e);
            }
        }

        // Match by region only. Returning -1 on a host mismatch made the popup fall
        // back to index 0 and write it back — "Find Best Region" could pick France
        // and the next repaint would silently turn it into Brazil (2026-09-23).
        int RegionId(string region)
        {
            for (var i = 0; i < _regions.Length; i++)
            {
                if (_regions[i] == region)
                    return i;
            }

            return -1;
        }

        private async void FindBestRegion()
        {
            try
            {
                if (_lookingForBestRegion)
                    return;

                _lookingForBestRegion = true;

                var server = await PurrTransportUtils.ActualGetRelayServerAsync(_masterServer.stringValue);

                _region.stringValue = server.region;
                _host.stringValue = server.host;
                serializedObject.ApplyModifiedProperties();

                _lookingForBestRegion = false;
            }
            catch (Exception e)
            {
                _lookingForBestRegion = false;
                Debug.LogException(e);
            }
        }

        float _lastMasterServerUpdate;
        static GUIStyle _iconButton;

        public override void OnInspectorGUI()
        {
            base.OnInspectorGUI();

            var transport = (PurrTransport)target;

#if PURRNET_CHEETAH || PURRNET_SIMULATION
            var wasConsensus = _hostingMode.intValue != 0;
            using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode))
                EditorGUILayout.PropertyField(_hostingMode);
            if (_hostingMode.intValue != 0)
            {
                EditorGUILayout.PropertyField(_roomName);
                var endpoint = serializedObject.FindProperty("_consensusUrl");
                EditorGUILayout.PropertyField(endpoint, new GUIContent("PurrLay URL", PurrTransport.ConsensusEndpoint));
                if (!PurrTransport.ConsensusAddress(endpoint.stringValue, out _, out bool routed))
                    EditorGUILayout.HelpBox(PurrTransport.ConsensusEndpoint, MessageType.Error);
                else if (routed)
                {
                    EditorGUILayout.PropertyField(_region, new GUIContent("Region", "Required when creating a room. Ignored when joining."));
                    PurrTransportProjectSetup.Draw(transport);
                    DrawReplay(transport);
                }
                EditorGUILayout.HelpBox("StartHost starts the clock with the creator as a client. " +
                    "StartClient joins or rejoins the running room. Put any wait for players in game logic. " +
                    "Consensus does not run server RPCs or direct connections.", MessageType.Info);
                serializedObject.ApplyModifiedProperties();
                return;
            }
            if (wasConsensus) LoadRegions();
#else
            if (_hostingMode.intValue != 0)
            {
                EditorGUILayout.HelpBox("This room requires PurrNet Cheetah. Install it or switch to Player Hosted.", MessageType.Error);
                if (GUILayout.Button("Switch to Player Hosted"))
                {
                    _hostingMode.intValue = 0;
                    LoadRegions();
                }
                serializedObject.ApplyModifiedProperties();
                return;
            }
#endif

            var oldMasterServer = _masterServer.stringValue;
            var masterRect = EditorGUILayout.GetControlRect(true, EditorGUI.GetPropertyHeight(_masterServer, true));
            var refreshRect = new Rect(masterRect.xMax - 28, masterRect.yMax - EditorGUIUtility.singleLineHeight, 28, EditorGUIUtility.singleLineHeight);
            masterRect.xMax -= 30;
            EditorGUI.PropertyField(masterRect, _masterServer, true);
            var refresh = EditorGUIUtility.IconContent("Refresh");
            refresh.tooltip = "Reload the region list from the master server.";
            if (GUI.Button(refreshRect, refresh, _iconButton ??= new GUIStyle(GUI.skin.button) { padding = new RectOffset(2, 2, 1, 1) }))
                LoadRegions();

            if (oldMasterServer != _masterServer.stringValue)
                _lastMasterServerUpdate = Time.realtimeSinceStartup;

            if (_lastMasterServerUpdate != 0 && Time.realtimeSinceStartup - _lastMasterServerUpdate > 1)
            {
                LoadRegions();
                _lastMasterServerUpdate = 0;
            }

            EditorGUILayout.PropertyField(_roomName);

            bool oldEnabled = GUI.enabled;
            if (_lookingForBestRegion || _loadingRegions || _lastMasterServerUpdate != 0)
                GUI.enabled = false;

            EditorGUILayout.BeginHorizontal();

            if (_regions.Length == 0)
            {
                bool enabled = GUI.enabled;
                GUI.enabled = false;
                EditorGUILayout.PropertyField(_region);
                GUI.enabled = enabled;
            }
            else
            {
                // No host means the relay picks the best region when hosting starts.
                var auto = string.IsNullOrEmpty(_host.stringValue);
                int region = auto ? -1 : RegionId(transport.region);
                var choices = new string[_regions.Length + 1];
                choices[0] = "Auto (best region)";
                Array.Copy(_regions, 0, choices, 1, _regions.Length);
                var shown = auto ? 0 : region < 0 ? -1 : region + 1;
                var picked = EditorGUILayout.Popup("Region", shown, choices);

                // A known region whose stored host drifted (older serialization, or a
                // relay that moved) gets its host refreshed without changing region.
                if (region >= 0 && picked == shown && _host.stringValue != _hosts[region])
                    _host.stringValue = _hosts[region];

                // Only an explicit pick changes the region; an unknown current value
                // shows as an empty popup instead of being replaced by the first entry.
                if (picked != shown && picked == 0)
                {
                    _region.stringValue = string.Empty;
                    _host.stringValue = string.Empty;
                }
                else if (picked != shown && picked > 0 && picked <= _regions.Length)
                {
                    _region.stringValue = _regions[picked - 1];
                    _host.stringValue = _hosts[picked - 1];
                }
            }

            if (GUILayout.Button("Find Best Region", GUILayout.ExpandWidth(false)))
                FindBestRegion();

            GUI.enabled = oldEnabled;

            EditorGUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(_host.stringValue))
            {
                EditorGUILayout.BeginHorizontal();
                GUILayout.FlexibleSpace();
                GUI.color = new Color(0.8f, 0.8f, 0.8f);
                GUILayout.Label(_host.stringValue);
                GUI.color = Color.white;
                EditorGUILayout.EndHorizontal();
            }

            // Which PurrNet project this relay traffic belongs to. Only meaningful on
            // PurrNet's own fleet; a self-hosted balancer has no project concept.
            var server = _masterServer.stringValue;
            if (Uri.TryCreate(server, UriKind.Absolute, out var url) && url.Host.EndsWith("purrservers.com"))
                PurrTransportProjectSetup.Draw();

            EditorGUILayout.PropertyField(_timeoutInSeconds);
            EditorGUILayout.PropertyField(_attemptDirectConnection, new GUIContent("Connect Players Directly (P2P)",
                "Connect players straight to the host when possible, so game traffic skips the relay. " +
                "If a direct connection cannot be made, use the relay automatically. " +
                "Enable on both host and clients before connecting. " +
                "If an established direct connection is lost, that player disconnects."));

            if (_attemptDirectConnection.boolValue)
            {
                EditorGUI.indentLevel++;
                _showDirectConnectionSettings = EditorGUILayout.Foldout(_showDirectConnectionSettings,
                    "Advanced Direct Connection Settings", true);
                if (_showDirectConnectionSettings)
                {
                    EditorGUILayout.PropertyField(_natResolveTimeout, new GUIContent("UDP Connection Timeout",
                        "Seconds to attempt a direct UDP connection before using the relay. " +
                        "Keep this below the game's connection/authentication timeout."));
                    if (_natResolveTimeout.floatValue < 1f)
                        _natResolveTimeout.floatValue = 1f;
                    EditorGUILayout.PropertyField(_webRtcStunServer, new GUIContent("STUN Server",
                        "Helps WebRTC peers behind routers find a direct route. Leave empty for local-network discovery only."));
                }
                EditorGUI.indentLevel--;
            }

            EditorGUILayout.Space(4);
            EditorGUILayout.PropertyField(_networkSimulation, new GUIContent("Network Simulation (UDP)"));

            TransportInspector.DrawTransportStatus(transport);

            DrawConnectionMode(transport);

            serializedObject.ApplyModifiedProperties();
        }

        private void DrawConnectionMode(PurrTransport transport)
        {
            if (!Application.isPlaying)
                return;

            var clientLine = transport.clientLinkDescription;
            var hostLine = transport.hostLinkDescription;

            int total = transport.connections.Count;

            var usage = transport.relayUsage;
            if (clientLine == null && hostLine == null && total == 0 && usage == null)
                return;

            EditorGUILayout.Space(4);

            if (usage != null && usage.isValid)
            {
                var overPlayers = usage.players.allowed > 0 && usage.players.used >= usage.players.allowed;
                var overTraffic = usage.traffic.allowedBytes > 0 && usage.traffic.usedBytes >= usage.traffic.allowedBytes;
                var previous = GUI.color;
                if (overPlayers || overTraffic) GUI.color = new Color(1f, 0.6f, 0.4f);
                EditorGUILayout.LabelField(_relayUsageLabel, new GUIContent(usage.ToString()), EditorStyles.wordWrappedLabel);
                GUI.color = previous;
            }

            if (clientLine != null)
                EditorGUILayout.LabelField("Client session", clientLine, EditorStyles.wordWrappedLabel);

            if (hostLine != null)
                EditorGUILayout.LabelField(_hostRelayLabel,
                    new GUIContent(hostLine), EditorStyles.wordWrappedLabel);

            if (total > 0)
            {
                EditorGUILayout.LabelField("Host links",
                    $"{transport.p2pConnectionCount} P2P / {total - transport.p2pConnectionCount} relay");

                foreach (var conn in transport.connections)
                {
                    var isP2p = transport.GetSessionLink(conn) == PurrTransport.SessionLink.P2P;
                    EditorGUILayout.LabelField($"    conn {conn.connectionId}",
                        isP2p ? $"P2P ({transport.GetConnectionProtocol(conn)})" : "Relay");
                }
            }
        }

        public override bool RequiresConstantRepaint() => Application.isPlaying;
    }
}
