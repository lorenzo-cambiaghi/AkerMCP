using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace AkerMcp.Shared.Setup
{
    /// <summary>One installed server version and what cleanup decided about it.</summary>
    public sealed class InstalledServerVersion
    {
        public string Version { get; set; } = "";
        public string Directory { get; set; } = "";
        public long Bytes { get; set; }

        /// <summary>False when the folder holds no server for this machine: an install that stopped halfway.</summary>
        public bool Complete { get; set; }

        /// <summary>Why it stays, or null when it is to be removed.</summary>
        public string? KeptBecause { get; set; }

        /// <summary>Moved out of the way, so nothing can start it any more.</summary>
        public bool Removed { get; set; }

        /// <summary>Its files are gone from the disk too; false when some could not be deleted yet.</summary>
        public bool Freed { get; set; }

        /// <summary>Why a removal did not happen, or null.</summary>
        public string? Error { get; set; }
    }

    /// <summary>The cleanup plan, and the config files it could not read (any of them stops the cleanup).</summary>
    public sealed class ServerCleanupPlan
    {
        public List<InstalledServerVersion> Versions { get; } = new List<InstalledServerVersion>();
        public List<string> UnreadableConfigs { get; } = new List<string>();
    }

    /// <summary>
    /// Removes installed server versions nothing uses any more: every release leaves about 70 MB under
    /// <see cref="ServerInstall.Root"/>, and nothing deleted them.
    /// <para>
    /// A version stays when any client config names it, read as text so that every form counts: a path into its folder
    /// (Claude Code's per-project entries, an entry not called game-engine, one written by hand, TOML as well as JSON) or
    /// an npx entry pinned to it (aker-mcp@1.6.0). It also stays when it is the newest complete one (the npm launcher starts
    /// it while it downloads a release), the server doing the cleanup, younger than an hour (an install whose config is
    /// still being written), or kept by the caller (a config this code does not know of).
    /// </para>
    /// <para>
    /// A config that exists but cannot be read stops everything: the versions only it names would otherwise go. The configs
    /// are read again right before deleting, for one a client was rewriting at the first read.
    /// </para>
    /// <para>
    /// A folder is moved aside before it is deleted. On Windows a folder holding a running server cannot be moved, so a
    /// version a process is running right now is reported and left whole, never half deleted.
    /// </para>
    /// </summary>
    public static class ServerCleanup
    {
        public static readonly TimeSpan DefaultMinimumAge = TimeSpan.FromHours(1);

        private const string TrashPrefix = ".trash-";
        private static readonly Regex VersionFolder = new Regex(@"^v([0-9]+\.[0-9]+\.[0-9]+)$", RegexOptions.CultureInvariant);
        private static readonly Regex PinnedNpx = new Regex(@"aker-mcp@v?([0-9]+\.[0-9]+\.[0-9]+)(?![0-9.])", RegexOptions.CultureInvariant);

        private static bool CaseInsensitivePaths =>
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

        /// <summary>"1.6.0" or "v1.6.0" as 1.6.0, or null when it is not a three-part version.</summary>
        public static string? NormalizeVersion(string text)
        {
            var match = Regex.Match(text.Trim(), @"^[vV]?([0-9]+\.[0-9]+\.[0-9]+)$", RegexOptions.CultureInvariant);
            return match.Success && System.Version.TryParse(match.Groups[1].Value, out _) ? match.Groups[1].Value : null;
        }

        /// <summary>The version folders under <paramref name="root"/>, oldest first, with their size and whether they hold a server.</summary>
        public static List<InstalledServerVersion> Installed(string root)
        {
            var found = new List<(System.Version order, InstalledServerVersion item)>();
            if (!System.IO.Directory.Exists(root)) return new List<InstalledServerVersion>();
            var runtimeId = ServerInstall.RuntimeId;
            foreach (var dir in System.IO.Directory.GetDirectories(root))
            {
                var match = VersionFolder.Match(Path.GetFileName(dir));
                if (!match.Success || !System.Version.TryParse(match.Groups[1].Value, out var order)) continue;
                var version = match.Groups[1].Value;
                found.Add((order, new InstalledServerVersion
                {
                    Version = version,
                    Directory = dir,
                    Bytes = SizeOf(dir),
                    Complete = runtimeId == null || File.Exists(ServerInstall.ExecutablePath(version, root, runtimeId)),
                }));
            }
            return found.OrderBy(f => f.order).Select(f => f.item).ToList();
        }

        /// <summary>
        /// The versions the config files name, as version → the files that name it; a file that exists but cannot be read
        /// goes to <paramref name="unreadable"/>. A file is read as text and searched for a path into a version folder (the
        /// root's last two folders, AkerMcp/server, so that a path written with an environment variable or ~ counts too;
        /// separators / or \, doubled by JSON escaping) and for an npx entry pinned to a version.
        /// </summary>
        public static Dictionary<string, List<string>> ReferencedVersions(IEnumerable<string> configFiles, string root, List<string> unreadable)
        {
            var patterns = new[] { ReferencePattern(root), PinnedNpx };
            var found = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var file in configFiles.Distinct())
            {
                if (!File.Exists(file)) continue;
                string text;
                try { text = File.ReadAllText(file); }
                catch (Exception)
                {
                    unreadable.Add(file);
                    continue;
                }
                foreach (var pattern in patterns)
                foreach (Match match in pattern.Matches(text))
                {
                    var version = match.Groups[1].Value;
                    if (!found.TryGetValue(version, out var files)) found[version] = files = new List<string>();
                    if (!files.Contains(file)) files.Add(file);
                }
            }
            return found;
        }

        /// <summary>
        /// Every installed version, each with <see cref="InstalledServerVersion.KeptBecause"/> set or null.
        /// <paramref name="describe"/> turns a config file into the name shown for it (a client's name).
        /// </summary>
        public static ServerCleanupPlan Plan(string root, IEnumerable<string> configFiles, IEnumerable<string> keep,
            string? runningVersion, Func<string, string>? describe = null, TimeSpan? minimumAge = null, DateTime? now = null)
        {
            var plan = new ServerCleanupPlan();
            plan.Versions.AddRange(Installed(root));
            var referenced = ReferencedVersions(configFiles, root, plan.UnreadableConfigs);
            var kept = new HashSet<string>(keep.Select(v => NormalizeVersion(v) ?? v), StringComparer.Ordinal);
            var running = runningVersion == null ? null : NormalizeVersion(runningVersion);
            var newest = plan.Versions.LastOrDefault(v => v.Complete)?.Version;
            var youngerThan = (now ?? DateTime.UtcNow) - (minimumAge ?? DefaultMinimumAge);

            foreach (var item in plan.Versions)
            {
                var reasons = new List<string>();
                if (referenced.TryGetValue(item.Version, out var files))
                    reasons.Add("named by " + string.Join(", ", files.Select(f => describe?.Invoke(f) ?? f)));
                if (item.Version == running) reasons.Add("this server");
                if (item.Version == newest) reasons.Add("the newest (npx starts it while it downloads a release)");
                if (kept.Contains(item.Version)) reasons.Add("--keep");
                if (CreatedUtc(item.Directory) > youngerThan) reasons.Add("installed less than an hour ago");
                item.KeptBecause = reasons.Count > 0 ? string.Join("; ", reasons) : null;
            }
            return plan;
        }

        /// <summary>
        /// Removes what the plan does not keep, after reading the configs once more (a version named now stays), and the
        /// leftovers of an earlier run. Nothing is removed when a config cannot be read, either time.
        /// </summary>
        public static void Execute(ServerCleanupPlan plan, string root, IEnumerable<string> configFiles)
        {
            if (plan.UnreadableConfigs.Count > 0) return;
            var unreadable = new List<string>();
            var referenced = ReferencedVersions(configFiles, root, unreadable);
            if (unreadable.Count > 0)
            {
                plan.UnreadableConfigs.AddRange(unreadable);
                return;
            }

            foreach (var trash in System.IO.Directory.Exists(root) ? System.IO.Directory.GetDirectories(root, TrashPrefix + "*") : Array.Empty<string>())
                TryDelete(trash);

            foreach (var item in plan.Versions)
            {
                if (item.KeptBecause != null) continue;
                if (referenced.ContainsKey(item.Version))
                {
                    item.KeptBecause = "named by a config that changed while cleanup ran";
                    continue;
                }
                var trash = Path.Combine(root, TrashPrefix + Guid.NewGuid().ToString("N"));
                try
                {
                    System.IO.Directory.Move(item.Directory, trash);
                }
                catch (DirectoryNotFoundException)
                {
                    item.Error = "it was gone already";
                    continue;
                }
                catch (IOException)
                {
                    // A sharing violation: on Windows, a file in it is open — the server is running.
                    item.Error = "a process is running it right now";
                    continue;
                }
                catch (Exception ex)
                {
                    item.Error = $"{ex.GetType().Name}: {ex.Message}";
                    continue;
                }
                item.Removed = true;
                item.Freed = TryDelete(trash); // what cannot be deleted now stays in the trash folder, and the next run removes it
            }
        }

        private static Regex ReferencePattern(string root)
        {
            var full = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parts = full.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            const string separator = @"[\\/]+";
            var tail = string.Join(separator, parts.Skip(Math.Max(0, parts.Length - 2)).Select(Regex.Escape));
            var options = RegexOptions.CultureInvariant | (CaseInsensitivePaths ? RegexOptions.IgnoreCase : RegexOptions.None);
            // The tail alone covers the full path too: every full path into a version folder ends with it.
            return new Regex(tail + separator + @"v([0-9]+\.[0-9]+\.[0-9]+)(?![0-9.])", options);
        }

        private static DateTime CreatedUtc(string dir)
        {
            try { return System.IO.Directory.GetCreationTimeUtc(dir); }
            catch (Exception) { return DateTime.MaxValue; } // unknown: treated as new, so kept
        }

        private static long SizeOf(string dir)
        {
            try
            {
                return new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
            }
            catch (Exception) { return 0; }
        }

        private static bool TryDelete(string dir)
        {
            try
            {
                System.IO.Directory.Delete(dir, recursive: true);
                return true;
            }
            catch (Exception) { return false; }
        }
    }
}
