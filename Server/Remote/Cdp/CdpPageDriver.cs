using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using AkerMcp.Shared.Abstraction;

namespace AkerMcp.Server.Remote.Cdp
{
    /// <summary>
    /// The canonical key names of send_input ("Space", "Up", "W", "5", "F1") as the browser's own key events want
    /// them: key, code, Windows virtual key, and the text a printable key types.
    /// </summary>
    public static class CdpKeys
    {
        public readonly struct Key
        {
            public readonly string Name, Code;
            public readonly int KeyCode;
            public readonly string? Text;
            public Key(string name, string code, int keyCode, string? text) { Name = name; Code = code; KeyCode = keyCode; Text = text; }
        }

        private static readonly Dictionary<string, Key> Named = new Dictionary<string, Key>(StringComparer.OrdinalIgnoreCase)
        {
            ["Space"] = new Key(" ", "Space", 32, " "),
            ["Enter"] = new Key("Enter", "Enter", 13, "\r"),
            ["Return"] = new Key("Enter", "Enter", 13, "\r"),
            ["Escape"] = new Key("Escape", "Escape", 27, null),
            ["Esc"] = new Key("Escape", "Escape", 27, null),
            ["Tab"] = new Key("Tab", "Tab", 9, null),
            ["Backspace"] = new Key("Backspace", "Backspace", 8, null),
            ["Delete"] = new Key("Delete", "Delete", 46, null),
            ["Up"] = new Key("ArrowUp", "ArrowUp", 38, null),
            ["Down"] = new Key("ArrowDown", "ArrowDown", 40, null),
            ["Left"] = new Key("ArrowLeft", "ArrowLeft", 37, null),
            ["Right"] = new Key("ArrowRight", "ArrowRight", 39, null),
            ["ArrowUp"] = new Key("ArrowUp", "ArrowUp", 38, null),
            ["ArrowDown"] = new Key("ArrowDown", "ArrowDown", 40, null),
            ["ArrowLeft"] = new Key("ArrowLeft", "ArrowLeft", 37, null),
            ["ArrowRight"] = new Key("ArrowRight", "ArrowRight", 39, null),
            ["Shift"] = new Key("Shift", "ShiftLeft", 16, null),
            ["Ctrl"] = new Key("Control", "ControlLeft", 17, null),
            ["Control"] = new Key("Control", "ControlLeft", 17, null),
            ["Alt"] = new Key("Alt", "AltLeft", 18, null),
            ["Home"] = new Key("Home", "Home", 36, null),
            ["End"] = new Key("End", "End", 35, null),
            ["PageUp"] = new Key("PageUp", "PageUp", 33, null),
            ["PageDown"] = new Key("PageDown", "PageDown", 34, null),
            ["Minus"] = new Key("-", "Minus", 189, "-"),
            ["Equals"] = new Key("=", "Equal", 187, "="),
            ["Comma"] = new Key(",", "Comma", 188, ","),
            ["Period"] = new Key(".", "Period", 190, "."),
            ["Slash"] = new Key("/", "Slash", 191, "/"),
        };

        public static Key? Resolve(string? name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (Named.TryGetValue(name!, out var key)) return key;
            if (name!.Length == 1 && char.IsAsciiLetter(name[0]))
            {
                var lower = char.ToLowerInvariant(name[0]).ToString();
                return new Key(lower, "Key" + char.ToUpperInvariant(name[0]), char.ToUpperInvariant(name[0]), lower);
            }
            if (name.Length == 1 && char.IsAsciiDigit(name[0])) return new Key(name, "Digit" + name, name[0], name);
            if (name.Length >= 2 && (name[0] == 'F' || name[0] == 'f') && int.TryParse(name.Substring(1), out var f) && f >= 1 && f <= 12)
                return new Key("F" + f, "F" + f, 111 + f, null);
            return null;
        }
    }

    /// <summary>take_screenshot through the browser: the page as it shows, HTML over the canvas included.</summary>
    public sealed class CdpScreenCapture : IScreenCapture
    {
        private readonly CdpSession _cdp;
        public CdpScreenCapture(CdpSession cdp) => _cdp = cdp;

        public (byte[] bytes, string contentType)? CaptureView(string viewType)
        {
            var r = _cdp.SendSync("Page.captureScreenshot", new { format = "png" }, TimeSpan.FromSeconds(15));
            return r.ValueKind == JsonValueKind.Object && r.TryGetProperty("data", out var data) && data.GetString() is { } b64
                ? (Convert.FromBase64String(b64), "image/png")
                : null;
        }
    }

    /// <summary>
    /// send_input through the browser: its own key and mouse events, trusted as a user's are, delivered to the page
    /// whatever window is in front. Mouse coordinates are the page's CSS pixels from its top-left corner.
    /// </summary>
    public sealed class CdpInputSimulator : IInputSimulator
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
        private readonly CdpSession _cdp;
        private readonly object _lock = new object();
        // By code ("ShiftLeft", "KeyW"), whatever name the key was given ("Ctrl" or "Control"), with the key name sent
        // when it went down: the one its keyup must carry ("W" pressed under Shift is released as "W", not "w").
        private readonly Dictionary<string, (CdpKeys.Key key, string sentName)> _heldKeys = new Dictionary<string, (CdpKeys.Key, string)>();
        private readonly HashSet<string> _heldButtons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private double _x, _y;

        public CdpInputSimulator(CdpSession cdp) => _cdp = cdp;

        public InputResult SendInput(IReadOnlyList<InputEvent> events)
        {
            int dispatched = 0;
            // A hold lets go later, while the events after it go on: Right held for 500 ms and Space pressed meanwhile
            // is a running jump, as the plug's own input and a player's hands make it. Sleeping through each hold made
            // it a stop, then a jump.
            var releases = new List<(DateTime at, Action release)>();
            try
            {
                foreach (var ev in events)
                {
                    switch ((ev.Type ?? "key").ToLowerInvariant())
                    {
                        case "key":
                            if (!(CdpKeys.Resolve(ev.Key) is { } key))
                                return Fail(dispatched, $"unknown key '{ev.Key}' (Space, Enter, Up, W, 5, F1...)");
                            if (ev.Pressed)
                            {
                                KeyDown(key);
                                if (ev.HoldMs > 0) releases.Add((DateTime.UtcNow.AddMilliseconds(Math.Min(ev.HoldMs, 10_000)), () => KeyUp(key)));
                            }
                            else KeyUp(key);
                            break;
                        case "mouse_move":
                            lock (_lock) { _x = ev.X; _y = ev.Y; }
                            Mouse("mouseMoved", null);
                            break;
                        case "mouse_button":
                            var button = string.IsNullOrEmpty(ev.Button) ? "left" : ev.Button!.ToLowerInvariant();
                            if (button != "left" && button != "right" && button != "middle")
                                return Fail(dispatched, $"unknown mouse button '{ev.Button}' (left, right, middle)");
                            if (ev.Pressed)
                            {
                                Mouse("mousePressed", button);
                                if (ev.HoldMs > 0) releases.Add((DateTime.UtcNow.AddMilliseconds(Math.Min(ev.HoldMs, 10_000)), () => Mouse("mouseReleased", button)));
                            }
                            else Mouse("mouseReleased", button);
                            break;
                        default:
                            return Fail(dispatched, $"'{ev.Type}' events are not injectable; send the keys the action is bound to");
                    }
                    dispatched++;
                }
                return new InputResult { Supported = true, Success = true, Dispatched = dispatched };
            }
            catch (CdpException ex)
            {
                return Fail(dispatched, ex.Message);
            }
            finally
            {
                // Every hold ends, in the order its time comes, even when an event after it failed.
                foreach (var (at, release) in releases.OrderBy(r => r.at))
                {
                    var wait = at - DateTime.UtcNow;
                    if (wait > TimeSpan.Zero) Thread.Sleep(wait);
                    try { release(); } catch (CdpException) { /* the page is gone */ }
                }
            }
        }

        /// <summary>Every key and button still held lets go: on exit_play, as the OS-level path does.</summary>
        public void ReleaseAll()
        {
            CdpKeys.Key[] keys;
            string[] buttons;
            lock (_lock)
            {
                keys = _heldKeys.Values.Select(v => v.key).ToArray();
                buttons = _heldButtons.ToArray();
            }
            foreach (var key in keys)
                try { KeyUp(key); } catch (CdpException) { }
            foreach (var button in buttons)
                try { Mouse("mouseReleased", button); } catch (CdpException) { }
        }

        /// <summary>The DevTools modifier mask of the keys held now: Alt 1, Ctrl 2, Meta 4, Shift 8.</summary>
        private int Modifiers()
        {
            lock (_lock)
            {
                int m = 0;
                foreach (var held in _heldKeys.Values)
                {
                    switch (held.key.Name)
                    {
                        case "Alt": m |= 1; break;
                        case "Control": m |= 2; break;
                        case "Shift": m |= 8; break;
                    }
                }
                return m;
            }
        }

        private void KeyDown(CdpKeys.Key key)
        {
            // Shift held: a letter is its capital, as typed. Held before sending: a Shift's own keydown has shiftKey set.
            bool shifted = (Modifiers() & 8) != 0 && key.Code.StartsWith("Key", StringComparison.Ordinal);
            var keyName = shifted ? key.Name.ToUpperInvariant() : key.Name;
            lock (_lock) _heldKeys[key.Code] = (key, keyName);
            int modifiers = Modifiers();
            var text = shifted ? key.Text?.ToUpperInvariant() : key.Text;
            _cdp.SendSync("Input.dispatchKeyEvent", new
            {
                // A key that types something is a keyDown with its text (keypress and input follow); others are raw.
                // A key typed with Ctrl or Alt held is a shortcut, not text.
                type = text != null && (modifiers & 3) == 0 ? "keyDown" : "rawKeyDown",
                modifiers,
                key = keyName,
                code = key.Code,
                windowsVirtualKeyCode = key.KeyCode,
                nativeVirtualKeyCode = key.KeyCode,
                text = (modifiers & 3) == 0 ? text : null,
                unmodifiedText = (modifiers & 3) == 0 ? key.Text : null,
            }, Timeout);
        }

        private void KeyUp(CdpKeys.Key key)
        {
            string sentName;
            lock (_lock)
            {
                sentName = _heldKeys.TryGetValue(key.Code, out var held) ? held.sentName : key.Name;
                _heldKeys.Remove(key.Code);
            }
            _cdp.SendSync("Input.dispatchKeyEvent", new
            {
                type = "keyUp",
                modifiers = Modifiers(),
                key = sentName,
                code = key.Code,
                windowsVirtualKeyCode = key.KeyCode,
                nativeVirtualKeyCode = key.KeyCode,
            }, Timeout);
        }

        private void Mouse(string type, string? button)
        {
            int buttons;
            double x, y;
            lock (_lock)
            {
                x = _x;
                y = _y;
                if (type == "mousePressed") _heldButtons.Add(button!);
                if (type == "mouseReleased") _heldButtons.Remove(button!);
                buttons = (_heldButtons.Contains("left") ? 1 : 0) | (_heldButtons.Contains("right") ? 2 : 0) | (_heldButtons.Contains("middle") ? 4 : 0);
            }
            _cdp.SendSync("Input.dispatchMouseEvent", new
            {
                type,
                modifiers = Modifiers(),
                x,
                y,
                button = button ?? "none",
                buttons,
                clickCount = type == "mouseMoved" ? 0 : 1,
            }, Timeout);
        }

        private static InputResult Fail(int dispatched, string error) =>
            new InputResult { Supported = true, Success = false, Dispatched = dispatched, Error = error };
    }
}
