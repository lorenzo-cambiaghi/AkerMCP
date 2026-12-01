#if TOOLS
#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using AkerMcp.Client;
using AkerMcp.Shared.Abstraction;

namespace AkerMcp.GodotAdapter
{
    /// <summary>
    /// Maps the engine-neutral IBuildManager onto Godot's export system. Godot builds
    /// from named export presets in export_presets.cfg (there is no global "active build
    /// target" like Unity), so the neutral "platform" parameter is matched against the
    /// preset name. Settings are the preset's option key-values; builds run the editor
    /// binary headless (--export-release/-debug).
    /// </summary>
    public class GodotBuildManager : IBuildManager, IAsyncBuildManager
    {
        private const string PresetsPath = "res://export_presets.cfg";

        public IReadOnlyList<PlatformInfo> GetPlatforms()
        {
            var list = new List<PlatformInfo>();
            var cfg = LoadPresets();
            if (cfg == null) return list;

            foreach (var preset in ReadPresets(cfg))
                list.Add(new PlatformInfo { Name = preset.Name, IsActive = false, IsSupported = true });
            return list;
        }

        public BuildSettingsResult GetPlatformSettings(string platform)
        {
            var cfg = LoadPresets();
            if (cfg == null) return NoPresets(platform);
            if (!TryFindPreset(cfg, platform, out var preset))
                return NotFound(platform);

            var settings = new Dictionary<string, string>
            {
                ["__godotPlatform"] = preset.Platform,
                ["__presetName"] = preset.Name,
            };
            var optSection = preset.Section + ".options";
            if (cfg.HasSection(optSection))
            {
                foreach (var key in cfg.GetSectionKeys(optSection))
                    settings[key] = Format(cfg.GetValue(optSection, key));
            }
            return new BuildSettingsResult { Success = true, Platform = platform, Settings = settings };
        }

        public BuildSettingsResult SetPlatformSettings(string platform, IDictionary<string, string> values)
        {
            var cfg = LoadPresets();
            if (cfg == null) return NoPresets(platform);
            if (!TryFindPreset(cfg, platform, out var preset))
                return NotFound(platform);

            var optSection = preset.Section + ".options";
            var unknown = new List<string>();
            var rejected = new List<string>();
            foreach (var kv in values)
            {
                if (kv.Key.StartsWith("__")) continue; // informational keys are read-only

                // Only options the preset already has: the export dialog writes every option of the
                // platform, so a key that is not there is a typo or belongs to another platform, and
                // writing it would leave a dead line in export_presets.cfg.
                if (!cfg.HasSectionKey(optSection, kv.Key))
                {
                    unknown.Add(kv.Key);
                    continue;
                }

                if (TryCoerce(kv.Value, cfg.GetValue(optSection, kv.Key), out var value))
                    cfg.SetValue(optSection, kv.Key, value);
                else
                    rejected.Add($"{kv.Key}='{kv.Value}' (expects {cfg.GetValue(optSection, kv.Key).VariantType})");
            }

            var saveErr = cfg.Save(PresetsPath);
            if (saveErr != Error.Ok)
                return new BuildSettingsResult { Success = false, Platform = platform, Error = $"Failed to save export presets: {saveErr}" };

            var result = GetPlatformSettings(platform);
            if (unknown.Count > 0) result.UnknownKeys = unknown;
            if (rejected.Count > 0) result.Error = "Not applied, the value does not fit the option's type: " + string.Join(", ", rejected);
            return result;
        }

        public PlatformSwitchResult SwitchPlatform(string platform)
        {
            // Godot has no global active build target — the platform is chosen per export
            // preset at build time. Report this clearly rather than pretending to switch.
            return new PlatformSwitchResult
            {
                Success = false,
                ActivePlatform = "",
                Error = "Godot has no active build target to switch. Pass the export preset name directly to build_player."
            };
        }

        // An export that takes longer than this is hung: its tree is killed. Just under the 30 minutes the server gives
        // build_player, so a long first export (Gradle) still gets its time and the answer comes from here.
        private static readonly TimeSpan ExportTimeout = TimeSpan.FromMinutes(29);

        // One export at a time: the main thread used to serialize them, and two headless editors exporting one
        // project fight over .godot/ and the C# build output.
        private int _exporting;

        private readonly IMainThreadDispatcher? _dispatcher;

        /// <param name="dispatcher">The main thread, for what reads the project before an async export.</param>
        public GodotBuildManager(IMainThreadDispatcher? dispatcher = null) => _dispatcher = dispatcher;

        /// <summary>What an export will run, read from the project on the main thread; or why it will not.</summary>
        private sealed class ExportPlan
        {
            public BuildResult? Refusal;
            public string Executable = "";
            public string[] Arguments = Array.Empty<string>();
            public string ProjectDir = "";
            public string OutputPath = "";
            public string PresetName = "";
            public string ScenesNote = "";
        }

        private ExportPlan Plan(BuildRequest request)
        {
            var cfg = LoadPresets();
            if (cfg == null)
                return new ExportPlan { Refusal = new BuildResult { Success = false, Error = "No export_presets.cfg found. Create an export preset in the editor first." } };
            if (!TryFindPreset(cfg, request.Platform, out var preset))
                return new ExportPlan { Refusal = new BuildResult { Success = false, Error = $"Unknown export preset '{request.Platform}'. Call list_platforms." } };

            string outAbs = ResolveOutputPath(request.OutputPath);
            string projectDir = ProjectSettings.GlobalizePath("res://");
            return new ExportPlan
            {
                Executable = OS.GetExecutablePath(),
                // A second, headless editor against the same project; if the open editor holds locks it can fail,
                // so building from a clean state is safest.
                Arguments = new[]
                {
                    "--headless",
                    "--path", projectDir,
                    request.Development ? "--export-debug" : "--export-release",
                    // The preset's exact name. The preset is matched loosely (any case, or by platform), but the CLI
                    // wants the name as written: "windows" for a preset called "Windows Desktop" failed with
                    // "Invalid export preset name".
                    preset.Name,
                    outAbs
                },
                ProjectDir = projectDir,
                OutputPath = outAbs,
                PresetName = preset.Name,
                // Godot exports what the preset's resource filter selects; there is no per-build scene list to pass.
                // Said out loud, so a caller does not assume its list was honoured.
                ScenesNote = request.Scenes is { Length: > 0 }
                    ? " Note: 'scenes' is ignored on Godot; the preset's Resources filter decides what is exported."
                    : "",
            };
        }

        /// <summary>
        /// The plugin calls this one, off the main thread: the editor stays usable while the headless export runs (it
        /// used to be OS.Execute on the main thread, the editor frozen for the whole export), and <paramref name="ct"/>
        /// — the AI client cancelling, or the server giving up — kills it.
        /// </summary>
        public async Task<BuildResult> BuildAsync(BuildRequest request, CancellationToken ct)
        {
            var plan = _dispatcher != null
                ? await _dispatcher.RunOnMainThread(() => Plan(request), ct).ConfigureAwait(false)
                : Plan(request);
            if (plan.Refusal != null) return plan.Refusal;
            if (System.Threading.Interlocked.CompareExchange(ref _exporting, 1, 0) != 0) return Busy;
            try { return await Export(plan, ct).ConfigureAwait(false); }
            finally { System.Threading.Volatile.Write(ref _exporting, 0); }
        }

        private static readonly BuildResult Busy =
            new BuildResult { Success = false, Error = "An export started by build_player is still running; wait for it to finish." };

        /// <summary>The synchronous contract, on the main thread: the editor waits for the export. Kept for IBuildManager.</summary>
        public BuildResult Build(BuildRequest request)
        {
            var plan = Plan(request);
            if (plan.Refusal != null) return plan.Refusal;
            if (System.Threading.Interlocked.CompareExchange(ref _exporting, 1, 0) != 0) return Busy;
            try { return Export(plan, CancellationToken.None).GetAwaiter().GetResult(); }
            finally { System.Threading.Volatile.Write(ref _exporting, 0); }
        }

        private static async Task<BuildResult> Export(ExportPlan plan, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            ProcessRunResult run;
            try
            {
                run = await ProcessRunner.RunAsync(plan.Executable, plan.Arguments, plan.ProjectDir, ExportTimeout, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return new BuildResult { Success = false, Error = $"Failed to start the headless export ({plan.Executable}): {ex.Message}" };
            }
            sw.Stop();

            // The two streams come apart (they are drained separately): errors are on stderr, so its end goes first.
            var log = (run.StdErr.Length > 0 ? "stderr:\n" + Tail(run.StdErr, 1000) + "\n" : "") + "stdout:\n" + Tail(run.StdOut, 600);
            bool fileExists = System.IO.File.Exists(plan.OutputPath);
            bool ok = !run.TimedOut && run.ExitCode == 0 && fileExists;
            long size = fileExists ? new System.IO.FileInfo(plan.OutputPath).Length : 0;
            string failure = run.TimedOut
                ? $"Export of preset '{plan.PresetName}' did not finish within {ExportTimeout.TotalMinutes:0} minutes; it was killed."
                : $"Export of preset '{plan.PresetName}' failed (exit {run.ExitCode}).";

            return new BuildResult
            {
                Success = ok,
                OutputPath = ok ? plan.OutputPath : null,
                SizeBytes = size,
                DurationSeconds = sw.Elapsed.TotalSeconds,
                Summary = (ok ? $"Export of preset '{plan.PresetName}' succeeded → {plan.OutputPath}"
                              : run.TimedOut ? "Export timed out and was killed" : $"Export exited with code {run.ExitCode}") + plan.ScenesNote,
                Error = ok ? null : $"{failure}\n{log}"
            };
        }

        // --- helpers -------------------------------------------------------------

        private readonly struct Preset
        {
            public Preset(string section, string name, string platform)
            {
                Section = section;
                Name = name;
                Platform = platform;
            }

            public string Section { get; }
            public string Name { get; }
            public string Platform { get; }
        }

        private static ConfigFile? LoadPresets()
        {
            var cfg = new ConfigFile();
            return cfg.Load(PresetsPath) == Error.Ok ? cfg : null;
        }

        private static IEnumerable<Preset> ReadPresets(ConfigFile cfg)
        {
            foreach (var section in cfg.GetSections())
            {
                if (section.StartsWith("preset.") && !section.EndsWith(".options"))
                {
                    var name = cfg.GetValue(section, "name", "").AsString();
                    var platform = cfg.GetValue(section, "platform", "").AsString();
                    yield return new Preset(section, name, platform);
                }
            }
        }

        // An exact preset name wins over a platform match, so "Windows Desktop" still picks that
        // preset when another one happens to be named after a platform.
        private static bool TryFindPreset(ConfigFile cfg, string platform, out Preset found)
        {
            Preset? byPlatform = null;
            foreach (var preset in ReadPresets(cfg))
            {
                if (string.Equals(preset.Name, platform, StringComparison.OrdinalIgnoreCase))
                {
                    found = preset;
                    return true;
                }
                if (byPlatform == null && string.Equals(preset.Platform, platform, StringComparison.OrdinalIgnoreCase))
                    byPlatform = preset;
            }
            found = byPlatform ?? default;
            return byPlatform != null;
        }

        private static string ResolveOutputPath(string path)
        {
            if (path.StartsWith("res://") || path.StartsWith("user://"))
                return ProjectSettings.GlobalizePath(path);
            if (System.IO.Path.IsPathRooted(path))
                return path;
            return ProjectSettings.GlobalizePath("res://" + path.TrimStart('/'));
        }

        // The type comes from the value the option already holds, not from the look of the text:
        // guessing turned a version string "1.10" into the float 1.1 (and "1.0" into 1), which
        // export_presets.cfg then kept as a number.
        private static bool TryCoerce(string text, Variant existing, out Variant value)
        {
            var inv = CultureInfo.InvariantCulture;
            switch (existing.VariantType)
            {
                case Variant.Type.Bool:
                    if (bool.TryParse(text, out var b)) { value = b; return true; }
                    if (text == "0" || text == "1") { value = text == "1"; return true; }
                    break;
                case Variant.Type.Int:
                    if (long.TryParse(text, NumberStyles.Integer, inv, out var l)) { value = l; return true; }
                    break;
                case Variant.Type.Float:
                    if (double.TryParse(text, NumberStyles.Float, inv, out var d)) { value = d; return true; }
                    break;
                case Variant.Type.String:
                case Variant.Type.StringName:
                case Variant.Type.NodePath:
                case Variant.Type.Nil:
                    value = text;
                    return true;
                default:
                    // Arrays, dictionaries, packed arrays: Godot's own literal form, as Format
                    // shows them, e.g. PackedStringArray("a", "b").
                    var parsed = GD.StrToVar(text);
                    if (parsed.VariantType == existing.VariantType) { value = parsed; return true; }
                    break;
            }
            value = default;
            return false;
        }

        // Scalars as plain text; anything else in Godot's own literal form (PackedStringArray("a", "b")),
        // which is what TryCoerce parses back — the plain form ("[a, b]") would not round-trip.
        private static string Format(Variant v)
        {
            switch (v.VariantType)
            {
                case Variant.Type.Nil:
                case Variant.Type.Bool:
                case Variant.Type.Int:
                case Variant.Type.Float:
                case Variant.Type.String:
                case Variant.Type.StringName:
                case Variant.Type.NodePath:
                    return v.ToString();
                default:
                    return GD.VarToStr(v);
            }
        }

        private static string Tail(string s, int max)
            => s.Length <= max ? s : "…" + s.Substring(s.Length - max);

        private static BuildSettingsResult NotFound(string platform) => new BuildSettingsResult
        {
            Success = false,
            Platform = platform,
            Error = $"Unknown export preset '{platform}'. Call list_platforms for valid names."
        };

        private static BuildSettingsResult NoPresets(string platform) => new BuildSettingsResult
        {
            Success = false,
            Platform = platform,
            Error = "No export_presets.cfg found. Create an export preset in the editor first."
        };
    }
}
#endif
