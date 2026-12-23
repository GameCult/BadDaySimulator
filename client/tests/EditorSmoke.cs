using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BadDay.Core;
using BadDay.Ymir;
using Godot;
using Lodur;
using Ymir.Box3D;

namespace BadDay.Client.Tests;

/// <summary>
/// Exercises Editor.tscn end-to-end through real EditorUi controls and viewport input with an isolated temp .cc store.
/// Supports <c>-- --capture=&lt;png&gt;</c> in windowed 1280x720 mode to capture a screenshot for visual inspection.
/// </summary>
public partial class EditorSmoke : Node
{
    private const double WatchdogSeconds = 120;

    private readonly List<string> _failures = new();
    private EditorMain _editor = null!;
    private string _tempDir = string.Empty;
    private string _storePath = string.Empty;
    private string? _capturePath;
    private bool _done;

    public override void _Ready()
    {
        foreach (var arg in OS.GetCmdlineUserArgs())
        {
            if (arg.StartsWith("--capture=", StringComparison.Ordinal))
                _capturePath = arg["--capture=".Length..];
        }
        _ = RunAsync();
    }

    public override void _Process(double delta)
    {
        if (!_done && Time.GetTicksMsec() > WatchdogSeconds * 1000)
        {
            Check(false, $"watchdog timed out after {WatchdogSeconds} s");
            Finish();
        }
    }

    private async Task RunAsync()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"bds-editor-smoke-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _storePath = Path.Combine(_tempDir, "test_scenes.cc");

        try
        {
            if (!string.IsNullOrWhiteSpace(_capturePath))
                DisplayServer.WindowSetSize(new Vector2I(1280, 720));

            _editor = GD.Load<PackedScene>("res://Editor.tscn").Instantiate<EditorMain>();
            _editor.StorePath = _storePath;
            AddChild(_editor);

            if (_editor.Failure is { } failure)
            {
                Check(false, "EditorMain failed to start: " + failure);
                return;
            }

            if (!string.IsNullOrWhiteSpace(_capturePath))
            {
                await RunCaptureAsync(_capturePath!);
            }
            else
            {
                await RunChecksAsync();
            }
        }
        catch (Exception e)
        {
            Check(false, e.ToString());
        }
        finally
        {
            if (IsInstanceValid(_editor))
            {
                RemoveChild(_editor);
                _editor.QueueFree();
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup of temp store directory.
            }
        }

        Finish();
    }

    private async Task RunCaptureAsync(string outPath)
    {
        await Frames(3);
        _editor.SpawnPropAsset(SandboxPropShape.Box, 0.30f, (0.25f, 0.25f, 0.25f), 400f, false, "Crate");
        _editor.SpawnPropAsset(SandboxPropShape.Box, 0.35f, (0.25f, 0.25f, 0.25f), 7800f, false, "Steel Block");
        _editor.SelectEntity("fella-1");
        await Frames(4);

        string? dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var img = GetViewport().GetTexture().GetImage();
        var err = img.SavePng(outPath);
        Check(err == Error.Ok, $"SavePng({outPath}) failed: {err}");
        GD.Print($"EDITOR CAPTURE SAVED: {outPath} ({img.GetWidth()}x{img.GetHeight()})");
    }

    private async Task RunChecksAsync()
    {
        await Frames(3);
        var ui = _editor.Ui;
        var session = _editor.Session;

        // 1. Engine, PS1 shader, zero Light3D, Dummy physics, UI layering
        CheckEngineAndLook();

        // 2. Startup PainBoxChamber checks
        Check(session.Mode == SandboxMode.Edit, $"expected startup Mode=Edit, got {session.Mode}");
        Check(session.Entities.Count == 2, $"expected 2 startup entities, got {session.Entities.Count}");
        Check(_editor.Bodies.SkinCount == 1, $"expected SkinCount=1, got {_editor.Bodies.SkinCount}");
        Check(_editor.Markers.PainBoxCount == 1, $"expected PainBoxCount=1, got {_editor.Markers.PainBoxCount}");
        Check(_editor.SelectedEntityId == "fella-1", $"expected fella-1 selected, got {_editor.SelectedEntityId}");
        Check(_editor.Markers.SelectionVisible, "selection box should be visible on startup");

        // 3. Spawn across all Asset Browser categories + SkinCount 1->2->1 + tombstone skipping
        ui.SpawnButtons["Fella Free"].EmitSignal(BaseButton.SignalName.Pressed);
        await Frames(2);
        Check(_editor.Bodies.SkinCount == 2, $"expected SkinCount=2 after spawning Fella Free, got {_editor.Bodies.SkinCount}");
        CheckLiveBodyCount("after spawning Fella Free");

        string spawnedFella2 = _editor.SelectedEntityId!;
        ui.DelButton.EmitSignal(BaseButton.SignalName.Pressed);
        await Frames(2);
        Check(_editor.Bodies.SkinCount == 1, $"expected SkinCount=1 after deleting Fella Free ({spawnedFella2}), got {_editor.Bodies.SkinCount}");
        CheckLiveBodyCount("after deleting Fella Free (tombstone check)");

        foreach (var label in new[] { "Crate", "Steel Block", "Heavy Sphere", "Plank", "Pillar", "Static Platform", "Pain Box", "Audio Emitter", "Visual Emitter" })
        {
            ui.SpawnButtons[label].EmitSignal(BaseButton.SignalName.Pressed);
            await Frames(1);
        }
        Check(_editor.Markers.PainBoxCount == 2, $"expected 2 PainBoxes, got {_editor.Markers.PainBoxCount}");
        Check(_editor.Markers.EmitterCount == 2, $"expected 2 Emitters, got {_editor.Markers.EmitterCount}");
        CheckLiveBodyCount("after spawning full Asset Browser palette");

        // 4. SetPropSize carrier replacement
        var crate = session.Entities.First(e => e.Name == "Crate");
        _editor.SelectEntity(crate.Id);
        await Frames(1);
        int buildsBefore = _editor.Bodies.MeshBuilds;
        int countBefore = _editor.Bodies.BodyCount;
        ui.SizeXSpin.Value = 0.45;
        await Frames(2);
        var resizedCrate = session.Entities.First(e => e.Id == crate.Id);
        Check(MathF.Abs(resizedCrate.SizeX - 0.45f) < 1e-3f, $"SetPropSize failed: SizeX={resizedCrate.SizeX}");
        Check(_editor.Bodies.MeshBuilds == buildsBefore + 1, $"expected MeshBuilds to increment on SetPropSize ({buildsBefore} -> {_editor.Bodies.MeshBuilds})");
        Check(_editor.Bodies.BodyCount == countBefore, $"expected BodyCount unchanged after SetPropSize ({countBefore} -> {_editor.Bodies.BodyCount})");

        // 5. Fella Edit-mode Transform Y=0 non-drift + Inspector editing
        _editor.SelectEntity("fella-1");
        await Frames(2);
        Check(Math.Abs(ui.PosYSpin.Value) < 1e-3, $"Fella Edit-mode PosYSpin should be authored 0 (not pelvis 1.11), got {ui.PosYSpin.Value}");
        ui.PosXSpin.Value = 0.20;
        await Frames(2);
        var exportedFella = session.ExportScene().Entities.First(e => e.Id == "fella-1");
        Check(MathF.Abs(exportedFella.X - 0.20f) < 1e-3f && MathF.Abs(exportedFella.Y) < 1e-3f,
            $"Fella Edit-mode Transform drifted: ({exportedFella.X}, {exportedFella.Y}, {exportedFella.Z})");
        ui.PosXSpin.Value = 0.0;
        await Frames(2);

        // Rename + Freeze + PainBox/Emitter toggles + Brain switch + Release Restraints
        ui.EntityNameEdit.Text = "Test Subject";
        ui.EntityNameEdit.EmitSignal(LineEdit.SignalName.TextSubmitted, "Test Subject");
        Check(session.Entities.First(e => e.Id == "fella-1").Name == "Test Subject", "Entity rename failed");

        var painBox = session.Entities.First(e => e.Id == "pain-box-1");
        _editor.SelectEntity(painBox.Id);
        await Frames(1);
        double origPbIntensity = session.Entities.First(e => e.Id == painBox.Id).Intensity;
        ui.PainBoxEnabledCheck.ButtonPressed = false;
        Check(Math.Abs(session.Entities.First(e => e.Id == painBox.Id).Intensity) < 1e-6, "PainBox Off did not zero intensity");
        ui.PainBoxEnabledCheck.ButtonPressed = true;
        Check(Math.Abs(session.Entities.First(e => e.Id == painBox.Id).Intensity - origPbIntensity) < 1e-4, "PainBox On did not restore intensity");

        var audioEm = session.Entities.First(e => e.Kind == SandboxEntityKind.Emitter && e.Channel == Channel.Audio);
        _editor.SelectEntity(audioEm.Id);
        await Frames(1);
        double origEmIntensity = session.Entities.First(e => e.Id == audioEm.Id).Intensity;
        ui.EmitterSilencedCheck.ButtonPressed = true;
        Check(Math.Abs(session.Entities.First(e => e.Id == audioEm.Id).Intensity) < 1e-6, "Emitter Silenced did not zero intensity");
        ui.EmitterSilencedCheck.ButtonPressed = false;
        Check(Math.Abs(session.Entities.First(e => e.Id == audioEm.Id).Intensity - origEmIntensity) < 1e-4, "Emitter un-silence did not restore intensity");

        _editor.SelectEntity("fella-1");
        await Frames(1);
        ui.BrainPicker.Selected = (int)FellaBrainKind.Passive;
        ui.BrainPicker.EmitSignal(OptionButton.SignalName.ItemSelected, (int)FellaBrainKind.Passive);
        Check(session.GetFellaState("fella-1")!.Value.Brain == FellaBrainKind.Passive, "Brain switch to Passive failed");
        ui.ReleaseRestraintsButton.EmitSignal(BaseButton.SignalName.Pressed);
        Check(!session.GetFellaState("fella-1")!.Value.Restrained, "Release Restraints failed");

        // 6. Dup / Del via Hierarchy
        _editor.SelectEntity(crate.Id);
        int entBeforeDup = session.Entities.Count;
        ui.DupButton.EmitSignal(BaseButton.SignalName.Pressed);
        await Frames(1);
        Check(session.Entities.Count == entBeforeDup + 1, "DupButton did not duplicate entity");
        ui.DelButton.EmitSignal(BaseButton.SignalName.Pressed);
        await Frames(1);
        Check(session.Entities.Count == entBeforeDup, "DelButton did not delete duplicated entity");

        // 7. Reset to clean PainBoxChamber + controlled props for viewport tool & .cc tests
        _editor.LoadPreset("preset:pain-box-chamber");
        await Frames(3);

        // Spawn two visible props squarely in front of the camera for Grab, Poke, Weld, and frame the work area inside the viewport hole.
        string propAId = session.SpawnProp(SandboxPropShape.Box, (-0.75f, 0.25f, 0.35f), (0.22f, 0.22f, 0.22f), density: 200f, name: "Crate A");
        string propBId = session.SpawnProp(SandboxPropShape.Box, (0.75f, 0.25f, 0.35f), (0.20f, 0.20f, 0.20f), density: 80f, name: "Crate B");
        _editor.Camera.Focus(new Vector3(0f, 0.65f, 0.25f), 3.2f);
        _editor.SelectEntity("fella-1");
        await Frames(3);

        // 8. Tool 1: Select/Move Fella in Edit mode (verify drag commits on release and Y stays 0!)
        ui.ToolButtons[EditorTool.SelectMove].EmitSignal(BaseButton.SignalName.Pressed);
        var fellaScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf("fella-1", SeatedPuppet.Plan.PartIndex("Torso"))!.Value.Origin);
        PushClickDragRelease(fellaScreen, fellaScreen + new Vector2(45f, 0f));
        await Frames(2);
        var movedFellaDef = session.ExportScene().Entities.First(e => e.Id == "fella-1");
        Check(MathF.Abs(movedFellaDef.X) > 0.02f && MathF.Abs(movedFellaDef.Y) < 1e-3f,
            $"Select/Move Fella drag failed or drifted Y: ({movedFellaDef.X}, {movedFellaDef.Y}, {movedFellaDef.Z})");
        _editor.SetEntityTransform("fella-1", Vector3.Zero);
        await Frames(2);

        // 9. TimeScale (12/30/60/120), Play, Pause, Step, Reset
        ui.TimeScaleButtons[0.1].EmitSignal(BaseButton.SignalName.Pressed);
        Check(Engine.PhysicsTicksPerSecond == 12, $"expected 12 Hz at 0.1x, got {Engine.PhysicsTicksPerSecond}");
        ui.TimeScaleButtons[0.25].EmitSignal(BaseButton.SignalName.Pressed);
        Check(Engine.PhysicsTicksPerSecond == 30, $"expected 30 Hz at 0.25x, got {Engine.PhysicsTicksPerSecond}");
        ui.TimeScaleButtons[0.5].EmitSignal(BaseButton.SignalName.Pressed);
        Check(Engine.PhysicsTicksPerSecond == 60, $"expected 60 Hz at 0.5x, got {Engine.PhysicsTicksPerSecond}");
        ui.TimeScaleButtons[1.0].EmitSignal(BaseButton.SignalName.Pressed);
        Check(Engine.PhysicsTicksPerSecond == 120, $"expected 120 Hz at 1.0x, got {Engine.PhysicsTicksPerSecond}");

        // Fast-forward Godot ticks for responsive headless tool stepping
        Engine.PhysicsTicksPerSecond = 600;
        ui.PlayPauseButton.EmitSignal(BaseButton.SignalName.Pressed);
        Check(session.Mode == SandboxMode.Play, "Play button did not enter Play mode");
        await PhysicsFrames(8);
        Check(session.TickIndex > 0, "Play mode did not advance ticks");
        ui.PlayPauseButton.EmitSignal(BaseButton.SignalName.Pressed);
        Check(session.Mode == SandboxMode.Pause, "Pause button did not enter Pause mode");
        long pausedTick = session.TickIndex;
        await PhysicsFrames(3);
        Check(session.TickIndex == pausedTick, "Paused session kept ticking");
        ui.StepButton.EmitSignal(BaseButton.SignalName.Pressed);
        Check(session.TickIndex == pausedTick + 1, $"Step did not advance 1 tick ({pausedTick} -> {session.TickIndex})");

        // 10. Tool 2 (Grab) & Tool 3 (Poke) in Play
        ui.PlayPauseButton.EmitSignal(BaseButton.SignalName.Pressed);
        await PhysicsFrames(4);
        ui.ToolButtons[EditorTool.Grab].EmitSignal(BaseButton.SignalName.Pressed);
        var propAPos0 = _editor.Bodies.EntityPoseOf(propAId)!.Value.Origin;
        var propAScreen = _editor.Camera.UnprojectPosition(propAPos0);
        PushMouse(MouseButton.Left, true, propAScreen);
        PushMotion(propAScreen + new Vector2(0f, -90f), MouseButtonMask.Left);
        await PhysicsFrames(18);
        PushMouse(MouseButton.Left, false, propAScreen + new Vector2(0f, -90f));
        var propAPos1 = _editor.Bodies.EntityPoseOf(propAId)!.Value.Origin;
        Check(propAPos1.Y > propAPos0.Y + 0.1f, $"Grab did not lift Crate A ({propAPos0.Y:0.00} -> {propAPos1.Y:0.00})");

        ui.ToolButtons[EditorTool.Poke].EmitSignal(BaseButton.SignalName.Pressed);
        var propBPos0 = _editor.Bodies.EntityPoseOf(propBId)!.Value.Origin;
        var propBScreen = _editor.Camera.UnprojectPosition(propBPos0);
        PushClick(propBScreen);
        await PhysicsFrames(12);
        var propBPos1 = _editor.Bodies.EntityPoseOf(propBId)!.Value.Origin;
        Check(propBPos0.DistanceTo(propBPos1) > 0.05f, $"Poke did not displace Crate B ({propBPos0} -> {propBPos1})");

        // 11. Tool 4 (Knife): Wounds > 0 + BloodRenderer drops/patches
        ui.ToolButtons[EditorTool.Knife].EmitSignal(BaseButton.SignalName.Pressed);
        int torsoPart = SeatedPuppet.Plan.PartIndex("Torso");
        var torsoScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf("fella-1", torsoPart)!.Value.Origin);
        PushClick(torsoScreen);
        await PhysicsFrames(60);
        var woundedState = session.GetFellaState("fella-1")!.Value;
        Check(woundedState.Wounds > 0, $"Knife click did not increment Wounds ({woundedState.Wounds})");
        Check(_editor.Blood.DropCount > 0 || _editor.Blood.PatchCount > 0,
            $"Knife cut did not emit visible blood (drops={_editor.Blood.DropCount}, patches={_editor.Blood.PatchCount})");

        // 12. Tool 5 (Weld): two-click CreateJoint + marker + Break/Remove
        ui.ToolButtons[EditorTool.Weld].EmitSignal(BaseButton.SignalName.Pressed);
        var pAScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf(propAId)!.Value.Origin);
        var pBScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf(propBId)!.Value.Origin);
        PushClick(pAScreen);
        PushClick(pBScreen);
        await Frames(2);
        Check(session.Joints.Count == 1 && _editor.Markers.JointMarkerCount == 1,
            $"Weld did not create 1 joint + marker (joints={session.Joints.Count}, markers={_editor.Markers.JointMarkerCount})");
        if (session.Joints.Count > 0)
        {
            Check(_editor.SelectedJointId == session.Joints[0].Id, "Weld did not select created joint");
            ui.RemoveJointButton.EmitSignal(BaseButton.SignalName.Pressed);
            await Frames(1);
            Check(session.Joints.Count == 0 && _editor.Markers.JointMarkerCount == 0, "RemoveJointButton did not remove joint + marker");
        }

        // Re-create joint so CultCache .cc Save/Load tests joints too, then Reset
        PushClick(pAScreen);
        PushClick(pBScreen);
        await Frames(1);
        ui.ResetButton.EmitSignal(BaseButton.SignalName.Pressed);
        await Frames(2);
        Check(session.TickIndex == 0 && session.Mode == SandboxMode.Edit, "Reset did not restore Edit tick 0");
        Check(session.GetFellaState("fella-1")!.Value.Wounds == 0, "Reset did not clear Wounds");

        // 13. CultCache .cc Save -> Switch preset -> Load -> Delete round-trip (zero .json)
        ui.SceneNameEdit.Text = "Arena Smoke";
        ui.SaveButton.EmitSignal(BaseButton.SignalName.Pressed);
        await Frames(1);
        Check(File.Exists(_storePath), $".cc store file missing at {_storePath}");
        Check(!Directory.EnumerateFiles(_tempDir, "*.json", SearchOption.AllDirectories).Any(), "JSON files must not exist in .cc store directory");
        Check(ui.SavedPicker.ItemCount == 1, $"expected 1 saved scene in SavedPicker, got {ui.SavedPicker.ItemCount}");

        ui.PresetPicker.Selected = 0; // Empty Floor
        ui.PresetPicker.EmitSignal(OptionButton.SignalName.ItemSelected, 0);
        await Frames(2);
        Check(session.Entities.Count == 0, $"Empty Floor preset should have 0 entities, got {session.Entities.Count}");

        ui.LoadSavedButton.EmitSignal(BaseButton.SignalName.Pressed);
        await Frames(2);
        Check(session.Entities.Count == 4, $"Loaded Arena Smoke should have 4 entities, got {session.Entities.Count}");
        Check(session.ExportScene().Name == "Arena Smoke", $"Loaded scene name mismatch: {session.ExportScene().Name}");

        ui.DeleteSavedButton.EmitSignal(BaseButton.SignalName.Pressed);
        await Frames(1);
        Check(ui.SavedPicker.ItemCount == 0, $"expected 0 saved scenes after Delete, got {ui.SavedPicker.ItemCount}");

        // Restore default 120 Hz before exit
        ui.TimeScaleButtons[1.0].EmitSignal(BaseButton.SignalName.Pressed);
    }

    private void CheckEngineAndLook()
    {
        Check(Engine.PhysicsTicksPerSecond == 120, $"physics ticks per second is {Engine.PhysicsTicksPerSecond}, not 120");
        Check((string)ProjectSettings.GetSetting("physics/3d/physics_engine") == "Dummy", "Godot's 3D physics engine is not Dummy");
        Check(!_editor.GetWorld3D().Space.IsValid, "Godot has a physics space");
        Check(Count(_editor, n => n is CollisionObject3D || n.GetClass().StartsWith("Collision")) == 0, "Godot physics nodes are in Editor scene");
        Check(Count(_editor, n => n is Light3D) == 0, "Editor scene has a Light3D; PS1 shader lights the scene");

        var ps1 = GD.Load<Shader>("res://ps1.gdshader");
        var meshes = _editor.FindChildren("*", "MeshInstance3D", true, false).Cast<MeshInstance3D>().ToArray();
        Check(meshes.Length > 0 && meshes.All(m => m.MaterialOverride is ShaderMaterial sm && (sm.Shader == ps1 || sm.Shader.Code.EndsWith(ps1.Code))),
            "a mesh in Editor.tscn is not drawn with res://ps1.gdshader");
        Check(_editor.GetNode<CanvasLayer>("Post").Layer < _editor.Ui.Layer, "Post layer must sit below EditorUi layer");
    }

    private void CheckLiveBodyCount(string when)
    {
        var view = _editor.Session.View;
        int live = 0;
        for (int i = 0; i < view.Count; i++)
        {
            if (view.StableId[i] != 0 && (Box3DSoaKind)view.Kind[i] != Box3DSoaKind.Removed)
                live++;
        }
        Check(_editor.Bodies.BodyCount == live, $"{when}: BodyCount={_editor.Bodies.BodyCount} != live lanes={live}");
    }

    private void PushMouse(MouseButton button, bool pressed, Vector2 pos)
    {
        GetViewport().PushInput(new InputEventMouseButton
        {
            ButtonIndex = button,
            Pressed = pressed,
            Position = pos,
            GlobalPosition = pos,
            ButtonMask = pressed ? MouseButtonMask.Left : 0,
        }, inLocalCoords: true);
    }

    private void PushMotion(Vector2 pos, MouseButtonMask mask)
    {
        GetViewport().PushInput(new InputEventMouseMotion
        {
            Position = pos,
            GlobalPosition = pos,
            ButtonMask = mask,
        }, inLocalCoords: true);
    }

    private void PushClick(Vector2 pos)
    {
        PushMouse(MouseButton.Left, true, pos);
        PushMouse(MouseButton.Left, false, pos);
    }

    private void PushClickDragRelease(Vector2 start, Vector2 end)
    {
        PushMouse(MouseButton.Left, true, start);
        PushMotion(end, MouseButtonMask.Left);
        PushMouse(MouseButton.Left, false, end);
    }

    private async Task Frames(int n)
    {
        for (int i = 0; i < n; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }

    private async Task PhysicsFrames(int n)
    {
        for (int i = 0; i < n; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
    }

    private static int Count(Node root, Func<Node, bool> match)
    {
        int n = match(root) ? 1 : 0;
        foreach (var child in root.GetChildren()) n += Count(child, match);
        return n;
    }

    private void Check(bool ok, string failure)
    {
        if (!ok) _failures.Add(failure);
    }

    private void Finish()
    {
        if (_done) return;
        _done = true;
        foreach (var f in _failures) GD.PrintErr("EDITOR SMOKE FAIL: " + f);
        GD.Print(_failures.Count == 0 ? "EDITOR SMOKE PASS" : $"EDITOR SMOKE FAILED ({_failures.Count})");
        GetTree().Quit(_failures.Count == 0 ? 0 : 1);
    }
}
