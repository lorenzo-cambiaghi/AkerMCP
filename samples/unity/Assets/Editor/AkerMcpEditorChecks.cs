using System;
using System.Collections.Generic;
using System.Reflection;
using AkerMcp.Shared.Abstraction;
using AkerMcp.Unity;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

/// <summary>
/// Checks of the adapter's mechanisms inside a real Unity editor, where the loopback suite cannot reach: undo, the dirty
/// mark, prefab overrides. Requests go through the plugin's own dispatcher, queued and pumped the way the editor tick does.
/// Everything is made under Assets/_AkerMcpChecks and deleted at the end.
/// <code>
/// Unity.exe -batchmode -projectPath samples/unity -executeMethod AkerMcpEditorChecks.Run -logFile checks.log
/// </code>
/// The exit code is the number of failed checks (capped at 1); grep the log for "[checks]".
/// </summary>
public static class AkerMcpEditorChecks
{
    private const string Folder = "Assets/_AkerMcpChecks";
    private static int _passed, _failed;
    private static UnityMainThreadDispatcher _dispatcher;

    [MenuItem("AkerMcp/Run Editor Checks")]
    public static void RunFromMenu()
    {
        if (!EditorUtility.DisplayDialog("AkerMcp editor checks",
                "The checks open scenes of their own and clear the undo history. Run them?", "Run", "Cancel"))
            return;
        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
        RunChecks();
    }

    public static void Run()
    {
        RunChecks();
        EditorApplication.Exit(_failed == 0 ? 0 : 1);
    }

    private static void RunChecks()
    {
        _passed = _failed = 0;
        _dispatcher = new UnityMainThreadDispatcher();
        try
        {
            Prepare();
            // Each on its own: one that throws is a failure, and the rest still run.
            Section(EachRequestIsOneUndoStep);
            Section(AReadDuringAUserDragDoesNotSplitIt);
            Section(ABatchOfEditsIsOneStep);
            Section(SelectIsAStepOfItsOwn);
            Section(GameObjectPropertiesUndo);
            Section(ScriptFieldsAreRecorded);
            Section(NestedPathRecordsTheObjectThatChanges);
            Section(AssetReachedThroughTheSceneIsMarkedChanged);
            Section(MaterialWritesGiveTheRendererItsOwnCopy);
            Section(AMaterialSharedInTheSceneIsCopied);
            Section(AValueThatDoesNotFitLeavesNoCopy);
            Section(ParticleSystemModulesTakeTheWrite);
            Section(PrefabInstanceEditSurvivesReload);
            Section(FailedWriteLeavesNoUndoStep);
        }
        catch (Exception ex)
        {
            _failed++;
            Debug.LogError("[checks] CRASH in setup " + ex);
        }
        finally
        {
            _dispatcher.Unregister();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }
        Debug.Log($"[checks] {_passed} passed, {_failed} failed");
    }

    // ---- the checks ----

    private static void EachRequestIsOneUndoStep()
    {
        var graph = new UnitySceneGraph();
        Request(() => graph.CreateNode("Cube", "Probe", null));
        Request(() => Node("/Probe").SetProperty("position", new Vector3(1, 2, 3)));
        Request(() => Node("/Probe").SetProperty("localScale", new Vector3(2, 2, 2)));
        Request(() => Node("/Probe").GetProperty("position")); // a read: must not take a Ctrl+Z of its own

        Undo.PerformUndo();
        var probe = GameObject.Find("Probe");
        Check(probe != null && probe.transform.localScale == Vector3.one, "one Ctrl+Z takes back the last change (scale)");
        Check(probe != null && probe.transform.position == new Vector3(1, 2, 3), "... and only that: the position stays");

        Undo.PerformUndo();
        Check(probe != null && probe.transform.position == Vector3.zero, "the next Ctrl+Z takes back the position");

        Undo.PerformUndo();
        Check(GameObject.Find("Probe") == null, "the next one takes back the create");
    }

    /// <summary>
    /// The undo group opens at a request's first change, not when it starts: a poll (get_property, refresh_scripts) that
    /// lands while the user drags a handle must not cut the drag into two Ctrl+Z steps.
    /// </summary>
    private static void AReadDuringAUserDragDoesNotSplitIt()
    {
        Request(() => new UnitySceneGraph().CreateNode("Cube", "Dragged", null));
        var t = GameObject.Find("Dragged").transform;

        // A mouse-down opens the user's group, and every frame of the drag records into it.
        Undo.IncrementCurrentGroup();
        Undo.RecordObject(t, "Drag");
        t.position = new Vector3(1, 0, 0);
        Request(() => Node("/Dragged").GetProperty("position"));
        Undo.RecordObject(t, "Drag");
        t.position = new Vector3(2, 0, 0);
        Undo.FlushUndoRecordObjects();

        Undo.PerformUndo();
        Check(t.position == Vector3.zero, "a read landing in the middle of a user's drag leaves the drag one Ctrl+Z step");
    }

    /// <summary>
    /// set_properties applies its edits in one main-thread action: on Unity that is one undo group, so one Ctrl+Z takes
    /// back edits on several objects together.
    /// </summary>
    private static void ABatchOfEditsIsOneStep()
    {
        var graph = new UnitySceneGraph();
        Request(() => graph.CreateNode("Cube", "BatchA", null));
        Request(() => graph.CreateNode("Cube", "BatchB", null));
        Request(() =>
        {
            Node("/BatchA").SetProperty("position", new Vector3(5, 0, 0));
            Node("/BatchB").SetProperty("localScale", new Vector3(3, 3, 3));
            Node("/BatchB").SetProperty("name", "BatchB2");
        });
        var a = GameObject.Find("BatchA");
        var b = GameObject.Find("BatchB2");
        Check(a != null && b != null && a.transform.position.x == 5f && b.transform.localScale.x == 3f, "(setup) the batch applied");

        Undo.PerformUndo();
        Check(a != null && b != null && a.transform.position == Vector3.zero && b.transform.localScale == Vector3.one && b.name == "BatchB",
            "one Ctrl+Z takes back every edit of a batch, on both objects");
        Check(GameObject.Find("BatchA") != null, "... and only the batch: the objects created before it stay");
    }

    /// <summary>Unity records a selection change in Undo: select is its own step, not part of the edit before it.</summary>
    private static void SelectIsAStepOfItsOwn()
    {
        Request(() => new UnitySceneGraph().CreateNode("Cube", "Picked", null));
        Request(() => Node("/Picked").SetProperty("position", new Vector3(0, 4, 0)));
        Request(() => new UnityEditorContext().SetSelection("/Picked"));
        Undo.PerformUndo();
        var picked = GameObject.Find("Picked");
        Check(picked != null && picked.transform.position == new Vector3(0, 4, 0), "Ctrl+Z after select does not take back the edit before it");
    }

    private static void GameObjectPropertiesUndo()
    {
        var graph = new UnitySceneGraph();
        Request(() => graph.CreateNode("Cube", "Named", null));
        Request(() => Node("/Named").SetProperty("name", "Renamed"));
        Request(() => Node("/Renamed").SetProperty("activeSelf", false));
        var go = FindIncludingInactive("Renamed");
        Check(go != null && !go.activeSelf, "name and activeSelf are set");

        Undo.PerformUndo();
        Check(go != null && go.activeSelf, "Ctrl+Z reactivates the object");
        Undo.PerformUndo();
        Check(go != null && go.name == "Named", "Ctrl+Z restores the name");
    }

    /// <summary>
    /// A script's fields are written through reflection, with no native setter to mark anything: before the recorder the
    /// scene did not even turn dirty, so the edit could be closed without a prompt and lost.
    /// </summary>
    private static void ScriptFieldsAreRecorded()
    {
        var graph = new UnitySceneGraph();
        Request(() => graph.CreateNode("AkerMcpCheckTarget", "Scripted", null));
        var scene = SceneManager.GetActiveScene();
        EditorSceneManager.SaveScene(scene);
        Check(!scene.isDirty, "(setup) the scene is saved");

        Request(() => Node("/Scripted").SetProperty("AkerMcpCheckTarget.speed", "5"));
        Request(() => Node("/Scripted").SetProperty("AkerMcpCheckTarget.tuning.jump", "3"));
        var target = GameObject.Find("Scripted").GetComponent<AkerMcpCheckTarget>();
        Check(target.speed == 5f && target.tuning.jump == 3f, "a script's field and a field of its nested class are set");
        Check(scene.isDirty, "a script field written by set_property marks the scene dirty");

        Undo.PerformUndo();
        Check(target.tuning.jump == 1f && target.speed == 5f, "Ctrl+Z takes back the nested field (the script recorded, not the plain class)");
        Undo.PerformUndo();
        Check(target.speed == 1f, "and then the field");
    }

    /// <summary>An asset reached through a scene object is the object that changes: it is the one marked, so it is saved.</summary>
    private static void AssetReachedThroughTheSceneIsMarkedChanged()
    {
        var asset = ScriptableObject.CreateInstance<AkerMcpCheckAsset>();
        AssetDatabase.CreateAsset(asset, Folder + "/Settings.asset");
        var holder = new GameObject("Configured").AddComponent<AkerMcpCheckTarget>();
        holder.settings = asset;
        var scene = SceneManager.GetActiveScene();
        EditorSceneManager.SaveScene(scene);
        EditorUtility.ClearDirty(asset);

        Request(() => Node("/Configured").SetProperty("AkerMcpCheckTarget.settings.gravity", "1.62"));
        Check(Mathf.Approximately(asset.gravity, 1.62f), "a field of an asset referenced by a script is set");
        Check(EditorUtility.IsDirty(asset), "the asset is marked changed");
        Check(!scene.isDirty, "the scene object the path went through is not: an asset edit does not make the scene dirty");

        Request(() => new UnitySceneManager().SaveScene(null));
        var onDisk = System.IO.File.ReadAllText(Folder + "/Settings.asset");
        Check(!EditorUtility.IsDirty(asset) && onDisk.Contains("gravity: 1.62"), "save_scene writes the asset to disk too");

        Undo.PerformUndo();
        Check(Mathf.Approximately(asset.gravity, 9.81f), "Ctrl+Z restores the asset's field");
    }

    private static void NestedPathRecordsTheObjectThatChanges()
    {
        var material = new Material(AssetDatabase.GetBuiltinExtraResource<Material>("Default-Material.mat")) { name = "Checks" };
        AssetDatabase.CreateAsset(material, Folder + "/Checks.mat");
        AssetDatabase.SaveAssets();
        var original = material.color;

        var graph = new UnitySceneGraph();
        Request(() => graph.CreateNode("Cube", "Painted", null));
        GameObject.Find("Painted").GetComponent<MeshRenderer>().sharedMaterial = material;

        Request(() => Node("/Painted").SetProperty("MeshRenderer.sharedMaterial.color", Color.green));
        Check(material.color == Color.green, "a nested path writes the material");

        Undo.PerformUndo();
        Check(material.color == original, "Ctrl+Z restores the material's colour");
    }

    /// <summary>
    /// material means what it means in a script, this renderer's own copy: made once, reused, in Undo as a created object,
    /// and made without Unity's renderer.material getter, which in edit mode logs an Error for it.
    /// </summary>
    private static void MaterialWritesGiveTheRendererItsOwnCopy()
    {
        var graph = new UnitySceneGraph();
        Request(() => graph.CreateNode("Cube", "Own", null));
        Request(() => graph.CreateNode("Cube", "Other", null));
        var renderer = GameObject.Find("Own").GetComponent<MeshRenderer>();
        var shared = renderer.sharedMaterial;
        var sharedColor = shared.color;

        var errors = new List<string>();
        Application.LogCallback listen = (message, stack, type) => { if (type != LogType.Log && type != LogType.Warning) errors.Add(message); };
        Application.logMessageReceived += listen;
        Request(() => Node("/Own").SetProperty("MeshRenderer.material.color", Color.red));
        var copy = renderer.sharedMaterial;
        Request(() => Node("/Own").SetProperty("MeshRenderer.material.color", Color.blue));
        Application.logMessageReceived -= listen;

        Check(copy != shared && copy.color != sharedColor, "material.color gives this renderer its own copy");
        Check(shared.color == sharedColor && GameObject.Find("Other").GetComponent<MeshRenderer>().sharedMaterial.color == sharedColor,
            "the shared material, and every other object using it, are untouched");
        Check(renderer.sharedMaterial == copy && copy.color == Color.blue, "a second write reuses the copy");
        Check(errors.Count == 0, "Unity logs no error for it" + (errors.Count > 0 ? ": " + errors[0] : ""));

        Undo.PerformUndo();
        Check(copy != null && copy.color == Color.red, "Ctrl+Z takes back the second colour");
        Undo.PerformUndo();
        Check(renderer.sharedMaterial == shared, "the next gives the renderer its original material back");
        Check(copy == null, "... and removes the copy");
    }

    /// <summary>A material a script made and gave to two renderers is not this one's own: it is copied, not recoloured for both.</summary>
    private static void AMaterialSharedInTheSceneIsCopied()
    {
        var graph = new UnitySceneGraph();
        Request(() => graph.CreateNode("Cube", "TwinA", null));
        Request(() => graph.CreateNode("Cube", "TwinB", null));
        var a = GameObject.Find("TwinA").GetComponent<MeshRenderer>();
        var b = GameObject.Find("TwinB").GetComponent<MeshRenderer>();
        var scriptMade = new Material(a.sharedMaterial) { name = "ScriptMade", color = Color.white };
        a.sharedMaterial = scriptMade;
        b.sharedMaterial = scriptMade;

        Request(() => Node("/TwinA").SetProperty("MeshRenderer.material.color", Color.green));
        Check(a.sharedMaterial != scriptMade && a.sharedMaterial.color == Color.green && b.sharedMaterial == scriptMade && scriptMade.color == Color.white,
            "a material shared by two renderers is copied for the one written, the other keeps it");

        var filter = GameObject.Find("TwinA").GetComponent<MeshFilter>();
        var cube = filter.sharedMesh;
        Request(() => Node("/TwinA").SetProperty("MeshFilter.mesh.name", "Mine"));
        Check(filter.sharedMesh != cube && filter.sharedMesh.name == "Mine" && cube.name == "Cube",
            "MeshFilter.mesh works the same way: an own copy of the mesh, the built-in cube untouched");
    }

    /// <summary>
    /// The value is converted before anything is copied or recorded: a value refused only at the last step used to leave
    /// the material copy, and an undo step, behind the error.
    /// </summary>
    private static void AValueThatDoesNotFitLeavesNoCopy()
    {
        Request(() => new UnitySceneGraph().CreateNode("Cube", "Plain", null));
        var renderer = GameObject.Find("Plain").GetComponent<MeshRenderer>();
        var shared = renderer.sharedMaterial;
        var before = UndoRecordCount();

        string error = null;
        try { Request(() => Node("/Plain").SetProperty("MeshRenderer.material.color", "not a colour")); }
        catch (Exception ex) { error = ex.Message; }
        Check(error != null, "a value that does not fit is refused");
        Check(renderer.sharedMaterial == shared, "... before the material getter makes a copy");
        Check(before < 0 || UndoRecordCount() == before, "... and it leaves no undo step");
    }

    /// <summary>
    /// ParticleSystem.main is a read-only property handing out a struct that is a handle onto the particle system: the
    /// write lands through it, and the call used to report "read-only" after making it.
    /// </summary>
    private static void ParticleSystemModulesTakeTheWrite()
    {
        Request(() => new UnitySceneGraph().CreateNode("ParticleSystem", "Sparks", null));
        var particles = GameObject.Find("Sparks").GetComponent<ParticleSystem>();

        string error = null;
        try { Request(() => Node("/Sparks").SetProperty("ParticleSystem.main.startSpeedMultiplier", "7")); }
        catch (Exception ex) { error = ex.Message; }
        Check(error == null && particles.main.startSpeedMultiplier == 7f, "ParticleSystem.main.startSpeedMultiplier is set, and reported set" + (error != null ? ": " + error : ""));

        error = null;
        try { Request(() => Node("/Sparks").SetProperty("ParticleSystem.main.startSpeed", "9")); }
        catch (Exception ex) { error = ex.Message; }
        Check(error == null && particles.main.startSpeed.constant == 9f, "ParticleSystem.main.startSpeed takes a number (a MinMaxCurve)" + (error != null ? ": " + error : ""));

        Undo.PerformUndo();
        Undo.PerformUndo();
        Check(particles.main.startSpeedMultiplier != 7f, "Ctrl+Z takes the module edits back");
    }

    private static void PrefabInstanceEditSurvivesReload()
    {
        var source = GameObject.CreatePrimitive(PrimitiveType.Cube);
        source.AddComponent<AkerMcpCheckTarget>();
        var prefab = PrefabUtility.SaveAsPrefabAsset(source, Folder + "/Crate.prefab");
        Object.DestroyImmediate(source);
        PrefabUtility.InstantiatePrefab(prefab);

        Request(() => Node("/Crate").SetProperty("AkerMcpCheckTarget.speed", "7"));
        Request(() => Node("/Crate").SetProperty("BoxCollider.size", new Vector3(3, 3, 3)));
        var modified = PrefabUtility.GetPropertyModifications(GameObject.Find("Crate")) ?? new PropertyModification[0];
        Check(Array.Exists(modified, m => m.propertyPath == "speed"), "a script field edit is recorded as a prefab override at once");

        EditorSceneManager.SaveScene(SceneManager.GetActiveScene());
        EditorSceneManager.OpenScene(Folder + "/Checks.unity", OpenSceneMode.Single);
        var reloaded = GameObject.Find("Crate");
        Check(reloaded != null && reloaded.GetComponent<AkerMcpCheckTarget>().speed == 7f,
            "a script field edit on a prefab instance survives save and reload");
        Check(reloaded != null && reloaded.GetComponent<BoxCollider>().size == new Vector3(3, 3, 3),
            "a native property edit on a prefab instance survives save and reload");
    }

    private static void FailedWriteLeavesNoUndoStep()
    {
        var before = UndoRecordCount();
        if (before < 0) { Debug.Log("[checks] SKIP undo record count: Undo.GetRecords not found"); return; }

        try { Request(() => Node("/Crate").SetProperty("BoxCollider.noSuchMember", 1)); }
        catch (Exception) { /* expected */ }
        Request(() => Node("/Crate").GetProperty("BoxCollider.size"));
        Check(UndoRecordCount() == before, "a failed write and a read add no undo step");
    }

    // ---- plumbing ----

    private static void Section(Action checks)
    {
        try { checks(); }
        catch (Exception ex)
        {
            _failed++;
            Debug.LogError($"[checks] CRASH {checks.Method.Name}: {ex}");
        }
    }

    private static void Prepare()
    {
        AssetDatabase.DeleteAsset(Folder);
        AssetDatabase.CreateFolder("Assets", "_AkerMcpChecks");
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        EditorSceneManager.SaveScene(scene, Folder + "/Checks.unity");
        Undo.ClearAll();
    }

    /// <summary>A request as the IPC handler runs one: queued on the dispatcher, then pumped by an editor tick.</summary>
    private static T Request<T>(Func<T> action)
    {
        var task = _dispatcher.RunOnMainThread(action);
        _dispatcher.ProcessQueue();
        return task.GetAwaiter().GetResult();
    }

    private static void Request(Action action) => Request(() => { action(); return true; });

    private static ISceneNode Node(string path) =>
        new UnitySceneGraph().GetNode(path) ?? throw new InvalidOperationException("no node at " + path);

    private static GameObject FindIncludingInactive(string name)
    {
        foreach (var root in SceneManager.GetActiveScene().GetRootGameObjects())
            if (root.name == name) return root;
        return null;
    }

    private static int UndoRecordCount()
    {
        var method = typeof(Undo).GetMethod("GetRecords", BindingFlags.NonPublic | BindingFlags.Static, null,
            new[] { typeof(List<string>), typeof(List<string>) }, null);
        if (method == null) return -1;
        var undo = new List<string>();
        method.Invoke(null, new object[] { undo, new List<string>() });
        return undo.Count;
    }

    private static void Check(bool ok, string what)
    {
        if (ok) _passed++; else _failed++;
        Debug.Log($"[checks] {(ok ? "PASS" : "FAIL")} {what}");
    }
}
