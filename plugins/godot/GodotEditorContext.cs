#if TOOLS
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using AkerMcp.Shared.Abstraction;
using LogLevel = AkerMcp.Shared.Abstraction.LogLevel;
using LogEntry = AkerMcp.Shared.Abstraction.LogEntry;

namespace AkerMcp.GodotAdapter
{
    /// <summary>
    /// Editor integration: selection, scene I/O, project path and a log buffer.
    /// The buffer holds the running game's console (through the debugger, <see cref="GodotDebuggerBridge"/>) and, from
    /// Godot 4.5, the editor's own (<see cref="GodotEditorLogger"/>, <c>OS.AddLogger</c>). On 4.4, which has no such hook,
    /// the editor's side is only what the plugin appends: its own output and <c>Log()</c> calls from `execute` scripts.
    /// </summary>
    public class GodotEditorContext : IEditorContext
    {
        private readonly List<LogEntry> _logBuffer = new();
        // Godot appends on its main thread, get_console_logs reads on the pipe thread: both go through this lock.
        private readonly object _logLock = new();
        private const int MaxLogEntries = 200;

        public bool IsEditorMode => Engine.IsEditorHint();

        public string? GetSelectedObjectPath()
        {
            var nodes = EditorInterface.Singleton.GetSelection().GetSelectedNodes();
            return nodes.Count == 0 ? null : new GodotSceneNode(nodes[0]).Path;
        }

        public void SetSelection(string objectPath)
        {
            var node = new GodotSceneGraph().GetNode(objectPath);
            if (node?.UnderlyingObject is Node n)
            {
                var selection = EditorInterface.Singleton.GetSelection();
                selection.Clear();
                selection.AddNode(n);
            }
        }

        public string? GetCurrentScenePath()
        {
            var path = EditorInterface.Singleton.GetEditedSceneRoot()?.SceneFilePath;
            return string.IsNullOrEmpty(path) ? null : path;
        }

        public void OpenScene(string path) => EditorInterface.Singleton.OpenSceneFromPath(path);

        public void SaveScene() => EditorInterface.Singleton.SaveScene();

        public string GetProjectPath() => ProjectSettings.GlobalizePath("res://");

        public IEnumerable<LogEntry> GetRecentLogs(int count = 50)
        {
            // A copy, not a lazy view: the pipe thread enumerates it while the editor may still be appending.
            lock (_logLock) return _logBuffer.Skip(Math.Max(0, _logBuffer.Count - count)).ToList();
        }

        public void Log(string message, LogLevel level = LogLevel.Info)
        {
            switch (level)
            {
                case LogLevel.Warning: GD.PushWarning(message); break;
                case LogLevel.Error: GD.PushError(message); break;
                default: GD.Print($"[AkerMcp] {message}"); break;
            }
            GodotMcpPlugin.AppendPrinted(level, message);
        }

        public void Append(LogLevel level, string message)
        {
            lock (_logLock)
            {
                _logBuffer.Add(new LogEntry { Timestamp = DateTime.Now, Level = level, Message = message });
                if (_logBuffer.Count > MaxLogEntries) _logBuffer.RemoveAt(0);
            }
        }
    }
}
#endif
