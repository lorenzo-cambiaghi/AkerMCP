using System;
using System.Collections.Generic;
using System.Linq;

namespace AkerMcp.Server
{
    /// <summary>
    /// Single source of truth for the engines this AkerMCP server can drive (native C# editors and remote-bridged
    /// engines), the server version that introduced each, and how to start them.
    /// </summary>
    public static class SupportedEngines
    {
        public sealed record EngineSupport(string Name, string Kind, string SinceVersion, string LaunchHint);

        public static IReadOnlyList<EngineSupport> All { get; } = new[]
        {
            new EngineSupport("Unity", "native", "1.0.0", "Open Unity and start the AkerMCP plugin (Window > AkerMcp > Start)."),
            new EngineSupport("Godot", "native", "1.0.0", "Open Godot 4 and enable the AkerMcp plugin in Project Settings > Plugins."),
            new EngineSupport("Stride", "native", "1.0.0", "Open Stride Game Studio with the AkerMCP wrapper running."),
            new EngineSupport("Blender", "remote", "1.8.0", "Start Blender with 'aker-mcp blender --background --name <label> [--blend <file>] [--blender <exe>]' (or connect the addon to 'aker-mcp remote')."),
            new EngineSupport("Unreal", "remote", "1.8.0", "Start 'aker-mcp remote' and connect the Unreal plug (plugs/unreal)."),
            new EngineSupport("three.js", "remote", "1.8.0", "Start three.js with 'aker-mcp three <url> [--project <dir>]'."),
            new EngineSupport("remote", "remote", "1.8.0", "Bridge any custom engine plug over WebSocket with 'aker-mcp remote' (docs/remote.md)."),
        };

        public static IReadOnlyList<string> Names { get; } = All.Select(e => e.Name).ToArray();

        public static EngineSupport? Find(string? query)
        {
            if (string.IsNullOrWhiteSpace(query)) return null;
            var q = query!.Trim();
            foreach (var e in All)
            {
                if (string.Equals(e.Name, q, StringComparison.OrdinalIgnoreCase))
                    return e;
            }
            if (q.IndexOf("blender", StringComparison.OrdinalIgnoreCase) >= 0) return All.First(e => e.Name == "Blender");
            if (q.IndexOf("three", StringComparison.OrdinalIgnoreCase) >= 0) return All.First(e => e.Name == "three.js");
            if (q.IndexOf("unreal", StringComparison.OrdinalIgnoreCase) >= 0) return All.First(e => e.Name == "Unreal");
            if (q.IndexOf("unity", StringComparison.OrdinalIgnoreCase) >= 0) return All.First(e => e.Name == "Unity");
            if (q.IndexOf("godot", StringComparison.OrdinalIgnoreCase) >= 0) return All.First(e => e.Name == "Godot");
            if (q.IndexOf("stride", StringComparison.OrdinalIgnoreCase) >= 0) return All.First(e => e.Name == "Stride");
            return null;
        }

        public static string LauncherHint(string? query) =>
            Find(query)?.LaunchHint
            ?? $"Server v{ServerVersion.Product} supports: {string.Join(", ", Names)}. " +
               "Start an editor plugin, or launch Blender with 'aker-mcp blender --background --name <label>'.";
    }
}
