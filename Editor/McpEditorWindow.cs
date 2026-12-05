#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AkerMcp.Client;
using AkerMcp.Shared.Ipc;
using AkerMcp.Shared.Setup;
using UnityEditor;
using UnityEngine;

namespace AkerMcp.Unity.Editor
{
    /// <summary>
    /// Window > AkerMcp. The simple part is what a person needs: is it running, which AI clients are connected, one
    /// button per client, one to update the plugin. Everything else sits under Advanced, collapsed.
    ///
    /// The client rows are <see cref="ConnectPanel"/>'s, as in Godot's dock and Game Studio's window: what a row says,
    /// what its button does, Connect's download of the server of this plugin's version (through Unity's own HTTP) and
    /// the config written with a backup. This window draws them. When the plugin is updated, the clients still start
    /// the old server and their button turns into Update.
    ///
    /// The window repaints only when what it shows changes: client configs are re-read when a file's timestamp or the
    /// profile moves, not on a timer, and the connection count is compared before repainting.
    /// </summary>
    public class McpEditorWindow : EditorWindow
    {
        /// <summary>Stamped with the release version; publish-release.ps1 checks it.</summary>
        internal const string PluginVersion = "1.9.0";

        internal const string AllowExecutePref = "AkerMcp_AllowExecute";
        private const string AutoRestartPref = "AkerMcp_AutoRestartEnabled";
        private const string ProfilePref = "AkerMcp_SetupProfile";
        private const string OutdatedNoticeSessionKey = "AkerMcp_OutdatedNoticeShown";

        private const string LatestReleaseApiUrl = "https://api.github.com/repos/" + ServerInstall.Repository + "/releases/latest";
        private const string ReleasesPageUrl = "https://github.com/" + ServerInstall.Repository + "/releases/latest";
        private const string DocsUrl = "https://github.com/" + ServerInstall.Repository + "/blob/main/docs/setup.md#connecting-an-ai-client";

        private static readonly string[] ProfileNames = { "standard", "core", "full" };
        private static readonly GUIContent[] ProfileLabels =
        {
            new GUIContent("standard (29 tools, default)"),
            new GUIContent("core (14 tools, fewest tokens)"),
            new GUIContent("full (44 tools: sprites, audio, playtest, builds)"),
        };

        private bool _showAdvanced;
        [SerializeField] private bool _showActivity = true;
        private int _requestedActivityVersion = -1;
        private List<ToolActivity>? _activity;
        private bool _showAllClients;
        private Vector2 _scroll;

        private ConnectPanel _panel = null!;
        private double _nextSignatureCheck;

        private bool _wasRunning;
        private int _shownConnections = -1;

        private string? _banner;
        private MessageType _bannerType = MessageType.Info;

        // The server's download (Connect / Update), reported by the panel
        private float _downloadProgress;
        private int _shownProgressPercent = -1;

        // Plugin update
        private bool _checkingUpdate;
        private string? _updateMessage;
        private string? _updateTag;
        private string? _updateNotesUrl;
        private bool _importingUpdate;

        private GUIStyle? _okStyle, _warnStyle, _errorStyle, _mutedStyle;

        [MenuItem("Window/AkerMcp")]
        public static void ShowWindow()
        {
            var win = GetWindow<McpEditorWindow>("AkerMcp");
            win.minSize = new Vector2(360, 320);
        }

        private void OnEnable()
        {
            // Unity's HTTP for the download: the HttpClient of Unity's Mono fails GitHub's certificate chain (see UnityHttp).
            _panel = new ConnectPanel(PluginVersion, () => SelectedProfile, download: UnityHttp.DownloadFile);
            _panel.Rescan();
        }

        private void OnFocus()
        {
            // Coming back from the AI client's settings: re-read only if a file actually changed.
            if (_panel.RescanIfChanged()) Repaint();
        }

        private void OnInspectorUpdate()
        {
            var dirty = false;

            var running = UnityMcpPlugin.IsRunning;
            var connections = running ? UnityMcpPlugin.Instance.ActiveConnectionCount : 0;
            if (running != _wasRunning || connections != _shownConnections)
            {
                _wasRunning = running;
                _shownConnections = connections;
                dirty = true;
            }

            if (EditorApplication.timeSinceStartup >= _nextSignatureCheck)
            {
                _nextSignatureCheck = EditorApplication.timeSinceStartup + 1.0;
                if (_panel.RescanIfChanged()) dirty = true;
            }

            // The activity log repaints the window once per new entry, and only while it is unfolded. The version asked
            // for is remembered here, not when drawn: a tab docked out of sight draws nothing and would be asked forever.
            if (_showActivity && UnityActivityLog.Shared.Version != _requestedActivityVersion)
            {
                _requestedActivityVersion = UnityActivityLog.Shared.Version;
                dirty = true;
            }

            if (_panel.Downloading)
            {
                var percent = Mathf.FloorToInt(_downloadProgress * 100);
                if (percent != _shownProgressPercent)
                {
                    _shownProgressPercent = percent;
                    dirty = true;
                }
            }

            if (dirty) Repaint();
        }

        private void OnGUI()
        {
            EnsureStyles();
            _scroll = EditorGUILayout.BeginScrollView(_scroll);

            DrawStatus();
            DrawAgent();
            EditorGUILayout.Space(10);
            DrawClients();
            EditorGUILayout.Space(10);
            DrawPluginUpdate();
            EditorGUILayout.Space(10);
            DrawAdvanced();

            EditorGUILayout.EndScrollView();
        }

        // ---- Status --------------------------------------------------------------------------------------------

        private void DrawStatus()
        {
            var running = UnityMcpPlugin.IsRunning;
            var connections = running ? UnityMcpPlugin.Instance.ActiveConnectionCount : 0;

            EditorGUILayout.BeginHorizontal();
            GUILayout.Label("AkerMCP", EditorStyles.boldLabel, GUILayout.Width(70));
            if (!running)
                GUILayout.Label("Stopped", _mutedStyle);
            else if (connections > 0)
                GUILayout.Label(connections == 1 ? "Running, 1 AI client connected" : $"Running, {connections} AI clients connected", _okStyle);
            else
                GUILayout.Label("Running, waiting for an AI client", _warnStyle);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button(running ? "Stop" : "Start", GUILayout.Width(70)))
            {
                if (running) UnityMcpPlugin.Instance.Stop();
                else UnityMcpPlugin.Instance.Start();
            }
            EditorGUILayout.EndHorizontal();
        }

        // ---- The agent: pause, read-only, what it did ----------------------------------------------------------

        /// <summary>
        /// The user's say over the agent, and what it has been doing. Pause AI declines every request and every OS-level
        /// tool (window capture, clicks, keys); Read-only lets it look. The log shows the last requests as they happen.
        /// </summary>
        private void DrawAgent()
        {
            EditorGUILayout.BeginHorizontal();
            var paused = UnityAgentConsent.Paused;
            var pause = GUILayout.Toggle(paused, new GUIContent(paused ? "AI paused" : "Pause AI",
                paused ? "Every request from the AI is declined, OS-level clicks and screenshots included. Click to let it work again."
                       : "Decline every request from the AI until you click again, OS-level clicks and screenshots included."),
                EditorStyles.miniButton, GUILayout.Width(90));
            if (pause != paused) UnityAgentConsent.Paused = pause;
            using (new EditorGUI.DisabledScope(pause))
            {
                var readOnly = UnityAgentConsent.ReadOnly;
                var newReadOnly = EditorGUILayout.ToggleLeft(new GUIContent("Read-only",
                    "The AI can inspect, query and take screenshots, but every change is declined: edits, execute, clicks and keys."),
                    readOnly, GUILayout.Width(90));
                if (newReadOnly != readOnly) UnityAgentConsent.ReadOnly = newReadOnly;
            }
            GUILayout.FlexibleSpace();
            EditorGUILayout.EndHorizontal();

            _showActivity = EditorGUILayout.Foldout(_showActivity, "Recent activity", true);
            if (!_showActivity) return;
            // Read once per layout pass: an entry arriving between Layout and Repaint would change the number of
            // labels between the two, which IMGUI reports as an error.
            if (_activity == null || Event.current.type == EventType.Layout)
                _activity = UnityActivityLog.Shared.Snapshot(out _);
            var entries = _activity;
            if (entries.Count == 0)
            {
                GUILayout.Label("Nothing yet: the AI's requests appear here as they arrive.", _mutedStyle);
                return;
            }
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                var e = entries[i];
                var target = e.Target == null ? "" : "  " + (e.Target.Length > 48 ? e.Target.Substring(0, 48) + "..." : e.Target);
                var line = $"{e.StartedUtc.ToLocalTime():HH:mm:ss}  {e.Method}{target}{(e.Count > 1 ? $"  ×{e.Count}" : "")}  {e.ElapsedMs} ms";
                var outcome = e.Succeeded ? "" : e.Declined ? "  declined" : "  failed";
                // MinWidth(0): a long line is cut at the window's edge. Its own width would widen the scroll view, and a
                // narrow window would push the clients' buttons out of sight behind a horizontal scroll.
                GUILayout.Label(new GUIContent(line + outcome, e.Error ?? e.Target ?? line),
                    e.Succeeded ? EditorStyles.miniLabel : _warnStyle, GUILayout.MinWidth(0));
            }
        }

        // ---- AI clients ----------------------------------------------------------------------------------------

        private void DrawClients()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            GUILayout.Label("Connect your AI", EditorStyles.boldLabel);

            var downloading = _panel.Downloading;
            if (downloading)
            {
                var rect = GUILayoutUtility.GetRect(18, 18, GUILayout.ExpandWidth(true));
                EditorGUI.ProgressBar(rect, _downloadProgress, $"Downloading the AkerMCP server {PluginVersion}... {Mathf.FloorToInt(_downloadProgress * 100)}%");
                EditorGUILayout.Space(2);
            }

            var rows = _panel.Visible(_showAllClients);
            if (rows.Count == 0)
            {
                EditorGUILayout.LabelField(
                    "No AI client found on this computer (" + string.Join(", ", AiClientCatalog.All.Select(c => c.DisplayName)) + "). " +
                    "Install one, or click 'Show all clients' to set one up anyway.",
                    EditorStyles.wordWrappedMiniLabel);
            }

            using (new EditorGUI.DisabledScope(downloading))
            {
                foreach (var row in rows)
                    DrawClientRow(row);
            }

            EditorGUILayout.Space(2);
            EditorGUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            if (GUILayout.Button(_showAllClients ? "Show installed clients only" : "Show all clients", EditorStyles.miniButton))
                _showAllClients = !_showAllClients;
            EditorGUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(_banner))
                EditorGUILayout.HelpBox(_banner, _bannerType);

            EditorGUILayout.EndVertical();
        }

        private void DrawClientRow(ClientRow row)
        {
            EditorGUILayout.BeginHorizontal();
            GUILayout.Label(new GUIContent(row.Client.DisplayName, row.Client.ConfigPath), GUILayout.Width(125));
            GUILayout.Label(new GUIContent(row.Text, row.Tooltip), StyleOf(row.Tone), GUILayout.ExpandWidth(true), GUILayout.MinWidth(60));
            // Run after this event: the press rescans the rows, which IMGUI must not see change halfway through drawing them.
            if (row.Action != RowAction.None && GUILayout.Button(new GUIContent(row.ActionLabel, row.ActionTooltip), GUILayout.Width(80)))
                EditorApplication.delayCall += () => _ = Press(row);
            EditorGUILayout.EndHorizontal();
        }

        /// <summary>
        /// A row's button: what the panel does for it, then the banner and the rows. A download of the server is the only
        /// part that waits; the task ends when everything is done.
        /// </summary>
        internal async Task Press(ClientRow row)
        {
            if (this == null) return; // closed before the press came round
            if (row.Action == RowAction.ShowFile)
            {
                EditorUtility.RevealInFinder(row.Client.ConfigPath);
                return;
            }
            _downloadProgress = 0;
            _shownProgressPercent = -1;
            // Reports can arrive out of order: keep the furthest one.
            var progress = new Progress<double>(p => { if (p > _downloadProgress) _downloadProgress = (float)p; });
            SetBanner(null, MessageType.Info);
            var running = _panel.RunAsync(row, progress);
            if (!running.IsCompleted) Repaint(); // a download: the rows wait for it
            RowOutcome outcome;
            try { outcome = await running; }
            catch (Exception e) { outcome = new RowOutcome(e.Message, true); }
            if (this == null) return; // the window was closed during the download
            SetBanner(outcome.Message, outcome.IsError ? MessageType.Error : MessageType.Info);
        }

        private GUIStyle StyleOf(RowTone tone) => tone switch
        {
            RowTone.Ok => _okStyle!,
            RowTone.Warning => _warnStyle!,
            RowTone.Error => _errorStyle!,
            _ => _mutedStyle!,
        };

        // ---- Plugin update -------------------------------------------------------------------------------------

        private void DrawPluginUpdate()
        {
            EditorGUILayout.BeginHorizontal();
            GUILayout.Label($"Plugin {PluginVersion}", EditorStyles.miniLabel);
            GUILayout.FlexibleSpace();
            using (new EditorGUI.DisabledScope(_checkingUpdate || _importingUpdate))
            {
                if (GUILayout.Button(new GUIContent(_checkingUpdate ? "Checking..." : "Check for updates",
                        "Ask GitHub for the latest AkerMCP release. Nothing is checked unless you click."),
                        EditorStyles.miniButton, GUILayout.Width(120)))
                    StartUpdateCheck();
            }
            EditorGUILayout.EndHorizontal();

            if (string.IsNullOrEmpty(_updateMessage)) return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField(_updateMessage, EditorStyles.wordWrappedMiniLabel);
            if (_updateTag != null)
            {
                EditorGUILayout.BeginHorizontal();
                if (_updateNotesUrl != null && GUILayout.Button("What's new", EditorStyles.miniButton))
                    Application.OpenURL(_updateNotesUrl);
                GUILayout.FlexibleSpace();
                using (new EditorGUI.DisabledScope(_importingUpdate))
                {
                    if (IsInstalledAsPackage())
                        EditorGUILayout.LabelField(new GUIContent($"Installed through the Package Manager: install #upm-{_updateTag} there.",
                            "Window > Package Manager > + > Install package from git URL, with the URL ending in #upm-" + _updateTag +
                            " (or #upm). A package installed from a folder is updated by replacing that folder."), EditorStyles.miniLabel);
                    else if (GUILayout.Button(new GUIContent(_importingUpdate ? "Downloading..." : $"Update to {_updateTag}",
                                 "Download AkerMCP.unitypackage of that release and import it over this one."), GUILayout.Width(130)))
                        DownloadAndImportPlugin(_updateTag);
                }
                EditorGUILayout.EndHorizontal();
            }
            EditorGUILayout.EndVertical();
        }

        private void StartUpdateCheck()
        {
            _checkingUpdate = true;
            _updateMessage = null;
            _updateTag = null;
            _updateNotesUrl = null;
            Repaint();

            UnityHttp.GetText(LatestReleaseApiUrl).ContinueWith(task =>
            {
                string message;
                string? tag = null, notes = null;
                try
                {
                    using (var doc = JsonDocument.Parse(task.GetAwaiter().GetResult()))
                    {
                        var latestTag = doc.RootElement.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
                        var url = doc.RootElement.TryGetProperty("html_url", out var u) ? u.GetString() : ReleasesPageUrl;
                        if (Version.TryParse(latestTag.TrimStart('v', 'V'), out var latest) && Version.TryParse(PluginVersion, out var current))
                        {
                            if (latest > current)
                            {
                                message = $"AkerMCP {latestTag} is out (you have {PluginVersion}). After the update, click Update next to each AI client.";
                                tag = latestTag;
                                notes = url;
                            }
                            else message = $"You have the latest version ({PluginVersion}).";
                        }
                        else message = $"The latest release is '{latestTag}', which is not a version this window understands.";
                    }
                }
                catch (Exception ex)
                {
                    message = $"Could not reach GitHub: {ex.GetBaseException().Message}";
                }

                EditorMainThread.Post(() =>
                {
                    _checkingUpdate = false;
                    _updateMessage = message;
                    _updateTag = tag;
                    _updateNotesUrl = notes;
                    Repaint();
                });
            });
        }

        private void DownloadAndImportPlugin(string tag)
        {
            _importingUpdate = true;
            Repaint();
            var url = $"https://github.com/{ServerInstall.Repository}/releases/download/{tag}/AkerMCP.unitypackage";
            var path = Path.Combine(Path.GetTempPath(), $"AkerMCP-{tag}.unitypackage");

            UnityHttp.DownloadFile(url, path, null, CancellationToken.None).ContinueWith(t =>
            {
                var error = t.Exception?.GetBaseException();
                EditorMainThread.Post(() =>
                {
                    _importingUpdate = false;
                    if (error != null)
                    {
                        _updateMessage = $"Could not download {tag}: {error.Message}";
                        Repaint();
                        return;
                    }
                    // Interactive: Unity shows what the package replaces, and the user confirms. Unity 6.6 deprecates this
                    // for AssetPackage.Package.Import, which the older editors the plugin also runs in do not have.
#pragma warning disable CS0618
                    AssetDatabase.ImportPackage(path, true);
#pragma warning restore CS0618
                });
            });
        }

        private static bool IsInstalledAsPackage()
        {
            try { return UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(McpEditorWindow).Assembly) != null; }
            catch (Exception) { return false; }
        }

        // ---- Advanced ------------------------------------------------------------------------------------------

        private string SelectedProfile
        {
            get
            {
                var saved = EditorPrefs.GetString(ProfilePref, "standard");
                return ProfileNames.Contains(saved) ? saved : "standard";
            }
        }

        private void SetProfile(string profile)
        {
            EditorPrefs.SetString(ProfilePref, profile);
            // The rows' Apply depends on it: now, not at the next second's check.
            if (_panel.RescanIfChanged()) Repaint();
        }

        private void DrawAdvanced()
        {
            _showAdvanced = EditorGUILayout.Foldout(_showAdvanced, "Advanced", true);
            if (!_showAdvanced) return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            var autoStart = EditorPrefs.GetBool(AutoRestartPref, true);
            var newAutoStart = EditorGUILayout.ToggleLeft(
                new GUIContent("Start AkerMCP when Unity opens and after each recompile", "Off: click Start yourself."), autoStart);
            if (newAutoStart != autoStart) EditorPrefs.SetBool(AutoRestartPref, newAutoStart);

            var allowExecute = EditorPrefs.GetBool(AllowExecutePref, true);
            var newAllowExecute = EditorGUILayout.ToggleLeft(new GUIContent("Allow the AI to run C# in this editor (execute)",
                "Off: the execute tool answers FORBIDDEN. Remembered across recompiles and restarts."), allowExecute);
            if (newAllowExecute != allowExecute)
            {
                EditorPrefs.SetBool(AllowExecutePref, newAllowExecute);
                if (UnityMcpPlugin.IsRunning) UnityMcpPlugin.Instance.EnableExecuteTool = newAllowExecute;
            }

            var profileIndex = Math.Max(0, Array.IndexOf(ProfileNames, SelectedProfile));
            var newProfileIndex = EditorGUILayout.Popup(new GUIContent("Tool profile", "What Connect, Update and Apply write. More tools cost more tokens per request."),
                profileIndex, ProfileLabels);
            if (newProfileIndex != profileIndex) SetProfile(ProfileNames[newProfileIndex]);

            EditorGUILayout.Space(4);
            if (UnityMcpPlugin.IsRunning && !string.IsNullOrEmpty(UnityMcpPlugin.Instance.CurrentPipeName))
            {
                EditorGUILayout.BeginHorizontal();
                GUILayout.Label("Pipe", GUILayout.Width(60));
                EditorGUILayout.SelectableLabel(UnityMcpPlugin.Instance.CurrentPipeName, GUILayout.Height(18));
                EditorGUILayout.EndHorizontal();
            }
            GUILayout.Label($"IPC protocol {IpcConstants.ProtocolVersion}", EditorStyles.miniLabel);

            EditorGUILayout.BeginHorizontal();
            GUILayout.Label("Server folder", GUILayout.Width(80));
            EditorGUILayout.SelectableLabel(ServerInstall.Root, EditorStyles.miniLabel, GUILayout.Height(16));
            if (Directory.Exists(ServerInstall.Root) && GUILayout.Button("Show", EditorStyles.miniButton, GUILayout.Width(45)))
                EditorUtility.RevealInFinder(ServerInstall.Root);
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.Space(4);
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Setup guide")) Application.OpenURL(DocsUrl);
            if (GUILayout.Button("Releases")) Application.OpenURL(ReleasesPageUrl);
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.EndVertical();
        }

        // ---- Shared bits ---------------------------------------------------------------------------------------

        /// <summary>
        /// Once per editor session, after the plugin starts: say so in the Console when an AI client still starts a server
        /// older or newer than this plugin (typically right after the plugin was updated). Never changes a file.
        /// </summary>
        internal static void LogClientsOnOtherServerVersions()
        {
            if (SessionState.GetBool(OutdatedNoticeSessionKey, false)) return;
            SessionState.SetBool(OutdatedNoticeSessionKey, true);
            try
            {
                foreach (var line in ConnectPanel.ClientsOnOtherVersions(PluginVersion, "Open Window > AkerMcp"))
                    Debug.Log("[AkerMcp] " + line);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[AkerMcp] Could not read the AI client configs: {ex.Message}");
            }
        }

        private void SetBanner(string? message, MessageType type)
        {
            _banner = message;
            _bannerType = type;
            Repaint();
        }

        private void EnsureStyles()
        {
            if (_okStyle != null) return;
            var dark = EditorGUIUtility.isProSkin;
            _okStyle = new GUIStyle(EditorStyles.label) { normal = { textColor = dark ? new Color(0.40f, 0.85f, 0.45f) : new Color(0.05f, 0.45f, 0.12f) } };
            _warnStyle = new GUIStyle(EditorStyles.label) { normal = { textColor = dark ? new Color(0.95f, 0.78f, 0.30f) : new Color(0.60f, 0.40f, 0.0f) } };
            _errorStyle = new GUIStyle(EditorStyles.label) { normal = { textColor = dark ? new Color(1.0f, 0.45f, 0.40f) : new Color(0.70f, 0.10f, 0.05f) } };
            _mutedStyle = new GUIStyle(EditorStyles.label) { normal = { textColor = dark ? new Color(0.65f, 0.65f, 0.65f) : new Color(0.35f, 0.35f, 0.35f) } };
        }
    }
}
