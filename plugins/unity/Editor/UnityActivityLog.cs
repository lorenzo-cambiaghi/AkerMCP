#nullable enable

using System.Collections.Generic;
using System.Text.Json;
using AkerMcp.Client;
using UnityEditor;

namespace AkerMcp.Unity
{
    /// <summary>
    /// The activity log Window > AkerMcp shows, kept outside the plugin: Unity builds a new plugin on every Stop/Start and
    /// every recompile, and an `enter_play` reloads the code too, so a log held by the plugin emptied exactly while a
    /// playtest was running. It is written to SessionState just before a domain reload and read back after it.
    /// </summary>
    [InitializeOnLoad]
    public static class UnityActivityLog
    {
        private const string SessionKey = "AkerMcp.ActivityLog";

        public static readonly ToolActivityLog Shared = new ToolActivityLog();

        static UnityActivityLog()
        {
            Load(Shared, SessionState.GetString(SessionKey, ""));
            SessionState.EraseString(SessionKey);
            AssemblyReloadEvents.beforeAssemblyReload += () => SessionState.SetString(SessionKey, Save(Shared));
        }

        /// <summary>The entries as text, for SessionState.</summary>
        public static string Save(ToolActivityLog log) => JsonSerializer.Serialize(log.Snapshot());

        /// <summary>Puts saved entries back into a log; text of an older shape is ignored.</summary>
        public static void Load(ToolActivityLog log, string json)
        {
            if (string.IsNullOrEmpty(json)) return;
            try
            {
                var saved = JsonSerializer.Deserialize<List<ToolActivity>>(json);
                if (saved != null) log.Restore(saved);
            }
            catch (JsonException) { /* an older shape: start empty */ }
        }
    }
}
