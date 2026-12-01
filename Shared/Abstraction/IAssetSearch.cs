using System.Collections.Generic;

namespace AkerMcp.Shared.Abstraction
{
    /// <summary>
    /// Finding the project's assets — materials, prefabs, scenes, sounds, scriptable data — without an execute script that
    /// walks the asset database by hand. Read-only and separate from <see cref="IAssetManager"/>, which no engine
    /// implements and whose writes nothing here needs.
    /// </summary>
    public interface IAssetSearch
    {
        /// <summary>
        /// Assets whose name matches <paramref name="query"/> (a glob with * and ?, or a plain substring; empty for all),
        /// of the type <paramref name="typeFilter"/> names when given (the engine's class name: Material, PackedScene,
        /// SoundAsset), at most <paramref name="maxResults"/>, folders left out.
        /// </summary>
        IReadOnlyList<AssetInfo> Search(string query, string? typeFilter, int maxResults);

        /// <summary>The asset at an engine path (Assets/..., res://..., a Stride URL), loaded for inspection; null when none is there.</summary>
        object? LoadAsset(string assetPath);
    }
}
