using System;
using BadDay.Core;
using Lodur;
using Lodur.Body.Ymir;
using Ymir.Box3D;

namespace BadDay.Ymir;

/// <summary>Per-Fella derived grounded balance and capture-point stepping state.</summary>
internal sealed class FellaBalanceState
{
    public int GroundedTicksRemaining;
    public float SupportY;
    public int SwingLeg;
    public int StepTimer;
    public float StepTargetX;
    public float StepTargetZ;
    public int CooldownTicks;

    public FellaBalanceState() => Reset();

    public void Reset()
    {
        GroundedTicksRemaining = 0;
        SupportY = 0f;
        SwingLeg = -1;
        StepTimer = 0;
        StepTargetX = 0f;
        StepTargetZ = 0f;
        CooldownTicks = 0;
    }
}

/// <summary>Cached humanoid part/joint ordinals and joint-frame transforms for zero-alloc balance evaluation.</summary>
internal readonly struct BalanceRig
{
    public readonly int PartCount;
    public readonly int PelvisPart;
    public readonly int TorsoPart;
    public readonly int ShinLPart;
    public readonly int ShinRPart;
    public readonly int FootLPart;
    public readonly int FootRPart;
    public readonly int SpineJoint;
    public readonly int HipLJoint;
    public readonly int HipRJoint;
    public readonly int KneeLJoint;
    public readonly int KneeRJoint;
    public readonly int AnkleLJoint;
    public readonly int AnkleRJoint;
    public readonly Quat HipFrame;
    public readonly Quat HipFrameInv;
    public readonly (float X, float Y, float Z) HipLOffset;
    public readonly (float X, float Y, float Z) HipROffset;
    private readonly int[] _parentPart;
    private readonly int[] _parentJoint;

    public BalanceRig(BodyPlan plan)
    {
        PartCount = plan.Parts.Count;
        PelvisPart = plan.PartIndex("Pelvis");
        TorsoPart = plan.PartIndex("Torso");
        ShinLPart = plan.PartIndex("Shin", Side.Left);
        ShinRPart = plan.PartIndex("Shin", Side.Right);
        FootLPart = plan.PartIndex("Foot", Side.Left);
        FootRPart = plan.PartIndex("Foot", Side.Right);

        SpineJoint = plan.JointIndex("Spine");
        HipLJoint = plan.JointIndex("Hip", Side.Left);
        HipRJoint = plan.JointIndex("Hip", Side.Right);
        KneeLJoint = plan.JointIndex("Knee", Side.Left);
        KneeRJoint = plan.JointIndex("Knee", Side.Right);
        AnkleLJoint = plan.JointIndex("Ankle", Side.Left);
        AnkleRJoint = plan.JointIndex("Ankle", Side.Right);

        var hipDef = plan.Joints[HipLJoint];
        HipFrame = ArcFromZ(hipDef.Axis.X, hipDef.Axis.Y, hipDef.Axis.Z);
        HipFrameInv = HipFrame.Conjugate();

        var pelvisPos = plan.Parts[PelvisPart].Position;
        var hipLAnchor = plan.Joints[HipLJoint].Anchor;
        var hipRAnchor = plan.Joints[HipRJoint].Anchor;
        HipLOffset = (hipLAnchor.X - pelvisPos.X, hipLAnchor.Y - pelvisPos.Y, hipLAnchor.Z - pelvisPos.Z);
        HipROffset = (hipRAnchor.X - pelvisPos.X, hipRAnchor.Y - pelvisPos.Y, hipRAnchor.Z - pelvisPos.Z);

        _parentPart = new int[PartCount];
        _parentJoint = new int[PartCount];
        for (int p = 0; p < PartCount; p++)
        {
            _parentPart[p] = plan.ParentOf(p);
            _parentJoint[p] = -1;
        }
        for (int j = 0; j < plan.Joints.Count; j++)
            _parentJoint[plan.Joints[j].Child] = j;
    }

    public int ParentPart(int part) => _parentPart[part];
    public int ParentJoint(int part) => _parentJoint[part];

    private static Quat ArcFromZ(float ax, float ay, float az)
    {
        float len = MathF.Sqrt(ax * ax + ay * ay + az * az);
        if (len > 1e-6f) { ax /= len; ay /= len; az /= len; }
        else { return Quat.Identity; }

        if (az > 0.999999f) return Quat.Identity;
        if (az < -0.999999f) return new Quat(1f, 0f, 0f, 0f);

        float qx = -ay;
        float qy = ax;
        float qz = 0f;
        float qw = 1f + az;
        float inv = 1f / MathF.Sqrt(qx * qx + qy * qy + qw * qw);
        return new Quat(qx * inv, qy * inv, qz * inv, qw * inv);
    }
}

/// <summary>
/// Pure-BDS grounded capture-point balance and reactive stepping layer.
/// Self-contained so deleting this file cleanly yields authority to a future Ymir-native RL policy.
/// </summary>
internal static class GroundedBalance
{
    private const int GroundHysteresisTicks = 12;
    private const int StepDurationTicks = 30;
    private const int StepCooldownTicks = 12;
    private const float MaxFootSpreadXZ = 0.22f;
    private const float RecenterMaxSpeedSq = 0.16f * 0.16f;

    private const float MinPelvisFootSpanY = 0.40f;
    private const float MaxGroundedPelvisVy = 1.0f;
    private const float MaxGroundedPelvisSpanY = 1.30f;

    private const float StandPelvisOffsetY = 1.03f;
    private const float PelvisVerticalKp = 1600f;
    private const float PelvisVerticalKd = 140f;
    private const float PelvisVerticalMaxUpForce = 500f;

    private const float CenterKp = 460f;
    private const float CenterKd = 110f;
    private const float CenterMaxForce = 220f;

    private const float PelvisUprightKp = 185f;
    private const float PelvisUprightKd = 3.6f;
    private const float PelvisUprightMaxTorque = 160f;

    private const float TorsoUprightKp = 440f;
    private const float TorsoUprightKd = 15f;
    private const float TorsoUprightMaxTorque = 240f;

    private const float SupportMarginX = 0.11f;
    private const float SupportMarginZ = 0.13f;
    private const float MaxStepReach = 0.36f;

    private const float TiltFadeStartDeg = 35f;
    private const float TiltFadeEndDeg = 60f;

    public static void Apply(
        FellaBalanceState state,
        in BalanceRig rig,
        Ragdoll ragdoll,
        Physiology physiology,
        Actor actor,
        in Box3DSoaView view,
        in Box3DSoaFacts facts,
        (float X, float Y, float Z) gravity,
        ulong firstStableId,
        TouchParameters touchParams,
        bool liveRestrained,
        bool frozen,
        bool isGrabbed,
        Span<float> strengths,
        Span<Quat> targets)
    {
        if (liveRestrained || frozen || isGrabbed || physiology.Dead)
        {
            state.Reset();
            return;
        }

        double consciousness = physiology.Consciousness;
        double will = actor.Drive.Will;
        if (consciousness <= touchParams.UnconsciousConsciousnessThreshold ||
            will <= touchParams.MinBalanceWill)
        {
            state.Reset();
            return;
        }

        if (ragdoll.IsSevered(rig.SpineJoint) ||
            ragdoll.IsSevered(rig.HipLJoint) || ragdoll.IsSevered(rig.HipRJoint) ||
            ragdoll.IsSevered(rig.KneeLJoint) || ragdoll.IsSevered(rig.KneeRJoint) ||
            ragdoll.IsSevered(rig.AnkleLJoint) || ragdoll.IsSevered(rig.AnkleRJoint) ||
            physiology.IsPartSevered(rig.FootLPart) || physiology.IsPartSevered(rig.FootRPart))
        {
            state.Reset();
            return;
        }

        double minCeiling = Math.Min(
            Math.Min(physiology.MotorCeiling(rig.HipLJoint), physiology.MotorCeiling(rig.HipRJoint)),
            Math.Min(
                Math.Min(physiology.MotorCeiling(rig.KneeLJoint), physiology.MotorCeiling(rig.KneeRJoint)),
                Math.Min(physiology.MotorCeiling(rig.AnkleLJoint), physiology.MotorCeiling(rig.AnkleRJoint))));
        double rawLegFactor = Math.Clamp(minCeiling / consciousness, 0.0, 1.0);
        if (rawLegFactor <= 1e-6)
        {
            state.Reset();
            return;
        }

        int pelvisLane = ragdoll.BodyLane(rig.PelvisPart);
        int torsoLane = ragdoll.BodyLane(rig.TorsoPart);
        int footLLane = ragdoll.BodyLane(rig.FootLPart);
        int footRLane = ragdoll.BodyLane(rig.FootRPart);

        float pelvisY = view.PositionY[pelvisLane];
        float pelvisVy = view.VelocityY[pelvisLane];
        float footLY = view.PositionY[footLLane];
        float footRY = view.PositionY[footRLane];

        DetectFootSupport(
            in rig,
            in view,
            in facts,
            firstStableId,
            footLLane,
            footRLane,
            pelvisY,
            footLY,
            footRY,
            out bool touchL,
            out bool touchR,
            out float contactSupportY);

        if (touchL || touchR)
        {
            state.GroundedTicksRemaining = GroundHysteresisTicks;
            state.SupportY = contactSupportY;
        }
        else if (state.GroundedTicksRemaining > 0)
        {
            state.GroundedTicksRemaining--;
        }

        if (pelvisVy > MaxGroundedPelvisVy ||
            (state.GroundedTicksRemaining > 0 && pelvisY - state.SupportY > MaxGroundedPelvisSpanY))
        {
            state.GroundedTicksRemaining = 0;
        }

        if (state.GroundedTicksRemaining <= 0)
        {
            state.Reset();
            return;
        }

        var pelvisQ = new Quat(view.RotationX[pelvisLane], view.RotationY[pelvisLane], view.RotationZ[pelvisLane], view.RotationW[pelvisLane]);
        var torsoQ = new Quat(view.RotationX[torsoLane], view.RotationY[torsoLane], view.RotationZ[torsoLane], view.RotationW[torsoLane]);

        pelvisQ.Rotate(0f, 1f, 0f, out _, out float pUpY, out _);
        torsoQ.Rotate(0f, 1f, 0f, out _, out float tUpY, out _);

        float minUpY = Math.Clamp(MathF.Min(pUpY, tUpY), -1f, 1f);
        float tiltDeg = MathF.Acos(minUpY) * (180f / MathF.PI);
        float tiltFade = Math.Clamp((TiltFadeEndDeg - tiltDeg) / (TiltFadeEndDeg - TiltFadeStartDeg), 0f, 1f);
        float scale = (float)(consciousness * will * rawLegFactor) * tiltFade;
        if (scale <= 1e-6f)
        {
            state.SwingLeg = -1;
            state.StepTimer = 0;
            return;
        }

        if (!ComputeWholeBodyCom(
                in rig,
                ragdoll,
                physiology,
                in view,
                out float comX,
                out float comY,
                out float comZ,
                out float comVx,
                out float comVz))
        {
            state.Reset();
            return;
        }

        float gravMag = MathF.Max(MathF.Abs(gravity.Y), 0.1f);
        float comHeight = Math.Clamp(comY - state.SupportY, 0.35f, 1.35f);
        float omega = MathF.Sqrt(gravMag / comHeight);
        float cpX = comX + comVx / omega;
        float cpZ = comZ + comVz / omega;

        // Horizontal heading basis from Pelvis forward (+Z) -> (fwdX, fwdZ), left (+X) -> (leftX, leftZ).
        pelvisQ.Rotate(0f, 0f, 1f, out float pFwdX, out _, out float pFwdZ);
        float fwdLen = MathF.Sqrt(pFwdX * pFwdX + pFwdZ * pFwdZ);
        float fwdX = fwdLen > 1e-4f ? pFwdX / fwdLen : 0f;
        float fwdZ = fwdLen > 1e-4f ? pFwdZ / fwdLen : 1f;
        float leftX = fwdZ;
        float leftZ = -fwdX;

        float footLX = view.PositionX[footLLane], footLZ = view.PositionZ[footLLane];
        float footRX = view.PositionX[footRLane], footRZ = view.PositionZ[footRLane];

        bool useL = state.SwingLeg == 1 || (state.SwingLeg < 0 && (touchL || !touchR || footLY <= state.SupportY + 0.08f));
        bool useR = state.SwingLeg == 0 || (state.SwingLeg < 0 && (touchR || !touchL || footRY <= state.SupportY + 0.08f));

        float supCenterX, supCenterZ, minL, maxL, minF, maxF;
        if (useL && useR)
        {
            supCenterX = 0.5f * (footLX + footRX);
            supCenterZ = 0.5f * (footLZ + footRZ);
            float lL = footLX * leftX + footLZ * leftZ;
            float fL = footLX * fwdX + footLZ * fwdZ;
            float lR = footRX * leftX + footRZ * leftZ;
            float fR = footRX * fwdX + footRZ * fwdZ;
            float supCenterL = supCenterX * leftX + supCenterZ * leftZ;
            float supCenterF = supCenterX * fwdX + supCenterZ * fwdZ;
            minL = MathF.Min(MathF.Min(lL, lR) - 0.05f, supCenterL - SupportMarginX);
            maxL = MathF.Max(MathF.Max(lL, lR) + 0.05f, supCenterL + SupportMarginX);
            minF = MathF.Min(MathF.Min(fL, fR) - 0.13f, supCenterF - SupportMarginZ);
            maxF = MathF.Max(MathF.Max(fL, fR) + 0.13f, supCenterF + SupportMarginZ);
        }
        else if (useL)
        {
            supCenterX = footLX;
            supCenterZ = footLZ;
            float supCenterL = supCenterX * leftX + supCenterZ * leftZ;
            float supCenterF = supCenterX * fwdX + supCenterZ * fwdZ;
            minL = supCenterL - SupportMarginX;
            maxL = supCenterL + SupportMarginX;
            minF = supCenterF - SupportMarginZ;
            maxF = supCenterF + SupportMarginZ;
        }
        else
        {
            supCenterX = footRX;
            supCenterZ = footRZ;
            float supCenterL = supCenterX * leftX + supCenterZ * leftZ;
            float supCenterF = supCenterX * fwdX + supCenterZ * fwdZ;
            minL = supCenterL - SupportMarginX;
            maxL = supCenterL + SupportMarginX;
            minF = supCenterF - SupportMarginZ;
            maxF = supCenterF + SupportMarginZ;
        }

        if (state.CooldownTicks > 0) state.CooldownTicks--;

        float cpL = cpX * leftX + cpZ * leftZ;
        float cpF = cpX * fwdX + cpZ * fwdZ;
        bool cpOutside = cpL < minL || cpL > maxL || cpF < minF || cpF > maxF;

        if (state.SwingLeg < 0 && state.CooldownTicks == 0)
        {
            if (cpOutside)
            {
                state.SwingLeg = ChooseSwingLeg(
                    in view,
                    footLLane,
                    footRLane,
                    touchL,
                    touchR,
                    footLX,
                    footLZ,
                    footRX,
                    footRZ,
                    comX,
                    comZ,
                    cpX,
                    cpZ,
                    supCenterX,
                    supCenterZ,
                    leftX,
                    leftZ,
                    fwdX,
                    fwdZ);
                state.StepTimer = 0;
                UpdateStepTarget(state, state.SwingLeg, cpX, cpZ, comX, comZ, leftX, leftZ);
            }
            else if (comVx * comVx + comVz * comVz < RecenterMaxSpeedSq)
            {
                // Once horizontal momentum has settled, close a wide recovery split back to hip-width stance.
                float fdx = footLX - footRX;
                float fdz = footLZ - footRZ;
                if (fdx * fdx + fdz * fdz > MaxFootSpreadXZ * MaxFootSpreadXZ)
                {
                    // Step the trailing foot forward to meet between COM and the leading stance foot.
                    float fL = footLX * fwdX + footLZ * fwdZ;
                    float fR = footRX * fwdX + footRZ * fwdZ;
                    int chosen = fL <= fR ? 0 : 1;
                    float stanceX = chosen == 0 ? footRX : footLX;
                    float stanceZ = chosen == 0 ? footRZ : footLZ;
                    float stanceL = stanceX * leftX + stanceZ * leftZ;
                    float stanceF = chosen == 0 ? fR : fL;
                    float comF = comX * fwdX + comZ * fwdZ;
                    float targetL = stanceL + (chosen == 0 ? 0.18f : -0.18f);
                    float targetF = 0.5f * (comF + stanceF);
                    state.SwingLeg = chosen;
                    state.StepTimer = 0;
                    state.StepTargetX = leftX * targetL + fwdX * targetF;
                    state.StepTargetZ = leftZ * targetL + fwdZ * targetF;
                }
            }
        }

        if (state.SwingLeg >= 0)
        {
            state.StepTimer++;
            float u = Math.Clamp((float)state.StepTimer / StepDurationTicks, 0f, 1f);
            bool swingTouching = state.SwingLeg == 0 ? touchL : touchR;
            if ((state.StepTimer >= 24 && swingTouching) || state.StepTimer >= StepDurationTicks)
            {
                state.SwingLeg = -1;
                state.StepTimer = 0;
                state.CooldownTicks = StepCooldownTicks;
            }
            else if (u < 0.35f && cpOutside)
            {
                UpdateStepTarget(state, state.SwingLeg, cpX, cpZ, comX, comZ, leftX, leftZ);
            }
        }

        // Plan leg joint targets before Ragdoll.Drive.
        float cpErrF = cpF - (supCenterX * fwdX + supCenterZ * fwdZ);
        if (state.SwingLeg == 0)
        {
            float u = Math.Clamp((float)state.StepTimer / StepDurationTicks, 0f, 1f);
            PlanSwingLeg(
                in rig,
                in view,
                pelvisLane,
                pelvisQ,
                footLLane,
                rig.HipLJoint,
                rig.KneeLJoint,
                rig.AnkleLJoint,
                rig.HipLOffset,
                state.StepTargetX,
                state.StepTargetZ,
                u,
                scale,
                physiology,
                strengths,
                targets);
            PlanStanceLeg(
                in rig,
                in view,
                pelvisQ,
                ragdoll.BodyLane(rig.ShinRPart),
                rig.HipRJoint,
                rig.KneeRJoint,
                rig.AnkleRJoint,
                cpErrF,
                physiology,
                strengths,
                targets);
        }
        else if (state.SwingLeg == 1)
        {
            float u = Math.Clamp((float)state.StepTimer / StepDurationTicks, 0f, 1f);
            PlanSwingLeg(
                in rig,
                in view,
                pelvisLane,
                pelvisQ,
                footRLane,
                rig.HipRJoint,
                rig.KneeRJoint,
                rig.AnkleRJoint,
                rig.HipROffset,
                state.StepTargetX,
                state.StepTargetZ,
                u,
                scale,
                physiology,
                strengths,
                targets);
            PlanStanceLeg(
                in rig,
                in view,
                pelvisQ,
                ragdoll.BodyLane(rig.ShinLPart),
                rig.HipLJoint,
                rig.KneeLJoint,
                rig.AnkleLJoint,
                cpErrF,
                physiology,
                strengths,
                targets);
        }
        else
        {
            PlanStanceLeg(
                in rig,
                in view,
                pelvisQ,
                ragdoll.BodyLane(rig.ShinLPart),
                rig.HipLJoint,
                rig.KneeLJoint,
                rig.AnkleLJoint,
                cpErrF,
                physiology,
                strengths,
                targets);
            PlanStanceLeg(
                in rig,
                in view,
                pelvisQ,
                ragdoll.BodyLane(rig.ShinRPart),
                rig.HipRJoint,
                rig.KneeRJoint,
                rig.AnkleRJoint,
                cpErrF,
                physiology,
                strengths,
                targets);
        }

        // Grounded-only support-relative vertical force split across trunk (0.25 Pelvis, 0.75 Torso) to avoid Spine shear.
        float targetPelvisY = state.SupportY + StandPelvisOffsetY;
        float rawUp = PelvisVerticalKp * (targetPelvisY - pelvisY) - PelvisVerticalKd * pelvisVy;
        if (rawUp > 0f)
        {
            float upForce = MathF.Min(rawUp * scale, PelvisVerticalMaxUpForce * scale);
            view.ForceY[pelvisLane] += upForce * 0.25f;
            view.ForceY[torsoLane] += upForce * 0.75f;
        }

        // Grounded-only COM-over-support-polygon centering force (double support only so it never fights an active step).
        if (state.SwingLeg < 0)
        {
            float centerFx = Math.Clamp((CenterKp * (supCenterX - comX) - CenterKd * comVx) * scale, -CenterMaxForce * scale, CenterMaxForce * scale);
            float centerFz = Math.Clamp((CenterKp * (supCenterZ - comZ) - CenterKd * comVz) * scale, -CenterMaxForce * scale, CenterMaxForce * scale);
            view.ForceX[pelvisLane] += centerFx * 0.25f;
            view.ForceZ[pelvisLane] += centerFz * 0.25f;
            view.ForceX[torsoLane] += centerFx * 0.75f;
            view.ForceZ[torsoLane] += centerFz * 0.75f;
        }

        // Grounded-only Pelvis and Torso upright alignment torques.
        ApplyUprightAlignmentTorque(view, pelvisLane, pelvisQ, PelvisUprightKp, PelvisUprightKd, PelvisUprightMaxTorque, scale);
        ApplyUprightAlignmentTorque(view, torsoLane, torsoQ, TorsoUprightKp, TorsoUprightKd, TorsoUprightMaxTorque, scale);
    }

    private static void DetectFootSupport(
        in BalanceRig rig,
        in Box3DSoaView view,
        in Box3DSoaFacts facts,
        ulong firstStableId,
        int footLLane,
        int footRLane,
        float pelvisY,
        float footLY,
        float footRY,
        out bool touchL,
        out bool touchR,
        out float supportY)
    {
        touchL = false;
        touchR = false;
        supportY = float.PositiveInfinity;

        ulong selfEnd = firstStableId + (ulong)rig.PartCount;
        ulong footLStable = firstStableId + (ulong)rig.FootLPart;
        ulong footRStable = firstStableId + (ulong)rig.FootRPart;
        float footHalfYL = view.Size1[footLLane];
        float footHalfYR = view.Size1[footRLane];

        var touching = facts.Touching;
        for (int i = 0; i < touching.Length; i++)
        {
            ref readonly var t = ref touching[i];
            int otherLane;
            ulong otherStable;
            bool isL;

            if (t.LaneA == footLLane && t.StableIdA == footLStable)
            {
                isL = true;
                otherLane = t.LaneB;
                otherStable = t.StableIdB;
            }
            else if (t.LaneB == footLLane && t.StableIdB == footLStable)
            {
                isL = true;
                otherLane = t.LaneA;
                otherStable = t.StableIdA;
            }
            else if (t.LaneA == footRLane && t.StableIdA == footRStable)
            {
                isL = false;
                otherLane = t.LaneB;
                otherStable = t.StableIdB;
            }
            else if (t.LaneB == footRLane && t.StableIdB == footRStable)
            {
                isL = false;
                otherLane = t.LaneA;
                otherStable = t.StableIdA;
            }
            else
            {
                continue;
            }

            if (otherStable >= firstStableId && otherStable < selfEnd) continue;
            if ((uint)otherLane >= (uint)view.Count) continue;

            var otherKind = (Box3DSoaKind)view.Kind[otherLane];
            if (otherKind == Box3DSoaKind.Removed || otherKind == Box3DSoaKind.Anchor) continue;

            float footY = isL ? footLY : footRY;
            float otherY = view.PositionY[otherLane];
            if (otherKind != Box3DSoaKind.StaticBox && otherY > footY + 0.02f) continue;
            if (pelvisY - footY < MinPelvisFootSpanY) continue;

            float footHalfY = isL ? footHalfYL : footHalfYR;
            float candSupportY;
            if (otherKind == Box3DSoaKind.StaticBox || otherKind == Box3DSoaKind.Box)
            {
                float boxTop = otherY + view.Size1[otherLane];
                candSupportY = boxTop <= footY + 0.02f ? boxTop : footY - footHalfY;
            }
            else
            {
                candSupportY = footY - footHalfY;
            }

            if (isL) touchL = true;
            else touchR = true;
            if (candSupportY < supportY) supportY = candSupportY;
        }
    }

    private static bool ComputeWholeBodyCom(
        in BalanceRig rig,
        Ragdoll ragdoll,
        Physiology physiology,
        in Box3DSoaView view,
        out float comX,
        out float comY,
        out float comZ,
        out float comVx,
        out float comVz)
    {
        int partCount = rig.PartCount;
        Span<bool> attached = stackalloc bool[partCount];
        attached[0] = !physiology.IsPartSevered(0);
        for (int p = 1; p < partCount; p++)
        {
            int pj = rig.ParentJoint(p);
            int parentPart = rig.ParentPart(p);
            attached[p] = !physiology.IsPartSevered(p) &&
                          (pj < 0 || (!ragdoll.IsSevered(pj) && (parentPart < 0 || attached[parentPart])));
        }

        float totalMass = 0f;
        comX = 0f;
        comY = 0f;
        comZ = 0f;
        comVx = 0f;
        comVz = 0f;
        for (int p = 0; p < partCount; p++)
        {
            if (!attached[p]) continue;
            int lane = ragdoll.BodyLane(p);
            float m = view.Mass[lane];
            if (m <= 0f) continue;
            totalMass += m;
            comX += m * view.PositionX[lane];
            comY += m * view.PositionY[lane];
            comZ += m * view.PositionZ[lane];
            comVx += m * view.VelocityX[lane];
            comVz += m * view.VelocityZ[lane];
        }

        if (totalMass <= 1e-5f) return false;
        float inv = 1f / totalMass;
        comX *= inv;
        comY *= inv;
        comZ *= inv;
        comVx *= inv;
        comVz *= inv;
        return true;
    }

    private static int ChooseSwingLeg(
        in Box3DSoaView view,
        int footLLane,
        int footRLane,
        bool touchL,
        bool touchR,
        float footLX,
        float footLZ,
        float footRX,
        float footRZ,
        float comX,
        float comZ,
        float cpX,
        float cpZ,
        float supCenterX,
        float supCenterZ,
        float leftX,
        float leftZ,
        float fwdX,
        float fwdZ)
    {
        if (!touchL && touchR) return 0;
        if (!touchR && touchL) return 1;

        float supCenterL = supCenterX * leftX + supCenterZ * leftZ;
        float supCenterF = supCenterX * fwdX + supCenterZ * fwdZ;
        float relL = (cpX * leftX + cpZ * leftZ) - supCenterL;
        float relF = (cpX * fwdX + cpZ * fwdZ) - supCenterF;

        if (MathF.Abs(relL) > MathF.Abs(relF) + 0.03f)
            return relL >= 0f ? 0 : 1;

        float impL = view.ContactImpulse[footLLane];
        float impR = view.ContactImpulse[footRLane];
        if (impL < impR * 0.65f) return 0;
        if (impR < impL * 0.65f) return 1;

        float dirX = cpX - comX;
        float dirZ = cpZ - comZ;
        float projL = (footLX - footRX) * dirX + (footLZ - footRZ) * dirZ;
        if (projL < -1e-4f) return 0;
        if (projL > 1e-4f) return 1;
        return impL <= impR ? 0 : 1;
    }

    private static void UpdateStepTarget(
        FellaBalanceState state,
        int swingLeg,
        float cpX,
        float cpZ,
        float comX,
        float comZ,
        float leftX,
        float leftZ)
    {
        float sideOffset = swingLeg == 0 ? 0.09f : -0.09f;
        float dxCp = cpX - comX;
        float dzCp = cpZ - comZ;
        float cpDist = MathF.Sqrt(dxCp * dxCp + dzCp * dzCp);
        float leadX = cpDist > 1e-3f ? 0.12f * (dxCp / cpDist) : 0f;
        float leadZ = cpDist > 1e-3f ? 0.12f * (dzCp / cpDist) : 0f;

        float rawTx = cpX + leadX + leftX * sideOffset;
        float rawTz = cpZ + leadZ + leftZ * sideOffset;
        float dx = rawTx - comX;
        float dz = rawTz - comZ;
        float d2 = dx * dx + dz * dz;
        if (d2 > MaxStepReach * MaxStepReach)
        {
            float s = MaxStepReach / MathF.Sqrt(d2);
            dx *= s;
            dz *= s;
        }
        state.StepTargetX = comX + dx;
        state.StepTargetZ = comZ + dz;
    }

    private static void PlanSwingLeg(
        in BalanceRig rig,
        in Box3DSoaView view,
        int pelvisLane,
        in Quat pelvisQ,
        int swingFootLane,
        int hipJoint,
        int kneeJoint,
        int ankleJoint,
        in (float X, float Y, float Z) hipOffset,
        float stepTargetX,
        float stepTargetZ,
        float u,
        float scale,
        Physiology physiology,
        Span<float> strengths,
        Span<Quat> targets)
    {
        pelvisQ.Rotate(hipOffset.X, hipOffset.Y, hipOffset.Z, out float hox, out _, out float hoz);
        float hipWorldX = view.PositionX[pelvisLane] + hox;
        float hipWorldZ = view.PositionZ[pelvisLane] + hoz;

        pelvisQ.Conjugate().Rotate(stepTargetX - hipWorldX, -0.92f, stepTargetZ - hipWorldZ, out float lx, out float ly, out float lz);
        float liftEnv = u < 0.75f ? MathF.Sin(MathF.PI * (u / 0.75f)) : 0f;
        float kneeFlex = Math.Clamp(0.60f * liftEnv, 0f, 2.4f);

        float negLy = MathF.Max(-ly, 0.25f);
        float hipSwingAssist = lz > 0f ? -0.30f * kneeFlex : 0f;
        float hipPitchX = Math.Clamp(-MathF.Atan2(lz, negLy) + hipSwingAssist, -0.80f, 0.50f);
        float hipRollZ = Math.Clamp(MathF.Atan2(lx, negLy), -0.45f, 0.45f);
        var hipCreation = Quat.FromAxisAngle(0f, 0f, 1f, hipRollZ) * Quat.FromAxisAngle(1f, 0f, 0f, hipPitchX);

        targets[hipJoint] = rig.HipFrameInv * hipCreation * rig.HipFrame;
        targets[kneeJoint] = Quat.FromAxisAngle(0f, 0f, 1f, kneeFlex);
        targets[ankleJoint] = Quat.FromAxisAngle(0f, 0f, 1f, Math.Clamp(-0.20f * liftEnv, -0.6f, 0.6f));

        EnsureJointStrength(physiology, strengths, hipJoint, 0.90f);
        EnsureJointStrength(physiology, strengths, kneeJoint, 0.90f);
        EnsureJointStrength(physiology, strengths, ankleJoint, 0.85f);

        // Bounded swing-foot placement force during early swing to clear floor friction (0.8).
        if (u < 0.55f)
        {
            float clearanceEnv = MathF.Sin(MathF.PI * (u / 0.55f));
            view.ForceY[swingFootLane] += 75f * clearanceEnv * scale;

            float fdx = stepTargetX - view.PositionX[swingFootLane];
            float fdz = stepTargetZ - view.PositionZ[swingFootLane];
            float fvx = view.VelocityX[swingFootLane];
            float fvz = view.VelocityZ[swingFootLane];
            float cap = 75f * scale;
            view.ForceX[swingFootLane] += Math.Clamp((350f * fdx - 20f * fvx) * scale, -cap, cap);
            view.ForceZ[swingFootLane] += Math.Clamp((350f * fdz - 20f * fvz) * scale, -cap, cap);
        }
    }

    private static void PlanStanceLeg(
        in BalanceRig rig,
        in Box3DSoaView view,
        in Quat pelvisQ,
        int shinLane,
        int hipJoint,
        int kneeJoint,
        int ankleJoint,
        float cpErrF,
        Physiology physiology,
        Span<float> strengths,
        Span<Quat> targets)
    {
        // Keep stance leg aligned with world vertical so a split/trailing stance leg doesn't torque Pelvis.
        pelvisQ.Conjugate().Rotate(0f, -1f, 0f, out float dlx, out float dly, out float dlz);
        float negDly = MathF.Max(-dly, 0.25f);
        float hipPitchX = Math.Clamp(-MathF.Atan2(dlz, negDly), -0.5f, 0.5f);
        float hipRollZ = Math.Clamp(MathF.Atan2(dlx, negDly), -0.45f, 0.45f);
        var hipCreation = Quat.FromAxisAngle(0f, 0f, 1f, hipRollZ) * Quat.FromAxisAngle(1f, 0f, 0f, hipPitchX);
        targets[hipJoint] = rig.HipFrameInv * hipCreation * rig.HipFrame;
        targets[kneeJoint] = Quat.Identity;

        // Keep stance foot flat on the support plane + deadzoned ankle pitch opposing large capture error.
        var shinQ = new Quat(view.RotationX[shinLane], view.RotationY[shinLane], view.RotationZ[shinLane], view.RotationW[shinLane]);
        shinQ.Conjugate().Rotate(0f, 1f, 0f, out _, out float uShinY, out float uShinZ);
        float levelAnkle = MathF.Atan2(uShinZ, MathF.Max(uShinY, 0.2f));
        float excessCp = MathF.Abs(cpErrF) > 0.05f ? cpErrF - MathF.CopySign(0.05f, cpErrF) : 0f;
        float cpFeedback = Math.Clamp(1.0f * excessCp, -0.18f, 0.18f);
        float ankleAngle = Math.Clamp(levelAnkle + cpFeedback, -0.58f, 0.58f);
        targets[ankleJoint] = Quat.FromAxisAngle(0f, 0f, 1f, ankleAngle);

        EnsureJointStrength(physiology, strengths, hipJoint, 0.85f);
        EnsureJointStrength(physiology, strengths, kneeJoint, 0.85f);
        EnsureJointStrength(physiology, strengths, ankleJoint, 0.85f);
    }

    private static void EnsureJointStrength(Physiology physiology, Span<float> strengths, int joint, float minFraction)
    {
        float ceiling = (float)physiology.MotorCeiling(joint);
        float desired = ceiling * minFraction;
        if (strengths[joint] < desired) strengths[joint] = desired;
        if (strengths[joint] > ceiling) strengths[joint] = ceiling;
    }

    private static void ApplyUprightAlignmentTorque(
        in Box3DSoaView view,
        int lane,
        in Quat q,
        float kp,
        float kd,
        float maxTorque,
        float scale)
    {
        q.Rotate(0f, 1f, 0f, out float upX, out _, out float upZ);
        float tx = (kp * -upZ - kd * view.AngularVelocityX[lane]) * scale;
        float ty = (-kd * 0.20f * view.AngularVelocityY[lane]) * scale;
        float tz = (kp * upX - kd * view.AngularVelocityZ[lane]) * scale;

        float mag2 = tx * tx + ty * ty + tz * tz;
        float cap = maxTorque * scale;
        if (mag2 > cap * cap && mag2 > 1e-12f)
        {
            float s = cap / MathF.Sqrt(mag2);
            tx *= s;
            ty *= s;
            tz *= s;
        }
        view.TorqueX[lane] += tx;
        view.TorqueY[lane] += ty;
        view.TorqueZ[lane] += tz;
    }
}
