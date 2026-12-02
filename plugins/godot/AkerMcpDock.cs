#if TOOLS
#nullable enable
using System;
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
    /// What each row says and what its button does is <see cref="ConnectPanel"/>'s, in Shared/Setup, which Game Studio's
    /// window draws too: Connect needs nothing installed, it downloads the server of this plugin's version into the
    /// per-user folder and points the client's config at it, with a backup of the file.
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

        private string _pluginVersion = "";
        private ConnectPanel _panel = null!;

        private Label _status = null!;
        private Button _startStop = null!;
        private VBoxContainer _rowsBox = null!;
        private ProgressBar _progress = null!;
        private Label _banner = null!;
        private Button _showAll = null!;
        private VBoxContainer _advanced = null!;
        private LineEdit _pipe = null!;

        private string _shownRows = "";
        private double _untilSignatureCheck;
        private bool? _shownRunning;
        private int _shownConnections = -1;
        private string? _shownPipe;
        private bool _showAllClients;

        /// <summary>Builds the panel. <paramref name="pluginVersion"/> is plugin.cfg's: the server version Connect installs.</summary>
        public void Build(string pluginVersion)
        {
            _pluginVersion = pluginVersion;
            _panel = new ConnectPanel(pluginVersion, () => SelectedProfile);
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
                if (_panel.RescanIfChanged()) ShowRows(force: false); // the rows' Apply depends on it: now, not at the next check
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

            _panel.Rescan();
            ShowRows(force: true);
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
            ShowStatus();

            _untilSignatureCheck -= delta;
            if (_untilSignatureCheck <= 0)
            {
                _untilSignatureCheck = 1.0;
                if (_panel.RescanIfChanged()) ShowRows(force: false);
            }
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

        /// <summary>Rebuilds the rows only when what they would show differs from what they show.</summary>
        private void ShowRows(bool force)
        {
            var visible = _panel.Visible(_showAllClients);
            var shown = string.Join("\n", visible.Select(r => r.Shown)) + $"|{_panel.Downloading}";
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
            var box = new HBoxContainer { Name = row.Client.Id };
            box.AddChild(new Label { Text = row.Client.DisplayName, TooltipText = row.Client.ConfigPath, CustomMinimumSize = new Vector2(140, 0), MouseFilter = MouseFilterEnum.Pass });
            box.AddChild(new Label { Text = row.Text, TooltipText = row.Tooltip, Modulate = ColorOf(row.Tone), SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Pass });
            if (row.Action == RowAction.ShowFile)
                box.AddChild(IconButton("Folder", row.ActionTooltip, () => OS.ShellShowInFileManager(row.Client.ConfigPath, true)));
            else if (row.Action != RowAction.None)
            {
                var button = new Button { Name = "Action", Text = row.ActionLabel, TooltipText = row.ActionTooltip, CustomMinimumSize = new Vector2(90, 0), Disabled = _panel.Downloading };
                button.Pressed += () => Run(row);
                box.AddChild(button);
            }
            return box;
        }

        // async void: a button's handler. The panel's continuations come back on the editor's main thread (Godot's
        // synchronization context), where the rows are redrawn.
        private async void Run(ClientRow row)
        {
            var progress = new Progress<double>(p =>
            {
                if (!IsInstanceValid(this)) return;
                _progress.Visible = true;
                if (p * 100 > _progress.Value) _progress.Value = p * 100;
            });
            SetBanner(null, false);
            var running = _panel.RunAsync(row, progress);
            if (!running.IsCompleted) ShowRows(force: true); // a download: the buttons wait for it
            RowOutcome outcome;
            try { outcome = await running; }
            catch (Exception e) { outcome = new RowOutcome(e.Message, true); }
            // The plugin disabled (or the editor reloading its C#) during a download frees the dock: its controls are
            // gone, and touching them threw into the editor's main loop.
            if (!IsInstanceValid(this)) return;
            _progress.Visible = false;
            _progress.Value = 0;
            SetBanner(outcome.Message, outcome.IsError);
            ShowRows(force: true);
        }

        /// <summary>
        /// Once per editor start: say so in the Output when an AI client still starts a server older or newer than this
        /// plugin (typically right after the plugin was updated). Never changes a file.
        /// </summary>
        internal static void LogClientsOnOtherServerVersions(string pluginVersion)
        {
            try
            {
                foreach (var line in ConnectPanel.ClientsOnOtherVersions(pluginVersion, "Open the AkerMCP tab of the bottom panel"))
                    GD.Print("[AkerMcp] " + line);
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

        private static Color ColorOf(RowTone tone) => tone switch
        {
            RowTone.Ok => Ok,
            RowTone.Warning => Warning,
            RowTone.Error => Error,
            _ => Muted,
        };
    }
}
#endif
