#if TOOLS
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Godot;
using AkerMcp.Shared.Abstraction;

namespace AkerMcp.GodotAdapter
{
    /// <summary>
    /// search_assets over the editor's file system index: every resource by its res:// path, its file name and the class
    /// Godot gives it (PackedScene, Texture2D, AudioStreamWAV). A type matches its subclasses too ("Texture" finds a
    /// Texture2D). inspect loads a res:// path.
    /// </summary>
    public class GodotAssetSearch : IAssetSearch
    {
        public IReadOnlyList<AssetInfo> Search(string query, string? typeFilter, int maxResults)
        {
            query = query?.Trim() ?? "";
            var glob = query.IndexOf('*') >= 0 || query.IndexOf('?') >= 0;
            var pattern = glob
                ? new Regex("^" + Regex.Escape(query).Replace("\\*", ".*").Replace("\\?", ".") + "$", RegexOptions.IgnoreCase)
                : null;

            var filesystem = EditorInterface.Singleton.GetResourceFilesystem();
            // During the first scan the index is empty or stale: an empty answer would read as "no such asset".
            if (filesystem.IsScanning())
                throw new InvalidOperationException("Godot is still scanning the project's files; search again in a moment.");
            var results = new List<AssetInfo>();
            Walk(filesystem.GetFilesystem(), query, pattern, typeFilter?.Trim(), maxResults, results);
            return results;
        }

        private static void Walk(EditorFileSystemDirectory dir, string query, Regex? pattern, string? typeFilter, int max, List<AssetInfo> results)
        {
            for (int i = 0; i < dir.GetFileCount() && results.Count < max; i++)
            {
                var name = Path.GetFileNameWithoutExtension(dir.GetFile(i));
                if (pattern != null ? !pattern.IsMatch(name) : query.Length > 0 && name.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                var type = dir.GetFileType(i).ToString();
                // A custom resource (a C# [GlobalClass] Resource) is "Resource" to the file system: its script class
                // is the type a person means.
                var scriptClass = dir.GetFileScriptClassName(i);
                if (!string.IsNullOrEmpty(scriptClass)) type = scriptClass;
                if (typeFilter != null && !string.Equals(type, typeFilter, StringComparison.OrdinalIgnoreCase)
                    && !(ClassDB.ClassExists(typeFilter) && ClassDB.ClassExists(type) && ClassDB.IsParentClass(type, typeFilter)))
                    continue;
                results.Add(new AssetInfo { Path = dir.GetFilePath(i), Name = name, TypeName = type });
            }
            for (int i = 0; i < dir.GetSubdirCount() && results.Count < max; i++)
                Walk(dir.GetSubdir(i), query, pattern, typeFilter, max, results);
        }

        public object? LoadAsset(string assetPath) =>
            assetPath.StartsWith("res://", StringComparison.Ordinal) && ResourceLoader.Exists(assetPath)
                ? ResourceLoader.Load(assetPath)
                : null;
    }
}
#endif
