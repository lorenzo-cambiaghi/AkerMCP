#if TOOLS
#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Godot;
using AkerMcp.Shared.Ipc;
using AkerMcp.Shared.Setup;

namespace AkerMcp.GodotAdapter
{
    /// <summary>
    /// The AkerMCP tab of the bottom panel, the Godot side of Unity's Window > AkerMcp: is it running and how many AI
    /// clients are connected, one button per AI client (Connect, Update, Apply, Disconnect), and under Advanced the
    /// execute switch, the tool profile, the pipe and the server folder.
    /// <para>
    /// Connect needs nothing installed: it downloads the server of this plugin's version from the GitHub release into the
    /// per-user folder (<see cref="ServerInstall"/>) and points the client's config at it, with a backup of the file; the
    /// same code as Unity's window and `aker-mcp setup`.
    /// </para>
    /// <para>
    /// It redraws only what changed: the status line when the running state or the connection count moves, the client rows
    /// when a config file's timestamp moves (a stat a second, no parsing) and what they would show differs.
    /// </para>
    /// </summary>
    [Tool]
    public partial class AkerMcpDock : VBoxContainer
    {
        internal const string AllowExecuteSetting = "aker_mcp/allow_execute";
        private const string ProfileSetting = "aker_mcp/tool_profile";
        private const string Repository = ServerInstall.Repository;
        private const string ReleasesPageUrl = "https://github.com/" + Repository + "/releases/latest";
        private const string DocsUrl = "https://github.com/" + Repository + "/blob/main/docs/setup.md#connecting-an-ai-client";

        private static readonly string[] ProfileNames = { "standard", "core", "full" };
        private static readonly string[] ProfileLabels =
        {
            "standard (29 tools, default)",
            "core (14 tools, fewest tokens)",
            "full (44 tools: sprites, audio, playtest, builds)",
        };

        private enum RowAction { None, Connect, Update, Apply, Disconnect, Replace, Repair }

        private sealed class ClientRow
        {
            public AiClientDefinition Client = null!;
            public ClientConfigStatus Status = null!;
            public AiConnection Connection = null!;
        }

        private string _pluginVersion = "";
        // Work finished on another thread (a download) comes back here and runs in _Process, on the main thread.
        private readonly ConcurrentQueue<Action> _fromWorkers = new();

        private Label _status = null!;
        private Button _startStop = null!;
        private VBoxContainer _rowsBox = null!;
        private ProgressBar _progress = null!;
        private Label _banner = null!;
        private Button _showAll = null!;
        private VBoxContainer _advanced = null!;
        private LineEdit _pipe = null!;

        private List<ClientRow> _rows = new();
        private string _configSignature = "";
        private string _shownRows = "";
        private double _untilSignatureCheck;
        private bool? _shownRunning;
        private int _shownConnections = -1;
        private string? _shownPipe;
        private bool _showAllClients;
        private bool _downloading;
        private double _downloadProgress;
        private readonly List<AiClientDefinition> _waitingForServer = new();

        /// <summary>Builds the panel. <paramref name="pluginVersion"/> is plugin.cfg's: the server version Connect installs.</summary>
        public void Build(string pluginVersion)
        {
            _pluginVersion = pluginVersion;
            Name = "AkerMcpDock";
            CustomMinimumSize = new Vector2(0, 180);

            var scroll = new ScrollContainer { SizeFlagsVertical = SizeFlags.ExpandFill, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
            AddChild(scroll);
            var body = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            scroll.AddChild(body);

            // Status
            var statusRow = new HBoxContainer();
            body.AddChild(statusRow);
            statusRow.AddChild(new Label { Text = "AkerMCP", CustomMinimumSize = new Vector2(80, 0) });
            _status = new Label { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            statusRow.AddChild(_status);
            _startStop = new Button { Name = "StartStop", CustomMinimumSize = new Vector2(80, 0) };
            _startStop.Pressed += OnStartStop;
            statusRow.AddChild(_startStop);

            // AI clients
            body.AddChild(new HSeparator());
            body.AddChild(new Label { Text = "Connect your AI" });
            _progress = new ProgressBar { Visible = false, MinValue = 0, MaxValue = 100, CustomMinimumSize = new Vector2(0, 18) };
            body.AddChild(_progress);
            _rowsBox = new VBoxContainer { Name = "Clients" };
            body.AddChild(_rowsBox);
            var showAllRow = new HBoxContainer();
            body.AddChild(showAllRow);
            showAllRow.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill });
            _showAll = new Button { Text = "Show all clients", Flat = true };
            _showAll.Pressed += () => { _showAllClients = !_showAllClients; _showAll.Text = _showAllClients ? "Show installed clients only" : "Show all clients"; ShowRows(force: true); };
            showAllRow.AddChild(_showAll);
            _banner = new Label { Visible = false, AutowrapMode = TextServer.AutowrapMode.WordSmart };
            body.AddChild(_banner);

            // Advanced, folded
            body.AddChild(new HSeparator());
            var advancedToggle = new Button { Text = "Advanced", Flat = true, ToggleMode = true, Alignment = HorizontalAlignment.Left };
            body.AddChild(advancedToggle);
            _advanced = new VBoxContainer { Visible = false };
            body.AddChild(_advanced);
            advancedToggle.Toggled += on => _advanced.Visible = on;

            var allowExecute = new CheckBox
            {
                Text = "Allow the AI to run C# in this editor (execute)",
                TooltipText = "Off: the execute tool answers FORBIDDEN. Remembered in the editor settings.",
                ButtonPressed = AllowExecute,
            };
            allowExecute.Toggled += on =>
            {
                EditorInterface.Singleton.GetEditorSettings().SetSetting(AllowExecuteSetting, on);
                GodotMcpPlugin.Instance.EnableExecuteTool = on;
            };
            _advanced.AddChild(allowExecute);

            var profileRow = new HBoxContainer();
            _advanced.AddChild(profileRow);
            profileRow.AddChild(new Label { Text = "Tool profile", TooltipText = "What Connect, Update and Apply write. More tools cost more tokens per request." });
            var profile = new OptionButton();
            foreach (var label in ProfileLabels) profile.AddItem(label);
            profile.Selected = Math.Max(0, Array.IndexOf(ProfileNames, SelectedProfile));
            profile.ItemSelected += index =>
            {
                EditorInterface.Singleton.GetEditorSettings().SetSetting(ProfileSetting, ProfileNames[(int)index]);
                ShowRows(force: true); // the rows' Apply depends on it
            };
            profileRow.AddChild(profile);

            var pipeRow = new HBoxContainer();
            _advanced.AddChild(pipeRow);
            pipeRow.AddChild(new Label { Text = "Pipe", CustomMinimumSize = new Vector2(100, 0) });
            _pipe = new LineEdit { Editable = false, SizeFlagsHorizontal = SizeFlags.ExpandFill };
            pipeRow.AddChild(_pipe);
            _advanced.AddChild(new Label { Text = $"IPC protocol {IpcConstants.ProtocolVersion}, plugin {_pluginVersion}" });

            var folderRow = new HBoxContainer();
            _advanced.AddChild(folderRow);
            folderRow.AddChild(new Label { Text = "Server folder", CustomMinimumSize = new Vector2(100, 0) });
            folderRow.AddChild(new LineEdit { Text = ServerInstall.Root, Editable = false, SizeFlagsHorizontal = SizeFlags.ExpandFill });
            folderRow.AddChild(IconButton("Folder", "Show the server folder", () =>
            {
                if (Directory.Exists(ServerInstall.Root)) OS.ShellShowInFileManager(ServerInstall.Root, true);
            }));

            var links = new HBoxContainer();
            _advanced.AddChild(links);
            var guide = new Button { Text = "Setup guide" };
            guide.Pressed += () => OS.ShellOpen(DocsUrl);
            links.AddChild(guide);
            var releases = new Button { Text = "Releases" };
            releases.Pressed += () => OS.ShellOpen(ReleasesPageUrl);
            links.AddChild(releases);

            RescanClients();
            ShowStatus();
        }

        internal static bool AllowExecute
        {
            get
            {
                var settings = EditorInterface.Singleton.GetEditorSettings();
                return !settings.HasSetting(AllowExecuteSetting) || settings.GetSetting(AllowExecuteSetting).AsBool();
            }
        }

        private static string SelectedProfile
        {
            get
            {
                var settings = EditorInterface.Singleton.GetEditorSettings();
                var saved = settings.HasSetting(ProfileSetting) ? settings.GetSetting(ProfileSetting).AsString() : "standard";
                return ProfileNames.Contains(saved) ? saved : "standard";
            }
        }

        public override void _Process(double delta)
        {
            while (_fromWorkers.TryDequeue(out var work)) work();

            ShowStatus();

            _untilSignatureCheck -= delta;
            if (_untilSignatureCheck <= 0)
            {
                _untilSignatureCheck = 1.0;
                if (ConfigSignature() != _configSignature) RescanClients();
            }

            if (_downloading && Math.Abs(_progress.Value - _downloadProgress * 100) >= 1) _progress.Value = _downloadProgress * 100;
        }

        // ---- status ------------------------------------------------------------------------------------------------

        private void ShowStatus()
        {
            var plugin = GodotMcpPlugin.IsRunning ? GodotMcpPlugin.Instance : null;
            var running = plugin != null;
            var connections = plugin?.ActiveConnectionCount ?? 0;
            var pipe = plugin?.CurrentPipeName;
            if (running == _shownRunning && connections == _shownConnections && pipe == _shownPipe) return;
            _shownRunning = running;
            _shownConnections = connections;
            _shownPipe = pipe;

            _status.Text = !running ? "Stopped"
                : connections == 1 ? "Running, 1 AI client connected"
                : connections > 1 ? $"Running, {connections} AI clients connected"
                : "Running, waiting for an AI client";
            _status.Modulate = !running ? Muted : connections > 0 ? Ok : Warning;
            _startStop.Text = running ? "Stop" : "Start";
            _pipe.Text = pipe ?? "";
        }

        private void OnStartStop()
        {
            if (GodotMcpPlugin.IsRunning) GodotMcpPlugin.Instance.Stop();
            else
            {
                GodotMcpPlugin.Instance.EnableExecuteTool = AllowExecute;
                GodotMcpPlugin.Instance.Start();
            }
            ShowStatus();
        }

        // ---- AI clients ----------------------------------------------------------------------------------------------

        private void RescanClients()
        {
            _configSignature = ConfigSignature();
            _rows = AiClientCatalog.All
                .Select(c =>
                {
                    var status = McpConfigPatcher.Inspect(c);
                    return new ClientRow { Client = c, Status = status, Connection = AiConnection.Classify(status) };
                })
                .ToList();
            ShowRows(force: false);
        }

        /// <summary>Rebuilds the rows only when what they would show differs from what they show.</summary>
        private void ShowRows(bool force)
        {
            var visible = _showAllClients ? _rows : _rows.Where(r => r.Client.IsInstalled || r.Connection.Kind != ConnectionKind.NotConfigured).ToList();
            var shown = string.Join("\n", visible.Select(r =>
            {
                var (text, _, tooltip) = Describe(r);
                return $"{r.Client.Id}|{text}|{tooltip}|{ActionFor(r)}";
            })) + $"|{_downloading}";
            if (!force && shown == _shownRows) return;
            _shownRows = shown;

            foreach (var child in _rowsBox.GetChildren()) { _rowsBox.RemoveChild(child); child.QueueFree(); }
            if (visible.Count == 0)
            {
                _rowsBox.AddChild(new Label
                {
                    Text = "No AI client found on this computer (" + string.Join(", ", AiClientCatalog.All.Select(c => c.DisplayName)) + "). " +
                           "Install one, or click 'Show all clients' to set one up anyway.",
                    AutowrapMode = TextServer.AutowrapMode.WordSmart,
                    Modulate = Muted,
                });
                return;
            }
            foreach (var row in visible) _rowsBox.AddChild(RowFor(row));
        }

        private Control RowFor(ClientRow row)
        {
            var (text, color, tooltip) = Describe(row);
            var box = new HBoxContainer { Name = row.Client.Id };
            box.AddChild(new Label { Text = row.Client.DisplayName, TooltipText = row.Client.ConfigPath, CustomMinimumSize = new Vector2(140, 0), MouseFilter = MouseFilterEnum.Pass });
            box.AddChild(new Label { Text = text, TooltipText = tooltip, Modulate = color, SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Pass });
            var action = ActionFor(row);
            if (action != RowAction.None)
            {
                var (label, hint) = Label(action);
                var button = new Button { Name = "Action", Text = label, TooltipText = hint, CustomMinimumSize = new Vector2(90, 0), Disabled = _downloading };
                button.Pressed += () => Run(row, action);
                box.AddChild(button);
            }
            else if (row.Connection.Kind == ConnectionKind.Unreadable)
            {
                box.AddChild(IconButton("Folder", "Open the folder of the file, to fix it by hand", () =>
                    OS.ShellShowInFileManager(row.Client.ConfigPath, true)));
            }
            return box;
        }

        private (string text, Color color, string tooltip) Describe(ClientRow row)
        {
            var c = row.Connection;
            var projects = row.Status.ProjectEntries;
            var projectNote = projects.Count == 0
                ? ""
                : $"\n{projects.Count} project(s) have their own entry, which wins inside them:\n" + string.Join("\n", projects.Take(5));
            string ProfileNote() => c.Profile != "standard" ? $" ({c.Profile})" : "";

            switch (c.Kind)
            {
                case ConnectionKind.NotConfigured:
                    return (projects.Count > 0 ? $"Set per project ({projects.Count})" : "Not connected", Muted,
                        "Connect writes the 'game-engine' entry in " + row.Client.ConfigPath + projectNote);
                case ConnectionKind.Installed when c.RunsVersion(_pluginVersion):
                    return ("Connected" + ProfileNote(), Ok, $"Starts the AkerMCP server {c.ServerVersion}, profile {c.Profile}." + projectNote);
                case ConnectionKind.Installed:
                    return ($"Uses server {c.ServerVersion}", Warning,
                        $"This plugin is {_pluginVersion}. Update points {row.Client.DisplayName} at server {_pluginVersion}." + projectNote);
                case ConnectionKind.Npx:
                    return ("Connected (npx)" + ProfileNote(), Ok,
                        $"Starts npx aker-mcp@latest, which follows new releases by itself; profile {c.Profile}." + projectNote);
                case ConnectionKind.DotnetTool:
                    return ("Connected (dotnet tool)" + ProfileNote(), Ok,
                        $"Starts the .NET global tool aker-mcp (update it with: dotnet tool update -g AkerMcp.Server); profile {c.Profile}." + projectNote);
                case ConnectionKind.Broken:
                case ConnectionKind.Unreadable:
                    return ("Cannot start", Error, c.Summary + projectNote);
                default:
                    return ("Your own setup", Muted, c.Summary + $" (profile {c.Profile})." + projectNote);
            }
        }

        private RowAction ActionFor(ClientRow row)
        {
            var c = row.Connection;
            switch (c.Kind)
            {
                case ConnectionKind.NotConfigured: return RowAction.Connect;
                case ConnectionKind.Unreadable: return RowAction.None;
                case ConnectionKind.Broken: return RowAction.Repair;
                case ConnectionKind.Installed:
                    if (!c.RunsVersion(_pluginVersion)) return RowAction.Update;
                    return c.Profile != SelectedProfile ? RowAction.Apply : RowAction.Disconnect;
                case ConnectionKind.Npx:
                case ConnectionKind.DotnetTool:
                    return c.Profile != SelectedProfile ? RowAction.Apply : RowAction.Disconnect;
                default: return RowAction.Replace;
            }
        }

        private (string label, string tooltip) Label(RowAction action) => action switch
        {
            RowAction.Connect => ("Connect", $"Install the AkerMCP server {_pluginVersion} if needed and add it to this client. The file is backed up first."),
            RowAction.Update => ("Update", $"Point this client at the AkerMCP server {_pluginVersion}, the version of this plugin."),
            RowAction.Apply => ("Apply", $"Switch this client to the '{SelectedProfile}' tool profile chosen under Advanced."),
            RowAction.Disconnect => ("Disconnect", "Remove the 'game-engine' entry from this client. Its other servers are left alone."),
            RowAction.Repair => ("Repair", $"Point this client at the AkerMCP server {_pluginVersion}, which this plugin installs."),
            RowAction.Replace => ("Replace", $"Replace your own entry with the AkerMCP server {_pluginVersion} that this plugin manages. The file is backed up first."),
            _ => ("", ""),
        };

        private void Run(ClientRow row, RowAction action)
        {
            if (action == RowAction.Disconnect)
            {
                var removed = McpConfigPatcher.Remove(row.Client);
                SetBanner(removed.Message, !removed.Success);
                RescanClients();
                return;
            }

            // A new profile for an npx or global-tool entry keeps the launcher it has: Apply is not a way to switch to the
            // installed server (Replace would be, and it is not offered for these).
            if (action == RowAction.Apply && row.Connection.Kind == ConnectionKind.Npx)
            {
                ConfigureWith(row.Client, McpServerLaunchSpec.NpxLatest(SelectedProfile));
                return;
            }
            if (action == RowAction.Apply && row.Connection.Kind == ConnectionKind.DotnetTool)
            {
                ConfigureWith(row.Client, McpServerLaunchSpec.DotnetTool(SelectedProfile));
                return;
            }

            if (ServerInstall.RuntimeId == null)
            {
                SetBanner("There is no prebuilt AkerMCP server for this computer: build it from source (see the Setup guide under Advanced).", true);
                return;
            }

            if (ServerInstall.IsInstalled(_pluginVersion))
            {
                ConfigureWithInstalledServer(row.Client);
                return;
            }

            if (!_waitingForServer.Contains(row.Client)) _waitingForServer.Add(row.Client);
            if (_downloading) return;

            _downloading = true;
            _downloadProgress = 0;
            _progress.Value = 0;
            _progress.Visible = true;
            SetBanner(null, false);
            ShowRows(force: true); // the buttons wait for the download

            // Reports can arrive out of order: keep the furthest one.
            var progress = new Progress<double>(p => _fromWorkers.Enqueue(() => { if (p > _downloadProgress) _downloadProgress = p; }));
            var version = _pluginVersion;
            ServerInstall.EnsureAsync(version, progress).ContinueWith(t =>
            {
                var error = t.Exception?.GetBaseException();
                _fromWorkers.Enqueue(() => OnServerReady(error));
            });
        }

        private void OnServerReady(Exception? error)
        {
            _downloading = false;
            _progress.Visible = false;
            var clients = _waitingForServer.ToList();
            _waitingForServer.Clear();

            if (error != null)
            {
                SetBanner($"Could not download the AkerMCP server {_pluginVersion}: {error.Message}\n" +
                          $"Check the connection and try again, or download AkerMcp.Server-{ServerInstall.RuntimeId}.zip from the " +
                          "Releases page and run 'AkerMcp.Server setup' from the unpacked folder.", true);
                ShowRows(force: true);
                return;
            }

            foreach (var client in clients)
                ConfigureWithInstalledServer(client);
        }

        private void ConfigureWithInstalledServer(AiClientDefinition client) =>
            ConfigureWith(client, McpServerLaunchSpec.Executable(ServerInstall.ExecutablePath(_pluginVersion), SelectedProfile));

        private void ConfigureWith(AiClientDefinition client, McpServerLaunchSpec spec)
        {
            var result = McpConfigPatcher.Configure(client, spec);
            SetBanner(result.Message, !result.Success);
            RescanClients();
        }

        /// <summary>Existence and timestamp of every client config: a file stat each, no parsing.</summary>
        private static string ConfigSignature() =>
            string.Join("|", AiClientCatalog.All.Select(c =>
            {
                try { return File.Exists(c.ConfigPath) ? File.GetLastWriteTimeUtc(c.ConfigPath).Ticks.ToString() : "-"; }
                catch (Exception) { return "?"; }
            }));

        /// <summary>
        /// Once per editor start: say so in the Output when an AI client still starts a server older or newer than this
        /// plugin (typically right after the plugin was updated). Never changes a file.
        /// </summary>
        internal static void LogClientsOnOtherServerVersions(string pluginVersion)
        {
            try
            {
                foreach (var client in AiClientCatalog.All)
                {
                    if (!client.IsInstalled) continue;
                    var connection = AiConnection.Classify(McpConfigPatcher.Inspect(client));
                    if (connection.Kind == ConnectionKind.Installed && !connection.RunsVersion(pluginVersion))
                        GD.Print($"[AkerMcp] {client.DisplayName} still starts the AkerMCP server {connection.ServerVersion}; this plugin is {pluginVersion}. " +
                                 "Open the AkerMCP tab of the bottom panel and click Update next to it.");
                }
            }
            catch (Exception ex)
            {
                GD.PushWarning($"[AkerMcp] Could not read the AI client configs: {ex.Message}");
            }
        }

        // ---- shared bits -------------------------------------------------------------------------------------------

        private void SetBanner(string? message, bool error)
        {
            _banner.Text = message ?? "";
            _banner.Visible = !string.IsNullOrEmpty(message);
            _banner.Modulate = error ? Error : Colors.White;
        }

        /// <summary>A small button is an editor icon, with its words on hover.</summary>
        private static Button IconButton(string icon, string tooltip, Action pressed)
        {
            var button = new Button
            {
                Icon = EditorInterface.Singleton.GetEditorTheme().GetIcon(icon, "EditorIcons"),
                TooltipText = tooltip,
                Flat = true,
            };
            button.Pressed += pressed;
            return button;
        }

        private static Color ThemeColor(string name, Color fallback)
        {
            var theme = EditorInterface.Singleton.GetEditorTheme();
            return theme.HasColor(name, "Editor") ? theme.GetColor(name, "Editor") : fallback;
        }

        private static Color Ok => ThemeColor("success_color", new Color(0.4f, 0.85f, 0.45f));
        private static Color Warning => ThemeColor("warning_color", new Color(0.95f, 0.78f, 0.3f));
        private static Color Error => ThemeColor("error_color", new Color(1f, 0.45f, 0.4f));
        private static Color Muted => new Color(0.65f, 0.65f, 0.65f);
    }
}
#endif
