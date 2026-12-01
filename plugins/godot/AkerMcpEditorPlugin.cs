#if TOOLS
#nullable enable
using Godot;

namespace AkerMcp.GodotAdapter
{
    /// <summary>
    /// Editor-only entry point. Godot instantiates this when the plugin is
    /// enabled. It owns the AkerMcp lifecycle and, crucially, pumps the
    /// main-thread dispatcher queue every editor frame from <see cref="_Process"/>
    /// (Godot's scene tree may only be touched from the main thread).
    /// </summary>
    [Tool]
    public partial class AkerMcpEditorPlugin : EditorPlugin
    {
        public override void _EnterTree()
        {
            SetProcess(true);
            GodotMcpPlugin.Instance.Start();
#if GODOT4_5_OR_GREATER
            GodotEditorLogger.Install();
#endif
            // The running game, through the editor's debugger: pause, step, its own frame, its console.
            GodotDebuggerBridge.Install(this);
            GD.Print("[AkerMcp] Editor plugin enabled.");
        }

        public override void _Process(double delta)
        {
            // Drain queued main-thread actions (scene ops, screenshot, code exec).
            GodotMcpPlugin.Instance.Tick();
        }

        public override void _ExitTree()
        {
            // Called on disable and before every C# assembly reload (rebuild): nothing of this assembly may stay
            // registered with the editor past it.
            GodotDebuggerBridge.Uninstall(this);
#if GODOT4_5_OR_GREATER
            GodotEditorLogger.Uninstall();
#endif
            GodotMcpPlugin.Instance.Stop();
            GD.Print("[AkerMcp] Editor plugin disabled.");
        }
    }
}
#endif
