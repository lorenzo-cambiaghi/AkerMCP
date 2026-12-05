#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using AkerMcp.Shared.Ipc;
using AkerMcp.Shared.Setup;

namespace AkerMcp.StrideAdapter
{
    /// <summary>
    /// AkerMCP > AI clients in Game Studio's menu: the Unity window's and the Godot dock's counterpart. Whether the plugin
    /// runs and how many AI clients are connected, Start/Stop, one button per AI client (what each says and does is
    /// <see cref="ConnectPanel"/>'s), and under Advanced the execute switch, the tool profile, the pipe and the server
    /// folder. Built in code, so it takes Game Studio's own theme for its controls.
    /// <para>
    /// It redraws only what changed: the status when the running state or the connection count moves, the rows when a
    /// config file's timestamp moves and what they would show differs. A timer checks once a second while it is open.
    /// </para>
    /// </summary>
    internal sealed class StrideConnectWindow : Window
    {
        /// <summary>Stamped with the release version; publish-release.ps1 checks it. The server version Connect installs.</summary>
        internal const string PluginVersion = "1.9.0";

        private const string ReleasesPageUrl = "https://github.com/" + ServerInstall.Repository + "/releases/latest";
        private const string DocsUrl = "https://github.com/" + ServerInstall.Repository + "/blob/main/docs/setup.md#connecting-an-ai-client";
        private static readonly string[] ProfileNames = { "standard", "core", "full" };
        private static readonly string[] ProfileLabels =
        {
            "standard (29 tools, default)",
            "core (14 tools, fewest tokens)",
            "full (44 tools: sprites, audio, playtest, builds)",
        };

        private static StrideConnectWindow? _open;

        private readonly Func<StrideEnginePlugin?> _engine;
        private readonly Action _start;
        private readonly ConnectPanel _panel;
        private readonly TextBlock _status;
        private readonly Button _startStop;
        private readonly StackPanel _rows;
        private readonly ProgressBar _progress;
        private readonly TextBlock _banner;
        private readonly Button _showAll;
        private readonly TextBox _pipe;
        private readonly DispatcherTimer _timer;
        private bool? _shownRunning;
        private int _shownConnections = -1;
        private string _shownRows = "";
        private bool _showAllClients;

        /// <summary>Shows the window, or brings the open one forward.</summary>
        public static void ShowFor(Func<StrideEnginePlugin?> engine, Action start)
        {
            if (_open != null)
            {
                _open.Activate();
                return;
            }
            _open = new StrideConnectWindow(engine, start);
            _open.Closed += (s, e) => _open = null;
            _open.Show();
        }

        private StrideConnectWindow(Func<StrideEnginePlugin?> engine, Action start)
        {
            _engine = engine;
            _start = start;
            _panel = new ConnectPanel(PluginVersion, () => StrideSettings.Load().Profile);
            Title = "AkerMCP";
            Width = 600;
            Height = 460;
            WindowStartupLocation = Application.Current?.MainWindow != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
            if (Application.Current?.MainWindow is { IsLoaded: true } main && main != this) Owner = main;
            ShowInTaskbar = false;

            var body = new StackPanel { Margin = new Thickness(10) };
            Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

            var statusRow = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 6) };
            _startStop = new Button { MinWidth = 80, Padding = new Thickness(8, 2, 8, 2) };
            _startStop.Click += (s, e) => OnStartStop();
            DockPanel.SetDock(_startStop, Dock.Right);
            statusRow.Children.Add(_startStop);
            statusRow.Children.Add(new TextBlock { Text = "AkerMCP", FontWeight = FontWeights.Bold, Width = 80, VerticalAlignment = VerticalAlignment.Center });
            _status = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
            statusRow.Children.Add(_status);
            body.Children.Add(statusRow);

            body.Children.Add(new Separator());
            body.Children.Add(new TextBlock { Text = "Connect your AI", FontWeight = FontWeights.Bold, Margin = new Thickness(0, 4, 0, 4) });
            _progress = new ProgressBar { Height = 14, Minimum = 0, Maximum = 100, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 4) };
            body.Children.Add(_progress);
            _rows = new StackPanel();
            body.Children.Add(_rows);
            _showAll = new Button { Content = "Show all clients", HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 4, 0, 0), Padding = new Thickness(6, 1, 6, 1) };
            _showAll.Click += (s, e) =>
            {
                _showAllClients = !_showAllClients;
                _showAll.Content = _showAllClients ? "Show installed clients only" : "Show all clients";
                ShowRows(force: true);
            };
            body.Children.Add(_showAll);
            _banner = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0) };
            body.Children.Add(_banner);

            var advanced = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
            body.Children.Add(new Expander { Header = "Advanced", Content = advanced, Margin = new Thickness(0, 8, 0, 0) });

            var settings = StrideSettings.Load();
            var allowExecute = new CheckBox
            {
                Content = "Allow the AI to run C# in Game Studio (execute)",
                ToolTip = "Off: the execute tool answers FORBIDDEN. Remembered for this user.",
                IsChecked = settings.AllowExecute,
                Margin = new Thickness(0, 2, 0, 4),
            };
            allowExecute.Click += (s, e) =>
            {
                var on = allowExecute.IsChecked == true;
                StrideSettings.Save(StrideSettings.Load() with { AllowExecute = on });
                var plugin = _engine();
                if (plugin != null) plugin.EnableExecuteTool = on;
            };
            advanced.Children.Add(allowExecute);

            var profileRow = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            profileRow.Children.Add(new TextBlock { Text = "Tool profile", Width = 100, VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "What Connect, Update and Apply write. More tools cost more tokens per request." });
            var profile = new ComboBox { ItemsSource = ProfileLabels, SelectedIndex = Math.Max(0, Array.IndexOf(ProfileNames, settings.Profile)) };
            profile.SelectionChanged += (s, e) =>
            {
                StrideSettings.Save(StrideSettings.Load() with { Profile = ProfileNames[Math.Max(0, profile.SelectedIndex)] });
                if (_panel.RescanIfChanged()) ShowRows(force: false); // the rows' Apply depends on it: now, not at the timer's tick
            };
            profileRow.Children.Add(profile);
            advanced.Children.Add(profileRow);

            var pipeRow = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            pipeRow.Children.Add(new TextBlock { Text = "Pipe", Width = 100, VerticalAlignment = VerticalAlignment.Center });
            _pipe = new TextBox { IsReadOnly = true };
            pipeRow.Children.Add(_pipe);
            advanced.Children.Add(pipeRow);

            var folderRow = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            folderRow.Children.Add(new TextBlock { Text = "Server folder", Width = 100, VerticalAlignment = VerticalAlignment.Center });
            var open = IconButton("", "Show the server folder", () =>
            {
                if (Directory.Exists(ServerInstall.Root)) ShellOpen(ServerInstall.Root);
            });
            DockPanel.SetDock(open, Dock.Right);
            folderRow.Children.Add(open);
            folderRow.Children.Add(new TextBox { Text = ServerInstall.Root, IsReadOnly = true });
            advanced.Children.Add(folderRow);
            advanced.Children.Add(new TextBlock { Text = $"IPC protocol {IpcConstants.ProtocolVersion}, plugin {PluginVersion}", Margin = new Thickness(0, 0, 0, 4) });

            var links = new StackPanel { Orientation = Orientation.Horizontal };
            var guide = new Button { Content = "Setup guide", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(0, 0, 6, 0) };
            guide.Click += (s, e) => ShellOpen(DocsUrl);
            var releases = new Button { Content = "Releases", Padding = new Thickness(8, 2, 8, 2) };
            releases.Click += (s, e) => ShellOpen(ReleasesPageUrl);
            links.Children.Add(guide);
            links.Children.Add(releases);
            advanced.Children.Add(links);

            _panel.Rescan();
            ShowRows(force: true);
            ShowStatus();

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (s, e) =>
            {
                ShowStatus();
                if (_panel.RescanIfChanged()) ShowRows(force: false);
            };
            _timer.Start();
            Closed += (s, e) => _timer.Stop();
        }

        // ---- status ------------------------------------------------------------------------------------------------

        private void ShowStatus()
        {
            var plugin = _engine();
            var pipe = plugin?.CurrentPipeName;
            var running = pipe != null;
            var connections = running ? plugin!.ActiveConnectionCount : 0;
            if (running == _shownRunning && connections == _shownConnections && _pipe.Text == (pipe ?? "")) return;
            _shownRunning = running;
            _shownConnections = connections;
            _status.Text = !running ? "Stopped"
                : connections == 1 ? "Running, 1 AI client connected"
                : connections > 1 ? $"Running, {connections} AI clients connected"
                : "Running, waiting for an AI client";
            _status.Foreground = new SolidColorBrush(!running ? Muted : connections > 0 ? Ok : Warning);
            _startStop.Content = running ? "Stop" : "Start";
            _pipe.Text = pipe ?? "";
        }

        private void OnStartStop()
        {
            var plugin = _engine();
            if (plugin?.CurrentPipeName != null) plugin.Shutdown();
            else _start();
            ShowStatus();
        }

        // ---- AI clients ----------------------------------------------------------------------------------------------

        private void ShowRows(bool force)
        {
            var visible = _panel.Visible(_showAllClients);
            var shown = string.Join("\n", visible.Select(r => r.Shown)) + $"|{_panel.Downloading}";
            if (!force && shown == _shownRows) return;
            _shownRows = shown;

            _rows.Children.Clear();
            if (visible.Count == 0)
            {
                _rows.Children.Add(new TextBlock
                {
                    Text = "No AI client found on this computer (" + string.Join(", ", AiClientCatalog.All.Select(c => c.DisplayName)) + "). " +
                           "Install one, or click 'Show all clients' to set one up anyway.",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = new SolidColorBrush(Muted),
                });
                return;
            }
            foreach (var row in visible) _rows.Children.Add(RowFor(row));
        }

        private FrameworkElement RowFor(ClientRow row)
        {
            var grid = new Grid { Margin = new Thickness(0, 1, 0, 1), Tag = row.Client.Id };
            AutomationProperties.SetAutomationId(grid, row.Client.Id);
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var name = new TextBlock { Text = row.Client.DisplayName, ToolTip = row.Client.ConfigPath, VerticalAlignment = VerticalAlignment.Center };
            var state = new TextBlock { Text = row.Text, ToolTip = row.Tooltip, Foreground = new SolidColorBrush(ColorOf(row.Tone)),
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(state, 1);
            grid.Children.Add(name);
            grid.Children.Add(state);

            FrameworkElement? action = null;
            if (row.Action == RowAction.ShowFile)
                action = IconButton("", row.ActionTooltip, () => ShellOpen(Path.GetDirectoryName(row.Client.ConfigPath)!));
            else if (row.Action != RowAction.None)
            {
                var button = new Button { Name = "Action", Content = row.ActionLabel, ToolTip = row.ActionTooltip, MinWidth = 90,
                    Padding = new Thickness(8, 2, 8, 2), IsEnabled = !_panel.Downloading };
                button.Click += (s, e) => Run(row);
                action = button;
            }
            if (action != null)
            {
                Grid.SetColumn(action, 2);
                grid.Children.Add(action);
            }
            return grid;
        }

        // async void: a button's handler. The panel's continuations come back on Game Studio's WPF thread (its
        // dispatcher's synchronization context), where the rows are redrawn.
        private async void Run(ClientRow row)
        {
            var progress = new Progress<double>(p =>
            {
                _progress.Visibility = Visibility.Visible;
                if (p * 100 > _progress.Value) _progress.Value = p * 100;
            });
            SetBanner(null, false);
            var running = _panel.RunAsync(row, progress);
            if (!running.IsCompleted) ShowRows(force: true); // a download: the buttons wait for it
            RowOutcome outcome;
            try { outcome = await running; }
            catch (Exception e) { outcome = new RowOutcome(e.Message, true); }
            _progress.Visibility = Visibility.Collapsed;
            _progress.Value = 0;
            SetBanner(outcome.Message, outcome.IsError);
            ShowRows(force: true);
        }

        // ---- shared bits -------------------------------------------------------------------------------------------

        private void SetBanner(string? message, bool error)
        {
            _banner.Text = message ?? "";
            _banner.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
            _banner.Foreground = error ? new SolidColorBrush(Error) : SystemColors.ControlTextBrush;
        }

        /// <summary>A small button is an icon (Segoe MDL2 Assets, in every Windows 10 and 11), with its words on hover.</summary>
        private static Button IconButton(string glyph, string tooltip, Action pressed)
        {
            var button = new Button
            {
                Content = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14 },
                ToolTip = tooltip,
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(4, 0, 0, 0),
            };
            button.Click += (s, e) => pressed();
            return button;
        }

        private static void ShellOpen(string target)
        {
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
            catch (Exception) { /* nothing to open it with */ }
        }

        private static readonly Color Ok = Color.FromRgb(0x66, 0xD9, 0x73);
        private static readonly Color Warning = Color.FromRgb(0xF2, 0xC7, 0x4D);
        private static readonly Color Error = Color.FromRgb(0xFF, 0x73, 0x66);
        private static readonly Color Muted = Color.FromRgb(0xA6, 0xA6, 0xA6);

        private static Color ColorOf(RowTone tone) => tone switch
        {
            RowTone.Ok => Ok,
            RowTone.Warning => Warning,
            RowTone.Error => Error,
            _ => Muted,
        };
    }

    /// <summary>
    /// The window's two choices, for this user: whether execute is allowed and which tool profile Connect writes. A small
    /// JSON file next to the server folder, since Game Studio has no settings a plugin can add to.
    /// </summary>
    internal sealed record StrideSettings(bool AllowExecute = true, string Profile = "standard")
    {
        private static string FilePath => Path.Combine(Path.GetDirectoryName(ServerInstall.Root)!, "stride-settings.json");

        public static StrideSettings Load()
        {
            try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<StrideSettings>(File.ReadAllText(FilePath)) ?? new StrideSettings() : new StrideSettings(); }
            catch (Exception) { return new StrideSettings(); }
        }

        public static void Save(StrideSettings settings)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(settings));
            }
            catch (Exception) { /* not remembered: the choice still holds for this session */ }
        }
    }

    /// <summary>
    /// The AkerMCP entry in Game Studio's main menu, which opens <see cref="StrideConnectWindow"/>. Game Studio has no API
    /// for a plugin's menu: the entry is added to the window's first menu bar, found in its visual tree, once.
    /// </summary>
    internal static class StrideConnectMenu
    {
        internal const string MenuName = "AkerMcpMenu";

        public static void Install(Func<StrideEnginePlugin?> engine, Action start)
        {
            var main = Application.Current?.MainWindow;
            if (main == null) return;
            if (!main.IsLoaded)
            {
                main.Loaded += (s, e) => Install(engine, start);
                return;
            }
            var menu = FirstMenu(main);
            if (menu == null)
            {
                StrideDiag.Log("menu", "no menu bar found in Game Studio's window; the AI clients window has no entry.");
                return;
            }
            if (menu.Items.OfType<MenuItem>().Any(i => i.Name == MenuName)) return;
            var clients = new MenuItem { Header = "AI clients...", ToolTip = "Connect an AI client to Game Studio through the AkerMCP server" };
            clients.Click += (s, e) => StrideConnectWindow.ShowFor(engine, start);
            var root = new MenuItem { Header = "AkerMCP", Name = MenuName };
            root.Items.Add(clients);
            menu.Items.Add(root);
        }

        // Breadth first: the menu bar is the shallowest Menu; the docked panels' own menus sit deeper.
        private static Menu? FirstMenu(DependencyObject root)
        {
            var queue = new System.Collections.Generic.Queue<DependencyObject>();
            queue.Enqueue(root);
            while (queue.Count > 0)
            {
                var node = queue.Dequeue();
                if (node is Menu menu) return menu;
                var count = VisualTreeHelper.GetChildrenCount(node);
                for (int i = 0; i < count; i++) queue.Enqueue(VisualTreeHelper.GetChild(node, i));
            }
            return null;
        }
    }
}
