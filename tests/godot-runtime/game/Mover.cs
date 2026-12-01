using Godot;

// A probe game for the Godot debugger bridge: one line per processed frame, so a step of N frames shows N lines.
public partial class Mover : Node2D
{
    private long _frames;
    private ColorRect? _box;
    private Label? _label;

    public override void _Ready()
    {
        _box = GetNode<ColorRect>("Box");
        _label = GetNode<Label>("Label");
        GD.PushWarning("probe: a warning from the game");
    }

    public override void _Process(double delta)
    {
        _frames++;
        _box!.Position = new Vector2((_frames * 4) % 600, 150);
        _label!.Text = $"frame {_frames}";
        GD.Print($"probe frame {_frames}");
        // A slow frame on purpose (about 20 a second): a play_step that answered before its last frame had run would
        // show it here, one line short. At 60 a second the frame was always done by the time anyone looked.
        OS.DelayMsec(40);
    }
}
