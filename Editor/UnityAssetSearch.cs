#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using AkerMcp.Shared.Abstraction;

namespace AkerMcp.Unity
{
    /// <summary>
    /// search_assets on the AssetDatabase, in Assets/ (the project's own; packages are not searched): FindAssets with
    /// Unity's own filter ("name t:Type"), and a glob applied to the file name afterwards, since FindAssets matches words,
    /// not patterns. A glob hands FindAssets its longest literal part, so "Enemy*" does not walk every asset of the project.
    /// </summary>
    public class UnityAssetSearch : IAssetSearch
    {
        private static readonly string[] SearchedFolders = { "Assets" };

        public IReadOnlyList<AssetInfo> Search(string query, string? typeFilter, int maxResults)
        {
            query = query?.Trim() ?? "";
            var glob = query.IndexOf('*') >= 0 || query.IndexOf('?') >= 0;
            var nameTerm = glob ? LongestLiteral(query) : query;
            var filter = (nameTerm + (string.IsNullOrWhiteSpace(typeFilter) ? "" : " t:" + typeFilter!.Trim())).Trim();
            var pattern = glob
                ? new Regex("^" + Regex.Escape(query).Replace("\\*", ".*").Replace("\\?", ".") + "$", RegexOptions.IgnoreCase)
                : null;

            var results = new List<AssetInfo>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var guid in AssetDatabase.FindAssets(filter, SearchedFolders))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                // A guid comes back once per matching sub-asset (the sprites of one texture): one row per file.
                if (string.IsNullOrEmpty(path) || !seen.Add(path) || AssetDatabase.IsValidFolder(path)) continue;
                var name = Path.GetFileNameWithoutExtension(path);
                if (pattern != null && !pattern.IsMatch(name)) continue;
                results.Add(new AssetInfo
                {
                    Path = path,
                    Name = name,
                    TypeName = AssetDatabase.GetMainAssetTypeAtPath(path)?.Name ?? "",
                });
                if (results.Count >= maxResults) break;
            }
            return results;
        }

        /// <summary>
        /// The asset at a path as inspect should show it. A material by its shader's properties: reflection over Material
        /// gave "[Color]" placeholders, and its color/mainTexture getters log an error on every shader without _Color or
        /// _MainTex. A prefab by its components and children, which reflection over GameObject does not list. Anything else
        /// as itself (a ScriptableObject's fields read well through reflection).
        /// </summary>
        public object? LoadAsset(string assetPath)
        {
            if (!assetPath.StartsWith("Assets/", StringComparison.Ordinal) && !assetPath.StartsWith("Packages/", StringComparison.Ordinal))
                return null;
            var asset = AssetDatabase.LoadMainAssetAtPath(assetPath);
            return asset switch
            {
                null => null,
                Material material => Describe(material),
                GameObject prefab => Describe(prefab),
                _ => asset,
            };
        }

        private static Dictionary<string, object?> Describe(Material material)
        {
            var view = new Dictionary<string, object?>
            {
                ["shader"] = material.shader != null ? material.shader.name : null,
                ["renderQueue"] = material.renderQueue,
            };
            var shader = material.shader;
            if (shader == null) return view;
            for (int i = 0; i < shader.GetPropertyCount(); i++)
            {
                var name = shader.GetPropertyName(i);
                view[name] = shader.GetPropertyType(i) switch
                {
                    UnityEngine.Rendering.ShaderPropertyType.Color => material.GetColor(name),
                    UnityEngine.Rendering.ShaderPropertyType.Vector => material.GetVector(name),
                    UnityEngine.Rendering.ShaderPropertyType.Float => material.GetFloat(name),
                    UnityEngine.Rendering.ShaderPropertyType.Range => material.GetFloat(name),
                    UnityEngine.Rendering.ShaderPropertyType.Texture => material.GetTexture(name) is { } texture ? AssetPathOr(texture) : null,
                    _ => null,
                };
            }
            return view;
        }

        private static Dictionary<string, object?> Describe(GameObject prefab) => new Dictionary<string, object?>
        {
            ["components"] = string.Join(", ", prefab.GetComponents<Component>().Where(c => c != null).Select(c => c.GetType().Name)),
            ["children"] = string.Join(", ", ScenePaths.Segments(
                Enumerable.Range(0, prefab.transform.childCount).Select(i => prefab.transform.GetChild(i).gameObject), go => go.name)),
        };

        private static string AssetPathOr(UnityEngine.Object o)
        {
            var path = AssetDatabase.GetAssetPath(o);
            return string.IsNullOrEmpty(path) ? o.name : path;
        }

        // "Enemy*Boss" → "Enemy": what FindAssets can narrow by before the pattern runs.
        private static string LongestLiteral(string glob) =>
            glob.Split('*', '?').OrderByDescending(part => part.Length).FirstOrDefault()?.Trim() ?? "";
    }
}
