using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AkerMcp.Client;
using AkerMcp.Shared.Abstraction;
using AkerMcp.Shared.Reflection;

namespace AkerMcp.Loopback
{
    /// <summary>
    /// A headless fake engine: the REAL EnginePluginBase pipe server wired to trivial in-memory
    /// capability impls. Lets the whole client/IPC/server stack + the runtime-loop tools be
    /// exercised end-to-end with no Unity/Godot/Stride editor.
    /// </summary>
    public sealed class FakeEnginePlugin : EnginePluginBase
    {
        // Cached so state + recorded input persist across a Stop()/Start() (a simulated reload).
        public readonly FakePlayModeController Play = new FakePlayModeController();
        public readonly FakeInputSimulator Input = new FakeInputSimulator();
        public readonly FakeAgentConsent Consent = new FakeAgentConsent();
        public readonly FakeEditorContext Editor = new FakeEditorContext();
        public readonly FakeCodeExecutor Executor = new FakeCodeExecutor();
        public readonly FakeSoundImporter Sound = new FakeSoundImporter();

        private readonly string _engineName;

        /// <param name="engineName">
        /// Drives the pipe name and the discovery lock file, so a test can start TWO of these and
        /// check WHICH one the server picks — the case where the target used to change by itself.
        /// </param>
        public FakeEnginePlugin(string engineName = "Loopback")
        {
            _engineName = engineName;
            // A project of its own, so two fakes can be told apart by project as well as by engine name.
            Editor.ProjectPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), engineName + "Game");
        }

        protected override ISceneGraph CreateSceneGraph() => new FakeSceneGraph();
        protected override IEngineCapabilities CreateCapabilities() => new FakeCapabilities(_engineName);
        protected override IMainThreadDispatcher CreateDispatcher() => new FakeDispatcher();
        protected override IEditorContext? CreateEditorContext() => Editor;
        protected override ICodeExecutor? CreateCodeExecutor() => Executor;
        public readonly FakeScreenCapture Capture = new FakeScreenCapture();
        protected override IScreenCapture? CreateScreenCapture() => Capture;
        protected override IPlayModeController? CreatePlayModeController() => Play;
        protected override IInputSimulator? CreateInputSimulator() => Input;
        protected override IAgentConsent? CreateAgentConsent() => Consent;
        protected override ISoundImporter? CreateSoundImporter() => Sound;
        protected override IAssetSearch? CreateAssetSearch() => new FakeAssetSearch();
        public readonly FakeAsyncBuild Build = new FakeAsyncBuild();
        protected override IBuildManager? CreateBuildManager() => Build;

        protected override void Log(string message) => Console.Error.WriteLine("[fake] " + message);
        protected override void LogError(string message) => Console.Error.WriteLine("[fake][err] " + message);
    }

    /// <summary>
    /// An engine whose user can revoke the session, so the test can check that a refusal is
    /// honoured by the half of the system that never goes through the engine at all.
    /// </summary>
    public sealed class FakeAgentConsent : IAgentConsent
    {
        public volatile bool Granted = true;
        public volatile bool ReadOnly;
        public string Reason = "the loopback test revoked the session";
        public int Calls;

        public ConsentState GetConsent()
        {
            System.Threading.Interlocked.Increment(ref Calls);
            return new ConsentState { Granted = Granted, ReadOnly = ReadOnly, Reason = Granted ? (ReadOnly ? "read-only for the test" : null) : Reason };
        }
    }

    public sealed class FakeDispatcher : IMainThreadDispatcher
    {
        /// <summary>True while an action runs "on the main thread": a check can tell what was dispatched.</summary>
        [ThreadStatic] public static bool OnMainThread;

        public Task<T> RunOnMainThread<T>(Func<T> action, CancellationToken ct = default)
        {
            OnMainThread = true;
            try { return Task.FromResult(action()); }
            catch (Exception e) { return Task.FromException<T>(e); }
            finally { OnMainThread = false; }
        }

        public Task RunOnMainThread(Action action, CancellationToken ct = default)
        {
            try { action(); return Task.CompletedTask; }
            catch (Exception e) { return Task.FromException(e); }
        }
    }

    public sealed class FakeCapabilities : IEngineCapabilities
    {
        private readonly string _name;

        public FakeCapabilities(string name = "Loopback") => _name = name;

        public string EngineName => _name;
        public string EngineVersion => "1.0-test";
        public bool SupportsHotReload => false;
        public bool SupportsCodeExecution => true;
        public IEnumerable<string> GetRegisteredTypeNames() => Array.Empty<string>();
        public Type? ResolveType(string typeName) => null;
        public void RegisterTypeAlias(string alias, Type type) { }
    }

    public sealed class FakeSceneGraph : ISceneGraph
    {
        public ISceneNode? GetNode(string path) => path == FakeProbeNode.ProbePath ? new FakeProbeNode() : null;
        public IEnumerable<ISceneNode> GetRootNodes() => Array.Empty<ISceneNode>();
        // Like an engine that ignores PropertyFilter (none implements it): the probe matches every other filter.
        public IEnumerable<ISceneNode> Query(QueryFilter filter) => filter.MaxResults > 0 ? new ISceneNode[] { new FakeProbeNode() } : Array.Empty<ISceneNode>();
        public ISceneNode CreateNode(string type, string? name, string? parentPath)
            => throw new NotSupportedException("loopback scene graph is read-only");
        public bool DeleteNode(string path, bool recursive = true) => false;
        public int GetTotalNodeCount() => 0;
    }

    /// <summary>Shaped like UnityEngine.Vector3: public fields, plus a property of its own type (<c>normalized</c>).</summary>
    public struct FakeVector
    {
        public float x, y, z;
        public FakeVector(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
        public FakeVector normalized => this;
    }

    /// <summary>Shaped like System.DateTime: no public fields, only properties, one of its own type (<c>Date</c>).</summary>
    public struct FakeStamp
    {
        public long Ticks => 42;
        public FakeStamp Date => this;
    }

    /// <summary>Two property-only structs that return each other: a cycle no "own type" check sees.</summary>
    public struct FakeLoopA
    {
        public int Id => 7;
        public FakeLoopB Other => new FakeLoopB();
    }

    public struct FakeLoopB
    {
        public FakeLoopA Other => new FakeLoopA();
    }

    public enum FakeMode { Off, SolidColor }

    /// <summary>
    /// One node carrying the three value shapes an engine hands out as they are and that broke the wire: a vector whose
    /// property returns its own type, a property-only struct that does the same, and an enum.
    /// </summary>
    /// <summary>What set_property writes on the probe: plain fields, reached by the resolver the Unity node uses.</summary>
    public sealed class FakeProbeState
    {
        public FakeVector Position;
        public FakeMode Mode;
        public float Scale;
        public FakeAsset? Asset;
    }

    /// <summary>A reference type with a parameterless constructor, as many engine objects have.</summary>
    public sealed class FakeAsset
    {
        public string Name = "";
        public float Roughness = 0.5f;
    }

    /// <summary>Three assets, shaped like an engine's asset database: two materials and a scene.</summary>
    public sealed class FakeAssetSearch : IAssetSearch
    {
        private static readonly (AssetInfo info, FakeAsset asset)[] All =
        {
            (new AssetInfo { Path = "Assets/Materials/Red.mat", Name = "Red", TypeName = "Material" }, new FakeAsset { Name = "Red", Roughness = 0.2f }),
            (new AssetInfo { Path = "Assets/Materials/Blue.mat", Name = "Blue", TypeName = "Material" }, new FakeAsset { Name = "Blue" }),
            (new AssetInfo { Path = "Assets/Scenes/Main.unity", Name = "Main", TypeName = "SceneAsset" }, new FakeAsset { Name = "Main" }),
        };

        public IReadOnlyList<AssetInfo> Search(string query, string? typeFilter, int maxResults) =>
            All.Select(a => a.info)
               .Where(a => (query.Length == 0 || a.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                           && (typeFilter == null || a.TypeName == typeFilter))
               .Take(maxResults).ToList();

        // Blue comes as a view (a name → value map), as a Unity material does: inspect lists its entries.
        public object? LoadAsset(string assetPath) => assetPath == "Assets/Materials/Blue.mat"
            ? new Dictionary<string, object?> { ["shader"] = "Standard", ["_Glossiness"] = 0.25f }
            : All.FirstOrDefault(a => a.info.Path == assetPath).asset;
    }

    public sealed class FakeProbeNode : ISceneNode
    {
        public const string ProbePath = "/Probe";

        /// <summary>
        /// Static: the scene graph hands out a new node per lookup. The node's UnderlyingObject is the node itself, which
        /// has none of these members — as a Unity GameObject has no "position" — so the client cannot tell the member's
        /// type and passes the value's JSON text on.
        /// </summary>
        public static readonly FakeProbeState State = new FakeProbeState();

        public string Name => "Probe";
        public string Path => ProbePath;
        public string TypeName => "Probe";
        public ISceneNode? Parent => null;
        public IEnumerable<ISceneNode> Children => Array.Empty<ISceneNode>();
        public object UnderlyingObject => this;

        public object? GetProperty(string propertyPath) => propertyPath switch
        {
            "position" => new FakeVector(1, 2, 3),
            "mode" => FakeMode.SolidColor,
            "stamp" => new FakeStamp(),
            "loop" => new FakeLoopA(),
            _ => throw new KeyNotFoundException(propertyPath),
        };

        public void SetProperty(string propertyPath, object? value) => new PropertyPathResolver().Set(State, propertyPath, value);
        public object? CallMethod(string methodName, object?[]? args) => throw new NotSupportedException();
        public IEnumerable<ComponentInfo> GetComponents() => Array.Empty<ComponentInfo>();

        public IEnumerable<PropertyDescriptor> GetProperties()
        {
            yield return new PropertyDescriptor { Name = "name", TypeName = "string", CanRead = true, Value = Name };
            yield return new PropertyDescriptor { Name = "position", TypeName = "FakeVector", CanRead = true, Value = GetProperty("position") };
            yield return new PropertyDescriptor { Name = "mode", TypeName = "FakeMode", CanRead = true, Value = GetProperty("mode") };
            yield return new PropertyDescriptor { Name = "stamp", TypeName = "FakeStamp", CanRead = true, Value = GetProperty("stamp") };
        }

        public IEnumerable<MethodDescriptor> GetMethods() => Array.Empty<MethodDescriptor>();
    }

    public sealed class FakeEditorContext : IEditorContext
    {
        public bool IsEditorMode => true;
        public string? SelectedPath;
        public string? GetSelectedObjectPath() => SelectedPath;
        public void SetSelection(string objectPath) { }
        public string? GetCurrentScenePath() => "loopback://scene";
        public void OpenScene(string path) { }
        public void SaveScene() { }
        public string ProjectPath = System.IO.Path.GetTempPath();
        public string GetProjectPath() => ProjectPath;
        // The console buffer, newest last, filled by a test. Like the real plugins, GetRecentLogs hands out a copy of the tail.
        public readonly List<LogEntry> Logs = new List<LogEntry>();
        public IEnumerable<LogEntry> GetRecentLogs(int count = 50) => Logs.Skip(Math.Max(0, Logs.Count - count)).ToList();
        public void Log(string message, LogLevel level = LogLevel.Info) { }
    }

    // execute always "returns" the numeric string "1" — enough to drive sample_state/assert_state. DelayMs stands for a
    // script that takes a while, so a test can check who gives up waiting first.
    public sealed class FakeCodeExecutor : ICodeExecutor
    {
        public int DelayMs;
        // What every expression evaluates to, and every script the server sent, newest last.
        public string Value = "1";
        public readonly List<string> Scripts = new List<string>();

        public async Task<CodeExecutionResult> Execute(string code, int timeoutMs = 5000, CancellationToken ct = default)
        {
            lock (Scripts) Scripts.Add(code);
            if (DelayMs > 0) await Task.Delay(DelayMs, ct);
            // A batch of probes answers one value per probe, joined the way the server reads them back.
            var batch = System.Text.RegularExpressions.Regex.Match(code, @"new string\[(\d+)\]");
            var value = batch.Success
                ? string.Join("\u001e", Enumerable.Repeat(Value, int.Parse(batch.Groups[1].Value)))
                : Value;
            return new CodeExecutionResult { Success = true, ReturnValue = value, ElapsedMs = DelayMs };
        }
    }

    public sealed class FakePlayModeController : IPlayModeController
    {
        private bool _playing, _paused;
        private double _time;
        private long _frames;

        // An engine with no play mode (Stride), and one that stays in edit mode (Unity with compile errors).
        public bool Unsupported, WontStart;

        public PlayState GetState() => Unsupported ? new PlayState { Supported = false, Note = "no play mode" } : Snap();
        public PlayState EnterPlay()
        {
            if (Unsupported) return new PlayState { Supported = false, Error = "no play mode here" };
            if (WontStart) return Snap();
            _playing = true; _paused = false; _time = 0.016; _frames = 1; return Snap(); }
        public PlayState ExitPlay() { _playing = false; _paused = false; _time = 0; _frames = 0; return Snap(); }
        public PlayState SetPaused(bool paused) { _paused = paused; return Snap(); }
        public PlayState Step(int frames) { var n = Math.Max(1, frames); _time += 0.016 * n; _frames += n; return Snap(); }

        // Advance a frame per read while playing, so two get_play_state reads show a live loop.
        private PlayState Snap()
        {
            if (_playing && !_paused) _frames++;
            return new PlayState { IsPlaying = _playing, IsPaused = _paused, Time = _time, FrameCount = _frames, Fps = 60 };
        }
    }

    // Keeps what the server handed over, so a test can read the WAV a tool actually rendered.
    public sealed class FakeSoundImporter : ISoundImporter
    {
        public SoundImportRequest? Last;

        public SoundImportResult ImportSound(SoundImportRequest request)
        {
            Last = request;
            return new SoundImportResult { AssetPath = $"res://{request.Name}.wav", Message = "imported" };
        }
    }

    public sealed class FakeInputSimulator : IInputSimulator
    {
        public readonly List<InputEvent> Received = new List<InputEvent>();

        public InputResult SendInput(IReadOnlyList<InputEvent> events)
        {
            Received.AddRange(events);
            return new InputResult { Supported = true, Success = true, Dispatched = events.Count };
        }
    }

    // Returns a real 16x16 PNG (built with ImageSharp, the same lib the server decodes with)
    // so the server's ImageProcessor.NormalizeToJpeg can decode + re-encode it.
    /// <summary>A build that runs until it is cancelled, as a long export would: where it ran, and whether it was told to stop.</summary>
    public sealed class FakeAsyncBuild : IBuildManager, IAsyncBuildManager
    {
        public TaskCompletionSource<bool> Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool StartedOnMainThread;
        public volatile bool Cancelled;

        public async Task<BuildResult> BuildAsync(BuildRequest request, CancellationToken ct)
        {
            StartedOnMainThread = FakeDispatcher.OnMainThread;
            Started.TrySetResult(true);
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { Cancelled = true; throw; }
            return new BuildResult { Success = true };
        }

        public BuildResult Build(BuildRequest request) => new BuildResult { Success = false, Error = "the synchronous path was taken" };
        public IReadOnlyList<PlatformInfo> GetPlatforms() => new[] { new PlatformInfo { Name = "Windows", IsSupported = true } };
        public BuildSettingsResult GetPlatformSettings(string platform) => new BuildSettingsResult { Success = true, Platform = platform };
        public BuildSettingsResult SetPlatformSettings(string platform, IDictionary<string, string> values) => new BuildSettingsResult { Success = false, Platform = platform };
        public PlatformSwitchResult SwitchPlatform(string platform) => new PlatformSwitchResult { Success = false };
    }

    /// <summary>
    /// A game in a process of its own, as Godot's: its pause and step answer only through the editor's main thread, so
    /// the synchronous path (dispatched there) is the wrong one. Records where each call ran.
    /// </summary>
    public sealed class FakeAsyncPlay : IPlayModeController, IAsyncPlayModeController
    {
        public readonly List<string> Calls = new List<string>();
        private long _frames;

        public Task<PlayState> SetPausedAsync(bool paused, CancellationToken ct)
        {
            lock (Calls) Calls.Add($"pause {paused} async{(FakeDispatcher.OnMainThread ? " ON THE MAIN THREAD" : "")}");
            return Task.FromResult(new PlayState { IsPlaying = true, IsPaused = paused, FrameCount = _frames });
        }

        public async Task<PlayState> StepAsync(int frames, CancellationToken ct)
        {
            lock (Calls) Calls.Add($"step {frames} async{(FakeDispatcher.OnMainThread ? " ON THE MAIN THREAD" : "")}");
            await Task.Yield();
            _frames += frames;
            return new PlayState { IsPlaying = true, IsPaused = true, FrameCount = _frames };
        }

        public PlayState GetState() => new PlayState { IsPlaying = true, FrameCount = _frames };
        public PlayState EnterPlay() => GetState();
        public PlayState ExitPlay() => new PlayState();
        public PlayState SetPaused(bool paused) { lock (Calls) Calls.Add("pause sync"); return new PlayState { Error = "the synchronous path was taken" }; }
        public PlayState Step(int frames) { lock (Calls) Calls.Add("step sync"); return new PlayState { Error = "the synchronous path was taken" }; }
    }

    /// <summary>The game view captured by the game's process (asynchronously), the scene view by the editor (on its main thread).</summary>
    public sealed class FakeAsyncCapture : IScreenCapture, IAsyncScreenCapture
    {
        public readonly List<string> Calls = new List<string>();
        public static readonly byte[] GamePng = { 0x89, (byte)'P', (byte)'N', (byte)'G', 1 };
        public static readonly byte[] ScenePng = { 0x89, (byte)'P', (byte)'N', (byte)'G', 2 };

        public async Task<(byte[] bytes, string contentType)?> CaptureViewAsync(string viewType, CancellationToken ct)
        {
            lock (Calls) Calls.Add($"{viewType} async{(FakeDispatcher.OnMainThread ? " ON THE MAIN THREAD" : "")}");
            await Task.Yield();
            return viewType == "game" ? (GamePng, "image/png") : null;
        }

        public (byte[] bytes, string contentType)? CaptureView(string viewType)
        {
            lock (Calls) Calls.Add($"{viewType} sync{(FakeDispatcher.OnMainThread ? "" : " OFF THE MAIN THREAD")}");
            return (viewType == "game" ? new byte[] { 0 } : ScenePng, "image/png");
        }
    }

    public sealed class FakeScreenCapture : IScreenCapture, IViewFraming
    {
        private static readonly byte[] Png = MakePng();

        /// <summary>What happened, in order: "frame /Path", "capture scene (framed)", "put back".</summary>
        public readonly List<string> Events = new List<string>();
        public bool NoSceneView;
        private bool _framed;

        public (byte[] bytes, string contentType)? CaptureView(string viewType)
        {
            lock (Events) Events.Add($"capture {viewType}{(_framed ? " (framed)" : "")}");
            return (Png, "image/png");
        }

        public IDisposable FrameInSceneView(ISceneNode node)
        {
            if (NoSceneView) throw new InvalidOperationException("No Scene view is open to frame it in.");
            lock (Events) Events.Add("frame " + node.Path);
            _framed = true;
            return new PutBack(this);
        }

        private sealed class PutBack : IDisposable
        {
            private readonly FakeScreenCapture _owner;
            public PutBack(FakeScreenCapture owner) => _owner = owner;
            public void Dispose() { _owner._framed = false; lock (_owner.Events) _owner.Events.Add("put back"); }
        }

        private static byte[] MakePng()
        {
            using var img = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(
                16, 16, new SixLabors.ImageSharp.PixelFormats.Rgba32(200, 60, 60, 255));
            using var ms = new System.IO.MemoryStream();
            img.Save(ms, new SixLabors.ImageSharp.Formats.Png.PngEncoder());
            return ms.ToArray();
        }
    }
}
