#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using AkerMcp.Shared.Abstraction;
using Stride.Core.Assets.Editor.ViewModel;

namespace AkerMcp.StrideAdapter
{
    /// <summary>
    /// search_assets over the session's packages: each asset by its URL ("Materials/Red"), its name and its asset type
    /// (MaterialAsset, SceneAsset, SoundAsset). inspect reads the asset object of a URL.
    /// </summary>
    public sealed class StrideAssetSearch : IAssetSearch
    {
        private readonly SessionViewModel _session;

        public StrideAssetSearch(SessionViewModel session) => _session = session;

        public IReadOnlyList<AssetInfo> Search(string query, string? typeFilter, int maxResults)
        {
            query = query?.Trim() ?? "";
            var glob = query.IndexOf('*') >= 0 || query.IndexOf('?') >= 0;
            var pattern = glob
                ? new Regex("^" + Regex.Escape(query).Replace("\\*", ".*").Replace("\\?", ".") + "$", RegexOptions.IgnoreCase)
                : null;

            var results = new List<AssetInfo>();
            foreach (var asset in _session.AllAssets)
            {
                var name = asset.Name ?? "";
                if (pattern != null ? !pattern.IsMatch(name) : query.Length > 0 && name.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                var type = asset.AssetType;
                if (typeFilter != null && !MatchesType(type, typeFilter.Trim())) continue;
                results.Add(new AssetInfo { Path = asset.Url, Name = name, TypeName = type.Name });
                if (results.Count >= maxResults) break;
            }
            return results;
        }

        public object? LoadAsset(string assetPath) =>
            _session.AllAssets.FirstOrDefault(a => string.Equals(a.Url, assetPath, StringComparison.OrdinalIgnoreCase))?.Asset;

        /// <summary>
        /// "Material" finds MaterialAsset: the asset classes carry the suffix, the names a person types do not. The class
        /// or any it derives from or implements counts, so "Model" finds ProceduralModelAsset too (IModelAsset).
        /// </summary>
        private static bool MatchesType(Type type, string filter)
        {
            bool Named(string name) =>
                string.Equals(name, filter, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, filter + "Asset", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "I" + filter + "Asset", StringComparison.OrdinalIgnoreCase);
            for (var t = type; t != null; t = t.BaseType)
                if (Named(t.Name)) return true;
            return type.GetInterfaces().Any(i => Named(i.Name));
        }
    }
}
