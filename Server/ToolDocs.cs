using System.Collections.Generic;

namespace AkerMcp.Server
{
    /// <summary>
    /// Every tool description the client reads, in one file, kept short on purpose.
    ///
    /// The tool list is sent once per session and then sits in the model's
    /// context on every turn, so each character here is paid for on every
    /// request. Before this file the 40 descriptions weighed 21,600 characters,
    /// most of it the inspect / modify / verify sermon repeated per tool and
    /// examples that duplicated the parameter schema. The rule now: say what the
    /// tool answers, the formats a model cannot infer (globals, event shapes,
    /// spec grammars, path syntax) and the one mistake it tends to make. The
    /// workflow lives once in <see cref="ServerInstructions"/>.
    /// </summary>
    public static class ToolDocs
    {
        public static string Describe(string name) => Descriptions[name];

        public static IReadOnlyDictionary<string, string> Descriptions { get; } = new Dictionary<string, string>
        {
            // ---- scene: read ---------------------------------------------------
            ["inspect"] =
                "Components, properties, methods and children of a scene object (path like '/Player') " +
                "or of a type ('Rigidbody'). depth=2 includes the children's properties, " +
                "include_methods lists callable methods, filter is a regex on names.",

            ["get_property"] =
                "Read one property by dot path: transform properties without prefix ('position', " +
                "'eulerAngles'), other components with a type prefix ('Rigidbody.mass'), nested paths " +
                "('MeshRenderer.material.color.r'). Structs come back as JSON objects.",

            ["query"] =
                "Find objects by type ('Camera'), name glob or regex ('Enemy*'), tag, or property " +
                "values; filters combine. Returns the matches with their scene paths, up to " +
                "max_results (default 50).",

            ["get_selection"] =
                "The object currently selected in the editor: path, components and a property summary.",

            ["get_console_logs"] =
                "Recent engine console entries. level_filter narrows to error, warning or info; " +
                "search keeps entries containing a text; count sets how many of the MATCHING entries come back, newest last (default 50). " +
                "The engine keeps only its last few hundred entries: an empty answer says how far back it searched.",

            ["get_compile_errors"] =
                "The last compilation's status, errors and warnings with file, line and column, " +
                "without recompiling. Warnings are capped at 10; errors_only skips them.",

            ["take_screenshot"] =
                "Screenshot of the editor as JPEG (max 1920 px, quality 85). save_path (an absolute .png path) also " +
                "writes the capture at its full size as a lossless PNG, for comparing against a reference. " +
                "view='game' (default) or 'scene'; focus_object frames an object (Unity, Blender). " +
                "On Blender, view_transform defaults to 'Standard' (override with 'AgX', 'Filmic' or 'scene'), " +
                "with optional render_engine, width, height, samples, camera and transparent.",

            // ---- scene: edit ---------------------------------------------------
            ["set_properties"] =
                "Several set_property edits in one call, one undo step on Unity and Stride: edits is a list of " +
                "{object_path, property_path, value} (at most 64), on one object or many. Each edit is " +
                "reported, ok or its error; the others still apply.",

            ["search_assets"] =
                "Find project assets by name (glob or substring) and type ('Material', 'Prefab'). inspect " +
                "takes an asset path; on Unity so does set_property for a reference.",

            ["set_property"] =
                "Set one property by dot path (same syntax as get_property). Values: " +
                "primitives, or JSON objects for structs: vector {\"x\":1,\"y\":2,\"z\":3}, colour " +
                "{\"r\":1,\"g\":0,\"b\":0,\"a\":1}, quaternion {\"x\":0,\"y\":0,\"z\":0,\"w\":1}. Several edits: " +
                "set_properties.",

            ["call_method"] =
                "Invoke a method on a scene object (/Player, SetActive, [false]; Rigidbody.AddForce names the " +
                "component) or a static member of a fully qualified type (UnityEngine.Application, " +
                "get_dataPath). Arguments are JSON (a vector as {x,y,z}, an enum by name), matched to an overload.",

            ["create"] =
                "Add an object or node to the scene, with undo: type (engine type name), name, " +
                "optional parent_path and initial properties ({\"position\":{\"x\":0,\"y\":5,\"z\":0}}). " +
                "For many objects or procedural content use execute.",

            ["delete"] =
                "Remove an object from the scene, with undo. recursive=true (default) removes its " +
                "children too; recursive=false re-parents them to the deleted object's parent.",

            ["select"] =
                "Select an object in the editor hierarchy and inspector. It becomes selectedObject " +
                "in execute scripts.",

            ["refresh_scripts"] =
                "Compile pending script changes and return the result, errors and warnings included; " +
                "blocks through Unity's domain reload (5 to 60 s). Call it after creating or editing " +
                "a .cs file; get_compile_errors is not needed afterwards.",

            ["execute"] =
                "Run C# on the engine's main thread through Roslyn (a remote engine: its own " +
                "executeLanguage) and return its value; console " +
                "output is captured too. C# globals: selectedObject, Find(name), FindAll<T>(), " +
                "Create(name), Log(msg). Pre-imported: System, System.Collections.Generic, System.Linq " +
                "and the engine namespaces; other `using` lines go at the top and are hoisted, as are " +
                "class, struct, interface, enum, record and delegate declarations (a MonoBehaviour " +
                "declared here can be added with AddComponent). Nothing persists between calls, so " +
                "re-acquire what you need and end with a return. timeout_ms (default 5000) bounds " +
                "the wait, never under 30 s; a running script is never aborted.",

            ["write_script"] =
                "Write a source file into the project by a path relative to the project root " +
                "('Assets/Scripts/Bird.cs', 'scripts/bird.gd'), creating folders; the engine resolves " +
                "the root, wherever this server runs. Follow with refresh_scripts for C#.",

            // ---- authoring -----------------------------------------------------
            ["create_sprite"] =
                "Author a flat, geometric 2D placeholder as a JSON shape-spec; the server rasterises " +
                "it to a PNG and imports it as a sprite on any engine, optionally placed at scene_path. " +
                "Spec: {\"width\":64,\"height\":64,\"background\":null,\"shapes\":[...]} drawn in order. " +
                "Shapes: ellipse (cx,cy,rx,ry), rect (x,y,w,h,rx), polygon (points [[x,y],...]), line " +
                "(points), path (d: M L H V Q C Z). Each takes fill and/or stroke (neither: filled black), " +
                "strokeWidth, opacity 0..1; a colour is hex, a CSS name, rgb() or \"none\", " +
                "a paint a colour or {\"gradient\":\"linear\",\"x1\":0,\"y1\":0,\"x2\":0,\"y2\":64," +
                "\"stops\":[{\"offset\":0,\"color\":\"#fff\"},{\"offset\":1,\"color\":\"#888\"}]}.",

            ["create_music"] =
                "Write a short loop and import it as an audio clip: bpm, steps_per_beat (default 4 = " +
                "sixteenths), repeat, and channels of instrument + notes. Notes are space-separated " +
                "tokens, one step each: C4 E4 G4 for pitches, . for a rest, - to hold the note before " +
                "it, C4*4 for a four-step note (max 64). Instruments: lead, bass, pad, arp, pluck, drums (tokens " +
                "k s h o). Channels are mixed and normalised. Example: " +
                "{\"bpm\":120,\"channels\":[{\"instrument\":\"lead\",\"notes\":\"C4 E4 G4 C5 - - . .\"}," +
                "{\"instrument\":\"bass\",\"notes\":\"C3*4 G2*4\"},{\"instrument\":\"drums\",\"notes\":\"k . h . s . h .\"}]}. " +
                "engine=soundfont plays the same score on sampled General MIDI instruments (piano, " +
                "strings, trumpet, flute, harp, choir, or a program number; 15 channels + drums). For a one-shot effect " +
                "use create_sound.",

            ["create_sound"] =
                "Synthesise a short placeholder sound from an sfxr-style spec and import it as an audio " +
                "clip on any engine. Beyond wave/freq/freq_sweep and the envelope: lowpass (Hz) is what " +
                "stops a square sounding harsh, punch puts the energy at the start, arpeggio jumps the " +
                "pitch once, repeat retriggers, duty thins a square. On noise, freq is the grain — low " +
                "rumbles, high hisses. Recipes: jump = square 480 sweep +1400 duty 0.4 duration 0.15; " +
                "coin = square 900 arpeggio 1.5 arpeggio_delay 0.06 decay 0.2; laser = saw 1200 sweep " +
                "-3000 lowpass 2200; hit = noise 400 lowpass 1200 punch 0.5 decay 0.25; explosion = " +
                "noise 120 lowpass 900 lowpass_sweep -3 punch 1 decay 0.7. Top-level scene_path, " +
                "position, volume, loop and auto_play place a source.",

            ["add_primitive"] =
                "Write a vetted gameplay script for the connected engine instead of hand-writing it. " +
                "No id lists the catalog (platformer_controller_2d, auto_runner_2d, camera_follow_2d, " +
                "killzone_2d, score_overlay); id writes the variant for Unity, Godot or Stride (path optional, " +
                "required on Stride) and says how to attach it and which fields to set.",

            ["new_scene"] =
                "Create a fresh scene; two_d=true (default) sets up a 2D camera. save_path (an engine " +
                "asset path such as 'Assets/Scenes/Flappy.unity' or 'res://scenes/flappy.tscn') saves " +
                "it. Reports NOT_SUPPORTED on engines without it.",

            ["open_scene"] =
                "Open a scene by its engine asset path ('Assets/Scenes/Main.unity', 'res://scenes/main.tscn').",

            ["save_scene"] =
                "Save the edited scene in place, or to path.",

            // ---- runtime loop and verification ---------------------------------
            ["enter_play"] =
                "Run the project: play mode in a game engine, the timeline in an animation editor. " +
                "Waits through Unity's domain reload and reports the settled state. Godot and Stride run " +
                "the game in its own window. The loop: enter_play, send_input, capture_sequence or " +
                "sample_state, exit_play.",

            ["exit_play"] =
                "Stop play and return to edit mode. Do it when verification is done.",

            ["get_play_state"] =
                "Playing or paused, time, clip duration, frame counter and fps. Read it twice: a frozen " +
                "game keeps isPlaying true with a stale frameCount. windowTitle names a separate game " +
                "window, which send_input and capture_sequence then target.",

            ["set_play_pause"] =
                "Pause (true) or resume (false) play. Pause before play_step.",

            ["play_step"] =
                "Advance play while paused by N frames (Unity: one per editor tick, so the answer may come " +
                "before the last one); confirm with get_play_state.",

            ["capture_sequence"] =
                "count screenshots (1-8, default 4) at interval_ms (0-3000, default 500) while playing, " +
                "returned as a strip to see motion. view game|scene; window_title captures an OS window " +
                "instead, for a game in its own window (Godot, Stride).",

            ["send_input"] =
                "Inject input into the running game: an ordered events list of key " +
                "({\"type\":\"key\",\"key\":\"Space\",\"hold_ms\":60}, or pressed true/false for explicit " +
                "down and up), mouse_button ({\"button\":\"left\",\"hold_ms\":50}) and mouse_move " +
                "({\"x\":960,\"y\":540}, pixels from the top-left). Keys: Space, Enter, Escape, Tab, " +
                "Up/Down/Left/Right, A-Z, 0-9, F1-F12, punctuation, Shift, Ctrl, Alt. Unity receives it " +
                "in-process in the Game View; window_title sends it OS-level to that window instead (a " +
                "dialog, an editor window, the game window of Godot and Stride). coords='image' reads " +
                "mouse_move x/y as pixels of the last capture_window screenshot (OS-level path only).",

            ["sample_state"] =
                "Evaluate expressions in execute's language in the running game and return their values, one per probe " +
                "name ({\"birdY\":\"Find(\\\"Bird\\\").transform.position.y\"}); prefer scalars. The " +
                "honest way to check a mechanic, instead of reading pixels.",

            ["assert_state"] =
                "Check runtime conditions during play: each assertion evaluates an expression in execute's language and " +
                "compares it with op (==, !=, <, <=, >, >=, approx within tolerance, default 1e-3, truthy, falsy) to " +
                "value, with a label. Polls every poll_ms until all pass or timeout_ms elapses (0 = " +
                "check once), so 'becomes true' conditions work.",

            ["playtest"] =
                "Drive and verify the game in one call, server-side, so input, capture and asserts land " +
                "at precise moments: enter_play, run steps in order, check criteria, exit_play. Steps: " +
                "{\"input\":{\"events\":[...]}} (window_title for Godot/Stride), {\"wait_ms\":300}, " +
                "{\"capture\":true} or {\"capture\":{\"view\":\"game\"}}, {\"assert\":[...],\"timeout_ms\":1000}, " +
                "{\"sample\":{\"y\":\"expr\"}}; criteria is a final assert list. Returns PASS or FAIL, a " +
                "timeline, the captured frames and the evidence.",

            // ---- platform and build --------------------------------------------
            ["list_platforms"] =
                "The build platforms the engine knows, each flagged as the active target and as " +
                "buildable on this machine. Source of the platform names the other build tools take.",

            ["get_platform_settings"] =
                "A platform's build and player settings as a flat key-value map. Keys differ per " +
                "engine, so read them here before set_platform_settings.",

            ["set_platform_settings"] =
                "Change some of a platform's build and player settings; pass only the keys to change " +
                "(keys from get_platform_settings). Unknown keys are reported in unknownKeys, not fatal.",

            ["switch_build_target"] =
                "Make a platform the active build target. Can trigger a recompile and domain reload " +
                "and blocks until done (seconds to a minute). Switch before building for another platform.",

            ["build_player"] =
                "Build the project for a platform to output_path (APK, AAB, exe, app bundle); " +
                "long-running. Returns result, error and warning counts, output path and artifact size. " +
                "The platform should be the active target first.",

            // ---- server and OS -------------------------------------------------
            ["engine_status"] =
                "Server version, supported engines, connected engine, and all running instances. " +
                "In multi-agent or multi-engine sessions, pass the instance label or pid via the optional " +
                "'engine' parameter on each tool call instead of mutating the global session pin. " +
                "Passing 'engine' here sets the session default pin (empty string unpins). Unpinned, calls " +
                "without 'engine' stay on the engine the session connected to first.",

            ["list_windows"] =
                "Visible top-level windows on the machine running the server: title, process name, " +
                "pid. Works without an engine; the titles feed capture_window, focus_window and send_input.",

            ["capture_window"] =
                "JPEG screenshot of any visible window on the server's machine, matched by a " +
                "case-insensitive substring of its title (first match; occluded windows are captured " +
                "without stealing focus). For external apps, or a game that runs in its own window. " +
                "Comes with the image's size and scale, and anchors ui_action to that window.",

            ["focus_window"] =
                "Bring a window to the foreground, matched by a title substring, restoring it if " +
                "minimised. Needed before editors whose screenshot requires the foreground (Stride), " +
                "and to reach a modal dialog.",

            ["ui_action"] =
                "Drive an interface with mouse and keyboard the way a person would; the action enum " +
                "lists the clicks, drag, scroll, type, key, screenshot and wait. x/y are pixels of the " +
                "last screenshot from its top-left — the server converts them, so never pass screen " +
                "coordinates. The answer carries the screenshot taken afterwards: one call is one " +
                "look-act-look step. 'steps' runs up to 12 of these objects in order, for a gesture " +
                "already decided (click, type, Enter), with one screenshot at the end. window_title " +
                "picks the window and sticks; type and key go to the focused control, or click x/y " +
                "first when given. For what the engine API cannot reach: modal dialogs, import " +
                "wizards, plugin windows. Scene edits belong to set_property, which does not depend " +
                "on where a widget is drawn.",
        };
    }
}
