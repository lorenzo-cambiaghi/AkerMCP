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
        // On the editor's own object, which survives the C# assembly reloads (a static would not): the notice about AI
        // clients on another server version is printed once per editor start, not after every build.
        private const string NoticeShownMeta = "aker_mcp_server_versions_checked";

        private AkerMcpDock? _dock;
#if GODOT4_6_OR_GREATER
        // From 4.6 a plugin's panel is an EditorDock, which the user can move like any other; the bottom panel is its
        // default place. Before, the bottom panel was the only one.
        private EditorDock? _host;
#endif

        public override void _EnterTree()
        {
            SetProcess(true);
            GodotMcpPlugin.Instance.EnableExecuteTool = AkerMcpDock.AllowExecute;
            GodotMcpPlugin.Instance.Start();
#if GODOT4_5_OR_GREATER
            GodotEditorLogger.Install();
#endif
            // The running game, through the editor's debugger: pause, step, its own frame, its console.
            GodotDebuggerBridge.Install(this);

            _dock = new AkerMcpDock();
            _dock.Build(GetPluginVersion());
#if GODOT4_6_OR_GREATER
            _host = new EditorDock { Title = "AkerMCP", LayoutKey = "AkerMCP", DefaultSlot = EditorDock.DockSlot.Bottom };
            _host.AddChild(_dock);
            AddDock(_host);
#else
            AddControlToBottomPanel(_dock, "AkerMCP");
#endif

            var editor = EditorInterface.Singleton;
            if (!editor.HasMeta(NoticeShownMeta))
            {
                editor.SetMeta(NoticeShownMeta, true);
                AkerMcpDock.LogClientsOnOtherServerVersions(GetPluginVersion());
            }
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
            // registered with the editor past it. The dock is freed now, not queued: its buttons hold handlers of this
            // assembly.
#if GODOT4_6_OR_GREATER
            if (_host != null)
            {
                RemoveDock(_host);
                _host.Free();
                _host = null;
            }
#else
            if (_dock != null)
            {
                RemoveControlFromBottomPanel(_dock);
                _dock.Free();
            }
#endif
            _dock = null;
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
