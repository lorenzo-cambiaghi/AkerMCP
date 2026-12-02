using System;
using System.Collections.Generic;
using System.Linq;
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
            Section(SiblingsWithOneNameAreReachedApart);
            Section(PathsCoverEveryLoadedScene);
            Section(QueryFindsDisabledObjectsAndRefusesUnknownTags);
            Section(PrefabModePathsStartAtThePrefab);
            Section(AssetsAreFoundInspectedAndAssigned);
            Section(PauseAndReadOnlyAnswerFromTheEditor);
            Section(ActivityLogOutlivesThePlugin);
            Section(ConnectWindowDrawsTheSharedPanel);
            Section(FocusObjectFramesAndPutsTheViewBack);
            Section(ExecuteRunsAndReports);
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

    /// <summary>Two Walls under one parent used to have one path, and the second could not be reached at all.</summary>
    private static void SiblingsWithOneNameAreReachedApart()
    {
        var graph = new UnitySceneGraph();
        Request(() => graph.CreateNode("GameObject", "Props", null));
        Request(() => graph.CreateNode("Cube", "Wall", "/Props"));
        Request(() => graph.CreateNode("Cube", "Wall", "/Props"));
        var walls = GameObject.Find("Props").transform;
        var first = walls.GetChild(0).gameObject;
        var second = walls.GetChild(1).gameObject;

        Check(new UnitySceneNode(first).Path == "/Props/Wall[0]" && new UnitySceneNode(second).Path == "/Props/Wall[1]",
            $"two siblings named Wall get /Props/Wall[0] and /Props/Wall[1] ({new UnitySceneNode(second).Path})");
        Request(() => Node("/Props/Wall[1]").SetProperty("position", new Vector3(9, 0, 0)));
        Check(second.transform.position.x == 9f && first.transform.position.x == 0f, "an edit through Wall[1] reaches the second, not the first");
        Check(Node("/Props/Wall").UnderlyingObject == (object)first, "a bare /Props/Wall is the first, as before");
        Check(new ScriptGlobals().Find("/Props/Wall[1]") == second, "execute's Find takes the same path, index included");
        Request(() => graph.DeleteNode("/Props/Wall[1]"));
        Check(first != null && second == null && new UnitySceneNode(first).Path == "/Props/Wall", "deleting Wall[1] leaves the first, whose path is plain again");
    }

    /// <summary>Only the active scene used to count: an object in an additive scene was found by query and then not reachable.</summary>
    private static void PathsCoverEveryLoadedScene()
    {
        var main = SceneManager.GetActiveScene();
        var extra = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
        try
        {
            var go = new GameObject("InTheOtherScene");
            SceneManager.MoveGameObjectToScene(go, extra);
            SceneManager.SetActiveScene(main);
            var node = new UnitySceneGraph().GetNode("/InTheOtherScene");
            Check(node != null && node.UnderlyingObject == (object)go, "an object at the root of an additive scene is reached by its path");
            var found = new UnitySceneGraph().Query(new QueryFilter { NamePattern = "InTheOtherScene" }).ToList();
            Check(found.Count == 1 && found[0].Path == "/InTheOtherScene", "query finds it with the path that reaches it");
        }
        finally
        {
            EditorSceneManager.CloseScene(extra, removeScene: true);
        }
    }

    private static void QueryFindsDisabledObjectsAndRefusesUnknownTags()
    {
        Request(() => new UnitySceneGraph().CreateNode("Cube", "Switched", null));
        Request(() => Node("/Switched").SetProperty("activeSelf", false));
        var graph = new UnitySceneGraph();
        Check(graph.Query(new QueryFilter { NamePattern = "Switched" }).Count() == 1, "query finds a disabled object by default");
        Check(!graph.Query(new QueryFilter { NamePattern = "Switched", IncludeInactive = false }).Any(), "... and leaves it out with include_inactive false");

        string error = null;
        try { graph.Query(new QueryFilter { Tag = "NoSuchTagAnywhere" }).ToList(); }
        catch (Exception ex) { error = ex.Message; }
        Check(error != null && error.Contains("not defined") && error.Contains("Untagged"), "a tag the project does not define is an error naming the tags it has" + (error != null ? "" : ": none"));
    }

    /// <summary>In Prefab Mode the scene behind is not what is being edited: paths start at the prefab's root.</summary>
    private static void PrefabModePathsStartAtThePrefab()
    {
        var source = GameObject.CreatePrimitive(PrimitiveType.Cube);
        PrefabUtility.SaveAsPrefabAsset(source, Folder + "/Staged.prefab");
        Object.DestroyImmediate(source);

        var stage = UnityEditor.SceneManagement.PrefabStageUtility.OpenPrefab(Folder + "/Staged.prefab");
        if (stage == null) { Debug.Log("[checks] SKIP Prefab Mode: the stage does not open in batchmode"); return; }
        try
        {
            var graph = new UnitySceneGraph();
            var roots = graph.GetRootNodes().ToList();
            Check(roots.Count == 1 && roots[0].Path == "/Staged", $"in Prefab Mode the only root is the prefab's ({string.Join(", ", roots.Select(r => r.Path))})");
            var created = Request(() => graph.CreateNode("Cube", "Inner", null));
            Check(created.Path == "/Staged/Inner", "create without a parent puts the object under the prefab's root: " + created.Path);
            Check((new UnityEditorContext().CurrentStage ?? "").Contains("Staged.prefab"), "the editor reports Prefab Mode and which prefab");
        }
        finally
        {
            UnityEditor.SceneManagement.StageUtility.GoToMainStage();
        }
        Check(UnityEditor.SceneManagement.PrefabStageUtility.GetCurrentPrefabStage() == null && new UnitySceneGraph().GetNode("/Props") != null,
            "back in the scene, paths reach the scene again");

        // A UI prefab: the stage puts its root under a "Canvas (Environment)" of its own, which is no part of a path.
        var panel = new GameObject("Panel", typeof(RectTransform));
        new GameObject("Button", typeof(RectTransform)).transform.SetParent(panel.transform, false);
        PrefabUtility.SaveAsPrefabAsset(panel, Folder + "/Panel.prefab");
        Object.DestroyImmediate(panel);
        var uiStage = UnityEditor.SceneManagement.PrefabStageUtility.OpenPrefab(Folder + "/Panel.prefab");
        if (uiStage == null) { Debug.Log("[checks] SKIP UI Prefab Mode: the stage does not open in batchmode"); return; }
        try
        {
            // The GUI editor reparents a UI prefab's root under a "Canvas (Environment)"; batchmode does not, so it is
            // done here the same way, to check that paths stop at the prefab's root.
            if (uiStage.prefabContentsRoot.transform.parent == null)
            {
                var environment = new GameObject("Canvas (Environment)", typeof(RectTransform));
                SceneManager.MoveGameObjectToScene(environment, uiStage.scene);
                uiStage.prefabContentsRoot.transform.SetParent(environment.transform, false);
            }
            var button = new UnitySceneGraph().GetNode("/Panel/Button");
            Check(button != null && button.Path == "/Panel/Button",
                "in a UI prefab's Prefab Mode paths start at the prefab's root, and lead back to their object: " + (button?.Path ?? "not found"));
        }
        finally
        {
            UnityEditor.SceneManagement.StageUtility.GoToMainStage();
        }
    }

    /// <summary>
    /// search_assets finds assets by name and type, inspect reads one by its path, and set_property assigns a reference by
    /// path: an asset, or a scene object's component. A reference used to take an execute script.
    /// </summary>
    private static void AssetsAreFoundInspectedAndAssigned()
    {
        var red = new Material(AssetDatabase.GetBuiltinExtraResource<Material>("Default-Material.mat")) { color = Color.red };
        AssetDatabase.CreateAsset(red, Folder + "/CheckRed.mat");
        AssetDatabase.CreateAsset(new Material(red), Folder + "/CheckBlue.mat");
        AssetDatabase.CreateAsset(new Material(red), Folder + "/Unrelated.mat"); // a material the glob must leave out
        AssetDatabase.SaveAssets();

        var search = new UnityAssetSearch();
        var byName = search.Search("CheckRed", "Material", 10);
        var byGlob = search.Search("Check*", "Material", 10);
        Check(byName.Count == 1 && byName[0].Path == Folder + "/CheckRed.mat" && byName[0].TypeName == "Material",
            "search_assets finds a material by name and type: " + string.Join(", ", byName.Select(a => a.Path)));
        Check(byGlob.Any(a => a.Name == "CheckRed") && byGlob.Any(a => a.Name == "CheckBlue") && byGlob.All(a => a.TypeName == "Material" && a.Name.StartsWith("Check")) && byGlob.All(a => a.Name != "Unrelated"),
            "a glob finds both materials, and only materials named that way: " + string.Join(", ", byGlob.Select(a => a.Path)));
        Check(search.LoadAsset(Folder + "/CheckRed.mat") != null && search.LoadAsset(Folder + "/Settings.asset") is AkerMcpCheckAsset && search.LoadAsset("Rigidbody") == null,
            "an asset path loads the asset (a ScriptableObject as itself); a type name does not pass for one");

        var graph = new UnitySceneGraph();
        Request(() => graph.CreateNode("Cube", "Painted2", null));
        Request(() => graph.CreateNode("AkerMcpCheckTarget", "Referrer", null));
        var renderer = GameObject.Find("Painted2").GetComponent<MeshRenderer>();
        var before = renderer.sharedMaterial;
        Request(() => Node("/Painted2").SetProperty("MeshRenderer.sharedMaterial", Folder + "/CheckRed.mat"));
        Check(renderer.sharedMaterial == red, "set_property assigns a material by its asset path");
        Request(() => Node("/Referrer").SetProperty("AkerMcpCheckTarget.follow", "/Painted2"));
        Check(GameObject.Find("Referrer").GetComponent<AkerMcpCheckTarget>().follow == renderer.transform,
            "... and a scene object's component by its scene path (a Transform field from /Painted2)");

        string error = null;
        try { Request(() => Node("/Referrer").SetProperty("AkerMcpCheckTarget.settings", Folder + "/CheckRed.mat")); }
        catch (Exception ex) { error = ex.Message; }
        Check(error != null && error.Contains("No AkerMcpCheckAsset"), "an asset of another type is refused, naming the type wanted: " + error);

        Undo.PerformUndo();
        Undo.PerformUndo();
        Check(renderer.sharedMaterial == before, "Ctrl+Z takes the assignments back");

        // An element of an array a property hands out as a copy: written back, not lost in the copy.
        Request(() => Node("/Painted2").SetProperty("MeshRenderer.sharedMaterials[0]", Folder + "/CheckBlue.mat"));
        Check(renderer.sharedMaterials[0] != null && renderer.sharedMaterials[0].name == "CheckBlue", "sharedMaterials[0] takes a material by path, and keeps it");

        // A material is shown by its shader's properties, a prefab by its components.
        var view = search.LoadAsset(Folder + "/CheckRed.mat") as IDictionary<string, object>;
        Check(view != null && view.ContainsKey("shader") && view.Keys.Any(k => k.StartsWith("_")), "inspect shows a material by its shader and properties: " + (view == null ? "no view" : string.Join(", ", view.Keys.Take(6))));
        Check(search.Search("*Red", "Material", 10).Any(a => a.Name == "CheckRed"), "a glob whose literal part is not at the start still finds its asset (*Red)");

        // parent through Undo.SetTransformParent.
        Request(() => Node("/Painted2").SetProperty("parent", "/Referrer"));
        Check(renderer.transform.parent != null && renderer.transform.parent.name == "Referrer", "parent takes a scene path");
        Undo.PerformUndo();
        Check(renderer.transform.parent == null, "and Ctrl+Z puts the object back at the root");

        // A file holding several sprites: one is named with '#', and without a name the choice is not made silently.
        var sheet = new Texture2D(4, 4);
        AssetDatabase.CreateAsset(sheet, Folder + "/Sheet.asset");
        foreach (var name in new[] { "Idle", "Run" })
        {
            var sprite = Sprite.Create(sheet, new Rect(0, 0, 2, 2), Vector2.zero);
            sprite.name = name;
            AssetDatabase.AddObjectToAsset(sprite, Folder + "/Sheet.asset");
        }
        AssetDatabase.SaveAssets();
        Request(() => new UnitySceneGraph().CreateNode("SpriteRenderer", "Sprited", null));
        Request(() => Node("/Sprited").SetProperty("SpriteRenderer.sprite", Folder + "/Sheet.asset#Run"));
        Check(GameObject.Find("Sprited").GetComponent<SpriteRenderer>().sprite?.name == "Run", "'#Run' picks that sprite out of the file");
        error = null;
        try { Request(() => Node("/Sprited").SetProperty("SpriteRenderer.sprite", Folder + "/Sheet.asset")); }
        catch (Exception ex) { error = ex.Message; }
        Check(error != null && error.Contains("#") && error.Contains("Idle"), "without '#' two sprites are an error that lists them: " + error);

        // A reference into another scene is refused: Unity would drop it on save.
        var other = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
        try
        {
            var elsewhere = new GameObject("Elsewhere");
            SceneManager.MoveGameObjectToScene(elsewhere, other);
            SceneManager.SetActiveScene(SceneManager.GetSceneAt(0));
            error = null;
            try { Request(() => Node("/Referrer").SetProperty("AkerMcpCheckTarget.follow", "/Elsewhere")); }
            catch (Exception ex) { error = ex.Message; }
            Check(error != null && error.Contains("between scenes"), "a reference into another scene is refused: " + error);
        }
        finally { EditorSceneManager.CloseScene(other, removeScene: true); }
    }

    /// <summary>
    /// Window > AkerMcp's Pause AI and Read-only, as the plugin reports them to the request gate and to the server: kept in
    /// SessionState (a recompile does not lift a pause), and always put back here, so the checks leave no pause behind.
    /// </summary>
    private static void PauseAndReadOnlyAnswerFromTheEditor()
    {
        var consent = new UnityAgentConsent();
        try
        {
            UnityAgentConsent.Paused = true;
            var paused = consent.GetConsent();
            Check(!paused.Granted && paused.Reason != null && paused.Reason.Contains("paused") && SessionState.GetBool("AkerMcp.AgentPaused", false),
                "Pause AI declines, says why, and is kept in SessionState: " + paused.Reason);
            UnityAgentConsent.Paused = false;
            UnityAgentConsent.ReadOnly = true;
            var readOnly = consent.GetConsent();
            Check(readOnly.Granted && readOnly.ReadOnly, "Read-only grants looking and nothing else");
        }
        finally
        {
            UnityAgentConsent.Paused = false;
            UnityAgentConsent.ReadOnly = false;
        }
        var normal = consent.GetConsent();
        Check(normal.Granted && !normal.ReadOnly && !SessionState.GetBool("AkerMcp.AgentPaused", true), "both off: the agent works as before");
    }

    /// <summary>
    /// Window > AkerMcp's Recent activity: the plugin writes to a log kept outside it (Unity builds a new plugin on every
    /// Stop/Start and recompile), and the log goes through SessionState across a domain reload with its runs and outcomes.
    /// </summary>
    private static void ActivityLogOutlivesThePlugin()
    {
        Check(UnityMcpPlugin.Instance.ActivityLog == UnityActivityLog.Shared, "the plugin writes to the log the window shows, kept outside the plugin");

        var log = new AkerMcp.Client.ToolActivityLog();
        log.Add(new AkerMcp.Client.ToolActivity { Method = "get_play_state", Succeeded = true });
        log.Add(new AkerMcp.Client.ToolActivity { Method = "get_play_state", Succeeded = true });
        log.Add(new AkerMcp.Client.ToolActivity { Method = "set_property", Target = "/Player position", Declined = true, Error = "set_property refused: paused" });
        var restored = new AkerMcp.Client.ToolActivityLog();
        UnityActivityLog.Load(restored, UnityActivityLog.Save(log));
        var back = restored.Snapshot();
        Check(back.Count == 2 && back[0].Count == 2 && back[1].Declined && back[1].Target == "/Player position" && back[1].Error == "set_property refused: paused",
            "the log comes back from SessionState text as it was: " + UnityActivityLog.Save(restored));
        UnityActivityLog.Load(restored, "not json");
        Check(restored.Snapshot().Count == 2, "text it cannot read leaves the log as it was");
    }

    /// <summary>
    /// Window > AkerMcp draws ConnectPanel's rows: the window's Connect writes Codex's config pointed at the server of the
    /// plugin's version, another tool profile makes the row offer Apply at once (and Disconnect when put back), and
    /// Disconnect takes the entry out. Codex's config and the server folder are temporary (CODEX_HOME, AKER_MCP_HOME, a
    /// placeholder server so nothing is downloaded), and the variables and the profile are put back after.
    /// </summary>
    private static void ConnectWindowDrawsTheSharedPanel()
    {
        const BindingFlags Own = BindingFlags.NonPublic | BindingFlags.Instance;
        const string ProfilePref = "AkerMcp_SetupProfile";
        var home = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aker-unity-connect-" + Guid.NewGuid().ToString("N"));
        var codexHome = System.IO.Path.Combine(home, "codex");
        var oldCodex = Environment.GetEnvironmentVariable("CODEX_HOME");
        var oldAker = Environment.GetEnvironmentVariable(AkerMcp.Shared.Setup.ServerInstall.RootVariable);
        var hadProfile = EditorPrefs.HasKey(ProfilePref);
        var oldProfile = EditorPrefs.GetString(ProfilePref, "standard");
        var type = typeof(AkerMcp.Unity.Editor.McpEditorWindow);
        var version = (string)type.GetField("PluginVersion", BindingFlags.NonPublic | BindingFlags.Static).GetRawConstantValue();
        AkerMcp.Unity.Editor.McpEditorWindow window = null;
        try
        {
            System.IO.Directory.CreateDirectory(codexHome);
            Environment.SetEnvironmentVariable("CODEX_HOME", codexHome);
            Environment.SetEnvironmentVariable(AkerMcp.Shared.Setup.ServerInstall.RootVariable, System.IO.Path.Combine(home, "server"));
            var exe = AkerMcp.Shared.Setup.ServerInstall.ExecutablePath(version);
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(exe));
            System.IO.File.WriteAllText(exe, "placeholder");
            EditorPrefs.SetString(ProfilePref, "standard");

            window = ScriptableObject.CreateInstance<AkerMcp.Unity.Editor.McpEditorWindow>(); // OnEnable reads the clients
            var panel = (AkerMcp.Shared.Setup.ConnectPanel)type.GetField("_panel", Own).GetValue(window);
            AkerMcp.Shared.Setup.ClientRow Codex() => panel.Rows.First(r => r.Client.Id == "codex");
            System.Threading.Tasks.Task Press() => (System.Threading.Tasks.Task)type.GetMethod("Press", Own).Invoke(window, new object[] { Codex() });
            void SetProfile(string p) => type.GetMethod("SetProfile", Own).Invoke(window, new object[] { p });
            var toml = System.IO.Path.Combine(codexHome, "config.toml");
            string Config() => System.IO.File.Exists(toml) ? System.IO.File.ReadAllText(toml) : "";

            Check(Codex().ActionLabel == "Connect", "the window's Codex row, from the shared panel, offers Connect: " + Codex().ActionLabel);
            var connect = Press();
            Check(connect.IsCompleted && Config().Contains("game-engine") && (Config().Contains(exe) || Config().Contains(exe.Replace("\\", "\\\\"))),
                "the window's Connect writes Codex's config, pointed at the server of the plugin's version: " + Config());
            SetProfile("full");
            var other = Codex().ActionLabel;
            SetProfile("standard");
            Check(other == "Apply" && Codex().ActionLabel == "Disconnect",
                $"another tool profile makes the row offer Apply at once, and Disconnect when put back: {other}, {Codex().ActionLabel}");
            var disconnect = Press();
            Check(disconnect.IsCompleted && !Config().Contains("game-engine") && Codex().ActionLabel == "Connect",
                "and its Disconnect takes the entry out: " + Config());
        }
        finally
        {
            if (window != null) UnityEngine.Object.DestroyImmediate(window);
            Environment.SetEnvironmentVariable("CODEX_HOME", oldCodex);
            Environment.SetEnvironmentVariable(AkerMcp.Shared.Setup.ServerInstall.RootVariable, oldAker);
            if (hadProfile) EditorPrefs.SetString(ProfilePref, oldProfile); else EditorPrefs.DeleteKey(ProfilePref);
            try { System.IO.Directory.Delete(home, true); } catch (Exception) { /* a temporary folder */ }
        }
    }

    /// <summary>
    /// take_screenshot's focus_object on Unity: the bounds of what an object shows, and a Scene view framed on them and
    /// put back. The capture itself needs a window on screen, which batchmode has not.
    /// </summary>
    private static void FocusObjectFramesAndPutsTheViewBack()
    {
        var group = new GameObject("FramedGroup");
        var left = GameObject.CreatePrimitive(PrimitiveType.Cube);
        left.transform.SetParent(group.transform);
        left.transform.position = new Vector3(-2, 0, 10);
        var right = GameObject.CreatePrimitive(PrimitiveType.Cube);
        right.transform.SetParent(group.transform);
        right.transform.position = new Vector3(2, 0, 10);
        var empty = new GameObject("FramedEmpty");
        empty.transform.position = new Vector3(5, 6, 7);
        try
        {
            var b = UnityScreenCapture.BoundsOf(group);
            Check(Vector3.Distance(b.center, new Vector3(0, 0, 10)) < 0.01f && Mathf.Abs(b.size.x - 5f) < 0.01f,
                $"the bounds take in every child's renderer: center {b.center}, size {b.size}");
            var line = new GameObject("FramedLine").AddComponent<LineRenderer>();
            line.positionCount = 0;
            line.transform.SetParent(group.transform);
            var withLine = UnityScreenCapture.BoundsOf(group);
            Check(Vector3.Distance(withLine.center, b.center) < 0.01f, $"a renderer with nothing to draw does not stretch the frame to the origin: {withLine.center}");
            var e = UnityScreenCapture.BoundsOf(empty);
            Check(e.center == new Vector3(5, 6, 7) && e.size == Vector3.one, "an object with nothing to show is a unit cube at its position");

            SceneView? sv = null;
            try { sv = ScriptableObject.CreateInstance<SceneView>(); }
            catch (Exception ex) { Debug.Log("[checks] no SceneView in batchmode: " + ex.Message); }
            if (sv == null) return;
            try
            {
                sv.LookAtDirect(new Vector3(100, 0, 0), Quaternion.Euler(30, 45, 0), 3f);
                var before = (sv.pivot, sv.rotation, sv.size);
                var cameraBefore = sv.camera != null ? sv.camera.transform.position : Vector3.zero;
                using (UnityScreenCapture.Frame(sv, b))
                {
                    Check(Vector3.Distance(sv.pivot, b.center) < 0.01f, $"framing moves the Scene view onto the object: pivot {sv.pivot}");
                    // The camera render path reads the camera as it is: it must already look at the object.
                    Check(sv.camera != null && Vector3.Distance(sv.camera.transform.position + sv.camera.transform.forward * sv.cameraDistance, b.center) < 0.05f,
                        $"and its camera already looks at it, before the view draws again: camera at {(sv.camera != null ? sv.camera.transform.position.ToString() : "none")}");
                }
                Check(Vector3.Distance(sv.pivot, before.pivot) < 0.01f && Quaternion.Angle(sv.rotation, before.rotation) < 0.1f
                      && Mathf.Abs(sv.size - before.size) < 0.01f, $"and the view is put back after the capture: pivot {sv.pivot}, size {sv.size}");
                Check(sv.camera != null && Vector3.Distance(sv.camera.transform.position + sv.camera.transform.forward * sv.cameraDistance, before.pivot) < 0.05f,
                    $"camera included: {(sv.camera != null ? sv.camera.transform.position.ToString() : "none")} (was {cameraBefore})");
            }
            finally { UnityEngine.Object.DestroyImmediate(sv); }
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(group);
            UnityEngine.Object.DestroyImmediate(empty);
        }
    }

    /// <summary>
    /// execute on Unity, through the evaluator the plugin uses: a value comes back culture-invariant, Unity objects by
    /// name (in a list too), and a log line longer than the cap is cut with the note instead of going through whole.
    /// </summary>
    private static void ExecuteRunsAndReports()
    {
        var a = new GameObject("ExecA");
        var b = new GameObject("ExecB");
        try
        {
            var evaluator = new DynamicEvaluatorV2(_dispatcher);
            CodeExecutionResult Run(string code)
            {
                // From the pool, as the pipe does: the main thread pumps the queue meanwhile, and the evaluator's await
                // does not wait on Unity's synchronization context, which only runs between editor frames.
                var task = System.Threading.Tasks.Task.Run(() => evaluator.Execute(code, 60_000));
                var until = DateTime.UtcNow.AddSeconds(90);
                while (!task.IsCompleted && DateTime.UtcNow < until)
                {
                    _dispatcher.ProcessQueue();
                    System.Threading.Thread.Sleep(5);
                }
                return task.IsCompleted ? task.Result : new CodeExecutionResult { Success = false, Error = "did not finish" };
            }

            // Under a culture with a decimal comma, which is where a value read back as two numbers came from.
            var culture = System.Globalization.CultureInfo.CurrentCulture;
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("it-IT");
            CodeExecutionResult sum, tuple;
            try
            {
                sum = Run("return 0.25f + 0.25f;");
                tuple = Run("return (new Vector3(0.5f, 1, 0), 0.25f);");
            }
            finally { System.Globalization.CultureInfo.CurrentCulture = culture; }
            Check(sum.Success && sum.ReturnValue == "0.5", "execute returns a value, culture-invariant under it-IT: " + (sum.ReturnValue ?? sum.Error));
            Check(tuple.Success && tuple.ReturnValue == "((0.50, 1.00, 0.00), 0.25)", "a tuple holding a Vector3 too: " + (tuple.ReturnValue ?? tuple.Error));
            var objects = Run("return new[] { GameObject.Find(\"ExecA\"), GameObject.Find(\"ExecB\") };");
            Check(objects.Success && objects.ReturnValue == "[GameObject(\"ExecA\"), GameObject(\"ExecB\")]",
                "a list of Unity objects comes back by name: " + (objects.ReturnValue ?? objects.Error));
            var noisy = Run("Debug.Log(new string('x', 50000)); Debug.Log(\"later\"); return 1;");
            Check(noisy.Success && noisy.Output != null && noisy.Output.EndsWith(AkerMcp.Shared.Scripting.ScriptOutput.TruncatedNote)
                  && noisy.Output.Length < AkerMcp.Shared.Scripting.ScriptOutput.MaxChars + 100 && !noisy.Output.Contains("later"),
                $"a 50,000-character log line is cut at the cap with the note: {noisy.Output?.Length ?? -1} chars {noisy.Error}");
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(a);
            UnityEngine.Object.DestroyImmediate(b);
        }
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
