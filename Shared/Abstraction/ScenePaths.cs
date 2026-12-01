using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace AkerMcp.Shared.Abstraction
{
    /// <summary>
    /// The scene path every engine speaks: "/Parent/Child", names from the root down, and "Name[i]" for the i-th of several
    /// siblings with the same name, counted from 0 in sibling order. Without the index two objects called Wall under one
    /// parent had the same path, and the second could not be inspected, changed or deleted.
    /// <para>
    /// A bare name still finds the first of its siblings, so every path written before the index existed resolves as it did.
    /// A name that could be read as an index ("Wall[1]") or is empty always gets one ("Wall[1][0]", "[0]"), so every path
    /// handed out leads back to its object; an empty segment used to be skipped, and "/Parent/" for a child with no name
    /// named — and deleted — the parent. A segment is read as Name[i] first and as a literal name after, so an older path
    /// to a node really named "Wall[1]" still finds it when no second Wall is there.
    /// </para>
    /// </summary>
    public static class ScenePaths
    {
        private static readonly Regex Indexed = new Regex(@"^(.*)\[([0-9]+)\]$", RegexOptions.CultureInvariant);

        /// <summary>
        /// The segment that names <paramref name="node"/> among <paramref name="siblings"/> (itself included; for a root,
        /// the other roots).
        /// </summary>
        public static string Segment<T>(T node, IEnumerable<T> siblings, Func<T, string> nameOf)
        {
            var name = nameOf(node);
            var comparer = EqualityComparer<T>.Default;
            int index = -1, count = 0;
            foreach (var sibling in siblings)
            {
                if (nameOf(sibling) != name) continue;
                if (comparer.Equals(sibling, node)) index = count;
                count++;
            }
            if (index < 0) index = 0;
            return count > 1 || NeedsIndex(name) ? $"{name}[{index}]" : name;
        }

        /// <summary>The segments of a whole list of siblings, in order: one pass, for listing children.</summary>
        public static List<string> Segments<T>(IEnumerable<T> siblings, Func<T, string> nameOf)
        {
            var names = siblings.Select(nameOf).ToList();
            var total = names.GroupBy(n => n).ToDictionary(g => g.Key, g => g.Count());
            var seen = new Dictionary<string, int>();
            var segments = new List<string>(names.Count);
            foreach (var name in names)
            {
                seen.TryGetValue(name, out var index);
                seen[name] = index + 1;
                segments.Add(total[name] > 1 || NeedsIndex(name) ? $"{name}[{index}]" : name);
            }
            return segments;
        }

        /// <summary>The node <paramref name="path"/> names, walked from <paramref name="roots"/>; null when a segment matches nothing.</summary>
        public static T? Resolve<T>(string? path, IEnumerable<T> roots, Func<T, string> nameOf, Func<T, IEnumerable<T>> childrenOf)
            where T : class
        {
            if (string.IsNullOrEmpty(path)) return null;
            IEnumerable<T> level = roots;
            T? current = null;
            foreach (var segment in path!.Split('/'))
            {
                if (segment.Length == 0) continue; // "//", a trailing "/": an empty name is always written "[i]"
                current = Child(level, segment, nameOf);
                if (current == null) return null;
                level = childrenOf(current);
            }
            return current;
        }

        /// <summary>The node among <paramref name="level"/> that <paramref name="segment"/> names: "Name[i]", else a literal name.</summary>
        public static T? Child<T>(IEnumerable<T> level, string segment, Func<T, string> nameOf) where T : class
        {
            var nodes = level as IList<T> ?? level.ToList();

            var match = Indexed.Match(segment);
            if (match.Success && int.TryParse(match.Groups[2].Value, out var index))
            {
                var name = match.Groups[1].Value;
                foreach (var node in nodes)
                {
                    if (nameOf(node) != name) continue;
                    if (index-- == 0) return node;
                }
            }

            foreach (var node in nodes)
                if (nameOf(node) == segment) return node;
            return null;
        }

        private static bool NeedsIndex(string name) => name.Length == 0 || Indexed.IsMatch(name);
    }
}
