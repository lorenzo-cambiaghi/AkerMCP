using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AkerMcp.Shared.Scripting
{
    /// <summary>
    /// What an execute script prints, kept under a cap: the output goes into the tool result, and an unbounded one costs
    /// the caller's whole context window. Shared by the three engines' executors, which each had their own copy, two of
    /// them checking the cap only before a line: one Log() of a megabyte went through whole.
    /// <para>
    /// Static over the StringBuilder the executors already pass to their script base class, so the source each engine
    /// generates for a snippet stays as it is.
    /// </para>
    /// </summary>
    public static class ScriptOutput
    {
        public const int MaxChars = 16_000;

        public const string TruncatedNote = "... [output truncated at 16000 characters]";

        /// <summary>
        /// Appends a line, cut where the cap falls; the first cut adds the note, and once it is there further lines are
        /// dropped. The text before the note never passes <see cref="MaxChars"/>, and a cut never splits a surrogate
        /// pair (half an emoji). Appends from several threads are serialized on the StringBuilder.
        /// </summary>
        public static void AppendLine(StringBuilder output, string? line)
        {
            line ??= "null";
            lock (output)
            {
                if (output.Length > MaxChars) return;
                var room = MaxChars - output.Length;
                if (line.Length < room)
                {
                    output.Append(line).Append('\n');
                    return;
                }
                var keep = room;
                if (keep > 0 && char.IsHighSurrogate(line[keep - 1])) keep--;
                output.Append(line, 0, keep).Append('\n').Append(TruncatedNote);
            }
        }

        /// <summary>The captured text for the result, or null when the script printed nothing.</summary>
        public static string? Text(StringBuilder output)
        {
            lock (output)
            {
                if (output.Length == 0) return null;
                var text = output.ToString().TrimEnd();
                return text.Length == 0 ? null : text;
            }
        }
    }

    /// <summary>
    /// An execute script's return value as the text the result carries, the same on every engine: engine objects by
    /// name (the engine supplies that part), collections as their first items, all of it culture-invariant — a
    /// tuple, a record or an anonymous object too, whose ToString formats its numbers in the current culture.
    /// The server reads these values back (sample_state, assert_state): formatted in the editor's culture, an it-IT
    /// machine returned 0.5f as "0,5" and a Vector3 as "(0,50, 1,00, 0,00)", the decimal comma read as a separator.
    /// </summary>
    public static class ScriptResultFormatter
    {
        public const int MaxListItems = 20;

        /// <param name="engineName">
        /// Names an engine object ("GameObject(\"Player\")", "Rigidbody on \"Player\""), or returns null for anything
        /// it does not know. Used for list items too.
        /// </param>
        public static string Format(object? value, Func<object, string?> engineName)
        {
            var culture = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            try { return FormatInvariant(value, engineName); }
            finally { CultureInfo.CurrentCulture = culture; }
        }

        private static string FormatInvariant(object? value, Func<object, string?> engineName)
        {
            if (value == null) return "null";
            if (value is string s) return s;
            var named = engineName(value);
            if (named != null) return named;

            if (value is IEnumerable enumerable)
            {
                var items = new List<string>();
                foreach (var item in enumerable)
                {
                    if (items.Count >= MaxListItems) { items.Add("..."); break; }
                    items.Add(item == null ? "null" : engineName(item) ?? Invariant(item));
                }
                return $"[{string.Join(", ", items)}]";
            }
            return Invariant(value);
        }

        public static string Invariant(object value)
            => value is IFormattable formattable
                ? formattable.ToString(null, CultureInfo.InvariantCulture)
                : value.ToString() ?? "null";
    }
}
