using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AkerMcp.Shared.Setup
{
    /// <summary>How a client row reads at a glance: a colour for each editor to draw in its own theme.</summary>
    public enum RowTone { Ok, Warning, Error, Muted }

    /// <summary>The one button a client row offers. ShowFile opens the folder of a config file that cannot be read.</summary>
    public enum RowAction { None, Connect, Update, Apply, Disconnect, Replace, Repair, ShowFile }

    /// <summary>One AI client as a Connect panel shows it: what it reads, and what its button does.</summary>
    public sealed class ClientRow
    {
        public AiClientDefinition Client { get; }
        public ClientConfigStatus Status { get; }
        public AiConnection Connection { get; }
        public string Text { get; }
        public RowTone Tone { get; }
        public string Tooltip { get; }
        public RowAction Action { get; }
        public string ActionLabel { get; }
        public string ActionTooltip { get; }

        internal ClientRow(AiClientDefinition client, ClientConfigStatus status, AiConnection connection, string text, RowTone tone,
            string tooltip, RowAction action, string actionLabel, string actionTooltip)
        {
            Client = client;
            Status = status;
            Connection = connection;
            Text = text;
            Tone = tone;
            Tooltip = tooltip;
            Action = action;
            ActionLabel = actionLabel;
            ActionTooltip = actionTooltip;
        }

        /// <summary>Everything the row shows, in one string: a panel redraws a row only when this changes.</summary>
        public string Shown => $"{Client.Id}|{Text}|{Tone}|{Tooltip}|{Action}|{ActionLabel}|{ActionTooltip}";
    }

    /// <summary>What a button press did: a line for the panel's banner, and whether it is an error.</summary>
    public sealed class RowOutcome
    {
        public string? Message { get; }
        public bool IsError { get; }

        public RowOutcome(string? message, bool isError)
        {
            Message = message;
            IsError = isError;
        }
    }

    /// <summary>
    /// The Connect panel of an editor plugin, without its widgets: which AI clients there are, how each is connected,
    /// what its button does, and doing it. Unity's window, Godot's dock and Game Studio's window draw it; each draws in its
    /// own toolkit, and none decides on its own what a row says or what Connect does.
    /// <para>
    /// Connect needs nothing installed: it downloads the server of the plugin's version from the GitHub release into the
    /// per-user folder (<see cref="ServerInstall"/>) and points the client's config at it, with a backup of the file.
    /// </para>
    /// </summary>
    public sealed class ConnectPanel
    {
        private readonly Func<string> _profile;
        private readonly Func<IReadOnlyList<AiClientDefinition>> _clients;
        private readonly DownloadFile _download;
        private string _signature = "";
        private int _downloading;

        /// <param name="pluginVersion">The plugin's version: the server version Connect installs and Update points at.</param>
        /// <param name="profile">The tool profile Connect, Update and Apply write (standard, core, full), read when asked.</param>
        /// <param name="clients">The clients; the catalog when null (a check passes its own).</param>
        /// <param name="download">How the server's zip is fetched; HTTP when null (an engine whose HTTP cannot reach GitHub passes its own).</param>
        public ConnectPanel(string pluginVersion, Func<string> profile, Func<IReadOnlyList<AiClientDefinition>>? clients = null,
            DownloadFile? download = null)
        {
            PluginVersion = pluginVersion;
            _profile = profile;
            _clients = clients ?? (() => AiClientCatalog.All);
            _download = download ?? ServerInstall.HttpDownload;
            Rows = Array.Empty<ClientRow>();
        }

        public string PluginVersion { get; }
        public IReadOnlyList<ClientRow> Rows { get; private set; }
        public bool Downloading => Volatile.Read(ref _downloading) != 0;

        /// <summary>The installed clients and the configured ones; all of them with <paramref name="all"/>.</summary>
        public IReadOnlyList<ClientRow> Visible(bool all) =>
            all ? Rows : Rows.Where(r => r.Client.IsInstalled || r.Connection.Kind != ConnectionKind.NotConfigured).ToList();

        /// <summary>Reads every client's config again.</summary>
        public void Rescan()
        {
            var clients = _clients();
            _signature = Signature(clients);
            Rows = clients.Select(c =>
            {
                var status = McpConfigPatcher.Inspect(c);
                return Describe(c, status, AiConnection.Classify(status));
            }).ToList();
        }

        /// <summary>
        /// Reads the configs again only when a file appeared, went, or was written since (a stat each, no parsing), or the
        /// profile changed.
        /// </summary>
        public bool RescanIfChanged()
        {
            if (Signature(_clients()) == _signature) return false;
            Rescan();
            return true;
        }

        /// <summary>
        /// What the row's button does. Connect, Update, Repair and Replace install the server first if it is missing
        /// (reporting its download to <paramref name="progress"/>); one download at a time.
        /// </summary>
        public async Task<RowOutcome> RunAsync(ClientRow row, IProgress<double>? progress = null, CancellationToken cancellation = default)
        {
            var profile = _profile();
            switch (row.Action)
            {
                case RowAction.None:
                case RowAction.ShowFile:
                    return new RowOutcome(null, false);
                case RowAction.Disconnect:
                    return Done(McpConfigPatcher.Remove(row.Client));
                // A new profile for an npx or global-tool entry keeps the launcher it has: Apply is not a way to switch
                // to the installed server (Replace would be, and it is not offered for these).
                case RowAction.Apply when row.Connection.Kind == ConnectionKind.Npx:
                    return Done(McpConfigPatcher.Configure(row.Client, McpServerLaunchSpec.NpxLatest(profile)));
                case RowAction.Apply when row.Connection.Kind == ConnectionKind.DotnetTool:
                    return Done(McpConfigPatcher.Configure(row.Client, McpServerLaunchSpec.DotnetTool(profile)));
            }

            if (ServerInstall.RuntimeId == null)
                return new RowOutcome("There is no prebuilt AkerMCP server for this computer: build it from source (see the Setup guide).", true);

            if (!ServerInstall.IsInstalled(PluginVersion))
            {
                if (Interlocked.CompareExchange(ref _downloading, 1, 0) != 0)
                    return new RowOutcome($"The AkerMCP server {PluginVersion} is already being downloaded: wait for it.", true);
                try
                {
                    await ServerInstall.EnsureAsync(PluginVersion, _download, progress, cancellation).ConfigureAwait(true);
                }
                catch (Exception e) when (!(e is OperationCanceledException))
                {
                    return new RowOutcome($"Could not download the AkerMCP server {PluginVersion}: {e.GetBaseException().Message}\n" +
                        $"Check the connection and try again, or download {ServerInstall.AssetName(ServerInstall.RuntimeId)} from the " +
                        "Releases page and run 'AkerMcp.Server setup' from the unpacked folder.", true);
                }
                finally
                {
                    Volatile.Write(ref _downloading, 0);
                }
            }
            return Done(McpConfigPatcher.Configure(row.Client, McpServerLaunchSpec.Executable(ServerInstall.ExecutablePath(PluginVersion), profile)));
        }

        private RowOutcome Done(ConfigPatchResult result)
        {
            Rescan();
            return new RowOutcome(result.Message, !result.Success);
        }

        /// <summary>
        /// Every AI client whose config starts a server of another version than <paramref name="pluginVersion"/>, as a
        /// line for the editor's console: what a plugin says once after it was updated. Never changes a file.
        /// </summary>
        public static IReadOnlyList<string> ClientsOnOtherVersions(string pluginVersion, string whereToUpdate)
        {
            var lines = new List<string>();
            foreach (var client in AiClientCatalog.All)
            {
                if (!client.IsInstalled) continue;
                var connection = AiConnection.Classify(McpConfigPatcher.Inspect(client));
                if (connection.Kind == ConnectionKind.Installed && !connection.RunsVersion(pluginVersion))
                    lines.Add($"{client.DisplayName} still starts the AkerMCP server {connection.ServerVersion}; this plugin is {pluginVersion}. " +
                              $"{whereToUpdate} and click Update next to it.");
            }
            return lines;
        }

        private ClientRow Describe(AiClientDefinition client, ClientConfigStatus status, AiConnection c)
        {
            var projects = status.ProjectEntries;
            var projectNote = projects.Count == 0
                ? ""
                : $"\n{projects.Count} project(s) have their own entry, which wins inside them:\n" + string.Join("\n", projects.Take(5));
            var profileNote = c.Profile != "standard" ? $" ({c.Profile})" : "";

            string text, tooltip;
            RowTone tone;
            switch (c.Kind)
            {
                case ConnectionKind.NotConfigured:
                    text = projects.Count > 0 ? $"Set per project ({projects.Count})" : "Not connected";
                    tone = RowTone.Muted;
                    tooltip = "Connect writes the 'game-engine' entry in " + client.ConfigPath + projectNote;
                    break;
                case ConnectionKind.Installed when c.RunsVersion(PluginVersion):
                    text = "Connected" + profileNote;
                    tone = RowTone.Ok;
                    tooltip = $"Starts the AkerMCP server {c.ServerVersion}, profile {c.Profile}." + projectNote;
                    break;
                case ConnectionKind.Installed:
                    text = $"Uses server {c.ServerVersion}";
                    tone = RowTone.Warning;
                    tooltip = $"This plugin is {PluginVersion}. Update points {client.DisplayName} at server {PluginVersion}." + projectNote;
                    break;
                // What `npx -y aker-mcp@latest setup` and `aker-mcp setup` write, as the README tells people to: connected,
                // not "your own setup" — a reader who followed the README must not be offered to replace it.
                case ConnectionKind.Npx:
                    text = "Connected (npx)" + profileNote;
                    tone = RowTone.Ok;
                    tooltip = $"Starts npx aker-mcp@latest, which follows new releases by itself; profile {c.Profile}." + projectNote;
                    break;
                case ConnectionKind.DotnetTool:
                    text = "Connected (dotnet tool)" + profileNote;
                    tone = RowTone.Ok;
                    tooltip = $"Starts the .NET global tool aker-mcp (update it with: dotnet tool update -g AkerMcp.Server); profile {c.Profile}." + projectNote;
                    break;
                case ConnectionKind.Broken:
                case ConnectionKind.Unreadable:
                    text = "Cannot start";
                    tone = RowTone.Error;
                    tooltip = c.Summary + projectNote;
                    break;
                default:
                    text = "Your own setup";
                    tone = RowTone.Muted;
                    tooltip = c.Summary + $" (profile {c.Profile})." + projectNote;
                    break;
            }

            var action = ActionFor(c);
            var (label, hint) = Label(action);
            return new ClientRow(client, status, c, text, tone, tooltip, action, label, hint);
        }

        private RowAction ActionFor(AiConnection c)
        {
            switch (c.Kind)
            {
                case ConnectionKind.NotConfigured: return RowAction.Connect;
                case ConnectionKind.Unreadable: return RowAction.ShowFile;
                case ConnectionKind.Broken: return RowAction.Repair;
                case ConnectionKind.Installed:
                    if (!c.RunsVersion(PluginVersion)) return RowAction.Update;
                    return c.Profile != _profile() ? RowAction.Apply : RowAction.Disconnect;
                case ConnectionKind.Npx:
                case ConnectionKind.DotnetTool:
                    return c.Profile != _profile() ? RowAction.Apply : RowAction.Disconnect;
                default: return RowAction.Replace;
            }
        }

        private (string label, string tooltip) Label(RowAction action)
        {
            switch (action)
            {
                case RowAction.Connect: return ("Connect", $"Install the AkerMCP server {PluginVersion} if needed and add it to this client. The file is backed up first.");
                case RowAction.Update: return ("Update", $"Point this client at the AkerMCP server {PluginVersion}, the version of this plugin.");
                case RowAction.Apply: return ("Apply", $"Switch this client to the '{_profile()}' tool profile.");
                case RowAction.Disconnect: return ("Disconnect", "Remove the 'game-engine' entry from this client. Its other servers are left alone.");
                case RowAction.Repair: return ("Repair", $"Point this client at the AkerMCP server {PluginVersion}, which this plugin installs.");
                case RowAction.Replace: return ("Replace", $"Replace your own entry with the AkerMCP server {PluginVersion} that this plugin manages. The file is backed up first.");
                case RowAction.ShowFile: return ("Show file", "Open the folder of the file, to fix it by hand.");
                default: return ("", "");
            }
        }

        /// <summary>
        /// What the rows depend on that can change under them: each config's timestamp, and the profile. A profile changed
        /// in the editor's settings left every row offering what it offered before (Disconnect where Apply was due) until
        /// a config file happened to change.
        /// </summary>
        private string Signature(IEnumerable<AiClientDefinition> clients)
        {
            var sb = new StringBuilder(_profile()).Append('#');
            foreach (var c in clients)
            {
                try { sb.Append(File.Exists(c.ConfigPath) ? File.GetLastWriteTimeUtc(c.ConfigPath).Ticks.ToString() : "-"); }
                catch (Exception) { sb.Append('?'); }
                sb.Append('|');
            }
            return sb.ToString();
        }
    }
}
