using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AkerMcp.Client;
using AkerMcp.Shared.Abstraction;

namespace AkerMcp.Server.Remote
{
    /// <summary>
    /// The engine a plug is, to everything above it: an <see cref="EnginePluginBase"/> like Unity's, discovered by the
    /// server on its pipe, whose scene, execute, capture, play and input are calls to the plug over its session. The
    /// server, the IPC protocol and the tools that live in the server (create_sprite's rasterizer, playtest, the window
    /// tools) work unchanged; only the engine is elsewhere.
    /// </summary>
    /// <summary>
    /// What the bridge does itself instead of asking the plug: `aker-mcp three` drives the browser over the DevTools
    /// protocol, whose screenshots include the page's HTML and whose input events are the browser's own, trusted ones.
    /// </summary>
    public sealed class RemoteOverrides
    {
        public IScreenCapture? Capture { get; set; }
        public IInputSimulator? Input { get; set; }
        /// <summary>Lets go of keys and buttons the override holds down: called on exit_play, as the OS path does.</summary>
        public Action? ReleaseInput { get; set; }

        /// <summary>
        /// When <see cref="ProjectFixed"/>: the project the bridge's own command line named (or none), in place of what
        /// the plug's hello says. `aker-mcp three` knows the app's folder; the page, which anyone with the token can
        /// write, does not choose where files go.
        /// </summary>
        public string? Project { get; set; }
        public bool ProjectFixed { get; set; }
        /// <summary>Optional explicit instance label (e.g. `aker-mcp blender --name tile-kit`).</summary>
        public string? InstanceName { get; set; }
        /// <summary>Assets subfolder override when <see cref="ProjectFixed"/> is true (null leaves hello.Assets as is).</summary>
        public string? Assets { get; set; }
    }

    public sealed class RemoteEnginePlugin : EnginePluginBase
    {
        private readonly RemoteSession _session;
        private readonly RemoteHello _hello;
        private readonly RemoteEditorContext _editor;
        private readonly RemoteOverrides? _overrides;

        public RemoteEnginePlugin(RemoteSession session, RemoteHello hello, RemoteOverrides? overrides = null)
        {
            _session = session;
            _hello = hello;
            _overrides = overrides;
            _editor = new RemoteEditorContext(session, hello);
        }

        protected override ISceneGraph CreateSceneGraph() => new RemoteSceneGraph(_session);
        protected override IEngineCapabilities CreateCapabilities() => new RemoteCapabilities(_hello);
        protected override IMainThreadDispatcher CreateDispatcher() => new RemoteDispatcher();
        protected override IEditorContext? CreateEditorContext() => _editor;
        // An engine without a scripting language (a C++ one) may still evaluate probes: "evaluate" alone.
        protected override ICodeExecutor? CreateCodeExecutor() =>
            _hello.HasProbes ? new RemoteCodeExecutor(_session, _hello) : null;
        protected override IScreenCapture? CreateScreenCapture() =>
            _overrides?.Capture ?? (!_hello.Has("capture") ? null
                : _hello.Has("capture_options") ? new RemoteOptionsScreenCapture(_session) : new RemoteScreenCapture(_session));
        protected override IPlayModeController? CreatePlayModeController() =>
            _hello.Has("play") ? new RemotePlayModeController(_session, _overrides?.ReleaseInput) : null;
        protected override IInputSimulator? CreateInputSimulator() =>
            _overrides?.Input ?? (_hello.Has("input") ? new RemoteInputSimulator(_session) : null);
        protected override ISpriteImporter? CreateSpriteImporter() => _hello.Has("sprite") ? new RemoteSpriteImporter(_session, _hello) : null;
        protected override ISoundImporter? CreateSoundImporter() => _hello.Has("sound") ? new RemoteSoundImporter(_session, _hello) : null;
        protected override ISceneManager? CreateSceneManager() => _hello.Has("scene_files") ? new RemoteSceneManager(_session) : null;

        // In the lock file: the server sends this engine its probes as expressions to evaluate, never wrapped in C#.
        // "none" for a plug with no probes: left out, the lock file read as C#, and engine_status said "csharp".
        protected override string? ExecuteLanguage => _hello.HasProbes ? _hello.Language : "none";
        protected override string? InstanceLabel => !string.IsNullOrWhiteSpace(_overrides?.InstanceName) ? _overrides!.InstanceName : null;

        protected override void Log(string message) => Console.Error.WriteLine("[remote] " + message);
        protected override void LogError(string message) => Console.Error.WriteLine("[remote][error] " + message);
    }

    /// <summary>How long a plug has to answer: a scene read is quick, a capture or an execute may not be.</summary>
    internal static class RemoteTimeouts
    {
        public static readonly TimeSpan Scene = TimeSpan.FromSeconds(10);
        public static readonly TimeSpan Capture = TimeSpan.FromSeconds(60);
        public static readonly TimeSpan MethodCall = TimeSpan.FromSeconds(120);
        public static readonly TimeSpan Play = TimeSpan.FromSeconds(20);

        /// <summary>execute and evaluate: the script's own limit and five seconds; a negative one is none (0), not a never.</summary>
        public static TimeSpan Script(int timeoutMs) =>
            TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 0, 3_600_000)) + TimeSpan.FromSeconds(5);

        /// <summary>play.step: twenty seconds and a tenth of a second a frame, past the plug's own 2 s + 0.1 s a frame.</summary>
        public static TimeSpan Step(int frames) => Play + TimeSpan.FromMilliseconds(100.0 * Math.Clamp(frames, 1, 600));
    }

    /// <summary>A node's identity as the plug gives it: its path (the plug's own, passed back as is), name and type.</summary>
    internal readonly struct RemoteNodeInfo
    {
        public readonly string Path, Name, Type;
        public RemoteNodeInfo(string path, string name, string type) { Path = path; Name = name; Type = type; }

        public static RemoteNodeInfo? From(JsonElement e)
        {
            if (e.ValueKind != JsonValueKind.Object) return null;
            string? Str(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var path = Str("path");
            if (string.IsNullOrEmpty(path)) return null;
            var name = Str("name") ?? path!.Substring(path.LastIndexOf('/') + 1);
            return new RemoteNodeInfo(path!, name, Str("type") ?? "Object");
        }

        public static IEnumerable<RemoteNodeInfo> List(JsonElement e) =>
            e.ValueKind == JsonValueKind.Array
                ? e.EnumerateArray().Select(From).Where(n => n.HasValue).Select(n => n!.Value)
                : Enumerable.Empty<RemoteNodeInfo>();
    }

    internal sealed class RemoteSceneGraph : ISceneGraph
    {
        private readonly RemoteSession _session;
        public RemoteSceneGraph(RemoteSession session) => _session = session;

        private RemoteSceneNode Node(RemoteNodeInfo info) => new RemoteSceneNode(_session, info);
        private JsonElement Call(string method, object? p) => _session.CallSync(method, p, RemoteTimeouts.Scene);

        public ISceneNode? GetNode(string path) => RemoteNodeInfo.From(Call("scene.node", new { path })) is { } info ? Node(info) : null;
        public IEnumerable<ISceneNode> GetRootNodes() => RemoteNodeInfo.List(Call("scene.roots", null)).Select(Node).ToList();

        public IEnumerable<ISceneNode> Query(QueryFilter filter) =>
            RemoteNodeInfo.List(Call("scene.query", new
            {
                type = filter.TypeFilter,
                name = filter.NamePattern,
                tag = filter.Tag,
                max = filter.MaxResults,
                includeInactive = filter.IncludeInactive,
            })).Select(Node).ToList();

        public ISceneNode CreateNode(string type, string? name, string? parentPath) =>
            RemoteNodeInfo.From(Call("scene.create", new { type, name, parent = parentPath })) is { } info
                ? Node(info)
                : throw new InvalidOperationException("The remote engine created nothing it could name.");

        public bool DeleteNode(string path, bool recursive = true) =>
            Call("scene.delete", new { path, recursive }).ValueKind == JsonValueKind.True;

        // As a double: Python's json writes 2.0 for a float, and GetInt32 refused it.
        public int GetTotalNodeCount() =>
            Call("scene.count", null) is { ValueKind: JsonValueKind.Number } n && n.TryGetDouble(out var d) ? (int)Math.Min(int.MaxValue, Math.Max(0, d)) : 0;
    }

    /// <summary>A stand-in for the engine object of a remote node: there is nothing in this process to reflect on.</summary>
    public sealed class RemoteObjectRef
    {
        public string Path { get; }
        public RemoteObjectRef(string path) => Path = path;
        public override string ToString() => Path;
    }

    internal sealed class RemoteSceneNode : ISceneNode, IOpaqueNode
    {
        private readonly RemoteSession _session;
        private readonly RemoteNodeInfo _info;

        public RemoteSceneNode(RemoteSession session, RemoteNodeInfo info)
        {
            _session = session;
            _info = info;
        }

        private JsonElement Call(string method, object p) => _session.CallSync(method, p, RemoteTimeouts.Scene);

        public string Name => _info.Name;
        public string Path => _info.Path;
        public string TypeName => _info.Type;
        public object UnderlyingObject => new RemoteObjectRef(_info.Path);

        public ISceneNode? Parent
        {
            get
            {
                var slash = _info.Path.LastIndexOf('/');
                if (slash <= 0) return null;
                return RemoteNodeInfo.From(Call("scene.node", new { path = _info.Path.Substring(0, slash) })) is { } info
                    ? new RemoteSceneNode(_session, info)
                    : null;
            }
        }

        public IEnumerable<ISceneNode> Children =>
            RemoteNodeInfo.List(Call("scene.children", new { path = _info.Path })).Select(i => (ISceneNode)new RemoteSceneNode(_session, i)).ToList();

        // JSON as the plug sent it: the server writes it back out as is (IOpaqueNode).
        public object? GetProperty(string propertyPath) => Value(Call("node.get", new { path = _info.Path, property = propertyPath }));

        public void SetProperty(string propertyPath, object? value) =>
            Call("node.set", new { path = _info.Path, property = propertyPath, value });

        public object? CallMethod(string methodName, object?[]? args) =>
            Value(_session.CallSync("node.call", new { path = _info.Path, method = methodName, args = args ?? Array.Empty<object?>() }, RemoteTimeouts.MethodCall));

        public IEnumerable<ComponentInfo> GetComponents()
        {
            var list = Call("node.components", new { path = _info.Path });
            if (list.ValueKind != JsonValueKind.Array) return Array.Empty<ComponentInfo>();
            return list.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Object).Select(c => new ComponentInfo
            {
                Name = Str(c, "name") ?? Str(c, "type") ?? "?",
                FullTypeName = Str(c, "type") ?? Str(c, "name") ?? "?",
                Enabled = !c.TryGetProperty("enabled", out var en) || en.ValueKind != JsonValueKind.False,
            }).ToList();
        }

        public IEnumerable<PropertyDescriptor> GetProperties()
        {
            var list = Call("node.properties", new { path = _info.Path });
            if (list.ValueKind != JsonValueKind.Array) return Array.Empty<PropertyDescriptor>();
            return list.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.Object).Select(p => new PropertyDescriptor
            {
                Name = Str(p, "name") ?? "?",
                TypeName = Str(p, "type") ?? "any",
                CanRead = !p.TryGetProperty("canRead", out var r) || r.ValueKind != JsonValueKind.False,
                CanWrite = !p.TryGetProperty("canWrite", out var w) || w.ValueKind != JsonValueKind.False,
                Value = p.TryGetProperty("value", out var v) ? Value(v) : null,
            }).ToList();
        }

        public IEnumerable<MethodDescriptor> GetMethods()
        {
            var list = Call("node.methods", new { path = _info.Path });
            if (list.ValueKind != JsonValueKind.Array) return Array.Empty<MethodDescriptor>();
            return list.EnumerateArray().Where(m => m.ValueKind == JsonValueKind.Object).Select(m => new MethodDescriptor
            {
                Name = Str(m, "name") ?? "?",
                ReturnType = Str(m, "returnType") ?? "any",
                Parameters = m.TryGetProperty("parameters", out var ps) && ps.ValueKind == JsonValueKind.Array
                    ? ps.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.Object).Select(p => new ParameterDescriptor
                    {
                        Name = Str(p, "name") ?? "?",
                        TypeName = Str(p, "type") ?? "any",
                        IsOptional = p.TryGetProperty("optional", out var o) && o.ValueKind == JsonValueKind.True,
                    }).ToList()
                    : new List<ParameterDescriptor>(),
            }).ToList();
        }

        private static string? Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static object? Value(JsonElement e) =>
            e.ValueKind == JsonValueKind.Null || e.ValueKind == JsonValueKind.Undefined ? null : e.Clone();
    }

    internal sealed class RemoteCapabilities : IEngineCapabilities, IEngineWindow
    {
        private readonly RemoteHello _hello;
        public RemoteCapabilities(RemoteHello hello) => _hello = hello;

        // The plug's window, as its hello gave it: this process is the bridge's console, never the engine.
        public int ProcessId => _hello.Pid > 0 ? _hello.Pid : 0;
        public string? WindowTitle => string.IsNullOrWhiteSpace(_hello.Window) ? null : _hello.Window;

        public string EngineName => _hello.Engine;
        public string EngineVersion => _hello.Version;
        public bool SupportsHotReload => false;
        public bool SupportsCodeExecution => _hello.HasProbes;
        public IEnumerable<string> GetRegisteredTypeNames() => Array.Empty<string>();
        public Type? ResolveType(string typeName) => null;
        public void RegisterTypeAlias(string alias, Type type) { }
    }

    /// <summary>
    /// There is no main thread here to go to: a request runs where it arrived (its own task), and its calls to the plug
    /// wait on the network. The plug serializes them on its own thread if it must.
    /// </summary>
    internal sealed class RemoteDispatcher : IMainThreadDispatcher
    {
        public Task<T> RunOnMainThread<T>(Func<T> action, CancellationToken ct = default)
        {
            try { return Task.FromResult(action()); }
            catch (Exception e) { return Task.FromException<T>(e); }
        }

        public Task RunOnMainThread(Action action, CancellationToken ct = default)
        {
            try { action(); return Task.CompletedTask; }
            catch (Exception e) { return Task.FromException(e); }
        }
    }

    internal sealed class RemoteCodeExecutor : ICodeExecutor, IExpressionEvaluator
    {
        private readonly RemoteSession _session;
        private readonly RemoteHello _hello;

        public RemoteCodeExecutor(RemoteSession session, RemoteHello hello)
        {
            _session = session;
            _hello = hello;
        }

        public async Task<IReadOnlyList<ExpressionValue>> Evaluate(IReadOnlyList<string> expressions, int timeoutMs, CancellationToken ct = default)
        {
            JsonElement r;
            try
            {
                r = await _session.Call("evaluate", new { expressions, timeoutMs = Math.Max(0, timeoutMs) },
                    RemoteTimeouts.Script(timeoutMs), ct).ConfigureAwait(false);
            }
            catch (RemoteException ex)
            {
                return expressions.Select(_ => new ExpressionValue { Error = ex.Message }).ToList();
            }
            // One entry per expression, or the answer is no answer: a value must never land on another probe's name.
            if (r.ValueKind != JsonValueKind.Array || r.GetArrayLength() != expressions.Count)
                return expressions.Select(_ => new ExpressionValue
                {
                    Error = $"the remote engine answered evaluate without one entry per expression ({expressions.Count} asked)",
                }).ToList();
            return r.EnumerateArray().Select(e =>
                e.ValueKind == JsonValueKind.Object && e.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String
                    ? new ExpressionValue { Error = err.GetString() }
                    : new ExpressionValue
                    {
                        Value = e.ValueKind == JsonValueKind.Object && e.TryGetProperty("value", out var v) ? v.Clone() : (JsonElement?)null,
                    }).ToList();
        }

        public async Task<CodeExecutionResult> Execute(string code, int timeoutMs = 5000, CancellationToken ct = default)
        {
            if (!_hello.Has("execute"))
                return new CodeExecutionResult
                {
                    Success = false,
                    Error = $"{_hello.Engine} runs no code. Read and change it with inspect, get_property, set_property and " +
                            $"call_method; its probes (sample_state, assert_state, playtest) are '{_hello.Language}' expressions" +
                            (_hello.Language == "path" ? ", a scene path and a property path: \"/Player:position.y\"." : "."),
                };
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var r = await _session.Call("execute", new { code, timeoutMs = Math.Max(0, timeoutMs) }, RemoteTimeouts.Script(timeoutMs), ct)
                    .ConfigureAwait(false);
                return new CodeExecutionResult
                {
                    Success = r.ValueKind == JsonValueKind.Object && r.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True,
                    ReturnValue = r.ValueKind == JsonValueKind.Object && r.TryGetProperty("returnValue", out var v) ? AsText(v) : null,
                    Output = r.ValueKind == JsonValueKind.Object && r.TryGetProperty("output", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() : null,
                    Error = r.ValueKind == JsonValueKind.Object && r.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null,
                    ElapsedMs = watch.Elapsed.TotalMilliseconds,
                };
            }
            catch (RemoteException ex)
            {
                return new CodeExecutionResult { Success = false, Error = ex.Message, ElapsedMs = watch.Elapsed.TotalMilliseconds };
            }
        }

        // A string as it is, anything else as its JSON: what the C# engines return is text too.
        private static string? AsText(JsonElement v) => v.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => v.GetString(),
            _ => v.GetRawText(),
        };
    }

    internal class RemoteScreenCapture : IScreenCapture
    {
        protected readonly RemoteSession _session;
        public RemoteScreenCapture(RemoteSession session) => _session = session;

        public (byte[] bytes, string contentType)? CaptureView(string viewType) =>
            Decode(_session.CallSync("capture", new { view = viewType }, RemoteTimeouts.Capture));

        protected static (byte[] bytes, string contentType)? Decode(JsonElement r)
        {
            if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.String)
                return null;
            var mime = r.TryGetProperty("mime", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()! : "image/png";
            return (Convert.FromBase64String(data.GetString()!), mime);
        }
    }

    /// <summary>
    /// The capture of a plug that declares <c>capture_options</c>: it frames focus_object and applies the render
    /// overrides itself. A plug without it gets <c>capture</c> with the view alone, so focus_object is refused rather
    /// than answered with a view that was never framed (Unreal, three.js and C++ ignore fields they do not know).
    /// </summary>
    internal sealed class RemoteOptionsScreenCapture : RemoteScreenCapture, IScreenCaptureWithOptions
    {
        public RemoteOptionsScreenCapture(RemoteSession session) : base(session) { }

        public (byte[] bytes, string contentType)? CaptureView(ScreenCaptureOptions options)
        {
            var payload = new Dictionary<string, object?> { ["view"] = options.ViewType };
            if (!string.IsNullOrWhiteSpace(options.FocusObject)) payload["focus_object"] = options.FocusObject;
            if (options.Width.HasValue) payload["width"] = options.Width.Value;
            if (options.Height.HasValue) payload["height"] = options.Height.Value;
            if (options.Samples.HasValue) payload["samples"] = options.Samples.Value;
            if (!string.IsNullOrWhiteSpace(options.RenderEngine)) payload["render_engine"] = options.RenderEngine;
            if (!string.IsNullOrWhiteSpace(options.ViewTransform)) payload["view_transform"] = options.ViewTransform;
            if (!string.IsNullOrWhiteSpace(options.Camera)) payload["camera"] = options.Camera;
            if (options.Transparent.HasValue) payload["transparent"] = options.Transparent.Value;
            if (options.FullResolution == true) payload["full_resolution"] = true;
            return Decode(_session.CallSync("capture", payload, RemoteTimeouts.Capture));
        }
    }

    internal sealed class RemoteSceneManager : ISceneManager
    {
        private readonly RemoteSession _session;
        public RemoteSceneManager(RemoteSession session) => _session = session;

        public SceneResult NewScene(bool twoD, string? savePath) =>
            Parse(_session.CallSync("scene.new", new { twoD, savePath }, RemoteTimeouts.Play));

        public SceneResult OpenScene(string path) =>
            Parse(_session.CallSync("scene.open", new { path }, RemoteTimeouts.Play));

        public SceneResult SaveScene(string? path) =>
            Parse(_session.CallSync("scene.save", new { path }, RemoteTimeouts.Play));

        private static SceneResult Parse(JsonElement r) => new SceneResult
        {
            ScenePath = RemoteImport.Str(r, "scenePath") ?? "",
            Message = RemoteImport.Str(r, "message") ?? "OK",
        };
    }

    internal sealed class RemotePlayModeController : IPlayModeController
    {
        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        private readonly RemoteSession _session;
        private readonly Action? _releaseInput;

        public RemotePlayModeController(RemoteSession session, Action? releaseInput = null)
        {
            _session = session;
            _releaseInput = releaseInput;
        }

        private PlayState Call(string method, object? p, TimeSpan? timeout = null)
        {
            var r = _session.CallSync(method, p, timeout ?? RemoteTimeouts.Play);
            return RemoteValues.Play(r);
        }

        public PlayState GetState() => Call("play.state", null);
        public PlayState EnterPlay() => Call("play.enter", null);

        public PlayState ExitPlay()
        {
            // A key the bridge pressed and never released would stay down in the page after play.
            try { _releaseInput?.Invoke(); } catch { /* the plug's exit still happens */ }
            return Call("play.exit", null);
        }
        public PlayState SetPaused(bool paused) => Call("play.pause", new { paused });
        // Frames come in real time, slowly on a slow page: the wait grows with them, past the plug's own.
        public PlayState Step(int frames) => Call("play.step", new { frames }, RemoteTimeouts.Step(frames));
    }

    internal sealed class RemoteInputSimulator : IInputSimulator
    {
        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };
        private readonly RemoteSession _session;
        public RemoteInputSimulator(RemoteSession session) => _session = session;

        public InputResult SendInput(IReadOnlyList<InputEvent> events)
        {
            var r = _session.CallSync("input.send", JsonSerializer.SerializeToElement(new { events }, Json), RemoteTimeouts.Play);
            return RemoteValues.Input(r);
        }
    }

    /// <summary>
    /// A plug's play state and input result, read field by field: Python's json writes 12.0 for a count kept as a
    /// float, which JsonSerializer refuses for a long, and the whole answer was lost to one number's form.
    /// </summary>
    internal static class RemoteValues
    {
        public static PlayState Play(JsonElement r) => r.ValueKind != JsonValueKind.Object ? new PlayState() : new PlayState
        {
            Supported = Bool(r, "supported", true),
            IsPlaying = Bool(r, "isPlaying", false),
            IsPaused = Bool(r, "isPaused", false),
            Time = Number(r, "time"),
            Duration = Number(r, "duration"),
            FrameCount = (long)Number(r, "frameCount"),
            Fps = Number(r, "fps"),
        };

        public static InputResult Input(JsonElement r) => r.ValueKind != JsonValueKind.Object ? new InputResult() : new InputResult
        {
            Supported = Bool(r, "supported", true),
            Success = Bool(r, "success", false),
            Dispatched = (int)Number(r, "dispatched"),
            Error = Text(r, "error"),
            Note = Text(r, "note"),
        };

        private static JsonElement? Find(JsonElement r, string name)
        {
            foreach (var p in r.EnumerateObject())
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p.Value;
            return null;
        }

        private static bool Bool(JsonElement r, string name, bool fallback) =>
            Find(r, name) is { } v && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : fallback;

        private static double Number(JsonElement r, string name) =>
            Find(r, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : 0;

        private static string? Text(JsonElement r, string name) =>
            Find(r, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    }

    /// <summary>
    /// create_sprite on a plug: the server rasterized the PNG, the plug writes it into its project (a Vite app's public/,
    /// a .blend's textures) and places it if asked. The bytes cross as base64.
    /// </summary>
    internal sealed class RemoteSpriteImporter : ISpriteImporter
    {
        private readonly RemoteSession _session;
        private readonly RemoteHello _hello;

        public RemoteSpriteImporter(RemoteSession session, RemoteHello hello)
        {
            _session = session;
            _hello = hello;
        }

        public SpriteImportResult ImportSprite(SpriteImportRequest request)
        {
            var file = RemoteAssets.Write(_hello, request.Name, "png", request.Png);
            var r = _session.CallSync("import.sprite", new
            {
                name = request.Name,
                file,
                png = Convert.ToBase64String(request.Png),
                pixelsPerUnit = request.PixelsPerUnit,
                pivot = new { x = request.PivotX, y = request.PivotY },
                filter = request.Filter,
                scenePath = request.ScenePath,
                position = RemoteImport.Position(request.PosX, request.PosY, request.PosZ),
            }, RemoteTimeouts.Capture);
            return new SpriteImportResult
            {
                AssetPath = RemoteImport.Str(r, "assetPath") ?? "",
                NodePath = RemoteImport.Str(r, "nodePath"),
                Message = RemoteImport.Str(r, "message") ?? "",
            };
        }
    }

    /// <summary>create_sound and create_music on a plug: a WAV the server synthesized, written into the plug's project.</summary>
    internal sealed class RemoteSoundImporter : ISoundImporter
    {
        private readonly RemoteSession _session;
        private readonly RemoteHello _hello;

        public RemoteSoundImporter(RemoteSession session, RemoteHello hello)
        {
            _session = session;
            _hello = hello;
        }

        public SoundImportResult ImportSound(SoundImportRequest request)
        {
            var file = RemoteAssets.Write(_hello, request.Name, "wav", request.Wav);
            var r = _session.CallSync("import.sound", new
            {
                name = request.Name,
                file,
                wav = Convert.ToBase64String(request.Wav),
                volume = request.Volume,
                loop = request.Loop,
                autoPlay = request.AutoPlay,
                scenePath = request.ScenePath,
                position = RemoteImport.Position(request.PosX, request.PosY, request.PosZ),
            }, RemoteTimeouts.Capture);
            return new SoundImportResult
            {
                AssetPath = RemoteImport.Str(r, "assetPath") ?? "",
                NodePath = RemoteImport.Str(r, "nodePath"),
                Message = RemoteImport.Str(r, "message") ?? "",
            };
        }
    }

    /// <summary>The files create_sprite and create_sound make, written where the plug's project serves them.</summary>
    internal static class RemoteAssets
    {
        /// <summary>
        /// Writes <c>&lt;project&gt;/&lt;assets&gt;/&lt;name&gt;.&lt;extension&gt;</c> when the hello gave an existing project
        /// folder and an assets folder inside it, and answers the path relative to the project; null when it gave none.
        /// The name is reduced to letters, digits and . _ -, and the folder may not climb out of the project.
        /// </summary>
        public static string? Write(RemoteHello hello, string name, string extension, byte[] bytes)
        {
            if (string.IsNullOrWhiteSpace(hello.Project) || string.IsNullOrWhiteSpace(hello.Assets)) return null;
            var root = Path.GetFullPath(hello.Project!);
            if (!Directory.Exists(root)) return null;
            var folder = Path.GetFullPath(Path.Combine(root, hello.Assets!));
            var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            // Case matters where the file system says it does: on Linux ../Proj is another folder than ../proj.
            var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            // The project itself ("." or "") is inside it too.
            if (!folder.StartsWith(rootWithSeparator, comparison) && !string.Equals(folder.TrimEnd(Path.DirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar), comparison))
                throw new InvalidOperationException($"The plug's assets folder '{hello.Assets}' is outside its project; nothing written.");
            // The check above is on the text of the path: a link or a junction inside the project (public pointing at
            // the Desktop) would carry the write elsewhere. No step of the way may be one.
            for (var step = new DirectoryInfo(folder); step != null && step.FullName.Length > rootWithSeparator.Length - 1; step = step.Parent)
                if (IsLink(step))
                    throw new InvalidOperationException($"'{Path.GetRelativePath(root, step.FullName)}' in the project is a link; nothing written through it.");
            var safe = Regex.Replace(name ?? "", "[^A-Za-z0-9._-]", "_").Trim('.', '_');
            if (safe.Length == 0) safe = "asset";
            if (safe.Length > 100) safe = safe.Substring(0, 100);
            // Names Windows keeps for devices, with any extension: CON.png is the console, not a file.
            if (Regex.IsMatch(safe, @"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\.|$)", RegexOptions.IgnoreCase)) safe = "_" + safe;
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, safe + "." + extension);
            if (IsLink(new FileInfo(file)))
                throw new InvalidOperationException($"'{Path.GetRelativePath(root, file)}' is a link; nothing written through it.");
            File.WriteAllBytes(file, bytes);
            return Path.GetRelativePath(root, file).Replace('\\', '/');
        }

        /// <summary>
        /// A link or a junction, whether or not what it points at exists: one pointing at a file or a folder not yet there
        /// is not "existing", and an Exists check let the write follow it out of the project and create it there.
        /// </summary>
        private static bool IsLink(FileSystemInfo info)
        {
            try { return info.LinkTarget != null || (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint)); }
            catch (IOException) { return true; } // unreadable: nothing is written through it
            catch (UnauthorizedAccessException) { return true; }
        }
    }

    internal static class RemoteImport
    {
        // Null when no coordinate was given: the plug places it where its engine places new things.
        public static object? Position(float? x, float? y, float? z) =>
            x == null && y == null && z == null ? null : new { x = x ?? 0, y = y ?? 0, z = z ?? 0 };

        public static string? Str(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    /// <summary>The editor side of a plug: its project folder, its log lines, its selection if it has one.</summary>
    internal sealed class RemoteEditorContext : IEditorContext
    {
        private const int MaxLogs = 500;
        private readonly RemoteSession _session;
        private readonly RemoteHello _hello;
        private readonly LinkedList<LogEntry> _logs = new LinkedList<LogEntry>();

        public RemoteEditorContext(RemoteSession session, RemoteHello hello)
        {
            _session = session;
            _hello = hello;
            session.OnLog += (level, message) => Log(message, level.ToLowerInvariant() switch
            {
                "error" => LogLevel.Error,
                "warning" or "warn" => LogLevel.Warning,
                "debug" => LogLevel.Debug,
                _ => LogLevel.Info,
            });
        }

        public bool IsEditorMode => true;

        public string? GetSelectedObjectPath() =>
            _hello.Has("selection") && _session.CallSync("editor.selection.get", null, RemoteTimeouts.Scene) is { ValueKind: JsonValueKind.String } p
                ? p.GetString()
                : null;

        public void SetSelection(string objectPath)
        {
            if (!_hello.Has("selection")) throw new NotSupportedException($"{_hello.Engine} has no selection.");
            _session.CallSync("editor.selection.set", new { path = objectPath }, RemoteTimeouts.Scene);
        }

        public string? GetCurrentScenePath() =>
            _hello.Has("scene_files") && _session.CallSync("scene.current", null, RemoteTimeouts.Scene) is { ValueKind: JsonValueKind.String } p
                ? p.GetString()
                : null;
        public void OpenScene(string path) => throw new NotSupportedException($"{_hello.Engine} has no scene files to open through AkerMCP.");
        public void SaveScene() => throw new NotSupportedException($"{_hello.Engine} has no scene files to save through AkerMCP.");
        public string GetProjectPath() => _hello.Project ?? "";

        public IEnumerable<LogEntry> GetRecentLogs(int count = 50)
        {
            lock (_logs) return _logs.Skip(Math.Max(0, _logs.Count - count)).ToList();
        }

        public void Log(string message, LogLevel level = LogLevel.Info)
        {
            lock (_logs)
            {
                _logs.AddLast(new LogEntry { Timestamp = DateTime.UtcNow, Level = level, Message = message });
                while (_logs.Count > MaxLogs) _logs.RemoveFirst();
            }
        }
    }
}
