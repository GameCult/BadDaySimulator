using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using BadDay.Core;
using BadDay.Ymir;
using Godot;
using Lodur;

namespace BadDay.Client;

public enum EditorTool
{
    SelectMove = 0,
    Grab = 1,
    Poke = 2,
    Knife = 3,
    Weld = 4,
    Rope = 5,
    PainkillerSyringe = 6,
    HornySyringe = 7,
    ClottingSyringe = 8,
}

/// <summary>
/// Single client coordinator over <see cref="SandboxSession"/> and caller-owned <see cref="SandboxSceneStore"/>.
/// Owns transport, active tool, selection, UI-remembered toggle intensities, and viewport picking/dragging.
/// </summary>
public partial class EditorMain : Node3D
{
    private const float PickRayLength = 40f;
    private const float EmitterPickRadius = 0.18f;
    private const float KnifeMinDragStepPx = 4f;
    private const float KnifeSampleSpacingPx = 8f;
    private const int KnifeMaxSamplesPerMove = 32;
    private const float KnifeSamePartSpacingM = 0.08f;
    private const float KnifeReenterAirPx = 16f;
    private const ulong KnifeSoundCooldownMsec = 70;

    public readonly record struct PickHit(
        bool Hit,
        bool IsGround,
        string? EntityId,
        int PartIndex,
        SandboxEntityKind? Kind,
        Vector3 Point,
        Vector3 Normal,
        float Distance);

    private readonly List<SandboxEvent> _events = new();
    private readonly HashSet<string> _reportedDeadFellas = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _painBoxRestoreIntensity = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _emitterRestoreIntensity = new(StringComparer.Ordinal);
    private readonly SandboxEvent[] _eventScratch = new SandboxEvent[16];
    private readonly SandboxImpactEvent[] _impactScratch = new SandboxImpactEvent[16];

    private SandboxSceneStore? _store;
    private SandboxSession? _session;
    private BodyRenderer _bodies = null!;
    private BloodRenderer _blood = null!;
    private EditorMarkers _markers = null!;
    private SandboxAudio _audio = null!;
    private OrbitCamera _camera = null!;
    private EditorUi _ui = null!;
    private EditorOverlays _overlays = null!;

    private string? _dragEntityId;
    private SandboxEntityKind _dragKind;
    private Vector3 _dragPlaneOrigin;
    private Vector3 _dragStartHit;
    private Vector3 _dragStartEntityPos;
    private Vector3 _fellaDragDelta;
    private bool _dragShift;

    private bool _grabbing;
    private Vector3 _grabPlanePoint;

    private string? _linkSourceEntityId;
    private int _linkSourcePartIndex = -1;
    private Vector3 _linkSourcePoint;

    private bool _knifeDragging;
    private Vector2 _knifeLastScreenPos;
    private string? _knifeLastCutEntityId;
    private int _knifeLastCutPartIndex = -1;
    private Vector3 _knifeLastCutWorldPoint;
    private float _knifeAirDistancePx;
    private bool _hasKnifeSound;
    private ulong _lastKnifeSoundMsec;

    private int _spawnRingIndex;
    private string? _deathPopupEntityId;

    public string? StorePath { get; set; }
    public string? Failure { get; private set; }
    public bool DeathPopupVisible { get; private set; }
    public string DeathPopupTitle { get; private set; } = string.Empty;
    public string DeathPopupCause { get; private set; } = string.Empty;
    public SandboxSession Session => _session ?? throw new InvalidOperationException($"EditorMain has no session ({Failure ?? "before _Ready"}).");
    public BodyRenderer Bodies => _bodies;
    public BloodRenderer Blood => _blood;
    public EditorMarkers Markers => _markers;
    public SandboxAudio Audio => _audio;
    public OrbitCamera Camera => _camera;
    public EditorUi Ui => _ui;
    public EditorOverlays Overlays => _overlays;

    public EditorTool Tool { get; private set; } = EditorTool.SelectMove;
    public string? SelectedEntityId { get; private set; }
    public string? SelectedJointId { get; private set; }
    public string? PinnedFellaId { get; private set; }
    public string? WeldSourceEntityId => _linkSourceEntityId;
    public double TimeScale { get; private set; } = 1.0;
    public Vector2 SnapRes { get; private set; }
    public string StatusMessage { get; private set; } = "Ready";
    public string ActiveStorePath { get; private set; } = string.Empty;
    public bool HasActiveViewportDrag => _grabbing || _dragEntityId is not null || _knifeDragging || (_camera?.IsDragging ?? false);

    public override void _Ready()
    {
        Look.Apply();
        _bodies = new BodyRenderer
        {
            Name = "Bodies",
            PartResolver = id => _session?.PartOf(id),
            SeveredJointsResolver = id => _session?.SeveredJointMask(id) ?? 0u,
            StainResolver = (string id, out ulong token, out int version, out ReadOnlySpan<BloodStainMark> marks) =>
            {
                if (_session is not null)
                    return _session.TryGetStains(id, out token, out version, out marks);
                token = 0;
                version = 0;
                marks = default;
                return false;
            },
        };
        AddChild(_bodies);

        _blood = new BloodRenderer
        {
            Name = "Blood",
            ExcludeWetBody = id => _session?.IsExcludedWetSupport(id) ?? false,
            FilmNodes = () => _session is not null ? _session.BloodFilms : default,
            SurfaceStains = () => _session is not null ? _session.SurfaceBloodStains : default,
            Drips = () => _session is not null ? _session.BloodDrips : default,
        };
        AddChild(_blood);

        _markers = new EditorMarkers { Name = "Markers" };
        AddChild(_markers);

        _audio = new SandboxAudio { Name = "Audio" };
        AddChild(_audio);

        _camera = new OrbitCamera
        {
            Name = "Camera",
            Pivot = GetOrbitPivot,
            RightButtonOrbit = true,
            OnChordPanStart = CancelInteractions,
            SuppressWheelZoom = () => _grabbing,
        };
        AddChild(_camera);
        AddChild(Look.World());

        string? capturePath = null;
        foreach (var arg in OS.GetCmdlineUserArgs())
        {
            if (string.IsNullOrWhiteSpace(StorePath) && arg.StartsWith("--store=", StringComparison.Ordinal))
                StorePath = arg["--store=".Length..];
            else if (arg.StartsWith("--capture=", StringComparison.Ordinal))
                capturePath = arg["--capture=".Length..];
        }
        ActiveStorePath = string.IsNullOrWhiteSpace(StorePath)
            ? ProjectSettings.GlobalizePath("user://bds_scenes.cc")
            : StorePath;

        try
        {
            _store = new SandboxSceneStore(ActiveStorePath);
            _session = new SandboxSession(_store);
        }
        catch (Exception e)
        {
            Failure = $"{e.GetType().Name}: {e.Message}";
            StatusMessage = $"Startup failed: {Failure}";
            GD.PushError($"BadDay Editor: cannot start session: {e}");
        }

        _ui = new EditorUi(this) { Name = "EditorUi" };
        AddChild(_ui);
        _overlays = new EditorOverlays(this) { Name = "EditorOverlays" };
        AddChild(_overlays);
        AddChild(Look.CreatePost());
        SetSnapGrid();
        GetWindow().SizeChanged += SetSnapGrid;

        if (_session is not null)
        {
            LoadPreset("preset:pain-box-chamber");
        }
        else
        {
            _ui.Refresh();
        }

        if (!string.IsNullOrWhiteSpace(capturePath))
        {
            _ui.CaptureReadback = true;
            if (_ui.HasRenderingDevice)
                DisplayServer.WindowSetSize(new Vector2I(1280, 720));
            _ = RunExportCaptureAsync(capturePath);
        }
    }

    private async Task RunExportCaptureAsync(string capturePath)
    {
        try
        {
            for (int i = 0; i < 6; i++)
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

            var errors = new List<string>();
            if (Failure is not null) errors.Add($"Failure={Failure}");
            if (_session is null) errors.Add("Session is null");
            if (_bodies.SkinCount < 1) errors.Add($"SkinCount={_bodies.SkinCount} < 1");
            if (_ui.LastCompileError is not null) errors.Add($"LastCompileError={_ui.LastCompileError}");
            var diags = _ui.LastStepResult?.Diagnostics;
            if (diags is null || diags.Length != 0) errors.Add($"Diagnostics={diags?.Length ?? -1}");

            if (!_ui.HasRenderingDevice)
            {
                errors.Add("HasRenderingDevice is false");
            }
            else if (!_ui.TryReadbackRgba8(out byte[] rgba, out int rw, out int rh, out ulong rbFrame))
            {
                errors.Add("TryReadbackRgba8 returned false");
            }
            else
            {
                if (rbFrame < 1) errors.Add($"readback frameId={rbFrame} < 1");
                int topPx = CountNonZeroPixels(rgba, rw, rh, 20, 4, 1260, 62);
                int leftPx = CountNonZeroPixels(rgba, rw, rh, 4, 120, 216, 580);
                int rightPx = CountNonZeroPixels(rgba, rw, rh, 1020, 120, 1276, 580);
                int bottomPx = CountNonZeroPixels(rgba, rw, rh, 20, 630, 1260, 716);
                int holePx = CountNonZeroPixels(rgba, rw, rh, 360, 180, 920, 540);
                if (topPx <= 200) errors.Add($"TopToolbar pixels={topPx} <= 200");
                if (leftPx <= 200) errors.Add($"HierarchyDock pixels={leftPx} <= 200");
                if (rightPx <= 200) errors.Add($"InspectorDock pixels={rightPx} <= 200");
                if (bottomPx <= 200) errors.Add($"AssetBrowser pixels={bottomPx} <= 200");
                if (holePx != 0) errors.Add($"Center hole pixels={holePx} != 0");
            }

            if (errors.Count > 0)
            {
                GD.PushError($"EXPORT CAPTURE FAIL: {string.Join("; ", errors)}");
                GetTree().Quit(1);
                return;
            }

            string fullPath = Path.GetFullPath(capturePath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var img = GetViewport().GetTexture().GetImage();
            var saveErr = img.SavePng(fullPath);
            if (saveErr != Error.Ok)
            {
                GD.PushError($"EXPORT CAPTURE FAIL: SavePng({fullPath}) returned {saveErr}");
                GetTree().Quit(1);
                return;
            }

            GD.Print($"EXPORT CAPTURE PASS: {fullPath} ({img.GetWidth()}x{img.GetHeight()})");
            GetTree().Quit(0);
        }
        catch (Exception ex)
        {
            GD.PushError($"EXPORT CAPTURE FAIL: {ex}");
            GetTree().Quit(1);
        }
    }

    private static int CountNonZeroPixels(byte[] rgba, int w, int h, int x0, int y0, int x1, int y1)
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

    public override void _Notification(int what)
    {
        if (what == NotificationApplicationFocusOut || what == NotificationWMWindowFocusOut)
            CancelInteractions();
    }

    public override void _ExitTree()
    {
        if (IsInstanceValid(GetWindow())) GetWindow().SizeChanged -= SetSnapGrid;
        Engine.PhysicsTicksPerSecond = StepsPerSecond(1.0);
        Input.SetCustomMouseCursor(null);
        _audio?.StopAll();
        _session?.Dispose();
        _session = null;
        _store?.Dispose();
        _store = null;
    }

    public override void _PhysicsProcess(double delta)
    {
        if (_session is null) return;
        if (_session.Mode == SandboxMode.Play)
        {
            _session.Step();
            Present(teleport: false);
        }
    }

    public override void _Process(double delta)
    {
        if (_session is null) return;
        UpdateCameraPan((float)delta);
        _ui.UpdateLiveReadouts();
        _overlays.UpdateFrame();
    }

    private void UpdateCameraPan(float delta)
    {
        if (delta <= 0f || _ui.WantsKeyboard || _ui.ImeActive) return;
        if (Input.IsKeyPressed(Key.Ctrl) || Input.IsKeyPressed(Key.Alt) || Input.IsKeyPressed(Key.Meta)) return;

        var camBasis = _camera.GlobalTransform.Basis;
        var fwd = new Vector3(-camBasis.Z.X, 0f, -camBasis.Z.Z);
        if (fwd.LengthSquared() < 1e-4f)
            fwd = new Vector3(camBasis.Y.X, 0f, camBasis.Y.Z);
        fwd = fwd.LengthSquared() > 1e-6f ? fwd.Normalized() : Vector3.Forward;

        var right = new Vector3(camBasis.X.X, 0f, camBasis.X.Z);
        right = right.LengthSquared() > 1e-6f ? right.Normalized() : Vector3.Right;

        var move = Vector3.Zero;
        if (Input.IsKeyPressed(Key.W)) move += fwd;
        if (Input.IsKeyPressed(Key.S)) move -= fwd;
        if (Input.IsKeyPressed(Key.D)) move += right;
        if (Input.IsKeyPressed(Key.A)) move -= right;
        if (Input.IsKeyPressed(Key.E)) move += Vector3.Up;
        if (Input.IsKeyPressed(Key.Q)) move -= Vector3.Up;

        if (move.LengthSquared() > 1e-6f)
        {
            const float CameraMoveSpeed = 3.5f;
            _camera.PanWorld(move.Normalized() * (CameraMoveSpeed * delta));
        }
    }

    private static int StepsPerSecond(double scale) => (int)Math.Round(scale / SandboxSession.TickSeconds);

    private void SetSnapGrid()
    {
        var size = GetWindow().Size;
        SnapRes = Look.ComputeSnapRes(size);
        Look.Set("ps1_snap_res", SnapRes);
    }

    private Vector3? GetOrbitPivot()
    {
        if (_session is null) return null;
        if (SelectedEntityId is { } id)
        {
            foreach (var e in _session.Entities)
            {
                if (e.Id != id) continue;
                return e.Kind switch
                {
                    SandboxEntityKind.Fella => (_bodies.SkinOf(id)?.Centre ?? _bodies.EntityPoseOf(id)?.Origin ?? new Vector3(e.X, e.Y + 0.9f, e.Z)) + _fellaDragDelta,
                    SandboxEntityKind.Prop => _bodies.EntityPoseOf(id)?.Origin ?? new Vector3(e.X, e.Y, e.Z),
                    _ => new Vector3(e.X, e.Y, e.Z),
                };
            }
        }
        if (SelectedJointId is { } jid)
        {
            if (_session.JointOrigin(jid) is { } jo)
                return new Vector3(jo.X, jo.Y, jo.Z);
            foreach (var j in _session.Joints)
            {
                if (j.Id == jid) return new Vector3(j.AnchorX, j.AnchorY, j.AnchorZ);
            }
        }
        return _bodies.PuppetCentre ?? _camera.ViewCentre;
    }

    public SandboxEntityDef? GetEntityLiveDef(string id)
    {
        if (_session is null) return null;
        foreach (var e in _session.Entities)
        {
            if (e.Id == id) return e;
        }
        return null;
    }

    public SandboxEntityDef? GetEntityAuthoredDef(string id)
    {
        if (_session is null) return null;
        foreach (var e in _session.ExportScene().Entities)
        {
            if (e.Id == id) return e;
        }
        return null;
    }

    public SandboxJointDef? GetJointDef(string id)
    {
        if (_session is null) return null;
        foreach (var j in _session.Joints)
        {
            if (j.Id == id) return j;
        }
        return null;
    }

    public void SetStatus(string message)
    {
        StatusMessage = message;
        _ui.SetStatusText(message);
    }

    // --- Transport & TimeScale ---

    public void TogglePlayPause()
    {
        if (_session is null) return;
        if (_session.Mode == SandboxMode.Play) _session.Pause();
        else _session.Play();
        SyncMarkersOnly();
        SyncAudio();
        SetStatus(_session.Mode == SandboxMode.Play ? "Playing" : "Paused");
        _ui.Refresh();
    }

    public void StepOnce()
    {
        if (_session is null) return;
        _session.StepOnce();
        Present(teleport: false);
        SetStatus($"Stepped to tick {_session.TickIndex}");
    }

    public void DismissDeathPopup()
    {
        if (!DeathPopupVisible && string.IsNullOrEmpty(DeathPopupTitle) && string.IsNullOrEmpty(DeathPopupCause))
            return;
        DeathPopupVisible = false;
        DeathPopupTitle = string.Empty;
        DeathPopupCause = string.Empty;
        _deathPopupEntityId = null;
        _ui?.Refresh();
    }

    private void ClearDeathState()
    {
        _reportedDeadFellas.Clear();
        DeathPopupVisible = false;
        DeathPopupTitle = string.Empty;
        DeathPopupCause = string.Empty;
        _deathPopupEntityId = null;
    }

    public void ResetScene()
    {
        if (_session is null) return;
        CancelInteractions();
        _audio.StopAll();
        _session.ResetToSetup();
        _events.Clear();
        ClearDeathState();
        EnsureValidSelection();
        Present(teleport: true);
        SetStatus("Reset to Edit setup");
    }

    public void SetTimeScale(double scale)
    {
        TimeScale = scale;
        Engine.PhysicsTicksPerSecond = StepsPerSecond(scale);
        _ui.Refresh();
        SetStatus($"Time scale {scale:0.##}x ({Engine.PhysicsTicksPerSecond} Hz)");
    }

    // --- Scene Catalog & CultCache (.cc) ---

    public void LoadPreset(string presetKey)
    {
        if (_session is null) return;
        SandboxPresetEntry? found = null;
        foreach (var p in SandboxPresets.All)
        {
            if (p.Key == presetKey) { found = p; break; }
        }
        if (found is null)
        {
            SetStatus($"Unknown preset '{presetKey}'");
            return;
        }

        CancelInteractions();
        _audio.StopAll();
        _painBoxRestoreIntensity.Clear();
        _emitterRestoreIntensity.Clear();
        _events.Clear();
        ClearDeathState();
        var def = found.Build();
        _session.LoadScene(def);
        _spawnRingIndex = 0;
        PinnedFellaId = null;
        SelectedJointId = null;
        SelectedEntityId = _session.Entities.Count > 0 ? _session.Entities[0].Id : null;
        _ui.SetSceneName(def.Name);
        Present(teleport: true);
        SetStatus($"Loaded preset: {def.Name}");
    }

    public bool SaveSceneToStore(string key, string sceneName)
    {
        if (_session is null) return false;
        try
        {
            string trimmedName = string.IsNullOrWhiteSpace(sceneName) ? "Untitled" : sceneName.Trim();
            string recordKey = string.IsNullOrWhiteSpace(key) ? Slugify(trimmedName) : key.Trim();
            _session.SaveScene(recordKey, trimmedName);
            _ui.SetSceneName(trimmedName);
            _ui.RefreshSavedScenes(selectKey: recordKey);
            SetStatus($"Saved '{trimmedName}' ({recordKey}) to .cc");
            return true;
        }
        catch (Exception ex)
        {
            SetStatus($"Save failed: {ex.Message}");
            return false;
        }
    }

    public bool LoadSceneFromStore(string key)
    {
        if (_session is null || string.IsNullOrWhiteSpace(key)) return false;
        try
        {
            CancelInteractions();
            if (!_session.LoadSavedScene(key))
            {
                SetStatus($"Scene '{key}' not found in .cc store");
                return false;
            }
            _audio.StopAll();
            _painBoxRestoreIntensity.Clear();
            _emitterRestoreIntensity.Clear();
            _events.Clear();
            ClearDeathState();
            var exported = _session.ExportScene();
            PinnedFellaId = null;
            SelectedJointId = null;
            SelectedEntityId = _session.Entities.Count > 0 ? _session.Entities[0].Id : null;
            _ui.SetSceneName(exported.Name);
            Present(teleport: true);
            SetStatus($"Loaded '{exported.Name}' from .cc");
            return true;
        }
        catch (Exception ex)
        {
            SetStatus($"Load failed: {ex.Message}");
            return false;
        }
    }

    public bool DeleteSceneFromStore(string key)
    {
        if (_session is null || string.IsNullOrWhiteSpace(key)) return false;
        try
        {
            bool deleted = _session.DeleteSavedScene(key);
            _ui.RefreshSavedScenes();
            SetStatus(deleted ? $"Deleted saved scene '{key}'" : $"Scene '{key}' not found");
            return deleted;
        }
        catch (Exception ex)
        {
            SetStatus($"Delete failed: {ex.Message}");
            return false;
        }
    }

    // --- Tools & Selection ---

    public void SetTool(EditorTool tool)
    {
        CancelInteractions();

        Tool = tool;
        switch (tool)
        {
            case EditorTool.Knife:
                Input.SetCustomMouseCursor(ImageTexture.CreateFromImage(Look.KnifeCursor()), Input.CursorShape.Arrow, Vector2.Zero);
                break;
            case EditorTool.PainkillerSyringe:
                Input.SetCustomMouseCursor(ImageTexture.CreateFromImage(Look.SyringeCursor(Color.Color8(0x52, 0xe0, 0xa8))), Input.CursorShape.Arrow, Vector2.Zero);
                break;
            case EditorTool.HornySyringe:
                Input.SetCustomMouseCursor(ImageTexture.CreateFromImage(Look.SyringeCursor(Color.Color8(0xe0, 0x58, 0xa8))), Input.CursorShape.Arrow, Vector2.Zero);
                break;
            case EditorTool.ClottingSyringe:
                Input.SetCustomMouseCursor(ImageTexture.CreateFromImage(Look.SyringeCursor(Color.Color8(0xe0, 0x48, 0x48))), Input.CursorShape.Arrow, Vector2.Zero);
                break;
            default:
                Input.SetCustomMouseCursor(null);
                break;
        }

        _ui.Refresh();
        SetStatus($"Tool: {tool}");
    }

    public void SelectEntity(string? entityId)
    {
        SelectedEntityId = entityId;
        SelectedJointId = null;
        SyncMarkersOnly();
        _ui.Refresh();
    }

    public void SelectJoint(string? jointId)
    {
        SelectedJointId = jointId;
        SelectedEntityId = null;
        SyncMarkersOnly();
        _ui.Refresh();
    }

    public void TogglePinFella(string fellaId)
    {
        if (_session is null || string.IsNullOrEmpty(fellaId)) return;
        if (GetEntityLiveDef(fellaId) is not { Kind: SandboxEntityKind.Fella }) return;
        if (PinnedFellaId == fellaId)
        {
            PinnedFellaId = null;
            SetStatus($"Unpinned {fellaId}");
        }
        else
        {
            PinnedFellaId = fellaId;
            SetStatus($"Pinned {fellaId} to HUD");
        }
        _ui.Refresh();
        _overlays.UpdateFrame();
    }

    public void ClearPinnedFella()
    {
        if (PinnedFellaId is null) return;
        PinnedFellaId = null;
        SetStatus("Unpinned Fella");
        _ui.Refresh();
        _overlays.UpdateFrame();
    }

    public void FocusSelected()
    {
        if (GetOrbitPivot() is { } target)
        {
            _camera.Focus(target, 2.2f);
            SetStatus("Focused camera on selection");
        }
    }

    public string? DuplicateSelected()
    {
        if (_session is null || SelectedEntityId is null) return null;
        try
        {
            var newId = _session.DuplicateEntity(SelectedEntityId, (0.6f, 0f, 0.4f));
            SelectedEntityId = newId;
            SelectedJointId = null;
            Present(teleport: true);
            SetStatus($"Duplicated -> {newId}");
            return newId;
        }
        catch (Exception ex)
        {
            SetStatus($"Duplicate failed: {ex.Message}");
            return null;
        }
    }

    public bool DeleteSelected()
    {
        if (_session is null) return false;
        try
        {
            if (SelectedEntityId is { } eid)
            {
                if (_linkSourceEntityId == eid)
                {
                    _linkSourceEntityId = null;
                    _linkSourcePartIndex = -1;
                }
                bool ok = _session.RemoveEntity(eid);
                if (ok)
                {
                    _reportedDeadFellas.Remove(eid);
                    if (_deathPopupEntityId == eid)
                    {
                        DeathPopupVisible = false;
                        DeathPopupTitle = string.Empty;
                        DeathPopupCause = string.Empty;
                        _deathPopupEntityId = null;
                    }
                    if (PinnedFellaId == eid) PinnedFellaId = null;
                    SelectedEntityId = null;
                    Present(teleport: true);
                    SetStatus($"Removed entity {eid}");
                }
                return ok;
            }
            if (SelectedJointId is { } jid)
            {
                bool ok = _session.RemoveJoint(jid);
                if (ok)
                {
                    SelectedJointId = null;
                    Present(teleport: false);
                    SetStatus($"Removed joint {jid}");
                }
                return ok;
            }
            return false;
        }
        catch (Exception ex)
        {
            SetStatus($"Delete failed: {ex.Message}");
            return false;
        }
    }

    // --- Spawns (Asset Browser) ---

    private (float X, float Z) NextSpawnXZ()
    {
        int idx = _spawnRingIndex++;
        float angle = idx * 0.9f;
        float radius = 1.1f + (idx % 3) * 0.35f;
        return (MathF.Round(MathF.Cos(angle) * radius, 2), MathF.Round(MathF.Sin(angle) * radius, 2));
    }

    public string? SpawnFellaAsset(FellaBrainKind brain, bool restrained, string label)
    {
        if (_session is null) return null;
        try
        {
            var (x, z) = NextSpawnXZ();
            var id = _session.SpawnFella((x, 0f, z), brain, restrained: restrained, name: label);
            SelectedEntityId = id;
            SelectedJointId = null;
            Present(teleport: true);
            SetStatus($"Spawned {label} ({id})");
            return id;
        }
        catch (Exception ex)
        {
            SetStatus($"Spawn failed: {ex.Message}");
            return null;
        }
    }

    public string? SpawnPropAsset(SandboxPropShape shape, float y, (float X, float Y, float Z) size, float density, bool frozen, string label)
    {
        if (_session is null) return null;
        try
        {
            var (x, z) = NextSpawnXZ();
            float clampedY = MathF.Max(y, PropHalfHeight(shape, size.X, size.Y));
            var id = _session.SpawnProp(shape, (x, clampedY, z), size, density: density, frozen: frozen, name: label);
            SelectedEntityId = id;
            SelectedJointId = null;
            Present(teleport: true);
            SetStatus($"Spawned {label} ({id})");
            return id;
        }
        catch (Exception ex)
        {
            SetStatus($"Spawn failed: {ex.Message}");
            return null;
        }
    }

    private static float PropHalfHeight(SandboxPropShape shape, float sizeX, float sizeY) => shape switch
    {
        SandboxPropShape.Sphere => sizeX,
        SandboxPropShape.Capsule => sizeX + sizeY,
        _ => sizeY,
    };

    private float MinEntityY(string id, SandboxEntityKind kind) => kind switch
    {
        SandboxEntityKind.Fella => 0f,
        SandboxEntityKind.Prop => GetEntityLiveDef(id) is { } def ? PropHalfHeight(def.Shape, def.SizeX, def.SizeY) : 0f,
        _ => 0.05f,
    };

    public string? SpawnPainBoxAsset()
    {
        if (_session is null) return null;
        try
        {
            var (x, z) = NextSpawnXZ();
            var id = _session.SpawnPainBox((x, 1.1f, z), (0.20f, 0.20f, 0.20f), intensity: 0.8, name: "Pain Box");
            SelectedEntityId = id;
            SelectedJointId = null;
            Present(teleport: true);
            SetStatus($"Spawned Pain Box ({id})");
            return id;
        }
        catch (Exception ex)
        {
            SetStatus($"Spawn failed: {ex.Message}");
            return null;
        }
    }

    public string? SpawnEmitterAsset(Channel channel)
    {
        if (_session is null) return null;
        try
        {
            var (x, z) = NextSpawnXZ();
            string label = channel == Channel.Audio ? "Audio Emitter" : "Visual Emitter";
            var id = _session.SpawnEmitter(channel, (x, 1.4f, z), radius: 10f, intensity: 0.4, name: label);
            SelectedEntityId = id;
            SelectedJointId = null;
            Present(teleport: true);
            SetStatus($"Spawned {label} ({id})");
            return id;
        }
        catch (Exception ex)
        {
            SetStatus($"Spawn failed: {ex.Message}");
            return null;
        }
    }

    // --- Inspector Mutations ---

    public void RenameEntity(string id, string name)
    {
        if (_session is null) return;
        try
        {
            _session.RenameEntity(id, name.Trim());
            _ui.Refresh();
            SetStatus($"Renamed {id} -> {name.Trim()}");
        }
        catch (Exception ex)
        {
            SetStatus($"Rename failed: {ex.Message}");
            _ui.Refresh();
        }
    }

    public void SetEntityFrozen(string id, bool frozen)
    {
        if (_session is null) return;
        try
        {
            _session.SetEntityFrozen(id, frozen);
            Present(teleport: false);
            SetStatus($"{id} Frozen={frozen}");
        }
        catch (Exception ex)
        {
            SetStatus($"Freeze failed: {ex.Message}");
            _ui.Refresh();
        }
    }

    public void SetEntityTransform(string id, Vector3 position)
    {
        if (_session is null) return;
        try
        {
            _session.SetEntityTransform(id, (position.X, position.Y, position.Z));
            Present(teleport: true);
        }
        catch (Exception ex)
        {
            SetStatus($"Transform failed: {ex.Message}");
            _ui.Refresh();
        }
    }

    public void SetPropSize(string id, Vector3 size)
    {
        if (_session is null) return;
        try
        {
            _session.SetPropSize(id, (size.X, size.Y, size.Z));
            Present(teleport: true);
        }
        catch (Exception ex)
        {
            SetStatus($"Resize failed: {ex.Message}");
            _ui.Refresh();
        }
    }

    public void SetFellaBrain(string id, FellaBrainKind brain)
    {
        if (_session is null) return;
        try
        {
            _session.SetFellaBrain(id, brain);
            _reportedDeadFellas.Remove(id);
            if (_deathPopupEntityId == id)
            {
                DeathPopupVisible = false;
                DeathPopupTitle = string.Empty;
                DeathPopupCause = string.Empty;
                _deathPopupEntityId = null;
            }
            Present(teleport: false);
            SetStatus($"{id} Brain={brain}");
        }
        catch (Exception ex)
        {
            SetStatus($"SetBrain failed: {ex.Message}");
            _ui.Refresh();
        }
    }

    public void ReleaseFellaRestraints(string id)
    {
        if (_session is null) return;
        try
        {
            _session.ReleaseFellaRestraints(id);
            Present(teleport: false);
            SetStatus($"{id} restraints released");
        }
        catch (Exception ex)
        {
            SetStatus($"Release failed: {ex.Message}");
            _ui.Refresh();
        }
    }

    public void SetPainBoxEnabled(string id, bool enabled)
    {
        if (_session is null) return;
        var def = GetEntityLiveDef(id);
        if (def is null) return;
        try
        {
            if (enabled)
            {
                double restore = _painBoxRestoreIntensity.TryGetValue(id, out double v) && v > 0.0 ? v : 0.8;
                _session.SetPainBoxIntensity(id, restore);
            }
            else
            {
                if (def.Intensity > 0.0) _painBoxRestoreIntensity[id] = def.Intensity;
                _session.SetPainBoxIntensity(id, 0.0);
            }
            Present(teleport: false);
        }
        catch (Exception ex)
        {
            SetStatus($"PainBox toggle failed: {ex.Message}");
            _ui.Refresh();
        }
    }

    public void SetPainBoxIntensity(string id, double intensity)
    {
        if (_session is null) return;
        try
        {
            if (intensity > 0.0) _painBoxRestoreIntensity[id] = intensity;
            _session.SetPainBoxIntensity(id, intensity);
            Present(teleport: false);
        }
        catch (Exception ex)
        {
            SetStatus($"PainBox intensity failed: {ex.Message}");
            _ui.Refresh();
        }
    }

    public void SetPainBoxExtents(string id, Vector3 halfExtents)
    {
        if (_session is null) return;
        try
        {
            _session.SetPainBoxExtents(id, (halfExtents.X, halfExtents.Y, halfExtents.Z));
            Present(teleport: false);
        }
        catch (Exception ex)
        {
            SetStatus($"PainBox extents failed: {ex.Message}");
            _ui.Refresh();
        }
    }

    public void SetEmitterSilenced(string id, bool silenced)
    {
        if (_session is null) return;
        var def = GetEntityLiveDef(id);
        if (def is null) return;
        try
        {
            if (silenced)
            {
                if (def.Intensity > 0.0) _emitterRestoreIntensity[id] = def.Intensity;
                _session.SetEmitterIntensity(id, 0.0);
            }
            else
            {
                double restore = _emitterRestoreIntensity.TryGetValue(id, out double v) && v > 0.0 ? v : 0.3;
                _session.SetEmitterIntensity(id, restore);
            }
            Present(teleport: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Emitter silence failed: {ex.Message}");
            _ui.Refresh();
        }
    }

    public void SetEmitterIntensity(string id, double intensity)
    {
        if (_session is null) return;
        try
        {
            if (intensity > 0.0) _emitterRestoreIntensity[id] = intensity;
            _session.SetEmitterIntensity(id, intensity);
            Present(teleport: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Emitter intensity failed: {ex.Message}");
            _ui.Refresh();
        }
    }

    public void SetEmitterChannel(string id, Channel channel)
    {
        if (_session is null) return;
        try
        {
            _session.SetEmitterChannel(id, channel);
            Present(teleport: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Emitter channel failed: {ex.Message}");
            _ui.Refresh();
        }
    }

    public void SetEmitterRadius(string id, float radius)
    {
        if (_session is null) return;
        try
        {
            _session.SetEmitterRadius(id, radius);
            Present(teleport: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Emitter radius failed: {ex.Message}");
            _ui.Refresh();
        }
    }

    public void RemoveJoint(string jointId)
    {
        if (_session is null) return;
        if (_session.RemoveJoint(jointId))
        {
            if (SelectedJointId == jointId) SelectedJointId = null;
            Present(teleport: false);
            SetStatus($"Removed joint {jointId}");
        }
    }

    // --- Viewport Raycast Picking & Input ---

    public PickHit PickAt(Vector2 screenPoint, bool includeMarkers)
    {
        if (_session is null) return default;
        var origin = _camera.ProjectRayOrigin(screenPoint);
        var dir = _camera.ProjectRayNormal(screenPoint);
        var rayVec = dir * PickRayLength;

        float bestDist = PickRayLength + 1f;
        PickHit best = default;

        var physHit = _session.Raycast(new BodyPoint(origin.X, origin.Y, origin.Z), new BodyPoint(rayVec.X, rayVec.Y, rayVec.Z));
        if (physHit is { } ph)
        {
            var pt = new Vector3(ph.Point.X, ph.Point.Y, ph.Point.Z);
            var nm = new Vector3(ph.Normal.X, ph.Normal.Y, ph.Normal.Z);
            float dist = origin.DistanceTo(pt);
            bestDist = dist;
            SandboxEntityKind? kind = ph.IsGround ? null : GetEntityLiveDef(ph.EntityId)?.Kind;
            best = new PickHit(true, ph.IsGround, ph.IsGround ? null : ph.EntityId, ph.PartIndex, kind, pt, nm, dist);
        }

        if (includeMarkers)
        {
            foreach (var e in _session.Entities)
            {
                if (e.Kind == SandboxEntityKind.PainBox)
                {
                    var center = new Vector3(e.X, e.Y, e.Z);
                    var q = new Quaternion(e.RotX, e.RotY, e.RotZ, e.RotW);
                    if (q.LengthSquared() < 1e-8f) q = Quaternion.Identity; else q = q.Normalized();
                    var half = new Vector3(e.SizeX, e.SizeY, e.SizeZ);
                    if (RayOrientedBox(origin, dir, center, new Basis(q), half, out float t, out var localNormal) && t < bestDist)
                    {
                        bestDist = t;
                        best = new PickHit(true, false, e.Id, -1, SandboxEntityKind.PainBox, origin + dir * t, new Basis(q) * localNormal, t);
                    }
                }
                else if (e.Kind == SandboxEntityKind.Emitter)
                {
                    var center = new Vector3(e.X, e.Y, e.Z);
                    if (RaySphere(origin, dir, center, EmitterPickRadius, out float t) && t < bestDist)
                    {
                        bestDist = t;
                        var pt = origin + dir * t;
                        var nm = (pt - center).Normalized();
                        best = new PickHit(true, false, e.Id, -1, SandboxEntityKind.Emitter, pt, nm, t);
                    }
                }
            }
        }

        return best;
    }

    public PickHit PickForKnife(Vector2 screenPoint) =>
        PickSkinOrPhysics(screenPoint, preferPhysicsWhenSamePart: true);

    private PickHit PickSkinOrPhysics(Vector2 screenPoint, bool preferPhysicsWhenSamePart)
    {
        if (_session is null) return default;
        var physHit = PickAt(screenPoint, includeMarkers: false);
        var origin = _camera.ProjectRayOrigin(screenPoint);
        var dir = _camera.ProjectRayNormal(screenPoint);
        float maxDist = physHit.Hit ? physHit.Distance : PickRayLength;

        if (_bodies.TryPickSkin(origin, dir, maxDist, out var entityId, out int partIndex, out var point, out var normal, out float distance)
            && entityId is not null)
        {
            if (preferPhysicsWhenSamePart && physHit.Hit && !physHit.IsGround && physHit.EntityId == entityId && physHit.PartIndex == partIndex)
                return physHit;
            return new PickHit(true, false, entityId, partIndex, SandboxEntityKind.Fella, point, normal, distance);
        }

        return physHit;
    }

    public override void _UnhandledInput(InputEvent e)
    {
        if (_session is null) return;

        if (e is InputEventKey { Pressed: true, Echo: false } key)
        {
            if (_ui.WantsKeyboard || _ui.ImeActive) return;

            switch (key.Keycode)
            {
                case Key.Space:
                    TogglePlayPause();
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.Period:
                    StepOnce();
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.R:
                    ResetScene();
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.F:
                    FocusSelected();
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.Key1:
                    SetTool(EditorTool.SelectMove);
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.Key2:
                    SetTool(EditorTool.Grab);
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.Key3:
                    SetTool(EditorTool.Poke);
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.Key4:
                    SetTool(EditorTool.Knife);
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.Key5:
                    SetTool(EditorTool.Weld);
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.Key6:
                    SetTool(EditorTool.Rope);
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.Key7:
                    SetTool(EditorTool.PainkillerSyringe);
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.Key8:
                    SetTool(EditorTool.HornySyringe);
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.Key9:
                    SetTool(EditorTool.ClottingSyringe);
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.Delete:
                    DeleteSelected();
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.D when key.CtrlPressed:
                    DuplicateSelected();
                    GetViewport().SetInputAsHandled();
                    return;
            }
        }

        switch (e)
        {
            case InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.WheelUp or MouseButton.WheelDown } wheel when _grabbing:
            {
                var camPos = _camera.GlobalTransform.Origin;
                var camFwd = -_camera.GlobalTransform.Basis.Z;
                float step = (wheel.ButtonIndex == MouseButton.WheelUp ? 0.35f : -0.35f) * MathF.Max(1f, wheel.Factor);
                float curDepth = (_grabPlanePoint - camPos).Dot(camFwd);
                float nextDepth = Math.Clamp(curDepth + step, 0.4f, 20f);
                _grabPlanePoint += camFwd * (nextDepth - curDepth);
                if (IntersectPlane(_camera.ProjectRayOrigin(wheel.Position), _camera.ProjectRayNormal(wheel.Position), _grabPlanePoint, camFwd, out var hitPt))
                    _session.MoveGrab(new BodyPoint(hitPt.X, MathF.Max(0f, hitPt.Y), hitPt.Z));
                GetViewport().SetInputAsHandled();
                break;
            }

            case InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left } press when !OrbitCamera.Binds(press):
                HandleLeftPress(press.Position, press.ShiftPressed);
                GetViewport().SetInputAsHandled();
                break;

            case InputEventMouseMotion motion:
                HandleMouseMove(motion.Position, motion.ShiftPressed, motion.ButtonMask);
                break;

            case InputEventMouseButton { Pressed: false, ButtonIndex: MouseButton.Left }:
                HandleLeftRelease();
                break;
        }
    }

    private void HandleLeftPress(Vector2 screenPos, bool shiftPressed)
    {
        if (_session is null) return;

        switch (Tool)
        {
            case EditorTool.SelectMove:
            {
                var hit = PickAt(screenPos, includeMarkers: true);
                if (!hit.Hit || hit.IsGround || hit.EntityId is null)
                {
                    SelectedEntityId = null;
                    SelectedJointId = null;
                    SyncMarkersOnly();
                    _ui.Refresh();
                    return;
                }

                SelectedEntityId = hit.EntityId;
                SelectedJointId = null;
                var kind = hit.Kind ?? SandboxEntityKind.Prop;
                if (kind == SandboxEntityKind.Fella && _session.Mode != SandboxMode.Edit)
                {
                    SyncMarkersOnly();
                    _ui.Refresh();
                    SetStatus("Fella selected (switch to Edit via Reset to move, or use Grab in Play)");
                    return;
                }

                var def = kind == SandboxEntityKind.Fella ? GetEntityAuthoredDef(hit.EntityId) : GetEntityLiveDef(hit.EntityId);
                if (def is not null)
                {
                    _dragEntityId = hit.EntityId;
                    _dragKind = kind;
                    _dragPlaneOrigin = hit.Point;
                    _dragStartEntityPos = new Vector3(def.X, def.Y, def.Z);
                    _fellaDragDelta = Vector3.Zero;
                    _dragShift = shiftPressed;
                    _dragStartHit = IntersectDragPlane(screenPos, _dragPlaneOrigin, shiftPressed) ?? hit.Point;
                }
                SyncMarkersOnly();
                _ui.Refresh();
                break;
            }

            case EditorTool.Grab:
            {
                var hit = PickAt(screenPos, includeMarkers: false);
                if (!hit.Hit || hit.IsGround || hit.EntityId is null) return;
                SelectedEntityId = hit.EntityId;
                SelectedJointId = null;
                try
                {
                    _session.BeginGrab(hit.EntityId, hit.PartIndex, new BodyPoint(hit.Point.X, hit.Point.Y, hit.Point.Z));
                    _grabbing = true;
                    _grabPlanePoint = hit.Point;
                    _ui.Refresh();
                    SetStatus(_session.Mode == SandboxMode.Play ? $"Grabbing {hit.EntityId}" : $"Grabbing {hit.EntityId} (press Space to Play)");
                }
                catch (Exception ex)
                {
                    SetStatus($"Grab failed: {ex.Message}");
                }
                break;
            }

            case EditorTool.Poke:
            {
                var hit = PickSkinOrPhysics(screenPos, preferPhysicsWhenSamePart: false);
                if (!hit.Hit || hit.IsGround || hit.EntityId is null) return;
                SelectedEntityId = hit.EntityId;
                SelectedJointId = null;
                if (GetEntityLiveDef(hit.EntityId) is { Frozen: true })
                {
                    SyncMarkersOnly();
                    _ui.Refresh();
                    SetStatus($"{hit.EntityId} is Frozen — unfreeze in Inspector to poke");
                    return;
                }
                var ray = _camera.ProjectRayNormal(screenPos);
                var dir = new Vector3(ray.X, ray.Y + 0.12f, ray.Z).Normalized();
                float mag = Math.Clamp(_session.BodyMass(hit.EntityId, hit.PartIndex) * 4.5f, 15f, 5000f);
                var impulse = dir * mag;
                try
                {
                    _session.Poke(hit.EntityId, hit.PartIndex, new BodyPoint(hit.Point.X, hit.Point.Y, hit.Point.Z), new BodyPoint(impulse.X, impulse.Y, impulse.Z));
                    if (_session.Mode == SandboxMode.Play)
                        _audio.PlayOneShot(OneShotSoundKind.PokeTap, hit.Point);
                    Present(teleport: false);
                    SetStatus(_session.Mode == SandboxMode.Play ? $"Poked {hit.EntityId}" : $"Poked {hit.EntityId} (press Space to Play)");
                }
                catch (Exception ex)
                {
                    SetStatus($"Poke failed: {ex.Message}");
                }
                break;
            }

            case EditorTool.Knife:
            {
                _knifeDragging = true;
                _knifeLastScreenPos = screenPos;
                _knifeLastCutEntityId = null;
                _knifeLastCutPartIndex = -1;
                _knifeLastCutWorldPoint = Vector3.Zero;
                _knifeAirDistancePx = 0f;
                TryKnifeCutAt(screenPos, isStab: true, stepPx: 0f);
                Present(teleport: false);
                break;
            }

            case EditorTool.Weld:
                HandleLinkToolPress(screenPos, SandboxJointKind.Weld);
                break;

            case EditorTool.Rope:
                HandleLinkToolPress(screenPos, SandboxJointKind.Rope);
                break;

            case EditorTool.PainkillerSyringe:
            case EditorTool.HornySyringe:
            case EditorTool.ClottingSyringe:
                HandleSyringePress(screenPos, Tool);
                break;
        }
    }

    private void HandleLinkToolPress(Vector2 screenPos, SandboxJointKind kind)
    {
        if (_session is null) return;
        string label = kind == SandboxJointKind.Rope ? "Rope" : "Weld";
        var hit = PickSkinOrPhysics(screenPos, preferPhysicsWhenSamePart: true);
        if (_linkSourceEntityId is null)
        {
            if (!hit.Hit || hit.IsGround || hit.EntityId is null)
            {
                SetStatus($"{label}: click first Fella or Prop");
                return;
            }
            _linkSourceEntityId = hit.EntityId;
            _linkSourcePartIndex = hit.PartIndex;
            _linkSourcePoint = hit.Point;
            SyncMarkersOnly();
            SetStatus($"{label} source: {hit.EntityId} — click target entity or ground");
            return;
        }

        if (!hit.Hit)
        {
            _linkSourceEntityId = null;
            _linkSourcePartIndex = -1;
            SyncMarkersOnly();
            SetStatus($"{label} cancelled");
            return;
        }
        if (!hit.IsGround && hit.EntityId == _linkSourceEntityId && hit.PartIndex == _linkSourcePartIndex)
        {
            _linkSourceEntityId = null;
            _linkSourcePartIndex = -1;
            SyncMarkersOnly();
            SetStatus($"{label} cancelled (same part)");
            return;
        }

        string src = _linkSourceEntityId;
        string? entityBId = hit.IsGround ? null : hit.EntityId;
        int? partBIndex = hit.IsGround ? null : (hit.PartIndex >= 0 ? hit.PartIndex : null);
        try
        {
            string jid;
            if (kind == SandboxJointKind.Rope)
            {
                jid = _session.CreateJoint(
                    SandboxJointKind.Rope,
                    src,
                    _linkSourcePartIndex,
                    entityBId,
                    partBIndex,
                    (_linkSourcePoint.X, _linkSourcePoint.Y, _linkSourcePoint.Z),
                    anchorB: (hit.Point.X, hit.Point.Y, hit.Point.Z));
                _audio.PlayOneShot(OneShotSoundKind.PokeTap, (_linkSourcePoint + hit.Point) * 0.5f, pitch: 0.75f);
            }
            else
            {
                var anchor = hit.IsGround ? _linkSourcePoint : (_linkSourcePoint + hit.Point) * 0.5f;
                jid = _session.CreateJoint(
                    SandboxJointKind.Weld,
                    src,
                    _linkSourcePartIndex,
                    entityBId,
                    partBIndex,
                    (anchor.X, anchor.Y, anchor.Z));
                _audio.PlayOneShot(OneShotSoundKind.WeldClink, anchor);
            }
            _linkSourceEntityId = null;
            _linkSourcePartIndex = -1;
            SelectedEntityId = null;
            SelectedJointId = jid;
            Present(teleport: false);
            if (kind == SandboxJointKind.Rope)
                SetStatus(entityBId is null ? $"Roped {src} to Ground -> {jid}" : $"Roped {src} <-> {entityBId} -> {jid}");
            else
                SetStatus(entityBId is null ? $"Pinned {src} to Ground -> {jid}" : $"Welded {src} <-> {entityBId} -> {jid}");
        }
        catch (Exception ex)
        {
            _linkSourceEntityId = null;
            _linkSourcePartIndex = -1;
            SyncMarkersOnly();
            SetStatus($"{label} failed: {ex.Message}");
        }
    }

    private void HandleSyringePress(Vector2 screenPos, EditorTool tool)
    {
        if (_session is null) return;
        var hit = PickSkinOrPhysics(screenPos, preferPhysicsWhenSamePart: false);
        if (!hit.Hit || hit.IsGround || hit.EntityId is null) return;
        SelectedEntityId = hit.EntityId;
        SelectedJointId = null;

        if (GetEntityLiveDef(hit.EntityId) is not { Kind: SandboxEntityKind.Fella })
        {
            SyncMarkersOnly();
            _ui.Refresh();
            SetStatus("Syringe: click a Fella");
            return;
        }
        if (_session.Mode != SandboxMode.Play)
        {
            SyncMarkersOnly();
            _ui.Refresh();
            SetStatus("Syringe requires Play mode (press Space to Play)");
            return;
        }

        bool causedStroke = false;
        bool ok = tool switch
        {
            EditorTool.PainkillerSyringe => _session.InjectPainkiller(hit.EntityId),
            EditorTool.HornySyringe => _session.InjectHorny(hit.EntityId),
            EditorTool.ClottingSyringe => _session.InjectClotting(hit.EntityId, out causedStroke),
            _ => false,
        };
        if (!ok)
        {
            SyncMarkersOnly();
            _ui.Refresh();
            SetStatus($"{hit.EntityId} is Dead — syringe refused");
            return;
        }

        float pitch = tool switch
        {
            EditorTool.PainkillerSyringe => 0.95f,
            EditorTool.HornySyringe => 1.12f,
            _ => 0.85f,
        };
        string label = tool switch
        {
            EditorTool.PainkillerSyringe => "Painkiller",
            EditorTool.HornySyringe => "Horny",
            _ => "Clotting",
        };
        _audio.PlayOneShot(OneShotSoundKind.SyringeInject, hit.Point, pitch: pitch);
        Present(teleport: false);
        SetStatus(causedStroke
            ? $"Injected Clotting into {hit.EntityId} — no active bleed, triggered STROKE!"
            : $"Injected {label} into {hit.EntityId}");
    }

    private void HandleMouseMove(Vector2 screenPos, bool shiftPressed, MouseButtonMask buttonMask)
    {
        if (_session is null) return;

        if (_knifeDragging)
        {
            if ((buttonMask & MouseButtonMask.Left) == 0)
            {
                EndKnifeDrag();
                return;
            }

            var delta = screenPos - _knifeLastScreenPos;
            float segLen = delta.Length();
            if (segLen < KnifeMinDragStepPx) return;

            int steps = Math.Clamp((int)MathF.Ceiling(segLen / KnifeSampleSpacingPx), 1, KnifeMaxSamplesPerMove);
            float stepPx = segLen / steps;
            bool anyCut = false;
            for (int i = 1; i <= steps; i++)
            {
                var sample = _knifeLastScreenPos.Lerp(screenPos, (float)i / steps);
                if (TryKnifeCutAt(sample, isStab: false, stepPx))
                    anyCut = true;
            }
            _knifeLastScreenPos = screenPos;
            if (anyCut) Present(teleport: false);
            return;
        }

        if (_grabbing)
        {
            var camForward = -_camera.GlobalTransform.Basis.Z;
            if (IntersectPlane(_camera.ProjectRayOrigin(screenPos), _camera.ProjectRayNormal(screenPos), _grabPlanePoint, camForward, out var hitPt))
            {
                _session.MoveGrab(new BodyPoint(hitPt.X, MathF.Max(0f, hitPt.Y), hitPt.Z));
            }
            return;
        }

        if (_dragEntityId is { } id)
        {
            if (shiftPressed != _dragShift)
            {
                _dragShift = shiftPressed;
                if (_dragKind == SandboxEntityKind.Fella)
                {
                    _dragStartEntityPos += _fellaDragDelta;
                    _fellaDragDelta = Vector3.Zero;
                }
                else if (GetEntityLiveDef(id) is { } cur)
                {
                    _dragStartEntityPos = new Vector3(cur.X, cur.Y, cur.Z);
                }
                _dragPlaneOrigin = _dragStartEntityPos;
                _dragStartHit = IntersectDragPlane(screenPos, _dragPlaneOrigin, shiftPressed) ?? _dragPlaneOrigin;
                return;
            }

            if (IntersectDragPlane(screenPos, _dragPlaneOrigin, shiftPressed) is not { } planePt) return;
            var delta = planePt - _dragStartHit;
            if (_dragKind == SandboxEntityKind.Fella)
            {
                if (_dragStartEntityPos.Y + delta.Y < 0f)
                    delta.Y = -_dragStartEntityPos.Y;
                _fellaDragDelta = delta;
                SyncMarkersOnly();
            }
            else
            {
                var next = _dragStartEntityPos + delta;
                float minY = MinEntityY(id, _dragKind);
                if (next.Y < minY) next.Y = minY;
                try
                {
                    _session.SetEntityTransform(id, (next.X, next.Y, next.Z));
                    Present(teleport: true);
                }
                catch (Exception ex)
                {
                    SetStatus($"Move failed: {ex.Message}");
                    _dragEntityId = null;
                }
            }
        }
    }

    private void HandleLeftRelease()
    {
        EndKnifeDrag();
        if (_grabbing)
        {
            _session?.EndGrab();
            _grabbing = false;
        }

        if (_dragEntityId is { } id)
        {
            _dragEntityId = null;
            if (_dragKind == SandboxEntityKind.Fella)
            {
                var delta = _fellaDragDelta;
                _fellaDragDelta = Vector3.Zero;
                if (delta.LengthSquared() > 1e-6f && _session is not null && _session.Mode == SandboxMode.Edit)
                {
                    var next = _dragStartEntityPos + delta;
                    try
                    {
                        _session.SetEntityTransform(id, (next.X, next.Y, next.Z));
                        Present(teleport: true);
                        SetStatus($"Moved {id} to ({next.X:0.00}, {next.Y:0.00}, {next.Z:0.00})");
                    }
                    catch (Exception ex)
                    {
                        SyncMarkersOnly();
                        SetStatus($"Move failed: {ex.Message}");
                    }
                }
                else
                {
                    SyncMarkersOnly();
                }
            }
        }
    }

    private Vector3? IntersectDragPlane(Vector2 screenPos, Vector3 planeOrigin, bool vertical)
    {
        var rayOrigin = _camera.ProjectRayOrigin(screenPos);
        var rayDir = _camera.ProjectRayNormal(screenPos);
        Vector3 normal;
        var fwd = -_camera.GlobalTransform.Basis.Z;
        if (vertical)
        {
            normal = new Vector3(fwd.X, 0f, fwd.Z);
            normal = normal.LengthSquared() < 1e-4f ? Vector3.Back : normal.Normalized();
        }
        else
        {
            normal = fwd.LengthSquared() < 1e-4f ? Vector3.Back : fwd.Normalized();
        }
        return IntersectPlane(rayOrigin, rayDir, planeOrigin, normal, out var pt) ? pt : null;
    }

    private static bool IntersectPlane(Vector3 rayOrigin, Vector3 rayDir, Vector3 planePoint, Vector3 planeNormal, out Vector3 hit)
    {
        float denom = rayDir.Dot(planeNormal);
        if (MathF.Abs(denom) < 1e-5f)
        {
            hit = default;
            return false;
        }
        float t = (planePoint - rayOrigin).Dot(planeNormal) / denom;
        if (t < 0f || t > 100f)
        {
            hit = default;
            return false;
        }
        hit = rayOrigin + rayDir * t;
        return true;
    }

    private static bool RaySphere(Vector3 origin, Vector3 dir, Vector3 center, float radius, out float t)
    {
        var oc = origin - center;
        float b = oc.Dot(dir);
        float c = oc.Dot(oc) - radius * radius;
        float disc = b * b - c;
        if (disc < 0f) { t = 0f; return false; }
        float sq = MathF.Sqrt(disc);
        float t0 = -b - sq;
        if (t0 >= 0f) { t = t0; return true; }
        float t1 = -b + sq;
        if (t1 >= 0f) { t = t1; return true; }
        t = 0f;
        return false;
    }

    private static bool RayOrientedBox(Vector3 origin, Vector3 dir, Vector3 center, Basis basis, Vector3 halfExtents, out float tHit, out Vector3 localNormal)
    {
        var inv = basis.Transposed();
        var ro = inv * (origin - center);
        var rd = inv * dir;

        float tMin = 0f;
        float tMax = PickRayLength;
        localNormal = Vector3.Up;

        for (int axis = 0; axis < 3; axis++)
        {
            float o = ro[axis];
            float d = rd[axis];
            float h = halfExtents[axis];
            if (MathF.Abs(d) < 1e-6f)
            {
                if (o < -h || o > h) { tHit = 0f; return false; }
                continue;
            }
            float invD = 1f / d;
            float t1 = (-h - o) * invD;
            float t2 = (h - o) * invD;
            var n1 = Vector3.Zero;
            n1[axis] = -1f;
            if (t1 > t2)
            {
                (t1, t2) = (t2, t1);
                n1[axis] = 1f;
            }
            if (t1 > tMin)
            {
                tMin = t1;
                localNormal = n1;
            }
            if (t2 < tMax) tMax = t2;
            if (tMin > tMax) { tHit = 0f; return false; }
        }
        tHit = tMin;
        return true;
    }

    private bool TryKnifeCutAt(Vector2 screenPos, bool isStab, float stepPx)
    {
        if (_session is null) return false;

        var hit = PickForKnife(screenPos);
        if (!hit.Hit || hit.IsGround || hit.EntityId is null || hit.PartIndex < 0 ||
            (hit.Kind ?? GetEntityLiveDef(hit.EntityId)?.Kind) != SandboxEntityKind.Fella)
        {
            if (isStab)
                SetStatus("Knife: click or drag across a Fella body part to cut");
            else
                _knifeAirDistancePx += stepPx;
            return false;
        }

        int targetPart = _session.ResolveWoundPart(
            hit.EntityId,
            hit.PartIndex,
            new BodyPoint(hit.Point.X, hit.Point.Y, hit.Point.Z));

        bool reenteredFromAir = _knifeAirDistancePx >= KnifeReenterAirPx;
        _knifeAirDistancePx = 0f;

        if (!isStab && !reenteredFromAir &&
            _knifeLastCutEntityId == hit.EntityId &&
            _knifeLastCutPartIndex == targetPart &&
            hit.Point.DistanceTo(_knifeLastCutWorldPoint) < KnifeSamePartSpacingM)
        {
            return false;
        }

        if (isStab || _knifeLastCutEntityId is null)
        {
            SelectedEntityId = hit.EntityId;
            SelectedJointId = null;
        }

        bool cut = _session.Wound(
            hit.EntityId,
            targetPart,
            new BodyPoint(hit.Point.X, hit.Point.Y, hit.Point.Z),
            new BodyPoint(hit.Normal.X, hit.Normal.Y, hit.Normal.Z),
            WoundTool.Knife);

        _knifeLastCutEntityId = hit.EntityId;
        _knifeLastCutPartIndex = targetPart;
        _knifeLastCutWorldPoint = hit.Point;

        var part = SeatedPuppet.Plan.Parts[targetPart];
        if (cut)
        {
            ulong now = Time.GetTicksMsec();
            if (isStab || !_hasKnifeSound || now - _lastKnifeSoundMsec >= KnifeSoundCooldownMsec)
            {
                _audio.PlayOneShot(OneShotSoundKind.KnifeSlash, hit.Point);
                _hasKnifeSound = true;
                _lastKnifeSoundMsec = now;
            }
            SetStatus($"Cut {hit.EntityId} ({part.Label})");
            return true;
        }

        SetStatus($"Cannot cut {hit.EntityId} ({part.Label})");
        return false;
    }

    private void EndKnifeDrag()
    {
        _knifeDragging = false;
        _knifeLastCutEntityId = null;
        _knifeLastCutPartIndex = -1;
        _knifeLastCutWorldPoint = Vector3.Zero;
        _knifeAirDistancePx = 0f;
    }

    private void CancelInteractions()
    {
        if (_grabbing)
        {
            _session?.EndGrab();
            _grabbing = false;
        }
        EndKnifeDrag();
        _dragEntityId = null;
        _fellaDragDelta = Vector3.Zero;
        _linkSourceEntityId = null;
        _linkSourcePartIndex = -1;
        SyncMarkersOnly();
    }

    private void EnsureValidSelection()
    {
        if (_session is null) return;
        if (SelectedEntityId is not null && GetEntityLiveDef(SelectedEntityId) is null)
            SelectedEntityId = null;
        if (SelectedJointId is not null && GetJointDef(SelectedJointId) is null)
            SelectedJointId = null;
        if (PinnedFellaId is not null && GetEntityLiveDef(PinnedFellaId) is not { Kind: SandboxEntityKind.Fella })
            PinnedFellaId = null;
    }

    private void SyncMarkersOnly()
    {
        if (_session is null) return;
        _markers.Sync(_session, _bodies, SelectedEntityId, SelectedJointId, _linkSourceEntityId, _fellaDragDelta, _linkSourcePartIndex);
    }

    private void Present(bool teleport)
    {
        if (_session is null) return;
        _bodies.Sync(_session.View, teleport);
        _blood.Sync(_session.View);

        bool jointChanged = false;
        int n;
        while ((n = _session.DrainEvents(_eventScratch)) > 0)
        {
            for (int i = 0; i < n; i++)
            {
                var ev = _eventScratch[i];
                _events.Add(ev);
                if (ev.BrokenJointId is { } broken)
                {
                    jointChanged = true;
                    if (ev.EntityId != broken)
                    {
                        var pos = _bodies.EntityPoseOf(ev.EntityId)?.Origin ?? _camera.ViewCentre;
                        _audio.PlayOneShot(OneShotSoundKind.SeverSnap, pos);
                    }
                    else
                    {
                        var pos = _markers.JointPositionOf(broken) ?? _camera.ViewCentre;
                        _audio.PlayOneShot(OneShotSoundKind.WeldClink, pos, gainDb: -2f, pitch: 0.78f);
                    }
                    if (SelectedJointId == broken) SelectedJointId = null;
                    SetStatus($"Joint broken: {broken}");
                }
                if ((ev.Events & TickEvents.Died) != 0 && _reportedDeadFellas.Add(ev.EntityId))
                {
                    if (_session.GetFellaState(ev.EntityId) is { Dead: true } deadSt)
                    {
                        string displayName = GetEntityLiveDef(ev.EntityId) is { } def && !string.IsNullOrWhiteSpace(def.Name)
                            ? def.Name
                            : ev.EntityId;
                        _deathPopupEntityId = ev.EntityId;
                        DeathPopupTitle = $"{displayName} Died";
                        DeathPopupCause = $"Cause of death: {DeathCauseFormatter.Format(in deadSt)}";
                        DeathPopupVisible = true;
                    }
                }
            }
        }
        int impacts;
        while ((impacts = _session.DrainImpacts(_impactScratch)) > 0)
        {
            for (int i = 0; i < impacts; i++)
            {
                var imp = _impactScratch[i];
                float strength = MathF.Max(imp.ApproachSpeed / 6.0f, imp.Impulse / 180.0f);
                _audio.PlayImpact(new Vector3(imp.Point.X, imp.Point.Y, imp.Point.Z), strength);
            }
        }
        if (jointChanged) EnsureValidSelection();

        SyncMarkersOnly();
        SyncAudio();
        _ui.Refresh();
    }

    private void SyncAudio()
    {
        if (_session is null) return;
        if (_session.Mode == SandboxMode.Edit)
        {
            _audio.ClearAmbient();
            _audio.SetPaused(false);
            return;
        }

        _audio.BeginAmbientSync();
        foreach (var e in _session.Entities)
        {
            if (e.Kind == SandboxEntityKind.PainBox)
            {
                double intensity = _session.GetLiveIntensity(e.Id);
                _audio.SyncAmbient(e.Id, AmbientSoundKind.PainBox, new Vector3(e.X, e.Y, e.Z), intensity);
            }
            else if (e.Kind == SandboxEntityKind.Emitter && SandboxAudio.ClassifyEmitter(e) is { } kind)
            {
                double intensity = _session.GetLiveIntensity(e.Id);
                _audio.SyncAmbient(e.Id, kind, new Vector3(e.X, e.Y, e.Z), intensity);
            }
        }
        _audio.EndAmbientSync();
        _audio.SetPaused(_session.Mode == SandboxMode.Pause);
    }

    private static string Slugify(string name)
    {
        Span<char> buf = stackalloc char[Math.Min(name.Length, 48)];
        int len = 0;
        bool lastDash = false;
        foreach (char ch in name)
        {
            if (len >= buf.Length) break;
            if (char.IsLetterOrDigit(ch))
            {
                buf[len++] = char.ToLowerInvariant(ch);
                lastDash = false;
            }
            else if (!lastDash && len > 0)
            {
                buf[len++] = '-';
                lastDash = true;
            }
        }
        while (len > 0 && buf[len - 1] == '-') len--;
        return len > 0 ? new string(buf[..len]) : "scene";
    }
}
