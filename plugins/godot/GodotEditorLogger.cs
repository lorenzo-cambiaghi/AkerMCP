#if TOOLS && GODOT4_5_OR_GREATER
#nullable enable
using Godot;
using AkerMcp.Shared.Abstraction;
using LogLevel = AkerMcp.Shared.Abstraction.LogLevel;

namespace AkerMcp.GodotAdapter
{
    /// <summary>
    /// The editor's own console, from Godot 4.5 (<c>OS.AddLogger</c>): every print and every engine error of the editor
    /// process reaches get_console_logs, a bare <c>GD.Print</c> in a tool script and "Node not found" included. Before it,
    /// only what the plugin appended itself was there. The running game's console comes through the debugger instead
    /// (<see cref="GodotDebuggerBridge"/>): it is another process, and its lines never pass through this logger.
    /// <para>
    /// Godot calls a logger from whichever thread prints, with its print lock held: this only appends to the buffer (which
    /// locks), and never prints, which would come back here.
    /// </para>
    /// </summary>
    public partial class GodotEditorLogger : Logger
    {
        private static GodotEditorLogger? _installed;

        /// <summary>True while the editor's prints reach the buffer through the logger: code that prints must not also append.</summary>
        public static bool Installed => _installed != null;

        public static void Install()
        {
            if (_installed != null) return;
            _installed = new GodotEditorLogger();
            OS.AddLogger(_installed);
        }

        public static void Uninstall()
        {
            var logger = _installed;
            _installed = null;
            if (logger != null) OS.RemoveLogger(logger);
        }

        public override void _LogMessage(string message, bool error)
        {
            var text = message.TrimEnd('\n', '\r');
            if (text.Length == 0) return;
            GodotMcpPlugin.AppendToConsole(error ? LogLevel.Error : LogLevel.Info, text);
        }

        // errorType: 0 error, 1 warning, 2 script, 3 shader.
        public override void _LogError(string function, string file, int line, string code, string rationale, bool editorNotify,
            int errorType, Godot.Collections.Array<ScriptBacktrace> scriptBacktraces)
        {
            var text = string.IsNullOrEmpty(rationale) ? code : rationale;
            if (!string.IsNullOrEmpty(file)) text += $" ({file}:{line})";
            GodotMcpPlugin.AppendToConsole(errorType == 1 ? LogLevel.Warning : LogLevel.Error, text);
        }
    }
}
#endif
