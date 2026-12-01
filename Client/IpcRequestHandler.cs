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
    public partial class IpcRequestHandler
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
    }
}
