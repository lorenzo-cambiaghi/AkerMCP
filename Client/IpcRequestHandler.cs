using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AkerMcp.Shared.Abstraction;
using AkerMcp.Shared.Ipc;
using AkerMcp.Shared.Protocol;
using AkerMcp.Shared.Reflection;
using AkerMcp.Shared.Serialization;

namespace AkerMcp.Client
{
    public class IpcRequestHandler
    {
        private readonly ISceneGraph _sceneGraph;
        private readonly IAssetManager? _assetManager;
        private readonly IEditorContext? _editorContext;
        private readonly ICompilationSupport? _compilationSupport;
        private readonly ICodeExecutor? _codeExecutor;
        private readonly IScreenCapture? _screenCapture;
        private readonly IBuildManager? _buildManager;
        private readonly ISpriteImporter? _spriteImporter;
        private readonly ISceneManager? _sceneManager;
        private readonly IPlayModeController? _playModeController;
        private readonly IInputSimulator? _inputSimulator;
        private readonly ISoundImporter? _soundImporter;
        private readonly IAgentConsent? _agentConsent;
        private readonly IAssetSearch? _assetSearch;
        private readonly ToolActivityLog? _activityLog;

        // Requests that can be stopped while they run, by connection and id: each server numbers its requests from 1,
        // and several can be connected, so an id alone let one server's cancel stop another's build.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<(object connection, int id), CancellationTokenSource> _cancellable =
            new System.Collections.Concurrent.ConcurrentDictionary<(object, int), CancellationTokenSource>();

        // A cancel that arrived before its request registered: the two are handled on separate tasks, in no set order,
        // and a cancel answered "not running" let the build it was meant for run on. Kept a minute, then forgotten.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<(object connection, int id), DateTime> _earlyCancels =
            new System.Collections.Concurrent.ConcurrentDictionary<(object, int), DateTime>();
        private static readonly TimeSpan EarlyCancelMemory = TimeSpan.FromMinutes(1);

        // The connection of a request handed in without one (tests, adapters calling the handler directly).
        private static readonly object NoConnection = new object();
        private readonly IEngineCapabilities _capabilities;
        private readonly IMainThreadDispatcher _dispatcher;
        private readonly PropertyPathResolver _pathResolver;
        private readonly ReflectionInspector _inspector;
        private readonly MethodInvoker _methodInvoker;
        private readonly GenericSerializer _serializer;
        private readonly ClientConfiguration _config;

        // Named floating-point literals: a default argument of -Infinity (Animator.Play's normalizedTime) or an infinite
        // value in an inspection threw on the way out, and the whole reply was lost to one number.
        private readonly JsonSerializerOptions _jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        // For tool outputs where null fields are pure noise (e.g. execute results).
        private readonly JsonSerializerOptions _compactJsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        /// <summary>
        /// A request the handler refuses as such — an object that does not exist, a path outside the project, a tool the
        /// plugin switched off — answered as an error response, with no stack frame: a reply that succeeded while carrying
        /// "Object not found" read as success to the server and to the agent.
        /// </summary>
        private sealed class RequestFailure : Exception
        {
            public RequestFailure(string message, string? code = null) : base(message) => Code = code;
            public string? Code { get; }
        }

        public IpcRequestHandler(
            ISceneGraph sceneGraph,
            IEngineCapabilities capabilities,
            IMainThreadDispatcher dispatcher,
            ClientConfiguration config,
            IAssetManager? assetManager = null,
            IEditorContext? editorContext = null,
            ICompilationSupport? compilationSupport = null,
            ICodeExecutor? codeExecutor = null,
            IScreenCapture? screenCapture = null,
            IBuildManager? buildManager = null,
            ISpriteImporter? spriteImporter = null,
            ISceneManager? sceneManager = null,
            IPlayModeController? playModeController = null,
            IInputSimulator? inputSimulator = null,
            ISoundImporter? soundImporter = null,
            IAgentConsent? agentConsent = null,
            IAssetSearch? assetSearch = null,
            ToolActivityLog? activityLog = null)
        {
            _sceneGraph = sceneGraph;
            _capabilities = capabilities;
            _dispatcher = dispatcher;
            _config = config;
            _assetManager = assetManager;
            _editorContext = editorContext;
            _compilationSupport = compilationSupport;
            _codeExecutor = codeExecutor;
            _screenCapture = screenCapture;
            _buildManager = buildManager;
            _spriteImporter = spriteImporter;
            _sceneManager = sceneManager;
            _playModeController = playModeController;
            _inputSimulator = inputSimulator;
            _soundImporter = soundImporter;
            _agentConsent = agentConsent;
            _assetSearch = assetSearch;
            _activityLog = activityLog;
            _pathResolver = new PropertyPathResolver();
            _inspector = new ReflectionInspector();
            _methodInvoker = new MethodInvoker();
            _serializer = new GenericSerializer();
        }

        /// <summary>
        /// Every request goes through here: the engine's consent first (Pause AI declines everything, read-only declines what
        /// changes something), then the request, then a line in the activity log the editor shows.
        /// </summary>
        public Task<IpcResponse> HandleRequest(IpcRequest request, CancellationToken ct) => HandleRequest(request, ct, null);

        /// <param name="connection">
        /// The pipe connection the request came on: a cancel_request reaches only the requests of its own connection.
        /// </param>
        public async Task<IpcResponse> HandleRequest(IpcRequest request, CancellationToken ct, object? connection)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var response = ConsentRefusal(request) ?? await HandleRequestCore(request, ct, connection ?? NoConnection);
            Record(request, response, watch.ElapsedMilliseconds);
            return response;
        }

        /// <summary>What the engine's consent says to this request, or null when it may go ahead.</summary>
        private IpcResponse? ConsentRefusal(IpcRequest request)
        {
            if (_agentConsent == null || AlwaysAnswered.Contains(request.Method)) return null;
            ConsentState state;
            try { state = _agentConsent.GetConsent() ?? new ConsentState(); }
            catch (Exception) { return null; } // a policy that cannot be read claims nothing, as on the server
            if (!state.Granted)
                return IpcResponse.FailWithCode(request.Id, IpcConstants.ErrorCodes.ConsentDeclined,
                    $"{request.Method} refused: {state.Reason ?? "the editor has not granted the agent access"}.");
            if (state.ReadOnly && !ReadOnlyMethods.Contains(request.Method))
                return IpcResponse.FailWithCode(request.Id, IpcConstants.ErrorCodes.ConsentDeclined,
                    $"{request.Method} refused: the editor lets the agent look but not change anything" +
                    (state.Reason != null ? $" ({state.Reason})" : "") + ". Reading tools still work.");
            return null;
        }

        /// <summary>Answered even when the agent is paused: the server needs them to know who it is talking to and what is allowed.</summary>
        // A cancel only stops work, so a pause or read-only does not hold it back.
        private static readonly HashSet<string> AlwaysAnswered = new HashSet<string>(StringComparer.Ordinal)
        {
            IpcConstants.Methods.Ping, IpcConstants.Methods.GetConsent, IpcConstants.Methods.GetProjectInfo,
            IpcConstants.Methods.CancelRequest,
        };

        /// <summary>
        /// What a read-only agent may still do: look. execute is not here — a script can change anything — so sample_state
        /// and assert_state, which run one, are declined too; select changes the editor's selection, and is declined.
        /// </summary>
        private static readonly HashSet<string> ReadOnlyMethods = new HashSet<string>(StringComparer.Ordinal)
        {
            IpcConstants.Methods.Inspect, IpcConstants.Methods.GetProperty, IpcConstants.Methods.Query,
            IpcConstants.Methods.GetSceneHierarchy, IpcConstants.Methods.GetRecentLogs, IpcConstants.Methods.GetEngineTypes,
            IpcConstants.Methods.GetCompileStatus, IpcConstants.Methods.GetCompileErrors, IpcConstants.Methods.GetConsoleLogs,
            IpcConstants.Methods.GetSelection, IpcConstants.Methods.TakeScreenshot, IpcConstants.Methods.GetWindowInfo,
            IpcConstants.Methods.GetPlayState, IpcConstants.Methods.ListPlatforms, IpcConstants.Methods.GetPlatformSettings,
            IpcConstants.Methods.SearchAssets, IpcConstants.Methods.TakeFramedScreenshot,
        };

        /// <summary>The server's own housekeeping, polled several times a second: it would push the AI's calls out of the log.</summary>
        // The server's own housekeeping: the connection check, the consent question, the handshake. Polls the server
        // does for a tool (get_play_state, assert_state's execute) are the AI's work and are logged, folded into one line.
        private static readonly HashSet<string> NotLogged = new HashSet<string>(StringComparer.Ordinal)
        {
            IpcConstants.Methods.Ping, IpcConstants.Methods.GetConsent, IpcConstants.Methods.GetProjectInfo,
            IpcConstants.Methods.CancelRequest,
        };

        private void Record(IpcRequest request, IpcResponse response, long elapsedMs)
        {
            if (_activityLog == null || NotLogged.Contains(request.Method)) return;
            string? error = null;
            if (!response.Success)
            {
                error = response.Error ?? "failed";
                var newline = error.IndexOf('\n');
                if (newline >= 0) error = error.Substring(0, newline);
                if (error.Length > 160) error = error.Substring(0, 160) + "...";
            }
            _activityLog.Add(new ToolActivity
            {
                StartedUtc = DateTime.UtcNow.AddMilliseconds(-elapsedMs),
                Method = request.Method,
                Target = TargetOf(request),
                ElapsedMs = elapsedMs,
                Succeeded = response.Success,
                Declined = response.ErrorCode == IpcConstants.ErrorCodes.ConsentDeclined,
                Error = error,
                RequestId = request.Id,
            });
        }

        /// <summary>What a request was about, for the log: the object, target or file it names, or a batch's size.</summary>
        private static string? TargetOf(IpcRequest request)
        {
            if (request.Payload == null || request.Payload.Length == 0) return null;
            try
            {
                using var doc = JsonDocument.Parse(request.Payload);
                var args = doc.RootElement;
                if (args.ValueKind != JsonValueKind.Object) return null;
                foreach (var name in new[] { "object_path", "target", "path", "scene_path", "save_path", "query", "focus_object" })
                    if (args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(v.GetString()))
                        return v.GetString() + (args.TryGetProperty("property_path", out var p) && p.ValueKind == JsonValueKind.String ? " " + p.GetString() : "");
                if (args.TryGetProperty("edits", out var edits) && edits.ValueKind == JsonValueKind.Array)
                    return $"{edits.GetArrayLength()} edits";
                if (args.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String)
                {
                    // The first line that says something: scripts start with their using lines.
                    var first = (code.GetString() ?? "").Split('\n').Select(l => l.Trim())
                        .FirstOrDefault(l => l.Length > 0 && !l.StartsWith("using ", StringComparison.Ordinal) && !l.StartsWith("//", StringComparison.Ordinal)) ?? "";
                    return first.Length > 60 ? first.Substring(0, 60) + "..." : first;
                }
            }
            catch (JsonException) { }
            return null;
        }

        private async Task<IpcResponse> HandleRequestCore(IpcRequest request, CancellationToken ct, object connection)
        {
            try
            {
                // Binary response paths bypass the string-based switch
                if (request.Method == IpcConstants.Methods.TakeScreenshot || request.Method == IpcConstants.Methods.TakeFramedScreenshot)
                    return await HandleTakeScreenshot(request, ct);

                // Inbound-binary path: carries raw PNG bytes in request.Binary and
                // needs to report NOT_SUPPORTED when the engine lacks ISpriteImporter.
                if (request.Method == IpcConstants.Methods.ImportSprite)
                    return await HandleImportSprite(request, ct);

                if (request.Method == IpcConstants.Methods.ImportSound)
                    return await HandleImportSound(request, ct);

                // Answered before the switch, and off the main thread on purpose: the server
                // asks this when it is about to reach around the engine, which is most useful
                // exactly when the editor's main thread is stuck behind a modal dialog. A
                // consent read that queues behind that dialog would time out and tell the
                // server nothing at the one moment it needed an answer.
                if (request.Method == IpcConstants.Methods.GetConsent)
                    return HandleGetConsent(request);

                if (request.Method == IpcConstants.Methods.CancelRequest)
                    return HandleCancelRequest(request, connection);

                var result = request.Method switch
                {
                    IpcConstants.Methods.Ping => "pong",
                    IpcConstants.Methods.Inspect => await HandleInspect(request, ct),
                    IpcConstants.Methods.GetProperty => await HandleGetProperty(request, ct),
                    IpcConstants.Methods.SetProperty => await HandleSetProperty(request, ct),
                    IpcConstants.Methods.SetProperties => await HandleSetProperties(request, ct),
                    IpcConstants.Methods.SearchAssets => await HandleSearchAssets(request, ct),
                    IpcConstants.Methods.CallMethod => await HandleCallMethod(request, ct),
                    IpcConstants.Methods.Query => await HandleQuery(request, ct),
                    IpcConstants.Methods.Create => await HandleCreate(request, ct),
                    IpcConstants.Methods.Delete => await HandleDelete(request, ct),
                    IpcConstants.Methods.GetSceneHierarchy => await HandleGetSceneHierarchy(ct),
                    // On the main thread: it reads the editor (Unity's GetActiveScene throws on any other thread).
                    IpcConstants.Methods.GetProjectInfo => await _dispatcher.RunOnMainThread(HandleGetProjectInfo, ct),
                    IpcConstants.Methods.GetRecentLogs => HandleGetRecentLogs(),
                    IpcConstants.Methods.GetEngineTypes => HandleGetEngineTypes(),
                    IpcConstants.Methods.RefreshScripts => await HandleRefreshScripts(request, ct),
                    IpcConstants.Methods.GetCompileStatus => await HandleGetCompileStatus(ct),
                    IpcConstants.Methods.GetCompileErrors => await HandleGetCompileErrors(request, ct),
                    IpcConstants.Methods.GetConsoleLogs => HandleGetConsoleLogs(request),
                    IpcConstants.Methods.ClearConsole => HandleClearConsole(),
                    IpcConstants.Methods.SelectObject => await HandleSelectObject(request, ct),
                    IpcConstants.Methods.GetSelection => await HandleGetSelection(ct),
                    IpcConstants.Methods.Execute => await HandleExecute(request, ct),
                    IpcConstants.Methods.Evaluate => await HandleEvaluate(request, ct),
                    IpcConstants.Methods.GetWindowInfo => HandleGetWindowInfo(),
                    IpcConstants.Methods.NewScene => await HandleNewScene(request, ct),
                    IpcConstants.Methods.OpenScene => await HandleOpenScene(request, ct),
                    IpcConstants.Methods.SaveScene => await HandleSaveScene(request, ct),
                    IpcConstants.Methods.WriteScript => await HandleWriteScript(request, ct),
                    IpcConstants.Methods.ListPlatforms => await HandleListPlatforms(ct),
                    IpcConstants.Methods.GetPlatformSettings => await HandleGetPlatformSettings(request, ct),
                    IpcConstants.Methods.SetPlatformSettings => await HandleSetPlatformSettings(request, ct),
                    IpcConstants.Methods.SwitchBuildTarget => await HandleSwitchBuildTarget(request, ct),
                    IpcConstants.Methods.BuildPlayer => await HandleBuildPlayer(request, (connection, request.Id), ct),
                    IpcConstants.Methods.EnterPlay => await HandleEnterPlay(ct),
                    IpcConstants.Methods.ExitPlay => await HandleExitPlay(ct),
                    IpcConstants.Methods.SetPlayPause => await HandleSetPlayPause(request, ct),
                    IpcConstants.Methods.PlayStep => await HandlePlayStep(request, ct),
                    IpcConstants.Methods.GetPlayState => await HandleGetPlayState(ct),
                    IpcConstants.Methods.SendInput => await HandleSendInput(request, ct),
                    _ => throw new InvalidOperationException($"Unknown method: {request.Method}")
                };

                return IpcResponse.Ok(request.Id, Encoding.UTF8.GetBytes(result));
            }
            catch (RequestFailure refused)
            {
                return refused.Code != null
                    ? IpcResponse.FailWithCode(request.Id, refused.Code, refused.Message)
                    : IpcResponse.Fail(request.Id, refused.Message);
            }
            catch (Exception ex)
            {
                // Innermost frame only: a full stack trace costs hundreds of tokens
                // per failed call and the model can't act on engine internals anyway.
                var frame = ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim();
                var detail = frame != null ? $" ({frame})" : "";
                return IpcResponse.Fail(request.Id, $"{ex.GetType().Name}: {ex.Message}{detail}");
            }
        }

        private IpcResponse HandleGetConsent(IpcRequest request)
        {
            if (_agentConsent == null)
                return IpcResponse.FailWithCode(request.Id,
                    IpcConstants.ErrorCodes.NotSupported,
                    "Engine does not implement IAgentConsent; no consent policy governs this session.");

            // Deliberately not dispatched to the main thread: see the note at the call site.
            // An adapter's GetConsent must therefore be safe to read from any thread — it is
            // specified as a cheap read of current state, not a prompt.
            var state = _agentConsent.GetConsent() ?? new ConsentState();
            return IpcResponse.Ok(request.Id,
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(state, _compactJsonOptions)));
        }

        private async Task<IpcResponse> HandleTakeScreenshot(IpcRequest request, CancellationToken ct)
        {
            if (_screenCapture == null)
                return IpcResponse.FailWithCode(request.Id,
                    IpcConstants.ErrorCodes.NotSupported,
                    "Engine does not implement IScreenCapture.");

            var args = ParseArgs(request);
            // take_framed_screenshot is take_screenshot with focus_object, under a name of its own: a plugin older than
            // focus_object answers "Unknown method" instead of a picture that was never framed.
            var framed = request.Method == IpcConstants.Methods.TakeFramedScreenshot;
            var focus = args.TryGetProperty("focus_object", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
            var viewType = args.TryGetProperty("view", out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? "game" : framed ? "scene" : "game";
            IViewFraming? framing = null;
            if (framed)
            {
                if (string.IsNullOrWhiteSpace(focus))
                    return IpcResponse.Fail(request.Id, "focus_object is empty: name the scene path of the object to frame.");
                if (viewType != "scene")
                    return IpcResponse.Fail(request.Id,
                        "focus_object frames the Scene view; the Game view shows what the game's camera sees. Pass view 'scene', " +
                        "or move the game camera with set_property.");
                framing = _screenCapture as IViewFraming;
                if (framing == null)
                    return IpcResponse.FailWithCode(request.Id, IpcConstants.ErrorCodes.NotSupported,
                        "This engine cannot frame an object in its editor view (focus_object). Take the screenshot without it, " +
                        "or move the editor camera with execute.");
            }

            var captured = await _dispatcher.RunOnMainThread(() =>
            {
                if (framing == null) return _screenCapture.CaptureView(viewType);
                var node = _sceneGraph.GetNode(focus!) ?? throw new RequestFailure($"Object not found: {focus}");
                using (framing.FrameInSceneView(node))
                    return _screenCapture.CaptureView(viewType);
            }, ct);

            if (captured == null)
                return IpcResponse.Fail(request.Id, "Engine capture returned null.");

            var (bytes, contentType) = captured.Value;
            if (bytes == null || bytes.Length == 0)
                return IpcResponse.Fail(request.Id, "Engine capture returned empty bytes.");

            return IpcResponse.Binary(request.Id, bytes, contentType);
        }

        private async Task<IpcResponse> HandleImportSprite(IpcRequest request, CancellationToken ct)
        {
            if (_spriteImporter == null)
                return IpcResponse.FailWithCode(request.Id,
                    IpcConstants.ErrorCodes.NotSupported,
                    "Engine does not implement ISpriteImporter.");

            if (request.Binary == null || request.Binary.Length == 0)
                return IpcResponse.Fail(request.Id, "import_sprite called without image bytes (request.Binary empty).");

            var args = ParseArgs(request);

            var importReq = new SpriteImportRequest
            {
                Name = args.TryGetProperty("name", out var n) ? (n.GetString() ?? "sprite") : "sprite",
                Png = request.Binary,
                PixelsPerUnit = args.TryGetProperty("pixels_per_unit", out var ppu) ? (float)ppu.GetDouble() : 100f,
                Filter = args.TryGetProperty("filter", out var f) ? (f.GetString() ?? "smooth") : "smooth",
                ScenePath = args.TryGetProperty("scene_path", out var sp) ? sp.GetString() : null,
            };

            if (args.TryGetProperty("pivot", out var pivot) && pivot.ValueKind == JsonValueKind.Object)
            {
                if (pivot.TryGetProperty("x", out var px)) importReq.PivotX = (float)px.GetDouble();
                if (pivot.TryGetProperty("y", out var py)) importReq.PivotY = (float)py.GetDouble();
            }

            if (args.TryGetProperty("position", out var pos) && pos.ValueKind == JsonValueKind.Object)
            {
                if (pos.TryGetProperty("x", out var x)) importReq.PosX = (float)x.GetDouble();
                if (pos.TryGetProperty("y", out var y)) importReq.PosY = (float)y.GetDouble();
                if (pos.TryGetProperty("z", out var z)) importReq.PosZ = (float)z.GetDouble();
            }

            var result = await _dispatcher.RunOnMainThread(
                () => _spriteImporter.ImportSprite(importReq), ct);

            return IpcResponse.Ok(request.Id,
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(result, _compactJsonOptions)));
        }

        private async Task<IpcResponse> HandleImportSound(IpcRequest request, CancellationToken ct)
        {
            if (_soundImporter == null)
                return IpcResponse.FailWithCode(request.Id,
                    IpcConstants.ErrorCodes.NotSupported,
                    "Engine does not implement ISoundImporter.");

            if (request.Binary == null || request.Binary.Length == 0)
                return IpcResponse.Fail(request.Id, "import_sound called without WAV bytes (request.Binary empty).");

            var args = ParseArgs(request);

            var req = new SoundImportRequest
            {
                Name = args.TryGetProperty("name", out var n) ? (n.GetString() ?? "sound") : "sound",
                Wav = request.Binary,
                Volume = args.TryGetProperty("volume", out var vol) ? (float)vol.GetDouble() : 1f,
                Loop = args.TryGetProperty("loop", out var lp) && lp.GetBoolean(),
                AutoPlay = args.TryGetProperty("auto_play", out var ap) && ap.GetBoolean(),
                ScenePath = args.TryGetProperty("scene_path", out var sp) ? sp.GetString() : null,
            };

            if (args.TryGetProperty("position", out var pos) && pos.ValueKind == JsonValueKind.Object)
            {
                if (pos.TryGetProperty("x", out var x)) req.PosX = (float)x.GetDouble();
                if (pos.TryGetProperty("y", out var y)) req.PosY = (float)y.GetDouble();
                if (pos.TryGetProperty("z", out var z)) req.PosZ = (float)z.GetDouble();
            }

            var result = await _dispatcher.RunOnMainThread(
                () => _soundImporter.ImportSound(req), ct);

            return IpcResponse.Ok(request.Id,
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(result, _compactJsonOptions)));
        }

        private string HandleGetWindowInfo()
        {
            // An engine in another process names its own window, or none: never this process's, which is not the engine.
            if (_capabilities is IEngineWindow other)
                return JsonSerializer.Serialize(new
                {
                    pid = other.ProcessId,
                    windowHandle = 0L,
                    windowTitle = other.WindowTitle ?? "",
                    windowTitlePrefix = other.WindowTitle ?? "",
                }, _jsonOptions);

            var process = System.Diagnostics.Process.GetCurrentProcess();
            process.Refresh();

            var handle = process.MainWindowHandle.ToInt64();
            return JsonSerializer.Serialize(new
            {
                pid = process.Id,
                windowHandle = handle,
                windowTitle = process.MainWindowTitle,
                // Used by the macOS OS-level fallback to disambiguate the engine's
                // main window from its other windows (e.g. inspector palettes).
                windowTitlePrefix = _capabilities.EngineName
            }, _jsonOptions);
        }

        private async Task<string> HandleNewScene(IpcRequest request, CancellationToken ct)
        {
            if (_sceneManager == null) return ErrorJson("Scene management not available on this engine.");
            var args = ParseArgs(request);
            bool twoD = !args.TryGetProperty("two_d", out var t) || t.GetBoolean();
            string? savePath = args.TryGetProperty("save_path", out var sp) ? sp.GetString() : null;
            return await _dispatcher.RunOnMainThread(
                () => JsonSerializer.Serialize(_sceneManager.NewScene(twoD, savePath), _compactJsonOptions), ct);
        }

        private async Task<string> HandleOpenScene(IpcRequest request, CancellationToken ct)
        {
            if (_sceneManager == null) return ErrorJson("Scene management not available on this engine.");
            var args = ParseArgs(request);
            var path = args.GetProperty("path").GetString()!;
            return await _dispatcher.RunOnMainThread(
                () => JsonSerializer.Serialize(_sceneManager.OpenScene(path), _compactJsonOptions), ct);
        }

        private async Task<string> HandleSaveScene(IpcRequest request, CancellationToken ct)
        {
            if (_sceneManager == null) return ErrorJson("Scene management not available on this engine.");
            var args = ParseArgs(request);
            string? path = args.TryGetProperty("path", out var p) ? p.GetString() : null;
            return await _dispatcher.RunOnMainThread(
                () => JsonSerializer.Serialize(_sceneManager.SaveScene(path), _compactJsonOptions), ct);
        }

        private async Task<string> HandleWriteScript(IpcRequest request, CancellationToken ct)
        {
            if (_editorContext == null)
                return ErrorJson("Editor context not available; cannot resolve the project path.");

            var args = ParseArgs(request);
            var rel = args.GetProperty("path").GetString()!;
            var content = args.TryGetProperty("content", out var c) ? (c.GetString() ?? "") : "";

            return await _dispatcher.RunOnMainThread(() =>
            {
                // GetProjectPath returns a directory on Unity/Godot but the .sln file on
                // Stride — normalize to a directory either way.
                var root = _editorContext.GetProjectPath();
                if (string.IsNullOrWhiteSpace(root))
                    throw new RequestFailure("write_script: the editor reports no project path, so there is nowhere to write.");
                if (System.IO.File.Exists(root))
                    root = System.IO.Path.GetDirectoryName(root) ?? root;
                root = System.IO.Path.GetFullPath(root);

                // Resolved before it is checked: "../../x.cs" and an absolute path wrote anywhere the editor could reach.
                var full = System.IO.Path.GetFullPath(System.IO.Path.IsPathRooted(rel)
                    ? rel
                    : System.IO.Path.Combine(root, rel));
                if (!IsInside(full, root))
                    throw new RequestFailure($"write_script refuses '{rel}': it resolves to {full}, outside the project at {root}.");

                var dir = System.IO.Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir))
                    System.IO.Directory.CreateDirectory(dir);
                System.IO.File.WriteAllText(full, content);

                return JsonSerializer.Serialize(new { written = true, path = full }, _compactJsonOptions);
            }, ct);
        }

        /// <summary>
        /// <paramref name="path"/> lies under <paramref name="root"/> (both full paths). The comparison ignores case where
        /// the file system does — Windows, and macOS by default — or an absolute path into the project typed in another case
        /// (c:\proj against C:\Proj) would be refused.
        /// </summary>
        private static bool IsInside(string path, string root)
        {
            var comparison = RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            var prefix = root.EndsWith(System.IO.Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                         || root.EndsWith(System.IO.Path.AltDirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? root
                : root + System.IO.Path.DirectorySeparatorChar;
            return path.StartsWith(prefix, comparison);
        }

        private async Task<string> HandleInspect(IpcRequest request, CancellationToken ct)
        {
            var args = ParseArgs(request);
            var target = args.GetProperty("target").GetString()!;
            var depth = args.TryGetProperty("depth", out var d) ? d.GetInt32() : 1;
            var includeMethods = args.TryGetProperty("include_methods", out var im) && im.GetBoolean();
            var filter = args.TryGetProperty("filter", out var f) ? f.GetString() : null;

            depth = Math.Min(depth, _config.MaxInspectionDepth);

            return await _dispatcher.RunOnMainThread(() =>
            {
                var node = _sceneGraph.GetNode(target);
                if (node == null)
                {
                    // A type name first, then an asset path: on Stride an asset at the root of a package has a bare URL
                    // ("Sphere", "Scene") that would otherwise shadow the type of the same name.
                    var type = _capabilities.ResolveType(target);
                    if (type != null)
                        return CapInspection(_inspector.InspectType(type, includeMethods, filter));
                    if (!target.StartsWith("/", StringComparison.Ordinal) && _assetSearch?.LoadAsset(target) is { } asset)
                        return CapInspection(WithWireValues(DescribeAsset(target, asset, depth, includeMethods, filter)));
                    return ErrorJson($"Object not found: {target}");
                }

                // The node's DECLARED surface first (the default depth): what the engine says this
                // node IS — the same catalog list-verbs show and set_property/call_method accept.
                // Reflection over UnderlyingObject described a different dialect: raw CLR members
                // nobody declared, none of the declared semantics (units, ranges, sentences), and
                // for engines whose node wraps a richer surface (a component'd GameObject, a
                // catalog-backed document node) it missed the real one — an agent could CALL but
                // not DISCOVER. Depth > 1 stays reflective on purpose: nested expansion is a
                // power ask the declared surface does not model.
                // A node in another process has nothing here to reflect on: its declared surface at any depth, asked
                // once, and a plug that fails to answer is an error the caller sees. Through DeclaredSurface a failed
                // node.methods dropped the properties too, without a word, and the plug was asked everything twice.
                if (node is IOpaqueNode)
                    return CapInspection(WithWireValues(Surface(node, includeMethods, filter)));

                if (depth == 1 && DeclaredSurface(node, includeMethods, filter) is { } declared)
                    return CapInspection(WithWireValues(declared));

                var result = _inspector.Inspect(node.UnderlyingObject, depth, includeMethods, filter);
                result.Path = node.Path;
                result.Components = node.GetComponents().ToList();
                result.ChildNames = ScenePaths.Segments(node.Children, c => c.Name);
                return CapInspection(WithWireValues(result));
            }, ct);
        }

        /// <summary>
        /// The property values of an inspection written by the engine's serializer — the form get_property returns.
        /// Engines hand the values out as they are (the Unity node gives a Vector3 as a Vector3), and System.Text.Json on
        /// its own followed Vector3.normalized, itself a Vector3, until it gave up at 64 levels: inspect failed on EVERY
        /// Unity GameObject, because every Transform has a position. A value the serializer cannot write becomes its
        /// text, so one odd property never costs the whole inspection.
        /// </summary>
        private InspectionResult WithWireValues(InspectionResult result)
        {
            ToWireValues(result.Properties);
            return result;
        }

        /// <summary>See <see cref="WithWireValues"/>: every reply that carries a node's property values goes through here.</summary>
        private List<PropertyDescriptor> ToWireValues(List<PropertyDescriptor> properties)
        {
            foreach (var property in properties)
            {
                if (property.Value == null || property.Value is string) continue;
                try { property.Value = _serializer.ObjectToJsonElement(property.Value); }
                catch { property.Value = property.Value.ToString(); }
            }
            return properties;
        }

        /// <summary>The inspection as the node's OWN declaration answers it, or null when the node
        /// declares nothing (or cannot answer) — then reflection is the only story there is. The
        /// filter matches like the reflective one (regex on names, case-insensitive); a filter that
        /// matches nothing still returns the (empty) declared result rather than silently switching
        /// dialect to reflection.</summary>
        private static InspectionResult? DeclaredSurface(ISceneNode node, bool includeMethods, string? filter)
        {
            try
            {
                var all = node.GetProperties().ToList();
                return all.Count == 0 ? null : Surface(node, includeMethods, filter, all);
            }
            catch
            {
                return null; // a node that cannot answer must not fail inspect — fall back
            }
        }

        /// <summary>What the node declares: its properties (read here unless given), components, children and, if asked, methods.</summary>
        private static InspectionResult Surface(ISceneNode node, bool includeMethods, string? filter,
            List<PropertyDescriptor>? properties = null)
        {
            bool Matches(string name) => filter == null ||
                System.Text.RegularExpressions.Regex.IsMatch(name, filter,
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var result = new InspectionResult
            {
                TypeName = node.TypeName,
                Path = node.Path,
                Properties = (properties ?? node.GetProperties().ToList()).Where(p => Matches(p.Name)).ToList(),
                Components = node.GetComponents().ToList(),
                ChildNames = ScenePaths.Segments(node.Children, c => c.Name),
            };
            if (includeMethods)
                result.Methods = node.GetMethods().Where(m => Matches(m.Name)).ToList();
            return result;
        }

        // Inspection of large objects/types can produce tens of thousands of tokens.
        // A truncated payload plus steering advice beats flooding the model context.
        private const int MaxInspectionChars = 30_000;

        /// <summary>
        /// The inspection as JSON within <see cref="MaxInspectionChars"/>. Past the cap the lists are shortened before
        /// serializing, and the reply says so ("truncated", the totals, how to narrow it): the text used to be cut at
        /// character 30,000 — mid-string, mid-object — and what reached the agent was not JSON any more.
        /// </summary>
        private string CapInspection(InspectionResult result)
        {
            var json = JsonSerializer.Serialize(result, _jsonOptions);
            if (json.Length <= MaxInspectionChars) return json;

            int properties = result.Properties.Count, methods = result.Methods?.Count ?? 0, children = result.ChildNames?.Count ?? 0;
            double share = (double)MaxInspectionChars / json.Length;
            while (true)
            {
                share = share < 0.01 ? 0 : share * 0.8;
                var trimmed = new InspectionResult
                {
                    TypeName = result.TypeName,
                    Path = result.Path,
                    Components = result.Components,
                    Properties = result.Properties.Take((int)(properties * share)).ToList(),
                    Methods = result.Methods?.Take((int)(methods * share)).ToList(),
                    ChildNames = result.ChildNames?.Take((int)(children * share)).ToList(),
                };
                trimmed.Summary =
                    $"Truncated: {trimmed.Properties.Count} of {properties} properties, {trimmed.Methods?.Count ?? 0} of {methods} methods, " +
                    $"{trimmed.ChildNames?.Count ?? 0} of {children} children. Narrow the inspection with 'filter' (regex on member names), " +
                    "lower 'depth', or omit 'include_methods'.";

                var reply = JsonSerializer.SerializeToNode(trimmed, _jsonOptions)!.AsObject();
                reply["truncated"] = true;
                reply["totalProperties"] = properties;
                reply["totalMethods"] = methods;
                reply["totalChildren"] = children;
                var text = reply.ToJsonString(_jsonOptions);
                if (text.Length <= MaxInspectionChars || share == 0) return text;
            }
        }

        private async Task<string> HandleGetProperty(IpcRequest request, CancellationToken ct)
        {
            var args = ParseArgs(request);
            var objectPath = args.GetProperty("object_path").GetString()!;
            var propertyPath = args.GetProperty("property_path").GetString()!;

            return await _dispatcher.RunOnMainThread(() =>
            {
                var node = _sceneGraph.GetNode(objectPath);
                if (node == null) return ErrorJson($"Object not found: {objectPath}");

                var value = node.GetProperty(propertyPath);
                var jsonValue = _serializer.ObjectToJsonElement(value);
                var result = new { path = objectPath, property = propertyPath, value = jsonValue };
                return JsonSerializer.Serialize(result, _jsonOptions);
            }, ct);
        }

        private async Task<string> HandleSetProperty(IpcRequest request, CancellationToken ct)
        {
            var args = ParseArgs(request);
            var objectPath = args.GetProperty("object_path").GetString()!;
            var propertyPath = args.GetProperty("property_path").GetString()!;
            var valueElement = args.GetProperty("value");

            return await _dispatcher.RunOnMainThread(() =>
            {
                var node = _sceneGraph.GetNode(objectPath)
                    ?? throw new RequestFailure($"Object not found: {objectPath}");

                node.SetProperty(propertyPath, ValueFor(node, propertyPath, valueElement));
                return $"Property '{propertyPath}' set successfully on {objectPath}";
            }, ct);
        }

        /// <summary>
        /// set_properties: every edit in one main-thread action, inside the engine's undo batch when it has one
        /// (<see cref="IUndoBatch"/>), so one Ctrl+Z takes them all back. An edit that fails is reported with its error and
        /// the others still apply, as create reports a property it could not set.
        /// </summary>
        private async Task<string> HandleSetProperties(IpcRequest request, CancellationToken ct)
        {
            var args = ParseArgs(request);
            if (!args.TryGetProperty("edits", out var editsElement) || editsElement.ValueKind != JsonValueKind.Array)
                throw new RequestFailure("set_properties needs 'edits': an array of {object_path, property_path, value}.");
            var edits = editsElement.EnumerateArray().Select(e => e.Clone()).ToList();
            if (edits.Count == 0)
                throw new RequestFailure("set_properties got no edits.");
            if (edits.Count > IpcConstants.Methods.MaxBatchEdits)
                throw new RequestFailure($"set_properties takes at most {IpcConstants.Methods.MaxBatchEdits} edits; got {edits.Count}. Split the batch, or use one execute script.");

            return await _dispatcher.RunOnMainThread(() =>
            {
                var results = new List<object>(edits.Count);
                var errors = new BatchErrors();
                int succeeded = 0;
                var name = edits.Count == 1 ? "MCP: Set 1 property" : $"MCP: Set {edits.Count} properties";
                using (_sceneGraph is IUndoBatch batch ? batch.BeginUndoBatch(name) : null)
                {
                    foreach (var edit in edits)
                    {
                        string? objectPath = null, propertyPath = null;
                        try
                        {
                            objectPath = edit.TryGetProperty("object_path", out var o) ? o.GetString() : null;
                            propertyPath = edit.TryGetProperty("property_path", out var p) ? p.GetString() : null;
                            if (string.IsNullOrEmpty(objectPath) || string.IsNullOrEmpty(propertyPath) || !edit.TryGetProperty("value", out var value))
                                throw new RequestFailure("each edit needs object_path, property_path and value");
                            var node = _sceneGraph.GetNode(objectPath!) ?? throw new RequestFailure($"Object not found: {objectPath}");
                            node.SetProperty(propertyPath!, ValueFor(node, propertyPath!, value));
                            succeeded++;
                            results.Add(new { object_path = objectPath, property_path = propertyPath, ok = true });
                        }
                        catch (Exception ex)
                        {
                            var cause = ex is System.Reflection.TargetInvocationException { InnerException: { } inner } ? inner : ex;
                            var error = errors.Report(cause is RequestFailure ? cause.Message : $"{cause.GetType().Name}: {cause.Message}", results.Count);
                            results.Add(new { object_path = objectPath, property_path = propertyPath, ok = false, error });
                        }
                    }
                }
                return JsonSerializer.Serialize(new { succeeded, failed = edits.Count - succeeded, results }, _compactJsonOptions);
            }, ct);
        }

        /// <summary>
        /// An asset for inspect: through reflection, or, when the engine hands over a view of it (a name → value map: a
        /// material's shader properties, a prefab's components), that view's entries as its properties.
        /// </summary>
        private InspectionResult DescribeAsset(string path, object asset, int depth, bool includeMethods, string? filter)
        {
            if (asset is IDictionary<string, object?> view)
            {
                var regex = string.IsNullOrEmpty(filter) ? null : new System.Text.RegularExpressions.Regex(filter!, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                return new InspectionResult
                {
                    Path = path,
                    TypeName = "asset",
                    Properties = view.Where(e => regex == null || regex.IsMatch(e.Key))
                        .Select(e => new PropertyDescriptor { Name = e.Key, TypeName = e.Value?.GetType().Name ?? "null", CanRead = true, CanWrite = false, Value = e.Value })
                        .ToList(),
                };
            }
            var described = _inspector.Inspect(asset, depth, includeMethods, filter);
            described.Path = path;
            return described;
        }

        /// <summary>search_assets: the project's assets by name and type, from the engine's own asset database.</summary>
        private async Task<string> HandleSearchAssets(IpcRequest request, CancellationToken ct)
        {
            if (_assetSearch == null)
                throw new RequestFailure("This engine's plugin cannot search its assets.", IpcConstants.ErrorCodes.NotSupported);
            var args = ParseArgs(request);
            var query = args.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.String ? q.GetString() ?? "" : "";
            var type = args.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            var max = args.TryGetProperty("max_results", out var m) && m.ValueKind == JsonValueKind.Number && m.TryGetInt32(out var n) ? n : 50;
            max = Math.Max(1, Math.Min(max, _config.MaxQueryResults));

            return await _dispatcher.RunOnMainThread(() =>
            {
                // One more than asked: whether there are more is worth saying, or a capped list reads as all of them.
                var found = _assetSearch.Search(query, string.IsNullOrWhiteSpace(type) ? null : type!.Trim(), max + 1);
                return JsonSerializer.Serialize(new
                {
                    assets = found.Take(max).Select(a => new { path = a.Path, name = a.Name, type = a.TypeName }),
                    truncated = found.Count > max,
                }, _compactJsonOptions);
            }, ct);
        }

        /// <summary>
        /// The value set_property and create hand the node: typed when the node's object declares the member, otherwise
        /// its JSON text, which the node converts once it has found the member (a Unity component's, through
        /// PropertyPathResolver). A JSON null is null — it used to go on as its text, "", so a reference could not be
        /// cleared: "" is not a Material.
        /// </summary>
        private object? ValueFor(ISceneNode node, string propertyPath, JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Undefined)
                return null;
            if (node is IOpaqueNode) return value.Clone();
            var targetType = _pathResolver.GetTargetType(node.UnderlyingObject.GetType(), propertyPath);
            if (targetType != null)
                return _serializer.JsonElementToObject(value, targetType);
            return value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
        }

        private async Task<string> HandleCallMethod(IpcRequest request, CancellationToken ct)
        {
            var args = ParseArgs(request);
            var target = args.GetProperty("target").GetString()!;
            var methodName = args.GetProperty("method").GetString()!;
            object?[]? methodArgs = null;

            // Scalars go on as the CLR values every ISceneNode has always received (string, double, bool, null), and an
            // object or array as its JsonElement; the invoker converts each to the parameter it lands on. Kept that way
            // for adapters outside this repository, which may coerce an argument with Convert.ToSingle and friends: a
            // JsonElement does not satisfy those. What used to fail happened after this point — a vector given as an object
            // reached the method as text, a StringName parameter (Godot's AnimationPlayer.Play("walk")) had no conversion
            // from a string, an enum could not be given by name, "0.5" was parsed in the editor's culture.
            if (args.TryGetProperty("args", out var argsArray) && argsArray.ValueKind == JsonValueKind.Array)
                methodArgs = argsArray.EnumerateArray()
                    .Select(item => item.ValueKind switch
                    {
                        JsonValueKind.Null => null,
                        JsonValueKind.String => item.GetString(),
                        JsonValueKind.Number => item.GetDouble(),
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        _ => (object?)item.Clone(),
                    })
                    .ToArray();

            return await _dispatcher.RunOnMainThread(() =>
            {
                var node = _sceneGraph.GetNode(target);
                if (node != null)
                {
                    var result = node.CallMethod(methodName, methodArgs);
                    return result != null
                        ? JsonSerializer.Serialize(new { result = _serializer.ObjectToJsonElement(result) }, _jsonOptions)
                        : "{\"result\": null}";
                }

                var type = _capabilities.ResolveType(target);
                if (type != null)
                {
                    var result = _methodInvoker.InvokeStatic(type, methodName, methodArgs);
                    return result != null
                        ? JsonSerializer.Serialize(new { result = _serializer.ObjectToJsonElement(result) }, _jsonOptions)
                        : "{\"result\": null}";
                }

                return ErrorJson($"Target not found: {target}");
            }, ct);
        }

        private async Task<string> HandleQuery(IpcRequest request, CancellationToken ct)
        {
            var args = ParseArgs(request);
            var filter = new QueryFilter
            {
                TypeFilter = args.TryGetProperty("type_filter", out var tf) ? tf.GetString() : null,
                NamePattern = args.TryGetProperty("name_pattern", out var np) ? np.GetString() : null,
                Tag = args.TryGetProperty("tag", out var t) ? t.GetString() : null,
                MaxResults = args.TryGetProperty("max_results", out var mr) ? mr.GetInt32() : _config.MaxQueryResults,
                IncludeInactive = !args.TryGetProperty("include_inactive", out var ia) || ia.ValueKind != JsonValueKind.False,
            };

            filter.MaxResults = Math.Min(filter.MaxResults, _config.MaxQueryResults);

            // property_filter was in the schema and the description while nothing read it — no engine implements
            // QueryFilter.PropertyFilter — so a query for a value an object lacked answered with that object. It is
            // applied here, for every engine, through get_property: the engine query runs uncapped and the cap is
            // applied to what survives, or the first max_results by name would be all the filter ever saw.
            var propertyFilter = args.TryGetProperty("property_filter", out var pf) && pf.ValueKind == JsonValueKind.Object
                ? pf.EnumerateObject().Select(p => (path: p.Name, expected: p.Value.Clone())).ToList()
                : null;
            int maxResults = filter.MaxResults;
            if (propertyFilter != null && propertyFilter.Count > 0) filter.MaxResults = int.MaxValue;

            return await _dispatcher.RunOnMainThread(() =>
            {
                var results = _sceneGraph.Query(filter)
                    .Where(n => propertyFilter == null || propertyFilter.All(f => PropertyMatches(n, f.path, f.expected)))
                    .Take(maxResults)
                    .Select(n => new { path = n.Path, type = n.TypeName, name = n.Name })
                    .ToList();
                return JsonSerializer.Serialize(results, _jsonOptions);
            }, ct);
        }

        private const double QueryNumberTolerance = 1e-4;

        /// <summary>A node's property equals the filter's value: missing or unreadable is no match.</summary>
        private bool PropertyMatches(ISceneNode node, string path, JsonElement expected)
        {
            try { return JsonMatches(_serializer.ObjectToJsonElement(node.GetProperty(path)), expected); }
            catch { return false; }
        }

        /// <summary>
        /// Numbers within <see cref="QueryNumberTolerance"/> (a float written to JSON is not the decimal that was typed),
        /// strings and enum names without case, and an object on the members the filter gives ({"y":0} matches any
        /// position on the ground).
        /// </summary>
        private static bool JsonMatches(JsonElement actual, JsonElement expected)
        {
            switch (expected.ValueKind)
            {
                case JsonValueKind.Number:
                    return actual.ValueKind == JsonValueKind.Number && Math.Abs(actual.GetDouble() - expected.GetDouble()) <= QueryNumberTolerance;
                case JsonValueKind.String:
                    return actual.ValueKind == JsonValueKind.String
                        && string.Equals(actual.GetString(), expected.GetString(), StringComparison.OrdinalIgnoreCase);
                case JsonValueKind.True:
                case JsonValueKind.False:
                case JsonValueKind.Null:
                    return actual.ValueKind == expected.ValueKind;
                case JsonValueKind.Object:
                    if (actual.ValueKind != JsonValueKind.Object) return false;
                    foreach (var member in expected.EnumerateObject())
                    {
                        bool matched = false;
                        foreach (var candidate in actual.EnumerateObject())
                        {
                            if (!string.Equals(candidate.Name, member.Name, StringComparison.OrdinalIgnoreCase)) continue;
                            matched = JsonMatches(candidate.Value, member.Value);
                            break;
                        }
                        if (!matched) return false;
                    }
                    return true;
                case JsonValueKind.Array:
                    if (actual.ValueKind != JsonValueKind.Array || actual.GetArrayLength() != expected.GetArrayLength()) return false;
                    return actual.EnumerateArray().Zip(expected.EnumerateArray(), JsonMatches).All(match => match);
                default:
                    return false;
            }
        }

        private async Task<string> HandleCreate(IpcRequest request, CancellationToken ct)
        {
            var args = ParseArgs(request);
            var type = args.GetProperty("type").GetString()!;
            var name = args.TryGetProperty("name", out var n) ? n.GetString() : null;
            var parentPath = args.TryGetProperty("parent_path", out var pp) ? pp.GetString() : null;

            return await _dispatcher.RunOnMainThread(() =>
            {
                var node = _sceneGraph.CreateNode(type, name, parentPath);

                // The object exists by now, so a property that does not take is reported, not fatal. It used to be
                // swallowed: create answered "created" with the position or colour it was given silently missing.
                var propertyErrors = new List<object>();
                if (args.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in props.EnumerateObject())
                    {
                        try
                        {
                            node.SetProperty(prop.Name, ValueFor(node, prop.Name, prop.Value));
                        }
                        catch (Exception ex)
                        {
                            var cause = ex is System.Reflection.TargetInvocationException { InnerException: { } inner } ? inner : ex;
                            propertyErrors.Add(new { property = prop.Name, error = $"{cause.GetType().Name}: {cause.Message}" });
                        }
                    }
                }

                return JsonSerializer.Serialize(new
                {
                    created = true,
                    path = node.Path,
                    type = node.TypeName,
                    name = node.Name,
                    property_errors = propertyErrors.Count > 0 ? propertyErrors : null
                }, _compactJsonOptions);
            }, ct);
        }

        private async Task<string> HandleDelete(IpcRequest request, CancellationToken ct)
        {
            var args = ParseArgs(request);
            var objectPath = args.GetProperty("object_path").GetString()!;
            var recursive = !args.TryGetProperty("recursive", out var r) || r.GetBoolean();

            return await _dispatcher.RunOnMainThread(() =>
            {
                var deleted = _sceneGraph.DeleteNode(objectPath, recursive);
                return JsonSerializer.Serialize(new { deleted, path = objectPath }, _jsonOptions);
            }, ct);
        }

        private async Task<string> HandleGetSceneHierarchy(CancellationToken ct)
        {
            return await _dispatcher.RunOnMainThread(() =>
            {
                var totalNodes = _sceneGraph.GetTotalNodeCount();
                var roots = _sceneGraph.GetRootNodes().ToList();

                if (totalNodes > 500)
                {
                    var typeGroups = new Dictionary<string, int>();
                    CountTypes(roots, typeGroups, 0, 3);
                    var types = string.Join(", ", typeGroups.Select(kv => $"{kv.Key}: {kv.Value}"));
                    return $"Scene: {totalNodes} nodes. Types: {types}.\nUse 'query' with filters to narrow down.";
                }

                return RenderTree(roots, 0);
            }, ct);
        }

        private string HandleGetProjectInfo()
        {
            var lines = new List<string>
            {
                $"Engine: {_capabilities.EngineName} {_capabilities.EngineVersion}"
            };

            if (_editorContext != null)
            {
                lines.Add($"Project: {_editorContext.GetProjectPath()}");
                lines.Add($"Scene: {_editorContext.GetCurrentScenePath() ?? "(none)"}");
                lines.Add($"Mode: {(_editorContext.IsEditorMode ? "Editor" : "Runtime")}");
                if (_editorContext is IEditingStage stage && stage.CurrentStage is { } current)
                    lines.Add($"Editing: {current} (scene paths start at its root)");
            }

            return string.Join("\n", lines);
        }

        private string HandleGetRecentLogs()
        {
            if (_editorContext == null) return "(Editor context not available)";

            var logs = _editorContext.GetRecentLogs(50);
            return string.Join("\n", logs.Select(l =>
                $"[{l.Timestamp:HH:mm:ss}] [{l.Level}] {l.Message}"));
        }

        private string HandleGetEngineTypes()
        {
            return string.Join("\n", _capabilities.GetRegisteredTypeNames().Select(t => $"- {t}"));
        }

        private async Task<string> HandleRefreshScripts(IpcRequest request, CancellationToken ct)
        {
            if (_compilationSupport == null)
                return "{\"error\": \"Compilation support not available\"}";

            var args = ParseArgs(request);
            var waitForCompletion = !args.TryGetProperty("wait_for_completion", out var w) || w.GetBoolean();

            var before = await _dispatcher.RunOnMainThread(() =>
            {
                var status = _compilationSupport.GetCompilationStatus();
                _compilationSupport.RequestRecompile();
                return status;
            }, ct);

            if (!waitForCompletion)
                return "Recompilation requested (not waiting). Call get_compile_errors once the editor finishes.";

            // Compilation runs on the editor loop; poll from this background thread.
            // If the compile SUCCEEDS the engine does a domain reload and this
            // connection dies before a response can be sent — the MCP server detects
            // the drop, waits for reconnection and reports the outcome itself.
            // Completing this loop therefore means: errors (no reload happened),
            // or nothing to compile.
            var sawCompiling = false;
            var startGraceDeadline = DateTime.UtcNow.AddSeconds(10);
            var deadline = DateTime.UtcNow.AddSeconds(150);

            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
                var status = await _dispatcher.RunOnMainThread(
                    () => _compilationSupport.GetCompilationStatus(), ct);

                if (status.IsCompiling)
                {
                    sawCompiling = true;
                    continue;
                }

                if (status.IsImporting)
                {
                    // Asset pipeline workers still importing; compilation may start
                    // only once they finish — keep the no-op grace window open.
                    startGraceDeadline = DateTime.UtcNow.AddSeconds(10);
                    continue;
                }

                if (sawCompiling || status.LastCompileTime != before.LastCompileTime)
                    break; // a compile ran and finished without a domain reload

                if (DateTime.UtcNow > startGraceDeadline)
                    return "No script changes detected — nothing to compile. Compile state unchanged since " +
                           $"{before.LastCompileTime} ({(before.LastCompileSucceeded ? "SUCCESS" : "FAILED")}, " +
                           $"{before.ErrorCount} errors, {before.WarningCount} warnings).";
            }

            return await _dispatcher.RunOnMainThread(
                () => BuildCompileReport(_compilationSupport, errorsOnly: false), ct);
        }

        private static string BuildCompileReport(ICompilationSupport compilationSupport, bool errorsOnly)
        {
            const int maxWarnings = 10;

            var status = compilationSupport.GetCompilationStatus();
            var messages = compilationSupport.GetCompileMessages().ToList();
            var errors = messages.Where(m => m.Type == CompileMessageType.Error).ToList();
            var warnings = messages.Where(m => m.Type == CompileMessageType.Warning).ToList();

            // "never" is what the three adapters report when no compile ran since the plugin started (Unity reconciles a
            // project that already failed before it loaded, and says so). Printed as "SUCCEEDED at never" it read as a
            // verdict on a compile that did not happen.
            var header = string.Equals(status.LastCompileTime, "never", StringComparison.Ordinal)
                ? "No compile since the plugin started"
                : $"Compilation {(status.LastCompileSucceeded ? "SUCCEEDED" : "FAILED")} at {status.LastCompileTime}";

            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"{header}: {errors.Count} error(s), {warnings.Count} warning(s).");

            foreach (var err in errors)
                sb.AppendLine(FormatCompileMessage(err, "error"));

            if (!errorsOnly && warnings.Count > 0)
            {
                foreach (var warn in warnings.Take(maxWarnings))
                    sb.AppendLine(FormatCompileMessage(warn, "warning"));
                if (warnings.Count > maxWarnings)
                    sb.AppendLine($"(+{warnings.Count - maxWarnings} more warnings)");
            }

            return sb.ToString().TrimEnd();
        }

        private static string FormatCompileMessage(CompileMessage m, string severity)
        {
            // Unity's CompilerMessage.message usually already embeds
            // "file(line,col): severity CSxxxx:" — don't print the location twice.
            if (!string.IsNullOrEmpty(m.File) &&
                m.Message.StartsWith(m.File, StringComparison.OrdinalIgnoreCase))
                return m.Message;
            return $"{m.File}({m.Line},{m.Column}): {severity}: {m.Message}";
        }

        private async Task<string> HandleGetCompileStatus(CancellationToken ct)
        {
            if (_compilationSupport == null)
                return "(Compilation support not available)";

            return await _dispatcher.RunOnMainThread(() =>
            {
                var status = _compilationSupport.GetCompilationStatus();
                return JsonSerializer.Serialize(status, _jsonOptions);
            }, ct);
        }

        private async Task<string> HandleGetCompileErrors(IpcRequest request, CancellationToken ct)
        {
            if (_compilationSupport == null)
                return "{\"error\": \"Compilation support not available\"}";

            var args = ParseArgs(request);
            var errorsOnly = args.TryGetProperty("errors_only", out var eo) && eo.GetBoolean();

            return await _dispatcher.RunOnMainThread(
                () => BuildCompileReport(_compilationSupport, errorsOnly), ct);
        }

        private string HandleGetConsoleLogs(IpcRequest request)
        {
            if (_editorContext == null) return "(Editor context not available)";

            var args = ParseArgs(request);
            var count = args.TryGetProperty("count", out var c) ? c.GetInt32() : 50;
            var levelFilter = args.TryGetProperty("level_filter", out var lf) ? lf.GetString() : "all";
            var search = args.TryGetProperty("search", out var s) ? s.GetString() : null;

            // An unknown level used to switch the level filter off without a word: "errors" answered every entry as a
            // match. A plural reads as its level; anything else is refused, naming the levels there are.
            var level = (levelFilter ?? "").Trim().ToLowerInvariant();
            if (level.EndsWith("s")) level = level.Substring(0, level.Length - 1);
            LogLevel? filterLevel = level switch
            {
                "" => null,
                "all" => null,
                "error" => LogLevel.Error,
                "warning" => LogLevel.Warning,
                "info" => LogLevel.Info,
                "debug" => LogLevel.Debug,
                _ => throw new ArgumentException($"Unknown level_filter '{levelFilter}': use error, warning, info, debug or all")
            };

            // Filter the WHOLE buffer, then keep the last `count` matches. Taking the last `count` entries first and
            // filtering afterwards answered "(No matching log entries)" for any warning older than `count` lines, which
            // made a filtered query look like proof that nothing had happened.
            var buffer = _editorContext.GetRecentLogs(int.MaxValue).ToList();
            IEnumerable<LogEntry> logs = buffer;

            if (filterLevel.HasValue)
                logs = logs.Where(l => l.Level == filterLevel.Value);

            if (!string.IsNullOrEmpty(search))
                logs = logs.Where(l => l.Message.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0);

            var entries = logs.TakeLast(Math.Max(0, count)).ToList();
            // An empty answer says how far back the search went: the engine keeps only its last few hundred entries,
            // and a bare "no matches" reads as "it never happened" even for a warning that has already scrolled out.
            if (entries.Count == 0)
                return buffer.Count == 0
                    ? "(No matching log entries: the console buffer is empty)"
                    : $"(No matching log entries in the last {buffer.Count} console entries, since {buffer[0].Timestamp:HH:mm:ss})";

            var sb = new System.Text.StringBuilder();
            foreach (var entry in entries)
            {
                sb.Append($"[{entry.Timestamp:HH:mm:ss}] [{entry.Level}] {entry.Message}");
                if (entry.Level == LogLevel.Error && !string.IsNullOrEmpty(entry.StackTrace))
                    sb.Append($"\n  Stack: {entry.StackTrace.Split('\n')[0]}");
                sb.AppendLine();
            }
            return sb.ToString();
        }

        private string HandleClearConsole()
        {
            return "Console state noted. (Logs are retained in buffer for AI access)";
        }

        private async Task<string> HandleSelectObject(IpcRequest request, CancellationToken ct)
        {
            if (_editorContext == null)
                return "{\"error\": \"Editor context not available\"}";

            var args = ParseArgs(request);
            var objectPath = args.GetProperty("object_path").GetString()!;

            return await _dispatcher.RunOnMainThread(() =>
            {
                var node = _sceneGraph.GetNode(objectPath);
                if (node == null)
                    return ErrorJson($"Object not found: {objectPath}");

                _editorContext.SetSelection(objectPath);

                var components = node.GetComponents().ToList();
                var compList = string.Join(", ", components.Select(c => c.Name));

                return JsonSerializer.Serialize(new
                {
                    selected = true,
                    path = node.Path,
                    name = node.Name,
                    components = components
                }, _jsonOptions);
            }, ct);
        }

        private async Task<string> HandleGetSelection(CancellationToken ct)
        {
            if (_editorContext == null)
                return "{\"error\": \"Editor context not available\"}";

            return await _dispatcher.RunOnMainThread(() =>
            {
                var selectedPath = _editorContext.GetSelectedObjectPath();
                if (selectedPath == null)
                    return "{\"selected\": false, \"message\": \"Nothing selected\"}";

                var node = _sceneGraph.GetNode(selectedPath);
                if (node == null)
                    return "{\"selected\": false, \"message\": \"Selection is not a scene object\"}";

                const int MaxSelectionProperties = 20; // context economy: a fat node would flood the reply
                var components = node.GetComponents().ToList();
                var all = node.GetProperties().ToList();
                var properties = ToWireValues(all.Take(MaxSelectionProperties).ToList());

                return JsonSerializer.Serialize(new
                {
                    selected = true,
                    path = node.Path,
                    name = node.Name,
                    type = node.TypeName,
                    components = components,
                    properties = properties,
                    // Silent truncation reads as "that is all there is" — say what was cut and how
                    // to reach it (the same courtesy the compile output pays its warnings).
                    truncatedProperties = all.Count > properties.Count
                        ? $"showing {properties.Count} of {all.Count} properties — read the rest by name with get_property, or use inspect"
                        : null,
                    childCount = node.Children.Count(),
                    childNames = ScenePaths.Segments(node.Children, c => c.Name)
                }, _jsonOptions);
            }, ct);
        }

        private async Task<string> HandleExecute(IpcRequest request, CancellationToken ct)
        {
            // The switch existed and nothing read it: a plugin that turned execute off still ran every script.
            if (!_config.EnableExecuteTool)
                throw new RequestFailure("Code execution is disabled by the editor plugin configuration.", "FORBIDDEN");

            if (_codeExecutor == null)
                return JsonSerializer.Serialize(new { success = false, error = "Code execution not available. Engine plugin does not provide an ICodeExecutor." }, _jsonOptions);

            var args = ParseArgs(request);
            var code = args.GetProperty("code").GetString()!;
            var timeoutMs = args.TryGetProperty("timeout_ms", out var t) ? t.GetInt32() : 5000;

            var result = await _codeExecutor.Execute(code, timeoutMs, ct);

            return JsonSerializer.Serialize(new
            {
                success = result.Success,
                returnValue = result.ReturnValue,
                output = string.IsNullOrEmpty(result.Output) ? null : result.Output,
                error = string.IsNullOrEmpty(result.Error) ? null : result.Error,
                elapsedMs = Math.Round(result.ElapsedMs, 1)
            }, _compactJsonOptions);
        }

        /// <summary>
        /// The probes of sample_state, assert_state and playtest on an engine whose execute is not C#: {"values":[{"value":
        /// ...} or {"error":"..."}, one per expression]}. Held back by the same switch as execute, since an expression
        /// can do what a script does.
        /// </summary>
        private async Task<string> HandleEvaluate(IpcRequest request, CancellationToken ct)
        {
            if (!_config.EnableExecuteTool)
                throw new RequestFailure("Code execution is disabled by the editor plugin configuration.", "FORBIDDEN");
            if (!(_codeExecutor is IExpressionEvaluator evaluator))
                throw new RequestFailure("This engine evaluates no expressions: it runs no code and declared no probes. Read it with get_property.",
                    IpcConstants.ErrorCodes.NotSupported);

            var args = ParseArgs(request);
            var expressions = args.TryGetProperty("expressions", out var e) && e.ValueKind == JsonValueKind.Array
                ? e.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : "").ToList()
                : new List<string>();
            var timeoutMs = args.TryGetProperty("timeout_ms", out var t) && t.TryGetInt32(out var ti) ? ti : 3000;

            var values = await evaluator.Evaluate(expressions, timeoutMs, ct);
            return JsonSerializer.Serialize(new
            {
                values = values.Select(v => v.Error != null
                    ? (object)new { error = v.Error }
                    : new { value = v.Value ?? JsonSerializer.SerializeToElement<object?>(null) }),
            }, _compactJsonOptions);
        }

        private async Task<string> HandleListPlatforms(CancellationToken ct)
        {
            if (_buildManager == null) return BuildNotSupportedJson();
            return await _dispatcher.RunOnMainThread(() =>
                JsonSerializer.Serialize(new { platforms = _buildManager.GetPlatforms() }, _jsonOptions), ct);
        }

        private async Task<string> HandleGetPlatformSettings(IpcRequest request, CancellationToken ct)
        {
            if (_buildManager == null) return BuildNotSupportedJson();
            var args = ParseArgs(request);
            var platform = args.GetProperty("platform").GetString()!;
            return await _dispatcher.RunOnMainThread(() =>
                JsonSerializer.Serialize(_buildManager.GetPlatformSettings(platform), _compactJsonOptions), ct);
        }

        private async Task<string> HandleSetPlatformSettings(IpcRequest request, CancellationToken ct)
        {
            if (_buildManager == null) return BuildNotSupportedJson();
            var args = ParseArgs(request);
            var platform = args.GetProperty("platform").GetString()!;
            var values = new Dictionary<string, string>();
            if (args.TryGetProperty("settings", out var s) && s.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in s.EnumerateObject())
                    values[p.Name] = p.Value.ValueKind == JsonValueKind.String
                        ? (p.Value.GetString() ?? "")
                        : p.Value.GetRawText();
            }
            return await _dispatcher.RunOnMainThread(() =>
                JsonSerializer.Serialize(_buildManager.SetPlatformSettings(platform, values), _compactJsonOptions), ct);
        }

        private async Task<string> HandleSwitchBuildTarget(IpcRequest request, CancellationToken ct)
        {
            if (_buildManager == null) return BuildNotSupportedJson();
            var args = ParseArgs(request);
            var platform = args.GetProperty("platform").GetString()!;
            return await _dispatcher.RunOnMainThread(() =>
                JsonSerializer.Serialize(_buildManager.SwitchPlatform(platform), _compactJsonOptions), ct);
        }

        // Off the main thread, not dispatched to it: answering it must not wait behind the work it cancels.
        private IpcResponse HandleCancelRequest(IpcRequest request, object connection)
        {
            var args = ParseArgs(request);
            if (!args.TryGetProperty("id", out var idElement) || !idElement.TryGetInt32(out var id))
                return IpcResponse.Fail(request.Id, "cancel_request needs the id of the request to cancel.");
            var key = (connection, id);
            bool running = _cancellable.TryGetValue(key, out var source);
            if (running)
            {
                try { source!.Cancel(); } catch (ObjectDisposedException) { running = false; }
            }
            else
            {
                var now = DateTime.UtcNow;
                foreach (var old in _earlyCancels.Where(e => now - e.Value > EarlyCancelMemory).Select(e => e.Key).ToList())
                    _earlyCancels.TryRemove(old, out _);
                _earlyCancels[key] = now;
            }
            return IpcResponse.Ok(request.Id, Encoding.UTF8.GetBytes(running ? "{\"cancelled\":true}" : "{\"cancelled\":false}"));
        }

        private async Task<string> HandleBuildPlayer(IpcRequest request, (object connection, int id) key, CancellationToken ct)
        {
            if (_buildManager == null) return BuildNotSupportedJson();
            var args = ParseArgs(request);
            var req = new BuildRequest
            {
                Platform = args.GetProperty("platform").GetString()!,
                OutputPath = args.GetProperty("output_path").GetString()!,
                Development = args.TryGetProperty("development", out var dev) && dev.GetBoolean(),
                Scenes = args.TryGetProperty("scenes", out var sc) && sc.ValueKind == JsonValueKind.Array
                    ? sc.EnumerateArray().Select(e => e.GetString() ?? "").Where(x => x.Length > 0).ToArray()
                    : null
            };
            if (_buildManager is IAsyncBuildManager asyncBuild)
            {
                // Off the main thread: the editor stays usable while the build runs, and cancel_request can stop it.
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _cancellable[key] = cancel;
                if (_earlyCancels.TryRemove(key, out _)) cancel.Cancel();
                try
                {
                    return JsonSerializer.Serialize(await asyncBuild.BuildAsync(req, cancel.Token).ConfigureAwait(false), _compactJsonOptions);
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                {
                    return JsonSerializer.Serialize(new BuildResult
                    {
                        Success = false,
                        Error = "The build was cancelled; a build process that had started was stopped.",
                    }, _compactJsonOptions);
                }
                finally
                {
                    // Only this entry: a request with the same key registered since is not this one's to remove.
                    ((ICollection<KeyValuePair<(object, int), CancellationTokenSource>>)_cancellable)
                        .Remove(new KeyValuePair<(object, int), CancellationTokenSource>(key, cancel));
                }
            }
            return await _dispatcher.RunOnMainThread(() =>
                JsonSerializer.Serialize(_buildManager.Build(req), _compactJsonOptions), ct);
        }

        private string BuildNotSupportedJson()
            => JsonSerializer.Serialize(new
            {
                error = "Platform/build operations not available. Engine plugin does not provide an IBuildManager."
            }, _jsonOptions);

        // ---- Runtime loop: play control (IPlayModeController) ----

        private async Task<string> HandleGetPlayState(CancellationToken ct)
        {
            if (_playModeController == null) return PlayNotSupportedJson();
            return await _dispatcher.RunOnMainThread(
                () => JsonSerializer.Serialize(_playModeController.GetState(), _compactJsonOptions), ct);
        }

        private async Task<string> HandleEnterPlay(CancellationToken ct)
        {
            if (_playModeController == null) return PlayNotSupportedJson();
            return await _dispatcher.RunOnMainThread(
                () => JsonSerializer.Serialize(_playModeController.EnterPlay(), _compactJsonOptions), ct);
        }

        private async Task<string> HandleExitPlay(CancellationToken ct)
        {
            if (_playModeController == null) return PlayNotSupportedJson();
            return await _dispatcher.RunOnMainThread(
                () => JsonSerializer.Serialize(_playModeController.ExitPlay(), _compactJsonOptions), ct);
        }

        private async Task<string> HandleSetPlayPause(IpcRequest request, CancellationToken ct)
        {
            if (_playModeController == null) return PlayNotSupportedJson();
            var args = ParseArgs(request);
            bool paused = !args.TryGetProperty("paused", out var p) || p.GetBoolean();
            return await _dispatcher.RunOnMainThread(
                () => JsonSerializer.Serialize(_playModeController.SetPaused(paused), _compactJsonOptions), ct);
        }

        private async Task<string> HandlePlayStep(IpcRequest request, CancellationToken ct)
        {
            if (_playModeController == null) return PlayNotSupportedJson();
            var args = ParseArgs(request);
            int frames = args.TryGetProperty("frames", out var f) && f.ValueKind == JsonValueKind.Number
                ? f.GetInt32() : 1;
            return await _dispatcher.RunOnMainThread(
                () => JsonSerializer.Serialize(_playModeController.Step(frames), _compactJsonOptions), ct);
        }

        private string PlayNotSupportedJson()
            => JsonSerializer.Serialize(new PlayState
            {
                Supported = false,
                Error = "Play mode control not available. Engine plugin does not provide an IPlayModeController."
            }, _compactJsonOptions);

        // ---- Runtime loop: input injection (IInputSimulator) ----
        // Returns InputResult JSON; Supported=false signals the server to try its
        // OS-level input fallback (mirrors the take_screenshot hybrid).

        private async Task<string> HandleSendInput(IpcRequest request, CancellationToken ct)
        {
            if (_inputSimulator == null)
                return JsonSerializer.Serialize(new InputResult
                {
                    Supported = false,
                    Error = "Engine plugin does not provide an IInputSimulator."
                }, _compactJsonOptions);

            var events = ParseInputEvents(ParseArgs(request));
            if (events.Count == 0)
                return JsonSerializer.Serialize(new InputResult
                {
                    Supported = true,
                    Success = false,
                    Error = "No input events supplied ('events' array is empty)."
                }, _compactJsonOptions);

            var result = await _dispatcher.RunOnMainThread(() => _inputSimulator.SendInput(events), ct);
            return JsonSerializer.Serialize(result, _compactJsonOptions);
        }

        private static List<InputEvent> ParseInputEvents(JsonElement args)
        {
            var list = new List<InputEvent>();
            if (!args.TryGetProperty("events", out var evs) || evs.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var e in evs.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                bool hasPressed = e.TryGetProperty("pressed", out var pr)
                                  && (pr.ValueKind == JsonValueKind.True || pr.ValueKind == JsonValueKind.False);
                var ev = new InputEvent
                {
                    Type = e.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? (t.GetString() ?? "key") : "key",
                    Key = e.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null,
                    Button = e.TryGetProperty("button", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null,
                    Action = e.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null,
                    Pressed = !hasPressed || pr.GetBoolean(),
                    X = e.TryGetProperty("x", out var x) && x.ValueKind == JsonValueKind.Number ? x.GetDouble() : 0,
                    Y = e.TryGetProperty("y", out var y) && y.ValueKind == JsonValueKind.Number ? y.GetDouble() : 0,
                    HoldMs = e.TryGetProperty("hold_ms", out var h) && h.ValueKind == JsonValueKind.Number ? h.GetDouble() : 0,
                };
                // Neither 'pressed' nor 'hold_ms': a tap, as on the server's OS-level path. A bare
                // event used to be a press with no release, and the key stayed down in the game.
                bool pressable = ev.Type != "mouse_move" && ev.Type != "action";
                if (pressable && !hasPressed && ev.HoldMs <= 0) ev.HoldMs = 40;
                list.Add(ev);
            }
            return list;
        }

        // Error payloads must go through the serializer: paths/names coming from
        // the model can contain quotes or backslashes that would break
        // string-interpolated JSON.
        private string ErrorJson(string message)
            => JsonSerializer.Serialize(new { error = message }, _jsonOptions);

        private static JsonElement ParseArgs(IpcRequest request)
        {
            if (request.Payload == null || request.Payload.Length == 0)
                return JsonSerializer.Deserialize<JsonElement>("{}");
            return JsonSerializer.Deserialize<JsonElement>(Encoding.UTF8.GetString(request.Payload));
        }

        /// <summary>
        /// The tree, each node by its path segment (Name[i] where siblings share a name, as in its path), so a path built
        /// from the tree is the path the tools take.
        /// </summary>
        private static string RenderTree(IEnumerable<ISceneNode> nodes, int indent)
        {
            var sb = new System.Text.StringBuilder();
            var level = nodes.ToList();
            var segments = ScenePaths.Segments(level, n => n.Name);
            for (int i = 0; i < level.Count; i++)
            {
                var node = level[i];
                var pad = new string(' ', indent * 2);
                var components = node.GetComponents().ToList();
                var compList = string.Join(", ", components.Select(c => c.Name));
                sb.AppendLine($"{pad}{segments[i]}  ({compList})");
                sb.Append(RenderTree(node.Children, indent + 1));
            }
            return sb.ToString();
        }

        private static void CountTypes(IEnumerable<ISceneNode> nodes,
            Dictionary<string, int> counts, int currentDepth, int maxDepth)
        {
            foreach (var node in nodes)
            {
                if (!counts.ContainsKey(node.TypeName))
                    counts[node.TypeName] = 0;
                counts[node.TypeName]++;

                if (currentDepth < maxDepth)
                    CountTypes(node.Children, counts, currentDepth + 1, maxDepth);
            }
        }
    }
}
