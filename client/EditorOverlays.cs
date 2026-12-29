using System;
using System.Collections.Generic;
using BadDay.Core;
using BadDay.Ymir;
using Godot;

namespace BadDay.Client;

internal static class EditorLayoutMetrics
{
    public const float TopToolbarHeight = 64f;
    public const float AssetBrowserHeight = 104f;
    public const float HierarchyWidth = 220f;
    public const float InspectorWidth = 284f;

    public const float DockBorder = 1f;
    public const float DockPadding = 6f;
    public const float DockInset = DockBorder + DockPadding; // 7 px
    public const float DockGap = 4f;

    // Inspector fixed row heights above Fella stat meters
    public const float InspectorHeadingHeight = 18f;
    public const float InspectorIdKindHeight = 16f;
    public const float InspectorNameRowHeight = 24f;
    public const float InspectorFrozenRowHeight = 20f;
    public const float InspectorTransformHeaderHeight = 16f;
    public const float InspectorTransformEditHeight = 72f;
    public const float InspectorTransformReadOnlyHeight = 16f;
    public const float InspectorDividerHeight = 5f;
    public const float InspectorPinRowHeight = 24f;
    public const float InspectorBrainRowHeight = 24f;
    public const float InspectorReleaseBtnHeight = 24f;
    public const float InspectorFellaStatsHeight = 90f;
    public const float InspectorBarHeight = 16f;
    public const float InspectorBarGap = 2f;

    // Docked Pinned Fella Card inside Hierarchy dock
    public const float PinnedCardHeight = 246f;
    public const float PinnedCardBorder = 1f;
    public const float PinnedCardPadding = 5f;
    public const float PinnedCardInset = PinnedCardBorder + PinnedCardPadding; // 6 px
    public const float PinnedCardGap = 3f;
    public const float PinnedCardHeaderHeight = 22f;
    public const float PinnedCardStatusHeight = 42f;
    public const float PinnedBarHeight = 16f;
    public const float PinnedBarGap = 2f;

    public const float PinnedCardBarsTopOffset =
        PinnedCardHeaderHeight + PinnedCardGap + PinnedCardStatusHeight + PinnedCardGap; // 70 px

    public static float InspectorMetersTopOffset(bool transformEditable)
    {
        float txHeight = transformEditable ? InspectorTransformEditHeight : InspectorTransformReadOnlyHeight;
        return DockInset
             + InspectorHeadingHeight + DockGap
             + InspectorIdKindHeight + DockGap
             + InspectorNameRowHeight + DockGap
             + InspectorFrozenRowHeight + DockGap
             + InspectorTransformHeaderHeight + DockGap
             + txHeight + DockGap
             + InspectorDividerHeight + DockGap
             + InspectorPinRowHeight + DockGap
             + InspectorBrainRowHeight + DockGap
             + InspectorReleaseBtnHeight + DockGap
             + InspectorFellaStatsHeight + DockGap;
    }
}

internal static class StatBarDocs
{
    public static readonly string[] StatIds =
    {
        "Pain",
        "Strain",
        "Sensory Overload",
        "Horny",
        "Will",
        "Resolve",
        "AirHunger",
        "Conscious",
        "BloodLoss",
    };

    private static readonly IReadOnlyDictionary<string, string> Tooltips = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Pain"] = "Pain: How much his body hurts right now. High pain makes him flinch, thrash, and lose focus.",
        ["Strain"] = "Strain: How hard he's fighting himself to hold still under stress or pain. Burns through Resolve.",
        ["Sensory Overload"] = "Sensory Overload: How overwhelmed he is by noise, flashes, and shock. At 0.75+ he curls up and cowers.",
        ["Horny"] = "Horny: Physical arousal from lower-body pokes or the pink syringe. Fades slowly over time.",
        ["Will"] = "Will: Overall mental grit left before snapping. When Will hits 0, he breaks and drops to the floor.",
        ["Resolve"] = "Resolve: Short-term stamina keeping him on task. When Resolve drains out, he suffers a Break.",
        ["AirHunger"] = "Air Hunger: How desperately he needs air from drowning or choking. Makes him clutch his throat.",
        ["Conscious"] = "Consciousness: How awake he is. Drops below 0.25 from head hits, pain shock, blood loss, or low oxygen.",
        ["BloodLoss"] = "Blood Loss: Fraction of total blood lost from cuts or severed limbs. Too much blood lost is fatal.",
    };

    public static bool TryGetTooltip(string statId, out string tooltip) =>
        Tooltips.TryGetValue(statId, out tooltip!);
}

/// <summary>
/// Non-interactive <see cref="CanvasLayer"/> (<c>Layer = 2</c>) sibling of <see cref="EditorUi"/>
/// rendering ELI5 hover tooltips for the 9 physiology bars and a comic-style thought balloon
/// clamped strictly inside the center 3D viewport safe rect.
/// </summary>
public partial class EditorOverlays : CanvasLayer
{
    private const float ViewportMargin = 6f;
    private const float SafeMargin = 8f;
    private const int TooltipFontSize = 13;
    private const float TooltipMaxWidth = 248f;
    private const float TooltipPadX = 10f;
    private const float TooltipPadY = 7f;
    private const int ThoughtFontSize = 13;
    private const float ThoughtMaxWidth = 220f;
    private const float ThoughtPadX = 12f;
    private const float ThoughtPadY = 7f;

    private readonly EditorMain _main;
    private readonly OverlayCanvas _canvas;

    private Vector2 _dot1Center;
    private float _dot1Radius;
    private Vector2 _dot2Center;
    private float _dot2Radius;
    private bool _hasDots;
    private bool _thoughtIsSpeech;
    private bool _hasTail;
    private Vector2 _tailTip;
    private float _tailBaseX;

    public string? ActiveTooltipStat { get; private set; }
    public string TooltipText { get; private set; } = string.Empty;
    public Rect2 TooltipRect { get; private set; }

    public bool ThoughtVisible { get; private set; }
    public string ActiveThoughtText { get; private set; } = string.Empty;
    public Rect2 ThoughtRect { get; private set; }

    public EditorOverlays(EditorMain main)
    {
        _main = main ?? throw new ArgumentNullException(nameof(main));
        Layer = 2;
        _canvas = new OverlayCanvas(this)
        {
            Name = "OverlayCanvas",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            AnchorLeft = 0f,
            AnchorTop = 0f,
            AnchorRight = 1f,
            AnchorBottom = 1f,
            OffsetLeft = 0f,
            OffsetTop = 0f,
            OffsetRight = 0f,
            OffsetBottom = 0f,
        };
        AddChild(_canvas);
    }

    public static bool IsSpeechLine(in SandboxFellaState st)
    {
        if (st.Dead || st.Consciousness <= 0.25) return false;
        if (st.Stroking) return true;
        if (st.AirHunger >= 0.45) return true;
        if (st.GoalId == ChamberBrain.CowerId || st.GoalId == OfficeBrain.RageId) return true;
        if (st.Analgesia > 0.25 && (st.Wounds > 0 || st.BloodLoss > 0.05)) return false;
        if (st.GoalId == "thrash" || st.GoalId == ChamberBrain.PainThrashId || st.GoalId == OfficeBrain.PainThrashId)
            return true;
        if (st.Pain >= 0.50) return true;
        if (st.SeesDeadBody) return true;
        if (st.Horny >= 0.30) return true;
        if (st.Pain >= 0.20) return true;
        return false;
    }

    public static string? ThoughtTextFor(in SandboxFellaState st)
    {
        if (st.Dead) return null;
        if (st.Consciousness <= 0.25) return "...";
        if (st.Stroking) return "My head... can't... move...";
        if (st.AirHunger >= 0.45) return "Can't... breathe!";
        if (st.GoalId == ChamberBrain.CowerId) return st.SeesDeadBody ? "No, no, no..." : "Too much! Stop it!";
        if (st.GoalId == OfficeBrain.RageId) return "Enough of this!";
        if (st.Analgesia > 0.25 && (st.Wounds > 0 || st.BloodLoss > 0.05))
            return "Wait... I don't feel that?";
        if (st.GoalId == "thrash" || st.GoalId == ChamberBrain.PainThrashId || st.GoalId == OfficeBrain.PainThrashId)
            return "Make it stop!";
        if (st.Pain >= 0.50) return "Ow!! That hurts!";
        if (st.SeesDeadBody) return (st.Arousal >= 0.65 || st.Resolve <= 0.45) ? "No, no, no..." : "Oh god... is he dead?!";
        if (st.Horny >= 0.70) return "Ngh... ah... stop...";
        if (st.Horny >= 0.30) return "Hmm... ngh...";
        if (st.Pain >= 0.20) return "Ow!! That hurts!";
        if (st.Arousal >= 0.50) return "So loud... my head...";
        if (st.BloodLoss >= 0.15) return "Feeling dizzy...";
        if (st.GoalId == OfficeBrain.CalmId) return "Finally... quiet.";
        if (st.GoalId == ChamberBrain.WithdrawId) return "Keep the money. I'm out.";

        return st.Brain switch
        {
            FellaBrainKind.Chamber => "Stay still... earn that cash.",
            FellaBrainKind.Office => "Just finish the shift...",
            _ => "Standing by...",
        };
    }

    public void UpdateFrame()
    {
        if (!IsInsideTree() || _main.Failure is not null)
        {
            ClearAll();
            return;
        }

        Vector2 vpSize = GetViewport()?.GetVisibleRect().Size ?? new Vector2(1280f, 720f);
        if (vpSize.X < 1f || vpSize.Y < 1f) vpSize = new Vector2(1280f, 720f);

        Font? font = ThemeDB.FallbackFont;
        UpdateTooltip(vpSize, font);
        UpdateThought(vpSize, font);
        _canvas.QueueRedraw();
    }

    private void ClearAll()
    {
        ActiveTooltipStat = null;
        TooltipText = string.Empty;
        TooltipRect = default;
        ThoughtVisible = false;
        ActiveThoughtText = string.Empty;
        ThoughtRect = default;
        _hasDots = false;
        _thoughtIsSpeech = false;
        _hasTail = false;
        _canvas.QueueRedraw();
    }

    private void UpdateTooltip(Vector2 vpSize, Font? font)
    {
        if (_main.Ui.TryHitStatBar(_main.Ui.LastPointerPos, out string statId, out Rect2 barRect) &&
            StatBarDocs.TryGetTooltip(statId, out string tip))
        {
            Vector2 textSize = MeasureWrapped(font, tip, TooltipMaxWidth, TooltipFontSize);
            float w = MathF.Ceiling(textSize.X) + TooltipPadX * 2f;
            float h = MathF.Ceiling(textSize.Y) + TooltipPadY * 2f;

            bool isRightDock = barRect.Position.X >= vpSize.X * 0.5f;
            float x = isRightDock ? barRect.Position.X - w - 10f : barRect.End.X + 10f;
            float y = barRect.Position.Y - 4f;

            x = Math.Clamp(x, ViewportMargin, MathF.Max(ViewportMargin, vpSize.X - w - ViewportMargin));
            y = Math.Clamp(y, ViewportMargin, MathF.Max(ViewportMargin, vpSize.Y - h - ViewportMargin));

            ActiveTooltipStat = statId;
            TooltipText = tip;
            TooltipRect = new Rect2(x, y, w, h);
        }
        else
        {
            ActiveTooltipStat = null;
            TooltipText = string.Empty;
            TooltipRect = default;
        }
    }

    private void UpdateThought(Vector2 vpSize, Font? font)
    {
        string? targetId = null;
        if (_main.SelectedEntityId is { } selId && _main.GetEntityLiveDef(selId) is { Kind: SandboxEntityKind.Fella })
            targetId = selId;
        else if (_main.PinnedFellaId is { } pinId && _main.GetEntityLiveDef(pinId) is { Kind: SandboxEntityKind.Fella })
            targetId = pinId;

        if (targetId is null)
        {
            ThoughtVisible = false;
            ActiveThoughtText = string.Empty;
            ThoughtRect = default;
            _hasDots = false;
            _thoughtIsSpeech = false;
            _hasTail = false;
            return;
        }

        var stOpt = _main.Session.GetFellaState(targetId);
        if (stOpt is not { } st || ThoughtTextFor(in st) is not { } thought)
        {
            ThoughtVisible = false;
            ActiveThoughtText = string.Empty;
            ThoughtRect = default;
            _hasDots = false;
            _thoughtIsSpeech = false;
            _hasTail = false;
            return;
        }

        var headWorld = new Vector3(st.Head.X, st.Head.Y, st.Head.Z);
        var bubbleAnchorWorld = headWorld + new Vector3(0f, 0.35f, 0f);
        var dotAnchorWorld = headWorld + new Vector3(0f, 0.14f, 0f);

        var cam = _main.Camera;
        if (cam is null || !IsInstanceValid(cam) || cam.IsPositionBehind(bubbleAnchorWorld))
        {
            ThoughtVisible = false;
            ActiveThoughtText = string.Empty;
            ThoughtRect = default;
            _hasDots = false;
            _thoughtIsSpeech = false;
            _hasTail = false;
            return;
        }

        Vector2 safeMin = new(EditorLayoutMetrics.HierarchyWidth + SafeMargin, EditorLayoutMetrics.TopToolbarHeight + SafeMargin);
        Vector2 safeMax = new(
            MathF.Max(safeMin.X + 40f, vpSize.X - EditorLayoutMetrics.InspectorWidth - SafeMargin),
            MathF.Max(safeMin.Y + 40f, vpSize.Y - EditorLayoutMetrics.AssetBrowserHeight - SafeMargin));

        Vector2 textSize = MeasureWrapped(font, thought, ThoughtMaxWidth, ThoughtFontSize);
        float w = MathF.Min(safeMax.X - safeMin.X, MathF.Ceiling(textSize.X) + ThoughtPadX * 2f);
        float h = MathF.Min(safeMax.Y - safeMin.Y, MathF.Ceiling(textSize.Y) + ThoughtPadY * 2f);

        Vector2 screenAnchor = cam.UnprojectPosition(bubbleAnchorWorld);
        float rx = Math.Clamp(screenAnchor.X - w * 0.5f, safeMin.X, MathF.Max(safeMin.X, safeMax.X - w));
        float ry = Math.Clamp(screenAnchor.Y - h, safeMin.Y, MathF.Max(safeMin.Y, safeMax.Y - h));

        ThoughtVisible = true;
        ActiveThoughtText = thought;
        ThoughtRect = new Rect2(rx, ry, w, h);
        _thoughtIsSpeech = IsSpeechLine(in st);

        if (!cam.IsPositionBehind(dotAnchorWorld))
        {
            Vector2 rawDotBase = cam.UnprojectPosition(dotAnchorWorld);
            Vector2 dotBase = new(
                Math.Clamp(rawDotBase.X, safeMin.X + 4f, safeMax.X - 4f),
                Math.Clamp(rawDotBase.Y, safeMin.Y + 4f, safeMax.Y - 4f));
            if (_thoughtIsSpeech)
            {
                _hasDots = false;
                float margin = MathF.Min(16f, ThoughtRect.Size.X * 0.35f);
                _tailBaseX = Math.Clamp(dotBase.X, ThoughtRect.Position.X + margin, ThoughtRect.End.X - margin);
                _tailTip = dotBase;
                _hasTail = _tailTip.Y > ThoughtRect.End.Y + 3f;
            }
            else
            {
                _hasTail = false;
                Vector2 pillTail = new(
                    Math.Clamp(dotBase.X, ThoughtRect.Position.X + 14f, ThoughtRect.End.X - 14f),
                    ThoughtRect.End.Y + 2f);

                _dot1Radius = 3.2f;
                _dot2Radius = 5.0f;
                _dot1Center = dotBase.Lerp(pillTail, 0.28f);
                _dot2Center = dotBase.Lerp(pillTail, 0.64f);
                _dot1Center = new Vector2(
                    Math.Clamp(_dot1Center.X, safeMin.X + _dot1Radius, safeMax.X - _dot1Radius),
                    Math.Clamp(_dot1Center.Y, safeMin.Y + _dot1Radius, safeMax.Y - _dot1Radius));
                _dot2Center = new Vector2(
                    Math.Clamp(_dot2Center.X, safeMin.X + _dot2Radius, safeMax.X - _dot2Radius),
                    Math.Clamp(_dot2Center.Y, safeMin.Y + _dot2Radius, safeMax.Y - _dot2Radius));
                _hasDots = _dot1Center.DistanceTo(_dot2Center) > 4f;
            }
        }
        else
        {
            _hasDots = false;
            _hasTail = false;
        }
    }

    private static Vector2 MeasureWrapped(Font? font, string text, float maxWidth, int fontSize)
    {
        if (font is null) return new Vector2(MathF.Min(maxWidth, text.Length * 7f), 18f);
        Vector2 single = font.GetStringSize(text, HorizontalAlignment.Left, -1, fontSize);
        if (single.X <= maxWidth)
            return new Vector2(MathF.Max(20f, single.X), MathF.Max(16f, single.Y));
        Vector2 multi = font.GetMultilineStringSize(text, HorizontalAlignment.Left, maxWidth, fontSize);
        return new Vector2(MathF.Min(maxWidth, MathF.Max(20f, multi.X)), MathF.Max(16f, multi.Y));
    }

    private sealed partial class OverlayCanvas : Control
    {
        private readonly EditorOverlays _owner;
        private readonly StyleBoxFlat _pillStyle;
        private readonly StyleBoxFlat _tooltipStyle;
        private readonly Vector2[] _tailPts = new Vector2[3];
        private readonly Color[] _tailCols =
        {
            Color.Color8(0xf4, 0xf2, 0xea, 0xef),
            Color.Color8(0xf4, 0xf2, 0xea, 0xef),
            Color.Color8(0xf4, 0xf2, 0xea, 0xef),
        };

        public OverlayCanvas(EditorOverlays owner)
        {
            _owner = owner;
            _pillStyle = new StyleBoxFlat
            {
                BgColor = Color.Color8(0xf4, 0xf2, 0xea, 0xef),
                BorderColor = Color.Color8(0x28, 0x2c, 0x34, 0xff),
                BorderWidthLeft = 2,
                BorderWidthTop = 2,
                BorderWidthRight = 2,
                BorderWidthBottom = 2,
                CornerRadiusTopLeft = 11,
                CornerRadiusTopRight = 11,
                CornerRadiusBottomLeft = 11,
                CornerRadiusBottomRight = 11,
            };
            _tooltipStyle = new StyleBoxFlat
            {
                BgColor = Color.Color8(0x16, 0x19, 0x20, 0xf4),
                BorderColor = Color.Color8(0x64, 0xa0, 0xe0, 0xff),
                BorderWidthLeft = 1,
                BorderWidthTop = 1,
                BorderWidthRight = 1,
                BorderWidthBottom = 1,
                CornerRadiusTopLeft = 5,
                CornerRadiusTopRight = 5,
                CornerRadiusBottomLeft = 5,
                CornerRadiusBottomRight = 5,
            };
        }

        public override void _Draw()
        {
            Font? font = ThemeDB.FallbackFont;

            if (_owner.ThoughtVisible && !string.IsNullOrEmpty(_owner.ActiveThoughtText))
            {
                if (!_owner._thoughtIsSpeech && _owner._hasDots)
                {
                    var fill = Color.Color8(0xf4, 0xf2, 0xea, 0xef);
                    var border = Color.Color8(0x28, 0x2c, 0x34, 0xff);
                    DrawCircle(_owner._dot1Center, _owner._dot1Radius + 1.5f, border);
                    DrawCircle(_owner._dot1Center, _owner._dot1Radius, fill);
                    DrawCircle(_owner._dot2Center, _owner._dot2Radius + 1.5f, border);
                    DrawCircle(_owner._dot2Center, _owner._dot2Radius, fill);
                }

                DrawStyleBox(_pillStyle, _owner.ThoughtRect);

                if (_owner._thoughtIsSpeech && _owner._hasTail)
                {
                    var border = Color.Color8(0x28, 0x2c, 0x34, 0xff);
                    float baseY = _owner.ThoughtRect.End.Y - 2f;
                    var pLeft = new Vector2(_owner._tailBaseX - 6f, baseY);
                    var pRight = new Vector2(_owner._tailBaseX + 6f, baseY);
                    var tip = _owner._tailTip;
                    _tailPts[0] = pLeft;
                    _tailPts[1] = pRight;
                    _tailPts[2] = tip;
                    DrawPolygon(_tailPts, _tailCols);
                    DrawLine(pLeft, tip, border, 2f, antialiased: true);
                    DrawLine(pRight, tip, border, 2f, antialiased: true);
                }

                if (font is not null)
                {
                    float textWidth = MathF.Max(20f, _owner.ThoughtRect.Size.X - ThoughtPadX * 2f);
                    var textPos = new Vector2(
                        _owner.ThoughtRect.Position.X + ThoughtPadX,
                        _owner.ThoughtRect.Position.Y + ThoughtPadY + font.GetAscent(ThoughtFontSize));
                    DrawMultilineString(
                        font,
                        textPos,
                        _owner.ActiveThoughtText,
                        HorizontalAlignment.Left,
                        textWidth,
                        ThoughtFontSize,
                        -1,
                        Color.Color8(0x16, 0x18, 0x1e, 0xff));
                }
            }

            if (_owner.ActiveTooltipStat is not null && !string.IsNullOrEmpty(_owner.TooltipText))
            {
                DrawStyleBox(_tooltipStyle, _owner.TooltipRect);
                if (font is not null)
                {
                    float textWidth = MathF.Max(20f, _owner.TooltipRect.Size.X - TooltipPadX * 2f);
                    var textPos = new Vector2(
                        _owner.TooltipRect.Position.X + TooltipPadX,
                        _owner.TooltipRect.Position.Y + TooltipPadY + font.GetAscent(TooltipFontSize));
                    DrawMultilineString(
                        font,
                        textPos,
                        _owner.TooltipText,
                        HorizontalAlignment.Left,
                        textWidth,
                        TooltipFontSize,
                        -1,
                        Color.Color8(0xe8, 0xe8, 0xe4, 0xff));
                }
            }
        }
    }
}
