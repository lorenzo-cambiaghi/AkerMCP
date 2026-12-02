#nullable enable
using System;
using System.Windows.Threading;
using AkerMcp.Client;
using AkerMcp.Shared.Abstraction;
using Stride.Core.Assets.Editor.ViewModel;

namespace AkerMcp.StrideAdapter
{
    /// <summary>
    /// Concrete <see cref="EnginePluginBase"/> for Stride. Owns the named-pipe
    /// server and wires the engine-neutral abstractions to Stride/Game Studio.
    /// Created and started by <see cref="StrideMcpPlugin"/> when a session opens.
    /// </summary>
    public sealed class StrideEnginePlugin : EnginePluginBase
    {
        private readonly SessionViewModel _session;
        private readonly Dispatcher _uiDispatcher;
        private IMainThreadDispatcher? _dispatcher;
        private StrideEditorContext? _editorContext;

        public StrideEnginePlugin(SessionViewModel session, Dispatcher uiDispatcher)
        {
            _session = session;
            _uiDispatcher = uiDispatcher;

            // Wire the scene bridge to this session. ISceneGraph calls (reads and
            // Quantum writes) are marshalled onto the editor thread by the IPC handlers.
            StrideSceneBridge.Session = _session;
            StrideSceneGraph.RootEntitiesProvider = StrideSceneBridge.GetRootEntities;
        }

        protected override ISceneGraph CreateSceneGraph() => new StrideSceneGraph(_session);
        protected override IEngineCapabilities CreateCapabilities() => new StrideCapabilities();
        protected override IMainThreadDispatcher CreateDispatcher() => _dispatcher = new StrideMainThreadDispatcher(_uiDispatcher);

        protected override IEditorContext? CreateEditorContext() => _editorContext = new StrideEditorContext(_session);

        /// <summary>
        /// Stops the pipe server and releases what the base class does not know about: the editor context's hook on
        /// Stride's static GlobalLogger, and the game enter_play started. Nothing could end that game after this (a new
        /// plugin has a controller of its own), so it was left running, an orphan; it is closed as exit_play closes it.
        /// </summary>
        public void Shutdown()
        {
            Stop();
            try { _play?.ExitPlay(); } catch (Exception) { /* the game went meanwhile */ }
            _play = null;
            _editorContext?.Dispose();
            _editorContext = null;
        }

        protected override ICompilationSupport? CreateCompilationSupport() => new StrideCompilationSupport(_session);

        // CreateDispatcher runs before this in the base ctor argument list, so _dispatcher is set.
        protected override ICodeExecutor? CreateCodeExecutor() => new StrideCodeExecutor(_dispatcher!);

        protected override IBuildManager? CreateBuildManager() => new StrideBuildManager(_session, _dispatcher);

        // Real Scene-view capture: read back the editor preview game's back buffer.
        protected override IScreenCapture? CreateScreenCapture() => new StrideScreenCapture();

        protected override ISpriteImporter? CreateSpriteImporter() => new StrideSpriteImporter();
        protected override ISoundImporter? CreateSoundImporter() => new StrideSoundImporter();
        protected override ISceneManager? CreateSceneManager() => new StrideSceneManager();
        protected override IPlayModeController? CreatePlayModeController() => _play = new StridePlayModeController(_session);
        private StridePlayModeController? _play;
        protected override IAssetSearch? CreateAssetSearch() => new StrideAssetSearch(_session);

        protected override void Log(string message)
            => System.Diagnostics.Debug.WriteLine($"[AkerMcp] {message}");

        protected override void LogError(string message)
            => System.Diagnostics.Debug.WriteLine($"[AkerMcp][ERROR] {message}");
    }
}
