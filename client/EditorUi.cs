using System;
using System.Collections.Generic;
using BadDay.Core;
using BadDay.Ymir;
using Godot;
using Lodur;

namespace BadDay.Client;

/// <summary>
/// Dark StyleBoxFlat 3D scene-editor chrome (CanvasLayer Layer 1, above Post Layer -1).
/// Root and center viewport hole use MouseFilterEnum.Ignore so 3D navigation/tools never stall;
/// docks use Stop so UI clicks never leak into OrbitCamera or 3D viewport tools.
/// </summary>
public partial class EditorUi : CanvasLayer
{
    private static readonly Color PanelBg = Color.Color8(0x14, 0x16, 0x1a, 0xea);
    private static readonly Color PanelBorder = Color.Color8(0x2c, 0x32, 0x3c);
    private static readonly Color BtnNormal = Color.Color8(0x22, 0x26, 0x2e);
    private static readonly Color BtnHover = Color.Color8(0x2e, 0x34, 0x40);
    private static readonly Color BtnPressed = Color.Color8(0x36, 0x56, 0x7a);
    private static readonly Color BtnPressedBorder = Color.Color8(0x64, 0xa0, 0xe0);
    private static readonly Color Ink = Color.Color8(0xe8, 0xe8, 0xe4);
    private static readonly Color MutedInk = Color.Color8(0x9a, 0xa2, 0xb0);

    private readonly EditorMain _main;
    private readonly Dictionary<double, Button> _timeScaleButtons = new();
    private readonly Dictionary<EditorTool, Button> _toolButtons = new();
    private readonly Dictionary<string, Button> _categoryButtons = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Button> _spawnButtons = new(StringComparer.Ordinal);
    private readonly List<string> _presetKeys = new();
    private readonly List<string> _savedKeys = new();

    private bool _syncingUi;
    private string _assetCategory = "All";

    // Top toolbar
    public Button PlayPauseButton { get; private set; } = null!;
    public Button StepButton { get; private set; } = null!;
    public Button ResetButton { get; private set; } = null!;
    public IReadOnlyDictionary<double, Button> TimeScaleButtons => _timeScaleButtons;
    public IReadOnlyDictionary<EditorTool, Button> ToolButtons => _toolButtons;
    public Label StatusBadge { get; private set; } = null!;
    public OptionButton PresetPicker { get; private set; } = null!;
    public LineEdit SceneNameEdit { get; private set; } = null!;
    public Button SaveButton { get; private set; } = null!;
    public OptionButton SavedPicker { get; private set; } = null!;
    public Button LoadSavedButton { get; private set; } = null!;
    public Button DeleteSavedButton { get; private set; } = null!;

    // Left Hierarchy
    public Label HierarchyCountsLabel { get; private set; } = null!;
    public Button DupButton { get; private set; } = null!;
    public Button DelButton { get; private set; } = null!;
    public Button FocusButton { get; private set; } = null!;
    public Tree HierarchyTree { get; private set; } = null!;

    // Right Inspector
    private Label _emptyInspectorLabel = null!;
    private VBoxContainer _entitySection = null!;
    private VBoxContainer _propSection = null!;
    private VBoxContainer _fellaSection = null!;
    private VBoxContainer _painBoxSection = null!;
    private VBoxContainer _emitterSection = null!;
    private VBoxContainer _jointSection = null!;

    public Label EntityIdKindLabel { get; private set; } = null!;
    public LineEdit EntityNameEdit { get; private set; } = null!;
    public CheckBox FrozenCheck { get; private set; } = null!;
    public Label TransformHeaderLabel { get; private set; } = null!;
    public SpinBox PosXSpin { get; private set; } = null!;
    public SpinBox PosYSpin { get; private set; } = null!;
    public SpinBox PosZSpin { get; private set; } = null!;

    public Label PropInfoLabel { get; private set; } = null!;
    public SpinBox SizeXSpin { get; private set; } = null!;
    public SpinBox SizeYSpin { get; private set; } = null!;
    public SpinBox SizeZSpin { get; private set; } = null!;

    public OptionButton BrainPicker { get; private set; } = null!;
    public Button ReleaseRestraintsButton { get; private set; } = null!;
    public Label FellaStatsLabel { get; private set; } = null!;
    public ProgressBar PainBar { get; private set; } = null!;
    public ProgressBar StrainBar { get; private set; } = null!;
    public ProgressBar ArousalBar { get; private set; } = null!;
    public ProgressBar WillBar { get; private set; } = null!;
    public ProgressBar ResolveBar { get; private set; } = null!;
    public ProgressBar AirHungerBar { get; private set; } = null!;
    public ProgressBar ConsciousnessBar { get; private set; } = null!;
    public ProgressBar BloodLossBar { get; private set; } = null!;

    public CheckButton PainBoxEnabledCheck { get; private set; } = null!;
    public HSlider PainBoxIntensitySlider { get; private set; } = null!;
    public Label PainBoxIntensityLabel { get; private set; } = null!;
    public SpinBox PainBoxExtXSpin { get; private set; } = null!;
    public SpinBox PainBoxExtYSpin { get; private set; } = null!;
    public SpinBox PainBoxExtZSpin { get; private set; } = null!;

    public CheckButton EmitterSilencedCheck { get; private set; } = null!;
    public HSlider EmitterIntensitySlider { get; private set; } = null!;
    public Label EmitterIntensityLabel { get; private set; } = null!;
    public OptionButton EmitterChannelPicker { get; private set; } = null!;
    public SpinBox EmitterRadiusSpin { get; private set; } = null!;

    public Label JointInfoLabel { get; private set; } = null!;
    public Button RemoveJointButton { get; private set; } = null!;

    // Bottom Asset Browser
    public IReadOnlyDictionary<string, Button> CategoryButtons => _categoryButtons;
    public IReadOnlyDictionary<string, Button> SpawnButtons => _spawnButtons;
    public Label StatusLabel { get; private set; } = null!;

    public EditorUi(EditorMain main)
    {
        _main = main;
        Layer = 1;
    }

    public override void _Ready()
    {
        var root = new VBoxContainer { Name = "RootLayout", MouseFilter = Control.MouseFilterEnum.Ignore };
        root.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        root.AddThemeConstantOverride("separation", 0);
        AddChild(root);

        root.AddChild(BuildTopToolbar());

        var middle = new HBoxContainer
        {
            Name = "MiddleRow",
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        middle.AddThemeConstantOverride("separation", 0);
        root.AddChild(middle);

        middle.AddChild(BuildHierarchyDock());
        middle.AddChild(new Control
        {
            Name = "ViewportHole",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        });
        middle.AddChild(BuildInspectorDock());

        root.AddChild(BuildAssetBrowser());

        RefreshSavedScenes();
        Refresh();
    }

    private PanelContainer BuildTopToolbar()
    {
        var panel = MakeDockPanel("TopToolbar", new Vector2(0, 68));
        var rows = new VBoxContainer();
        rows.AddThemeConstantOverride("separation", 4);
        panel.AddChild(rows);

        // Row 1: Transport + Tools + Status Badge
        var row1 = new HBoxContainer();
        row1.AddThemeConstantOverride("separation", 4);
        rows.AddChild(row1);

        PlayPauseButton = MakeButton("Play", () => _main.TogglePlayPause(), "Play / Pause (Space)");
        StepButton = MakeButton("Step", () => _main.StepOnce(), "Step 1 tick (.)");
        ResetButton = MakeButton("Reset", () => _main.ResetScene(), "Reset to Edit setup (R)");
        row1.AddChild(PlayPauseButton);
        row1.AddChild(StepButton);
        row1.AddChild(ResetButton);

        row1.AddChild(new VSeparator());

        foreach (double scale in new[] { 0.1, 0.25, 0.5, 1.0 })
        {
            double s = scale;
            var btn = MakeToggleButton($"{scale:0.##}x", () => _main.SetTimeScale(s));
            _timeScaleButtons[s] = btn;
            row1.AddChild(btn);
        }

        row1.AddChild(new VSeparator());

        var toolSpecs = new (EditorTool Tool, string Label, string Tip)[]
        {
            (EditorTool.SelectMove, "Select (1)", "Select / Move XZ (Shift+Y)"),
            (EditorTool.Grab, "Grab (2)", "Physics grab in Play"),
            (EditorTool.Poke, "Poke (3)", "Impulse poke"),
            (EditorTool.Knife, "Knife (4)", "Click Fella part to cut"),
            (EditorTool.Weld, "Weld (5)", "Two-click weld joint"),
        };
        foreach (var spec in toolSpecs)
        {
            var t = spec.Tool;
            var btn = MakeToggleButton(spec.Label, () => _main.SetTool(t), spec.Tip);
            _toolButtons[t] = btn;
            row1.AddChild(btn);
        }

        row1.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, MouseFilter = Control.MouseFilterEnum.Ignore });

        StatusBadge = MakeLabel("EDIT | t=0 | Blood: 0/0", Ink, 12);
        row1.AddChild(StatusBadge);

        // Row 2: Preset + CultCache .cc Save/Load/Delete
        var row2 = new HBoxContainer();
        row2.AddThemeConstantOverride("separation", 6);
        rows.AddChild(row2);

        row2.AddChild(MakeLabel("Preset:", MutedInk, 12));
        PresetPicker = StyleOption(new OptionButton { CustomMinimumSize = new Vector2(165, 0) });
        foreach (var preset in SandboxPresets.All)
        {
            _presetKeys.Add(preset.Key);
            PresetPicker.AddItem(preset.Name);
        }
        PresetPicker.Selected = 1; // Pain Box Chamber default
        PresetPicker.ItemSelected += idx =>
        {
            if (_syncingUi) return;
            int i = (int)idx;
            if (i >= 0 && i < _presetKeys.Count) _main.LoadPreset(_presetKeys[i]);
        };
        row2.AddChild(PresetPicker);

        row2.AddChild(new VSeparator());
        row2.AddChild(MakeLabel("Scene:", MutedInk, 12));

        SceneNameEdit = StyleLineEdit(new LineEdit { Text = "Pain Box Chamber", PlaceholderText = "Scene name...", CustomMinimumSize = new Vector2(170, 0) });
        row2.AddChild(SceneNameEdit);

        SaveButton = MakeButton("Save .cc", () =>
        {
            string name = SceneNameEdit.Text;
            _main.SaveSceneToStore(string.Empty, name);
        });
        row2.AddChild(SaveButton);

        row2.AddChild(new VSeparator());
        row2.AddChild(MakeLabel("Saved:", MutedInk, 12));

        SavedPicker = StyleOption(new OptionButton { CustomMinimumSize = new Vector2(160, 0) });
        row2.AddChild(SavedPicker);

        LoadSavedButton = MakeButton("Load", () =>
        {
            if (SelectedSavedKey() is { } key) _main.LoadSceneFromStore(key);
        });
        DeleteSavedButton = MakeButton("Delete", () =>
        {
            if (SelectedSavedKey() is { } key) _main.DeleteSceneFromStore(key);
        });
        row2.AddChild(LoadSavedButton);
        row2.AddChild(DeleteSavedButton);

        return panel;
    }

    private PanelContainer BuildHierarchyDock()
    {
        var panel = MakeDockPanel("HierarchyDock", new Vector2(220, 0));
        panel.SizeFlagsVertical = Control.SizeFlags.ExpandFill;

        var vbox = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        vbox.AddThemeConstantOverride("separation", 4);
        panel.AddChild(vbox);

        var header = new HBoxContainer();
        header.AddChild(MakeLabel("Hierarchy", Ink, 13));
        header.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        HierarchyCountsLabel = MakeLabel("0 / 0", MutedInk, 11);
        header.AddChild(HierarchyCountsLabel);
        vbox.AddChild(header);

        var actions = new HBoxContainer();
        actions.AddThemeConstantOverride("separation", 4);
        DupButton = MakeButton("Dup", () => _main.DuplicateSelected(), "Duplicate selected (Ctrl+D)");
        DelButton = MakeButton("Del", () => _main.DeleteSelected(), "Delete selected (Del)");
        FocusButton = MakeButton("Focus", () => _main.FocusSelected(), "Focus camera (F)");
        DupButton.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        DelButton.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        FocusButton.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        actions.AddChild(DupButton);
        actions.AddChild(DelButton);
        actions.AddChild(FocusButton);
        vbox.AddChild(actions);

        HierarchyTree = new Tree
        {
            Name = "HierarchyTree",
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            HideRoot = true,
            SelectMode = Tree.SelectModeEnum.Single,
        };
        HierarchyTree.AddThemeColorOverride("font_color", Ink);
        HierarchyTree.AddThemeFontSizeOverride("font_size", 12);
        HierarchyTree.AddThemeStyleboxOverride("panel", new StyleBoxFlat { BgColor = Color.Color8(0x10, 0x12, 0x16) });
        HierarchyTree.ItemSelected += OnHierarchyItemSelected;
        vbox.AddChild(HierarchyTree);

        return panel;
    }

    private PanelContainer BuildInspectorDock()
    {
        var panel = MakeDockPanel("InspectorDock", new Vector2(260, 0));
        panel.SizeFlagsVertical = Control.SizeFlags.ExpandFill;

        var scroll = new ScrollContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        panel.AddChild(scroll);

        var root = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        root.AddThemeConstantOverride("separation", 5);
        scroll.AddChild(root);

        root.AddChild(MakeLabel("Inspector", Ink, 13));
        _emptyInspectorLabel = MakeLabel("Click an entity or joint to inspect.", MutedInk, 12);
        _emptyInspectorLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        root.AddChild(_emptyInspectorLabel);

        // Common Entity Section
        _entitySection = new VBoxContainer { Visible = false };
        _entitySection.AddThemeConstantOverride("separation", 4);
        root.AddChild(_entitySection);

        EntityIdKindLabel = MakeLabel("", MutedInk, 12);
        _entitySection.AddChild(EntityIdKindLabel);

        var nameRow = new HBoxContainer();
        nameRow.AddChild(MakeLabel("Name", MutedInk, 12));
        EntityNameEdit = StyleLineEdit(new LineEdit { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        EntityNameEdit.TextSubmitted += txt =>
        {
            if (_syncingUi || _main.SelectedEntityId is not { } id) return;
            _main.RenameEntity(id, txt);
            EntityNameEdit.ReleaseFocus();
        };
        nameRow.AddChild(EntityNameEdit);
        _entitySection.AddChild(nameRow);

        FrozenCheck = new CheckBox { Text = "Frozen" };
        FrozenCheck.AddThemeColorOverride("font_color", Ink);
        FrozenCheck.AddThemeFontSizeOverride("font_size", 12);
        FrozenCheck.Toggled += on =>
        {
            if (_syncingUi || _main.SelectedEntityId is not { } id) return;
            _main.SetEntityFrozen(id, on);
        };
        _entitySection.AddChild(FrozenCheck);

        TransformHeaderLabel = MakeLabel("Transform", MutedInk, 12);
        _entitySection.AddChild(TransformHeaderLabel);
        PosXSpin = MakeSpin(-100, 100, 0.05, "X");
        PosYSpin = MakeSpin(-100, 100, 0.05, "Y");
        PosZSpin = MakeSpin(-100, 100, 0.05, "Z");
        _entitySection.AddChild(LabeledRow("X", PosXSpin));
        _entitySection.AddChild(LabeledRow("Y", PosYSpin));
        _entitySection.AddChild(LabeledRow("Z", PosZSpin));

        void CommitTransform(double _)
        {
            if (_syncingUi || _main.SelectedEntityId is not { } id) return;
            _main.SetEntityTransform(id, new Vector3((float)PosXSpin.Value, (float)PosYSpin.Value, (float)PosZSpin.Value));
        }
        PosXSpin.ValueChanged += CommitTransform;
        PosYSpin.ValueChanged += CommitTransform;
        PosZSpin.ValueChanged += CommitTransform;

        // Prop Section
        _propSection = new VBoxContainer { Visible = false };
        _propSection.AddThemeConstantOverride("separation", 4);
        _entitySection.AddChild(_propSection);
        _propSection.AddChild(new HSeparator());
        PropInfoLabel = MakeLabel("", MutedInk, 12);
        _propSection.AddChild(PropInfoLabel);
        _propSection.AddChild(MakeLabel("Half-Size / Radius", MutedInk, 12));
        SizeXSpin = MakeSpin(0.05, 20, 0.05, "SX");
        SizeYSpin = MakeSpin(0.05, 20, 0.05, "SY");
        SizeZSpin = MakeSpin(0.05, 20, 0.05, "SZ");
        _propSection.AddChild(LabeledRow("X/R", SizeXSpin));
        _propSection.AddChild(LabeledRow("Y/H", SizeYSpin));
        _propSection.AddChild(LabeledRow("Z", SizeZSpin));

        void CommitPropSize(double _)
        {
            if (_syncingUi || _main.SelectedEntityId is not { } id) return;
            _main.SetPropSize(id, new Vector3((float)SizeXSpin.Value, (float)SizeYSpin.Value, (float)SizeZSpin.Value));
        }
        SizeXSpin.ValueChanged += CommitPropSize;
        SizeYSpin.ValueChanged += CommitPropSize;
        SizeZSpin.ValueChanged += CommitPropSize;

        // Fella Section
        _fellaSection = new VBoxContainer { Visible = false };
        _fellaSection.AddThemeConstantOverride("separation", 4);
        _entitySection.AddChild(_fellaSection);
        _fellaSection.AddChild(new HSeparator());

        var brainRow = new HBoxContainer();
        brainRow.AddChild(MakeLabel("Brain", MutedInk, 12));
        BrainPicker = StyleOption(new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        foreach (var b in Enum.GetValues<FellaBrainKind>()) BrainPicker.AddItem(b.ToString(), (int)b);
        BrainPicker.ItemSelected += idx =>
        {
            if (_syncingUi || _main.SelectedEntityId is not { } id) return;
            _main.SetFellaBrain(id, (FellaBrainKind)BrainPicker.GetItemId((int)idx));
        };
        brainRow.AddChild(BrainPicker);
        _fellaSection.AddChild(brainRow);

        ReleaseRestraintsButton = MakeButton("Release Restraints", () =>
        {
            if (_main.SelectedEntityId is { } id) _main.ReleaseFellaRestraints(id);
        });
        _fellaSection.AddChild(ReleaseRestraintsButton);

        FellaStatsLabel = MakeLabel("", Ink, 11);
        FellaStatsLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _fellaSection.AddChild(FellaStatsLabel);

        PainBar = AddReadoutBar(_fellaSection, "Pain", Color.Color8(0xd8, 0x44, 0x3c));
        StrainBar = AddReadoutBar(_fellaSection, "Strain", Color.Color8(0xd8, 0x74, 0x2c));
        ArousalBar = AddReadoutBar(_fellaSection, "Arousal", Color.Color8(0xd8, 0x9c, 0x2c));
        WillBar = AddReadoutBar(_fellaSection, "Will", Color.Color8(0x4c, 0x9a, 0xd8));
        ResolveBar = AddReadoutBar(_fellaSection, "Resolve", Color.Color8(0x5c, 0x80, 0xd0));
        AirHungerBar = AddReadoutBar(_fellaSection, "AirHunger", Color.Color8(0x8c, 0x64, 0xc8));
        ConsciousnessBar = AddReadoutBar(_fellaSection, "Conscious", Color.Color8(0x52, 0xb8, 0x78));
        BloodLossBar = AddReadoutBar(_fellaSection, "BloodLoss", Color.Color8(0xb4, 0x24, 0x28));

        // PainBox Section
        _painBoxSection = new VBoxContainer { Visible = false };
        _painBoxSection.AddThemeConstantOverride("separation", 4);
        _entitySection.AddChild(_painBoxSection);
        _painBoxSection.AddChild(new HSeparator());

        PainBoxEnabledCheck = new CheckButton { Text = "PainBox Active" };
        PainBoxEnabledCheck.AddThemeColorOverride("font_color", Ink);
        PainBoxEnabledCheck.AddThemeFontSizeOverride("font_size", 12);
        PainBoxEnabledCheck.Toggled += on =>
        {
            if (_syncingUi || _main.SelectedEntityId is not { } id) return;
            _main.SetPainBoxEnabled(id, on);
        };
        _painBoxSection.AddChild(PainBoxEnabledCheck);

        PainBoxIntensityLabel = MakeLabel("Intensity: 0.80", MutedInk, 12);
        _painBoxSection.AddChild(PainBoxIntensityLabel);
        PainBoxIntensitySlider = new HSlider { MinValue = 0, MaxValue = PainBox.MaxLevel, Step = 0.05 };
        PainBoxIntensitySlider.ValueChanged += v =>
        {
            if (_syncingUi || _main.SelectedEntityId is not { } id) return;
            _main.SetPainBoxIntensity(id, v);
        };
        _painBoxSection.AddChild(PainBoxIntensitySlider);

        _painBoxSection.AddChild(MakeLabel("Half-Extents", MutedInk, 12));
        PainBoxExtXSpin = MakeSpin(0.05, 10, 0.05, "EX");
        PainBoxExtYSpin = MakeSpin(0.05, 10, 0.05, "EY");
        PainBoxExtZSpin = MakeSpin(0.05, 10, 0.05, "EZ");
        _painBoxSection.AddChild(LabeledRow("EX", PainBoxExtXSpin));
        _painBoxSection.AddChild(LabeledRow("EY", PainBoxExtYSpin));
        _painBoxSection.AddChild(LabeledRow("EZ", PainBoxExtZSpin));

        void CommitExtents(double _)
        {
            if (_syncingUi || _main.SelectedEntityId is not { } id) return;
            _main.SetPainBoxExtents(id, new Vector3((float)PainBoxExtXSpin.Value, (float)PainBoxExtYSpin.Value, (float)PainBoxExtZSpin.Value));
        }
        PainBoxExtXSpin.ValueChanged += CommitExtents;
        PainBoxExtYSpin.ValueChanged += CommitExtents;
        PainBoxExtZSpin.ValueChanged += CommitExtents;

        // Emitter Section
        _emitterSection = new VBoxContainer { Visible = false };
        _emitterSection.AddThemeConstantOverride("separation", 4);
        _entitySection.AddChild(_emitterSection);
        _emitterSection.AddChild(new HSeparator());

        EmitterSilencedCheck = new CheckButton { Text = "Silenced" };
        EmitterSilencedCheck.AddThemeColorOverride("font_color", Ink);
        EmitterSilencedCheck.AddThemeFontSizeOverride("font_size", 12);
        EmitterSilencedCheck.Toggled += on =>
        {
            if (_syncingUi || _main.SelectedEntityId is not { } id) return;
            _main.SetEmitterSilenced(id, on);
        };
        _emitterSection.AddChild(EmitterSilencedCheck);

        EmitterIntensityLabel = MakeLabel("Intensity: 0.30", MutedInk, 12);
        _emitterSection.AddChild(EmitterIntensityLabel);
        EmitterIntensitySlider = new HSlider { MinValue = 0, MaxValue = 5.0, Step = 0.05 };
        EmitterIntensitySlider.ValueChanged += v =>
        {
            if (_syncingUi || _main.SelectedEntityId is not { } id) return;
            _main.SetEmitterIntensity(id, v);
        };
        _emitterSection.AddChild(EmitterIntensitySlider);

        var chanRow = new HBoxContainer();
        chanRow.AddChild(MakeLabel("Channel", MutedInk, 12));
        EmitterChannelPicker = StyleOption(new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        foreach (var ch in Enum.GetValues<Channel>()) EmitterChannelPicker.AddItem(ch.ToString(), (int)ch);
        EmitterChannelPicker.ItemSelected += idx =>
        {
            if (_syncingUi || _main.SelectedEntityId is not { } id) return;
            _main.SetEmitterChannel(id, (Channel)EmitterChannelPicker.GetItemId((int)idx));
        };
        chanRow.AddChild(EmitterChannelPicker);
        _emitterSection.AddChild(chanRow);

        EmitterRadiusSpin = MakeSpin(0.1, 100, 0.5, "Rad");
        EmitterRadiusSpin.ValueChanged += v =>
        {
            if (_syncingUi || _main.SelectedEntityId is not { } id) return;
            _main.SetEmitterRadius(id, (float)v);
        };
        _emitterSection.AddChild(LabeledRow("Radius", EmitterRadiusSpin));

        // Joint Section
        _jointSection = new VBoxContainer { Visible = false };
        _jointSection.AddThemeConstantOverride("separation", 6);
        root.AddChild(_jointSection);
        JointInfoLabel = MakeLabel("", Ink, 12);
        JointInfoLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _jointSection.AddChild(JointInfoLabel);
        RemoveJointButton = MakeButton("Break / Remove Joint", () =>
        {
            if (_main.SelectedJointId is { } jid) _main.RemoveJoint(jid);
        });
        _jointSection.AddChild(RemoveJointButton);

        return panel;
    }

    private PanelContainer BuildAssetBrowser()
    {
        var panel = MakeDockPanel("AssetBrowser", new Vector2(0, 96));
        var vbox = new VBoxContainer();
        vbox.AddThemeConstantOverride("separation", 4);
        panel.AddChild(vbox);

        var topRow = new HBoxContainer();
        topRow.AddThemeConstantOverride("separation", 4);
        vbox.AddChild(topRow);

        topRow.AddChild(MakeLabel("Assets:", MutedInk, 12));
        foreach (var cat in new[] { "All", "Puppets", "Props", "Devices" })
        {
            string c = cat;
            var btn = MakeToggleButton(cat, () => SetAssetCategory(c));
            _categoryButtons[c] = btn;
            topRow.AddChild(btn);
        }

        topRow.AddChild(new VSeparator());
        StatusLabel = MakeLabel("Ready", MutedInk, 12);
        StatusLabel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        StatusLabel.ClipText = true;
        topRow.AddChild(StatusLabel);

        var flow = new HFlowContainer { Name = "SpawnPalette" };
        flow.AddThemeConstantOverride("h_separation", 4);
        flow.AddThemeConstantOverride("v_separation", 4);
        vbox.AddChild(flow);

        void AddSpawn(string label, string category, Action onPress)
        {
            var btn = MakeButton(label, onPress);
            btn.SetMeta("category", category);
            _spawnButtons[label] = btn;
            flow.AddChild(btn);
        }

        AddSpawn("Fella Free", "Puppets", () => _main.SpawnFellaAsset(FellaBrainKind.Passive, restrained: false, "Fella (Free)"));
        AddSpawn("Fella Seated", "Puppets", () => _main.SpawnFellaAsset(FellaBrainKind.Chamber, restrained: true, "Fella (Seated)"));
        AddSpawn("Fella Office", "Puppets", () => _main.SpawnFellaAsset(FellaBrainKind.Office, restrained: true, "Fella (Office)"));

        AddSpawn("Crate", "Props", () => _main.SpawnPropAsset(SandboxPropShape.Box, 0.30f, (0.25f, 0.25f, 0.25f), 400f, false, "Crate"));
        AddSpawn("Steel Block", "Props", () => _main.SpawnPropAsset(SandboxPropShape.Box, 0.35f, (0.25f, 0.25f, 0.25f), 7800f, false, "Steel Block"));
        AddSpawn("Heavy Sphere", "Props", () => _main.SpawnPropAsset(SandboxPropShape.Sphere, 0.35f, (0.25f, 0.25f, 0.25f), 3000f, false, "Heavy Sphere"));
        AddSpawn("Plank", "Props", () => _main.SpawnPropAsset(SandboxPropShape.Box, 0.15f, (0.80f, 0.06f, 0.22f), 600f, false, "Plank"));
        AddSpawn("Pillar", "Props", () => _main.SpawnPropAsset(SandboxPropShape.Box, 0.75f, (0.20f, 0.75f, 0.20f), 1200f, false, "Pillar"));
        AddSpawn("Static Platform", "Props", () => _main.SpawnPropAsset(SandboxPropShape.Box, 1.00f, (1.00f, 0.10f, 1.00f), 1000f, true, "Static Platform"));

        AddSpawn("Pain Box", "Devices", () => _main.SpawnPainBoxAsset());
        AddSpawn("Audio Emitter", "Devices", () => _main.SpawnEmitterAsset(Channel.Audio));
        AddSpawn("Visual Emitter", "Devices", () => _main.SpawnEmitterAsset(Channel.Visual));

        SetAssetCategory("All");
        return panel;
    }

    public void SetAssetCategory(string category)
    {
        _assetCategory = category;
        _syncingUi = true;
        try
        {
            foreach (var (cat, btn) in _categoryButtons)
                btn.SetPressedNoSignal(cat == category);
            foreach (var btn in _spawnButtons.Values)
            {
                string c = btn.GetMeta("category").AsString();
                btn.Visible = category == "All" || c == category;
            }
        }
        finally
        {
            _syncingUi = false;
        }
    }

    public void SetSceneName(string name)
    {
        if (SceneNameEdit is null) return;
        _syncingUi = true;
        try
        {
            SceneNameEdit.Text = name;
        }
        finally
        {
            _syncingUi = false;
        }
    }

    public void SetStatusText(string text)
    {
        if (StatusLabel is not null) StatusLabel.Text = text;
    }

    public void RefreshSavedScenes(string? selectKey = null)
    {
        if (SavedPicker is null) return;
        _syncingUi = true;
        try
        {
            string? prev = selectKey ?? SelectedSavedKey();
            SavedPicker.Clear();
            _savedKeys.Clear();
            if (_main.Failure is null)
            {
                var entries = _main.Session.ListSavedScenes();
                int selectIdx = 0;
                for (int i = 0; i < entries.Count; i++)
                {
                    _savedKeys.Add(entries[i].Key);
                    SavedPicker.AddItem($"{entries[i].Name} [{entries[i].Key}]");
                    if (entries[i].Key == prev) selectIdx = i;
                }
                if (entries.Count > 0) SavedPicker.Selected = selectIdx;
            }
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private string? SelectedSavedKey()
    {
        int idx = SavedPicker.Selected;
        return idx >= 0 && idx < _savedKeys.Count ? _savedKeys[idx] : null;
    }

    public void Refresh()
    {
        if (HierarchyTree is null) return;
        _syncingUi = true;
        try
        {
            if (_main.Failure is not null)
            {
                StatusBadge.Text = "ERROR";
                SetStatusText(_main.StatusMessage);
                return;
            }

            var session = _main.Session;
            PlayPauseButton.Text = session.Mode == SandboxMode.Play ? "Pause" : "Play";

            foreach (var (scale, btn) in _timeScaleButtons)
                btn.SetPressedNoSignal(Math.Abs(_main.TimeScale - scale) < 1e-4);

            foreach (var (tool, btn) in _toolButtons)
                btn.SetPressedNoSignal(_main.Tool == tool);

            var entities = session.Entities;
            var joints = session.Joints;
            HierarchyCountsLabel.Text = $"{entities.Count}E / {joints.Count}J";

            // Rebuild Hierarchy Tree
            HierarchyTree.Clear();
            var rootItem = HierarchyTree.CreateItem();
            TreeItem? toSelect = null;

            if (entities.Count > 0)
            {
                var entGroup = HierarchyTree.CreateItem(rootItem);
                entGroup.SetText(0, "Entities");
                entGroup.SetSelectable(0, false);
                foreach (var e in entities)
                {
                    string prefix = e.Kind switch
                    {
                        SandboxEntityKind.Fella => "[F]",
                        SandboxEntityKind.Prop => "[P]",
                        SandboxEntityKind.PainBox => "[B]",
                        SandboxEntityKind.Emitter => "[E]",
                        _ => "[?]",
                    };
                    var item = HierarchyTree.CreateItem(entGroup);
                    item.SetText(0, $"{prefix} {e.Name}");
                    item.SetMetadata(0, $"E:{e.Id}");
                    if (e.Id == _main.SelectedEntityId) toSelect = item;
                }
            }

            if (joints.Count > 0)
            {
                var jointGroup = HierarchyTree.CreateItem(rootItem);
                jointGroup.SetText(0, "Joints");
                jointGroup.SetSelectable(0, false);
                foreach (var j in joints)
                {
                    var item = HierarchyTree.CreateItem(jointGroup);
                    string target = j.EntityBId ?? "World";
                    item.SetText(0, $"[J] {j.Kind} ({j.EntityAId}->{target})");
                    item.SetMetadata(0, $"J:{j.Id}");
                    if (j.Id == _main.SelectedJointId) toSelect = item;
                }
            }

            toSelect?.Select(0);

            bool hasEntity = _main.SelectedEntityId is not null;
            bool hasJoint = _main.SelectedJointId is not null;
            DupButton.Disabled = !hasEntity;
            DelButton.Disabled = !hasEntity && !hasJoint;
            FocusButton.Disabled = !hasEntity && !hasJoint;

            // Rebuild Inspector visibility & values
            var selEntity = hasEntity ? _main.GetEntityLiveDef(_main.SelectedEntityId!) : null;
            var selJoint = hasJoint ? _main.GetJointDef(_main.SelectedJointId!) : null;

            _emptyInspectorLabel.Visible = selEntity is null && selJoint is null;
            _entitySection.Visible = selEntity is not null;
            _jointSection.Visible = selJoint is not null;

            if (selEntity is not null)
            {
                EntityIdKindLabel.Text = $"{selEntity.Id} ({selEntity.Kind})";
                if (!EntityNameEdit.HasFocus()) EntityNameEdit.Text = selEntity.Name;

                bool canFreeze = selEntity.Kind is SandboxEntityKind.Fella or SandboxEntityKind.Prop;
                FrozenCheck.Visible = canFreeze;
                if (canFreeze) FrozenCheck.SetPressedNoSignal(selEntity.Frozen);

                bool isFella = selEntity.Kind == SandboxEntityKind.Fella;
                bool fellaEdit = isFella && session.Mode == SandboxMode.Edit;
                var txDef = fellaEdit ? (_main.GetEntityAuthoredDef(selEntity.Id) ?? selEntity) : selEntity;
                bool editableTx = !isFella || fellaEdit;

                TransformHeaderLabel.Text = isFella
                    ? (fellaEdit ? "Transform (Edit Offset)" : "Pelvis Pose (Play Read-Only)")
                    : "Transform";

                PosXSpin.Editable = editableTx;
                PosYSpin.Editable = editableTx;
                PosZSpin.Editable = editableTx;
                PosXSpin.SetValueNoSignal(txDef.X);
                PosYSpin.SetValueNoSignal(txDef.Y);
                PosZSpin.SetValueNoSignal(txDef.Z);

                _propSection.Visible = selEntity.Kind == SandboxEntityKind.Prop;
                _fellaSection.Visible = selEntity.Kind == SandboxEntityKind.Fella;
                _painBoxSection.Visible = selEntity.Kind == SandboxEntityKind.PainBox;
                _emitterSection.Visible = selEntity.Kind == SandboxEntityKind.Emitter;

                if (selEntity.Kind == SandboxEntityKind.Prop)
                {
                    PropInfoLabel.Text = $"Shape: {selEntity.Shape} | Density: {selEntity.Density:0}";
                    SizeXSpin.SetValueNoSignal(selEntity.SizeX);
                    SizeYSpin.SetValueNoSignal(selEntity.SizeY);
                    SizeZSpin.SetValueNoSignal(selEntity.SizeZ);
                    SizeYSpin.Editable = selEntity.Shape != SandboxPropShape.Sphere;
                    SizeZSpin.Editable = selEntity.Shape == SandboxPropShape.Box;
                }
                else if (selEntity.Kind == SandboxEntityKind.Fella)
                {
                    for (int i = 0; i < BrainPicker.ItemCount; i++)
                    {
                        if (BrainPicker.GetItemId(i) == (int)selEntity.Brain)
                        {
                            BrainPicker.Selected = i;
                            break;
                        }
                    }
                    ReleaseRestraintsButton.Disabled = !selEntity.Restrained;
                }
                else if (selEntity.Kind == SandboxEntityKind.PainBox)
                {
                    PainBoxEnabledCheck.SetPressedNoSignal(selEntity.Intensity > 0.0);
                    PainBoxIntensitySlider.SetValueNoSignal(selEntity.Intensity);
                    PainBoxIntensityLabel.Text = $"Intensity: {selEntity.Intensity:0.00}";
                    PainBoxExtXSpin.SetValueNoSignal(selEntity.SizeX);
                    PainBoxExtYSpin.SetValueNoSignal(selEntity.SizeY);
                    PainBoxExtZSpin.SetValueNoSignal(selEntity.SizeZ);
                }
                else if (selEntity.Kind == SandboxEntityKind.Emitter)
                {
                    EmitterSilencedCheck.SetPressedNoSignal(selEntity.Intensity <= 0.0);
                    EmitterIntensitySlider.SetValueNoSignal(selEntity.Intensity);
                    EmitterIntensityLabel.Text = $"Intensity: {selEntity.Intensity:0.00}";
                    for (int i = 0; i < EmitterChannelPicker.ItemCount; i++)
                    {
                        if (EmitterChannelPicker.GetItemId(i) == (int)selEntity.Channel)
                        {
                            EmitterChannelPicker.Selected = i;
                            break;
                        }
                    }
                    EmitterRadiusSpin.SetValueNoSignal(selEntity.Radius);
                }
            }

            if (selJoint is not null)
            {
                string partA = selJoint.PartAIndex >= 0 ? $"#{selJoint.PartAIndex}" : "Body";
                string partB = selJoint.EntityBId is null ? "World Ground" : (selJoint.PartBIndex is { } pb && pb >= 0 ? $"{selJoint.EntityBId}#{pb}" : selJoint.EntityBId);
                JointInfoLabel.Text = $"Joint: {selJoint.Id}\nKind: {selJoint.Kind}\nA: {selJoint.EntityAId} ({partA})\nB: {partB}\nAnchor: ({selJoint.AnchorX:0.00}, {selJoint.AnchorY:0.00}, {selJoint.AnchorZ:0.00})\nBreakForce: {selJoint.BreakForce}";
            }
        }
        finally
        {
            _syncingUi = false;
        }

        UpdateLiveReadouts();
    }

    public void UpdateLiveReadouts()
    {
        if (_main.Failure is not null || StatusBadge is null) return;
        var session = _main.Session;
        var blood = session.BloodView;
        StatusBadge.Text = $"{session.Mode.ToString().ToUpperInvariant()} | t={session.TickIndex} | Blood: {blood.LiveDrops} drops, {blood.WetCount} wet";

        if (_main.SelectedEntityId is not { } id) return;
        var live = _main.GetEntityLiveDef(id);
        if (live is null) return;

        _syncingUi = true;
        try
        {
            if (live.Kind == SandboxEntityKind.Fella && _fellaSection.Visible)
            {
                if (session.GetFellaState(id) is { } st)
                {
                    PainBar.SetValueNoSignal(Math.Clamp(st.Pain, 0.0, 1.0));
                    StrainBar.SetValueNoSignal(Math.Clamp(st.Strain, 0.0, 1.0));
                    ArousalBar.SetValueNoSignal(Math.Clamp(st.Arousal, 0.0, 1.0));
                    WillBar.SetValueNoSignal(Math.Clamp(st.Will, 0.0, 1.0));
                    ResolveBar.SetValueNoSignal(Math.Clamp(st.Resolve, 0.0, 1.0));
                    AirHungerBar.SetValueNoSignal(Math.Clamp(st.AirHunger, 0.0, 1.0));
                    ConsciousnessBar.SetValueNoSignal(Math.Clamp(st.Consciousness, 0.0, 1.0));
                    BloodLossBar.SetValueNoSignal(Math.Clamp(st.BloodLoss, 0.0, 1.0));

                    string status = st.Dead ? $"DEAD ({st.DeathCause})" : (st.WillBroken ? "BROKEN" : "Intact");
                    FellaStatsLabel.Text = $"Goal: {st.GoalId} | Breaks: {st.Breaks} ({status})\nWounds: {st.Wounds} | BloodLoss: {st.BloodLoss:0.00}\nAirway: Liq={st.AirwayLiquid:0.00} Occ={st.Occlusion:0.00}";
                    ReleaseRestraintsButton.Disabled = !st.Restrained;

                    if (session.Mode != SandboxMode.Edit)
                    {
                        PosXSpin.SetValueNoSignal(st.Pelvis.X);
                        PosYSpin.SetValueNoSignal(st.Pelvis.Y);
                        PosZSpin.SetValueNoSignal(st.Pelvis.Z);
                    }
                }
            }
            else if (live.Kind == SandboxEntityKind.Prop && _entitySection.Visible && session.Mode == SandboxMode.Play)
            {
                if (!PosXSpin.GetLineEdit().HasFocus()) PosXSpin.SetValueNoSignal(live.X);
                if (!PosYSpin.GetLineEdit().HasFocus()) PosYSpin.SetValueNoSignal(live.Y);
                if (!PosZSpin.GetLineEdit().HasFocus()) PosZSpin.SetValueNoSignal(live.Z);
            }
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void OnHierarchyItemSelected()
    {
        if (_syncingUi) return;
        var item = HierarchyTree.GetSelected();
        if (item is null) return;
        var meta = item.GetMetadata(0).AsString();
        if (meta.StartsWith("E:", StringComparison.Ordinal))
            _main.SelectEntity(meta[2..]);
        else if (meta.StartsWith("J:", StringComparison.Ordinal))
            _main.SelectJoint(meta[2..]);
    }

    private static PanelContainer MakeDockPanel(string name, Vector2 minSize)
    {
        var panel = new PanelContainer
        {
            Name = name,
            CustomMinimumSize = minSize,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        panel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = PanelBg,
            BorderColor = PanelBorder,
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            ContentMarginLeft = 6,
            ContentMarginTop = 5,
            ContentMarginRight = 6,
            ContentMarginBottom = 5,
        });
        return panel;
    }

    private static Label MakeLabel(string text, Color color, int size)
    {
        var label = new Label { Text = text };
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeFontSizeOverride("font_size", size);
        return label;
    }

    private static Button MakeButton(string text, Action onPressed, string? tooltip = null)
    {
        var btn = new Button { Text = text, TooltipText = tooltip ?? string.Empty };
        StyleButton(btn);
        btn.Pressed += onPressed;
        return btn;
    }

    private static Button MakeToggleButton(string text, Action onPressed, string? tooltip = null)
    {
        var btn = new Button { Text = text, ToggleMode = true, TooltipText = tooltip ?? string.Empty };
        StyleButton(btn);
        btn.Pressed += onPressed;
        return btn;
    }

    private static void StyleButton(Button btn)
    {
        btn.AddThemeColorOverride("font_color", Ink);
        btn.AddThemeColorOverride("font_hover_color", Colors.White);
        btn.AddThemeColorOverride("font_pressed_color", Colors.White);
        btn.AddThemeFontSizeOverride("font_size", 12);
        btn.AddThemeStyleboxOverride("normal", MakeBtnBox(BtnNormal, PanelBorder));
        btn.AddThemeStyleboxOverride("hover", MakeBtnBox(BtnHover, PanelBorder));
        btn.AddThemeStyleboxOverride("pressed", MakeBtnBox(BtnPressed, BtnPressedBorder));
    }

    private static StyleBoxFlat MakeBtnBox(Color bg, Color border) => new()
    {
        BgColor = bg,
        BorderColor = border,
        BorderWidthLeft = 1,
        BorderWidthTop = 1,
        BorderWidthRight = 1,
        BorderWidthBottom = 1,
        ContentMarginLeft = 7,
        ContentMarginTop = 3,
        ContentMarginRight = 7,
        ContentMarginBottom = 3,
    };

    private static OptionButton StyleOption(OptionButton opt)
    {
        opt.AddThemeColorOverride("font_color", Ink);
        opt.AddThemeFontSizeOverride("font_size", 12);
        opt.AddThemeStyleboxOverride("normal", MakeBtnBox(BtnNormal, PanelBorder));
        opt.AddThemeStyleboxOverride("hover", MakeBtnBox(BtnHover, PanelBorder));
        return opt;
    }

    private static LineEdit StyleLineEdit(LineEdit le)
    {
        le.AddThemeColorOverride("font_color", Ink);
        le.AddThemeFontSizeOverride("font_size", 12);
        le.AddThemeStyleboxOverride("normal", MakeBtnBox(Color.Color8(0x10, 0x12, 0x16), PanelBorder));
        return le;
    }

    private static SpinBox MakeSpin(double min, double max, double step, string prefix)
    {
        var sb = new SpinBox
        {
            MinValue = min,
            MaxValue = max,
            Step = step,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        sb.GetLineEdit().AddThemeColorOverride("font_color", Ink);
        sb.GetLineEdit().AddThemeFontSizeOverride("font_size", 12);
        return sb;
    }

    private static HBoxContainer LabeledRow(string label, Control control)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 6);
        var lbl = MakeLabel(label, MutedInk, 12);
        lbl.CustomMinimumSize = new Vector2(36, 0);
        row.AddChild(lbl);
        row.AddChild(control);
        return row;
    }

    private static ProgressBar AddReadoutBar(VBoxContainer parent, string title, Color fill)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 6);
        var lbl = MakeLabel(title, MutedInk, 11);
        lbl.CustomMinimumSize = new Vector2(68, 0);
        row.AddChild(lbl);

        var bar = new ProgressBar
        {
            MinValue = 0,
            MaxValue = 1,
            Step = 0,
            ShowPercentage = false,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(120, 14),
        };
        bar.AddThemeStyleboxOverride("background", new StyleBoxFlat
        {
            BgColor = Color.Color8(0x1c, 0x1c, 0x20),
            BorderColor = PanelBorder,
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
        });
        bar.AddThemeStyleboxOverride("fill", new StyleBoxFlat { BgColor = fill });
        row.AddChild(bar);
        parent.AddChild(row);
        return bar;
    }
}
