using System;
using BadDay.Core;
using GameCult.Caching;
using Lodur;
using MessagePack;

namespace BadDay.Client;

[MessagePackObject]
public sealed class EditorEntityRow
{
    [Key(0), CultElementId] public string Id { get; set; } = string.Empty;
    [Key(1)] public string Name { get; set; } = string.Empty;
    [Key(2)] public bool Selected { get; set; }
    [Key(3)] public bool IsFella { get; set; }
    [Key(4)] public bool IsProp { get; set; }
    [Key(5)] public bool IsPainBox { get; set; }
    [Key(6)] public bool IsAudioEmitter { get; set; }
    [Key(7)] public bool IsVisualEmitter { get; set; }
}

[MessagePackObject]
public sealed class EditorJointRow
{
    [Key(0), CultElementId] public string Id { get; set; } = string.Empty;
    [Key(1)] public string Label { get; set; } = string.Empty;
    [Key(2)] public bool Selected { get; set; }
}

[MessagePackObject]
public sealed class EditorSavedRow
{
    [Key(0), CultElementId] public string Key { get; set; } = string.Empty;
    [Key(1)] public string Name { get; set; } = string.Empty;
    [Key(2)] public string Label { get; set; } = string.Empty;
}

[MessagePackObject]
public sealed class PipItem
{
    [Key(0), CultElementId] public string K { get; set; } = string.Empty;
}

[CultDocument("bds.editor_ui.state", "bds.editor_ui.state.v1")]
[MessagePackObject]
public sealed class EditorUiState
{
    private static readonly PipItem[][] s_pipBuckets = BuildPipBuckets();

    private static PipItem[][] BuildPipBuckets()
    {
        var buckets = new PipItem[21][];
        var pool = new PipItem[20];
        for (int i = 0; i < 20; i++)
            pool[i] = new PipItem { K = i.ToString() };

        buckets[0] = Array.Empty<PipItem>();
        for (int len = 1; len <= 20; len++)
        {
            var arr = new PipItem[len];
            Array.Copy(pool, 0, arr, 0, len);
            buckets[len] = arr;
        }
        return buckets;
    }

    public static PipItem[] PipsFor(double normalized)
    {
        double clamped = Math.Clamp(normalized, 0.0, 1.0);
        int count = (int)Math.Round(clamped * 20.0);
        return s_pipBuckets[Math.Clamp(count, 0, 20)];
    }

    // --- Toolbar ---
    [Key(0)] public string PlayPauseLabel { get; set; } = "Play";
    [Key(1)] public bool ShowPlayIcon { get; set; } = true;
    [Key(2)] public bool ShowPauseIcon { get; set; }
    [Key(3)] public bool Scale01Active { get; set; }
    [Key(4)] public bool Scale025Active { get; set; }
    [Key(5)] public bool Scale05Active { get; set; }
    [Key(6)] public bool Scale10Active { get; set; } = true;
    [Key(7)] public bool ToolSelectActive { get; set; } = true;
    [Key(8)] public bool ToolGrabActive { get; set; }
    [Key(9)] public bool ToolPokeActive { get; set; }
    [Key(10)] public bool ToolKnifeActive { get; set; }
    [Key(11)] public bool ToolWeldActive { get; set; }
    [Key(12)] public string ModeAndStatusBadge { get; set; } = "EDIT | t=0 | Blood: 0 drops, 0 wet";
    [Key(13)] public string PresetKey { get; set; } = "preset:pain-box-chamber";
    [Key(14)] public string SceneName { get; set; } = "Pain Box Chamber";
    [Key(15)] public string SavedSummary { get; set; } = "Saved (0)";
    [Key(16)] public bool SavedMenuOpen { get; set; }
    [Key(17)] public bool HasSavedScenes { get; set; }
    [Key(18)] public EditorSavedRow[] SavedScenes { get; set; } = Array.Empty<EditorSavedRow>();

    // --- Hierarchy ---
    [Key(19)] public string HierarchyCounts { get; set; } = "0E / 0J";
    [Key(20)] public bool HasEntity { get; set; }
    [Key(21)] public bool HasSelection { get; set; }
    [Key(22)] public bool HasEntities { get; set; }
    [Key(23)] public bool HasJoints { get; set; }
    [Key(24)] public EditorEntityRow[] Entities { get; set; } = Array.Empty<EditorEntityRow>();
    [Key(25)] public EditorJointRow[] Joints { get; set; } = Array.Empty<EditorJointRow>();

    // --- Inspector Visibility & Common ---
    [Key(26)] public bool InspectorEmpty { get; set; } = true;
    [Key(27)] public bool ShowEntity { get; set; }
    [Key(28)] public bool ShowJoint { get; set; }
    [Key(29)] public bool ShowProp { get; set; }
    [Key(30)] public bool ShowFella { get; set; }
    [Key(31)] public bool ShowPainBox { get; set; }
    [Key(32)] public bool ShowEmitter { get; set; }

    [Key(33)] public string EntityIdKind { get; set; } = string.Empty;
    [Key(34)] public string EntityName { get; set; } = string.Empty;
    [Key(35)] public bool CanFreeze { get; set; }
    [Key(36)] public bool EntityFrozen { get; set; }
    [Key(37)] public string TransformHeader { get; set; } = "Transform";
    [Key(38)] public bool TransformEditable { get; set; } = true;
    [Key(39)] public bool TransformReadOnly { get; set; }
    [Key(40)] public string PosXText { get; set; } = "0.00";
    [Key(41)] public string PosYText { get; set; } = "0.00";
    [Key(42)] public string PosZText { get; set; } = "0.00";
    [Key(43)] public string PosReadOnlyText { get; set; } = string.Empty;

    // --- Prop ---
    [Key(44)] public string PropInfo { get; set; } = string.Empty;
    [Key(45)] public string SizeXText { get; set; } = "0.25";
    [Key(46)] public string SizeYText { get; set; } = "0.25";
    [Key(47)] public string SizeZText { get; set; } = "0.25";
    [Key(48)] public bool SizeYEditable { get; set; } = true;
    [Key(49)] public bool SizeYReadOnly { get; set; }
    [Key(50)] public bool SizeZEditable { get; set; } = true;
    [Key(51)] public bool SizeZReadOnly { get; set; }

    // --- Fella ---
    [Key(52)] public FellaBrainKind FellaBrain { get; set; } = FellaBrainKind.Chamber;
    [Key(53)] public bool CanReleaseRestraints { get; set; }
    [Key(54)] public string FellaStats { get; set; } = string.Empty;
    [Key(55)] public PipItem[] PainPips { get; set; } = Array.Empty<PipItem>();
    [Key(56)] public string PainValue { get; set; } = "0.00";
    [Key(57)] public PipItem[] StrainPips { get; set; } = Array.Empty<PipItem>();
    [Key(58)] public string StrainValue { get; set; } = "0.00";
    [Key(59)] public PipItem[] ArousalPips { get; set; } = Array.Empty<PipItem>();
    [Key(60)] public string ArousalValue { get; set; } = "0.00";
    [Key(61)] public PipItem[] WillPips { get; set; } = Array.Empty<PipItem>();
    [Key(62)] public string WillValue { get; set; } = "0.00";
    [Key(63)] public PipItem[] ResolvePips { get; set; } = Array.Empty<PipItem>();
    [Key(64)] public string ResolveValue { get; set; } = "0.00";
    [Key(65)] public PipItem[] AirHungerPips { get; set; } = Array.Empty<PipItem>();
    [Key(66)] public string AirHungerValue { get; set; } = "0.00";
    [Key(67)] public PipItem[] ConsciousnessPips { get; set; } = Array.Empty<PipItem>();
    [Key(68)] public string ConsciousnessValue { get; set; } = "0.00";
    [Key(69)] public PipItem[] BloodLossPips { get; set; } = Array.Empty<PipItem>();
    [Key(70)] public string BloodLossValue { get; set; } = "0.00";

    // --- PainBox ---
    [Key(71)] public bool PainBoxEnabled { get; set; }
    [Key(72)] public double PainBoxIntensity { get; set; }
    [Key(73)] public string PainBoxIntensityText { get; set; } = "Intensity: 0.80";
    [Key(74)] public string PainBoxExtXText { get; set; } = "0.20";
    [Key(75)] public string PainBoxExtYText { get; set; } = "0.20";
    [Key(76)] public string PainBoxExtZText { get; set; } = "0.20";

    // --- Emitter ---
    [Key(77)] public bool EmitterSilenced { get; set; }
    [Key(78)] public double EmitterIntensity { get; set; }
    [Key(79)] public string EmitterIntensityText { get; set; } = "Intensity: 0.30";
    [Key(80)] public Channel EmitterChannel { get; set; } = Channel.Audio;
    [Key(81)] public string EmitterRadiusText { get; set; } = "10.00";

    // --- Joint ---
    [Key(82)] public string JointInfo { get; set; } = string.Empty;

    // --- Asset Browser ---
    [Key(83)] public bool CatAllActive { get; set; } = true;
    [Key(84)] public bool CatPuppetsActive { get; set; }
    [Key(85)] public bool CatPropsActive { get; set; }
    [Key(86)] public bool CatDevicesActive { get; set; }
    [Key(87)] public bool ShowPuppets { get; set; } = true;
    [Key(88)] public bool ShowProps { get; set; } = true;
    [Key(89)] public bool ShowDevices { get; set; } = true;
    [Key(90)] public string StatusText { get; set; } = "Ready";
    [Key(91)] public bool NoSavedScenes { get; set; } = true;
    [Key(92)] public PipItem[] HornyPips { get; set; } = Array.Empty<PipItem>();
    [Key(93)] public string HornyValue { get; set; } = "0.00";
    [Key(94)] public bool ToolRopeActive { get; set; }
    [Key(95)] public bool ToolPainkillerActive { get; set; }
    [Key(96)] public bool ToolHornyActive { get; set; }

    // --- Pinned Fella Card ---
    [Key(97)] public bool IsSelectedFellaPinned { get; set; }
    [Key(98)] public string PinButtonLabel { get; set; } = "Pin to HUD";
    [Key(99)] public bool HasPinnedFella { get; set; }
    [Key(100)] public string PinnedFellaName { get; set; } = string.Empty;
    [Key(101)] public string PinnedFellaStatus { get; set; } = string.Empty;
    [Key(102)] public PipItem[] PinnedPainPips { get; set; } = Array.Empty<PipItem>();
    [Key(103)] public string PinnedPainValue { get; set; } = "0.00";
    [Key(104)] public PipItem[] PinnedStrainPips { get; set; } = Array.Empty<PipItem>();
    [Key(105)] public string PinnedStrainValue { get; set; } = "0.00";
    [Key(106)] public PipItem[] PinnedArousalPips { get; set; } = Array.Empty<PipItem>();
    [Key(107)] public string PinnedArousalValue { get; set; } = "0.00";
    [Key(108)] public PipItem[] PinnedHornyPips { get; set; } = Array.Empty<PipItem>();
    [Key(109)] public string PinnedHornyValue { get; set; } = "0.00";
    [Key(110)] public PipItem[] PinnedWillPips { get; set; } = Array.Empty<PipItem>();
    [Key(111)] public string PinnedWillValue { get; set; } = "0.00";
    [Key(112)] public PipItem[] PinnedResolvePips { get; set; } = Array.Empty<PipItem>();
    [Key(113)] public string PinnedResolveValue { get; set; } = "0.00";
    [Key(114)] public PipItem[] PinnedAirHungerPips { get; set; } = Array.Empty<PipItem>();
    [Key(115)] public string PinnedAirHungerValue { get; set; } = "0.00";
    [Key(116)] public PipItem[] PinnedConsciousnessPips { get; set; } = Array.Empty<PipItem>();
    [Key(117)] public string PinnedConsciousnessValue { get; set; } = "0.00";
    [Key(118)] public PipItem[] PinnedBloodLossPips { get; set; } = Array.Empty<PipItem>();
    [Key(119)] public string PinnedBloodLossValue { get; set; } = "0.00";
    [Key(120)] public bool ToolClottingActive { get; set; }
    [Key(121)] public bool DeathPopupVisible { get; set; }
    [Key(122)] public string DeathPopupTitle { get; set; } = string.Empty;
    [Key(123)] public string DeathPopupCause { get; set; } = string.Empty;

    public ulong ComputeFingerprint()
    {
        var fp = new Fingerprint();
        fp.Add(PlayPauseLabel);
        fp.Add(ShowPlayIcon);
        fp.Add(ShowPauseIcon);
        fp.Add(Scale01Active);
        fp.Add(Scale025Active);
        fp.Add(Scale05Active);
        fp.Add(Scale10Active);
        fp.Add(ToolSelectActive);
        fp.Add(ToolGrabActive);
        fp.Add(ToolPokeActive);
        fp.Add(ToolKnifeActive);
        fp.Add(ToolWeldActive);
        fp.Add(ToolRopeActive);
        fp.Add(ToolPainkillerActive);
        fp.Add(ToolHornyActive);
        fp.Add(ToolClottingActive);
        fp.Add(ModeAndStatusBadge);
        fp.Add(PresetKey);
        fp.Add(SceneName);
        fp.Add(SavedSummary);
        fp.Add(SavedMenuOpen);
        fp.Add(HasSavedScenes);
        fp.Add(SavedScenes.Length);
        foreach (var s in SavedScenes)
        {
            fp.Add(s.Key);
            fp.Add(s.Name);
            fp.Add(s.Label);
        }

        fp.Add(HierarchyCounts);
        fp.Add(HasEntity);
        fp.Add(HasSelection);
        fp.Add(HasEntities);
        fp.Add(HasJoints);
        fp.Add(Entities.Length);
        foreach (var e in Entities)
        {
            fp.Add(e.Id);
            fp.Add(e.Name);
            fp.Add(e.Selected);
            fp.Add(e.IsFella);
            fp.Add(e.IsProp);
            fp.Add(e.IsPainBox);
            fp.Add(e.IsAudioEmitter);
            fp.Add(e.IsVisualEmitter);
        }
        fp.Add(Joints.Length);
        foreach (var j in Joints)
        {
            fp.Add(j.Id);
            fp.Add(j.Label);
            fp.Add(j.Selected);
        }

        fp.Add(InspectorEmpty);
        fp.Add(ShowEntity);
        fp.Add(ShowJoint);
        fp.Add(ShowProp);
        fp.Add(ShowFella);
        fp.Add(ShowPainBox);
        fp.Add(ShowEmitter);

        fp.Add(EntityIdKind);
        fp.Add(EntityName);
        fp.Add(CanFreeze);
        fp.Add(EntityFrozen);
        fp.Add(TransformHeader);
        fp.Add(TransformEditable);
        fp.Add(TransformReadOnly);
        fp.Add(PosXText);
        fp.Add(PosYText);
        fp.Add(PosZText);
        fp.Add(PosReadOnlyText);

        fp.Add(PropInfo);
        fp.Add(SizeXText);
        fp.Add(SizeYText);
        fp.Add(SizeZText);
        fp.Add(SizeYEditable);
        fp.Add(SizeYReadOnly);
        fp.Add(SizeZEditable);
        fp.Add(SizeZReadOnly);

        fp.Add((int)FellaBrain);
        fp.Add(CanReleaseRestraints);
        fp.Add(FellaStats);
        fp.Add(PainPips.Length);
        fp.Add(PainValue);
        fp.Add(StrainPips.Length);
        fp.Add(StrainValue);
        fp.Add(ArousalPips.Length);
        fp.Add(ArousalValue);
        fp.Add(HornyPips.Length);
        fp.Add(HornyValue);
        fp.Add(WillPips.Length);
        fp.Add(WillValue);
        fp.Add(ResolvePips.Length);
        fp.Add(ResolveValue);
        fp.Add(AirHungerPips.Length);
        fp.Add(AirHungerValue);
        fp.Add(ConsciousnessPips.Length);
        fp.Add(ConsciousnessValue);
        fp.Add(BloodLossPips.Length);
        fp.Add(BloodLossValue);

        fp.Add(PainBoxEnabled);
        fp.Add(BitConverter.DoubleToInt64Bits(PainBoxIntensity));
        fp.Add(PainBoxIntensityText);
        fp.Add(PainBoxExtXText);
        fp.Add(PainBoxExtYText);
        fp.Add(PainBoxExtZText);

        fp.Add(EmitterSilenced);
        fp.Add(BitConverter.DoubleToInt64Bits(EmitterIntensity));
        fp.Add(EmitterIntensityText);
        fp.Add((int)EmitterChannel);
        fp.Add(EmitterRadiusText);

        fp.Add(JointInfo);

        fp.Add(CatAllActive);
        fp.Add(CatPuppetsActive);
        fp.Add(CatPropsActive);
        fp.Add(CatDevicesActive);
        fp.Add(ShowPuppets);
        fp.Add(ShowProps);
        fp.Add(ShowDevices);
        fp.Add(StatusText);
        fp.Add(NoSavedScenes);

        fp.Add(IsSelectedFellaPinned);
        fp.Add(PinButtonLabel);
        fp.Add(HasPinnedFella);
        fp.Add(PinnedFellaName);
        fp.Add(PinnedFellaStatus);
        fp.Add(PinnedPainPips.Length);
        fp.Add(PinnedPainValue);
        fp.Add(PinnedStrainPips.Length);
        fp.Add(PinnedStrainValue);
        fp.Add(PinnedArousalPips.Length);
        fp.Add(PinnedArousalValue);
        fp.Add(PinnedHornyPips.Length);
        fp.Add(PinnedHornyValue);
        fp.Add(PinnedWillPips.Length);
        fp.Add(PinnedWillValue);
        fp.Add(PinnedResolvePips.Length);
        fp.Add(PinnedResolveValue);
        fp.Add(PinnedAirHungerPips.Length);
        fp.Add(PinnedAirHungerValue);
        fp.Add(PinnedConsciousnessPips.Length);
        fp.Add(PinnedConsciousnessValue);
        fp.Add(PinnedBloodLossPips.Length);
        fp.Add(PinnedBloodLossValue);
        fp.Add(DeathPopupVisible);
        fp.Add(DeathPopupTitle);
        fp.Add(DeathPopupCause);
        return fp.Value;
    }

    private struct Fingerprint
    {
        private const ulong Offset = 14695981039346656037UL;
        private const ulong Prime = 1099511628211UL;
        public ulong Value;

        public Fingerprint() => Value = Offset;

        public void Add(bool v) => Add(v ? 1UL : 0UL);

        public void Add(int v) => Add((ulong)(uint)v);

        public void Add(long v) => Add((ulong)v);

        public void Add(ulong v)
        {
            Value ^= v;
            Value *= Prime;
        }

        public void Add(string? s)
        {
            if (s is null)
            {
                Add(0xFFFFFFFFUL);
                return;
            }
            Add(s.Length);
            for (int i = 0; i < s.Length; i++)
                Add((ulong)s[i]);
        }
    }
}
