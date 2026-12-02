using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace AkerMcp.Client
{
    /// <summary>What MSBuild's console output says a build wrote.</summary>
    public static class BuildOutput
    {
        // "  My Game.Windows -> C:\Games\My Game\Bin\Windows\Debug\My Game.Windows.dll": the project's name runs up to the
        // arrow and may hold spaces, as Game Studio's own names do. It used to be one word: a game called "My Game" was
        // built, and then reported as not found.
        private static readonly Regex Built = new Regex(@"^\s*(?<project>.+?) -> (?<path>.+\.dll)\s*$", RegexOptions.Multiline);

        /// <summary>The assemblies the build wrote for <paramref name="projectName"/>, in the order it said so.</summary>
        public static IReadOnlyList<string> AssembliesOf(string buildOutput, string projectName)
        {
            var found = new List<string>();
            foreach (Match m in Built.Matches(buildOutput ?? ""))
            {
                if (string.Equals(m.Groups["project"].Value.Trim(), projectName, StringComparison.OrdinalIgnoreCase))
                    found.Add(m.Groups["path"].Value.Trim());
            }
            return found;
        }
    }
}
