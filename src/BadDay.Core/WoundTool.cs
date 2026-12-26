using System;
using Lodur;

namespace BadDay.Core;

/// <summary>
/// What a wound is made of: a <see cref="Depth"/> (m) and a <see cref="Severity"/>. Which tissue layers it cuts is not content:
/// Lodur's PartTissuesDef.Reach derives it from the depth and the hit point in the part's frame. Content, not a rule:
/// <see cref="Knife"/> is the click-cut's [P] until lodur-insult-resolution turns contacts into afflictions (question bds-first-wound-tool).
/// </summary>
public sealed record WoundTool
{
    /// <summary>A tool that cuts <paramref name="depth"/> m deep (finite and above 0) at <paramref name="severity"/>.</summary>
    public WoundTool(double depth, double severity)
    {
        if (!(double.IsFinite(depth) && depth > 0.0)) throw new ArgumentException("depth is not finite and above 0.", nameof(depth));
        Depth = depth;
        Severity = severity;
    }

    /// <summary>How deep the tool cuts, in m, through the part's skin outward-in (finite and above 0).</summary>
    public double Depth { get; }

    /// <summary>The severity of the Cut affliction on each reached layer.</summary>
    public double Severity { get; }

    /// <summary>
    /// 2 cm at severity 20 (ruling bds-bleed-by-vessels: an ordinary cut bleeds out in 2 to 4 minutes, a major vessel in about 30 s, the front of the throat drowns). At that depth: skin, fat and muscle on the limbs and trunk (bone lies past 2.26 cm there), skin and fat on the
    /// face and sides of the head, the larynx at the front of the throat, and bone as well as muscle in the hands and feet.
    /// </summary>
    public static WoundTool Knife { get; } = new(0.02, 20.0);

    /// <summary>
    /// Applies one Cut affliction of <paramref name="tool"/>'s severity to every tissue layer reached by <paramref name="tool"/>.Depth
    /// at <paramref name="point"/> (in <paramref name="part"/>'s local frame). When <paramref name="recycle"/> is true (sandbox),
    /// routes through <see cref="Physiology.AfflictRecycling"/> so repeated cuts never hit the 256-slot cap while keeping zero allocations;
    /// otherwise routes through <see cref="Physiology.Afflict"/> with all-or-none slot-cap refusal.
    /// Returns false when refused (null physiology/plan, invalid part, zero layers reached, or physiology full when not recycling). Post-mortem cuts are accepted while death remains permanent.
    /// </summary>
    public static bool ApplyCut(Physiology? physiology, PhysiologyPlan? physiologyPlan, int[]? stackOf,
        int cutIndex, int part, (float X, float Y, float Z) point, WoundTool tool, bool recycle = false)
    {
        if (physiology is null || physiologyPlan is null || stackOf is null || (uint)part >= (uint)stackOf.Length)
            return false;
        var stack = physiologyPlan.Parts[stackOf[part]];
        Span<int> layers = stackalloc int[stack.Tissues.Count];
        int n = stack.Reach(point, tool.Depth, layers);
        if (n <= 0) return false;
        return recycle
            ? physiology.AfflictRecycling(cutIndex, part, layers[..n], tool.Severity)
            : physiology.Afflict(cutIndex, part, layers[..n], tool.Severity);
    }
}
