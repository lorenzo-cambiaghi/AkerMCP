namespace AkerMcp.Shared.Abstraction
{
    /// <summary>
    /// An editor that can be editing something other than a scene: Unity's Prefab Mode, where scene paths start at the
    /// prefab's root. Optional, found by a type check on the <see cref="IEditorContext"/>; get_project_info reports it, so
    /// the model knows why the scene it saw a moment ago is not what the paths reach now.
    /// </summary>
    public interface IEditingStage
    {
        /// <summary>What is being edited instead of the scene ("Prefab Mode: Assets/Crate.prefab"), or null.</summary>
        string? CurrentStage { get; }
    }
}
