using System;
using System.Collections.Generic;
using System.Linq;

namespace AkerMcp.Server
{
    /// <summary>
    /// A small catalog of vetted, ready-to-drop-in gameplay primitives, so the AI composes
    /// known-good behaviours instead of re-authoring error-prone scripts each time (and grinding
    /// the write_script -> refresh_scripts -> fix loop). Server-only: add_primitive writes the
    /// chosen variant via the existing write_script IPC.
    /// <para>
    /// One variant per engine, each written the way that engine does it: Unity components on
    /// Rigidbody2D (assuming the legacy Input Manager, Active Input Handling = Both or Input Manager);
    /// Godot 4 C# scripts on CharacterBody2D, Area2D and CanvasLayer, with groups for tags; Stride
    /// SyncScripts on a CharacterComponent, with DebugText for the overlay. The Unity variants are in use;
    /// the Godot and Stride ones were compiled against Godot.NET.Sdk 4.4 and Stride 4.x before they went in
    /// here, and have not yet been run in their editors.
    /// </para>
    /// </summary>
    public static class PrimitiveCatalog
    {
        public sealed class Variant
        {
            public string Source = "";

            /// <summary>
            /// Where write_script puts it, relative to the project; null when the engine's layout leaves no default (Stride:
            /// the folder of the game project is named after the game).
            /// </summary>
            public string? DefaultFile;

            /// <summary>The fields a caller sets, as the engine names them.</summary>
            public string[] Fields = Array.Empty<string>();

            /// <summary>What to do once it is written; {path} stands for where it was written.</summary>
            public string Next = "";
        }

        public sealed class Primitive
        {
            public string Id = "";
            public string Summary = "";
            public Dictionary<string, Variant> Variants = new(StringComparer.OrdinalIgnoreCase); // engine -> variant
        }

        public static IReadOnlyList<Primitive> All => _all;

        public static Primitive? Find(string id)
            => _all.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

        /// <summary>The class a source declares, which the engines want its file named after.</summary>
        public static string ClassName(string source) =>
            System.Text.RegularExpressions.Regex.Match(source, @"\bclass\s+(\w+)").Groups[1].Value;

        // Match a get_project_info engine string ("Unity 6000…", "Godot…") to a variant key.
        public static string? EngineKey(string engineInfo)
        {
            var s = (engineInfo ?? "").ToLowerInvariant();
            if (s.Contains("unity")) return "unity";
            if (s.Contains("godot")) return "godot";
            if (s.Contains("stride")) return "stride";
            return null;
        }

        private static readonly List<Primitive> _all = new()
        {
            new Primitive
            {
                Id = "platformer_controller_2d",
                Summary = "2D side-scroller movement: horizontal move + grounded jump (Unity Rigidbody2D, Godot CharacterBody2D, Stride CharacterComponent).",
                Variants =
                {
                    ["unity"] = new Variant
                    {
                        DefaultFile = "Assets/Scripts/PlatformerController2D.cs",
                        Fields = new[] { "moveSpeed", "jumpForce", "gravityScale", "groundTag", "jumpKey" },
                        Next = "call refresh_scripts, then add the component to your object and set its fields with set_property. It reads input through the legacy Input Manager: Player Settings > Active Input Handling must be Input Manager (Old) or Both.",
                        Source = @"using UnityEngine;

[RequireComponent(typeof(Rigidbody2D))]
public class PlatformerController2D : MonoBehaviour
{
    public float moveSpeed = 7f;
    public float jumpForce = 12f;
    public float gravityScale = 4f;
    public string groundTag = ""Ground"";
    public KeyCode jumpKey = KeyCode.Space;

    Rigidbody2D _rb;
    int _groundContacts;

    void Awake()
    {
        _rb = GetComponent<Rigidbody2D>();
        _rb.gravityScale = gravityScale;
        _rb.freezeRotation = true;
    }

    void Update()
    {
        float x = Input.GetAxisRaw(""Horizontal"");
        Velocity = new Vector2(x * moveSpeed, Velocity.y);
        bool grounded = _groundContacts > 0;
        if (grounded && (Input.GetKeyDown(jumpKey) || Input.GetMouseButtonDown(0)))
            Velocity = new Vector2(Velocity.x, jumpForce);
    }

    // Unity 6 renamed Rigidbody2D.velocity to linearVelocity; the old name is obsolete (warning CS0618).
    Vector2 Velocity
    {
#if UNITY_6000_0_OR_NEWER
        get => _rb.linearVelocity;
        set => _rb.linearVelocity = value;
#else
        get => _rb.velocity;
        set => _rb.velocity = value;
#endif
    }

    void OnCollisionEnter2D(Collision2D c) { if (c.collider.CompareTag(groundTag)) _groundContacts++; }
    void OnCollisionExit2D(Collision2D c)  { if (c.collider.CompareTag(groundTag)) _groundContacts = Mathf.Max(0, _groundContacts - 1); }
}
",
                    },
                    ["godot"] = new Variant
                    {
                        DefaultFile = "scripts/PlatformerController2D.cs",
                        Fields = new[] { "MoveSpeed", "JumpVelocity", "GravityScale", "JumpAction" },
                        Next = "call refresh_scripts (it builds the C# project), then attach and configure it with execute, on a node of the type it extends: node.SetScript(GD.Load<Script>(\"res://{path}\")); then node.Set(\"<field>\", value) for each field. In the editor a script without [Tool] is a placeholder, so set_property does not see its fields.",
                        Source = @"#nullable disable
using Godot;

// On a CharacterBody2D with a CollisionShape2D. Ground is whatever IsOnFloor() reports: no tag needed.
public partial class PlatformerController2D : CharacterBody2D
{
    [Export] public float MoveSpeed = 300f;
    [Export] public float JumpVelocity = 650f;
    [Export] public float GravityScale = 1.5f;
    [Export] public string JumpAction = ""ui_accept"";

    bool _jumpQueued;

    public override void _UnhandledInput(InputEvent e)
    {
        if (e is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left }) _jumpQueued = true;
    }

    public override void _PhysicsProcess(double delta)
    {
        var v = Velocity;
        if (!IsOnFloor())
            v.Y += ProjectSettings.GetSetting(""physics/2d/default_gravity"").AsSingle() * GravityScale * (float)delta;
        v.X = Input.GetAxis(""ui_left"", ""ui_right"") * MoveSpeed;
        if (IsOnFloor() && (Input.IsActionJustPressed(JumpAction) || _jumpQueued))
            v.Y = -JumpVelocity;
        _jumpQueued = false;
        Velocity = v;
        MoveAndSlide();
    }
}
",
                    },
                    ["stride"] = new Variant
                    {
                        DefaultFile = null,
                        Fields = new[] { "MoveSpeed", "JumpSpeed", "JumpKey" },
                        Next = "call refresh_scripts (it builds the game project, which the file must be inside), then add the script to an entity in Game Studio, or with execute, and set its public fields. It uses Bullet physics (Stride.Physics, CharacterComponent).",
                        Source = @"#nullable disable
using Stride.Engine;
using Stride.Input;
using Stride.Physics;
using Stride.Core.Mathematics;

// On an entity with a CharacterComponent (Bullet physics), moving on the X/Y plane: arrows or A/D move, jump when grounded.
public class PlatformerController2D : SyncScript
{
    public float MoveSpeed = 5f;
    public float JumpSpeed = 6f;
    public Keys JumpKey = Keys.Space;

    CharacterComponent _character;

    public override void Start()
    {
        _character = Entity.Get<CharacterComponent>();
    }

    public override void Update()
    {
        if (_character == null) return;
        float x = (Input.IsKeyDown(Keys.Right) || Input.IsKeyDown(Keys.D) ? 1f : 0f)
                - (Input.IsKeyDown(Keys.Left) || Input.IsKeyDown(Keys.A) ? 1f : 0f);
        _character.SetVelocity(new Vector3(x * MoveSpeed, 0f, 0f));
        if (_character.IsGrounded && (Input.IsKeyPressed(JumpKey) || Input.IsMouseButtonPressed(MouseButton.Left)))
        {
            _character.JumpSpeed = JumpSpeed;
            _character.Jump();
        }
    }
}
",
                    },
                },
            },
            new Primitive
            {
                Id = "auto_runner_2d",
                Summary = "Auto-runner: constant rightward speed, jump on tap when grounded (Geometry-Dash/Flappy style).",
                Variants =
                {
                    ["unity"] = new Variant
                    {
                        DefaultFile = "Assets/Scripts/AutoRunner2D.cs",
                        Fields = new[] { "forwardSpeed", "jumpForce", "gravityScale", "groundTag", "jumpKey" },
                        Next = "call refresh_scripts, then add the component to your object and set its fields with set_property. It reads input through the legacy Input Manager: Player Settings > Active Input Handling must be Input Manager (Old) or Both.",
                        Source = @"using UnityEngine;

[RequireComponent(typeof(Rigidbody2D))]
public class AutoRunner2D : MonoBehaviour
{
    public float forwardSpeed = 8f;
    public float jumpForce = 13f;
    public float gravityScale = 5f;
    public string groundTag = ""Ground"";
    public KeyCode jumpKey = KeyCode.Space;

    Rigidbody2D _rb;
    int _groundContacts;

    void Awake()
    {
        _rb = GetComponent<Rigidbody2D>();
        _rb.gravityScale = gravityScale;
        _rb.freezeRotation = true;
    }

    void FixedUpdate()
    {
        Velocity = new Vector2(forwardSpeed, Velocity.y);
    }

    void Update()
    {
        bool grounded = _groundContacts > 0;
        if (grounded && (Input.GetKeyDown(jumpKey) || Input.GetMouseButtonDown(0)))
            Velocity = new Vector2(Velocity.x, jumpForce);
    }

    // Unity 6 renamed Rigidbody2D.velocity to linearVelocity; the old name is obsolete (warning CS0618).
    Vector2 Velocity
    {
#if UNITY_6000_0_OR_NEWER
        get => _rb.linearVelocity;
        set => _rb.linearVelocity = value;
#else
        get => _rb.velocity;
        set => _rb.velocity = value;
#endif
    }

    void OnCollisionEnter2D(Collision2D c) { if (c.collider.CompareTag(groundTag)) _groundContacts++; }
    void OnCollisionExit2D(Collision2D c)  { if (c.collider.CompareTag(groundTag)) _groundContacts = Mathf.Max(0, _groundContacts - 1); }
}
",
                    },
                    ["godot"] = new Variant
                    {
                        DefaultFile = "scripts/AutoRunner2D.cs",
                        Fields = new[] { "ForwardSpeed", "JumpVelocity", "GravityScale", "JumpAction" },
                        Next = "call refresh_scripts (it builds the C# project), then attach and configure it with execute, on a node of the type it extends: node.SetScript(GD.Load<Script>(\"res://{path}\")); then node.Set(\"<field>\", value) for each field. In the editor a script without [Tool] is a placeholder, so set_property does not see its fields.",
                        Source = @"#nullable disable
using Godot;

// On a CharacterBody2D with a CollisionShape2D: runs right at a constant speed, jumps on tap when on the floor.
public partial class AutoRunner2D : CharacterBody2D
{
    [Export] public float ForwardSpeed = 400f;
    [Export] public float JumpVelocity = 700f;
    [Export] public float GravityScale = 2f;
    [Export] public string JumpAction = ""ui_accept"";

    bool _jumpQueued;

    public override void _UnhandledInput(InputEvent e)
    {
        if (e is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left }) _jumpQueued = true;
    }

    public override void _PhysicsProcess(double delta)
    {
        var v = Velocity;
        if (!IsOnFloor())
            v.Y += ProjectSettings.GetSetting(""physics/2d/default_gravity"").AsSingle() * GravityScale * (float)delta;
        v.X = ForwardSpeed;
        if (IsOnFloor() && (Input.IsActionJustPressed(JumpAction) || _jumpQueued))
            v.Y = -JumpVelocity;
        _jumpQueued = false;
        Velocity = v;
        MoveAndSlide();
    }
}
",
                    },
                    ["stride"] = new Variant
                    {
                        DefaultFile = null,
                        Fields = new[] { "ForwardSpeed", "JumpSpeed", "JumpKey" },
                        Next = "call refresh_scripts (it builds the game project, which the file must be inside), then add the script to an entity in Game Studio, or with execute, and set its public fields. It uses Bullet physics (Stride.Physics, CharacterComponent).",
                        Source = @"#nullable disable
using Stride.Engine;
using Stride.Input;
using Stride.Physics;
using Stride.Core.Mathematics;

// On an entity with a CharacterComponent (Bullet physics): runs along +X at a constant speed, jumps on tap when grounded.
public class AutoRunner2D : SyncScript
{
    public float ForwardSpeed = 6f;
    public float JumpSpeed = 7f;
    public Keys JumpKey = Keys.Space;

    CharacterComponent _character;

    public override void Start()
    {
        _character = Entity.Get<CharacterComponent>();
    }

    public override void Update()
    {
        if (_character == null) return;
        _character.SetVelocity(new Vector3(ForwardSpeed, 0f, 0f));
        if (_character.IsGrounded && (Input.IsKeyPressed(JumpKey) || Input.IsMouseButtonPressed(MouseButton.Left)))
        {
            _character.JumpSpeed = JumpSpeed;
            _character.Jump();
        }
    }
}
",
                    },
                },
            },
            new Primitive
            {
                Id = "camera_follow_2d",
                Summary = "Smoothly follow a target on X (optionally Y) with an offset, framerate-independent.",
                Variants =
                {
                    ["unity"] = new Variant
                    {
                        DefaultFile = "Assets/Scripts/CameraFollow2D.cs",
                        Fields = new[] { "target", "offset", "smooth", "followY" },
                        Next = "call refresh_scripts, then add the component to your object and set its fields with set_property. It reads input through the legacy Input Manager: Player Settings > Active Input Handling must be Input Manager (Old) or Both.",
                        Source = @"using UnityEngine;

public class CameraFollow2D : MonoBehaviour
{
    public Transform target;
    public Vector3 offset = new Vector3(2f, 0f, -10f);
    public float smooth = 8f;
    public bool followY = false;

    void LateUpdate()
    {
        if (target == null) return;
        float y = followY ? target.position.y + offset.y : transform.position.y;
        Vector3 goal = new Vector3(target.position.x + offset.x, y, offset.z);
        transform.position = Vector3.Lerp(transform.position, goal, 1f - Mathf.Exp(-smooth * Time.deltaTime));
    }
}
",
                    },
                    ["godot"] = new Variant
                    {
                        DefaultFile = "scripts/CameraFollow2D.cs",
                        Fields = new[] { "Target", "FollowOffset", "Smooth", "FollowY" },
                        Next = "call refresh_scripts (it builds the C# project), then attach and configure it with execute, on a node of the type it extends: node.SetScript(GD.Load<Script>(\"res://{path}\")); then node.Set(\"<field>\", value) for each field. In the editor a script without [Tool] is a placeholder, so set_property does not see its fields.",
                        Source = @"#nullable disable
using Godot;

// On a Camera2D (make it current): follows Target on X, and on Y when FollowY, framerate-independent.
public partial class CameraFollow2D : Camera2D
{
    [Export] public Node2D Target;
    [Export] public Vector2 FollowOffset = new Vector2(200f, 0f);
    [Export] public float Smooth = 8f;
    [Export] public bool FollowY = false;

    public override void _Process(double delta)
    {
        if (Target == null) return;
        var goal = new Vector2(
            Target.GlobalPosition.X + FollowOffset.X,
            FollowY ? Target.GlobalPosition.Y + FollowOffset.Y : GlobalPosition.Y);
        GlobalPosition = GlobalPosition.Lerp(goal, 1f - Mathf.Exp(-Smooth * (float)delta));
    }
}
",
                    },
                    ["stride"] = new Variant
                    {
                        DefaultFile = null,
                        Fields = new[] { "Target", "Offset", "Smooth", "FollowY" },
                        Next = "call refresh_scripts (it builds the game project, which the file must be inside), then add the script to an entity in Game Studio, or with execute, and set its public fields. It uses Bullet physics (Stride.Physics, CharacterComponent).",
                        Source = @"#nullable disable
using System;
using Stride.Engine;
using Stride.Core.Mathematics;

// On the camera entity, at the root of the scene: follows Target on X (and Y when FollowY), keeping its own Z.
public class CameraFollow2D : SyncScript
{
    public Entity Target;
    public Vector2 Offset = new Vector2(2f, 0f);
    public float Smooth = 8f;
    public bool FollowY = false;

    public override void Update()
    {
        if (Target == null) return;
        var target = Target.Transform.WorldMatrix.TranslationVector;
        var position = Entity.Transform.Position;
        var goal = new Vector3(target.X + Offset.X, FollowY ? target.Y + Offset.Y : position.Y, position.Z);
        var dt = (float)Game.UpdateTime.Elapsed.TotalSeconds;
        Entity.Transform.Position = Vector3.Lerp(position, goal, 1f - MathF.Exp(-Smooth * dt));
    }
}
",
                    },
                },
            },
            new Primitive
            {
                Id = "killzone_2d",
                Summary = "Reload the scene when the object touches something deadly (Unity tag, Godot group, Stride entity name).",
                Variants =
                {
                    ["unity"] = new Variant
                    {
                        DefaultFile = "Assets/Scripts/Killzone2D.cs",
                        Fields = new[] { "deadlyTag", "reloadOnDeath" },
                        Next = "call refresh_scripts, then add the component to your object and set its fields with set_property. It reads input through the legacy Input Manager: Player Settings > Active Input Handling must be Input Manager (Old) or Both.",
                        Source = @"using UnityEngine;
using UnityEngine.SceneManagement;

public class Killzone2D : MonoBehaviour
{
    public string deadlyTag = ""Deadly"";
    public bool reloadOnDeath = true;

    void OnCollisionEnter2D(Collision2D c) { Hit(c.collider.tag); }
    void OnTriggerEnter2D(Collider2D c)    { Hit(c.tag); }

    void Hit(string t)
    {
        if (t == deadlyTag && reloadOnDeath)
            Reload();
    }

    // A scene missing from Build Settings has buildIndex -1, and LoadScene refuses it by index and by name alike.
    // A prototype scene usually is not listed, so in the editor it is reloaded by its path; a player only contains
    // listed scenes, where the index works.
    static void Reload()
    {
        var scene = SceneManager.GetActiveScene();
#if UNITY_EDITOR
        if (!string.IsNullOrEmpty(scene.path))
        {
            UnityEditor.SceneManagement.EditorSceneManager.LoadSceneInPlayMode(
                scene.path, new LoadSceneParameters(LoadSceneMode.Single));
            return;
        }
#endif
        SceneManager.LoadScene(scene.buildIndex);
    }
}
",
                    },
                    ["godot"] = new Variant
                    {
                        DefaultFile = "scripts/Killzone2D.cs",
                        Fields = new[] { "DeadlyGroup", "ReloadOnDeath" },
                        Next = "call refresh_scripts (it builds the C# project), then attach and configure it with execute, on a node of the type it extends: node.SetScript(GD.Load<Script>(\"res://{path}\")); then node.Set(\"<field>\", value) for each field. In the editor a script without [Tool] is a placeholder, so set_property does not see its fields.",
                        Source = @"#nullable disable
using Godot;

// An Area2D child of the player, with a CollisionShape2D a few pixels larger than the player's (a CharacterBody2D
// stops just short of a solid body, so a shape of the same size never touches it), or hazards that are Area2Ds:
// a body or an area in the DeadlyGroup (a Godot group, the counterpart of a Unity tag) touching it reloads the scene.
public partial class Killzone2D : Area2D
{
    [Export] public string DeadlyGroup = ""deadly"";
    [Export] public bool ReloadOnDeath = true;

    public override void _Ready()
    {
        BodyEntered += Hit;
        AreaEntered += Hit;
    }

    void Hit(Node other)
    {
        if (ReloadOnDeath && other.IsInGroup(DeadlyGroup))
            GetTree().CallDeferred(SceneTree.MethodName.ReloadCurrentScene);
    }
}
",
                    },
                    ["stride"] = new Variant
                    {
                        DefaultFile = null,
                        Fields = new[] { "DeadlyName", "ReloadOnDeath" },
                        Next = "call refresh_scripts (it builds the game project, which the file must be inside), then add the script to an entity in Game Studio, or with execute, and set its public fields. It uses Bullet physics (Stride.Physics, CharacterComponent).",
                        Source = @"#nullable disable
using System.Linq;
using Stride.Engine;
using Stride.Physics;

// On the player, next to its CharacterComponent or RigidbodyComponent: touching an entity whose name contains
// DeadlyName (Stride has no tags) reloads the scene.
public class Killzone2D : SyncScript
{
    public string DeadlyName = ""Deadly"";
    public bool ReloadOnDeath = true;

    public override void Update()
    {
        var body = Entity.Get<PhysicsComponent>();
        if (body == null || !ReloadOnDeath) return;
        foreach (var collision in body.Collisions.ToList())
        {
            var other = collision.ColliderA == body ? collision.ColliderB : collision.ColliderA;
            if (other?.Entity?.Name != null && other.Entity.Name.Contains(DeadlyName))
            {
                Reload();
                return;
            }
        }
    }

    void Reload()
    {
        var scene = SceneSystem.SceneInstance.RootScene;
        if (!Content.TryGetAssetUrl(scene, out var url)) return;
        Content.Unload(scene);
        SceneSystem.SceneInstance.RootScene = Content.Load<Scene>(url);
    }
}
",
                    },
                },
            },
            new Primitive
            {
                Id = "score_overlay",
                Summary = "Singleton score with a top-center readout and AddScore(); no font or UI asset needed.",
                Variants =
                {
                    ["unity"] = new Variant
                    {
                        DefaultFile = "Assets/Scripts/ScoreOverlay.cs",
                        Fields = new[] { "score", "label" },
                        Next = "call refresh_scripts, then add the component to your object and set its fields with set_property. It reads input through the legacy Input Manager: Player Settings > Active Input Handling must be Input Manager (Old) or Both.",
                        Source = @"using UnityEngine;

public class ScoreOverlay : MonoBehaviour
{
    public static ScoreOverlay Instance { get; private set; }
    public int score;
    public string label = ""Score"";

    void Awake() { Instance = this; }
    public void AddScore(int n = 1) { score += n; }

    // Built once: OnGUI runs several times a frame, and a new GUIStyle each time is garbage every frame.
    // GUI.skin is only readable inside OnGUI, hence the lazy creation there.
    GUIStyle _style;

    void OnGUI()
    {
        if (_style == null)
            _style = new GUIStyle(GUI.skin.label) { fontSize = 28, alignment = TextAnchor.UpperCenter };
        GUI.Label(new Rect(0, 12, Screen.width, 40), label + "": "" + score, _style);
    }
}
",
                    },
                    ["godot"] = new Variant
                    {
                        DefaultFile = "scripts/ScoreOverlay.cs",
                        Fields = new[] { "Score", "LabelText" },
                        Next = "call refresh_scripts (it builds the C# project), then attach and configure it with execute, on a node of the type it extends: node.SetScript(GD.Load<Script>(\"res://{path}\")); then node.Set(\"<field>\", value) for each field. In the editor a script without [Tool] is a placeholder, so set_property does not see its fields.",
                        Source = @"#nullable disable
using Godot;

// A CanvasLayer: a score readout at the top centre, built in code (no theme or font asset), and AddScore().
public partial class ScoreOverlay : CanvasLayer
{
    public static ScoreOverlay Instance { get; private set; }
    [Export] public int Score;
    [Export] public string LabelText = ""Score"";

    Label _label;

    public override void _Ready()
    {
        Instance = this;
        _label = new Label { HorizontalAlignment = HorizontalAlignment.Center, GrowHorizontal = Control.GrowDirection.Both };
        _label.AddThemeFontSizeOverride(""font_size"", 28);
        _label.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.CenterTop);
        _label.Position += new Vector2(0, 12);
        AddChild(_label);
    }

    public override void _ExitTree()
    {
        if (Instance == this) Instance = null;
    }

    public void AddScore(int n = 1) => Score += n;

    // Every frame, so a Score set from outside (set_property, the inspector) shows too.
    public override void _Process(double delta) => _label.Text = $""{LabelText}: {Score}"";
}
",
                    },
                    ["stride"] = new Variant
                    {
                        DefaultFile = null,
                        Fields = new[] { "Score", "Label" },
                        Next = "call refresh_scripts (it builds the game project, which the file must be inside), then add the script to an entity in Game Studio, or with execute, and set its public fields. It uses Bullet physics (Stride.Physics, CharacterComponent).",
                        Source = @"#nullable disable
using Stride.Core.Mathematics;
using Stride.Engine;

// On any entity: a score readout near the top centre through DebugText (no font or UI asset), and AddScore().
public class ScoreOverlay : SyncScript
{
    public static ScoreOverlay Instance { get; private set; }
    public int Score;
    public string Label = ""Score"";

    public override void Start()
    {
        Instance = this;
        DebugText.Visible = true; // Stride hides debug text outside Debug builds, and a player build is Release
    }

    public override void Cancel()
    {
        if (Instance == this) Instance = null;
    }

    public void AddScore(int n = 1) => Score += n;

    public override void Update()
    {
        var width = GraphicsDevice?.Presenter?.BackBuffer?.Width ?? 0;
        DebugText.Print($""{Label}: {Score}"", new Int2(System.Math.Max(0, width / 2 - 40), 12));
    }
}
",
                    },
                },
            },
        };
    }
}
