using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BadDay.Core;
using BadDay.Ymir;
using GameCult.Thing.Contract;
using Godot;
using Lodur;
using Ymir.Box3D;
using static BadDay.Client.ThingV2Native;

namespace BadDay.Client.Tests;

/// <summary>
/// Headless + windowed verification for <see cref="EditorUi"/> (Thing 2.1 <c>surface.v2</c> + <c>hb-gpu</c>):
/// asserts zero Godot Control widgets, clean compile/diagnostics, pointer hole/dock/drag-release/IME routing,
/// RD pixel readback, 1280x720 screenshot capture, and full Cut 2 parity via <c>cmd.*</c> Wire invocations.
/// </summary>
public partial class EditorSmoke : Godot.Node
{
    private const int Width = 1280;
    private const int Height = 720;
    private const double WatchdogSeconds = 120;

    private readonly List<string> _failures = new();
    private EditorMain _editor = null!;
    private string _tempDir = string.Empty;
    private string _storePath = string.Empty;
    private string? _capturePath;
    private bool _captureWounded;
    private bool _done;
    private int _wireSeq = 1;

    public override void _Ready()
    {
        foreach (var arg in OS.GetCmdlineUserArgs())
        {
            if (arg.StartsWith("--capture=", StringComparison.Ordinal))
                _capturePath = arg["--capture=".Length..];
            else if (arg.StartsWith("--capture-wounded=", StringComparison.Ordinal))
            {
                _capturePath = arg["--capture-wounded=".Length..];
                _captureWounded = true;
            }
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
            if (!string.IsNullOrWhiteSpace(_capturePath) || RenderingServer.GetRenderingDevice() is not null)
                DisplayServer.WindowSetSize(new Vector2I(Width, Height));

            _editor = GD.Load<PackedScene>("res://Editor.tscn").Instantiate<EditorMain>();
            _editor.StorePath = _storePath;
            AddChild(_editor);

            if (_editor.Failure is { } failure)
            {
                Check(false, "EditorMain failed to start: " + failure);
                return;
            }

            _editor.Ui.CaptureReadback = true;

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
        var ui = _editor.Ui;
        CheckZeroGodotControls(ui);
        CheckThingHealthy("capture startup");

        if (_captureWounded)
        {
            var session = _editor.Session;
            await Frames(3);
            string fella = "fella-1";
            _editor.SelectEntity(fella);
            _editor.TogglePinFella(fella);
            InvokeCmd(ui, "cmd.transport.play_pause");
            await PhysicsFrames(6);
            int torso = SeatedPuppet.Plan.PartIndex("Torso");
            int neckJoint = SeatedPuppet.Plan.JointIndex("Neck");
            InvokeCmd(ui, "cmd.tool.knife");
            for (int pass = 0; pass < 8 && (session.SeveredJointMask(fella) & (1u << neckJoint)) == 0u; pass++)
            {
                var tPose = _editor.Bodies.EntityPoseOf(fella, torso)!.Value;
                Vector3 neckWorld = tPose * new Vector3(0f, 0.17f, 0.085f);
                Vector2 neckPx = _editor.Camera.UnprojectPosition(neckWorld);
                PushClickDragRelease(neckPx + new Vector2(-18f, 0f), neckPx + new Vector2(18f, 0f));
                await PhysicsFrames(3);
            }
            int lowerArmL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
            int shinL = SeatedPuppet.Plan.PartIndex("Shin", Lodur.Side.Left);
            int thighR = SeatedPuppet.Plan.PartIndex("Thigh", Lodur.Side.Right);
            int upperArmL = SeatedPuppet.Plan.PartIndex("UpperArm", Lodur.Side.Left);
            foreach (int pi in new[] { lowerArmL, shinL, thighR, upperArmL })
            {
                var pPos = _editor.Bodies.EntityPoseOf(fella, pi)!.Value.Origin;
                var hit = session.Raycast(new BodyPoint(pPos.X + 0.4f, pPos.Y, pPos.Z), new BodyPoint(-1f, 0f, 0f));
                if (hit.HasValue)
                    session.Wound(fella, pi, hit.Value.Point, hit.Value.Normal, WoundTool.Knife);
            }
            await Frames(2);
            if (ui.CurrentState.DeathPopupVisible)
                InvokeCmd(ui, "cmd.death_popup.dismiss");
            _editor.SelectEntity(fella);
            await Frames(3);
            Vector2 inspBloodLossBar = new Vector2(
                Width - EditorLayoutMetrics.InspectorWidth + EditorLayoutMetrics.DockInset + 40f,
                EditorLayoutMetrics.TopToolbarHeight + EditorLayoutMetrics.InspectorMetersTopOffset(ui.CurrentState.TransformEditable) + 8f * (EditorLayoutMetrics.InspectorBarHeight + EditorLayoutMetrics.InspectorBarGap) + 8f);
            ui.HandleInputEvent(new InputEventMouseMotion { Position = inspBloodLossBar, GlobalPosition = inspBloodLossBar });
            await Frames(3);
        }
        else
        {
            _editor.SpawnPropAsset(SandboxPropShape.Box, 0.30f, (0.25f, 0.25f, 0.25f), 400f, false, "Crate");
            _editor.SpawnPropAsset(SandboxPropShape.Box, 0.35f, (0.25f, 0.25f, 0.25f), 7800f, false, "Steel Block");
            _editor.TogglePinFella("fella-1");
            _editor.SelectEntity("prop-1");
            await Frames(3);
            Vector2 pinnedArousalBar = new Vector2(
                EditorLayoutMetrics.DockInset + EditorLayoutMetrics.PinnedCardInset + 50f,
                Height - EditorLayoutMetrics.AssetBrowserHeight - EditorLayoutMetrics.DockInset - EditorLayoutMetrics.PinnedCardHeight + EditorLayoutMetrics.PinnedCardInset + EditorLayoutMetrics.PinnedCardBarsTopOffset + 2f * (EditorLayoutMetrics.PinnedBarHeight + EditorLayoutMetrics.PinnedBarGap) + 8f);
            ui.HandleInputEvent(new InputEventMouseMotion { Position = pinnedArousalBar, GlobalPosition = pinnedArousalBar });
            await Frames(3);
        }

        CheckThingHealthy("capture after spawn/select");
        CheckReadbackDocksAndHole(ui);

        string? dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var img = GetViewport().GetTexture().GetImage();
        var err = img.SavePng(outPath);
        Check(err == Error.Ok, $"SavePng({outPath}) failed: {err}");
        GD.Print($"EDITOR CAPTURE SAVED: {outPath} ({img.GetWidth()}x{img.GetHeight()})");
    }

    private async Task RunChecksAsync()
    {
        await Frames(4);
        var ui = _editor.Ui;
        var session = _editor.Session;

        // 1. Engine, PS1 shader, zero Light3D, Dummy physics, zero Godot Controls under EditorUi
        CheckEngineAndLook();
        CheckZeroGodotControls(ui);
        CheckThingHealthy("startup");

        if (ui.HasRenderingDevice)
            CheckReadbackDocksAndHole(ui);

        // 2. Startup PainBoxChamber checks
        Check(session.Mode == SandboxMode.Edit, $"expected startup Mode=Edit, got {session.Mode}");
        Check(session.Entities.Count == 2, $"expected 2 startup entities, got {session.Entities.Count}");
        Check(_editor.Bodies.SkinCount == 1, $"expected SkinCount=1, got {_editor.Bodies.SkinCount}");
        Check(_editor.Markers.PainBoxCount == 1, $"expected PainBoxCount=1, got {_editor.Markers.PainBoxCount}");
        Check(_editor.SelectedEntityId == "fella-1", $"expected fella-1 selected, got {_editor.SelectedEntityId}");
        Check(_editor.Markers.SelectionVisible, "selection box should be visible on startup");

        // 3. Real HandleInputEvent routing: WantsPointer on all 4 docks vs false on hole, IME focus/blur, drag-release, real button click via DispatchOutbound
        await CheckInputRoutingAndLiveClicksAsync(ui);

        // 4. Spawn across all Asset Browser categories + SkinCount 1->2->1 + tombstone skipping + category filters
        InvokeCmd(ui, "cmd.assets.cat_puppets");
        Check(ui.CurrentState.ShowPuppets && !ui.CurrentState.ShowProps && !ui.CurrentState.ShowDevices, "cat_puppets filter failed");
        InvokeCmd(ui, "cmd.assets.cat_props");
        Check(!ui.CurrentState.ShowPuppets && ui.CurrentState.ShowProps && !ui.CurrentState.ShowDevices, "cat_props filter failed");
        InvokeCmd(ui, "cmd.assets.cat_devices");
        Check(!ui.CurrentState.ShowPuppets && !ui.CurrentState.ShowProps && ui.CurrentState.ShowDevices, "cat_devices filter failed");
        InvokeCmd(ui, "cmd.assets.cat_all");
        Check(ui.CurrentState.ShowPuppets && ui.CurrentState.ShowProps && ui.CurrentState.ShowDevices, "cat_all filter failed");

        InvokeCmd(ui, "cmd.spawn.fella");
        await Frames(2);
        Check(_editor.Bodies.SkinCount == 2, $"expected SkinCount=2 after spawning Fella, got {_editor.Bodies.SkinCount}");
        CheckLiveBodyCount("after spawning Fella");
        CheckThingHealthy("after spawn Fella");

        string spawnedFella2 = _editor.SelectedEntityId!;
        InvokeCmd(ui, "cmd.hierarchy.del");
        await Frames(2);
        Check(_editor.Bodies.SkinCount == 1, $"expected SkinCount=1 after deleting Fella ({spawnedFella2}), got {_editor.Bodies.SkinCount}");
        CheckLiveBodyCount("after deleting Fella (tombstone check)");

        foreach (var cmdId in new[]
        {
            "cmd.spawn.stool",
            "cmd.spawn.crate",
            "cmd.spawn.steel_block",
            "cmd.spawn.heavy_sphere",
            "cmd.spawn.plank",
            "cmd.spawn.pillar",
            "cmd.spawn.static_platform",
            "cmd.spawn.pain_box",
            "cmd.spawn.audio_emitter",
            "cmd.spawn.visual_emitter",
        })
        {
            InvokeCmd(ui, cmdId);
            await Frames(1);
            CheckThingHealthy($"after {cmdId}");
        }
        Check(_editor.Markers.PainBoxCount == 2, $"expected 2 PainBoxes, got {_editor.Markers.PainBoxCount}");
        Check(_editor.Markers.EmitterCount == 2, $"expected 2 Emitters, got {_editor.Markers.EmitterCount}");
        CheckLiveBodyCount("after spawning full Asset Browser palette");

        // 5. SetPropSize carrier replacement
        var crate = session.Entities.First(e => e.Name == "Crate");
        InvokeCmd(ui, "cmd.hierarchy.select_entity", items: new[] { crate.Id });
        await Frames(1);
        Check(_editor.SelectedEntityId == crate.Id, "hierarchy select_entity failed");
        int buildsBefore = _editor.Bodies.MeshBuilds;
        int countBefore = _editor.Bodies.BodyCount;
        InvokeCmd(ui, "cmd.inspector.size_x", captures: new[] { new CapturedInput(ui.SizeXInputHandle.Id, new TextValue("0.45")) });
        await Frames(2);
        var resizedCrate = session.Entities.First(e => e.Id == crate.Id);
        Check(MathF.Abs(resizedCrate.SizeX - 0.45f) < 1e-3f, $"SetPropSize failed: SizeX={resizedCrate.SizeX}");
        Check(_editor.Bodies.MeshBuilds == buildsBefore + 1, $"expected MeshBuilds to increment on SetPropSize ({buildsBefore} -> {_editor.Bodies.MeshBuilds})");
        Check(_editor.Bodies.BodyCount == countBefore, $"expected BodyCount unchanged after SetPropSize ({countBefore} -> {_editor.Bodies.BodyCount})");

        // 6. Fella Edit-mode Transform Y=0 non-drift + Inspector editing
        InvokeCmd(ui, "cmd.hierarchy.select_entity", items: new[] { "fella-1" });
        await Frames(2);
        Check(ui.CurrentState.PosYText == "0.00", $"Fella Edit-mode PosYText should be 0.00, got '{ui.CurrentState.PosYText}'");
        InvokeCmd(ui, "cmd.inspector.pos_x", captures: new[] { new CapturedInput(ui.PosXInputHandle.Id, new TextValue("0.20")) });
        await Frames(2);
        var exportedFella = session.ExportScene().Entities.First(e => e.Id == "fella-1");
        Check(MathF.Abs(exportedFella.X - 0.20f) < 1e-3f && MathF.Abs(exportedFella.Y) < 1e-3f,
            $"Fella Edit-mode Transform drifted: ({exportedFella.X}, {exportedFella.Y}, {exportedFella.Z})");
        InvokeCmd(ui, "cmd.inspector.pos_x", captures: new[] { new CapturedInput(ui.PosXInputHandle.Id, new TextValue("0.00")) });
        await Frames(2);

        // Rename + Freeze + PainBox/Emitter toggles + Brain switch + Release Restraints
        InvokeCmd(ui, "cmd.inspector.rename", captures: new[] { new CapturedInput(ui.EntityNameInputHandle.Id, new TextValue("Test Subject")) });
        Check(session.Entities.First(e => e.Id == "fella-1").Name == "Test Subject", "Entity rename failed");

        InvokeCmd(ui, "cmd.inspector.frozen", captures: new[] { new CapturedInput(ui.FrozenToggleHandle.Id, new BoolValue(true)) });
        Check(session.Entities.First(e => e.Id == "fella-1").Frozen, "Entity freeze failed");
        InvokeCmd(ui, "cmd.inspector.frozen", captures: new[] { new CapturedInput(ui.FrozenToggleHandle.Id, new BoolValue(false)) });

        var painBox = session.Entities.First(e => e.Id == "pain-box-1");
        InvokeCmd(ui, "cmd.hierarchy.select_entity", items: new[] { painBox.Id });
        await Frames(1);
        double origPbIntensity = session.Entities.First(e => e.Id == painBox.Id).Intensity;
        InvokeCmd(ui, "cmd.inspector.painbox_enabled", captures: new[] { new CapturedInput(ui.PainBoxEnabledToggleHandle.Id, new BoolValue(false)) });
        Check(Math.Abs(session.Entities.First(e => e.Id == painBox.Id).Intensity) < 1e-6, "PainBox Off did not zero intensity");
        InvokeCmd(ui, "cmd.inspector.painbox_enabled", captures: new[] { new CapturedInput(ui.PainBoxEnabledToggleHandle.Id, new BoolValue(true)) });
        Check(Math.Abs(session.Entities.First(e => e.Id == painBox.Id).Intensity - origPbIntensity) < 1e-4, "PainBox On did not restore intensity");

        var audioEm = session.Entities.First(e => e.Kind == SandboxEntityKind.Emitter && e.Channel == Channel.Audio);
        InvokeCmd(ui, "cmd.hierarchy.select_entity", items: new[] { audioEm.Id });
        await Frames(1);
        double origEmIntensity = session.Entities.First(e => e.Id == audioEm.Id).Intensity;
        InvokeCmd(ui, "cmd.inspector.emitter_silenced", captures: new[] { new CapturedInput(ui.EmitterSilencedToggleHandle.Id, new BoolValue(true)) });
        Check(Math.Abs(session.Entities.First(e => e.Id == audioEm.Id).Intensity) < 1e-6, "Emitter Silenced did not zero intensity");
        InvokeCmd(ui, "cmd.inspector.emitter_silenced", captures: new[] { new CapturedInput(ui.EmitterSilencedToggleHandle.Id, new BoolValue(false)) });
        Check(Math.Abs(session.Entities.First(e => e.Id == audioEm.Id).Intensity - origEmIntensity) < 1e-4, "Emitter un-silence did not restore intensity");

        InvokeCmd(ui, "cmd.hierarchy.select_entity", items: new[] { "fella-1" });
        await Frames(1);
        InvokeCmd(ui, "cmd.inspector.brain", captures: new[]
        {
            new CapturedInput(ui.BrainSelectHandle.Id, new ChoiceValue(((int)FellaBrainKind.Passive).ToString()))
        });
        Check(session.GetFellaState("fella-1")!.Value.Brain == FellaBrainKind.Passive, "Brain switch to Passive failed");
        InvokeCmd(ui, "cmd.inspector.release_restraints");
        Check(!session.GetFellaState("fella-1")!.Value.Restrained, "Release Restraints failed");

        // 7. Dup / Del via Hierarchy
        InvokeCmd(ui, "cmd.hierarchy.select_entity", items: new[] { crate.Id });
        int entBeforeDup = session.Entities.Count;
        InvokeCmd(ui, "cmd.hierarchy.dup");
        await Frames(1);
        Check(session.Entities.Count == entBeforeDup + 1, "Dup command did not duplicate entity");
        InvokeCmd(ui, "cmd.hierarchy.del");
        await Frames(1);
        Check(session.Entities.Count == entBeforeDup, "Del command did not delete duplicated entity");

        // 8. Reset to clean PainBoxChamber + controlled props for viewport tool & .cc tests
        _editor.LoadPreset("preset:pain-box-chamber");
        await Frames(3);

        string propAId = session.SpawnProp(SandboxPropShape.Box, (-0.75f, 0.25f, 0.35f), (0.22f, 0.22f, 0.22f), density: 200f, name: "Crate A");
        string propBId = session.SpawnProp(SandboxPropShape.Box, (0.75f, 0.25f, 0.35f), (0.20f, 0.20f, 0.20f), density: 80f, name: "Crate B");
        _editor.Camera.Focus(new Vector3(0f, 0.65f, 0.25f), 3.2f);
        _editor.SelectEntity("fella-1");
        await Frames(3);

        // 9. Tool 1: Select/Move Fella in Edit mode + verify viewport-to-dock drag release is NOT swallowed by Thing!
        InvokeCmd(ui, "cmd.tool.select");
        var fellaScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf("fella-1", SeatedPuppet.Plan.PartIndex("Torso"))!.Value.Origin);
        PushClickDragRelease(fellaScreen, fellaScreen + new Vector2(45f, 0f));
        await Frames(2);
        var movedFellaDef = session.ExportScene().Entities.First(e => e.Id == "fella-1");
        Check(MathF.Abs(movedFellaDef.X) > 0.02f && MathF.Abs(movedFellaDef.Y) < 1e-3f,
            $"Select/Move Fella drag failed or drifted Y: ({movedFellaDef.X}, {movedFellaDef.Y}, {movedFellaDef.Z})");

        // Viewport-to-dock drag release check: start drag on Crate A in viewport hole, drag into left dock (40, 360), release over dock!
        var crateAScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf(propAId)!.Value.Origin);
        bool downHandled = ui.HandleInputEvent(new InputEventMouseButton
        {
            ButtonIndex = MouseButton.Left,
            Pressed = true,
            Position = crateAScreen,
            GlobalPosition = crateAScreen,
            ButtonMask = MouseButtonMask.Left,
        });
        Check(!downHandled, "PointerDown in viewport hole must return false");
        GetViewport().PushInput(new InputEventMouseButton
        {
            ButtonIndex = MouseButton.Left,
            Pressed = true,
            Position = crateAScreen,
            GlobalPosition = crateAScreen,
            ButtonMask = MouseButtonMask.Left,
        }, inLocalCoords: true);
        Check(_editor.HasActiveViewportDrag, "HasActiveViewportDrag should be true after viewport drag start");

        var dockReleasePos = new Vector2(40f, 360f);
        bool moveOverDockHandled = ui.HandleInputEvent(new InputEventMouseMotion
        {
            Position = dockReleasePos,
            GlobalPosition = dockReleasePos,
            ButtonMask = MouseButtonMask.Left,
        });
        Check(!moveOverDockHandled, "PointerMove over dock during active viewport drag must return false");

        bool releaseOverDockHandled = ui.HandleInputEvent(new InputEventMouseButton
        {
            ButtonIndex = MouseButton.Left,
            Pressed = false,
            Position = dockReleasePos,
            GlobalPosition = dockReleasePos,
        });
        Check(!releaseOverDockHandled, "PointerUp over dock from viewport drag must return false (never swallowed)");
        GetViewport().PushInput(new InputEventMouseButton
        {
            ButtonIndex = MouseButton.Left,
            Pressed = false,
            Position = dockReleasePos,
            GlobalPosition = dockReleasePos,
        }, inLocalCoords: true);
        Check(!_editor.HasActiveViewportDrag, "HasActiveViewportDrag must clear after release over dock");

        _editor.SetEntityTransform("fella-1", Vector3.Zero);
        _editor.SetEntityTransform(propAId, new Vector3(-0.75f, 0.25f, 0.35f));
        await Frames(2);

        // 10. TimeScale (12/30/60/120), Play, Pause, Step, Reset
        InvokeCmd(ui, "cmd.timescale.0_1");
        Check(Engine.PhysicsTicksPerSecond == 12, $"expected 12 Hz at 0.1x, got {Engine.PhysicsTicksPerSecond}");
        InvokeCmd(ui, "cmd.timescale.0_25");
        Check(Engine.PhysicsTicksPerSecond == 30, $"expected 30 Hz at 0.25x, got {Engine.PhysicsTicksPerSecond}");
        InvokeCmd(ui, "cmd.timescale.0_5");
        Check(Engine.PhysicsTicksPerSecond == 60, $"expected 60 Hz at 0.5x, got {Engine.PhysicsTicksPerSecond}");
        InvokeCmd(ui, "cmd.timescale.1_0");
        Check(Engine.PhysicsTicksPerSecond == 120, $"expected 120 Hz at 1.0x, got {Engine.PhysicsTicksPerSecond}");

        Engine.PhysicsTicksPerSecond = 600;
        InvokeCmd(ui, "cmd.transport.play_pause");
        Check(session.Mode == SandboxMode.Play, "Play command did not enter Play mode");
        await PhysicsFrames(8);
        Check(session.TickIndex > 0, "Play mode did not advance ticks");
        CheckThingHealthy("during Play");

        InvokeCmd(ui, "cmd.transport.play_pause");
        Check(session.Mode == SandboxMode.Pause, "Pause command did not enter Pause mode");
        long pausedTick = session.TickIndex;
        await PhysicsFrames(3);
        Check(session.TickIndex == pausedTick, "Paused session kept ticking");
        InvokeCmd(ui, "cmd.transport.step");
        Check(session.TickIndex == pausedTick + 1, $"Step did not advance 1 tick ({pausedTick} -> {session.TickIndex})");

        // 11. Tool 2 (Grab) & Tool 3 (Poke) in Play
        InvokeCmd(ui, "cmd.transport.play_pause");
        await PhysicsFrames(4);
        InvokeCmd(ui, "cmd.tool.grab");
        var propAPos0 = _editor.Bodies.EntityPoseOf(propAId)!.Value.Origin;
        var propAScreen = _editor.Camera.UnprojectPosition(propAPos0);
        PushMouse(MouseButton.Left, true, propAScreen);
        PushMotion(propAScreen + new Vector2(0f, -90f), MouseButtonMask.Left);
        await PhysicsFrames(18);
        PushMouse(MouseButton.Left, false, propAScreen + new Vector2(0f, -90f));
        var propAPos1 = _editor.Bodies.EntityPoseOf(propAId)!.Value.Origin;
        Check(propAPos1.Y > propAPos0.Y + 0.1f, $"Grab did not lift Crate A ({propAPos0.Y:0.00} -> {propAPos1.Y:0.00})");

        InvokeCmd(ui, "cmd.tool.poke");
        var propBPos0 = _editor.Bodies.EntityPoseOf(propBId)!.Value.Origin;
        var propBScreen = _editor.Camera.UnprojectPosition(propBPos0);
        PushClick(propBScreen);
        await PhysicsFrames(12);
        var propBPos1 = _editor.Bodies.EntityPoseOf(propBId)!.Value.Origin;
        Check(propBPos0.DistanceTo(propBPos1) > 0.05f, $"Poke did not displace Crate B ({propBPos0} -> {propBPos1})");

        // 12. Tool 4 (Knife): stab + jitter dedup, BloodRenderer drops/patches, skin stain, multi-Fella isolation, sweep/overhang/reentry/dock-release
        InvokeCmd(ui, "cmd.tool.knife");
        int torsoPart = SeatedPuppet.Plan.PartIndex("Torso");
        var torsoScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf("fella-1", torsoPart)!.Value.Origin);
        int woundsBeforeStab = session.GetFellaState("fella-1")!.Value.Wounds;
        PushMouse(MouseButton.Left, true, torsoScreen);
        PushMotion(torsoScreen + new Vector2(3f, 0f), MouseButtonMask.Left);
        PushMouse(MouseButton.Left, false, torsoScreen + new Vector2(3f, 0f));
        await PhysicsFrames(60);
        var woundedState = session.GetFellaState("fella-1")!.Value;
        Check(woundedState.Wounds == woundsBeforeStab + 1,
            $"Knife stab + 3px jitter expected Wounds delta=1 ({woundsBeforeStab} -> {woundedState.Wounds})");
        Check(_editor.Blood.DropCount > 0 || _editor.Blood.PatchCount > 0,
            $"Knife cut did not emit visible blood (drops={_editor.Blood.DropCount}, patches={_editor.Blood.PatchCount})");
        Check(_editor.Bodies.SkinOf("fella-1")!.StainedVertexCount() > 0, "Knife cut did not stain fella-1 FellaSkin");
        foreach (var patch in _editor.Blood.Patches)
            Check(patch.Origin.Y < 0.6f, $"Blood patch floated on elevated Fella part at y={patch.Origin.Y:0.000}");
        string fella2Id = session.SpawnFella((-0.55f, 0f, -0.4f), FellaBrainKind.Passive, restrained: true);
        await Frames(2);
        Check(_editor.Bodies.SkinOf(fella2Id)!.StainedVertexCount() == 0 && _editor.Bodies.SkinOf(fella2Id)!.MaxStain() == 0f,
            $"Cutting fella-1 stained fella-2 (count={_editor.Bodies.SkinOf(fella2Id)!.StainedVertexCount()}, max={_editor.Bodies.SkinOf(fella2Id)!.MaxStain():0.000})");
        session.RemoveEntity(fella2Id);
        await Frames(1);

        int headPart = SeatedPuppet.Plan.PartIndex("Head");
        int pelvisPart = SeatedPuppet.Plan.PartIndex("Pelvis");
        var headScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf("fella-1", headPart)!.Value.Origin);
        var pelvisScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf("fella-1", pelvisPart)!.Value.Origin);
        var airStart = new Vector2(headScreen.X - 160f, headScreen.Y - 40f);
        int woundsBeforeSweep = session.GetFellaState("fella-1")!.Value.Wounds;
        PushMouse(MouseButton.Left, true, airStart);
        PushMotion(headScreen, MouseButtonMask.Left);
        PushMotion(torsoScreen, MouseButtonMask.Left);
        PushMotion(pelvisScreen, MouseButtonMask.Left);
        PushMouse(MouseButton.Left, false, pelvisScreen);
        await Frames(1);
        int woundsAfterSweep = session.GetFellaState("fella-1")!.Value.Wounds;
        Check(woundsAfterSweep >= woundsBeforeSweep + 2,
            $"Air-start knife sweep across Head/Torso/Pelvis expected >= 2 cuts ({woundsBeforeSweep} -> {woundsAfterSweep})");

        // Reset so fella-1 has fresh physiology capacity for overhang + air-reentry tests;
        // verify PickForKnife sees fresh deformed bounds immediately after Reset before _Process runs.
        InvokeCmd(ui, "cmd.transport.reset");
        var immediateTorsoScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf("fella-1", torsoPart)!.Value.Origin);
        var immediatePick = _editor.PickForKnife(immediateTorsoScreen);
        Check(immediatePick.Hit && !immediatePick.IsGround && immediatePick.EntityId == "fella-1",
            $"PickForKnife immediately after Reset before _Process missed fella-1 (hit={immediatePick.Hit}, entity={immediatePick.EntityId})");
        await Frames(2);
        InvokeCmd(ui, "cmd.transport.play_pause");
        await PhysicsFrames(2);
        torsoScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf("fella-1", torsoPart)!.Value.Origin);

        Vector2? overhangPt = null;
        for (int dy = -140; dy <= 140 && !overhangPt.HasValue; dy += 3)
        {
            for (int dx = -120; dx <= 120; dx += 3)
            {
                var probe = torsoScreen + new Vector2(dx, dy);
                if (probe.X < 240f || probe.X > 1000f || probe.Y < 80f || probe.Y > 600f) continue;
                var phys = _editor.PickAt(probe, includeMarkers: false);
                var knife = _editor.PickForKnife(probe);
                if ((!phys.Hit || phys.IsGround || phys.EntityId != "fella-1") &&
                    knife.Hit && !knife.IsGround && knife.EntityId == "fella-1" && knife.PartIndex >= 0)
                {
                    overhangPt = probe;
                    break;
                }
            }
        }
        Check(overhangPt.HasValue, "Could not locate a FellaSkin overhang point outside collider capsules");
        if (overhangPt.HasValue)
        {
            int woundsBeforeOverhang = session.GetFellaState("fella-1")!.Value.Wounds;
            PushClick(overhangPt.Value);
            await Frames(1);
            int woundsAfterOverhang = session.GetFellaState("fella-1")!.Value.Wounds;
            Check(woundsAfterOverhang == woundsBeforeOverhang + 1,
                $"Skin-overhang knife click expected Wounds delta=1 ({woundsBeforeOverhang} -> {woundsAfterOverhang})");
        }

        var airReentryPt = new Vector2(torsoScreen.X + 180f, torsoScreen.Y);
        int woundsBeforeSaw = session.GetFellaState("fella-1")!.Value.Wounds;
        PushMouse(MouseButton.Left, true, torsoScreen);
        PushMotion(airReentryPt, MouseButtonMask.Left);
        PushMotion(torsoScreen, MouseButtonMask.Left);
        PushMouse(MouseButton.Left, false, torsoScreen);
        await Frames(1);
        int woundsAfterSaw = session.GetFellaState("fella-1")!.Value.Wounds;
        Check(woundsAfterSaw >= woundsBeforeSaw + 2,
            $"Air-reentry knife saw on Torso expected >= 2 cuts ({woundsBeforeSaw} -> {woundsAfterSaw})");

        PushMouse(MouseButton.Left, true, torsoScreen);
        Check(_editor.HasActiveViewportDrag, "HasActiveViewportDrag should be true during Knife drag");
        var knifeDockReleasePos = new Vector2(40f, 360f);
        bool knifeMoveOverDockHandled = ui.HandleInputEvent(new InputEventMouseMotion
        {
            Position = knifeDockReleasePos,
            GlobalPosition = knifeDockReleasePos,
            ButtonMask = MouseButtonMask.Left,
        });
        Check(!knifeMoveOverDockHandled, "PointerMove over dock during active Knife drag must return false");
        bool knifeReleaseOverDockHandled = ui.HandleInputEvent(new InputEventMouseButton
        {
            ButtonIndex = MouseButton.Left,
            Pressed = false,
            Position = knifeDockReleasePos,
            GlobalPosition = knifeDockReleasePos,
        });
        Check(!knifeReleaseOverDockHandled, "PointerUp over dock from Knife drag must return false (never swallowed)");
        GetViewport().PushInput(new InputEventMouseButton
        {
            ButtonIndex = MouseButton.Left,
            Pressed = false,
            Position = knifeDockReleasePos,
            GlobalPosition = knifeDockReleasePos,
        }, inLocalCoords: true);
        Check(!_editor.HasActiveViewportDrag, "HasActiveViewportDrag must clear after Knife release over dock");

        // Prop occlusion in PickForKnife: a nearer prop between camera and fella-1 Torso must occlude the skin hit
        var camPos = _editor.Camera.GlobalPosition;
        var fellaTorsoPos = _editor.Bodies.EntityPoseOf("fella-1", torsoPart)!.Value.Origin;
        var occPos = fellaTorsoPos.Lerp(camPos, 0.45f);
        string occPropId = session.SpawnProp(SandboxPropShape.Box, (occPos.X, occPos.Y, occPos.Z), (0.20f, 0.20f, 0.20f), density: 400f, frozen: true, name: "Knife Occluder");
        var occPick = _editor.PickForKnife(_editor.Camera.UnprojectPosition(fellaTorsoPos));
        Check(occPick.Hit && !occPick.IsGround && occPick.EntityId == occPropId,
            $"PickForKnife did not occlude behind prop {occPropId} (hit={occPick.Hit}, entity={occPick.EntityId})");
        session.RemoveEntity(occPropId);
        await Frames(1);

        // 13. Tool 5 (Weld): two-click CreateJoint + marker + Break/Remove
        InvokeCmd(ui, "cmd.tool.weld");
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
            InvokeCmd(ui, "cmd.inspector.remove_joint");
            await Frames(1);
            Check(session.Joints.Count == 0 && _editor.Markers.JointMarkerCount == 0, "Remove Joint command did not remove joint + marker");
        }

        // Re-create joint so CultCache .cc Save/Load tests joints too, then Reset
        PushClick(pAScreen);
        PushClick(pBScreen);
        await Frames(1);
        InvokeCmd(ui, "cmd.transport.reset");
        await Frames(2);
        Check(session.TickIndex == 0 && session.Mode == SandboxMode.Edit, "Reset did not restore Edit tick 0");
        Check(session.GetFellaState("fella-1")!.Value.Wounds == 0, "Reset did not clear Wounds");
        Check(_editor.Bodies.SkinOf("fella-1")!.StainedVertexCount() == 0 && _editor.Bodies.SkinOf("fella-1")!.MaxStain() == 0f,
            $"Reset did not clear FellaSkin stains (count={_editor.Bodies.SkinOf("fella-1")!.StainedVertexCount()}, max={_editor.Bodies.SkinOf("fella-1")!.MaxStain():0.000})");
        Check(_editor.Blood.PatchCount == 0 && _editor.Blood.ExcludedWetCount == 0,
            $"Reset left blood patches (patches={_editor.Blood.PatchCount}, excluded={_editor.Blood.ExcludedWetCount})");

        // 14. CultCache .cc Save -> Switch preset -> Load -> Delete round-trip (zero .json)
        InvokeCmd(ui, "cmd.scene.save", captures: new[] { new CapturedInput(ui.SceneNameInputHandle.Id, new TextValue("Arena Smoke")) });
        await Frames(1);
        Check(File.Exists(_storePath), $".cc store file missing at {_storePath}");
        Check(!Directory.EnumerateFiles(_tempDir, "*.json", SearchOption.AllDirectories).Any(), "JSON files must not exist in .cc store directory");
        Check(ui.CurrentState.SavedScenes.Length == 1, $"expected 1 saved scene in SavedScenes, got {ui.CurrentState.SavedScenes.Length}");

        InvokeCmd(ui, "cmd.scene.preset", captures: new[] { new CapturedInput(ui.PresetSelectHandle.Id, new ChoiceValue("preset:empty-floor")) });
        await Frames(2);
        Check(session.Entities.Count == 0, $"Empty Floor preset should have 0 entities, got {session.Entities.Count}");

        string savedKey = ui.CurrentState.SavedScenes[0].Key;
        InvokeCmd(ui, "cmd.scene.load", items: new[] { savedKey });
        await Frames(2);
        Check(session.Entities.Count == 4, $"Loaded Arena Smoke should have 4 entities, got {session.Entities.Count}");
        Check(session.ExportScene().Name == "Arena Smoke", $"Loaded scene name mismatch: {session.ExportScene().Name}");

        InvokeCmd(ui, "cmd.scene.delete", items: new[] { savedKey });
        await Frames(1);
        Check(ui.CurrentState.SavedScenes.Length == 0, $"expected 0 saved scenes after Delete, got {ui.CurrentState.SavedScenes.Length}");

        // Restore default 120 Hz before exit
        // 15. P1 Sandbox Feel & Controls: RMB orbit, Shift+RMB pan, WASD/QE, Wheel grab depth, 50 kg Crate Grab, 3x Poke, welded pair + JointOrigin marker, free Fella upright
        {
            var camBasis0 = _editor.Camera.Basis;
            var holePt = new Vector2(640f, 360f);
            PushMouse(MouseButton.Right, true, holePt);
            PushMotion(holePt + new Vector2(60f, 20f), MouseButtonMask.Right, relative: new Vector2(60f, 20f));
            PushMouse(MouseButton.Right, false, holePt + new Vector2(60f, 20f));
            await Frames(1);
            Check(!_editor.Camera.Basis.IsEqualApprox(camBasis0), "RMB drag did not orbit editor camera");

            var camBasis1 = _editor.Camera.Basis;
            var camCentre1 = _editor.Camera.ViewCentre;
            PushMouse(MouseButton.Right, true, holePt, shift: true);
            PushMotion(holePt + new Vector2(50f, -25f), MouseButtonMask.Right, relative: new Vector2(50f, -25f), shift: true);
            PushMouse(MouseButton.Right, false, holePt + new Vector2(50f, -25f), shift: true);
            await Frames(1);
            Check(_editor.Camera.Basis.IsEqualApprox(camBasis1), "Shift+RMB pan changed camera orientation");
            Check(_editor.Camera.ViewCentre.DistanceTo(camCentre1) > 0.05f, "Shift+RMB drag did not pan editor camera");

            var camCentreW0 = _editor.Camera.ViewCentre;
            Input.ParseInputEvent(new InputEventKey { Keycode = Key.W, Pressed = true });
            Input.FlushBufferedEvents();
            await Frames(3);
            Input.ParseInputEvent(new InputEventKey { Keycode = Key.W, Pressed = false });
            Input.FlushBufferedEvents();
            var camCentreW1 = _editor.Camera.ViewCentre;
            Check(camCentreW1.DistanceTo(camCentreW0) > 0.02f, $"W key did not move camera ViewCentre ({camCentreW0} -> {camCentreW1})");

            Input.ParseInputEvent(new InputEventKey { Keycode = Key.E, Pressed = true });
            Input.FlushBufferedEvents();
            await Frames(3);
            Input.ParseInputEvent(new InputEventKey { Keycode = Key.E, Pressed = false });
            Input.FlushBufferedEvents();
            Check(_editor.Camera.ViewCentre.Y > camCentreW1.Y + 0.02f, "E key did not elevate camera ViewCentre");

            // Fresh Empty Floor with two Asset Browser 50 kg Crates
            InvokeCmd(ui, "cmd.scene.preset", captures: new[] { new CapturedInput(ui.PresetSelectHandle.Id, new ChoiceValue("preset:empty-floor")) });
            await Frames(2);
            InvokeCmd(ui, "cmd.spawn.crate");
            string crate1 = _editor.SelectedEntityId!;
            _editor.SetEntityTransform(crate1, new Vector3(-0.6f, 0.30f, 0f));
            InvokeCmd(ui, "cmd.spawn.crate");
            string crate2 = _editor.SelectedEntityId!;
            _editor.SetEntityTransform(crate2, new Vector3(0.05f, 0.30f, 0f));
            _editor.Camera.Focus(new Vector3(-0.25f, 0.55f, 0f), 3.0f);
            await Frames(2);

            // Default 50 kg Crate Grab lift + Wheel depth without Camera.Distance zoom
            Engine.PhysicsTicksPerSecond = 600;
            InvokeCmd(ui, "cmd.transport.play_pause");
            InvokeCmd(ui, "cmd.tool.grab");
            var c1Pos0 = _editor.Bodies.EntityPoseOf(crate1)!.Value.Origin;
            var c1Screen0 = _editor.Camera.UnprojectPosition(c1Pos0);
            PushMouse(MouseButton.Left, true, c1Screen0);
            PushMotion(c1Screen0 + new Vector2(0f, -100f), MouseButtonMask.Left);
            await PhysicsFrames(25);
            var c1PosLifted = _editor.Bodies.EntityPoseOf(crate1)!.Value.Origin;
            Check(c1PosLifted.Y > c1Pos0.Y + 0.20f, $"default 50 kg Crate Grab did not lift ({c1Pos0.Y:0.00} -> {c1PosLifted.Y:0.00})");

            float camDist0 = _editor.Camera.Distance;
            var camFwd = -_editor.Camera.GlobalTransform.Basis.Z;
            float depth0 = (c1PosLifted - _editor.Camera.GlobalTransform.Origin).Dot(camFwd);
            PushMouse(MouseButton.WheelUp, true, c1Screen0 + new Vector2(0f, -100f), factor: 3f);
            await PhysicsFrames(20);
            var c1PosDepth = _editor.Bodies.EntityPoseOf(crate1)!.Value.Origin;
            float depth1 = (c1PosDepth - _editor.Camera.GlobalTransform.Origin).Dot(camFwd);
            Check(MathF.Abs(_editor.Camera.Distance - camDist0) < 1e-4f, $"Wheel during Grab changed Camera.Distance ({camDist0:0.00} -> {_editor.Camera.Distance:0.00})");
            Check(depth1 > depth0 + 0.10f, $"WheelUp during Grab did not push target deeper ({depth0:0.00} -> {depth1:0.00})");
            PushMouse(MouseButton.Left, false, c1Screen0 + new Vector2(0f, -100f));

            // 3 consecutive Poke clicks each displace Crate strictly further
            InvokeCmd(ui, "cmd.transport.reset");
            await Frames(2);
            InvokeCmd(ui, "cmd.transport.play_pause");
            InvokeCmd(ui, "cmd.tool.poke");
            var pokeStart = _editor.Bodies.EntityPoseOf(crate2)!.Value.Origin;
            float prevDisp = 0f;
            for (int k = 0; k < 3; k++)
            {
                var curPos = _editor.Bodies.EntityPoseOf(crate2)!.Value.Origin;
                var curScreen = _editor.Camera.UnprojectPosition(curPos);
                PushClick(curScreen);
                await PhysicsFrames(12);
                var afterPos = _editor.Bodies.EntityPoseOf(crate2)!.Value.Origin;
                float disp = afterPos.DistanceTo(pokeStart);
                Check(disp > prevDisp + 0.05f, $"Poke {k + 1} did not strictly increase Crate displacement ({prevDisp:0.000} -> {disp:0.000})");
                prevDisp = disp;
            }

            // Two welded 50 kg Crates lift together + moving JointOrigin marker
            InvokeCmd(ui, "cmd.transport.reset");
            await Frames(2);
            InvokeCmd(ui, "cmd.tool.weld");
            var wA = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf(crate1)!.Value.Origin);
            var wB = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf(crate2)!.Value.Origin);
            PushClick(wA);
            PushClick(wB);
            await Frames(2);
            Check(session.Joints.Count == 1 && _editor.StatusMessage.Contains("Welded"),
                $"expected entity weld status, got '{_editor.StatusMessage}'");
            string weldJid = session.Joints[0].Id;
            var jo0 = session.JointOrigin(weldJid)!.Value;
            var anchorNode = _editor.Markers.GetNode<MeshInstance3D>($"JointAnchor_{weldJid}");
            var anchorPos0 = anchorNode.Position;

            InvokeCmd(ui, "cmd.transport.play_pause");
            InvokeCmd(ui, "cmd.tool.grab");
            var g0A = _editor.Bodies.EntityPoseOf(crate1)!.Value.Origin;
            var g0B = _editor.Bodies.EntityPoseOf(crate2)!.Value.Origin;
            float gap0 = g0A.DistanceTo(g0B);
            var gScreen = _editor.Camera.UnprojectPosition(g0A);
            PushMouse(MouseButton.Left, true, gScreen);
            PushMotion(gScreen + new Vector2(0f, -110f), MouseButtonMask.Left);
            await PhysicsFrames(30);
            var g1A = _editor.Bodies.EntityPoseOf(crate1)!.Value.Origin;
            var g1B = _editor.Bodies.EntityPoseOf(crate2)!.Value.Origin;
            var jo1 = session.JointOrigin(weldJid)!.Value;
            Check(g1A.Y > g0A.Y + 0.20f && g1B.Y > g0B.Y + 0.20f,
                $"welded crates did not lift together (A={g1A.Y:0.00}, B={g1B.Y:0.00})");
            Check(MathF.Abs(g1A.DistanceTo(g1B) - gap0) < 0.05f, "welded crates separated under grab");
            Check(jo1.Y > jo0.Y + 0.20f && anchorNode.Position.Y > anchorPos0.Y + 0.20f,
                $"JointOrigin / marker did not move with welded pair ({jo0.Y:0.00} -> {jo1.Y:0.00}, marker {anchorPos0.Y:0.00} -> {anchorNode.Position.Y:0.00})");
            PushMouse(MouseButton.Left, false, gScreen + new Vector2(0f, -110f));

            // Spawned free Fella stays upright in Play
            InvokeCmd(ui, "cmd.scene.preset", captures: new[] { new CapturedInput(ui.PresetSelectHandle.Id, new ChoiceValue("preset:empty-floor")) });
            await Frames(2);
            InvokeCmd(ui, "cmd.spawn.fella");
            string freeFellaId = _editor.SelectedEntityId!;
            InvokeCmd(ui, "cmd.transport.play_pause");
            await PhysicsFrames(180);
            var freeFellaSt = session.GetFellaState(freeFellaId)!.Value;
            Check(freeFellaSt.Pelvis.Y > 0.90f && freeFellaSt.Head.Y > 1.50f,
                $"spawned free Fella did not stay upright in Play (Pelvis.Y={freeFellaSt.Pelvis.Y:0.00}, Head.Y={freeFellaSt.Head.Y:0.00})");

            // Intact limb raise must not stretch genus-4 webbing triangles (< 0.30 m)
            int palmLIntact = SeatedPuppet.Plan.PartIndex("Palm", Lodur.Side.Left);
            var intactPalmPos = _editor.Bodies.EntityPoseOf(freeFellaId, palmLIntact)!.Value.Origin;
            session.BeginGrab(freeFellaId, palmLIntact, new BodyPoint(intactPalmPos.X, intactPalmPos.Y, intactPalmPos.Z));
            session.MoveGrab(new BodyPoint(intactPalmPos.X + 0.65f, intactPalmPos.Y + 0.95f, intactPalmPos.Z));
            await PhysicsFrames(20);
            await Frames(1);
            var intactSkin = _editor.Bodies.SkinOf(freeFellaId)!;
            Check(intactSkin.MaxTriangleEdgeLength() < 0.30f,
                $"intact arm raise stretched FellaSkin triangle ({intactSkin.MaxTriangleEdgeLength():0.000} m >= 0.30 m)");
            session.EndGrab();
            await PhysicsFrames(10);

            // Sever Elbow.Left with 3 Knife cuts -> FellaSkin ring splits (> 1 cm), Reset restores intact ring (< 195 um)
            int lowerArmL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
            var armPose = _editor.Bodies.EntityPoseOf(freeFellaId, lowerArmL)!.Value.Origin;
            var armHit = session.Raycast(new BodyPoint(armPose.X + 0.5f, armPose.Y, armPose.Z), new BodyPoint(-1f, 0f, 0f));
            Check(armHit is { PartIndex: var armPi } && armPi == lowerArmL, "raycast missed LowerArm.Left for sever smoke");
            if (armHit is { } hit)
            {
                for (int c = 0; c < 3; c++)
                    Check(session.Wound(freeFellaId, lowerArmL, hit.Point, hit.Normal, WoundTool.Knife), $"sever smoke knife {c} refused");
            }
            await PhysicsFrames(45);
            await Frames(2);
            var severSkin = _editor.Bodies.SkinOf(freeFellaId)!;
            Check(session.SeveredJointMask(freeFellaId) != 0u, "sever smoke did not sever Elbow.Left");
            Check(severSkin.BridgedVertexCount() == 0, $"severed Elbow.Left left {severSkin.BridgedVertexCount()} bridged vertices");
            Check(severSkin.RingGap() > 0.01f, $"severed FellaSkin ring did not split (RingGap={severSkin.RingGap():0.0000} m)");

            InvokeCmd(ui, "cmd.transport.reset");
            await Frames(2);
            Check(session.SeveredJointMask(freeFellaId) == 0u, "Reset did not clear SeveredJointMask");
            var resetSkin = _editor.Bodies.SkinOf(freeFellaId)!;
            Check(resetSkin.RingGap() * 1e6 < 195.0, $"Reset left stale split FellaSkin ring (RingGap={resetSkin.RingGap() * 1e6:F1} um)");

            // Sever Wrist.Left via 3x Knife on Palm.Left + pull hand away -> 0 bridged vertices and no stretched bridge triangles
            int palmL = SeatedPuppet.Plan.PartIndex("Palm", Lodur.Side.Left);
            int wristL = SeatedPuppet.Plan.JointIndex("Wrist", Lodur.Side.Left);
            var palmPos = _editor.Bodies.EntityPoseOf(freeFellaId, palmL)!.Value.Origin;
            var palmHit = session.Raycast(new BodyPoint(palmPos.X + 0.5f, palmPos.Y, palmPos.Z), new BodyPoint(-1f, 0f, 0f));
            Check(palmHit is { PartIndex: var palmPi } && palmPi == palmL, "raycast missed Palm.Left for wrist sever smoke");
            if (palmHit is { } phit)
            {
                for (int c = 0; c < 3; c++)
                    Check(session.Wound(freeFellaId, palmL, phit.Point, phit.Normal, WoundTool.Knife), $"wrist sever knife {c} refused");
            }
            InvokeCmd(ui, "cmd.transport.play_pause");
            await PhysicsFrames(20);
            session.BeginGrab(freeFellaId, palmL, new BodyPoint(palmPos.X, palmPos.Y, palmPos.Z));
            session.MoveGrab(new BodyPoint(palmPos.X + 1.5f, palmPos.Y, palmPos.Z));
            await PhysicsFrames(30);
            session.EndGrab();
            await Frames(2);
            var wristSkin = _editor.Bodies.SkinOf(freeFellaId)!;
            Check((session.SeveredJointMask(freeFellaId) & (1u << wristL)) != 0u, "wrist sever smoke did not sever Wrist.Left");
            Check(wristSkin.BridgedVertexCount() == 0, $"severed Wrist.Left left {wristSkin.BridgedVertexCount()} bridged vertices");
            Check(wristSkin.MaxTriangleEdgeLength() < 0.60f, $"severed Wrist.Left stretched a bridge triangle ({wristSkin.MaxTriangleEdgeLength():0.00} m)");
            Check(wristSkin.RingGap() > 0.01f, $"severed Wrist.Left FellaSkin ring did not split (RingGap={wristSkin.RingGap():0.0000} m)");

            InvokeCmd(ui, "cmd.transport.reset");
            await Frames(2);
            Check(session.SeveredJointMask(freeFellaId) == 0u, "Reset after Wrist.Left sever did not clear SeveredJointMask");
            var resetWristSkin = _editor.Bodies.SkinOf(freeFellaId)!;
            Check(resetWristSkin.RingGap() * 1e6 < 195.0, $"Reset after Wrist.Left sever left stale ring (RingGap={resetWristSkin.RingGap() * 1e6:F1} um)");
            Check(resetWristSkin.VisibleStumpCapCount == 0, $"intact Fella has VisibleStumpCapCount={resetWristSkin.VisibleStumpCapCount}");

            // P6: Spine sever kills Fella, reveals 2 rigidly attached Spine caps matching pose * invCreation,
            // and post-mortem Neck sever + corpse skin stain + detached-arm Shoulder.Left -> Elbow.Left sever work cleanly.
            static Transform3D CreationInverseOf(int partIdx)
            {
                var def = SeatedPuppet.Plan.Parts[partIdx];
                return new Transform3D(new Basis(new Quaternion(def.Rotation.X, def.Rotation.Y, def.Rotation.Z, def.Rotation.W)),
                    new Vector3(def.Position.X, def.Position.Y, def.Position.Z)).AffineInverse();
            }
            static bool TransformsClose(Transform3D a, Transform3D b, float posTol = 2e-3f, float rotTol = 2e-3f)
            {
                if (a.Origin.DistanceTo(b.Origin) > posTol) return false;
                for (int c = 0; c < 3; c++)
                    if (a.Basis[c].DistanceTo(b.Basis[c]) > rotTol) return false;
                return true;
            }

            InvokeCmd(ui, "cmd.spawn.fella");
            string p6OtherFellaId = _editor.SelectedEntityId!;
            session.SetEntityTransform(p6OtherFellaId, (1.5f, 0f, 0f), (0f, 0f, 0f, 1f));
            await Frames(1);

            int p6PelvisPart = SeatedPuppet.Plan.PartIndex("Pelvis");
            int p6TorsoPart = SeatedPuppet.Plan.PartIndex("Torso");
            int p6HeadPart = SeatedPuppet.Plan.PartIndex("Head");
            int upperArmL = SeatedPuppet.Plan.PartIndex("UpperArm", Lodur.Side.Left);
            int spineJoint = SeatedPuppet.Plan.JointIndex("Spine");
            int neckJoint = SeatedPuppet.Plan.JointIndex("Neck");
            int shoulderJointL = SeatedPuppet.Plan.JointIndex("Shoulder", Lodur.Side.Left);
            int elbowJointL = SeatedPuppet.Plan.JointIndex("Elbow", Lodur.Side.Left);

            var torsoPos = _editor.Bodies.EntityPoseOf(freeFellaId, p6TorsoPart)!.Value.Origin;
            var torsoHit = session.Raycast(new BodyPoint(torsoPos.X, torsoPos.Y, torsoPos.Z + 0.5f), new BodyPoint(0f, 0f, -1f));
            Check(torsoHit is { PartIndex: var thp } && thp == p6TorsoPart, "raycast missed Torso for P6 Spine sever");
            if (torsoHit is { } th)
            {
                for (int c = 0; c < 5; c++)
                    Check(session.Wound(freeFellaId, p6TorsoPart, th.Point, th.Normal, WoundTool.Knife), $"Spine sever knife {c} refused");
            }
            InvokeCmd(ui, "cmd.transport.play_pause");
            await PhysicsFrames(20);
            InvokeCmd(ui, "cmd.transport.play_pause");
            await Frames(2);

            uint spineMask = session.SeveredJointMask(freeFellaId);
            var p6Skin = _editor.Bodies.SkinOf(freeFellaId)!;
            var p6OtherSkin = _editor.Bodies.SkinOf(p6OtherFellaId)!;
            Check(session.GetFellaState(freeFellaId) is { Dead: true }, "Spine sever did not kill Fella");
            Check((spineMask & (1u << spineJoint)) != 0u, "Spine sever did not set Spine joint bit");
            Check(p6Skin.VisibleStumpCapCount == 2 * System.Numerics.BitOperations.PopCount(spineMask),
                $"Spine sever VisibleStumpCapCount={p6Skin.VisibleStumpCapCount}, expected {2 * System.Numerics.BitOperations.PopCount(spineMask)}");
            Check(p6Skin.IsStumpCapVisible(spineJoint, false) && p6Skin.IsStumpCapVisible(spineJoint, true),
                "Spine parent/child stump caps not both visible");
            Check(p6OtherSkin.VisibleStumpCapCount == 0 && session.SeveredJointMask(p6OtherFellaId) == 0u,
                $"multi-Fella isolation broken on intact second Fella (caps={p6OtherSkin.VisibleStumpCapCount}, mask={session.SeveredJointMask(p6OtherFellaId)})");

            var expectedPelvisCap = _editor.Bodies.EntityPoseOf(freeFellaId, p6PelvisPart)!.Value * CreationInverseOf(p6PelvisPart);
            var expectedTorsoCap = _editor.Bodies.EntityPoseOf(freeFellaId, p6TorsoPart)!.Value * CreationInverseOf(p6TorsoPart);
            Check(p6Skin.StumpCapTransform(spineJoint, false) is { } pCap && TransformsClose(pCap, expectedPelvisCap),
                $"Pelvis Spine cap transform did not match pose * invCreation");
            Check(p6Skin.StumpCapTransform(spineJoint, true) is { } tCap && TransformsClose(tCap, expectedTorsoCap),
                $"Torso Spine cap transform did not match pose * invCreation");

            // Active-cap raycasting: ray straight into Pelvis Spine cap center hits p6PelvisPart (not empty air)
            var spineAnchor = SeatedPuppet.Plan.Joints[spineJoint].Anchor;
            var spineAnchorRest = new Vector3(spineAnchor.X, spineAnchor.Y, spineAnchor.Z);
            var pelvisCapNormalW = (expectedPelvisCap.Basis * Vector3.Up).Normalized();
            var pelvisCapRayOrigin = expectedPelvisCap * spineAnchorRest + pelvisCapNormalW * 0.015f;
            bool capHit = p6Skin.TryRaycast(pelvisCapRayOrigin, -pelvisCapNormalW, 0.04f, out int capHitPart, out _, out _, out float capHitDist);
            Check(capHit && capHitPart == p6PelvisPart && capHitDist < 0.035f,
                $"TryRaycast missed Pelvis Spine stump cap (hit={capHit}, part={capHitPart}, dist={capHitDist:F4})");

            // Post-mortem Neck cut/sever + corpse skin stain + detached arm Shoulder.Left -> Elbow.Left sever
            int stainsBeforePostMortem = p6Skin.StainedVertexCount();
            var headPoseNow = _editor.Bodies.EntityPoseOf(freeFellaId, p6HeadPart)!.Value;
            var headHitPt = headPoseNow * new Vector3(0f, -0.07f, 0.06f);
            var headHitNm = (headPoseNow.Basis * Vector3.Back).Normalized();
            for (int c = 0; c < 5; c++)
                Check(session.Wound(freeFellaId, p6HeadPart, new BodyPoint(headHitPt.X, headHitPt.Y, headHitPt.Z), new BodyPoint(headHitNm.X, headHitNm.Y, headHitNm.Z), WoundTool.Knife),
                    $"post-mortem Neck knife {c} refused");

            var upperArmPoseNow = _editor.Bodies.EntityPoseOf(freeFellaId, upperArmL)!.Value;
            var upperArmNm = (upperArmPoseNow.Basis * Vector3.Right).Normalized();
            for (int c = 0; c < 4; c++)
                Check(session.Wound(freeFellaId, upperArmL, new BodyPoint(upperArmPoseNow.Origin.X, upperArmPoseNow.Origin.Y, upperArmPoseNow.Origin.Z),
                    new BodyPoint(upperArmNm.X, upperArmNm.Y, upperArmNm.Z), WoundTool.Knife),
                    $"post-mortem UpperArm.Left knife {c} refused");

            InvokeCmd(ui, "cmd.transport.play_pause");
            await PhysicsFrames(20);
            await Frames(2);

            uint postMortemMask = session.SeveredJointMask(freeFellaId);
            Check((postMortemMask & (1u << neckJoint)) != 0u, "post-mortem Neck cuts did not sever Neck");
            Check((postMortemMask & (1u << shoulderJointL)) != 0u, "post-mortem UpperArm.Left cuts did not sever Shoulder.Left");
            Check(p6Skin.StainedVertexCount() > stainsBeforePostMortem || p6Skin.MaxStain() > 0f,
                $"post-mortem corpse cuts did not stain FellaSkin (stains {stainsBeforePostMortem} -> {p6Skin.StainedVertexCount()}, max={p6Skin.MaxStain():F3})");

            // Detached-limb LowerArm.Left sever after Shoulder.Left is already severed
            var detachedArmPoseNow = _editor.Bodies.EntityPoseOf(freeFellaId, lowerArmL)!.Value;
            var detachedArmNm = (detachedArmPoseNow.Basis * Vector3.Right).Normalized();
            for (int c = 0; c < 3; c++)
                Check(session.Wound(freeFellaId, lowerArmL, new BodyPoint(detachedArmPoseNow.Origin.X, detachedArmPoseNow.Origin.Y, detachedArmPoseNow.Origin.Z),
                    new BodyPoint(detachedArmNm.X, detachedArmNm.Y, detachedArmNm.Z), WoundTool.Knife),
                    $"detached-arm LowerArm.Left knife {c} refused");
            await PhysicsFrames(20);
            await Frames(2);

            uint detachedMask = session.SeveredJointMask(freeFellaId);
            Check((detachedMask & (1u << elbowJointL)) != 0u, "detached-arm LowerArm.Left cuts did not sever Elbow.Left");
            Check(p6Skin.VisibleStumpCapCount == 2 * System.Numerics.BitOperations.PopCount(detachedMask),
                $"detached-arm VisibleStumpCapCount={p6Skin.VisibleStumpCapCount}, expected {2 * System.Numerics.BitOperations.PopCount(detachedMask)}");

            InvokeCmd(ui, "cmd.transport.reset");
            await Frames(2);
            Check(session.SeveredJointMask(freeFellaId) == 0u, "Reset after P6 severs did not clear SeveredJointMask");
            var resetP6Skin = _editor.Bodies.SkinOf(freeFellaId)!;
            Check(resetP6Skin.VisibleStumpCapCount == 0, $"Reset after P6 severs left VisibleStumpCapCount={resetP6Skin.VisibleStumpCapCount}");
        }

        InvokeCmd(ui, "cmd.timescale.1_0");
        await CheckP4AudioAndArousalAsync(ui);
    }

    private async Task CheckP4AudioAndArousalAsync(EditorUi ui)
    {
        var session = _editor.Session;
        var audio = _editor.Audio;
        Check(audio.VoicePoolSize == 12, $"expected VoicePoolSize=12, got {audio.VoicePoolSize}");

        // 1. SoundBank procedural PCM16 verification
        foreach (var kind in Enum.GetValues<AmbientSoundKind>())
        {
            var wav = SoundBank.GetAmbient(kind);
            Check(wav.Data is { Length: > 0 }, $"SoundBank ambient {kind} has empty Data");
            Check(wav.LoopMode == AudioStreamWav.LoopModeEnum.Forward, $"SoundBank ambient {kind} is not looping");
            Check(wav.LoopEnd == wav.Data.Length / 2, $"SoundBank ambient {kind} LoopEnd={wav.LoopEnd} != {wav.Data.Length / 2}");
            Check(PeakPcm16(wav.Data) > 0, $"SoundBank ambient {kind} has zero peak");
        }
        foreach (var kind in Enum.GetValues<OneShotSoundKind>())
        {
            var wav = SoundBank.GetOneShot(kind);
            Check(wav.Data is { Length: > 0 }, $"SoundBank one-shot {kind} has empty Data");
            Check(wav.LoopMode == AudioStreamWav.LoopModeEnum.Disabled, $"SoundBank one-shot {kind} should not loop");
            Check(PeakPcm16(wav.Data) > 0, $"SoundBank one-shot {kind} has zero peak");
        }
        double painHf = HighFreqEnergyRatio(SoundBank.GetAmbient(AmbientSoundKind.PainBox).Data, SoundBank.SampleRate, 500.0);
        Check(painHf < 0.005, $"SoundBank PainBox >=500 Hz energy={painHf:P2} >= 0.5% (crackle/static regression)");
        var genericData = SoundBank.GetAmbient(AmbientSoundKind.AudioGeneric).Data;
        double genericRmsRatio = WindowMaxMedianRmsRatio(genericData, SoundBank.SampleRate, 0.1);
        double genericHf = HighFreqEnergyRatio(genericData, SoundBank.SampleRate, 1000.0);
        Check(genericRmsRatio < 1.8, $"SoundBank AudioGeneric 100ms max/median RMS={genericRmsRatio:F2} >= 1.8 (ping/transient)");
        Check(genericHf < 0.005, $"SoundBank AudioGeneric >=1 kHz energy={genericHf:P2} >= 0.5%");
        double chimeHf = HighFreqEnergyRatio(SoundBank.GetAmbient(AmbientSoundKind.InterruptChime).Data, SoundBank.SampleRate, 1000.0);
        Check(chimeHf < 0.15, $"SoundBank InterruptChime >=1 kHz energy={chimeHf:P2} >= 15% (sonar ping)");

        // 2. Office preset: printer at 5.2 s, silence kills it immediately, desk-phone at 25.2 s
        InvokeCmd(ui, "cmd.scene.preset", captures: new[] { new CapturedInput(ui.PresetSelectHandle.Id, new ChoiceValue("preset:office")) });
        await Frames(2);
        Check(audio.AmbientSlotCount == 0, $"expected 0 ambient slots in Edit mode, got {audio.AmbientSlotCount}");

        InvokeCmd(ui, "cmd.transport.play_pause");
        while (session.TickIndex < 624) session.Step();
        await PhysicsFrames(1);
        await Frames(2);
        Check(audio.IsAmbientPlaying("emitter-printer"),
            $"Office emitter-printer should be playing at 5.2 s (live={session.GetLiveIntensity("emitter-printer"):F3}, slots={audio.AmbientSlotCount}, mode={session.Mode})");

        InvokeCmd(ui, "cmd.hierarchy.select_entity", items: new[] { "emitter-printer" });
        await Frames(1);
        InvokeCmd(ui, "cmd.inspector.emitter_silenced", captures: new[] { new CapturedInput(ui.EmitterSilencedToggleHandle.Id, new BoolValue(true)) });
        await Frames(1);
        Check(!audio.IsAmbientPlaying("emitter-printer"), "Silencing emitter-printer must stop audio immediately");

        while (session.TickIndex < 3024) session.Step();
        await PhysicsFrames(1);
        await Frames(2);
        Check(audio.IsAmbientPlaying("emitter-desk-phone"),
            $"Office emitter-desk-phone should be playing at 25.2 s (live={session.GetLiveIntensity("emitter-desk-phone"):F3}, slots={audio.AmbientSlotCount}, mode={session.Mode})");

        InvokeCmd(ui, "cmd.transport.reset");
        await Frames(2);
        Check(audio.AmbientSlotCount == 0, $"Reset on Office left {audio.AmbientSlotCount} ambient slots");

        // 3. PainBox hum plays / pauses / stops / frees cleanly
        InvokeCmd(ui, "cmd.scene.preset", captures: new[] { new CapturedInput(ui.PresetSelectHandle.Id, new ChoiceValue("preset:pain-box-chamber")) });
        await Frames(2);
        InvokeCmd(ui, "cmd.transport.play_pause");
        await PhysicsFrames(20);
        Check(audio.IsAmbientPlaying("pain-box-1"), "PainBox hum should play in Play mode");

        InvokeCmd(ui, "cmd.transport.play_pause");
        await Frames(1);
        Check(audio.IsAmbientPaused && !audio.IsAmbientPlaying("pain-box-1"), "Pause mode must pause PainBox hum");

        InvokeCmd(ui, "cmd.transport.reset");
        await Frames(2);
        Check(!audio.IsAmbientPaused && audio.AmbientSlotCount == 0, "Reset after Pause did not stop/free PainBox hum");

        // 4. Empty Floor: PainBox hum + Pelvis poke vs Torso poke + one-shot pool on Poke/Knife/Weld/Impact
        InvokeCmd(ui, "cmd.scene.preset", captures: new[] { new CapturedInput(ui.PresetSelectHandle.Id, new ChoiceValue("preset:empty-floor")) });
        await Frames(2);
        InvokeCmd(ui, "cmd.spawn.pain_box");
        await Frames(1);
        string customPbId = _editor.SelectedEntityId!;
        InvokeCmd(ui, "cmd.spawn.fella");
        await Frames(1);
        string fellaId = _editor.SelectedEntityId!;
        InvokeCmd(ui, "cmd.spawn.crate");
        await Frames(1);
        string crateA = _editor.SelectedEntityId!;
        InvokeCmd(ui, "cmd.spawn.crate");
        await Frames(1);
        string crateB = _editor.SelectedEntityId!;
        session.SetEntityTransform(fellaId, (0f, 0f, 0f), (0f, 0f, 0f, 1f));
        session.SetEntityTransform(crateA, (0.65f, 1.8f, 0f), (0f, 0f, 0f, 1f));
        session.SetEntityTransform(crateB, (-0.65f, 0.25f, 0.2f), (0f, 0f, 0f, 1f));
        _editor.Camera.Focus(new Vector3(0f, 0.9f, 0f), 2.8f);
        InvokeCmd(ui, "cmd.hierarchy.select_entity", items: new[] { fellaId });
        await Frames(2);

        // Enter Play -> PainBox hum starts, Crate A drops and emits ImpactThud
        InvokeCmd(ui, "cmd.transport.play_pause");
        int shots0 = audio.OneShotPlayCount;
        await PhysicsFrames(90);
        await Frames(1);
        Check(audio.IsAmbientPlaying(customPbId), "PainBox on Empty Floor should play in Play mode");
        Check(audio.OneShotPlayCount > shots0, "Dropping crate did not trigger ImpactThud one-shot");

        // Torso poke does NOT raise Horny or Arousal
        InvokeCmd(ui, "cmd.tool.poke");
        int torso = SeatedPuppet.Plan.PartIndex("Torso");
        int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");
        var torsoScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf(fellaId, torso)!.Value.Origin);
        int shotsBeforeTorso = audio.OneShotPlayCount;
        PushClick(torsoScreen);
        Check(audio.OneShotPlayCount > shotsBeforeTorso && audio.LastOneShotKind == OneShotSoundKind.PokeTap,
            $"Torso poke did not trigger PokeTap (screen={torsoScreen}, count {shotsBeforeTorso}->{audio.OneShotPlayCount}, last={audio.LastOneShotKind})");
        await Frames(2);
        await PhysicsFrames(36);
        await Frames(2);
        var torsoSt = session.GetFellaState(fellaId)!.Value;
        Check(torsoSt.Horny == 0.0 && ui.CurrentState.HornyValue == "0.00" && torsoSt.Arousal == 0.0 && ui.CurrentState.ArousalValue == "0.00",
            $"Torso poke raised Horny/Arousal (H={torsoSt.Horny:F3}/{ui.CurrentState.HornyValue}, A={torsoSt.Arousal:F3}/{ui.CurrentState.ArousalValue})");

        // Visual lower belly poke does NOT raise Horny or Arousal (stays 0.00)
        var bellyPose = _editor.Bodies.EntityPoseOf(fellaId, pelvis)!.Value;
        var bellyScreen = _editor.Camera.UnprojectPosition(bellyPose * new Vector3(0f, 0.04f, 0.09f));
        int shotsBeforeBelly = audio.OneShotPlayCount;
        PushClick(bellyScreen);
        Check(audio.OneShotPlayCount > shotsBeforeBelly && audio.LastOneShotKind == OneShotSoundKind.PokeTap,
            $"Belly poke did not trigger PokeTap (last={audio.LastOneShotKind})");
        await Frames(2);
        await PhysicsFrames(36);
        await Frames(2);
        var bellySt = session.GetFellaState(fellaId)!.Value;
        Check(bellySt.Horny == 0.0 && ui.CurrentState.HornyValue == "0.00" && bellySt.Arousal == 0.0 && ui.CurrentState.ArousalValue == "0.00",
            $"Belly poke raised Horny/Arousal (H={bellySt.Horny:F4}/{ui.CurrentState.HornyValue}, A={bellySt.Arousal:F4}/{ui.CurrentState.ArousalValue})");

        // Skin crotch poke DOES raise Horny + updates EditorUi.CurrentState.HornyValue while keeping Arousal == 0.0
        var crotchPose = _editor.Bodies.EntityPoseOf(fellaId, pelvis)!.Value;
        var crotchScreen = _editor.Camera.UnprojectPosition(crotchPose * new Vector3(0f, -0.12f, 0.11f));
        int shotsBeforePelvis = audio.OneShotPlayCount;
        PushClick(crotchScreen);
        Check(audio.OneShotPlayCount > shotsBeforePelvis && audio.LastOneShotKind == OneShotSoundKind.PokeTap,
            $"Crotch poke did not trigger PokeTap (last={audio.LastOneShotKind})");
        await Frames(2);
        await PhysicsFrames(36);
        await Frames(2);
        var pelvisSt = session.GetFellaState(fellaId)!.Value;
        Check(pelvisSt.Horny > 0.01 && ui.CurrentState.HornyValue != "0.00" &&
              pelvisSt.Arousal == 0.0 && ui.CurrentState.ArousalValue == "0.00",
            $"Crotch poke failed Horny/Arousal split in UI (Horny={pelvisSt.Horny:F4}/{ui.CurrentState.HornyValue}, Arousal={pelvisSt.Arousal:F4}/{ui.CurrentState.ArousalValue})");

        // Knife one-shot
        InvokeCmd(ui, "cmd.tool.knife");
        torsoScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf(fellaId, torso)!.Value.Origin);
        int shotsBeforeKnife = audio.OneShotPlayCount;
        PushClick(torsoScreen);
        Check(audio.OneShotPlayCount > shotsBeforeKnife && audio.LastOneShotKind == OneShotSoundKind.KnifeSlash,
            $"Knife did not trigger KnifeSlash (last={audio.LastOneShotKind})");
        await Frames(2);

        // Weld one-shot
        InvokeCmd(ui, "cmd.tool.weld");
        torsoScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf(fellaId, torso)!.Value.Origin);
        var crateBScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf(crateB)!.Value.Origin);
        int shotsBeforeWeld = audio.OneShotPlayCount;
        PushClick(crateBScreen);
        PushClick(torsoScreen);
        Check(audio.OneShotPlayCount > shotsBeforeWeld && audio.LastOneShotKind == OneShotSoundKind.WeldClink,
            $"Weld did not trigger WeldClink (last={audio.LastOneShotKind})");
        await Frames(2);

        // Reset clears PainBox hum and leaves clean state
        InvokeCmd(ui, "cmd.transport.reset");
        await Frames(2);
        Check(audio.AmbientSlotCount == 0, $"Final Reset left {audio.AmbientSlotCount} ambient slots");
        CheckZeroGodotControls(ui);
        Check(Count(_editor, n => n is Light3D) == 0, "P4 checks left a Light3D in Editor scene");

        await CheckP8InboxPolishAsync(ui);
    }

    private async Task CheckP8InboxPolishAsync(EditorUi ui)
    {
        var session = _editor.Session;
        var audio = _editor.Audio;

        // 1. Visual emitter: 0 audio, Audio->Visual stops audio, particles + ps1_spot_* strobe aimed at Fella head, 0 Light3D
        InvokeCmd(ui, "cmd.scene.preset", captures: new[] { new CapturedInput(ui.PresetSelectHandle.Id, new ChoiceValue("preset:chamber")) });
        await Frames(2);
        var fellaId = session.Entities.First(e => e.Kind == SandboxEntityKind.Fella).Id;
        var visId = _editor.SpawnEmitterAsset(Channel.Visual)!;
        _editor.SetEntityTransform(visId, new Vector3(0f, 1.9f, 1.2f));
        _editor.SetEmitterIntensity(visId, 0.8);
        var audId = _editor.SpawnEmitterAsset(Channel.Audio)!;
        _editor.SetEntityTransform(audId, new Vector3(-1.0f, 1.4f, 0.5f));
        _editor.SetEmitterIntensity(audId, 0.5);
        await Frames(2);
        Check(_editor.Markers.HasVisualFixture(visId), "Visual emitter missing hooded directional fixture");
        Check(_editor.Markers.SpotEnergy == 0f, $"Visual emitter SpotEnergy should be 0 in Edit, got {_editor.Markers.SpotEnergy}");
        Check(_editor.Markers.VisualParticleCount(visId) == 0, "Visual emitter particles should be 0 in Edit");

        InvokeCmd(ui, "cmd.transport.play_pause");
        await PhysicsFrames(4);
        await Frames(2);
        Check(audio.IsAmbientPlaying(audId), "Audio emitter did not play in Play mode");
        Check(!audio.IsAmbientPlaying(visId), "Visual emitter spawned an ambient audio slot");
        int visSparks = _editor.Markers.VisualParticleCount(visId);
        Check(visSparks >= 14 && visSparks <= 16,
            $"Visual emitter particle count={visSparks}, expected 14..16 (intensity=0.8 with 0.1 jitter)");
        Check(_editor.Markers.SpotEnergy > 0f, $"Visual emitter SpotEnergy should be > 0 in Play, got {_editor.Markers.SpotEnergy}");
        var headPos = session.GetFellaState(fellaId)!.Value.Head;
        var expectedAim = (new Vector3(headPos.X, headPos.Y, headPos.Z) - new Vector3(0f, 1.9f, 1.2f)).Normalized();
        Check(_editor.Markers.SpotDirection.Dot(expectedAim) > 0.99f,
            $"Visual emitter SpotDirection={_editor.Markers.SpotDirection} not aimed at Fella head ({expectedAim})");
        Check(Count(_editor, n => n is Light3D) == 0, "Visual emitter added a Light3D node");

        // Audio -> Visual switch stops audio immediately and builds hooded fixture
        _editor.SetEmitterChannel(audId, Channel.Visual);
        await Frames(2);
        Check(!audio.IsAmbientPlaying(audId), "Audio->Visual switch did not stop ambient audio immediately");
        Check(_editor.Markers.HasVisualFixture(audId), "Audio->Visual switch did not build hooded visual fixture");

        // Pause zeroes strobe energy and particles
        InvokeCmd(ui, "cmd.transport.play_pause");
        await Frames(2);
        Check(_editor.Markers.SpotEnergy == 0f, $"Visual emitter SpotEnergy should be 0 when paused, got {_editor.Markers.SpotEnergy}");
        Check(_editor.Markers.VisualParticleCount(visId) == 0, "Visual emitter particles should be 0 when paused");

        // Resume Play then silence both Visual emitters
        InvokeCmd(ui, "cmd.transport.play_pause");
        await PhysicsFrames(2);
        await Frames(2);
        Check(_editor.Markers.SpotEnergy > 0f, "Visual emitter SpotEnergy did not resume on Play");
        session.SetEmitterIntensity(audId, 0.0);
        session.SetEmitterIntensity(visId, 0.05);
        await Frames(2);
        Check(_editor.Markers.SpotEnergy > 0f && _editor.Markers.SpotEnergy < 0.4f,
            $"Low Visual emitter SpotEnergy={_editor.Markers.SpotEnergy:F3} should scale below old 0.4 floor");
        int lowSparks = _editor.Markers.VisualParticleCount(visId);
        Check(lowSparks >= 1 && lowSparks < 16,
            $"Low Visual emitter particle count={lowSparks}, expected scaled count in [1, 15]");
        session.SetEmitterIntensity(visId, 0.0);
        await Frames(2);
        Check(_editor.Markers.SpotEnergy == 0f && _editor.Markers.VisualParticleCount(visId) == 0,
            "Silenced Visual emitter still driving strobe or particles");

        // 2. LMB+RMB chord pan in both arrival orders without triggering Knife cuts or Grab, and swallowing trailing release
        InvokeCmd(ui, "cmd.transport.reset");
        await Frames(2);
        InvokeCmd(ui, "cmd.tool.knife");
        int torso = SeatedPuppet.Plan.PartIndex("Torso");
        var torsoScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf(fellaId, torso)!.Value.Origin);
        var airPt = new Vector2(260f, 360f);
        int woundsBeforeChord = session.GetFellaState(fellaId)!.Value.Wounds;

        // Order 1: LMB down -> RMB down -> drag across torso -> RMB up -> LMB up
        var camPos0 = _editor.Camera.Position;
        var camBasis0 = _editor.Camera.Basis;
        PushMouse(MouseButton.Left, true, airPt, maskOverride: MouseButtonMask.Left);
        PushMouse(MouseButton.Right, true, airPt, maskOverride: MouseButtonMask.Left | MouseButtonMask.Right);
        PushMotion(torsoScreen, MouseButtonMask.Left | MouseButtonMask.Right, relative: new Vector2(45f, -25f));
        PushMouse(MouseButton.Right, false, torsoScreen, maskOverride: MouseButtonMask.Left);
        PushMotion(torsoScreen + new Vector2(10f, 0f), MouseButtonMask.Left, relative: new Vector2(10f, 0f));
        PushMouse(MouseButton.Left, false, torsoScreen + new Vector2(10f, 0f), maskOverride: 0);
        await Frames(1);
        Check(_editor.Camera.Basis.IsEqualApprox(camBasis0), "LMB-first chord pan changed camera Basis");
        Check(_editor.Camera.Position.DistanceTo(camPos0) > 0.05f, "LMB-first chord pan did not move camera");
        Check(session.GetFellaState(fellaId)!.Value.Wounds == woundsBeforeChord,
            $"LMB-first chord pan triggered stray Knife cut ({woundsBeforeChord} -> {session.GetFellaState(fellaId)!.Value.Wounds})");

        // Order 2: RMB down -> LMB down -> drag -> LMB up -> RMB up
        var camPos1 = _editor.Camera.Position;
        var camBasis1 = _editor.Camera.Basis;
        PushMouse(MouseButton.Right, true, airPt, maskOverride: MouseButtonMask.Right);
        PushMouse(MouseButton.Left, true, airPt, maskOverride: MouseButtonMask.Left | MouseButtonMask.Right);
        PushMotion(airPt + new Vector2(-40f, 20f), MouseButtonMask.Left | MouseButtonMask.Right, relative: new Vector2(-40f, 20f));
        PushMouse(MouseButton.Left, false, airPt + new Vector2(-40f, 20f), maskOverride: MouseButtonMask.Right);
        PushMouse(MouseButton.Right, false, airPt + new Vector2(-40f, 20f), maskOverride: 0);
        await Frames(1);
        Check(_editor.Camera.Basis.IsEqualApprox(camBasis1), "RMB-first chord pan changed camera Basis");
        Check(_editor.Camera.Position.DistanceTo(camPos1) > 0.05f, "RMB-first chord pan did not move camera");
        Check(!_editor.Camera.IsDragging, "RMB-first chord pan left Camera.IsDragging active");
        Check(session.GetFellaState(fellaId)!.Value.Wounds == woundsBeforeChord,
            $"RMB-first chord pan triggered stray Knife cut");

        // Order 3: Re-chord while LMB remains held (LMB down -> RMB down -> RMB up -> RMB down -> LMB up -> RMB up)
        var camPos2 = _editor.Camera.Position;
        var camBasis2 = _editor.Camera.Basis;
        PushMouse(MouseButton.Left, true, airPt, maskOverride: MouseButtonMask.Left);
        PushMouse(MouseButton.Right, true, airPt, maskOverride: MouseButtonMask.Left | MouseButtonMask.Right);
        PushMouse(MouseButton.Right, false, airPt, maskOverride: MouseButtonMask.Left);
        PushMouse(MouseButton.Right, true, airPt, maskOverride: MouseButtonMask.Left | MouseButtonMask.Right);
        PushMotion(torsoScreen, MouseButtonMask.Left | MouseButtonMask.Right, relative: new Vector2(30f, -15f));
        PushMouse(MouseButton.Left, false, torsoScreen, maskOverride: MouseButtonMask.Right);
        Check(!_editor.Camera.IsDragging, "Re-chord LMB release left Camera.IsDragging active (swallowed before ChordPan release)");
        PushMouse(MouseButton.Right, false, torsoScreen, maskOverride: 0);
        await Frames(1);
        Check(_editor.Camera.Basis.IsEqualApprox(camBasis2), "Re-chord pan changed camera Basis");
        Check(_editor.Camera.Position.DistanceTo(camPos2) > 0.03f, "Re-chord pan did not move camera");
        Check(session.GetFellaState(fellaId)!.Value.Wounds == woundsBeforeChord,
            "Re-chord pan triggered stray Knife cut");

        // Order 4: Shift+RMB -> LMB also enters ChordPan cleanly without stray Knife cut
        var camPos3 = _editor.Camera.Position;
        var camBasis3 = _editor.Camera.Basis;
        PushMouse(MouseButton.Right, true, airPt, shift: true, maskOverride: MouseButtonMask.Right);
        PushMouse(MouseButton.Left, true, torsoScreen, shift: true, maskOverride: MouseButtonMask.Left | MouseButtonMask.Right);
        PushMotion(torsoScreen + new Vector2(-25f, 15f), MouseButtonMask.Left | MouseButtonMask.Right, relative: new Vector2(-25f, 15f));
        PushMouse(MouseButton.Left, false, torsoScreen + new Vector2(-25f, 15f), shift: true, maskOverride: MouseButtonMask.Right);
        PushMouse(MouseButton.Right, false, torsoScreen + new Vector2(-25f, 15f), shift: true, maskOverride: 0);
        await Frames(1);
        Check(_editor.Camera.Basis.IsEqualApprox(camBasis3), "Shift+RMB -> LMB chord pan changed camera Basis");
        Check(_editor.Camera.Position.DistanceTo(camPos3) > 0.03f, "Shift+RMB -> LMB chord pan did not move camera");
        Check(!_editor.Camera.IsDragging, "Shift+RMB -> LMB chord pan left Camera.IsDragging active");
        Check(session.GetFellaState(fellaId)!.Value.Wounds == woundsBeforeChord,
            "Shift+RMB -> LMB chord pan triggered stray Knife cut");

        // Order 5: Active Weld source pick and SelectMove Fella drag clear markers immediately on ChordPan cancel
        torsoScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf(fellaId, torso)!.Value.Origin);
        InvokeCmd(ui, "cmd.tool.weld");
        PushClick(torsoScreen);
        await Frames(1);
        Check(_editor.Markers.WeldSourceVisible, "Weld source highlight did not appear before chord cancel check");
        PushMouse(MouseButton.Left, true, airPt, maskOverride: MouseButtonMask.Left);
        PushMouse(MouseButton.Right, true, airPt, maskOverride: MouseButtonMask.Left | MouseButtonMask.Right);
        Check(!_editor.Markers.WeldSourceVisible, "ChordPan cancel did not clear WeldSourceVisible immediately");
        PushMouse(MouseButton.Right, false, airPt, maskOverride: MouseButtonMask.Left);
        PushMouse(MouseButton.Left, false, airPt, maskOverride: 0);
        await Frames(1);

        InvokeCmd(ui, "cmd.tool.select");
        torsoScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf(fellaId, torso)!.Value.Origin);
        PushMouse(MouseButton.Left, true, torsoScreen, maskOverride: MouseButtonMask.Left);
        await Frames(1);
        var selBeforeDrag = _editor.Markers.SelectionPosition;
        PushMotion(torsoScreen + new Vector2(80f, 0f), MouseButtonMask.Left, relative: new Vector2(80f, 0f));
        Check(_editor.Markers.SelectionPosition.DistanceTo(selBeforeDrag) > 0.05f, "SelectMove Fella drag did not move SelectionPosition");
        PushMouse(MouseButton.Right, true, torsoScreen + new Vector2(80f, 0f), maskOverride: MouseButtonMask.Left | MouseButtonMask.Right);
        Check(_editor.Markers.SelectionPosition.DistanceTo(selBeforeDrag) < 0.001f,
            "ChordPan cancel did not clear stale Fella drag highlight immediately");
        PushMouse(MouseButton.Right, false, torsoScreen + new Vector2(80f, 0f), maskOverride: MouseButtonMask.Left);
        PushMouse(MouseButton.Left, false, torsoScreen + new Vector2(80f, 0f), maskOverride: 0);
        await Frames(1);

        // 3. Severed Palm.Left welds cleanly to Torso via EditorTool.Weld UI flow + part-local highlight
        InvokeCmd(ui, "cmd.transport.reset");
        await Frames(2);
        int palmL = SeatedPuppet.Plan.PartIndex("Palm", Lodur.Side.Left);
        int wristL = SeatedPuppet.Plan.JointIndex("Wrist", Lodur.Side.Left);
        InvokeCmd(ui, "cmd.transport.play_pause");
        await PhysicsFrames(2);
        for (int k = 0; k < 10 && (session.SeveredJointMask(fellaId) & (1u << wristL)) == 0u; k++)
        {
            var pp = _editor.Bodies.EntityPoseOf(fellaId, palmL)!.Value.Origin;
            var ray = session.Raycast(new BodyPoint(pp.X + 0.4f, pp.Y, pp.Z), new BodyPoint(-1f, 0f, 0f));
            if (ray is { PartIndex: var pi } && pi == palmL)
                session.Wound(fellaId, palmL, ray.Value.Point, ray.Value.Normal, WoundTool.Knife);
            await PhysicsFrames(2);
        }
        Check((session.SeveredJointMask(fellaId) & (1u << wristL)) != 0u, "Wrist.Left did not sever for Weld UI check");

        // Pause so limbs hold still for screen projection + click
        InvokeCmd(ui, "cmd.transport.play_pause");
        await Frames(2);
        InvokeCmd(ui, "cmd.tool.weld");
        var palmPose = _editor.Bodies.EntityPoseOf(fellaId, palmL)!.Value;
        var palmScreen = _editor.Camera.UnprojectPosition(palmPose * new Vector3(0f, 0.02f, -0.025f));
        torsoScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf(fellaId, torso)!.Value.Origin);
        int jointsBeforeWeld = session.Joints.Count;
        PushClick(palmScreen);
        await Frames(1);
        Check(_editor.Markers.WeldSourceVisible, "Weld source highlight not visible after picking severed Palm.Left");
        Check(_editor.Markers.WeldSourcePosition.DistanceTo(palmPose.Origin) < 0.12f,
            $"Weld source highlight {_editor.Markers.WeldSourcePosition} did not center on Palm.Left {palmPose.Origin}");
        Check(_editor.Markers.WeldSourceScale.X < 0.30f,
            $"Weld source highlight scale {_editor.Markers.WeldSourceScale} is whole-Fella sized instead of part-sized");

        PushClick(torsoScreen);
        await Frames(2);
        Check(session.Joints.Count == jointsBeforeWeld + 1,
            $"Severed Palm.Left <-> Torso Weld UI click did not create joint ({jointsBeforeWeld} -> {session.Joints.Count})");
        var createdJoint = session.Joints[^1];
        Check(createdJoint.EntityAId == fellaId && createdJoint.EntityBId == fellaId &&
              ((createdJoint.PartAIndex == palmL && createdJoint.PartBIndex == torso) ||
               (createdJoint.PartAIndex == torso && createdJoint.PartBIndex == palmL)),
            $"Created weld joint has unexpected endpoints: {createdJoint.EntityAId}[{createdJoint.PartAIndex}] <-> {createdJoint.EntityBId}[{createdJoint.PartBIndex}]");

        // 4. Stacked wet lane with body < 0 produces 0 drawn floating pancakes in BloodRenderer
        using (var w = new Box3DSoaWorld(
            capacity: 4,
            jointCapacity: 1,
            factCapacity: 32,
            particles: new Box3DSoaParticleCapacities(
                Particles: 8,
                Distances: 0,
                Bends: 0,
                Attachments: 0,
                Tethers: 0,
                Materials: 2,
                Fluid: 8,
                Wets: 16,
                Sensors: 0)))
        {
            w.SetMaterial(1, 0.30f, viscosity: 0.01f, wetFriction: 0.1f);
            w.AddStaticBox(101, (0f, -0.5f, 0f), (5f, 0.5f, 5f));
            var pHandles = new Box3DSoaParticleHandle[2];
            uint fluidPhase = Box3DSoaPhase.Of(1, fluid: true);
            w.CreateParticles(new Box3DSoaParticleDesc[]
            {
                new((0f, 0.0126f, 0f), 0.016f, 0.0125f, fluidPhase, 1),
                new((0f, 0.0380f, 0f), 0.016f, 0.0125f, fluidPhase, 1),
            }, pHandles);
            for (int t = 0; t < 30; t++) w.Step(1f / 120f, 4);
            // Settle bottom drop onto floor first, then step and settle top drop stacked onto bottom drop (SupportBody = -1, SupportParticle >= 0)
            w.Settle(pHandles.AsSpan(0, 1));
            for (int t = 0; t < 15; t++) w.Step(1f / 120f, 4);
            w.Settle(pHandles.AsSpan(1, 1));

            var wv = w.View;
            int negBodyWet = 0;
            for (int i = 0; i < wv.WetCount; i++)
            {
                if (wv.WetLive[i] != 0 && wv.WetBody[i] < 0)
                    negBodyWet++;
            }
            var prevFilms = _editor.Blood.FilmNodes;
            var prevStains = _editor.Blood.SurfaceStains;
            var prevDrips = _editor.Blood.Drips;
            try
            {
                _editor.Blood.FilmNodes = null;
                _editor.Blood.SurfaceStains = null;
                _editor.Blood.Drips = null;
                _editor.Blood.Sync(wv);
                Check(_editor.Blood.PatchCount == 0,
                    $"BloodRenderer drew {_editor.Blood.PatchCount} patches with no Blood film provider wired (expected 0)");
                Check(_editor.Blood.ExcludedWetCount >= negBodyWet,
                    $"BloodRenderer ExcludedWetCount={_editor.Blood.ExcludedWetCount} < negBodyWet={negBodyWet}");
            }
            finally
            {
                _editor.Blood.FilmNodes = prevFilms;
                _editor.Blood.SurfaceStains = prevStains;
                _editor.Blood.Drips = prevDrips;
            }
        }

        // Clean final reset
        InvokeCmd(ui, "cmd.transport.reset");
        await Frames(2);
        Check(audio.AmbientSlotCount == 0, $"P8 Final Reset left {audio.AmbientSlotCount} ambient slots");
        Check(_editor.Markers.SpotEnergy == 0f, "P8 Final Reset left SpotEnergy > 0");
        CheckZeroGodotControls(ui);
        Check(Count(_editor, n => n is Light3D) == 0, "P8 checks left a Light3D in Editor scene");

        await CheckP9FeaturesAsync(ui);
        await CheckP10HudAndNeckCutAsync(ui);
        await CheckP12FeaturesAsync(ui);
        await CheckP17FeaturesAsync(ui);
        await CheckP19FeaturesAsync(ui);
    }

    private async Task CheckP19FeaturesAsync(EditorUi ui)
    {
        var session = _editor.Session;
        InvokeCmd(ui, "cmd.transport.reset");
        await Frames(2);

        // Tilted plank below a bleeding Fella: verifies object-local films/stains, zero overhang past plank edges, and Reset cleanup.
        float tilt = 15f * MathF.PI / 180f;
        var plankId = session.SpawnProp(
            SandboxPropShape.Box,
            (0f, 0.55f, 0.05f),
            (0.55f, 0.025f, 0.30f),
            rotation: (0f, 0f, MathF.Sin(-tilt * 0.5f), MathF.Cos(-tilt * 0.5f)),
            frozen: true,
            name: "Plank");
        var fellaId = session.SpawnFella((-0.46f, 0.20f, -0.35f), FellaBrainKind.Passive, restrained: true);
        InvokeCmd(ui, "cmd.transport.play_pause");
        await PhysicsFrames(2);

        int armL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
        var ap = _editor.Bodies.EntityPoseOf(fellaId, armL)!.Value.Origin;
        Check(session.Wound(fellaId, armL, new BodyPoint(ap.X, ap.Y, ap.Z + 0.038f), new BodyPoint(0f, 0f, 1f), WoundTool.Knife),
            "P19 tilted plank test: Knife refused on Fella LowerArm.Left");

        await PhysicsFrames(240);

        Check(_editor.Blood.FilmCount + _editor.Blood.StainCount > 0,
            $"P19: no blood films/stains drawn after bleeding onto tilted plank (films={_editor.Blood.FilmCount}, stains={_editor.Blood.StainCount})");
        Check(session.SurfaceBloodStains.Length == _editor.Blood.StainCount,
            $"P19: BloodRenderer StainCount={_editor.Blood.StainCount} != session={session.SurfaceBloodStains.Length}");
        Check(session.BloodFilms.Length == _editor.Blood.FilmCount,
            $"P19: BloodRenderer FilmCount={_editor.Blood.FilmCount} != session={session.BloodFilms.Length}");

        // Verify zero overhang past plank half-extents for any patch sitting on the plank
        var plankPose = _editor.Bodies.EntityPoseOf(plankId)!.Value;
        var v = session.View;
        int plankLane = -1;
        for (int b = 0; b < v.Count; b++)
        {
            if (session.PartOf(v.StableId[b]) is { EntityId: var eid } && eid == plankId)
            {
                plankLane = b;
                break;
            }
        }
        Check(plankLane >= 0, "P19: could not find plank lane");
        float sx = v.Size0[plankLane], sy = v.Size1[plankLane], sz = v.Size2[plankLane];
        ulong plankSid = v.StableId[plankLane];
        for (int i = 0; i < _editor.Blood.Patches.Count; i++)
        {
            var pt = _editor.Blood.Patches[i];
            var local = plankPose.AffineInverse() * pt.Origin;
            if (MathF.Abs(local.Y - sy) < 0.01f && MathF.Abs(local.X) <= sx + 0.05f && MathF.Abs(local.Z) <= sz + 0.05f)
            {
                for (int cx = -1; cx <= 1; cx += 2)
                    for (int cz = -1; cz <= 1; cz += 2)
                    {
                        Vector3 cornerWorld = pt.Origin + pt.Basis.Column0 * cx + pt.Basis.Column2 * cz;
                        Vector3 cornerLocal = plankPose.AffineInverse() * cornerWorld;
                        Check(MathF.Abs(cornerLocal.X) <= sx + 1e-4f && MathF.Abs(cornerLocal.Z) <= sz + 1e-4f,
                            $"P19: blood quad on plank overhangs edge (local={cornerLocal}, half=({sx},{sy},{sz}))");
                    }
            }
        }

        // RemoveEntity clears plank-attached stains/films
        session.RemoveEntity(plankId);
        await Frames(2);
        CheckRemovedSupportCleared(session, plankSid);

        // Reset clears all blood layers cleanly
        InvokeCmd(ui, "cmd.transport.reset");
        await Frames(2);
        Check(_editor.Blood.FilmCount == 0 && _editor.Blood.StainCount == 0 && _editor.Blood.DripCount == 0 && _editor.Blood.PatchCount == 0,
            $"P19: Reset left blood layers (films={_editor.Blood.FilmCount}, stains={_editor.Blood.StainCount}, drips={_editor.Blood.DripCount})");
        CheckZeroGodotControls(ui);
        Check(Count(_editor, n => n is Light3D) == 0, "P19 checks left a Light3D in Editor scene");
    }

    private void CheckRemovedSupportCleared(SandboxSession session, ulong plankSid)
    {
        foreach (var st in session.SurfaceBloodStains)
            Check(st.SupportStableId != plankSid, $"P19: RemoveEntity left stain on removed plank {plankSid}");
        foreach (var fm in session.BloodFilms)
            Check(fm.SupportStableId != plankSid, $"P19: RemoveEntity left film on removed plank {plankSid}");
    }

    private async Task CheckP9FeaturesAsync(EditorUi ui)
    {
        var session = _editor.Session;
        var audio = _editor.Audio;

        // 1. All 8 tools activate cleanly via commands & hotkeys and render with 0 ThingCore diagnostics
        InvokeCmd(ui, "cmd.scene.preset", captures: new[] { new CapturedInput(ui.PresetSelectHandle.Id, new ChoiceValue("preset:pain-box-chamber")) });
        await Frames(2);
        var fellaId = session.Entities.First(e => e.Kind == SandboxEntityKind.Fella).Id;
        _editor.SelectEntity(fellaId);
        await Frames(2);
        CheckThingHealthy("p9 pain-box-chamber startup");

        InvokeCmd(ui, "cmd.tool.rope");
        Check(_editor.Tool == EditorTool.Rope && ui.CurrentState.ToolRopeActive, "cmd.tool.rope did not activate Rope tool");
        InvokeCmd(ui, "cmd.tool.painkiller");
        Check(_editor.Tool == EditorTool.PainkillerSyringe && ui.CurrentState.ToolPainkillerActive, "cmd.tool.painkiller did not activate PainkillerSyringe");
        InvokeCmd(ui, "cmd.tool.horny");
        Check(_editor.Tool == EditorTool.HornySyringe && ui.CurrentState.ToolHornyActive, "cmd.tool.horny did not activate HornySyringe");

        GetViewport().PushInput(new InputEventKey { Keycode = Key.Key6, Pressed = true, Unicode = '6' }, inLocalCoords: true);
        await Frames(1);
        Check(_editor.Tool == EditorTool.Rope, "Key6 did not switch to Rope");
        GetViewport().PushInput(new InputEventKey { Keycode = Key.Key7, Pressed = true, Unicode = '7' }, inLocalCoords: true);
        await Frames(1);
        Check(_editor.Tool == EditorTool.PainkillerSyringe, "Key7 did not switch to PainkillerSyringe");
        GetViewport().PushInput(new InputEventKey { Keycode = Key.Key8, Pressed = true, Unicode = '8' }, inLocalCoords: true);
        await Frames(1);
        Check(_editor.Tool == EditorTool.HornySyringe, "Key8 did not switch to HornySyringe");

        // Spawn a crate beside Fella for Rope two-click check, then enter Play
        var crateId = _editor.SpawnPropAsset(SandboxPropShape.Box, 0.8f, (0.20f, 0.20f, 0.20f), 400f, frozen: true, "Anchor Crate")!;
        _editor.SetEntityTransform(crateId, new Vector3(0.9f, 1.3f, 0f));
        _editor.SelectEntity(fellaId);
        await Frames(2);

        InvokeCmd(ui, "cmd.transport.play_pause");
        await PhysicsFrames(180);
        await Frames(2);
        Check(session.GetFellaState(fellaId)!.Value.Pain > 0.2, "PainBox did not raise Pain before Painkiller syringe");

        // 2. Painkiller syringe click -> SyringeInject SFX, Analgesia readout, Pain drops
        InvokeCmd(ui, "cmd.tool.painkiller");
        int torso = SeatedPuppet.Plan.PartIndex("Torso");
        var torsoScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf(fellaId, torso)!.Value.Origin);
        int shotsBeforePk = audio.OneShotPlayCount;
        PushClick(torsoScreen);
        await PhysicsFrames(15);
        await Frames(2);
        Check(audio.OneShotPlayCount > shotsBeforePk && audio.LastOneShotKind == OneShotSoundKind.SyringeInject,
            $"Painkiller syringe did not trigger SyringeInject (last={audio.LastOneShotKind})");
        var stPk = session.GetFellaState(fellaId)!.Value;
        Check(stPk.Analgesia > 0.5 && stPk.Pain < 0.05 && ui.CurrentState.FellaStats.Contains("Analgesia"),
            $"Painkiller syringe did not suppress Pain or update Analgesia readout (Analgesia={stPk.Analgesia:F3}, Pain={stPk.Pain:F3}, Stats='{ui.CurrentState.FellaStats}')");

        // 3. Horny syringe click -> SyringeInject SFX, Horny bar rises, Arousal stays 0.0
        InvokeCmd(ui, "cmd.tool.horny");
        torsoScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf(fellaId, torso)!.Value.Origin);
        int shotsBeforeHy = audio.OneShotPlayCount;
        PushClick(torsoScreen);
        await PhysicsFrames(4);
        await Frames(2);
        Check(audio.OneShotPlayCount > shotsBeforeHy && audio.LastOneShotKind == OneShotSoundKind.SyringeInject,
            $"Horny syringe did not trigger SyringeInject (last={audio.LastOneShotKind})");
        var stHy = session.GetFellaState(fellaId)!.Value;
        Check(stHy.Horny > 0.5 && ui.CurrentState.HornyValue != "0.00" && stHy.Arousal == 0.0,
            $"Horny syringe did not update Horny cleanly (Horny={stHy.Horny:F3}/{ui.CurrentState.HornyValue}, Arousal={stHy.Arousal:F3})");

        // 4. Rope tool two-click spawns segmented hemp rope marker, persists across .cc save/load, and deletes cleanly
        InvokeCmd(ui, "cmd.transport.reset");
        await Frames(2);
        InvokeCmd(ui, "cmd.tool.rope");
        var fellaTorsoScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf(fellaId, torso)!.Value.Origin);
        var crateScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf(crateId)!.Value.Origin);
        int shotsBeforeRope = audio.OneShotPlayCount;
        PushClick(fellaTorsoScreen);
        await Frames(1);
        Check(_editor.Markers.WeldSourceVisible, "Rope source highlight did not appear on first click");
        PushClick(crateScreen);
        await Frames(2);
        Check(session.Joints.Count == 1 && session.Joints[0].Kind == SandboxJointKind.Rope,
            $"Rope two-click did not create SandboxJointKind.Rope (count={session.Joints.Count})");
        Check(_editor.Markers.JointMarkerCount == 1 && _editor.Markers.JointPositionOf(session.Joints[0].Id).HasValue,
            $"Rope marker not synced (JointMarkerCount={_editor.Markers.JointMarkerCount})");
        Check(audio.OneShotPlayCount > shotsBeforeRope && audio.LastOneShotKind == OneShotSoundKind.PokeTap,
            $"Rope attach did not trigger PokeTap (last={audio.LastOneShotKind})");
        Check(ui.CurrentState.JointInfo.Contains("Rope") && ui.CurrentState.JointInfo.Contains("End B:") && ui.CurrentState.JointInfo.Contains("RestLen:"),
            $"JointInfo missing Rope details: '{ui.CurrentState.JointInfo}'");

        // Save .cc, load another preset, reload .cc, verify rope marker returns, then delete cleanly
        _editor.SaveSceneToStore("p9-rope-smoke", "P9 Rope Smoke");
        InvokeCmd(ui, "cmd.scene.preset", captures: new[] { new CapturedInput(ui.PresetSelectHandle.Id, new ChoiceValue("preset:empty-floor")) });
        await Frames(2);
        Check(session.Joints.Count == 0 && _editor.Markers.JointMarkerCount == 0, "Preset switch did not clear rope");
        Check(_editor.LoadSceneFromStore("p9-rope-smoke"), "LoadSceneFromStore('p9-rope-smoke') failed");
        await Frames(2);
        Check(session.Joints.Count == 1 && session.Joints[0].Kind == SandboxJointKind.Rope && _editor.Markers.JointMarkerCount == 1,
            "Reloaded .cc scene did not restore Rope + marker");

        _editor.SelectJoint(session.Joints[0].Id);
        await Frames(1);
        InvokeCmd(ui, "cmd.inspector.remove_joint");
        await Frames(2);
        Check(session.Joints.Count == 0 && _editor.Markers.JointMarkerCount == 0,
            $"Removing Rope did not clear joint & marker (joints={session.Joints.Count}, markers={_editor.Markers.JointMarkerCount})");

        InvokeCmd(ui, "cmd.transport.reset");
        await Frames(2);
        CheckThingHealthy("p9 final reset");
        CheckZeroGodotControls(ui);
        Check(Count(_editor, n => n is Light3D) == 0, "P9 checks left a Light3D in Editor scene");
    }

    private async Task CheckP10HudAndNeckCutAsync(EditorUi ui)
    {
        var session = _editor.Session;

        // 1. Pin / Unpin Fella while selecting a Prop keeps HasPinnedFella & live stats updating
        _editor.LoadPreset("preset:pain-box-chamber");
        await Frames(3);
        _editor.SelectEntity("fella-1");
        await Frames(2);
        Check(!ui.CurrentState.IsSelectedFellaPinned && !ui.CurrentState.HasPinnedFella,
            "Expected fella-1 initially unpinned");

        InvokeCmd(ui, "cmd.inspector.toggle_pin");
        await Frames(2);
        Check(_editor.PinnedFellaId == "fella-1" && ui.CurrentState.IsSelectedFellaPinned && ui.CurrentState.HasPinnedFella,
            "cmd.inspector.toggle_pin did not pin fella-1");
        CheckThingHealthy("p10 pinned fella");

        // Spawn & select a Crate; pinned card must remain visible and update live Pain in Play
        string crateId = _editor.SpawnPropAsset(SandboxPropShape.Box, 0.30f, (0.25f, 0.25f, 0.25f), 400f, false, "Pinned Prop")!;
        await Frames(2);
        Check(_editor.SelectedEntityId == crateId && ui.CurrentState.ShowProp && ui.CurrentState.HasPinnedFella,
            "Pinned Fella card disappeared when selecting a Prop");
        Check(!ui.CurrentState.IsSelectedFellaPinned, "Prop selection should report IsSelectedFellaPinned=false");

        InvokeCmd(ui, "cmd.transport.play_pause");
        await PhysicsFrames(160);
        await Frames(2);
        double pinnedPain = double.Parse(ui.CurrentState.PinnedPainValue, System.Globalization.CultureInfo.InvariantCulture);
        Check(pinnedPain > 0.15, $"Pinned Fella card Pain did not update while Prop selected (PinnedPainValue={ui.CurrentState.PinnedPainValue})");

        // 2. Stat hover tooltips on Pinned card bar & Inspector bar (clamped inside 1280x720, non-blocking)
        Vector2 pinnedBarPos = new Vector2(
            EditorLayoutMetrics.DockInset + EditorLayoutMetrics.PinnedCardInset + 50f,
            Height - EditorLayoutMetrics.AssetBrowserHeight - EditorLayoutMetrics.DockInset - EditorLayoutMetrics.PinnedCardHeight + EditorLayoutMetrics.PinnedCardInset + EditorLayoutMetrics.PinnedCardBarsTopOffset + 8f);
        ui.HandleInputEvent(new InputEventMouseMotion { Position = pinnedBarPos, GlobalPosition = pinnedBarPos });
        await Frames(1);
        Check(_editor.Overlays.ActiveTooltipStat == "Pain" &&
              !string.IsNullOrEmpty(_editor.Overlays.TooltipText) &&
              StatBarDocs.TryGetTooltip("Pain", out var expPainTip) && _editor.Overlays.TooltipText == expPainTip,
            $"Pinned card Pain hover failed (stat={_editor.Overlays.ActiveTooltipStat}, text='{_editor.Overlays.TooltipText}')");
        Check(_editor.Overlays.TooltipRect.Position.X >= 0f && _editor.Overlays.TooltipRect.Position.Y >= 0f &&
              _editor.Overlays.TooltipRect.End.X <= Width && _editor.Overlays.TooltipRect.End.Y <= Height,
            $"Pinned card TooltipRect escaped 1280x720: {_editor.Overlays.TooltipRect}");

        // Select fella-1 and hover Inspector Sensory Overload bar (index 2)
        _editor.SelectEntity("fella-1");
        await Frames(2);
        float inspBarX = Width - EditorLayoutMetrics.InspectorWidth + EditorLayoutMetrics.DockInset + 40f;
        float inspBar2Y = EditorLayoutMetrics.TopToolbarHeight + EditorLayoutMetrics.InspectorMetersTopOffset(ui.CurrentState.TransformEditable) + 2f * (EditorLayoutMetrics.InspectorBarHeight + EditorLayoutMetrics.InspectorBarGap) + 8f;
        Vector2 inspBarPos = new Vector2(inspBarX, inspBar2Y);
        ui.HandleInputEvent(new InputEventMouseMotion { Position = inspBarPos, GlobalPosition = inspBarPos });
        await Frames(1);
        Check(_editor.Overlays.ActiveTooltipStat == "Sensory Overload" &&
              StatBarDocs.TryGetTooltip("Sensory Overload", out var expArousalTip) && _editor.Overlays.TooltipText == expArousalTip,
            $"Inspector Sensory Overload hover failed (stat={_editor.Overlays.ActiveTooltipStat}, text='{_editor.Overlays.TooltipText}')");
        Check(_editor.Overlays.TooltipRect.Position.X >= 0f && _editor.Overlays.TooltipRect.Position.Y >= 0f &&
              _editor.Overlays.TooltipRect.End.X <= Width && _editor.Overlays.TooltipRect.End.Y <= Height,
            $"Inspector TooltipRect escaped 1280x720: {_editor.Overlays.TooltipRect}");

        // Move mouse into center viewport hole -> tooltip clears and WantsPointer stays false
        var holeCenter = new Vector2(640f, 360f);
        ui.HandleInputEvent(new InputEventMouseMotion { Position = holeCenter, GlobalPosition = holeCenter });
        await Frames(1);
        Check(_editor.Overlays.ActiveTooltipStat is null && !ui.WantsPointer,
            $"Tooltip did not clear or WantsPointer became true in hole (stat={_editor.Overlays.ActiveTooltipStat}, wants={ui.WantsPointer})");

        // Unpin via button command, re-pin, verify preset load and delete clear pin
        InvokeCmd(ui, "cmd.pinned.unpin");
        await Frames(1);
        Check(_editor.PinnedFellaId is null && !ui.CurrentState.HasPinnedFella, "cmd.pinned.unpin did not clear pin");
        InvokeCmd(ui, "cmd.inspector.toggle_pin");
        await Frames(1);
        _editor.LoadPreset("preset:empty-floor");
        await Frames(2);
        Check(_editor.PinnedFellaId is null && !ui.CurrentState.HasPinnedFella, "LoadPreset did not clear PinnedFellaId");

        string delFellaId = _editor.SpawnFellaAsset(FellaBrainKind.Passive, false, "Delete Pin Test")!;
        await Frames(1);
        InvokeCmd(ui, "cmd.inspector.toggle_pin");
        await Frames(1);
        Check(_editor.PinnedFellaId == delFellaId, "Pin failed before delete test");
        InvokeCmd(ui, "cmd.hierarchy.del");
        await Frames(1);
        Check(_editor.PinnedFellaId is null && !ui.CurrentState.HasPinnedFella, "Deleting pinned Fella did not clear pin");

        // 3. Thought balloon states & clamping inside center safe rect
        void CheckThoughtClamped(string label)
        {
            Check(_editor.Overlays.ThoughtVisible && !string.IsNullOrEmpty(_editor.Overlays.ActiveThoughtText),
                $"{label}: expected ThoughtVisible=true, got {_editor.Overlays.ThoughtVisible} ('{_editor.Overlays.ActiveThoughtText}')");
            var tr = _editor.Overlays.ThoughtRect;
            Check(tr.Position.X >= EditorLayoutMetrics.HierarchyWidth &&
                  tr.End.X <= Width - EditorLayoutMetrics.InspectorWidth &&
                  tr.Position.Y >= EditorLayoutMetrics.TopToolbarHeight &&
                  tr.End.Y <= Height - EditorLayoutMetrics.AssetBrowserHeight,
                $"{label}: ThoughtRect {tr} escaped center safe rect");
        }

        // Intact Office
        _editor.LoadPreset("preset:office");
        _editor.SelectEntity("fella-1");
        await Frames(2);
        CheckThoughtClamped("Intact Office");
        string officeThought = _editor.Overlays.ActiveThoughtText;

        // Intact Chamber + High Pain
        _editor.LoadPreset("preset:pain-box-chamber");
        _editor.SelectEntity("fella-1");
        await Frames(2);
        CheckThoughtClamped("Intact Chamber");
        string chamberThought = _editor.Overlays.ActiveThoughtText;
        Check(chamberThought != officeThought, $"Chamber thought should differ from Office thought ('{chamberThought}' vs '{officeThought}')");

        // Edge-clamping check: pan camera far left so Fella Head projects near right dock
        _editor.Camera.Focus(new Vector3(-1.8f, 1.5f, 0f), 2.0f);
        await Frames(2);
        CheckThoughtClamped("Edge-clamped Chamber");
        _editor.Camera.Focus(new Vector3(0f, 1.2f, 0f), 2.5f);
        await Frames(2);

        InvokeCmd(ui, "cmd.transport.play_pause");
        await PhysicsFrames(180);
        await Frames(2);
        CheckThoughtClamped("High Pain");
        string highPainThought = _editor.Overlays.ActiveThoughtText;
        Check(highPainThought != chamberThought, $"High Pain thought did not update ('{highPainThought}')");

        // Analgesia + Wounds
        int torsoPart = SeatedPuppet.Plan.PartIndex("Torso");
        var torsoOrigin = _editor.Bodies.EntityPoseOf("fella-1", torsoPart)!.Value.Origin;
        var torsoCutHit = session.Raycast(new BodyPoint(torsoOrigin.X, torsoOrigin.Y, torsoOrigin.Z + 0.5f), new BodyPoint(0f, 0f, -1f));
        Check(torsoCutHit.HasValue, "Raycast missed Torso for analgesia thought test");
        if (torsoCutHit.HasValue)
            session.Wound("fella-1", torsoPart, torsoCutHit.Value.Point, torsoCutHit.Value.Normal, WoundTool.Knife);
        session.InjectPainkiller("fella-1");
        await PhysicsFrames(4);
        await Frames(2);
        CheckThoughtClamped("Analgesia + Wounds");
        string analgThought = _editor.Overlays.ActiveThoughtText;
        Check(analgThought != highPainThought, $"Analgesia+Wounds thought did not update ('{analgThought}')");

        // Intact Passive + Cower/Overload
        _editor.LoadPreset("preset:empty-floor");
        string passiveId = _editor.SpawnFellaAsset(FellaBrainKind.Passive, false, "Cower Fella")!;
        await Frames(2);
        CheckThoughtClamped("Intact Passive");
        string passiveThought = _editor.Overlays.ActiveThoughtText;
        Check(passiveThought != chamberThought && passiveThought != officeThought, "Passive thought should differ from Chamber/Office");

        var emA = session.SpawnEmitter(Channel.Audio, (0f, 1.6f, 0.5f), radius: 10f, intensity: 5.5);
        var emV = session.SpawnEmitter(Channel.Visual, (0f, 1.6f, 0.5f), radius: 10f, intensity: 5.5);
        InvokeCmd(ui, "cmd.transport.play_pause");
        await PhysicsFrames(560);
        await Frames(2);
        Check(session.GetFellaState(passiveId)!.Value.GoalId == ChamberBrain.CowerId,
            $"Passive Fella did not enter cower (goal={session.GetFellaState(passiveId)!.Value.GoalId}, arousal={session.GetFellaState(passiveId)!.Value.Arousal:F3})");
        CheckThoughtClamped("Cower/Overload");
        string cowerThought = _editor.Overlays.ActiveThoughtText;
        Check(cowerThought != passiveThought, $"Cower thought did not update ('{cowerThought}')");

        // Unconscious (concussion via fast prop)
        session.SetEmitterIntensity(emA, 0.0);
        session.SetEmitterIntensity(emV, 0.0);
        int headPart = SeatedPuppet.Plan.PartIndex("Head");
        var headPosNow = _editor.Bodies.EntityPoseOf(passiveId, headPart)!.Value.Origin;
        var koBox = session.SpawnProp(SandboxPropShape.Box, (headPosNow.X, headPosNow.Y, headPosNow.Z + 0.35f), (0.15f, 0.15f, 0.15f), density: 800f);
        session.Poke(koBox, -1, new BodyPoint(headPosNow.X, headPosNow.Y, headPosNow.Z + 0.35f), new BodyPoint(0f, 0f, -15f * session.BodyMass(koBox, -1)));
        await PhysicsFrames(15);
        await Frames(2);
        Check(session.GetFellaState(passiveId)!.Value.Consciousness <= 0.25 && !session.GetFellaState(passiveId)!.Value.Dead,
            "Prop impact did not KO passive Fella");
        CheckThoughtClamped("Unconscious");
        Check(_editor.Overlays.ActiveThoughtText == "...", $"Unconscious thought expected '...', got '{_editor.Overlays.ActiveThoughtText}'");

        // 4. Knife horizontal neck slice severs Neck (not Spine) and hides thought balloon on death
        _editor.LoadPreset("preset:empty-floor");
        string neckFella = _editor.SpawnFellaAsset(FellaBrainKind.Passive, true, "Neck Cut Fella")!;
        await Frames(2);
        var initTorso = _editor.Bodies.EntityPoseOf(neckFella, torsoPart)!.Value;
        _editor.Camera.Focus(initTorso * new Vector3(0f, 0.16f, 0f), 1.6f);
        await Frames(2);
        InvokeCmd(ui, "cmd.transport.play_pause");
        await PhysicsFrames(4);
        await Frames(1);

        int neckJoint = SeatedPuppet.Plan.JointIndex("Neck");
        int spineJoint = SeatedPuppet.Plan.JointIndex("Spine");
        InvokeCmd(ui, "cmd.tool.knife");
        for (int pass = 0; pass < 8 && (session.SeveredJointMask(neckFella) & (1u << neckJoint)) == 0u; pass++)
        {
            var tPose = _editor.Bodies.EntityPoseOf(neckFella, torsoPart)!.Value;
            Vector3 neckWorld = tPose * new Vector3(0f, 0.17f, 0.085f);
            Vector2 neckCenterPx = _editor.Camera.UnprojectPosition(neckWorld);
            PushClickDragRelease(neckCenterPx + new Vector2(-18f, 0f), neckCenterPx + new Vector2(18f, 0f));
            await PhysicsFrames(3);
        }
        await Frames(2);
        uint neckMask = session.SeveredJointMask(neckFella);
        Check((neckMask & (1u << neckJoint)) != 0u, $"Knife neck slice did not sever Neck (mask=0x{neckMask:X})");
        Check((neckMask & (1u << spineJoint)) == 0u, $"Knife neck slice erroneously severed Spine (mask=0x{neckMask:X})");
        Check(session.GetFellaState(neckFella)!.Value.Dead && !_editor.Overlays.ThoughtVisible,
            $"Thought balloon must hide on death (dead={session.GetFellaState(neckFella)!.Value.Dead}, thoughtVisible={_editor.Overlays.ThoughtVisible})");

        InvokeCmd(ui, "cmd.transport.reset");
        await Frames(2);
        CheckThingHealthy("p10 final reset");
        CheckZeroGodotControls(ui);
        Check(Count(_editor, n => n is Light3D) == 0, "P10 checks left a Light3D in Editor scene");
    }

    private async Task CheckP12FeaturesAsync(EditorUi ui)
    {
        var session = _editor.Session;
        var audio = _editor.Audio;

        // 1. Separated Tools/Syringes panels & tile_local shader check
        Check(_editor.Bodies.PropMaterial.GetShaderParameter("tile_local").AsBool(),
            "BodyRenderer._prop must have tile_local=true");
        Check(!_editor.Bodies.SceneryMaterial.GetShaderParameter("tile_local").AsBool(),
            "BodyRenderer._scenery must keep tile_local=false");

        _editor.LoadPreset("preset:pain-box-chamber");
        _editor.Camera.Focus(new Vector3(0f, 1.1f, 0f), 2.6f);
        await Frames(2);
        _editor.SelectEntity("fella-1");
        await Frames(2);
        CheckThingHealthy("p12 startup");

        InvokeCmd(ui, "cmd.tool.clotting");
        Check(_editor.Tool == EditorTool.ClottingSyringe && ui.CurrentState.ToolClottingActive,
            "cmd.tool.clotting did not activate ClottingSyringe");
        InvokeCmd(ui, "cmd.tool.select");
        Check(_editor.Tool == EditorTool.SelectMove && !ui.CurrentState.ToolClottingActive,
            "cmd.tool.select did not deactivate ToolClottingActive");
        GetViewport().PushInput(new InputEventKey { Keycode = Key.Key9, Pressed = true, Unicode = '9' }, inLocalCoords: true);
        await Frames(1);
        Check(_editor.Tool == EditorTool.ClottingSyringe && ui.CurrentState.ToolClottingActive,
            "Key9 did not switch to ClottingSyringe");

        // 2. Clotting syringe click stops active knife bleed and shows Clot readout in FellaStats
        InvokeCmd(ui, "cmd.transport.play_pause");
        await PhysicsFrames(10);
        int torso = SeatedPuppet.Plan.PartIndex("Torso");
        var torsoPos = _editor.Bodies.EntityPoseOf("fella-1", torso)!.Value.Origin;
        var cutHit = session.Raycast(new BodyPoint(torsoPos.X, torsoPos.Y, torsoPos.Z + 0.5f), new BodyPoint(0f, 0f, -1f));
        Check(cutHit.HasValue, "Raycast missed Torso for p12 clotting smoke");
        if (cutHit.HasValue)
            session.Wound("fella-1", torso, cutHit.Value.Point, cutHit.Value.Normal, WoundTool.Knife);
        await PhysicsFrames(30);
        await Frames(2);
        double lossBefore = session.GetFellaState("fella-1")!.Value.BloodLoss;
        Check(lossBefore > 0.0, $"Expected active BloodLoss before clotting, got {lossBefore}");

        InvokeCmd(ui, "cmd.tool.clotting");
        var torsoScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf("fella-1", torso)!.Value.Origin);
        int shotsBefore = audio.OneShotPlayCount;
        PushClick(torsoScreen);
        Check(audio.OneShotPlayCount > shotsBefore && audio.LastOneShotKind == OneShotSoundKind.SyringeInject,
            $"Clotting syringe did not trigger SyringeInject (last={audio.LastOneShotKind})");
        await PhysicsFrames(6);
        await Frames(2);
        var clotted = session.GetFellaState("fella-1")!.Value;
        Check(clotted.Clotting > 0.99 && ui.CurrentState.FellaStats.Contains("Clot:"),
            $"Clotting syringe did not update Clotting/FellaStats (Clotting={clotted.Clotting:F3}, Stats='{ui.CurrentState.FellaStats}')");
        double lossAfterClot = clotted.BloodLoss;
        await PhysicsFrames(60);
        double lossLater = session.GetFellaState("fella-1")!.Value.BloodLoss;
        Check(lossLater <= lossAfterClot + 1e-9,
            $"BloodLoss kept rising after Clotting syringe ({lossAfterClot:F6} -> {lossLater:F6})");

        InvokeCmd(ui, "cmd.transport.reset");
        await Frames(2);
        CheckThingHealthy("p12 final reset");
        CheckZeroGodotControls(ui);
        Check(Count(_editor, n => n is Light3D) == 0, "P12 checks left a Light3D in Editor scene");
    }

    private async Task CheckP17FeaturesAsync(EditorUi ui)
    {
        var session = _editor.Session;

        // 1. DeathCauseFormatter contract across all causes
        SandboxFellaState MkDead(DeathCause cause, double occ = 0.0, double liq = 0.0) => new(
            Id: "f", Brain: FellaBrainKind.Passive, Restrained: false, Frozen: false,
            Pain: 0, Strain: 0, Arousal: 0, Will: 0, Resolve: 0, AirHunger: 0,
            WillBroken: false, Breaks: 0, Consciousness: 0, BloodLoss: 0,
            Dead: true, DeathCause: cause, AirwayLiquid: liq, Occlusion: occ,
            LiquidAtAirway: false, AirwayBleed: 0, AirwayOwed: 0, GoalIndex: 0, GoalId: "passive",
            Pelvis: default, Head: default, HandL: default, HandR: default);

        Check(DeathCauseFormatter.Format(MkDead(DeathCause.VitalTissue)) == "Fatal Tissue Trauma", "DeathCauseFormatter VitalTissue");
        Check(DeathCauseFormatter.Format(MkDead(DeathCause.BloodLoss)) == "Blood Loss", "DeathCauseFormatter BloodLoss");
        Check(DeathCauseFormatter.Format(MkDead(DeathCause.Stroke)) == "Stroke", "DeathCauseFormatter Stroke");
        Check(DeathCauseFormatter.Format(MkDead(DeathCause.Consciousness, occ: 0.6)) == "Asphyxiation / Hypoxia", "DeathCauseFormatter Hypoxia (occ)");
        Check(DeathCauseFormatter.Format(MkDead(DeathCause.Consciousness, liq: 1e-4)) == "Asphyxiation / Hypoxia", "DeathCauseFormatter Hypoxia (liquid)");
        Check(DeathCauseFormatter.Format(MkDead(DeathCause.Consciousness)) == "Loss of Consciousness", "DeathCauseFormatter plain KO");

        // 2. Non-bleeding Clotting syringe triggers Stroke speech, Stroke death, DeathPopup open/dismiss/reset
        _editor.LoadPreset("preset:empty-floor");
        await Frames(2);
        var spawnId = _editor.SpawnFellaAsset(FellaBrainKind.Passive, restrained: false, "Bob");
        Check(spawnId is not null, "Failed to spawn Bob for P17 smoke");
        string fella = spawnId!;
        _editor.SelectEntity(fella);
        _editor.Camera.Focus(new Vector3(0f, 1.0f, 0f), 2.5f);
        await Frames(2);

        InvokeCmd(ui, "cmd.transport.play_pause");
        await PhysicsFrames(12);
        Check(!ui.CurrentState.DeathPopupVisible, "DeathPopup must be hidden before death");

        int torso = SeatedPuppet.Plan.PartIndex("Torso");
        InvokeCmd(ui, "cmd.tool.clotting");
        var torsoScreen = _editor.Camera.UnprojectPosition(_editor.Bodies.EntityPoseOf(fella, torso)!.Value.Origin);
        PushClick(torsoScreen);
        await PhysicsFrames(3);
        await Frames(2);
        var strokeSt = session.GetFellaState(fella)!.Value;
        Check(strokeSt.Stroking && _editor.Overlays.ThoughtVisible && _editor.Overlays.ActiveThoughtText == "My head... can't... move...",
            $"Expected Stroke speech balloon (Stroking={strokeSt.Stroking}, Thought='{_editor.Overlays.ActiveThoughtText}')");
        Check(EditorOverlays.IsSpeechLine(in strokeSt), "Stroke line must be a speech balloon");

        // Advance to just before 8.5s then step through death via physics loop so Present() drains TickEvents.Died
        for (int t = 0; t < 1005; t++) session.Step();
        await PhysicsFrames(30);
        await Frames(2);
        var deadStroke = session.GetFellaState(fella)!.Value;
        Check(deadStroke.Dead && deadStroke.DeathCause == DeathCause.Stroke,
            $"Expected Stroke death after ~8.5s (dead={deadStroke.Dead}, cause={deadStroke.DeathCause})");
        Check(ui.CurrentState.DeathPopupVisible && ui.CurrentState.DeathPopupCause.Contains("Stroke"),
            $"DeathPopup did not open with Stroke cause (visible={ui.CurrentState.DeathPopupVisible}, title='{ui.CurrentState.DeathPopupTitle}', cause='{ui.CurrentState.DeathPopupCause}')");
        Check(!_editor.Overlays.ThoughtVisible, "Thought/speech balloon must hide on Stroke death");
        CheckZeroGodotControls(ui);
        CheckThingHealthy("p17 death popup open");

        InvokeCmd(ui, "cmd.death_popup.dismiss");
        await Frames(2);
        Check(!ui.CurrentState.DeathPopupVisible, "cmd.death_popup.dismiss did not hide DeathPopup");

        InvokeCmd(ui, "cmd.transport.reset");
        await Frames(2);
        Check(!ui.CurrentState.DeathPopupVisible, "Reset did not keep DeathPopup hidden");

        // 3. Neck slice death popup shows Fatal Tissue Trauma, UI surfaces wounded parts + severed joints, and resets cleanly
        _editor.SelectEntity(fella);
        InvokeCmd(ui, "cmd.inspector.toggle_pin");
        await Frames(1);
        Check(ui.CurrentState.FellaStats.Contains("Wounds: 0") && !ui.CurrentState.FellaStats.Contains("Severed:") &&
              !ui.CurrentState.PinnedFellaStatus.Contains("Sev:"),
            $"Unwounded/unsevered Fella UI should not show wound/severed names (Stats='{ui.CurrentState.FellaStats}', Pinned='{ui.CurrentState.PinnedFellaStatus}')");

        InvokeCmd(ui, "cmd.transport.play_pause");
        await PhysicsFrames(6);
        int lowerArmL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
        var armPos = _editor.Bodies.EntityPoseOf(fella, lowerArmL)!.Value.Origin;
        var armHit = session.Raycast(new BodyPoint(armPos.X + 0.4f, armPos.Y, armPos.Z), new BodyPoint(-1f, 0f, 0f));
        Check(armHit.HasValue && session.Wound(fella, lowerArmL, armHit.Value.Point, armHit.Value.Normal, WoundTool.Knife),
            "Failed to wound LowerArm.Left for UI readout smoke");

        int neckJoint = SeatedPuppet.Plan.JointIndex("Neck");
        InvokeCmd(ui, "cmd.tool.knife");
        for (int pass = 0; pass < 8 && (session.SeveredJointMask(fella) & (1u << neckJoint)) == 0u; pass++)
        {
            var tPose = _editor.Bodies.EntityPoseOf(fella, torso)!.Value;
            Vector3 neckWorld = tPose * new Vector3(0f, 0.17f, 0.085f);
            Vector2 neckPx = _editor.Camera.UnprojectPosition(neckWorld);
            PushClickDragRelease(neckPx + new Vector2(-18f, 0f), neckPx + new Vector2(18f, 0f));
            await PhysicsFrames(3);
        }
        await Frames(2);
        var severedSt = session.GetFellaState(fella)!.Value;
        Check((severedSt.WoundedPartMask & (1UL << lowerArmL)) != 0UL && (severedSt.SeveredJointMask & (1u << neckJoint)) != 0u,
            $"Expected WoundedPartMask/SeveredJointMask bits set (wounded=0x{severedSt.WoundedPartMask:X}, severed=0x{severedSt.SeveredJointMask:X})");
        Check(ui.CurrentState.FellaStats.Contains("LowerArm.L") && ui.CurrentState.FellaStats.Contains("Severed:") && ui.CurrentState.FellaStats.Contains("Neck") &&
              !ui.CurrentState.FellaStats.Contains(".Left") && !ui.CurrentState.FellaStats.Contains(".Right"),
            $"Inspector FellaStats missing compact wounded part or severed joint names: '{ui.CurrentState.FellaStats}'");
        Check(ui.CurrentState.PinnedFellaStatus.Contains("LowerArm.L") && ui.CurrentState.PinnedFellaStatus.Contains("Sev:") && ui.CurrentState.PinnedFellaStatus.Contains("Neck") &&
              !ui.CurrentState.PinnedFellaStatus.Contains(".Left") && !ui.CurrentState.PinnedFellaStatus.Contains(".Right"),
            $"PinnedFellaStatus missing compact wounded part or severed joint names: '{ui.CurrentState.PinnedFellaStatus}'");
        Check(ui.CurrentState.DeathPopupVisible && ui.CurrentState.DeathPopupCause.Contains("Fatal Tissue Trauma"),
            $"Neck slice did not open Fatal Tissue Trauma popup (visible={ui.CurrentState.DeathPopupVisible}, cause='{ui.CurrentState.DeathPopupCause}')");
        InvokeCmd(ui, "cmd.death_popup.dismiss");
        await Frames(1);

        // Multi-wound truncation (+N) & TryHitStatBar hover alignment (Pain, BloodLoss) in both Inspector & Pinned card
        foreach (var extraPart in new[]
        {
            SeatedPuppet.Plan.PartIndex("UpperArm", Lodur.Side.Left),
            SeatedPuppet.Plan.PartIndex("Thigh", Lodur.Side.Right),
            SeatedPuppet.Plan.PartIndex("Shin", Lodur.Side.Left),
        })
        {
            var ePos = _editor.Bodies.EntityPoseOf(fella, extraPart)!.Value.Origin;
            var eHit = session.Raycast(new BodyPoint(ePos.X + 0.4f, ePos.Y, ePos.Z), new BodyPoint(-1f, 0f, 0f));
            Check(eHit.HasValue && session.Wound(fella, extraPart, eHit.Value.Point, eHit.Value.Normal, WoundTool.Knife),
                $"Failed to wound extra part index {extraPart} for +N truncation smoke");
        }
        await Frames(2);
        Check(ui.CurrentState.FellaStats.Contains(" +") && ui.CurrentState.PinnedFellaStatus.Contains(" +"),
            $"Multi-wound FellaStats/PinnedFellaStatus should truncate with +N (Stats='{ui.CurrentState.FellaStats}', Pinned='{ui.CurrentState.PinnedFellaStatus}')");

        float inspHoverX = Width - EditorLayoutMetrics.InspectorWidth + EditorLayoutMetrics.DockInset + 40f;
        float inspPainY = EditorLayoutMetrics.TopToolbarHeight + EditorLayoutMetrics.InspectorMetersTopOffset(ui.CurrentState.TransformEditable) + 8f;
        float inspBloodLossY = EditorLayoutMetrics.TopToolbarHeight + EditorLayoutMetrics.InspectorMetersTopOffset(ui.CurrentState.TransformEditable) + 8f * (EditorLayoutMetrics.InspectorBarHeight + EditorLayoutMetrics.InspectorBarGap) + 8f;
        ui.HandleInputEvent(new InputEventMouseMotion { Position = new Vector2(inspHoverX, inspPainY), GlobalPosition = new Vector2(inspHoverX, inspPainY) });
        await Frames(1);
        Check(_editor.Overlays.ActiveTooltipStat == "Pain", $"Wounded Inspector Pain hover failed: '{_editor.Overlays.ActiveTooltipStat}'");
        ui.HandleInputEvent(new InputEventMouseMotion { Position = new Vector2(inspHoverX, inspBloodLossY), GlobalPosition = new Vector2(inspHoverX, inspBloodLossY) });
        await Frames(1);
        Check(_editor.Overlays.ActiveTooltipStat == "BloodLoss", $"Wounded Inspector BloodLoss hover failed: '{_editor.Overlays.ActiveTooltipStat}'");

        float pinHoverX = EditorLayoutMetrics.DockInset + EditorLayoutMetrics.PinnedCardInset + 50f;
        float pinPainY = Height - EditorLayoutMetrics.AssetBrowserHeight - EditorLayoutMetrics.DockInset - EditorLayoutMetrics.PinnedCardHeight + EditorLayoutMetrics.PinnedCardInset + EditorLayoutMetrics.PinnedCardBarsTopOffset + 8f;
        float pinBloodLossY = Height - EditorLayoutMetrics.AssetBrowserHeight - EditorLayoutMetrics.DockInset - EditorLayoutMetrics.PinnedCardHeight + EditorLayoutMetrics.PinnedCardInset + EditorLayoutMetrics.PinnedCardBarsTopOffset + 8f * (EditorLayoutMetrics.PinnedBarHeight + EditorLayoutMetrics.PinnedBarGap) + 8f;
        ui.HandleInputEvent(new InputEventMouseMotion { Position = new Vector2(pinHoverX, pinPainY), GlobalPosition = new Vector2(pinHoverX, pinPainY) });
        await Frames(1);
        Check(_editor.Overlays.ActiveTooltipStat == "Pain", $"Wounded Pinned Pain hover failed: '{_editor.Overlays.ActiveTooltipStat}'");
        ui.HandleInputEvent(new InputEventMouseMotion { Position = new Vector2(pinHoverX, pinBloodLossY), GlobalPosition = new Vector2(pinHoverX, pinBloodLossY) });
        await Frames(1);
        Check(_editor.Overlays.ActiveTooltipStat == "BloodLoss", $"Wounded Pinned BloodLoss hover failed: '{_editor.Overlays.ActiveTooltipStat}'");
        ui.HandleInputEvent(new InputEventMouseMotion { Position = new Vector2(640f, 360f), GlobalPosition = new Vector2(640f, 360f) });
        await Frames(1);

        InvokeCmd(ui, "cmd.transport.reset");
        await Frames(2);
        Check(!ui.CurrentState.DeathPopupVisible, "Reset after neck slice did not clear DeathPopup");
        Check(ui.CurrentState.FellaStats.Contains("Wounds: 0") && !ui.CurrentState.FellaStats.Contains("Severed:") &&
              !ui.CurrentState.PinnedFellaStatus.Contains("Sev:"),
            $"Reset did not clear wounded/severed UI readouts (Stats='{ui.CurrentState.FellaStats}', Pinned='{ui.CurrentState.PinnedFellaStatus}')");
        InvokeCmd(ui, "cmd.pinned.unpin");
        await Frames(1);

        // 4. Horny speech balloon ('Hmm... ngh...' at >=0.30 even with Pain=0.25, 'Ngh... ah... stop...' at >=0.70, and live crotch poke)
        var mildHornySt = new SandboxFellaState(
            Id: "f", Brain: FellaBrainKind.Passive, Restrained: false, Frozen: false,
            Pain: 0.25, Strain: 0, Arousal: 0.20, Will: 1.0, Resolve: 1.0, AirHunger: 0,
            WillBroken: false, Breaks: 0, Consciousness: 1.0, BloodLoss: 0,
            Dead: false, DeathCause: DeathCause.None, AirwayLiquid: 0, Occlusion: 0,
            LiquidAtAirway: false, AirwayBleed: 0, AirwayOwed: 0, GoalIndex: 0, GoalId: "passive",
            Pelvis: default, Head: default, HandL: default, HandR: default, Horny: 0.35);
        Check(EditorOverlays.ThoughtTextFor(in mildHornySt) == "Hmm... ngh..." && EditorOverlays.IsSpeechLine(in mildHornySt),
            $"Expected 'Hmm... ngh...' speech at Horny=0.35, Pain=0.25, got '{EditorOverlays.ThoughtTextFor(in mildHornySt)}'");
        var highHornySt = mildHornySt with { Horny = 0.72 };
        Check(EditorOverlays.ThoughtTextFor(in highHornySt) == "Ngh... ah... stop..." && EditorOverlays.IsSpeechLine(in highHornySt),
            $"Expected 'Ngh... ah... stop...' speech at Horny=0.72, got '{EditorOverlays.ThoughtTextFor(in highHornySt)}'");

        // 5. SeesDeadBody speech balloon + escalation + precedence
        var calmSeeDead = mildHornySt with { Pain = 0.0, Horny = 0.0, Arousal = 0.20, Resolve = 0.90, SeesDeadBody = true };
        Check(EditorOverlays.ThoughtTextFor(in calmSeeDead) == "Oh god... is he dead?!" && EditorOverlays.IsSpeechLine(in calmSeeDead),
            $"Expected calm SeesDeadBody speech, got '{EditorOverlays.ThoughtTextFor(in calmSeeDead)}'");
        var highArousalSeeDead = calmSeeDead with { Arousal = 0.65 };
        Check(EditorOverlays.ThoughtTextFor(in highArousalSeeDead) == "No, no, no..." && EditorOverlays.IsSpeechLine(in highArousalSeeDead),
            $"Expected escalated SeesDeadBody speech at Arousal=0.65, got '{EditorOverlays.ThoughtTextFor(in highArousalSeeDead)}'");
        var lowResolveSeeDead = calmSeeDead with { Resolve = 0.45 };
        Check(EditorOverlays.ThoughtTextFor(in lowResolveSeeDead) == "No, no, no..." && EditorOverlays.IsSpeechLine(in lowResolveSeeDead),
            $"Expected escalated SeesDeadBody speech at Resolve=0.45, got '{EditorOverlays.ThoughtTextFor(in lowResolveSeeDead)}'");
        var cowerSeeDead = calmSeeDead with { GoalId = ChamberBrain.CowerId };
        Check(EditorOverlays.ThoughtTextFor(in cowerSeeDead) == "No, no, no..." && EditorOverlays.IsSpeechLine(in cowerSeeDead),
            $"Expected Cower+SeesDeadBody speech, got '{EditorOverlays.ThoughtTextFor(in cowerSeeDead)}'");
        var cowerNoDead = cowerSeeDead with { SeesDeadBody = false };
        Check(EditorOverlays.ThoughtTextFor(in cowerNoDead) == "Too much! Stop it!" && EditorOverlays.IsSpeechLine(in cowerNoDead),
            $"Expected Cower without SeesDeadBody speech, got '{EditorOverlays.ThoughtTextFor(in cowerNoDead)}'");
        Check(EditorOverlays.ThoughtTextFor(calmSeeDead with { Dead = true }) is null && !EditorOverlays.IsSpeechLine(calmSeeDead with { Dead = true }),
            "Dead state must suppress SeesDeadBody");
        Check(EditorOverlays.ThoughtTextFor(calmSeeDead with { Consciousness = 0.25 }) == "..." && !EditorOverlays.IsSpeechLine(calmSeeDead with { Consciousness = 0.25 }),
            "Unconscious state must suppress SeesDeadBody");
        Check(EditorOverlays.ThoughtTextFor(calmSeeDead with { Stroking = true }) == "My head... can't... move...",
            "Stroke must outrank SeesDeadBody");
        Check(EditorOverlays.ThoughtTextFor(calmSeeDead with { AirHunger = 0.45 }) == "Can't... breathe!",
            "AirHunger must outrank SeesDeadBody");
        Check(EditorOverlays.ThoughtTextFor(calmSeeDead with { GoalId = OfficeBrain.RageId }) == "Enough of this!",
            "Rage must outrank SeesDeadBody");
        var analgesiaSeeDead = calmSeeDead with { Analgesia = 0.5, Wounds = 1 };
        Check(EditorOverlays.ThoughtTextFor(analgesiaSeeDead) == "Wait... I don't feel that?" && !EditorOverlays.IsSpeechLine(analgesiaSeeDead),
            "Analgesia+Wounds must outrank SeesDeadBody as thought");
        Check(EditorOverlays.ThoughtTextFor(calmSeeDead with { GoalId = "thrash" }) == "Make it stop!",
            "Thrash must outrank SeesDeadBody");
        Check(EditorOverlays.ThoughtTextFor(calmSeeDead with { Pain = 0.50 }) == "Ow!! That hurts!",
            "Pain>=0.50 must outrank SeesDeadBody");

        InvokeCmd(ui, "cmd.transport.play_pause");
        await PhysicsFrames(6);
        int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");
        var pPose = _editor.Bodies.EntityPoseOf(fella, pelvis)!.Value;
        Vector3 crotchWorld = pPose * new Vector3(0f, -0.10f, 0.09f);
        session.Poke(fella, pelvis, new BodyPoint(crotchWorld.X, crotchWorld.Y, crotchWorld.Z), new BodyPoint(0f, 0f, -1f));
        await PhysicsFrames(2);
        await Frames(2);
        var pokedSt = session.GetFellaState(fella)!.Value;
        Check(pokedSt.Horny >= 0.30 && _editor.Overlays.ThoughtVisible && _editor.Overlays.ActiveThoughtText == "Hmm... ngh...",
            $"Crotch poke did not display 'Hmm... ngh...' speech balloon (Horny={pokedSt.Horny:F2}, Thought='{_editor.Overlays.ActiveThoughtText}')");

        InvokeCmd(ui, "cmd.transport.reset");
        await Frames(2);
        CheckThingHealthy("p17 final reset");
        CheckZeroGodotControls(ui);
        Check(Count(_editor, n => n is Light3D) == 0, "P17 checks left a Light3D in Editor scene");
    }

    private static int PeakPcm16(byte[] data)
    {
        int peak = 0;
        for (int i = 0; i + 1 < data.Length; i += 2)
        {
            short s = (short)(data[i] | (data[i + 1] << 8));
            int abs = s == short.MinValue ? 32768 : Math.Abs((int)s);
            if (abs > peak) peak = abs;
        }
        return peak;
    }

    private static double WindowMaxMedianRmsRatio(byte[] data, int sampleRate, double windowSec)
    {
        int totalSamples = data.Length / 2;
        int win = Math.Max(1, (int)Math.Round(sampleRate * windowSec));
        int count = totalSamples / win;
        var rms = new double[count];
        for (int w = 0; w < count; w++)
        {
            double sumSq = 0.0;
            int baseIdx = w * win;
            for (int i = 0; i < win; i++)
            {
                int byteIdx = (baseIdx + i) * 2;
                short s = (short)(data[byteIdx] | (data[byteIdx + 1] << 8));
                double v = s / 32767.0;
                sumSq += v * v;
            }
            rms[w] = Math.Sqrt(sumSq / win);
        }
        Array.Sort(rms);
        double median = count % 2 == 1 ? rms[count / 2] : 0.5 * (rms[count / 2 - 1] + rms[count / 2]);
        return median > 1e-12 ? rms[^1] / median : double.PositiveInfinity;
    }

    private static double HighFreqEnergyRatio(byte[] data, int sampleRate, double cutoffHz)
    {
        int m = data.Length / 2;
        const int n = 65536; // >= 2.0 s @ 22050 Hz
        var re = new double[n];
        var im = new double[n];
        int copyCount = Math.Min(m, n);
        for (int i = 0; i < copyCount; i++)
        {
            short s = (short)(data[i * 2] | (data[i * 2 + 1] << 8));
            double hann = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (copyCount - 1)));
            re[i] = (s / 32767.0) * hann;
        }

        // In-place radix-2 Cooley-Tukey FFT
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2.0 * Math.PI / len;
            double wlenRe = Math.Cos(ang);
            double wlenIm = Math.Sin(ang);
            int half = len >> 1;
            for (int i = 0; i < n; i += len)
            {
                double wRe = 1.0;
                double wIm = 0.0;
                for (int j = 0; j < half; j++)
                {
                    int u = i + j;
                    int v = u + half;
                    double tRe = re[v] * wRe - im[v] * wIm;
                    double tIm = re[v] * wIm + im[v] * wRe;
                    re[v] = re[u] - tRe;
                    im[v] = im[u] - tIm;
                    re[u] += tRe;
                    im[u] += tIm;
                    double nextRe = wRe * wlenRe - wIm * wlenIm;
                    wIm = wRe * wlenIm + wIm * wlenRe;
                    wRe = nextRe;
                }
            }
        }

        double total = 0.0;
        double high = 0.0;
        int cutoffBin = (int)Math.Ceiling(cutoffHz * n / sampleRate);
        int nyquist = n / 2;
        for (int k = 1; k <= nyquist; k++)
        {
            double mag2 = re[k] * re[k] + im[k] * im[k];
            total += mag2;
            if (k >= cutoffBin) high += mag2;
        }
        return total > 1e-18 ? high / total : 0.0;
    }

    private async Task CheckInputRoutingAndLiveClicksAsync(EditorUi ui)
    {
        // WantsPointer must be true on all 4 docks and false on the center viewport hole
        foreach (var (name, pt) in new (string, Vector2)[]
        {
            ("TopToolbar", new Vector2(640f, 20f)),
            ("HierarchyDock", new Vector2(80f, 360f)),
            ("InspectorDock", new Vector2(1180f, 360f)),
            ("AssetBrowser", new Vector2(640f, 680f)),
        })
        {
            ui.HandleInputEvent(new InputEventMouseMotion { Position = pt, GlobalPosition = pt });
            Check(ui.WantsPointer, $"WantsPointer must be true over {name} at {pt}");
        }

        var holePt = new Vector2(640f, 360f);
        ui.HandleInputEvent(new InputEventMouseMotion { Position = holePt, GlobalPosition = holePt });
        Check(!ui.WantsPointer, $"WantsPointer must be false over transparent viewport hole at {holePt}");

        // Real pointer click on Play button (exercises HandleInputEvent -> Step -> ThingV2Session.DispatchOutbound -> Play)
        Vector2? playBtn = FindControlPointByCursor(ui, 6, 120, 4, 34, THING_CURSOR_POINTER);
        Check(playBtn.HasValue, "could not locate Play button via cursor probe");
        if (playBtn.HasValue)
        {
            ClickThing(ui, playBtn.Value);
            await Frames(1);
            Check(_editor.Session.Mode == SandboxMode.Play, "Clicking Play button via HandleInputEvent must enter Play mode");
            CheckThingHealthy("after Play click");

            ClickThing(ui, playBtn.Value);
            await Frames(1);
            Check(_editor.Session.Mode == SandboxMode.Pause, "Clicking Pause button via HandleInputEvent must enter Pause mode");
            InvokeCmd(ui, "cmd.transport.reset");
            await Frames(1);
        }

        // Real pointer click on Saved dropdown button opens Overlay cleanly with zero diagnostics
        Vector2? savedBtn = FindControlPointRightToLeft(ui, 720, 520, 32, 68, THING_CURSOR_POINTER);
        Check(savedBtn.HasValue, "could not locate Saved dropdown button via cursor probe");
        if (savedBtn.HasValue)
        {
            ClickThing(ui, savedBtn.Value);
            await Frames(2);
            Check(ui.CurrentState.SavedMenuOpen, "Clicking Saved dropdown button must open Saved Overlay");
            CheckThingHealthy("with Saved Overlay open");

            // Click again to close
            ClickThing(ui, savedBtn.Value);
            await Frames(1);
            Check(!ui.CurrentState.SavedMenuOpen, "Clicking Saved dropdown button again must close Saved Overlay");
        }

        // Focus TextInput (Scene Name in Row 2) -> WantsKeyboard & ImeActive true, suppresses Space/R/1 hotkeys, hole click blurs
        ui.PushFocus(true);
        Vector2? sceneInputPos = FindControlPointByCursor(ui, 220, 460, 30, 68, THING_CURSOR_TEXT);
        Check(sceneInputPos.HasValue, "could not locate Scene Name TextInput via cursor probe");
        if (sceneInputPos.HasValue)
        {
            ClickThing(ui, sceneInputPos.Value);
            Check(ui.WantsKeyboard && ui.ImeActive, "TextInput click must activate WantsKeyboard and ImeActive");

            // Space key pressed on viewport while TextInput focused must NOT toggle Play
            GetViewport().PushInput(new InputEventKey { Keycode = Key.Space, Pressed = true, Unicode = ' ' }, inLocalCoords: true);
            GetViewport().PushInput(new InputEventKey { Keycode = Key.R, Pressed = true, Unicode = 'r' }, inLocalCoords: true);
            GetViewport().PushInput(new InputEventKey { Keycode = Key.Key2, Pressed = true, Unicode = '2' }, inLocalCoords: true);
            await Frames(1);
            Check(_editor.Session.Mode == SandboxMode.Edit, "Space hotkey must be suppressed while TextInput has focus");
            Check(_editor.Tool == EditorTool.SelectMove, "Tool hotkey '2' must be suppressed while TextInput has focus");

            // WASD/QE camera pan must also be suppressed while TextInput has focus
            var camCentreLocked = _editor.Camera.ViewCentre;
            Input.ParseInputEvent(new InputEventKey { Keycode = Key.W, Pressed = true });
            Input.ParseInputEvent(new InputEventKey { Keycode = Key.E, Pressed = true });
            Input.FlushBufferedEvents();
            await Frames(3);
            Input.ParseInputEvent(new InputEventKey { Keycode = Key.W, Pressed = false });
            Input.ParseInputEvent(new InputEventKey { Keycode = Key.E, Pressed = false });
            Input.FlushBufferedEvents();
            Check(_editor.Camera.ViewCentre.DistanceTo(camCentreLocked) < 1e-5f,
                "WASD/QE camera pan must be suppressed while TextInput has focus");

            // Click in viewport hole blurs TextInput
            bool holeDown = ui.HandleInputEvent(new InputEventMouseButton
            {
                ButtonIndex = MouseButton.Left,
                Pressed = true,
                Position = holePt,
                GlobalPosition = holePt,
                ButtonMask = MouseButtonMask.Left,
            });
            ui.HandleInputEvent(new InputEventMouseButton
            {
                ButtonIndex = MouseButton.Left,
                Pressed = false,
                Position = holePt,
                GlobalPosition = holePt,
            });
            Check(!holeDown, "PointerDown in viewport hole must return false");
            Check(!ui.WantsKeyboard && !ui.ImeActive, "Hole click must blur TextInput (WantsKeyboard=false, ImeActive=false)");
        }
    }

    private void CheckZeroGodotControls(EditorUi ui)
    {
        int controlCount = Count(ui, n => n is Control);
        Check(controlCount == 1, $"expected exactly 1 Control (ThingV2Composite TextureRect) under EditorUi, got {controlCount}");
        var comp = ui.GetNodeOrNull<TextureRect>("ThingV2Composite");
        Check(comp is not null && comp.MouseFilter == Control.MouseFilterEnum.Ignore,
            "EditorUi must host ThingV2Composite TextureRect with MouseFilter == Ignore");
    }

    private void CheckThingHealthy(string when)
    {
        var ui = _editor.Ui;
        Check(ui.LastCompileError is null, $"{when}: LastCompileError must be null, got {ui.LastCompileError}");
        Check(ui.CompletedFrameId >= 1, $"{when}: expected CompletedFrameId >= 1, got {ui.CompletedFrameId}");
        var diags = ui.LastStepResult?.Diagnostics ?? Array.Empty<ThingDiagnosticInfo>();
        Check(diags.Length == 0, $"{when}: expected 0 ThingCore diagnostics, got {diags.Length} ({string.Join("; ", diags.Select(d => $"{d.Code}:{d.Node}:{d.Detail}"))})");
    }

    private void CheckReadbackDocksAndHole(EditorUi ui)
    {
        bool hasRb = ui.TryReadbackRgba8(out byte[] rgba, out int rw, out int rh, out ulong rbFrame);
        Check(hasRb, "TryReadbackRgba8 must succeed in windowed forward_plus mode");
        if (!hasRb) return;
        Check(rbFrame >= 1, $"readback frameId expected >= 1, got {rbFrame}");

        int topPx = CountAnyNonZeroPixels(rgba, rw, rh, 20, 4, 1260, 62);
        int leftPx = CountAnyNonZeroPixels(rgba, rw, rh, 4, 120, 216, 580);
        int rightPx = CountAnyNonZeroPixels(rgba, rw, rh, 1020, 120, 1276, 580);
        int bottomPx = CountAnyNonZeroPixels(rgba, rw, rh, 20, 630, 1260, 716);
        int holePx = CountAnyNonZeroPixels(rgba, rw, rh, 360, 180, 920, 540);

        Check(topPx > 200, $"expected > 200 pixels in TopToolbar, got {topPx}");
        Check(leftPx > 200, $"expected > 200 pixels in HierarchyDock, got {leftPx}");
        Check(rightPx > 200, $"expected > 200 pixels in InspectorDock, got {rightPx}");
        Check(bottomPx > 200, $"expected > 200 pixels in AssetBrowser, got {bottomPx}");
        Check(holePx == 0, $"expected 0 non-zero pixels in transparent center viewport hole (360..920, 180..540), got {holePx}");
    }

    private void InvokeCmd(
        EditorUi ui,
        string commandId,
        CapturedInput[]? captures = null,
        string[]? items = null)
    {
        var inv = new CommandInvocation(
            $"smoke-inv-{_wireSeq++}",
            ui.Surface.Document.RecordKey,
            ui.Surface.Document.Version,
            commandId,
            new RecordPayload(string.Empty, new byte[] { 0x90 }),
            captures ?? Array.Empty<CapturedInput>(),
            "smoke.editor",
            "2026-12-23T00:00:00Z",
            null,
            commandId,
            items ?? Array.Empty<string>());

        byte[] invBytes = ui.Surface.Wire.EncodeInvocation(inv);
        var (_, resBytes) = ui.Surface.HandleInvocationWire(ui, invBytes, _wireSeq++);
        CommandResult res = ui.Surface.Wire.DecodeResult(resBytes);
        Check(res.Outcome is CompletedOutcome, $"Command '{commandId}' did not complete: {res.Outcome?.GetType().Name}");
        ui.StepAndCompileNow();
    }

    private static Vector2? FindControlPointByCursor(EditorUi ui, int x0, int x1, int y0, int y1, uint wantCursor)
    {
        for (int y = y0; y <= y1; y += 4)
        {
            for (int x = x0; x <= x1; x += 8)
            {
                ui.HandleInputEvent(new InputEventMouseMotion { Position = new Vector2(x, y), GlobalPosition = new Vector2(x, y) });
                if (ui.CursorShape == wantCursor)
                    return new Vector2(x, y);
            }
        }
        return null;
    }

    private static Vector2? FindControlPointRightToLeft(EditorUi ui, int xMax, int xMin, int y0, int y1, uint wantCursor)
    {
        for (int y = y0; y <= y1; y += 4)
        {
            for (int x = xMax; x >= xMin; x -= 8)
            {
                ui.HandleInputEvent(new InputEventMouseMotion { Position = new Vector2(x, y), GlobalPosition = new Vector2(x, y) });
                if (ui.CursorShape == wantCursor)
                    return new Vector2(x, y);
            }
        }
        return null;
    }

    private static void ClickThing(EditorUi ui, Vector2 pos)
    {
        ui.HandleInputEvent(new InputEventMouseButton
        {
            ButtonIndex = MouseButton.Left,
            Pressed = true,
            Position = pos,
            GlobalPosition = pos,
            ButtonMask = MouseButtonMask.Left,
        });
        ui.HandleInputEvent(new InputEventMouseButton
        {
            ButtonIndex = MouseButton.Left,
            Pressed = false,
            Position = pos,
            GlobalPosition = pos,
        });
    }

    private static int CountAnyNonZeroPixels(byte[] rgba, int w, int h, int x0, int y0, int x1, int y1)
    {
        int count = 0;
        int cx0 = Math.Clamp(x0, 0, w - 1);
        int cx1 = Math.Clamp(x1, 0, w);
        int cy0 = Math.Clamp(y0, 0, h - 1);
        int cy1 = Math.Clamp(y1, 0, h);
        for (int y = cy0; y < cy1; y++)
        {
            int row = y * w * 4;
            for (int x = cx0; x < cx1; x++)
            {
                int idx = row + x * 4;
                if (rgba[idx] != 0 || rgba[idx + 1] != 0 || rgba[idx + 2] != 0 || rgba[idx + 3] != 0)
                    count++;
            }
        }
        return count;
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

    private void PushMouse(MouseButton button, bool pressed, Vector2 pos, bool shift = false, float factor = 1f, MouseButtonMask? maskOverride = null)
    {
        MouseButtonMask mask = maskOverride ?? (pressed ? button switch
        {
            MouseButton.Left => MouseButtonMask.Left,
            MouseButton.Right => MouseButtonMask.Right,
            MouseButton.Middle => MouseButtonMask.Middle,
            _ => 0,
        } : 0);
        GetViewport().PushInput(new InputEventMouseButton
        {
            ButtonIndex = button,
            Pressed = pressed,
            Position = pos,
            GlobalPosition = pos,
            ButtonMask = mask,
            ShiftPressed = shift,
            Factor = factor,
        }, inLocalCoords: true);
    }

    private void PushMotion(Vector2 pos, MouseButtonMask mask, Vector2 relative = default, bool shift = false)
    {
        GetViewport().PushInput(new InputEventMouseMotion
        {
            Position = pos,
            GlobalPosition = pos,
            ButtonMask = mask,
            Relative = relative,
            ShiftPressed = shift,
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

    private static int Count(Godot.Node root, Func<Godot.Node, bool> match)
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
