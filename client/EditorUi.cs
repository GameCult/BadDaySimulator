using System;
using System.Collections.Generic;
using System.Globalization;
using BadDay.Core;
using BadDay.Ymir;
using GameCult.Thing.Contract;
using GameCult.Thing.Contract.Authoring;
using Godot;
using Lodur;
using static BadDay.Client.ThingV2Native;

namespace BadDay.Client;

internal static class DeathCauseFormatter
{
    public static string Format(in SandboxFellaState st) => st.DeathCause switch
    {
        DeathCause.VitalTissue => "Fatal Tissue Trauma",
        DeathCause.BloodLoss => "Blood Loss",
        DeathCause.Stroke => "Stroke",
        DeathCause.Consciousness => (st.Occlusion >= 0.5 || st.AirwayLiquid > 1e-6)
            ? "Asphyxiation / Hypoxia"
            : "Loss of Consciousness",
        _ => st.DeathCause.ToString(),
    };
}

/// <summary>
/// Thing 2.1 <c>surface.v2</c> + <c>hb-gpu</c> 3D scene-editor UI (<c>CanvasLayer.Layer = 1</c>).
/// Projects <see cref="SandboxSession"/> and <see cref="EditorMain"/> into <see cref="EditorUiState"/>
/// with a transparent center viewport hole (<see cref="ThingV2Canvas.WantsPointer"/> == false)
/// and dispatches all user actions through <see cref="ProviderSurface{EditorUi}"/> commands.
/// </summary>
public partial class EditorUi : ThingV2Canvas
{
    private static readonly ColorToken PanelBg = ColorToken.FromRgba(0x14, 0x16, 0x1a, 0xea);
    private static readonly ColorToken PanelBgOpaque = ColorToken.FromRgba(0x14, 0x16, 0x1a, 0xf8);
    private static readonly ColorToken InsetBg = ColorToken.FromRgba(0x10, 0x12, 0x16, 0xf2);
    private static readonly ColorToken PanelBorder = ColorToken.FromRgba(0x2c, 0x32, 0x3c, 0xff);
    private static readonly ColorToken BrightBorder = ColorToken.FromRgba(0x46, 0x52, 0x64, 0xff);
    private static readonly ColorToken AccentColor = ColorToken.FromRgba(0x64, 0xa0, 0xe0, 0xff);
    private static readonly ColorToken InkColor = ColorToken.FromRgba(0xe8, 0xe8, 0xe4, 0xff);
    private static readonly ColorToken MutedColor = ColorToken.FromRgba(0x9a, 0xa2, 0xb0, 0xff);
    private static readonly ColorToken MeterTrackBg = ColorToken.FromRgba(0x1c, 0x1c, 0x20, 0xff);
    private static readonly ColorToken DividerFill = ColorToken.FromRgba(0x2c, 0x32, 0x3c, 0xff);

    private static readonly ColorToken FellaBadgeColor = ColorToken.FromRgba(0xe0, 0x9e, 0x58, 0xff);
    private static readonly ColorToken PropBadgeColor = ColorToken.FromRgba(0x8c, 0xa8, 0xc8, 0xff);
    private static readonly ColorToken PainBoxBadgeColor = ColorToken.FromRgba(0xd8, 0x44, 0x3c, 0xff);
    private static readonly ColorToken AudioBadgeColor = ColorToken.FromRgba(0x52, 0xb8, 0x98, 0xff);
    private static readonly ColorToken VisualBadgeColor = ColorToken.FromRgba(0xe0, 0xc0, 0x4c, 0xff);
    private static readonly ColorToken JointBadgeColor = ColorToken.FromRgba(0x7c, 0x9c, 0xff, 0xff);

    private static readonly TextToken HeadingFont = TextToken.Custom("bds.heading");
    private static readonly TextToken LabelFont = TextToken.Custom("bds.label");
    private static readonly TextToken ValueFont = TextToken.Custom("bds.value");
    private static readonly TextToken MonoFont = TextToken.Custom("bds.mono");
    private static readonly TextToken StatusFont = TextToken.Custom("bds.status");
    private static readonly TextToken DimFont = TextToken.Custom("bds.dim");

    private static readonly IReadOnlyDictionary<string, ThingRgba> DarkThemeColors = new Dictionary<string, ThingRgba>(StringComparer.Ordinal)
    {
        ["thing.surface"] = new(0x14, 0x16, 0x1a, 0xf2),
        ["thing.control.fill"] = new(0x22, 0x26, 0x2e, 0xff),
        ["thing.control.border"] = new(0x36, 0x3e, 0x4a, 0xff),
        ["thing.control.accent"] = new(0x64, 0xa0, 0xe0, 0xff),
        ["thing.control.text"] = new(0xe8, 0xe8, 0xe4, 0xff),
        ["thing.control.disabled"] = new(0x1a, 0x1d, 0x23, 0xff),
        ["thing.placeholder"] = new(0x78, 0x80, 0x8e, 0xff),
        ["thing.focus"] = new(0x64, 0xa0, 0xe0, 0xff),
        ["thing.selection"] = new(0x36, 0x56, 0x7a, 0xff),
        ["thing.caret"] = new(0xe8, 0xe8, 0xe4, 0xee),
        ["thing.composition"] = new(0x64, 0xa0, 0xe0, 0x55),
        ["thing.scrollbar.thumb"] = new(0x9a, 0xa2, 0xb0, 0x77),
        ["thing.scrim"] = new(0x00, 0x00, 0x00, 0x99),
        ["thing.error"] = new(0xd8, 0x44, 0x3c, 0xff),
        ["thing.plot.mark"] = new(0x64, 0xa0, 0xe0, 0xff),
    };

    private static readonly ThingTextStyleDef[] CompactTextStyles =
    {
        new("title", new(0xe8, 0xe8, 0xe4, 0xff), 14.0f, Bold: true, UseMono: false, Weight: 700f),
        new("body", new(0xe8, 0xe8, 0xe4, 0xff), 12.0f, Bold: false, UseMono: false, Weight: 400f),
        new("thing.text", new(0xe8, 0xe8, 0xe4, 0xff), 12.0f, Bold: false, UseMono: false, Weight: 400f),
        new("thing.text.placeholder", new(0x78, 0x80, 0x8e, 0xff), 12.0f, Bold: false, UseMono: false, Weight: 400f),
        new("bds.heading", new(0xe8, 0xe8, 0xe4, 0xff), 12.5f, Bold: true, UseMono: false, Weight: 650f),
        new("bds.label", new(0x9a, 0xa2, 0xb0, 0xff), 11.0f, Bold: false, UseMono: false, Weight: 500f),
        new("bds.value", new(0xe8, 0xe8, 0xe4, 0xff), 11.0f, Bold: false, UseMono: false, Weight: 400f),
        new("bds.mono", new(0xe8, 0xe8, 0xe4, 0xff), 10.5f, Bold: false, UseMono: true),
        new("bds.status", new(0xe8, 0xe8, 0xe4, 0xff), 11.0f, Bold: false, UseMono: false, Weight: 500f),
        new("bds.dim", new(0x9a, 0xa2, 0xb0, 0xff), 10.5f, Bold: false, UseMono: false, Weight: 400f),
    };

    private readonly EditorMain _main;
    private readonly EditorUiState _state = new();
    private string _assetCategory = "All";
    private string _currentPresetKey = "preset:pain-box-chamber";
    private string _currentSceneName = "Pain Box Chamber";
    private string _statusText = "Ready";
    private string? _lastSelectionToken;
    private ulong _lastAdmittedFingerprint;
    private bool _hasAdmitted;
    private float _inspectorScrollY;
    private EditorSavedRow[] _savedRows = Array.Empty<EditorSavedRow>();

    public Vector2 LastPointerPos { get; private set; } = new(-1f, -1f);

    internal ProviderSurface<EditorUi> Surface { get; private set; } = null!;
    internal StateHandle<EditorUiState> StateHandle { get; private set; } = null!;
    internal EditorUiState CurrentState => _state;
    internal InputHandle<string> SceneNameInputHandle { get; private set; } = null!;
    internal InputHandle<string> PresetSelectHandle { get; private set; } = null!;
    internal InputHandle<string> EntityNameInputHandle { get; private set; } = null!;
    internal InputHandle<bool> FrozenToggleHandle { get; private set; } = null!;
    internal InputHandle<string> PosXInputHandle { get; private set; } = null!;
    internal InputHandle<string> PosYInputHandle { get; private set; } = null!;
    internal InputHandle<string> PosZInputHandle { get; private set; } = null!;
    internal InputHandle<string> SizeXInputHandle { get; private set; } = null!;
    internal InputHandle<string> SizeYInputHandle { get; private set; } = null!;
    internal InputHandle<string> SizeZInputHandle { get; private set; } = null!;
    internal InputHandle<FellaBrainKind> BrainSelectHandle { get; private set; } = null!;
    internal InputHandle<bool> PainBoxEnabledToggleHandle { get; private set; } = null!;
    internal InputHandle<double> PainBoxIntensitySliderHandle { get; private set; } = null!;
    internal InputHandle<string> PainBoxExtXInputHandle { get; private set; } = null!;
    internal InputHandle<string> PainBoxExtYInputHandle { get; private set; } = null!;
    internal InputHandle<string> PainBoxExtZInputHandle { get; private set; } = null!;
    internal InputHandle<bool> EmitterSilencedToggleHandle { get; private set; } = null!;
    internal InputHandle<double> EmitterIntensitySliderHandle { get; private set; } = null!;
    internal InputHandle<Channel> EmitterChannelSelectHandle { get; private set; } = null!;
    internal InputHandle<string> EmitterRadiusInputHandle { get; private set; } = null!;

    public EditorUi(EditorMain main)
    {
        _main = main ?? throw new ArgumentNullException(nameof(main));
        Layer = 1;
        IsExternalDragActive = () => _main.HasActiveViewportDrag;
    }

    internal override bool HandleInputEvent(InputEvent e)
    {
        if (e is InputEventMouseMotion mm)
        {
            LastPointerPos = ToUiLogicalPos(mm.Position);
            bool claimed = base.HandleInputEvent(e);
            _main.Overlays?.UpdateFrame();
            return claimed;
        }
        if (e is InputEventMouseButton mb)
        {
            Vector2 pos = ToUiLogicalPos(mb.Position);
            LastPointerPos = pos;
            if (mb.Pressed && mb.ButtonIndex is MouseButton.WheelUp or MouseButton.WheelDown)
            {
                Vector2 vpSize = GetUiLogicalViewportSize();
                if (pos.X >= vpSize.X - EditorLayoutMetrics.InspectorWidth &&
                    pos.Y >= EditorLayoutMetrics.TopToolbarHeight &&
                    pos.Y <= vpSize.Y - EditorLayoutMetrics.AssetBrowserHeight)
                {
                    float step = (mb.Factor > 0f ? mb.Factor : 1f) * 24f;
                    float delta = mb.ButtonIndex == MouseButton.WheelDown ? step : -step;
                    _inspectorScrollY = Math.Clamp(_inspectorScrollY + delta, 0f, MaxInspectorScroll(vpSize.Y));
                }
            }
            bool claimed = base.HandleInputEvent(e);
            _main.Overlays?.UpdateFrame();
            return claimed;
        }
        return base.HandleInputEvent(e);
    }

    private Vector2 ToUiLogicalPos(Vector2 pos)
    {
        Viewport? vp = GetViewport();
        if (vp is null) return pos;
        Vector2 visibleSize = vp.GetVisibleRect().Size;
        if (visibleSize.X <= 0f || visibleSize.Y <= 0f) return pos;
        return vp.GetCanvasTransform().AffineInverse() * pos;
    }

    private Vector2 GetUiLogicalViewportSize()
    {
        Vector2 size = GetViewport()?.GetVisibleRect().Size ?? new Vector2(1280f, 720f);
        if (size.X < 1f || size.Y < 1f) size = new Vector2(1280f, 720f);
        return size;
    }

    private float MaxInspectorScroll(float vpHeight)
    {
        if (!_state.ShowEntity || !_state.ShowFella) return 0f;
        float middleHeight = MathF.Max(0f, vpHeight - EditorLayoutMetrics.TopToolbarHeight - EditorLayoutMetrics.AssetBrowserHeight);
        float middleInnerHeight = MathF.Max(0f, middleHeight - EditorLayoutMetrics.DockInset * 2f);
        float contentHeight = EditorLayoutMetrics.InspectorMetersTopOffset(_state.TransformEditable)
                            - EditorLayoutMetrics.DockInset
                            + StatBarDocs.StatIds.Length * EditorLayoutMetrics.InspectorBarHeight
                            + (StatBarDocs.StatIds.Length - 1) * EditorLayoutMetrics.InspectorBarGap;
        return MathF.Max(0f, contentHeight - middleInnerHeight);
    }

    public bool TryHitStatBar(Vector2 logicalPos, out string statId, out Rect2 barRect)
    {
        statId = string.Empty;
        barRect = default;
        if (logicalPos.X < 0f || logicalPos.Y < 0f) return false;

        Vector2 vpSize = GetUiLogicalViewportSize();
        float middleTop = EditorLayoutMetrics.TopToolbarHeight;
        float middleBottom = vpSize.Y - EditorLayoutMetrics.AssetBrowserHeight;

        if (_state.ShowEntity && _state.ShowFella && !_state.SavedMenuOpen)
        {
            float inspLeft = vpSize.X - EditorLayoutMetrics.InspectorWidth + EditorLayoutMetrics.DockInset;
            float inspWidth = EditorLayoutMetrics.InspectorWidth - EditorLayoutMetrics.DockInset * 2f;
            if (logicalPos.X >= inspLeft && logicalPos.X <= inspLeft + inspWidth &&
                logicalPos.Y >= middleTop && logicalPos.Y <= middleBottom)
            {
                float maxScroll = MaxInspectorScroll(vpSize.Y);
                float scrollY = Math.Clamp(_inspectorScrollY, 0f, maxScroll);
                float metersTop = middleTop + EditorLayoutMetrics.InspectorMetersTopOffset(_state.TransformEditable) - scrollY;
                float stride = EditorLayoutMetrics.InspectorBarHeight + EditorLayoutMetrics.InspectorBarGap;
                for (int i = 0; i < StatBarDocs.StatIds.Length; i++)
                {
                    float y = metersTop + i * stride;
                    if (logicalPos.Y >= y && logicalPos.Y <= y + EditorLayoutMetrics.InspectorBarHeight)
                    {
                        statId = StatBarDocs.StatIds[i];
                        barRect = new Rect2(inspLeft, y, inspWidth, EditorLayoutMetrics.InspectorBarHeight);
                        return true;
                    }
                }
            }
        }

        if (_state.HasPinnedFella)
        {
            float cardLeft = EditorLayoutMetrics.DockInset + EditorLayoutMetrics.PinnedCardInset;
            float cardWidth = EditorLayoutMetrics.HierarchyWidth - cardLeft * 2f;
            float cardTop = middleBottom - EditorLayoutMetrics.DockInset - EditorLayoutMetrics.PinnedCardHeight;
            float barsTop = cardTop + EditorLayoutMetrics.PinnedCardInset + EditorLayoutMetrics.PinnedCardBarsTopOffset;
            float stride = EditorLayoutMetrics.PinnedBarHeight + EditorLayoutMetrics.PinnedBarGap;
            if (logicalPos.X >= cardLeft && logicalPos.X <= cardLeft + cardWidth &&
                logicalPos.Y >= barsTop && logicalPos.Y <= barsTop + StatBarDocs.StatIds.Length * stride)
            {
                for (int i = 0; i < StatBarDocs.StatIds.Length; i++)
                {
                    float y = barsTop + i * stride;
                    if (logicalPos.Y >= y && logicalPos.Y <= y + EditorLayoutMetrics.PinnedBarHeight)
                    {
                        statId = StatBarDocs.StatIds[i];
                        barRect = new Rect2(cardLeft, y, cardWidth, EditorLayoutMetrics.PinnedBarHeight);
                        return true;
                    }
                }
            }
        }

        return false;
    }

    public override void _Ready()
    {
        base._Ready();

        Session.ApplyDefaultTheme(DarkThemeColors, scrollbarWidth: 5f, textStyles: CompactTextStyles);

        var wire = ThingWire.ForTypes(typeof(EditorUiState));
        Surface = ProviderSurface<EditorUi>.Define(
            "bds.editor",
            "main",
            1,
            "Bad Day Simulator — Scene Editor",
            BuildSurface,
            wire);

        Session.RegisterSurface(Surface, this, show: true);

        RefreshSavedScenes();
        Refresh();
    }

    public void SetAssetCategory(string category)
    {
        _assetCategory = category is "Puppets" or "Props" or "Devices" ? category : "All";
        _state.CatAllActive = _assetCategory == "All";
        _state.CatPuppetsActive = _assetCategory == "Puppets";
        _state.CatPropsActive = _assetCategory == "Props";
        _state.CatDevicesActive = _assetCategory == "Devices";
        _state.ShowPuppets = _assetCategory is "All" or "Puppets";
        _state.ShowProps = _assetCategory is "All" or "Props";
        _state.ShowDevices = _assetCategory is "All" or "Devices";
        AdmitIfChanged();
    }

    public void SetSceneName(string name)
    {
        _currentSceneName = name ?? string.Empty;
        _state.SceneName = _currentSceneName;
        Session.ResetDrafts();
        AdmitIfChanged();
    }

    public void SetStatusText(string text)
    {
        _statusText = text ?? string.Empty;
        _state.StatusText = _statusText;
        AdmitIfChanged();
    }

    public void RefreshSavedScenes(string? selectKey = null)
    {
        if (_main.Failure is not null)
        {
            _savedRows = Array.Empty<EditorSavedRow>();
        }
        else
        {
            var entries = _main.Session.ListSavedScenes();
            var rows = new EditorSavedRow[entries.Count];
            for (int i = 0; i < entries.Count; i++)
            {
                rows[i] = new EditorSavedRow
                {
                    Key = entries[i].Key,
                    Name = entries[i].Name,
                    Label = $"{entries[i].Name} [{entries[i].Key}]",
                };
            }
            _savedRows = rows;
        }

        _state.SavedScenes = _savedRows;
        _state.HasSavedScenes = _savedRows.Length > 0;
        _state.NoSavedScenes = _savedRows.Length == 0;
        _state.SavedSummary = $"Saved ({_savedRows.Length})";
        AdmitIfChanged();
    }

    public void Refresh()
    {
        if (Surface is null) return;

        if (_main.Failure is not null)
        {
            _state.ModeAndStatusBadge = "ERROR";
            _state.StatusText = _main.StatusMessage;
            AdmitIfChanged();
            return;
        }

        var session = _main.Session;
        bool isPlay = session.Mode == SandboxMode.Play;
        _state.PlayPauseLabel = isPlay ? "Pause" : "Play";
        _state.ShowPlayIcon = !isPlay;
        _state.ShowPauseIcon = isPlay;

        _state.Scale01Active = Math.Abs(_main.TimeScale - 0.1) < 1e-4;
        _state.Scale025Active = Math.Abs(_main.TimeScale - 0.25) < 1e-4;
        _state.Scale05Active = Math.Abs(_main.TimeScale - 0.5) < 1e-4;
        _state.Scale10Active = Math.Abs(_main.TimeScale - 1.0) < 1e-4;

        _state.ToolSelectActive = _main.Tool == EditorTool.SelectMove;
        _state.ToolGrabActive = _main.Tool == EditorTool.Grab;
        _state.ToolPokeActive = _main.Tool == EditorTool.Poke;
        _state.ToolKnifeActive = _main.Tool == EditorTool.Knife;
        _state.ToolWeldActive = _main.Tool == EditorTool.Weld;
        _state.ToolRopeActive = _main.Tool == EditorTool.Rope;
        _state.ToolPainkillerActive = _main.Tool == EditorTool.PainkillerSyringe;
        _state.ToolHornyActive = _main.Tool == EditorTool.HornySyringe;
        _state.ToolClottingActive = _main.Tool == EditorTool.ClottingSyringe;

        _state.PresetKey = _currentPresetKey;
        _state.SceneName = _currentSceneName;
        _state.StatusText = _statusText;

        var entities = session.Entities;
        var joints = session.Joints;
        _state.HierarchyCounts = $"{entities.Count}E / {joints.Count}J";
        _state.HasEntities = entities.Count > 0;
        _state.HasJoints = joints.Count > 0;

        var entityRows = new EditorEntityRow[entities.Count];
        for (int i = 0; i < entities.Count; i++)
        {
            var e = entities[i];
            entityRows[i] = new EditorEntityRow
            {
                Id = e.Id,
                Name = e.Name,
                Selected = e.Id == _main.SelectedEntityId,
                IsFella = e.Kind == SandboxEntityKind.Fella,
                IsProp = e.Kind == SandboxEntityKind.Prop,
                IsPainBox = e.Kind == SandboxEntityKind.PainBox,
                IsAudioEmitter = e.Kind == SandboxEntityKind.Emitter && e.Channel == Channel.Audio,
                IsVisualEmitter = e.Kind == SandboxEntityKind.Emitter && e.Channel == Channel.Visual,
            };
        }
        _state.Entities = entityRows;

        var jointRows = new EditorJointRow[joints.Count];
        for (int i = 0; i < joints.Count; i++)
        {
            var j = joints[i];
            string target = j.EntityBId ?? "World";
            jointRows[i] = new EditorJointRow
            {
                Id = j.Id,
                Label = $"{j.Kind} ({j.EntityAId}->{target})",
                Selected = j.Id == _main.SelectedJointId,
            };
        }
        _state.Joints = jointRows;

        bool hasEntity = _main.SelectedEntityId is not null;
        bool hasJoint = _main.SelectedJointId is not null;
        _state.HasEntity = hasEntity;
        _state.HasSelection = hasEntity || hasJoint;

        string? selToken = hasEntity ? $"E:{_main.SelectedEntityId}" : (hasJoint ? $"J:{_main.SelectedJointId}" : null);
        if (!string.Equals(selToken, _lastSelectionToken, StringComparison.Ordinal))
        {
            _lastSelectionToken = selToken;
            _inspectorScrollY = 0f;
            Session.ResetDrafts();
        }

        var selEntity = hasEntity ? _main.GetEntityLiveDef(_main.SelectedEntityId!) : null;
        var selJoint = hasJoint ? _main.GetJointDef(_main.SelectedJointId!) : null;

        _state.InspectorEmpty = selEntity is null && selJoint is null;
        _state.ShowEntity = selEntity is not null;
        _state.ShowJoint = selJoint is not null;

        if (selEntity is not null)
        {
            _state.EntityIdKind = $"{selEntity.Id} ({selEntity.Kind})";
            _state.EntityName = selEntity.Name;

            bool canFreeze = selEntity.Kind is SandboxEntityKind.Fella or SandboxEntityKind.Prop;
            _state.CanFreeze = canFreeze;
            if (canFreeze) _state.EntityFrozen = selEntity.Frozen;

            bool isFella = selEntity.Kind == SandboxEntityKind.Fella;
            bool fellaEdit = isFella && session.Mode == SandboxMode.Edit;
            var txDef = fellaEdit ? (_main.GetEntityAuthoredDef(selEntity.Id) ?? selEntity) : selEntity;
            bool editableTx = !isFella || fellaEdit;

            _state.TransformHeader = isFella
                ? (fellaEdit ? "Transform (Edit Offset)" : "Pelvis Pose (Play Read-Only)")
                : "Transform";
            _state.TransformEditable = editableTx;
            _state.TransformReadOnly = !editableTx;
            _state.PosXText = Fmt2(txDef.X);
            _state.PosYText = Fmt2(txDef.Y);
            _state.PosZText = Fmt2(txDef.Z);
            _state.PosReadOnlyText = $"X: {Fmt2(txDef.X)}  Y: {Fmt2(txDef.Y)}  Z: {Fmt2(txDef.Z)}";

            _state.ShowProp = selEntity.Kind == SandboxEntityKind.Prop;
            _state.ShowFella = selEntity.Kind == SandboxEntityKind.Fella;
            _state.ShowPainBox = selEntity.Kind == SandboxEntityKind.PainBox;
            _state.ShowEmitter = selEntity.Kind == SandboxEntityKind.Emitter;

            if (selEntity.Kind == SandboxEntityKind.Prop)
            {
                _state.PropInfo = $"Shape: {selEntity.Shape} | Density: {selEntity.Density:0}";
                _state.SizeXText = Fmt2(selEntity.SizeX);
                _state.SizeYText = Fmt2(selEntity.SizeY);
                _state.SizeZText = Fmt2(selEntity.SizeZ);
                _state.SizeYEditable = selEntity.Shape != SandboxPropShape.Sphere;
                _state.SizeYReadOnly = !_state.SizeYEditable;
                _state.SizeZEditable = selEntity.Shape == SandboxPropShape.Box;
                _state.SizeZReadOnly = !_state.SizeZEditable;
            }
            else if (selEntity.Kind == SandboxEntityKind.Fella)
            {
                _state.FellaBrain = selEntity.Brain;
                _state.CanReleaseRestraints = selEntity.Restrained;
            }
            else if (selEntity.Kind == SandboxEntityKind.PainBox)
            {
                _state.PainBoxEnabled = selEntity.Intensity > 0.0;
                _state.PainBoxIntensity = selEntity.Intensity;
                _state.PainBoxIntensityText = $"Intensity: {selEntity.Intensity.ToString("0.00", CultureInfo.InvariantCulture)}";
                _state.PainBoxExtXText = Fmt2(selEntity.SizeX);
                _state.PainBoxExtYText = Fmt2(selEntity.SizeY);
                _state.PainBoxExtZText = Fmt2(selEntity.SizeZ);
            }
            else if (selEntity.Kind == SandboxEntityKind.Emitter)
            {
                _state.EmitterSilenced = selEntity.Intensity <= 0.0;
                _state.EmitterIntensity = selEntity.Intensity;
                _state.EmitterIntensityText = $"Intensity: {selEntity.Intensity.ToString("0.00", CultureInfo.InvariantCulture)}";
                _state.EmitterChannel = selEntity.Channel;
                _state.EmitterRadiusText = Fmt2(selEntity.Radius);
            }
        }
        else
        {
            _state.ShowProp = false;
            _state.ShowFella = false;
            _state.ShowPainBox = false;
            _state.ShowEmitter = false;
        }

        if (selJoint is not null)
        {
            string partA = selJoint.PartAIndex >= 0 ? $"#{selJoint.PartAIndex}" : "Body";
            string partB = selJoint.EntityBId is null ? "World Ground" : (selJoint.PartBIndex is { } pb && pb >= 0 ? $"{selJoint.EntityBId}#{pb}" : selJoint.EntityBId);
            if (selJoint.Kind == SandboxJointKind.Rope)
            {
                _state.JointInfo = $"Joint: {selJoint.Id}\nKind: {selJoint.Kind}\nA: {selJoint.EntityAId} ({partA})\nB: {partB}\nEnd A: ({Fmt2(selJoint.AnchorX)}, {Fmt2(selJoint.AnchorY)}, {Fmt2(selJoint.AnchorZ)})\nEnd B: ({Fmt2(selJoint.AnchorBX)}, {Fmt2(selJoint.AnchorBY)}, {Fmt2(selJoint.AnchorBZ)})\nRestLen: {Fmt2(selJoint.RestLength)} | BreakForce: {selJoint.BreakForce}";
            }
            else
            {
                _state.JointInfo = $"Joint: {selJoint.Id}\nKind: {selJoint.Kind}\nA: {selJoint.EntityAId} ({partA})\nB: {partB}\nAnchor: ({Fmt2(selJoint.AnchorX)}, {Fmt2(selJoint.AnchorY)}, {Fmt2(selJoint.AnchorZ)})\nBreakForce: {selJoint.BreakForce}";
            }
        }

        ProjectLiveReadouts(admit: false);
        AdmitIfChanged();
    }

    public void UpdateLiveReadouts()
    {
        ProjectLiveReadouts(admit: true);
    }

    private void ProjectLiveReadouts(bool admit)
    {
        if (_main.Failure is not null || Surface is null) return;
        var session = _main.Session;
        var blood = session.BloodView;
        _state.ModeAndStatusBadge = $"{session.Mode.ToString().ToUpperInvariant()} | t={session.TickIndex} | Blood: {blood.LiveDrops} drops, {blood.WetCount} wet";
        _state.DeathPopupVisible = _main.DeathPopupVisible;
        _state.DeathPopupTitle = _main.DeathPopupTitle;
        _state.DeathPopupCause = _main.DeathPopupCause;

        bool selectedPinned = _main.SelectedEntityId is not null &&
                              string.Equals(_main.SelectedEntityId, _main.PinnedFellaId, StringComparison.Ordinal);
        _state.IsSelectedFellaPinned = selectedPinned;
        _state.PinButtonLabel = selectedPinned ? "Pinned (Unpin)" : "Pin to HUD";

        if (_main.PinnedFellaId is { } pinnedId &&
            _main.GetEntityLiveDef(pinnedId) is { Kind: SandboxEntityKind.Fella } pinnedDef &&
            session.GetFellaState(pinnedId) is { } pst)
        {
            _state.HasPinnedFella = true;
            _state.PinnedFellaName = string.IsNullOrWhiteSpace(pinnedDef.Name) ? pinnedId : pinnedDef.Name;
            string pStatus = pst.Dead ? $"DEAD ({DeathCauseFormatter.Format(in pst)})" : $"{pst.GoalId} | {(pst.WillBroken ? "BROKEN" : "Intact")}";
            string pWoundParts = FormatWoundedParts(session.FellaPlan, pst.WoundedPartMask, maxItems: 2);
            string pWoundText = pWoundParts.Length > 0 ? $"W:{pst.Wounds} ({pWoundParts})" : $"W:{pst.Wounds}";
            string pSevered = FormatSeveredJoints(session.FellaPlan, pst.SeveredJointMask, maxItems: 2);
            string pSeveredText = pSevered.Length > 0 ? $"\nSev: {pSevered}" : string.Empty;
            _state.PinnedFellaStatus = $"{pStatus}\n{pWoundText}{pSeveredText}";
            _state.PinnedPainPips = EditorUiState.PipsFor(pst.Pain);
            _state.PinnedPainValue = Fmt2(pst.Pain);
            _state.PinnedStrainPips = EditorUiState.PipsFor(pst.Strain);
            _state.PinnedStrainValue = Fmt2(pst.Strain);
            _state.PinnedArousalPips = EditorUiState.PipsFor(pst.Arousal);
            _state.PinnedArousalValue = Fmt2(pst.Arousal);
            _state.PinnedHornyPips = EditorUiState.PipsFor(pst.Horny);
            _state.PinnedHornyValue = Fmt2(pst.Horny);
            _state.PinnedWillPips = EditorUiState.PipsFor(pst.Will);
            _state.PinnedWillValue = Fmt2(pst.Will);
            _state.PinnedResolvePips = EditorUiState.PipsFor(pst.Resolve);
            _state.PinnedResolveValue = Fmt2(pst.Resolve);
            _state.PinnedAirHungerPips = EditorUiState.PipsFor(pst.AirHunger);
            _state.PinnedAirHungerValue = Fmt2(pst.AirHunger);
            _state.PinnedConsciousnessPips = EditorUiState.PipsFor(pst.Consciousness);
            _state.PinnedConsciousnessValue = Fmt2(pst.Consciousness);
            _state.PinnedBloodLossPips = EditorUiState.PipsFor(pst.BloodLoss);
            _state.PinnedBloodLossValue = Fmt2(pst.BloodLoss);
        }
        else
        {
            _state.HasPinnedFella = false;
            _state.PinnedFellaName = string.Empty;
            _state.PinnedFellaStatus = string.Empty;
        }

        if (_main.SelectedEntityId is { } id && _main.GetEntityLiveDef(id) is { } live)
        {
            if (live.Kind == SandboxEntityKind.Fella && _state.ShowFella)
            {
                if (session.GetFellaState(id) is { } st)
                {
                    _state.PainPips = EditorUiState.PipsFor(st.Pain);
                    _state.PainValue = Fmt2(st.Pain);
                    _state.StrainPips = EditorUiState.PipsFor(st.Strain);
                    _state.StrainValue = Fmt2(st.Strain);
                    _state.ArousalPips = EditorUiState.PipsFor(st.Arousal);
                    _state.ArousalValue = Fmt2(st.Arousal);
                    _state.HornyPips = EditorUiState.PipsFor(st.Horny);
                    _state.HornyValue = Fmt2(st.Horny);
                    _state.WillPips = EditorUiState.PipsFor(st.Will);
                    _state.WillValue = Fmt2(st.Will);
                    _state.ResolvePips = EditorUiState.PipsFor(st.Resolve);
                    _state.ResolveValue = Fmt2(st.Resolve);
                    _state.AirHungerPips = EditorUiState.PipsFor(st.AirHunger);
                    _state.AirHungerValue = Fmt2(st.AirHunger);
                    _state.ConsciousnessPips = EditorUiState.PipsFor(st.Consciousness);
                    _state.ConsciousnessValue = Fmt2(st.Consciousness);
                    _state.BloodLossPips = EditorUiState.PipsFor(st.BloodLoss);
                    _state.BloodLossValue = Fmt2(st.BloodLoss);

                    string status = st.Dead ? $"DEAD ({DeathCauseFormatter.Format(in st)})" : (st.WillBroken ? "BROKEN" : "Intact");
                    string analgesiaText = st.Analgesia > 0.01 ? $" | Analgesia: {Fmt2(st.Analgesia)}" : string.Empty;
                    string clottingText = st.Clotting > 0.01 ? $" | Clot: {Fmt2(st.Clotting)}" : string.Empty;
                    string woundedParts = FormatWoundedParts(session.FellaPlan, st.WoundedPartMask);
                    string woundedText = woundedParts.Length > 0 ? $" ({woundedParts})" : string.Empty;
                    string severedJoints = FormatSeveredJoints(session.FellaPlan, st.SeveredJointMask);
                    string severedText = severedJoints.Length > 0 ? $"\nSevered: {severedJoints}" : string.Empty;
                    _state.FellaStats = $"Goal: {st.GoalId} | Breaks: {st.Breaks} ({status})\nWounds: {st.Wounds}{woundedText} | BloodLoss: {Fmt2(st.BloodLoss)}{analgesiaText}\nAirway: Liq={Fmt2(st.AirwayLiquid)} Occ={Fmt2(st.Occlusion)}{clottingText}{severedText}";
                    _state.CanReleaseRestraints = st.Restrained;

                    if (session.Mode != SandboxMode.Edit)
                    {
                        _state.PosXText = Fmt2(st.Pelvis.X);
                        _state.PosYText = Fmt2(st.Pelvis.Y);
                        _state.PosZText = Fmt2(st.Pelvis.Z);
                        _state.PosReadOnlyText = $"X: {Fmt2(st.Pelvis.X)}  Y: {Fmt2(st.Pelvis.Y)}  Z: {Fmt2(st.Pelvis.Z)}";
                    }
                }
            }
            else if (live.Kind == SandboxEntityKind.Prop && _state.ShowEntity && session.Mode == SandboxMode.Play)
            {
                _state.PosXText = Fmt2(live.X);
                _state.PosYText = Fmt2(live.Y);
                _state.PosZText = Fmt2(live.Z);
            }
        }

        if (admit)
            AdmitIfChanged();
    }

    private void AdmitIfChanged()
    {
        if (Surface is null || StateHandle is null) return;
        ulong fp = _state.ComputeFingerprint();
        if (_hasAdmitted && fp == _lastAdmittedFingerprint) return;
        _lastAdmittedFingerprint = fp;
        _hasAdmitted = true;
        Session.AdmitState(StateHandle, _state);
        MarkDirty();
    }

    private void BuildSurface(UiBuilder<EditorUi> ui)
    {
        var st = ui.State<EditorUiState>("editor-state", "bds.editor");
        StateHandle = st;

        var presetOptions = new SelectOption[SandboxPresets.All.Count];
        for (int i = 0; i < SandboxPresets.All.Count; i++)
            presetOptions[i] = new SelectOption(SandboxPresets.All[i].Key, SandboxPresets.All[i].Name);

        ui.Column(root =>
        {
            BuildTopToolbar(root, st, presetOptions);

            root.Row(middle =>
            {
                BuildHierarchyDock(middle, st);

                // Transparent center viewport hole: no Background, no Border -> WantsPointer == false
                middle.Spacer(grow: 1.0, id: "viewport-hole");

                BuildInspectorDock(middle, st);
            }, new LayoutStyle
            {
                Grow = 1.0,
                Shrink = 1.0,
                Width = Dim.Percent(100),
                Gap = 0,
            }, id: "middle-row");

            BuildAssetBrowser(root, st);

            root.Row(popupHost =>
            {
                popupHost.Column(card =>
                {
                    card.Row(hdr =>
                    {
                        hdr.Text(st.Bind(s => s.DeathPopupTitle), HeadingFont, wrap: false, id: "death-popup-title");
                        hdr.Spacer(grow: 1.0);
                        hdr.Command("cmd.death_popup.dismiss", (self, _) =>
                        {
                            self._main.DismissDeathPopup();
                            return Reply.Complete();
                        });
                        PaddedTextButton(hdr, "Dismiss", (self, _) =>
                        {
                            self._main.DismissDeathPopup();
                            return Reply.Complete();
                        }, id: "btn-death-popup-dismiss");
                    }, new LayoutStyle
                    {
                        Width = Dim.Percent(100),
                        AlignItems = new ItemAlignCenter(),
                        Gap = 8,
                    });

                    card.Text(st.Bind(s => s.DeathPopupCause), ValueFont, wrap: true, id: "death-popup-cause");
                }, new LayoutStyle
                {
                    Width = Dim.Px(320),
                    Background = new SolidFill(PanelBgOpaque),
                    Border = new Border(new SolidFill(PainBoxBadgeColor), 1.5),
                    Radii = CornerRadii.Uniform(4),
                    Padding = Pad.Symmetric(10, 7),
                    Gap = 4,
                    Shadow = new GameCult.Thing.Contract.DropShadow(0, 4, 12, ColorToken.FromRgba(0, 0, 0, 200)),
                }, id: "death-popup-card");
            }, new LayoutStyle
            {
                Position = new PositionAbsolute(),
                Inset = new Edges(
                    top: Dim.Auto,
                    right: Dim.Px(EditorLayoutMetrics.InspectorWidth),
                    bottom: Dim.Px(EditorLayoutMetrics.AssetBrowserHeight + 8f),
                    left: Dim.Px(EditorLayoutMetrics.HierarchyWidth)),
                JustifyContent = new ContentAlignCenter(),
                AlignItems = new ItemAlignEnd(),
            }, id: "death-popup-host").Visible(st.Bind(s => s.DeathPopupVisible));
        }, new LayoutStyle
        {
            Width = Dim.Percent(100),
            Height = Dim.Percent(100),
            Gap = 0,
        }, id: "editor-root");
    }

    private void BuildTopToolbar(UiBuilder<EditorUi> root, StateHandle<EditorUiState> st, SelectOption[] presetOptions)
    {
        root.Column(toolbar =>
        {
            // Row 1: Transport + TimeScale + Tools + Mono Status Badge
            toolbar.Row(row1 =>
            {
                IconTextButton(
                    row1,
                    id: "btn-play-pause",
                    commandId: "cmd.transport.play_pause",
                    buildIcons: ic =>
                    {
                        ic.Path(EditorIcons.Size, EditorIcons.Size, EditorIcons.Play, EditorIcons.KeyPlay, new SolidFill(InkColor), stroke: null, id: "icon-play")
                            .Visible(st.Bind(s => s.ShowPlayIcon));
                        ic.Path(EditorIcons.Size, EditorIcons.Size, EditorIcons.Pause, EditorIcons.KeyPause, new SolidFill(InkColor), stroke: null, id: "icon-pause")
                            .Visible(st.Bind(s => s.ShowPauseIcon));
                    },
                    label: st.Bind(s => s.PlayPauseLabel),
                    onActivate: (self, _) =>
                    {
                        self._main.TogglePlayPause();
                        return Reply.Complete();
                    });

                IconTextButton(
                    row1,
                    id: "btn-step",
                    commandId: "cmd.transport.step",
                    buildIcons: ic => ic.Path(EditorIcons.Size, EditorIcons.Size, EditorIcons.Step, EditorIcons.KeyStep, new SolidFill(InkColor), stroke: null),
                    label: "Step",
                    onActivate: (self, _) =>
                    {
                        self._main.StepOnce();
                        return Reply.Complete();
                    });

                IconTextButton(
                    row1,
                    id: "btn-reset",
                    commandId: "cmd.transport.reset",
                    buildIcons: ic => ic.Path(EditorIcons.Size, EditorIcons.Size, EditorIcons.Reset, EditorIcons.KeyReset, new SolidFill(InkColor), stroke: null),
                    label: "Reset",
                    onActivate: (self, _) =>
                    {
                        self._main.ResetScene();
                        return Reply.Complete();
                    });

                ToolbarDivider(row1);

                AccentButton(row1, "0.1x", "cmd.timescale.0_1", "btn-scale-01", st.Bind(s => s.Scale01Active), (self, _) => { self._main.SetTimeScale(0.1); return Reply.Complete(); });
                AccentButton(row1, "0.25x", "cmd.timescale.0_25", "btn-scale-025", st.Bind(s => s.Scale025Active), (self, _) => { self._main.SetTimeScale(0.25); return Reply.Complete(); });
                AccentButton(row1, "0.5x", "cmd.timescale.0_5", "btn-scale-05", st.Bind(s => s.Scale05Active), (self, _) => { self._main.SetTimeScale(0.5); return Reply.Complete(); });
                AccentButton(row1, "1x", "cmd.timescale.1_0", "btn-scale-10", st.Bind(s => s.Scale10Active), (self, _) => { self._main.SetTimeScale(1.0); return Reply.Complete(); });

                ToolbarDivider(row1);

                row1.Row(tools =>
                {
                    tools.Text("Tools", LabelFont, wrap: false, id: "tools-panel-label");
                    ToolButton(tools, EditorIcons.Select, EditorIcons.KeySelect, "Select", "cmd.tool.select", "btn-tool-select", st.Bind(s => s.ToolSelectActive), EditorTool.SelectMove);
                    ToolButton(tools, EditorIcons.Grab, EditorIcons.KeyGrab, "Grab", "cmd.tool.grab", "btn-tool-grab", st.Bind(s => s.ToolGrabActive), EditorTool.Grab);
                    ToolButton(tools, EditorIcons.Poke, EditorIcons.KeyPoke, "Poke", "cmd.tool.poke", "btn-tool-poke", st.Bind(s => s.ToolPokeActive), EditorTool.Poke);
                    ToolButton(tools, EditorIcons.Knife, EditorIcons.KeyKnife, "Knife", "cmd.tool.knife", "btn-tool-knife", st.Bind(s => s.ToolKnifeActive), EditorTool.Knife);
                    ToolButton(tools, EditorIcons.Weld, EditorIcons.KeyWeld, "Weld", "cmd.tool.weld", "btn-tool-weld", st.Bind(s => s.ToolWeldActive), EditorTool.Weld);
                    ToolButton(tools, EditorIcons.Rope, EditorIcons.KeyRope, "Rope", "cmd.tool.rope", "btn-tool-rope", st.Bind(s => s.ToolRopeActive), EditorTool.Rope, ColorToken.FromRgba(0xc8, 0xa0, 0x60));
                }, new LayoutStyle
                {
                    Gap = 4,
                    AlignItems = new ItemAlignCenter(),
                    Background = new SolidFill(InsetBg),
                    Border = new Border(new SolidFill(PanelBorder), 1.0),
                    Radii = CornerRadii.Uniform(3),
                    Padding = Pad.Symmetric(6, 2),
                }, id: "tools-panel");

                row1.Spacer(grow: 1.0);

                row1.Box(badge =>
                {
                    badge.Text(st.Bind(s => s.ModeAndStatusBadge), MonoFont, wrap: false, id: "status-badge");
                }, new LayoutStyle
                {
                    Background = new SolidFill(InsetBg),
                    Border = new Border(new SolidFill(PanelBorder), 1.0),
                    Radii = CornerRadii.Uniform(3),
                    Padding = Pad.Symmetric(8, 3),
                }, id: "status-badge-box");
            }, new LayoutStyle
            {
                Width = Dim.Percent(100),
                Gap = 4,
                AlignItems = new ItemAlignCenter(),
            }, id: "toolbar-row-1");

            // Row 2: Preset + Scene Name + Save .cc + Saved Overlay Dropdown
            toolbar.Row(row2 =>
            {
                row2.Text("Preset:", LabelFont, wrap: false);

                InputHandle<string> presetSel = null!;
                ControlSlot(row2, slot =>
                {
                    presetSel = slot.Select(
                        st.Bind(s => s.PresetKey),
                        presetOptions,
                        (self, _, key) =>
                        {
                            self.SelectPreset(key);
                            return Reply.Complete();
                        },
                        id: "select-preset");
                }, grow: 0.0, width: 168);
                PresetSelectHandle = presetSel;
                row2.Command("cmd.scene.preset", (self, call) =>
                {
                    if (call.TryGet(presetSel, out string key))
                        self.SelectPreset(key);
                    return Reply.Complete();
                }, captures: presetSel);

                ToolbarDivider(row2);
                row2.Text("Scene:", LabelFont, wrap: false);

                InputHandle<string> sceneNameInput = null!;
                ControlSlot(row2, slot =>
                {
                    sceneNameInput = slot.TextInput(
                        st.Bind(s => s.SceneName),
                        (self, _, val) =>
                        {
                            self._currentSceneName = val;
                            self._state.SceneName = val;
                            self.AdmitIfChanged();
                            return Reply.Complete(clearDrafts: false);
                        },
                        placeholder: "Scene name...",
                        inputKind: new InputKindText(),
                        id: "input-scene-name");
                }, grow: 0.0, width: 170);
                SceneNameInputHandle = sceneNameInput;

                row2.Command("cmd.scene.save", (self, call) =>
                {
                    string name = call.TryGet(sceneNameInput, out string draft) ? draft : self._currentSceneName;
                    self._main.SaveSceneToStore(string.Empty, name);
                    return Reply.Complete();
                }, captures: sceneNameInput);

                row2.Button(content =>
                {
                    content.Row(r => r.Text("Save .cc", ValueFont, wrap: false), new LayoutStyle
                    {
                        Padding = Pad.Symmetric(7, 3),
                        AlignItems = new ItemAlignCenter(),
                        JustifyContent = new ContentAlignCenter(),
                    });
                }, (self, call) =>
                {
                    string name = call.TryGet(sceneNameInput, out string draft) ? draft : self._currentSceneName;
                    self._main.SaveSceneToStore(string.Empty, name);
                    return Reply.Complete();
                }, id: "btn-save-cc", captures: new[] { sceneNameInput });

                ToolbarDivider(row2);
                row2.Text("Saved:", LabelFont, wrap: false);

                var savedMenuBtn = IconTextButton(
                    row2,
                    id: "btn-saved-menu",
                    commandId: "cmd.scene.saved_menu_toggle",
                    buildIcons: ic => ic.Path(EditorIcons.Size, EditorIcons.Size, EditorIcons.Chevron, EditorIcons.KeyChevron, new SolidFill(MutedColor), stroke: null),
                    label: st.Bind(s => s.SavedSummary),
                    onActivate: (self, _) =>
                    {
                        self._state.SavedMenuOpen = !self._state.SavedMenuOpen;
                        self.AdmitIfChanged();
                        return Reply.Complete();
                    },
                    iconAfterLabel: true);

                row2.Overlay(ov =>
                {
                    ov.Column(menu =>
                    {
                        menu.Row(hdr =>
                        {
                            hdr.Text("Saved Scenes (.cc)", HeadingFont, wrap: false);
                            hdr.Spacer(grow: 1.0);
                            hdr.Command("cmd.scene.saved_menu_close", (self, _) =>
                            {
                                self._state.SavedMenuOpen = false;
                                self.AdmitIfChanged();
                                return Reply.Complete();
                            });
                            PaddedTextButton(hdr, "Close", (self, _) =>
                            {
                                self._state.SavedMenuOpen = false;
                                self.AdmitIfChanged();
                                return Reply.Complete();
                            }, id: "btn-saved-close");
                        }, new LayoutStyle { Width = Dim.Percent(100), AlignItems = new ItemAlignCenter(), Gap = 4 });

                        menu.Text("No saved scenes in .cc store.", DimFont, wrap: true, id: "saved-empty-msg")
                            .Visible(st.Bind(s => s.NoSavedScenes));

                        menu.Repeat(st.Collection(s => s.SavedScenes), r => r.Key, (itemUi, item) =>
                        {
                            itemUi.Command("cmd.scene.load", (self, call) =>
                            {
                                if (call.ItemKey is { } key)
                                {
                                    self._state.SavedMenuOpen = false;
                                    self._main.LoadSceneFromStore(key);
                                    self.AdmitIfChanged();
                                }
                                return Reply.Complete();
                            });
                            itemUi.Command("cmd.scene.delete", (self, call) =>
                            {
                                if (call.ItemKey is { } key)
                                    self._main.DeleteSceneFromStore(key);
                                return Reply.Complete();
                            });

                            itemUi.Row(row =>
                            {
                                row.Box(lblBox =>
                                {
                                    lblBox.Text(item.Bind(r => r.Label), ValueFont, wrap: false);
                                }, new LayoutStyle { Grow = 1.0, Shrink = 1.0, Overflow = new OverflowClip() });

                                PaddedTextButton(row, "Load", (self, call) =>
                                {
                                    if (call.ItemKey is { } key)
                                    {
                                        self._state.SavedMenuOpen = false;
                                        self._main.LoadSceneFromStore(key);
                                        self.AdmitIfChanged();
                                    }
                                    return Reply.Complete();
                                }, id: "btn-saved-load");

                                PaddedTextButton(row, "Del", (self, call) =>
                                {
                                    if (call.ItemKey is { } key)
                                        self._main.DeleteSceneFromStore(key);
                                    return Reply.Complete();
                                }, id: "btn-saved-del");
                            }, new LayoutStyle
                            {
                                Width = Dim.Percent(100),
                                Gap = 4,
                                AlignItems = new ItemAlignCenter(),
                                Padding = Pad.Symmetric(4, 3),
                                Background = new SolidFill(InsetBg),
                                Border = new Border(new SolidFill(PanelBorder), 1.0),
                                Radii = CornerRadii.Uniform(2),
                            });
                        }, id: "saved-repeat");
                    }, new LayoutStyle
                    {
                        Position = new PositionAbsolute(),
                        Inset = Pad.Only(top: Dim.Px(26), left: Dim.Px(0)),
                        Width = Dim.Px(310),
                        MaxHeight = Dim.Px(260),
                        Overflow = new OverflowScroll(),
                        Background = new SolidFill(PanelBgOpaque),
                        Border = new Border(new SolidFill(BrightBorder), 1.5),
                        Radii = CornerRadii.Uniform(4),
                        Padding = Pad.All(6),
                        Gap = 4,
                        Shadow = new GameCult.Thing.Contract.DropShadow(0, 4, 10, ColorToken.FromRgba(0, 0, 0, 180)),
                    }, id: "saved-dropdown-panel");
                }, anchorNode: savedMenuBtn, onDismiss: (self, _) =>
                {
                    self._state.SavedMenuOpen = false;
                    self.AdmitIfChanged();
                    return Reply.Complete();
                }, modal: false, id: "saved-overlay").Visible(st.Bind(s => s.SavedMenuOpen));

                row2.Spacer(grow: 1.0);

                row2.Row(syringes =>
                {
                    syringes.Text("Syringes", LabelFont, wrap: false, id: "syringes-panel-label");
                    ToolButton(syringes, EditorIcons.Painkiller, EditorIcons.KeyPainkiller, "Painkiller", "cmd.tool.painkiller", "btn-tool-painkiller", st.Bind(s => s.ToolPainkillerActive), EditorTool.PainkillerSyringe, ColorToken.FromRgba(0x52, 0xe0, 0xa8));
                    ToolButton(syringes, EditorIcons.Horny, EditorIcons.KeyHorny, "Horny", "cmd.tool.horny", "btn-tool-horny", st.Bind(s => s.ToolHornyActive), EditorTool.HornySyringe, ColorToken.FromRgba(0xe0, 0x58, 0xa8));
                    ToolButton(syringes, EditorIcons.Clotting, EditorIcons.KeyClotting, "Clotting", "cmd.tool.clotting", "btn-tool-clotting", st.Bind(s => s.ToolClottingActive), EditorTool.ClottingSyringe, ColorToken.FromRgba(0xe0, 0x48, 0x48));
                }, new LayoutStyle
                {
                    Gap = 4,
                    AlignItems = new ItemAlignCenter(),
                    Background = new SolidFill(InsetBg),
                    Border = new Border(new SolidFill(PanelBorder), 1.0),
                    Radii = CornerRadii.Uniform(3),
                    Padding = Pad.Symmetric(6, 2),
                }, id: "syringes-panel");
            }, new LayoutStyle
            {
                Width = Dim.Percent(100),
                Gap = 5,
                AlignItems = new ItemAlignCenter(),
            }, id: "toolbar-row-2");
        }, new LayoutStyle
        {
            Width = Dim.Percent(100),
            Height = Dim.Px(EditorLayoutMetrics.TopToolbarHeight),
            Background = new SolidFill(PanelBg),
            Border = new Border(new SolidFill(PanelBorder), 1.0),
            Padding = Pad.Symmetric(8, 5),
            Gap = 4,
        }, id: "top-toolbar");
    }

    private void BuildHierarchyDock(UiBuilder<EditorUi> middle, StateHandle<EditorUiState> st)
    {
        middle.Column(dock =>
        {
            dock.Row(hdr =>
            {
                hdr.Text("Hierarchy", HeadingFont, wrap: false);
                hdr.Spacer(grow: 1.0);
                hdr.Text(st.Bind(s => s.HierarchyCounts), DimFont, wrap: false, id: "hierarchy-counts");
            }, new LayoutStyle { Width = Dim.Percent(100), AlignItems = new ItemAlignCenter() });

            dock.Row(actions =>
            {
                IconTextButton(actions, "btn-dup", "cmd.hierarchy.dup",
                    ic => ic.Path(EditorIcons.Size, EditorIcons.Size, EditorIcons.Dup, EditorIcons.KeyDup, new SolidFill(InkColor), stroke: null),
                    "Dup", (self, _) => { self._main.DuplicateSelected(); return Reply.Complete(); },
                    enabled: st.Bind(s => s.HasEntity), grow: 1.0);

                IconTextButton(actions, "btn-del", "cmd.hierarchy.del",
                    ic => ic.Path(EditorIcons.Size, EditorIcons.Size, EditorIcons.Del, EditorIcons.KeyDel, new SolidFill(InkColor), stroke: null),
                    "Del", (self, _) => { self._main.DeleteSelected(); return Reply.Complete(); },
                    enabled: st.Bind(s => s.HasSelection), grow: 1.0);

                IconTextButton(actions, "btn-focus", "cmd.hierarchy.focus",
                    ic => ic.Path(EditorIcons.Size, EditorIcons.Size, EditorIcons.Focus, EditorIcons.KeyFocus, new SolidFill(InkColor), stroke: null),
                    "Focus", (self, _) => { self._main.FocusSelected(); return Reply.Complete(); },
                    enabled: st.Bind(s => s.HasSelection), grow: 1.0);
            }, new LayoutStyle { Width = Dim.Percent(100), Gap = 4 });

            dock.Column(tree =>
            {
                tree.Text("Entities", LabelFont, wrap: false, id: "hierarchy-entities-hdr")
                    .Visible(st.Bind(s => s.HasEntities));

                tree.Repeat(st.Collection(s => s.Entities), r => r.Id, (rowUi, item) =>
                {
                    rowUi.Command("cmd.hierarchy.select_entity", (self, call) =>
                    {
                        self._main.SelectEntity(call.ItemKey);
                        return Reply.Complete();
                    });

                    rowUi.Button(content =>
                    {
                        content.Row(r =>
                        {
                            r.Box(_ => { }, new LayoutStyle
                            {
                                Width = Dim.Px(3),
                                Height = Dim.Px(14),
                                Background = new SolidFill(AccentColor),
                            }).Visible(item.Bind(x => x.Selected));

                            r.Path(EditorIcons.Size, EditorIcons.Size, EditorIcons.Fella, EditorIcons.KeyFella, new SolidFill(FellaBadgeColor), stroke: null)
                                .Visible(item.Bind(x => x.IsFella));
                            r.Path(EditorIcons.Size, EditorIcons.Size, EditorIcons.Prop, EditorIcons.KeyProp, new SolidFill(PropBadgeColor), stroke: null)
                                .Visible(item.Bind(x => x.IsProp));
                            r.Path(EditorIcons.Size, EditorIcons.Size, EditorIcons.PainBox, EditorIcons.KeyPainBox, new SolidFill(PainBoxBadgeColor), stroke: null)
                                .Visible(item.Bind(x => x.IsPainBox));
                            r.Path(EditorIcons.Size, EditorIcons.Size, EditorIcons.Emitter, EditorIcons.KeyEmitter, new SolidFill(AudioBadgeColor), stroke: null)
                                .Visible(item.Bind(x => x.IsAudioEmitter));
                            r.Path(EditorIcons.Size, EditorIcons.Size, EditorIcons.Emitter, EditorIcons.KeyEmitter, new SolidFill(VisualBadgeColor), stroke: null)
                                .Visible(item.Bind(x => x.IsVisualEmitter));

                            r.Text(item.Bind(x => x.Name), ValueFont, wrap: false);
                        }, new LayoutStyle
                        {
                            Width = Dim.Percent(100),
                            Padding = Pad.Symmetric(5, 3),
                            Gap = 5,
                            AlignItems = new ItemAlignCenter(),
                        });
                    }, (self, call) =>
                    {
                        self._main.SelectEntity(call.ItemKey);
                        return Reply.Complete();
                    }, id: "btn-hierarchy-entity");
                }, id: "hierarchy-entities-repeat");

                tree.Text("Joints", LabelFont, wrap: false, id: "hierarchy-joints-hdr")
                    .Visible(st.Bind(s => s.HasJoints));

                tree.Repeat(st.Collection(s => s.Joints), r => r.Id, (rowUi, item) =>
                {
                    rowUi.Command("cmd.hierarchy.select_joint", (self, call) =>
                    {
                        self._main.SelectJoint(call.ItemKey);
                        return Reply.Complete();
                    });

                    rowUi.Button(content =>
                    {
                        content.Row(r =>
                        {
                            r.Box(_ => { }, new LayoutStyle
                            {
                                Width = Dim.Px(3),
                                Height = Dim.Px(14),
                                Background = new SolidFill(AccentColor),
                            }).Visible(item.Bind(x => x.Selected));

                            r.Path(EditorIcons.Size, EditorIcons.Size, EditorIcons.Joint, EditorIcons.KeyJoint, new SolidFill(JointBadgeColor), stroke: null);
                            r.Text(item.Bind(x => x.Label), ValueFont, wrap: false);
                        }, new LayoutStyle
                        {
                            Width = Dim.Percent(100),
                            Padding = Pad.Symmetric(5, 3),
                            Gap = 5,
                            AlignItems = new ItemAlignCenter(),
                        });
                    }, (self, call) =>
                    {
                        self._main.SelectJoint(call.ItemKey);
                        return Reply.Complete();
                    }, id: "btn-hierarchy-joint");
                }, id: "hierarchy-joints-repeat");
            }, new LayoutStyle
            {
                Grow = 1.0,
                Shrink = 1.0,
                MinHeight = Dim.Px(120),
                Width = Dim.Percent(100),
                Background = new SolidFill(InsetBg),
                Border = new Border(new SolidFill(PanelBorder), 1.0),
                Padding = Pad.All(4),
                Gap = 3,
                Overflow = new OverflowScroll(),
            }, id: "hierarchy-list");

            dock.Column(card =>
            {
                card.Row(hdr =>
                {
                    hdr.Path(EditorIcons.Size, EditorIcons.Size, EditorIcons.Pin, EditorIcons.KeyPin, new SolidFill(AccentColor), stroke: null);
                    hdr.Box(nameBox =>
                    {
                        nameBox.Text(st.Bind(s => s.PinnedFellaName), HeadingFont, wrap: false, id: "pinned-fella-name");
                    }, new LayoutStyle { Grow = 1.0, Shrink = 1.0, Overflow = new OverflowClip() });

                    hdr.Command("cmd.pinned.unpin", (self, _) =>
                    {
                        self._main.ClearPinnedFella();
                        return Reply.Complete();
                    });
                    hdr.Button(content =>
                    {
                        content.Row(r => r.Text("x", ValueFont, wrap: false), new LayoutStyle
                        {
                            Width = Dim.Px(18),
                            Height = Dim.Px(18),
                            AlignItems = new ItemAlignCenter(),
                            JustifyContent = new ContentAlignCenter(),
                        });
                    }, (self, _) =>
                    {
                        self._main.ClearPinnedFella();
                        return Reply.Complete();
                    }, id: "btn-unpin-fella");
                }, new LayoutStyle
                {
                    Width = Dim.Percent(100),
                    Height = Dim.Px(EditorLayoutMetrics.PinnedCardHeaderHeight),
                    Gap = 4,
                    AlignItems = new ItemAlignCenter(),
                });

                card.Box(statusBox =>
                {
                    statusBox.Text(st.Bind(s => s.PinnedFellaStatus), DimFont, wrap: true, id: "pinned-fella-status");
                }, new LayoutStyle
                {
                    Width = Dim.Percent(100),
                    Height = Dim.Px(EditorLayoutMetrics.PinnedCardStatusHeight),
                    Overflow = new OverflowClip(),
                });

                card.Column(bars =>
                {
                    PinnedPhysMeterRow(bars, "Pain", st.Collection(s => s.PinnedPainPips), st.Bind(s => s.PinnedPainValue), ColorToken.FromRgba(0xd8, 0x44, 0x3c));
                    PinnedPhysMeterRow(bars, "Strain", st.Collection(s => s.PinnedStrainPips), st.Bind(s => s.PinnedStrainValue), ColorToken.FromRgba(0xd8, 0x74, 0x2c));
                    PinnedPhysMeterRow(bars, "Sensory Overload", st.Collection(s => s.PinnedArousalPips), st.Bind(s => s.PinnedArousalValue), ColorToken.FromRgba(0xd8, 0x9c, 0x2c));
                    PinnedPhysMeterRow(bars, "Horny", st.Collection(s => s.PinnedHornyPips), st.Bind(s => s.PinnedHornyValue), ColorToken.FromRgba(0xe0, 0x58, 0xa8));
                    PinnedPhysMeterRow(bars, "Will", st.Collection(s => s.PinnedWillPips), st.Bind(s => s.PinnedWillValue), ColorToken.FromRgba(0x4c, 0x9a, 0xd8));
                    PinnedPhysMeterRow(bars, "Resolve", st.Collection(s => s.PinnedResolvePips), st.Bind(s => s.PinnedResolveValue), ColorToken.FromRgba(0x5c, 0x80, 0xd0));
                    PinnedPhysMeterRow(bars, "AirHunger", st.Collection(s => s.PinnedAirHungerPips), st.Bind(s => s.PinnedAirHungerValue), ColorToken.FromRgba(0x8c, 0x64, 0xc8));
                    PinnedPhysMeterRow(bars, "Conscious", st.Collection(s => s.PinnedConsciousnessPips), st.Bind(s => s.PinnedConsciousnessValue), ColorToken.FromRgba(0x52, 0xb8, 0x78));
                    PinnedPhysMeterRow(bars, "BloodLoss", st.Collection(s => s.PinnedBloodLossPips), st.Bind(s => s.PinnedBloodLossValue), ColorToken.FromRgba(0xb4, 0x24, 0x28));
                }, new LayoutStyle
                {
                    Width = Dim.Percent(100),
                    Gap = EditorLayoutMetrics.PinnedBarGap,
                }, id: "pinned-fella-bars");
            }, new LayoutStyle
            {
                Width = Dim.Percent(100),
                Height = Dim.Px(EditorLayoutMetrics.PinnedCardHeight),
                Background = new SolidFill(InsetBg),
                Border = new Border(new SolidFill(BrightBorder), EditorLayoutMetrics.PinnedCardBorder),
                Padding = Pad.All(EditorLayoutMetrics.PinnedCardPadding),
                Gap = EditorLayoutMetrics.PinnedCardGap,
            }, id: "pinned-fella-card").Visible(st.Bind(s => s.HasPinnedFella));
        }, new LayoutStyle
        {
            Width = Dim.Px(EditorLayoutMetrics.HierarchyWidth),
            Height = Dim.Percent(100),
            Background = new SolidFill(PanelBg),
            Border = new Border(new SolidFill(PanelBorder), 1.0),
            Padding = Pad.All(6),
            Gap = 5,
        }, id: "hierarchy-dock");
    }

    private void BuildInspectorDock(UiBuilder<EditorUi> middle, StateHandle<EditorUiState> st)
    {
        middle.Column(dock =>
        {
            dock.Box(hdr => hdr.Text("Inspector", HeadingFont, wrap: false), new LayoutStyle
            {
                Width = Dim.Percent(100),
                Height = Dim.Px(EditorLayoutMetrics.InspectorHeadingHeight),
                AlignItems = new ItemAlignCenter(),
            });
            dock.Text("Click an entity or joint to inspect.", DimFont, wrap: true, id: "inspector-empty")
                .Visible(st.Bind(s => s.InspectorEmpty));

            // Common Entity Section
            dock.Column(ent =>
            {
                ent.Box(idBox => idBox.Text(st.Bind(s => s.EntityIdKind), MonoFont, wrap: false, id: "inspector-id-kind"), new LayoutStyle
                {
                    Width = Dim.Percent(100),
                    Height = Dim.Px(EditorLayoutMetrics.InspectorIdKindHeight),
                    AlignItems = new ItemAlignCenter(),
                });

                ent.Row(nameRow =>
                {
                    nameRow.Box(lbl => lbl.Text("Name", LabelFont, wrap: false), new LayoutStyle { Width = Dim.Px(40) });
                    InputHandle<string> nameInput = null!;
                    ControlSlot(nameRow, slot =>
                    {
                        nameInput = slot.TextInput(
                            st.Bind(s => s.EntityName),
                            (self, _, txt) =>
                            {
                                if (self._main.SelectedEntityId is { } id)
                                    self._main.RenameEntity(id, txt);
                                return Reply.Complete();
                            },
                            inputKind: new InputKindText(),
                            id: "input-entity-name");
                    });
                    EntityNameInputHandle = nameInput;
                    nameRow.Command("cmd.inspector.rename", (self, call) =>
                    {
                        if (self._main.SelectedEntityId is { } id && call.TryGet(nameInput, out string txt))
                            self._main.RenameEntity(id, txt);
                        return Reply.Complete();
                    }, captures: nameInput);
                }, new LayoutStyle
                {
                    Width = Dim.Percent(100),
                    Height = Dim.Px(EditorLayoutMetrics.InspectorNameRowHeight),
                    Gap = 6,
                    AlignItems = new ItemAlignCenter(),
                });

                ent.Row(frozenRow =>
                {
                    var frozenToggle = frozenRow.Toggle(
                        st.Bind(s => s.EntityFrozen),
                        (self, _, on) =>
                        {
                            if (self._main.SelectedEntityId is { } id)
                                self._main.SetEntityFrozen(id, on);
                            return Reply.Complete();
                        },
                        id: "toggle-frozen");
                    FrozenToggleHandle = frozenToggle;
                    frozenRow.Command("cmd.inspector.frozen", (self, call) =>
                    {
                        if (self._main.SelectedEntityId is { } id && call.TryGet(frozenToggle, out bool on))
                            self._main.SetEntityFrozen(id, on);
                        return Reply.Complete();
                    }, captures: frozenToggle);
                    frozenRow.Text("Frozen", ValueFont, wrap: false);
                }, new LayoutStyle
                {
                    Width = Dim.Percent(100),
                    Height = Dim.Px(EditorLayoutMetrics.InspectorFrozenRowHeight),
                    Gap = 6,
                    AlignItems = new ItemAlignCenter(),
                })
                    .Visible(st.Bind(s => s.CanFreeze));

                ent.Box(txHdr => txHdr.Text(st.Bind(s => s.TransformHeader), LabelFont, wrap: false, id: "transform-header"), new LayoutStyle
                {
                    Width = Dim.Percent(100),
                    Height = Dim.Px(EditorLayoutMetrics.InspectorTransformHeaderHeight),
                    AlignItems = new ItemAlignCenter(),
                });

                ent.Column(txEd =>
                {
                    PosXInputHandle = StepperRow(txEd, "X", st.Bind(s => s.PosXText), "pos_x", 0.05f, (self, d) => self.StepPos(0, d), (self, v) => self.SetPosAxis(0, v));
                    PosYInputHandle = StepperRow(txEd, "Y", st.Bind(s => s.PosYText), "pos_y", 0.05f, (self, d) => self.StepPos(1, d), (self, v) => self.SetPosAxis(1, v));
                    PosZInputHandle = StepperRow(txEd, "Z", st.Bind(s => s.PosZText), "pos_z", 0.05f, (self, d) => self.StepPos(2, d), (self, v) => self.SetPosAxis(2, v));
                }, new LayoutStyle
                {
                    Width = Dim.Percent(100),
                    Height = Dim.Px(EditorLayoutMetrics.InspectorTransformEditHeight),
                    Gap = 3,
                })
                    .Visible(st.Bind(s => s.TransformEditable));

                ent.Box(posRo => posRo.Text(st.Bind(s => s.PosReadOnlyText), MonoFont, wrap: false, id: "pos-readonly"), new LayoutStyle
                {
                    Width = Dim.Percent(100),
                    Height = Dim.Px(EditorLayoutMetrics.InspectorTransformReadOnlyHeight),
                    AlignItems = new ItemAlignCenter(),
                })
                    .Visible(st.Bind(s => s.TransformReadOnly));

                // Prop Section
                ent.Column(prop =>
                {
                    InspectorDivider(prop);
                    prop.Text(st.Bind(s => s.PropInfo), DimFont, wrap: false, id: "prop-info");
                    prop.Text("Half-Size / Radius", LabelFont, wrap: false);

                    SizeXInputHandle = StepperRow(prop, "X/R", st.Bind(s => s.SizeXText), "size_x", 0.05f, (self, d) => self.StepPropSize(0, d), (self, v) => self.SetPropSizeAxis(0, v));

                    prop.Column(sy =>
                    {
                        SizeYInputHandle = StepperRow(sy, "Y/H", st.Bind(s => s.SizeYText), "size_y", 0.05f, (self, d) => self.StepPropSize(1, d), (self, v) => self.SetPropSizeAxis(1, v));
                    }, new LayoutStyle { Width = Dim.Percent(100) }).Visible(st.Bind(s => s.SizeYEditable));

                    prop.Row(syRo =>
                    {
                        syRo.Box(l => l.Text("Y/H", LabelFont, wrap: false), new LayoutStyle { Width = Dim.Px(28) });
                        syRo.Text(st.Bind(s => s.SizeYText), MonoFont, wrap: false);
                    }, new LayoutStyle { Width = Dim.Percent(100), Gap = 4 }).Visible(st.Bind(s => s.SizeYReadOnly));

                    prop.Column(sz =>
                    {
                        SizeZInputHandle = StepperRow(sz, "Z", st.Bind(s => s.SizeZText), "size_z", 0.05f, (self, d) => self.StepPropSize(2, d), (self, v) => self.SetPropSizeAxis(2, v));
                    }, new LayoutStyle { Width = Dim.Percent(100) }).Visible(st.Bind(s => s.SizeZEditable));

                    prop.Row(szRo =>
                    {
                        szRo.Box(l => l.Text("Z", LabelFont, wrap: false), new LayoutStyle { Width = Dim.Px(28) });
                        szRo.Text(st.Bind(s => s.SizeZText), MonoFont, wrap: false);
                    }, new LayoutStyle { Width = Dim.Percent(100), Gap = 4 }).Visible(st.Bind(s => s.SizeZReadOnly));
                }, new LayoutStyle { Width = Dim.Percent(100), Gap = 4 })
                    .Visible(st.Bind(s => s.ShowProp));

                // Fella Section
                ent.Column(fella =>
                {
                    InspectorDivider(fella);

                    fella.Command("cmd.inspector.toggle_pin", (self, _) =>
                    {
                        if (self._main.SelectedEntityId is { } id)
                            self._main.TogglePinFella(id);
                        return Reply.Complete();
                    });
                    fella.Column(pinCol =>
                    {
                        pinCol.Button(content =>
                        {
                            content.Row(r =>
                            {
                                r.Box(pinIc =>
                                {
                                    pinIc.Path(EditorIcons.Size, EditorIcons.Size, EditorIcons.Pin, EditorIcons.KeyPin, new SolidFill(InkColor), stroke: null, id: "icon-pin-idle");
                                    pinIc.Box(act => act.Path(EditorIcons.Size, EditorIcons.Size, EditorIcons.Pin, EditorIcons.KeyPin, new SolidFill(AccentColor), stroke: null, id: "icon-pin-active"),
                                        new LayoutStyle { Position = new PositionAbsolute(), Inset = Pad.Only(top: Dim.Px(0), left: Dim.Px(0)) })
                                        .Visible(st.Bind(s => s.IsSelectedFellaPinned));
                                }, new LayoutStyle { Width = Dim.Px(EditorIcons.Size), Height = Dim.Px(EditorIcons.Size) });
                                r.Text(st.Bind(s => s.PinButtonLabel), ValueFont, wrap: false);
                            }, new LayoutStyle
                            {
                                Padding = Pad.Symmetric(6, 2),
                                Gap = 5,
                                AlignItems = new ItemAlignCenter(),
                                JustifyContent = new ContentAlignCenter(),
                            });
                        }, (self, _) =>
                        {
                            if (self._main.SelectedEntityId is { } id)
                                self._main.TogglePinFella(id);
                            return Reply.Complete();
                        }, id: "btn-pin-fella");
                        pinCol.Box(strip =>
                        {
                            strip.Box(_ => { }, new LayoutStyle
                            {
                                Width = Dim.Percent(100),
                                Height = Dim.Px(2),
                                Background = new SolidFill(AccentColor),
                            }).Visible(st.Bind(s => s.IsSelectedFellaPinned));
                        }, new LayoutStyle { Width = Dim.Percent(100), Height = Dim.Px(2) });
                    }, new LayoutStyle
                    {
                        Width = Dim.Percent(100),
                        Height = Dim.Px(EditorLayoutMetrics.InspectorPinRowHeight),
                        Gap = 0,
                    });

                    fella.Row(brainRow =>
                    {
                        brainRow.Box(lbl => lbl.Text("Brain", LabelFont, wrap: false), new LayoutStyle { Width = Dim.Px(40) });
                        InputHandle<FellaBrainKind> brainSelect = null!;
                        ControlSlot(brainRow, slot =>
                        {
                            brainSelect = slot.Select(
                                st.Bind(s => s.FellaBrain),
                                (self, _, brain) =>
                                {
                                    if (self._main.SelectedEntityId is { } id)
                                        self._main.SetFellaBrain(id, brain);
                                    return Reply.Complete();
                                },
                                id: "select-brain");
                        });
                        BrainSelectHandle = brainSelect;
                        brainRow.Command("cmd.inspector.brain", (self, call) =>
                        {
                            if (self._main.SelectedEntityId is { } id && call.TryGet(brainSelect, out FellaBrainKind brain))
                                self._main.SetFellaBrain(id, brain);
                            return Reply.Complete();
                        }, captures: brainSelect);
                    }, new LayoutStyle
                    {
                        Width = Dim.Percent(100),
                        Height = Dim.Px(EditorLayoutMetrics.InspectorBrainRowHeight),
                        Gap = 6,
                        AlignItems = new ItemAlignCenter(),
                    });

                    fella.Command("cmd.inspector.release_restraints", (self, _) =>
                    {
                        if (self._main.SelectedEntityId is { } id)
                            self._main.ReleaseFellaRestraints(id);
                        return Reply.Complete();
                    });
                    fella.Box(relBox =>
                    {
                        PaddedTextButton(relBox, "Release Restraints", (self, _) =>
                        {
                            if (self._main.SelectedEntityId is { } id)
                                self._main.ReleaseFellaRestraints(id);
                            return Reply.Complete();
                        }, enabled: st.Bind(s => s.CanReleaseRestraints), id: "btn-release-restraints");
                    }, new LayoutStyle
                    {
                        Width = Dim.Percent(100),
                        Height = Dim.Px(EditorLayoutMetrics.InspectorReleaseBtnHeight),
                        AlignItems = new ItemAlignCenter(),
                    });

                    fella.Box(statsBox =>
                    {
                        statsBox.Text(st.Bind(s => s.FellaStats), MonoFont, wrap: true, id: "fella-stats");
                    }, new LayoutStyle
                    {
                        Width = Dim.Percent(100),
                        Height = Dim.Px(EditorLayoutMetrics.InspectorFellaStatsHeight),
                        Overflow = new OverflowClip(),
                    });

                    fella.Column(meters =>
                    {
                        PhysMeterRow(meters, "Pain", st.Collection(s => s.PainPips), st.Bind(s => s.PainValue), ColorToken.FromRgba(0xd8, 0x44, 0x3c));
                        PhysMeterRow(meters, "Strain", st.Collection(s => s.StrainPips), st.Bind(s => s.StrainValue), ColorToken.FromRgba(0xd8, 0x74, 0x2c));
                        PhysMeterRow(meters, "Sensory Overload", st.Collection(s => s.ArousalPips), st.Bind(s => s.ArousalValue), ColorToken.FromRgba(0xd8, 0x9c, 0x2c));
                        PhysMeterRow(meters, "Horny", st.Collection(s => s.HornyPips), st.Bind(s => s.HornyValue), ColorToken.FromRgba(0xe0, 0x58, 0xa8));
                        PhysMeterRow(meters, "Will", st.Collection(s => s.WillPips), st.Bind(s => s.WillValue), ColorToken.FromRgba(0x4c, 0x9a, 0xd8));
                        PhysMeterRow(meters, "Resolve", st.Collection(s => s.ResolvePips), st.Bind(s => s.ResolveValue), ColorToken.FromRgba(0x5c, 0x80, 0xd0));
                        PhysMeterRow(meters, "AirHunger", st.Collection(s => s.AirHungerPips), st.Bind(s => s.AirHungerValue), ColorToken.FromRgba(0x8c, 0x64, 0xc8));
                        PhysMeterRow(meters, "Conscious", st.Collection(s => s.ConsciousnessPips), st.Bind(s => s.ConsciousnessValue), ColorToken.FromRgba(0x52, 0xb8, 0x78));
                        PhysMeterRow(meters, "BloodLoss", st.Collection(s => s.BloodLossPips), st.Bind(s => s.BloodLossValue), ColorToken.FromRgba(0xb4, 0x24, 0x28));
                    }, new LayoutStyle
                    {
                        Width = Dim.Percent(100),
                        Gap = EditorLayoutMetrics.InspectorBarGap,
                    }, id: "fella-meters");
                }, new LayoutStyle { Width = Dim.Percent(100), Gap = 4 })
                    .Visible(st.Bind(s => s.ShowFella));

                // PainBox Section
                ent.Column(pb =>
                {
                    InspectorDivider(pb);

                    pb.Row(r =>
                    {
                        var tog = r.Toggle(
                            st.Bind(s => s.PainBoxEnabled),
                            (self, _, on) =>
                            {
                                if (self._main.SelectedEntityId is { } id)
                                    self._main.SetPainBoxEnabled(id, on);
                                return Reply.Complete();
                            },
                            id: "toggle-painbox-enabled");
                        PainBoxEnabledToggleHandle = tog;
                        r.Command("cmd.inspector.painbox_enabled", (self, call) =>
                        {
                            if (self._main.SelectedEntityId is { } id && call.TryGet(tog, out bool on))
                                self._main.SetPainBoxEnabled(id, on);
                            return Reply.Complete();
                        }, captures: tog);
                        r.Text("PainBox Active", ValueFont, wrap: false);
                    }, new LayoutStyle { Width = Dim.Percent(100), Gap = 6, AlignItems = new ItemAlignCenter() });

                    pb.Text(st.Bind(s => s.PainBoxIntensityText), LabelFont, wrap: false);

                    InputHandle<double> pbSlider = null!;
                    ControlSlot(pb, slot =>
                    {
                        pbSlider = slot.Slider(
                            st.Bind(s => s.PainBoxIntensity),
                            0.0,
                            PainBox.MaxLevel,
                            (self, _, v) =>
                            {
                                if (self._main.SelectedEntityId is { } id)
                                    self._main.SetPainBoxIntensity(id, v);
                                return Reply.Complete();
                            },
                            step: 0.05,
                            id: "slider-painbox-intensity");
                    }, grow: 0.0, width: 264);
                    PainBoxIntensitySliderHandle = pbSlider;
                    pb.Command("cmd.inspector.painbox_intensity", (self, call) =>
                    {
                        if (self._main.SelectedEntityId is { } id && call.TryGet(pbSlider, out double v))
                            self._main.SetPainBoxIntensity(id, v);
                        return Reply.Complete();
                    }, captures: pbSlider);

                    pb.Text("Half-Extents", LabelFont, wrap: false);
                    PainBoxExtXInputHandle = StepperRow(pb, "EX", st.Bind(s => s.PainBoxExtXText), "painbox_ext_x", 0.05f, (self, d) => self.StepPainBoxExtent(0, d), (self, v) => self.SetPainBoxExtentAxis(0, v));
                    PainBoxExtYInputHandle = StepperRow(pb, "EY", st.Bind(s => s.PainBoxExtYText), "painbox_ext_y", 0.05f, (self, d) => self.StepPainBoxExtent(1, d), (self, v) => self.SetPainBoxExtentAxis(1, v));
                    PainBoxExtZInputHandle = StepperRow(pb, "EZ", st.Bind(s => s.PainBoxExtZText), "painbox_ext_z", 0.05f, (self, d) => self.StepPainBoxExtent(2, d), (self, v) => self.SetPainBoxExtentAxis(2, v));
                }, new LayoutStyle { Width = Dim.Percent(100), Gap = 4 })
                    .Visible(st.Bind(s => s.ShowPainBox));

                // Emitter Section
                ent.Column(em =>
                {
                    InspectorDivider(em);

                    em.Row(r =>
                    {
                        var tog = r.Toggle(
                            st.Bind(s => s.EmitterSilenced),
                            (self, _, on) =>
                            {
                                if (self._main.SelectedEntityId is { } id)
                                    self._main.SetEmitterSilenced(id, on);
                                return Reply.Complete();
                            },
                            id: "toggle-emitter-silenced");
                        EmitterSilencedToggleHandle = tog;
                        r.Command("cmd.inspector.emitter_silenced", (self, call) =>
                        {
                            if (self._main.SelectedEntityId is { } id && call.TryGet(tog, out bool on))
                                self._main.SetEmitterSilenced(id, on);
                            return Reply.Complete();
                        }, captures: tog);
                        r.Text("Silenced", ValueFont, wrap: false);
                    }, new LayoutStyle { Width = Dim.Percent(100), Gap = 6, AlignItems = new ItemAlignCenter() });

                    em.Text(st.Bind(s => s.EmitterIntensityText), LabelFont, wrap: false);

                    InputHandle<double> emSlider = null!;
                    ControlSlot(em, slot =>
                    {
                        emSlider = slot.Slider(
                            st.Bind(s => s.EmitterIntensity),
                            0.0,
                            5.0,
                            (self, _, v) =>
                            {
                                if (self._main.SelectedEntityId is { } id)
                                    self._main.SetEmitterIntensity(id, v);
                                return Reply.Complete();
                            },
                            step: 0.05,
                            id: "slider-emitter-intensity");
                    }, grow: 0.0, width: 264);
                    EmitterIntensitySliderHandle = emSlider;
                    em.Command("cmd.inspector.emitter_intensity", (self, call) =>
                    {
                        if (self._main.SelectedEntityId is { } id && call.TryGet(emSlider, out double v))
                            self._main.SetEmitterIntensity(id, v);
                        return Reply.Complete();
                    }, captures: emSlider);

                    em.Row(chanRow =>
                    {
                        chanRow.Box(lbl => lbl.Text("Channel", LabelFont, wrap: false), new LayoutStyle { Width = Dim.Px(46) });
                        InputHandle<Channel> chanSelect = null!;
                        ControlSlot(chanRow, slot =>
                        {
                            chanSelect = slot.Select(
                                st.Bind(s => s.EmitterChannel),
                                (self, _, ch) =>
                                {
                                    if (self._main.SelectedEntityId is { } id)
                                        self._main.SetEmitterChannel(id, ch);
                                    return Reply.Complete();
                                },
                                id: "select-channel");
                        });
                        EmitterChannelSelectHandle = chanSelect;
                        chanRow.Command("cmd.inspector.emitter_channel", (self, call) =>
                        {
                            if (self._main.SelectedEntityId is { } id && call.TryGet(chanSelect, out Channel ch))
                                self._main.SetEmitterChannel(id, ch);
                            return Reply.Complete();
                        }, captures: chanSelect);
                    }, new LayoutStyle { Width = Dim.Percent(100), Gap = 6, AlignItems = new ItemAlignCenter() });

                    EmitterRadiusInputHandle = StepperRow(em, "Rad", st.Bind(s => s.EmitterRadiusText), "emitter_radius", 0.5f, (self, d) => self.StepEmitterRadius(d), (self, v) => self.SetEmitterRadiusAbs(v));
                }, new LayoutStyle { Width = Dim.Percent(100), Gap = 4 })
                    .Visible(st.Bind(s => s.ShowEmitter));
            }, new LayoutStyle { Width = Dim.Percent(100), Gap = 4 })
                .Visible(st.Bind(s => s.ShowEntity));

            // Joint Section
            dock.Column(joint =>
            {
                joint.Text(st.Bind(s => s.JointInfo), MonoFont, wrap: true, id: "joint-info");
                joint.Command("cmd.inspector.remove_joint", (self, _) =>
                {
                    if (self._main.SelectedJointId is { } jid)
                        self._main.RemoveJoint(jid);
                    return Reply.Complete();
                });
                PaddedTextButton(joint, "Break / Remove Joint", (self, _) =>
                {
                    if (self._main.SelectedJointId is { } jid)
                        self._main.RemoveJoint(jid);
                    return Reply.Complete();
                }, id: "btn-remove-joint");
            }, new LayoutStyle { Width = Dim.Percent(100), Gap = 6 })
                .Visible(st.Bind(s => s.ShowJoint));
        }, new LayoutStyle
        {
            Width = Dim.Px(EditorLayoutMetrics.InspectorWidth),
            Height = Dim.Percent(100),
            Background = new SolidFill(PanelBg),
            Border = new Border(new SolidFill(PanelBorder), 1.0),
            Padding = Pad.All(6),
            Gap = 4,
            Overflow = new OverflowScroll(),
        }, id: "inspector-dock");
    }

    private void BuildAssetBrowser(UiBuilder<EditorUi> root, StateHandle<EditorUiState> st)
    {
        root.Column(dock =>
        {
            dock.Row(topRow =>
            {
                topRow.Text("Assets:", LabelFont, wrap: false);

                AccentButton(topRow, "All", "cmd.assets.cat_all", "btn-cat-all", st.Bind(s => s.CatAllActive), (self, _) => { self.SetAssetCategory("All"); return Reply.Complete(); });
                AccentButton(topRow, "Puppets", "cmd.assets.cat_puppets", "btn-cat-puppets", st.Bind(s => s.CatPuppetsActive), (self, _) => { self.SetAssetCategory("Puppets"); return Reply.Complete(); });
                AccentButton(topRow, "Props", "cmd.assets.cat_props", "btn-cat-props", st.Bind(s => s.CatPropsActive), (self, _) => { self.SetAssetCategory("Props"); return Reply.Complete(); });
                AccentButton(topRow, "Devices", "cmd.assets.cat_devices", "btn-cat-devices", st.Bind(s => s.CatDevicesActive), (self, _) => { self.SetAssetCategory("Devices"); return Reply.Complete(); });

                ToolbarDivider(topRow);

                topRow.Box(statusBox =>
                {
                    statusBox.Text(st.Bind(s => s.StatusText), StatusFont, wrap: false, id: "status-label");
                }, new LayoutStyle { Grow = 1.0, Shrink = 1.0, Overflow = new OverflowClip() });
            }, new LayoutStyle
            {
                Width = Dim.Percent(100),
                Gap = 4,
                AlignItems = new ItemAlignCenter(),
            }, id: "asset-top-row");

            dock.Row(tiles =>
            {
                SpawnTile(tiles, EditorIcons.Fella, EditorIcons.KeyFella, FellaBadgeColor, "Fella", "cmd.spawn.fella", "btn-spawn-fella", st.Bind(s => s.ShowPuppets),
                    (self, _) => { self._main.SpawnFellaAsset(FellaBrainKind.Passive, restrained: false, "Fella"); return Reply.Complete(); });

                SpawnTile(tiles, EditorIcons.Prop, EditorIcons.KeyProp, PropBadgeColor, "Stool", "cmd.spawn.stool", "btn-spawn-stool", st.Bind(s => s.ShowProps),
                    (self, _) => { self._main.SpawnPropAsset(SandboxPropShape.Box, 0.25f, (0.20f, 0.25f, 0.20f), 800f, true, "Stool"); return Reply.Complete(); });

                SpawnTile(tiles, EditorIcons.Prop, EditorIcons.KeyProp, PropBadgeColor, "Crate", "cmd.spawn.crate", "btn-spawn-crate", st.Bind(s => s.ShowProps),
                    (self, _) => { self._main.SpawnPropAsset(SandboxPropShape.Box, 0.30f, (0.25f, 0.25f, 0.25f), 400f, false, "Crate"); return Reply.Complete(); });
                SpawnTile(tiles, EditorIcons.Prop, EditorIcons.KeyProp, PropBadgeColor, "Steel Block", "cmd.spawn.steel_block", "btn-spawn-steel-block", st.Bind(s => s.ShowProps),
                    (self, _) => { self._main.SpawnPropAsset(SandboxPropShape.Box, 0.35f, (0.25f, 0.25f, 0.25f), 7800f, false, "Steel Block"); return Reply.Complete(); });
                SpawnTile(tiles, EditorIcons.Sphere, EditorIcons.KeySphere, PropBadgeColor, "Heavy Sphere", "cmd.spawn.heavy_sphere", "btn-spawn-heavy-sphere", st.Bind(s => s.ShowProps),
                    (self, _) => { self._main.SpawnPropAsset(SandboxPropShape.Sphere, 0.35f, (0.25f, 0.25f, 0.25f), 3000f, false, "Heavy Sphere"); return Reply.Complete(); });
                SpawnTile(tiles, EditorIcons.Plank, EditorIcons.KeyPlank, PropBadgeColor, "Plank", "cmd.spawn.plank", "btn-spawn-plank", st.Bind(s => s.ShowProps),
                    (self, _) => { self._main.SpawnPropAsset(SandboxPropShape.Box, 0.15f, (0.80f, 0.06f, 0.22f), 600f, false, "Plank"); return Reply.Complete(); });
                SpawnTile(tiles, EditorIcons.Pillar, EditorIcons.KeyPillar, PropBadgeColor, "Pillar", "cmd.spawn.pillar", "btn-spawn-pillar", st.Bind(s => s.ShowProps),
                    (self, _) => { self._main.SpawnPropAsset(SandboxPropShape.Box, 0.75f, (0.20f, 0.75f, 0.20f), 1200f, false, "Pillar"); return Reply.Complete(); });
                SpawnTile(tiles, EditorIcons.Platform, EditorIcons.KeyPlatform, PropBadgeColor, "Static Platform", "cmd.spawn.static_platform", "btn-spawn-static-platform", st.Bind(s => s.ShowProps),
                    (self, _) => { self._main.SpawnPropAsset(SandboxPropShape.Box, 1.00f, (1.00f, 0.10f, 1.00f), 1000f, true, "Static Platform"); return Reply.Complete(); });

                SpawnTile(tiles, EditorIcons.PainBox, EditorIcons.KeyPainBox, PainBoxBadgeColor, "Pain Box", "cmd.spawn.pain_box", "btn-spawn-pain-box", st.Bind(s => s.ShowDevices),
                    (self, _) => { self._main.SpawnPainBoxAsset(); return Reply.Complete(); });
                SpawnTile(tiles, EditorIcons.Emitter, EditorIcons.KeyEmitter, AudioBadgeColor, "Audio Emitter", "cmd.spawn.audio_emitter", "btn-spawn-audio-emitter", st.Bind(s => s.ShowDevices),
                    (self, _) => { self._main.SpawnEmitterAsset(Channel.Audio); return Reply.Complete(); });
                SpawnTile(tiles, EditorIcons.Emitter, EditorIcons.KeyEmitter, VisualBadgeColor, "Visual Emitter", "cmd.spawn.visual_emitter", "btn-spawn-visual-emitter", st.Bind(s => s.ShowDevices),
                    (self, _) => { self._main.SpawnEmitterAsset(Channel.Visual); return Reply.Complete(); });
            }, new LayoutStyle
            {
                Width = Dim.Percent(100),
                Wrap = new WrapWrap(),
                Gap = 5,
            }, id: "spawn-palette");

            dock.Row(legend =>
            {
                legend.Box(legendBox =>
                {
                    legendBox.Text(
                        "RMB/MMB Orbit \u00b7 LMB+RMB Pan \u00b7 Shift Pan \u00b7 WASD/QE Move \u00b7 Wheel Zoom (Depth while Grab) \u00b7 F Focus \u00b7 Space Play \u00b7 R Reset \u00b7 1-6 Tools \u00b7 7-9 Syringes",
                        DimFont,
                        wrap: false,
                        id: "controls-legend-text");
                }, new LayoutStyle { Grow = 1.0, Shrink = 1.0, Overflow = new OverflowClip() });
            }, new LayoutStyle
            {
                Width = Dim.Percent(100),
                AlignItems = new ItemAlignCenter(),
            }, id: "controls-legend-row");
        }, new LayoutStyle
        {
            Width = Dim.Percent(100),
            Height = Dim.Px(EditorLayoutMetrics.AssetBrowserHeight),
            Background = new SolidFill(PanelBg),
            Border = new Border(new SolidFill(PanelBorder), 1.0),
            Padding = Pad.Symmetric(8, 5),
            Gap = 5,
        }, id: "asset-browser");
    }

    // --- Builder Helpers ---

    private static void ToolbarDivider(UiBuilder<EditorUi> row)
    {
        row.Box(_ => { }, new LayoutStyle
        {
            Width = Dim.Px(1),
            Height = Dim.Px(18),
            Background = new SolidFill(DividerFill),
            Margin = Pad.Symmetric(2, 0),
        });
    }

    private static void InspectorDivider(UiBuilder<EditorUi> col)
    {
        col.Box(_ => { }, new LayoutStyle
        {
            Width = Dim.Percent(100),
            Height = Dim.Px(1),
            Background = new SolidFill(DividerFill),
            Margin = Pad.Symmetric(0, 2),
        });
    }

    private static void ControlSlot(UiBuilder<EditorUi> parent, Action<UiBuilder<EditorUi>> build, double grow = 1.0, double? width = null)
    {
        parent.Column(build, new LayoutStyle
        {
            Grow = width.HasValue ? 0.0 : grow,
            Shrink = 1.0,
            Width = width.HasValue ? Dim.Px(width.Value) : Dim.Auto,
            Basis = width.HasValue ? Dim.Px(width.Value) : Dim.Zero,
            MinWidth = Dim.Px(40),
            Overflow = new OverflowClip(),
        });
    }

    private static NodeHandle PaddedTextButton(
        UiBuilder<EditorUi> parent,
        UiText label,
        Func<EditorUi, CommandCall<EditorUi>, CommandReply> onActivate,
        UiBool? enabled = null,
        string? id = null)
    {
        return parent.Button(content =>
        {
            content.Row(r => r.Text(label, ValueFont, wrap: false), new LayoutStyle
            {
                Padding = Pad.Symmetric(7, 3),
                AlignItems = new ItemAlignCenter(),
                JustifyContent = new ContentAlignCenter(),
            });
        }, onActivate, enabled: enabled, id: id);
    }

    private static NodeHandle IconTextButton(
        UiBuilder<EditorUi> parent,
        string id,
        string commandId,
        Action<UiBuilder<EditorUi>> buildIcons,
        UiText label,
        Func<EditorUi, CommandCall<EditorUi>, CommandReply> onActivate,
        UiBool? enabled = null,
        double grow = 0.0,
        bool iconAfterLabel = false)
    {
        parent.Command(commandId, onActivate);
        return parent.Box(wrap =>
        {
            wrap.Button(content =>
            {
                content.Row(r =>
                {
                    if (!iconAfterLabel) buildIcons(r);
                    r.Text(label, ValueFont, wrap: false);
                    if (iconAfterLabel) buildIcons(r);
                }, new LayoutStyle
                {
                    Padding = Pad.Symmetric(6, 3),
                    Gap = 4,
                    AlignItems = new ItemAlignCenter(),
                    JustifyContent = new ContentAlignCenter(),
                });
            }, onActivate, enabled: enabled, id: id);
        }, new LayoutStyle { Grow = grow });
    }

    private static void AccentButton(
        UiBuilder<EditorUi> parent,
        string label,
        string commandId,
        string buttonId,
        UiBool active,
        Func<EditorUi, CommandCall<EditorUi>, CommandReply> onActivate)
    {
        var cmd = parent.Command(commandId, onActivate);
        parent.Column(col =>
        {
            col.Button(content =>
            {
                content.Row(r => r.Text(label, ValueFont, wrap: false), new LayoutStyle
                {
                    Padding = Pad.Symmetric(6, 3),
                    AlignItems = new ItemAlignCenter(),
                    JustifyContent = new ContentAlignCenter(),
                });
            }, (self, call) => onActivate(self, call), id: buttonId);

            col.Box(strip =>
            {
                strip.Box(_ => { }, new LayoutStyle
                {
                    Width = Dim.Percent(100),
                    Height = Dim.Px(2),
                    Background = new SolidFill(AccentColor),
                }).Visible(active);
            }, new LayoutStyle { Width = Dim.Percent(100), Height = Dim.Px(2) });
        }, new LayoutStyle { Gap = 0 });
        _ = cmd;
    }

    private void ToolButton(
        UiBuilder<EditorUi> parent,
        PathOp[] iconOps,
        long cacheKey,
        string label,
        string commandId,
        string buttonId,
        UiBool active,
        EditorTool tool,
        ColorToken? iconColor = null)
    {
        var fillColor = iconColor ?? InkColor;
        parent.Command(commandId, (self, _) =>
        {
            self._main.SetTool(tool);
            return Reply.Complete();
        });

        parent.Column(col =>
        {
            col.Button(content =>
            {
                content.Row(r =>
                {
                    r.Path(EditorIcons.Size, EditorIcons.Size, iconOps, cacheKey, new SolidFill(fillColor), stroke: null);
                    r.Text(label, ValueFont, wrap: false);
                }, new LayoutStyle
                {
                    Padding = Pad.Symmetric(6, 3),
                    Gap = 4,
                    AlignItems = new ItemAlignCenter(),
                });
            }, (self, _) =>
            {
                self._main.SetTool(tool);
                return Reply.Complete();
            }, id: buttonId);

            col.Box(strip =>
            {
                strip.Box(_ => { }, new LayoutStyle
                {
                    Width = Dim.Percent(100),
                    Height = Dim.Px(2),
                    Background = new SolidFill(AccentColor),
                }).Visible(active);
            }, new LayoutStyle { Width = Dim.Percent(100), Height = Dim.Px(2) });
        }, new LayoutStyle { Gap = 0 });
    }

    private static void SpawnTile(
        UiBuilder<EditorUi> parent,
        PathOp[] iconOps,
        long cacheKey,
        ColorToken iconColor,
        string label,
        string commandId,
        string buttonId,
        UiBool visible,
        Func<EditorUi, CommandCall<EditorUi>, CommandReply> onActivate)
    {
        parent.Command(commandId, onActivate);
        parent.Box(tile =>
        {
            tile.Button(content =>
            {
                content.Row(r =>
                {
                    r.Path(EditorIcons.Size, EditorIcons.Size, iconOps, cacheKey, new SolidFill(iconColor), stroke: null);
                    r.Text(label, ValueFont, wrap: false);
                }, new LayoutStyle
                {
                    Padding = Pad.Symmetric(7, 4),
                    Gap = 5,
                    AlignItems = new ItemAlignCenter(),
                });
            }, onActivate, id: buttonId);
        }, new LayoutStyle()).Visible(visible);
    }

    private static InputHandle<string> StepperRow(
        UiBuilder<EditorUi> parent,
        string axisLabel,
        BoundValue<string> boundText,
        string commandSuffix,
        float step,
        Action<EditorUi, float> onStep,
        Action<EditorUi, float> onCommitValue)
    {
        InputHandle<string> textInput = null!;
        parent.Row(row =>
        {
            row.Box(lbl => lbl.Text(axisLabel, LabelFont, wrap: false), new LayoutStyle { Width = Dim.Px(26) });

            row.Command($"cmd.inspector.{commandSuffix}_minus", (self, _) =>
            {
                onStep(self, -step);
                return Reply.Complete();
            });
            row.Button(content =>
            {
                content.Row(r => r.Text("-", ValueFont, wrap: false), new LayoutStyle
                {
                    Width = Dim.Px(22),
                    Height = Dim.Px(22),
                    AlignItems = new ItemAlignCenter(),
                    JustifyContent = new ContentAlignCenter(),
                });
            }, (self, _) =>
            {
                onStep(self, -step);
                return Reply.Complete();
            }, id: $"btn-{commandSuffix}-minus");

            ControlSlot(row, slot =>
            {
                textInput = slot.TextInput(
                    boundText,
                    (self, _, txt) =>
                    {
                        if (TryParseFloat(txt, out float parsed))
                            onCommitValue(self, parsed);
                        else
                        {
                            self._main.SetStatus($"Invalid {axisLabel} value '{txt}'");
                            self.Refresh();
                        }
                        return Reply.Complete();
                    },
                    inputKind: new InputKindText(),
                    id: $"input-{commandSuffix}");
            });

            row.Command($"cmd.inspector.{commandSuffix}", (self, call) =>
            {
                if (call.TryGet(textInput, out string txt) && TryParseFloat(txt, out float parsed))
                    onCommitValue(self, parsed);
                return Reply.Complete();
            }, captures: textInput);

            row.Command($"cmd.inspector.{commandSuffix}_plus", (self, _) =>
            {
                onStep(self, step);
                return Reply.Complete();
            });
            row.Button(content =>
            {
                content.Row(r => r.Text("+", ValueFont, wrap: false), new LayoutStyle
                {
                    Width = Dim.Px(22),
                    Height = Dim.Px(22),
                    AlignItems = new ItemAlignCenter(),
                    JustifyContent = new ContentAlignCenter(),
                });
            }, (self, _) =>
            {
                onStep(self, step);
                return Reply.Complete();
            }, id: $"btn-{commandSuffix}-plus");
        }, new LayoutStyle
        {
            Width = Dim.Percent(100),
            Gap = 3,
            AlignItems = new ItemAlignCenter(),
        });
        return textInput;
    }

    private static void PhysMeterRow(
        UiBuilder<EditorUi> parent,
        string label,
        CollectionRef<PipItem> pips,
        BoundValue<string> readout,
        ColorToken pipColor)
    {
        parent.Row(row =>
        {
            row.Box(lbl => lbl.Text(label, LabelFont, wrap: false), new LayoutStyle { Width = Dim.Px(100) });

            row.Row(track =>
            {
                track.Repeat(pips, p => p.K, (pipUi, _) =>
                {
                    pipUi.Box(_ => { }, new LayoutStyle
                    {
                        Width = Dim.Px(4),
                        Height = Dim.Px(8),
                        Background = new SolidFill(pipColor),
                    });
                });
            }, new LayoutStyle
            {
                Width = Dim.Px(104),
                Height = Dim.Px(12),
                Background = new SolidFill(MeterTrackBg),
                Border = new Border(new SolidFill(PanelBorder), 1.0),
                Padding = Pad.All(1),
                Gap = 1,
                AlignItems = new ItemAlignCenter(),
            });

            row.Text(readout, MonoFont, wrap: false);
        }, new LayoutStyle
        {
            Width = Dim.Percent(100),
            Height = Dim.Px(EditorLayoutMetrics.InspectorBarHeight),
            Gap = 5,
            AlignItems = new ItemAlignCenter(),
        });
    }

    private static void PinnedPhysMeterRow(
        UiBuilder<EditorUi> parent,
        string label,
        CollectionRef<PipItem> pips,
        BoundValue<string> readout,
        ColorToken pipColor)
    {
        parent.Row(row =>
        {
            row.Box(lbl => lbl.Text(label, DimFont, wrap: false), new LayoutStyle
            {
                Width = Dim.Px(95),
                Overflow = new OverflowClip(),
            });

            row.Row(track =>
            {
                track.Repeat(pips, p => p.K, (pipUi, _) =>
                {
                    pipUi.Box(_ => { }, new LayoutStyle
                    {
                        Width = Dim.Px(2),
                        Height = Dim.Px(8),
                        Background = new SolidFill(pipColor),
                    });
                });
            }, new LayoutStyle
            {
                Width = Dim.Px(64),
                Height = Dim.Px(12),
                Background = new SolidFill(MeterTrackBg),
                Border = new Border(new SolidFill(PanelBorder), 1.0),
                Padding = Pad.All(1),
                Gap = 1,
                AlignItems = new ItemAlignCenter(),
            });

            row.Text(readout, MonoFont, wrap: false);
        }, new LayoutStyle
        {
            Width = Dim.Percent(100),
            Height = Dim.Px(EditorLayoutMetrics.PinnedBarHeight),
            Gap = 2,
            AlignItems = new ItemAlignCenter(),
        });
    }

    // --- Command Action Helpers ---

    private void SelectPreset(string presetKey)
    {
        _currentPresetKey = presetKey;
        _main.LoadPreset(presetKey);
    }

    private void StepPos(int axis, float delta)
    {
        if (_main.SelectedEntityId is not { } id) return;
        var def = GetCurrentTransformDef(id);
        if (def is null) return;
        var pos = new Vector3(def.X, def.Y, def.Z);
        pos[axis] += delta;
        _main.SetEntityTransform(id, pos);
    }

    private void SetPosAxis(int axis, float val)
    {
        if (_main.SelectedEntityId is not { } id) return;
        var def = GetCurrentTransformDef(id);
        if (def is null) return;
        var pos = new Vector3(def.X, def.Y, def.Z);
        pos[axis] = Math.Clamp(val, -100f, 100f);
        _main.SetEntityTransform(id, pos);
    }

    private SandboxEntityDef? GetCurrentTransformDef(string id)
    {
        var live = _main.GetEntityLiveDef(id);
        if (live is null) return null;
        if (live.Kind == SandboxEntityKind.Fella && _main.Session.Mode == SandboxMode.Edit)
            return _main.GetEntityAuthoredDef(id) ?? live;
        return live;
    }

    private void StepPropSize(int axis, float delta)
    {
        if (_main.SelectedEntityId is not { } id || _main.GetEntityLiveDef(id) is not { } def) return;
        var sz = new Vector3(def.SizeX, def.SizeY, def.SizeZ);
        sz[axis] = Math.Clamp(sz[axis] + delta, 0.05f, 20f);
        _main.SetPropSize(id, sz);
    }

    private void SetPropSizeAxis(int axis, float val)
    {
        if (_main.SelectedEntityId is not { } id || _main.GetEntityLiveDef(id) is not { } def) return;
        var sz = new Vector3(def.SizeX, def.SizeY, def.SizeZ);
        sz[axis] = Math.Clamp(val, 0.05f, 20f);
        _main.SetPropSize(id, sz);
    }

    private void StepPainBoxExtent(int axis, float delta)
    {
        if (_main.SelectedEntityId is not { } id || _main.GetEntityLiveDef(id) is not { } def) return;
        var ext = new Vector3(def.SizeX, def.SizeY, def.SizeZ);
        ext[axis] = Math.Clamp(ext[axis] + delta, 0.05f, 10f);
        _main.SetPainBoxExtents(id, ext);
    }

    private void SetPainBoxExtentAxis(int axis, float val)
    {
        if (_main.SelectedEntityId is not { } id || _main.GetEntityLiveDef(id) is not { } def) return;
        var ext = new Vector3(def.SizeX, def.SizeY, def.SizeZ);
        ext[axis] = Math.Clamp(val, 0.05f, 10f);
        _main.SetPainBoxExtents(id, ext);
    }

    private void StepEmitterRadius(float delta)
    {
        if (_main.SelectedEntityId is not { } id || _main.GetEntityLiveDef(id) is not { } def) return;
        float rad = Math.Clamp(def.Radius + delta, 0.1f, 100f);
        _main.SetEmitterRadius(id, rad);
    }

    private void SetEmitterRadiusAbs(float val)
    {
        if (_main.SelectedEntityId is not { } id) return;
        _main.SetEmitterRadius(id, Math.Clamp(val, 0.1f, 100f));
    }

    private static string Fmt2(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

    private static string FormatLabelSide(string label, Lodur.Side side) => side switch
    {
        Lodur.Side.Left => $"{label}.L",
        Lodur.Side.Right => $"{label}.R",
        _ => label,
    };

    private static string FormatWoundedParts(BodyPlan plan, ulong mask, int maxItems = 3) =>
        FormatMaskedLabels(Math.Min(plan.Parts.Count, 64), mask, i => (plan.Parts[i].Label, plan.Parts[i].Side), maxItems);

    private static string FormatSeveredJoints(BodyPlan plan, uint mask, int maxItems = 3) =>
        FormatMaskedLabels(Math.Min(plan.Joints.Count, 32), mask, i => (plan.Joints[i].Label, plan.Joints[i].Side), maxItems);

    private static string FormatMaskedLabels(int count, ulong mask, Func<int, (string Label, Lodur.Side Side)> getItem, int maxItems)
    {
        if (mask == 0UL) return string.Empty;
        var sb = new System.Text.StringBuilder();
        int shown = 0;
        int extra = 0;
        for (int i = 0; i < count; i++)
        {
            if ((mask & (1UL << i)) == 0UL) continue;
            if (shown < maxItems)
            {
                if (sb.Length > 0) sb.Append(", ");
                var (label, side) = getItem(i);
                sb.Append(FormatLabelSide(label, side));
                shown++;
            }
            else
            {
                extra++;
            }
        }
        if (extra > 0)
            sb.Append(" +").Append(extra);
        return sb.ToString();
    }

    private static bool TryParseFloat(string text, out float value) =>
        float.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);
}
