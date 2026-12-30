using System;
using BadDay.Core;
using Lodur;
using Lodur.Body.Ymir;
using Ymir.Box3D;

namespace BadDay.Ymir;

/// <summary>Phase of the pure-BDS balance and physical self-righting controller.</summary>
internal enum BalanceMode : byte
{
    Standing = 0,
    SettleWait = 1,
    RollTuck = 2,
    PushUp = 3,
    Untuck = 4,
}

/// <summary>Per-Fella derived grounded balance, capture-point stepping, and self-righting state.</summary>
internal sealed class FellaBalanceState
{
    public int GroundedTicksRemaining;
    public float SupportY;
    public int SwingLeg;
    public int StepTimer;
    public float StepTargetX;
    public float StepTargetZ;
    public int CooldownTicks;
    public BalanceMode Mode;
    public int PhaseTicks;
    public float RestSupportY;
    public float RollSign;
    public float NextRollSign;
    public float RiseBlend;
    public float TuckScale;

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
        Mode = BalanceMode.Standing;
        PhaseTicks = 0;
        RestSupportY = 0f;
        RollSign = 1f;
        NextRollSign = 1f;
        RiseBlend = 0f;
        TuckScale = 0f;
    }
}

/// <summary>Cached humanoid part/joint ordinals and joint-frame transforms for zero-alloc balance evaluation.</summary>
internal readonly struct BalanceRig
{
    public readonly int PartCount;
    public readonly int PelvisPart;
    public readonly int TorsoPart;
    public readonly int ThighLPart;
    public readonly int ThighRPart;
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
        ThighLPart = plan.PartIndex("Thigh", Side.Left);
        ThighRPart = plan.PartIndex("Thigh", Side.Right);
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
/// Pure-BDS grounded capture-point balance, reactive stepping, and physical self-righting layer.
/// Self-contained so deleting this file cleanly yields authority to a future Ymir-native RL policy.
/// </summary>
internal static class GroundedBalance
{
    private const int GroundHysteresisTicks = 12;
    private const int StepDurationTicks = 26;
    private const int StepCooldownTicks = 6;
    private const float MaxFootSpreadXZ = 0.22f;
    private const float RecenterMaxSpeedSq = 0.16f * 0.16f;

    private const float MinPelvisFootSpanY = 0.40f;
    private const float MaxGroundedPelvisVy = 2.0f;
    private const float MaxGroundedPelvisSpanY = 1.30f;

    private const float StandPelvisOffsetY = 1.03f;
    private const float PelvisVerticalKp = 1600f;
    private const float PelvisVerticalKd = 140f;
    private const float PelvisVerticalMaxUpForce = 600f;

    private const float CenterKp = 520f;
    private const float CenterKd = 110f;
    private const float CenterMaxForce = 260f;

    private const float PelvisUprightKp = 185f;
    private const float PelvisUprightKd = 3.6f;
    private const float PelvisUprightMaxTorque = 210f;

    private const float TorsoUprightKp = 440f;
    private const float TorsoUprightKd = 15f;
    private const float TorsoUprightMaxTorque = 300f;

    private const float SupportMarginX = 0.11f;
    private const float SupportMarginZ = 0.14f;
    private const float MaxStepReach = 0.52f;

    private const float TiltFadeStartDeg = 45f;
    private const float TiltFadeEndDeg = 72f;

    // Physical self-righting get-up constants (120 Hz).
    private const float AuthorityRampStart = 0.20f;
    private const float MinGetUpScale = 0.30f;
    private const float AuthorityRampEnd = MinGetUpScale;
    private const float MinAuthorityFloor = 0.75f;
    private const float GetUpMaxStartPelvisY = 0.72f;
    private const float GetUpMaxStartSpeedSq = 0.85f * 0.85f;
    private const int GetUpSettleTicks = 90;
    private const int GetUpAirborneGraceTicks = 36;
    private const int GetUpRollTuckTicks = 60;
    private const int MaxRollTuckTicks = 150;
    private const int GetUpUntuckTicks = 75;
    private const int GetUpPushUpTicks = 120;
    private const int MaxPushUpTicks = 480;
    private const float RollTuckPelvisOffsetY = 0.52f;
    private const float RollTuckMaxUpForce = 600f;
    private const float RollTuckMaxRiseVy = 0.70f;
    private const float RollTuckHipPitchX = -0.90f;
    private const float RollTuckKneeFlex = 1.65f;
    private const float RollTuckAnklePitch = -0.50f;
    private const float PushUpMaxUpForce = 1050f;
    private const float PushUpMaxRiseVy = 1.05f;
    private const float PushUpVelDampKd = 420f;
    private const float PushUpVelDampMaxForce = 520f;
    private const float PushUpCenterKd = 165f;
    private const float GetUpDonePelvisY = 0.90f;
    private const float GetUpDoneTiltDeg = 25f;
    private const float RollTuckDoneTiltDeg = 65f;
    private const float GetUpPelvisUprightKp = 185f;
    private const float GetUpPelvisUprightKd = 3.6f;
    private const float GetUpPelvisUprightMaxTorque = 180f;
    private const float GetUpTorsoUprightKp = 440f;
    private const float GetUpTorsoUprightKd = 15f;
    private const float GetUpTorsoUprightMaxTorque = 260f;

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
        bool worldAnchored,
        Span<float> strengths,
        Span<Quat> targets)
    {
        if (liveRestrained || frozen || isGrabbed || worldAnchored || physiology.Dead ||
            physiology.Consciousness <= touchParams.UnconsciousConsciousnessThreshold)
        {
            state.Reset();
            return;
        }

        double consciousness = physiology.Consciousness;
        double will = actor.Drive.Will;
        bool hasSeveredSupport =
            ragdoll.IsSevered(rig.SpineJoint) ||
            ragdoll.IsSevered(rig.HipLJoint) || ragdoll.IsSevered(rig.HipRJoint) ||
            ragdoll.IsSevered(rig.KneeLJoint) || ragdoll.IsSevered(rig.KneeRJoint) ||
            ragdoll.IsSevered(rig.AnkleLJoint) || ragdoll.IsSevered(rig.AnkleRJoint) ||
            physiology.IsPartSevered(rig.FootLPart) || physiology.IsPartSevered(rig.FootRPart);

        double minCeiling = Math.Min(
            Math.Min(physiology.MotorCeiling(rig.HipLJoint), physiology.MotorCeiling(rig.HipRJoint)),
            Math.Min(
                Math.Min(physiology.MotorCeiling(rig.KneeLJoint), physiology.MotorCeiling(rig.KneeRJoint)),
                Math.Min(physiology.MotorCeiling(rig.AnkleLJoint), physiology.MotorCeiling(rig.AnkleRJoint))));
        double rawLegFactor = Math.Clamp(minCeiling / consciousness, 0.0, 1.0);
        double rawScale = consciousness * will * rawLegFactor;

        string goalId = actor.GoalIndex >= 0 && actor.GoalIndex < actor.Brain.Goals.Count
            ? actor.Brain.Goals[actor.GoalIndex].Id
            : string.Empty;
        bool isThrashing = string.Equals(goalId, OfficeBrain.ThrashId, StringComparison.Ordinal) ||
                           string.Equals(goalId, OfficeBrain.PainThrashId, StringComparison.Ordinal) ||
                           string.Equals(goalId, "air-thrash", StringComparison.Ordinal);

        if (will <= touchParams.MinBalanceWill || hasSeveredSupport || rawScale <= 1e-6 || isThrashing)
        {
            if (state.Mode == BalanceMode.Untuck)
            {
                ApplyUntuck(state, in rig, ragdoll, physiology, in view, strengths, targets);
                return;
            }
            if (ShouldEnterUntuck(state))
            {
                EnterUntuck(state);
                ApplyUntuck(state, in rig, ragdoll, physiology, in view, strengths, targets);
                return;
            }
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

        DetectSupport(
            in rig,
            ragdoll,
            in view,
            in facts,
            firstStableId,
            pelvisY,
            footLLane,
            footRLane,
            footLY,
            footRY,
            out bool touchL,
            out bool touchR,
            out float footSupportY,
            out bool bodySupport,
            out float bodySupportY);

        if (state.Mode != BalanceMode.Standing)
        {
            if (state.Mode == BalanceMode.Untuck)
            {
                ApplyUntuck(state, in rig, ragdoll, physiology, in view, strengths, targets);
                return;
            }
            if (rawScale < MinGetUpScale)
            {
                if (ShouldEnterUntuck(state))
                {
                    EnterUntuck(state);
                    ApplyUntuck(state, in rig, ragdoll, physiology, in view, strengths, targets);
                    return;
                }
                state.Reset();
                return;
            }
            ApplyGetUp(
                state,
                in rig,
                ragdoll,
                physiology,
                in view,
                MathF.Max(MathF.Abs(gravity.Y), 0.1f),
                pelvisLane,
                torsoLane,
                footLLane,
                footRLane,
                pelvisY,
                pelvisVy,
                touchL,
                touchR,
                footSupportY,
                bodySupport,
                bodySupportY,
                rawScale,
                strengths,
                targets);
            return;
        }

        if (touchL || touchR)
        {
            state.GroundedTicksRemaining = GroundHysteresisTicks;
            state.SupportY = footSupportY;
        }
        else if (state.GroundedTicksRemaining > 0)
        {
            state.GroundedTicksRemaining--;
            float minFootY = MathF.Min(footLY, footRY);
            if (minFootY < state.SupportY - 0.01f || (state.SwingLeg < 0 && pelvisVy < -0.50f))
            {
                state.GroundedTicksRemaining = 0;
            }
        }

        if (pelvisVy > MaxGroundedPelvisVy ||
            (state.GroundedTicksRemaining > 0 && pelvisY - state.SupportY > MaxGroundedPelvisSpanY))
        {
            state.GroundedTicksRemaining = 0;
        }

        var pelvisQ = new Quat(view.RotationX[pelvisLane], view.RotationY[pelvisLane], view.RotationZ[pelvisLane], view.RotationW[pelvisLane]);
        var torsoQ = new Quat(view.RotationX[torsoLane], view.RotationY[torsoLane], view.RotationZ[torsoLane], view.RotationW[torsoLane]);

        pelvisQ.Rotate(0f, 1f, 0f, out _, out float pUpY, out _);
        torsoQ.Rotate(0f, 1f, 0f, out _, out float tUpY, out _);

        float pTiltDeg = MathF.Acos(Math.Clamp(pUpY, -1f, 1f)) * (180f / MathF.PI);
        float tTiltDeg = MathF.Acos(Math.Clamp(tUpY, -1f, 1f)) * (180f / MathF.PI);
        float tiltDeg = MathF.Max(pTiltDeg, MathF.Max(0f, tTiltDeg - 20f));
        float tiltFade = Math.Clamp((TiltFadeEndDeg - tiltDeg) / (TiltFadeEndDeg - TiltFadeStartDeg), 0f, 1f);

        if (state.GroundedTicksRemaining <= 0 || tiltFade <= 1e-6f)
        {
            state.SwingLeg = -1;
            state.StepTimer = 0;
            state.CooldownTicks = 0;

            float pelvisVx = view.VelocityX[pelvisLane];
            float pelvisVz = view.VelocityZ[pelvisLane];
            float pelvisSpeedSq = pelvisVx * pelvisVx + pelvisVy * pelvisVy + pelvisVz * pelvisVz;
            if (bodySupport &&
                pelvisY - bodySupportY < GetUpMaxStartPelvisY &&
                pelvisSpeedSq <= GetUpMaxStartSpeedSq &&
                pelvisVy <= MaxGroundedPelvisVy &&
                rawScale >= MinGetUpScale)
            {
                state.Mode = BalanceMode.SettleWait;
                state.PhaseTicks = 0;
                state.GroundedTicksRemaining = GetUpAirborneGraceTicks;
                state.RestSupportY = bodySupportY;
                pelvisQ.Rotate(1f, 0f, 0f, out _, out float pRightY, out _);
                state.RollSign = pRightY >= 0f ? 1f : -1f;
            }
            else if (state.GroundedTicksRemaining <= 0)
            {
                state.Reset();
            }
            return;
        }

        float scale = ComputeBalanceAuthority(rawScale) * tiltFade;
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
                out float comVz,
                out _))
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
            if ((state.StepTimer >= 20 && swingTouching) || state.StepTimer >= StepDurationTicks)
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
        ApplyUprightAlignmentTorque(view, pelvisLane, pelvisQ, PelvisUprightKp, PelvisUprightKd, PelvisUprightMaxTorque, scale, state.RollSign);
        ApplyUprightAlignmentTorque(view, torsoLane, torsoQ, TorsoUprightKp, TorsoUprightKd, TorsoUprightMaxTorque, scale, state.RollSign);
    }

    private static void DetectSupport(
        in BalanceRig rig,
        Ragdoll ragdoll,
        in Box3DSoaView view,
        in Box3DSoaFacts facts,
        ulong firstStableId,
        float pelvisY,
        int footLLane,
        int footRLane,
        float footLY,
        float footRY,
        out bool touchL,
        out bool touchR,
        out float footSupportY,
        out bool bodySupport,
        out float bodySupportY)
    {
        touchL = false;
        touchR = false;
        footSupportY = float.PositiveInfinity;
        bodySupport = false;
        bodySupportY = float.PositiveInfinity;

        ulong selfEnd = firstStableId + (ulong)rig.PartCount;
        var touching = facts.Touching;
        for (int i = 0; i < touching.Length; i++)
        {
            ref readonly var t = ref touching[i];
            bool aSelf = t.StableIdA >= firstStableId && t.StableIdA < selfEnd;
            bool bSelf = t.StableIdB >= firstStableId && t.StableIdB < selfEnd;
            if (aSelf == bSelf) continue;

            int selfPart;
            int selfLane;
            int otherLane;
            if (aSelf)
            {
                selfPart = (int)(t.StableIdA - firstStableId);
                selfLane = t.LaneA;
                otherLane = t.LaneB;
            }
            else
            {
                selfPart = (int)(t.StableIdB - firstStableId);
                selfLane = t.LaneB;
                otherLane = t.LaneA;
            }

            if ((uint)otherLane >= (uint)view.Count) continue;
            var otherKind = (Box3DSoaKind)view.Kind[otherLane];
            if (otherKind == Box3DSoaKind.Removed || otherKind == Box3DSoaKind.Anchor) continue;

            bool isFootL = selfPart == rig.FootLPart;
            bool isFootR = selfPart == rig.FootRPart;
            bool isBodyPart = isFootL || isFootR ||
                              selfPart == rig.PelvisPart || selfPart == rig.TorsoPart ||
                              selfPart == rig.ThighLPart || selfPart == rig.ThighRPart ||
                              selfPart == rig.ShinLPart || selfPart == rig.ShinRPart;
            if (!isBodyPart) continue;
            if (selfLane != ragdoll.BodyLane(selfPart)) continue;

            float partY = isFootL ? footLY : (isFootR ? footRY : view.PositionY[selfLane]);
            float otherY = view.PositionY[otherLane];
            if (otherKind != Box3DSoaKind.StaticBox &&
                otherKind != Box3DSoaKind.StaticHeightField &&
                otherKind != Box3DSoaKind.StaticMesh &&
                otherY > partY + 0.02f)
            {
                continue;
            }

            float candSupportY;
            if (otherKind == Box3DSoaKind.StaticBox)
            {
                float boxTop = otherY + view.Size1[otherLane];
                if (boxTop > partY + 0.05f) continue;
                candSupportY = boxTop;
            }
            else if (otherKind == Box3DSoaKind.Box)
            {
                var q = new Quat(view.RotationX[otherLane], view.RotationY[otherLane], view.RotationZ[otherLane], view.RotationW[otherLane]);
                q.Rotate(1f, 0f, 0f, out float u0x, out float u0y, out float u0z);
                q.Rotate(0f, 1f, 0f, out float u1x, out float u1y, out float u1z);
                q.Rotate(0f, 0f, 1f, out float u2x, out float u2y, out float u2z);
                float ex = view.Size0[otherLane], ey = view.Size1[otherLane], ez = view.Size2[otherLane];
                float boxTop = otherY + MathF.Abs(u0y) * ex + MathF.Abs(u1y) * ey + MathF.Abs(u2y) * ez;
                float nx, ny, nz, en;
                float a0 = MathF.Abs(u0y), a1 = MathF.Abs(u1y), a2 = MathF.Abs(u2y);
                if (a1 >= a0 && a1 >= a2)
                {
                    float s = u1y >= 0f ? 1f : -1f;
                    nx = u1x * s; ny = u1y * s; nz = u1z * s; en = ey;
                }
                else if (a0 >= a2)
                {
                    float s = u0y >= 0f ? 1f : -1f;
                    nx = u0x * s; ny = u0y * s; nz = u0z * s; en = ex;
                }
                else
                {
                    float s = u2y >= 0f ? 1f : -1f;
                    nx = u2x * s; ny = u2y * s; nz = u2z * s; en = ez;
                }
                float partX = view.PositionX[selfLane];
                float partZ = view.PositionZ[selfLane];
                float otherX = view.PositionX[otherLane];
                float otherZ = view.PositionZ[otherLane];
                float planeTop = otherY + (en - (partX - otherX) * nx - (partZ - otherZ) * nz) / MathF.Max(ny, 0.1f);
                float supportTop = MathF.Min(boxTop, planeTop);
                if (supportTop > partY + 0.05f) continue;
                candSupportY = supportTop;
            }
            else if (otherKind == Box3DSoaKind.Sphere || otherKind == Box3DSoaKind.Capsule)
            {
                float top = otherY + view.Size0[otherLane];
                if (top > partY + 0.05f) continue;
                candSupportY = top;
            }
            else
            {
                bool isCapsule = selfPart == rig.ThighLPart || selfPart == rig.ThighRPart ||
                                 selfPart == rig.ShinLPart || selfPart == rig.ShinRPart;
                float partExtent = isCapsule ? view.Size0[selfLane] : view.Size1[selfLane];
                candSupportY = partY - partExtent;
            }

            bodySupport = true;
            if (candSupportY < bodySupportY) bodySupportY = candSupportY;

            if ((isFootL || isFootR) &&
                (otherKind != Box3DSoaKind.StaticBox || candSupportY <= partY + 0.05f) &&
                pelvisY - partY >= MinPelvisFootSpanY)
            {
                if (isFootL && selfLane == footLLane) touchL = true;
                else if (isFootR && selfLane == footRLane) touchR = true;
                if (candSupportY < footSupportY) footSupportY = candSupportY;
            }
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
        out float comVz,
        out float totalMass)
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

        totalMass = 0f;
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

        // Taper swing hip target into stance vertical during landing tail so StepDurationTicks doesn't snap an airborne foot straight down.
        if (u > 0.75f)
        {
            float settle = Math.Clamp((u - 0.75f) / 0.25f, 0f, 1f);
            settle = settle * settle * (3f - 2f * settle);
            pelvisQ.Conjugate().Rotate(0f, -1f, 0f, out float dlx, out float dly, out float dlz);
            float negDly = MathF.Max(-dly, 0.25f);
            float stancePitchX = Math.Clamp(-MathF.Atan2(dlz, negDly), -0.5f, 0.5f);
            float stanceRollZ = Math.Clamp(MathF.Atan2(dlx, negDly), -0.45f, 0.45f);
            hipPitchX += (stancePitchX - hipPitchX) * settle;
            hipRollZ += (stanceRollZ - hipRollZ) * settle;
        }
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
            view.ForceY[swingFootLane] += 55f * clearanceEnv * scale;
        }
        if (u < 0.65f)
        {
            float fdx = stepTargetX - view.PositionX[swingFootLane];
            float fdz = stepTargetZ - view.PositionZ[swingFootLane];
            float fvx = view.VelocityX[swingFootLane];
            float fvz = view.VelocityZ[swingFootLane];
            float cap = 85f * scale;
            view.ForceX[swingFootLane] += Math.Clamp((400f * fdx - 28f * fvx) * scale, -cap, cap);
            view.ForceZ[swingFootLane] += Math.Clamp((400f * fdz - 28f * fvz) * scale, -cap, cap);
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

    private static float ComputeBalanceAuthority(double rawScale)
    {
        float x = Math.Clamp((float)rawScale, 0f, 1f);
        if (x <= AuthorityRampStart)
            return x;
        float upperT = Math.Clamp((x - MinGetUpScale) / (1f - MinGetUpScale), 0f, 1f);
        float upper = MinAuthorityFloor + (1f - MinAuthorityFloor) * upperT;
        if (x >= AuthorityRampEnd)
            return upper;
        float u = (x - AuthorityRampStart) / (AuthorityRampEnd - AuthorityRampStart);
        float ease = u * u * (3f - 2f * u);
        return AuthorityRampStart + (upper - AuthorityRampStart) * ease;
    }

    private static bool ShouldEnterUntuck(FellaBalanceState state)
    {
        if (state.Mode == BalanceMode.RollTuck)
            return state.TuckScale > 0.05f;
        if (state.Mode == BalanceMode.PushUp)
            return state.RiseBlend < 0.90f;
        return false;
    }

    private static void EnterUntuck(FellaBalanceState state)
    {
        if (state.Mode == BalanceMode.PushUp)
        {
            float legEase = state.RiseBlend * state.RiseBlend * (3f - 2f * state.RiseBlend);
            state.TuckScale = Math.Clamp(1f - legEase, 0f, 1f);
        }
        state.Mode = BalanceMode.Untuck;
        state.PhaseTicks = 0;
    }

    private static void ApplyUntuck(
        FellaBalanceState state,
        in BalanceRig rig,
        Ragdoll ragdoll,
        Physiology physiology,
        in Box3DSoaView view,
        Span<float> strengths,
        Span<Quat> targets)
    {
        state.PhaseTicks++;
        float u = Math.Clamp((float)state.PhaseTicks / GetUpUntuckTicks, 0f, 1f);
        float ease = 1f - u * u * (3f - 2f * u);
        float curTuck = state.TuckScale * ease;
        int pelvisLane = ragdoll.BodyLane(rig.PelvisPart);
        var pelvisQ = new Quat(view.RotationX[pelvisLane], view.RotationY[pelvisLane], view.RotationZ[pelvisLane], view.RotationW[pelvisLane]);
        PlanCrouchOrRiseLegs(
            in rig,
            ragdoll,
            in view,
            pelvisQ,
            ragdoll.BodyLane(rig.ShinLPart),
            ragdoll.BodyLane(rig.ShinRPart),
            riseBlend: 0f,
            tuckScale: curTuck,
            strengthFrac: 0.35f * ease,
            physiology,
            strengths,
            targets);
        if (state.PhaseTicks >= GetUpUntuckTicks)
        {
            float nextRollSign = state.NextRollSign;
            state.Reset();
            state.NextRollSign = nextRollSign;
        }
    }

    private static void TransitionToStanding(FellaBalanceState state, float footSupportY)
    {
        state.Mode = BalanceMode.Standing;
        state.PhaseTicks = 0;
        state.GroundedTicksRemaining = GroundHysteresisTicks;
        state.SupportY = footSupportY;
        state.SwingLeg = -1;
        state.StepTimer = 0;
        state.CooldownTicks = 0;
        state.NextRollSign = 1f;
        state.TuckScale = 0f;
    }

    private static void ApplyGetUp(
        FellaBalanceState state,
        in BalanceRig rig,
        Ragdoll ragdoll,
        Physiology physiology,
        in Box3DSoaView view,
        float gravMag,
        int pelvisLane,
        int torsoLane,
        int footLLane,
        int footRLane,
        float pelvisY,
        float pelvisVy,
        bool touchL,
        bool touchR,
        float footSupportY,
        bool bodySupport,
        float bodySupportY,
        double rawScale,
        Span<float> strengths,
        Span<Quat> targets)
    {
        if (pelvisVy > MaxGroundedPelvisVy)
        {
            if (ShouldEnterUntuck(state))
            {
                EnterUntuck(state);
                ApplyUntuck(state, in rig, ragdoll, physiology, in view, strengths, targets);
                return;
            }
            state.Reset();
            return;
        }

        bool hasSupport = touchL || touchR || bodySupport;
        if (hasSupport)
        {
            state.GroundedTicksRemaining = GetUpAirborneGraceTicks;
            state.RestSupportY = bodySupport ? bodySupportY : footSupportY;
        }
        else
        {
            state.GroundedTicksRemaining--;
            if (pelvisY < state.RestSupportY - 0.01f)
            {
                state.GroundedTicksRemaining = 0;
            }
            if (state.GroundedTicksRemaining <= 0)
            {
                if (ShouldEnterUntuck(state))
                {
                    EnterUntuck(state);
                    ApplyUntuck(state, in rig, ragdoll, physiology, in view, strengths, targets);
                    return;
                }
                state.Reset();
                return;
            }
        }

        if (pelvisY - state.RestSupportY > MaxGroundedPelvisSpanY)
        {
            if (ShouldEnterUntuck(state))
            {
                EnterUntuck(state);
                ApplyUntuck(state, in rig, ragdoll, physiology, in view, strengths, targets);
                return;
            }
            state.Reset();
            return;
        }

        var pelvisQ = new Quat(view.RotationX[pelvisLane], view.RotationY[pelvisLane], view.RotationZ[pelvisLane], view.RotationW[pelvisLane]);
        var torsoQ = new Quat(view.RotationX[torsoLane], view.RotationY[torsoLane], view.RotationZ[torsoLane], view.RotationW[torsoLane]);
        pelvisQ.Rotate(0f, 1f, 0f, out _, out float pUpY, out _);
        float pTiltDeg = MathF.Acos(Math.Clamp(pUpY, -1f, 1f)) * (180f / MathF.PI);
        float authority = ComputeBalanceAuthority(rawScale);

        if (state.Mode == BalanceMode.SettleWait)
        {
            float relY = pelvisY - state.RestSupportY;
            if (relY >= GetUpDonePelvisY && pTiltDeg < GetUpDoneTiltDeg && (touchL || touchR))
            {
                TransitionToStanding(state, footSupportY);
                return;
            }

            float pvx = view.VelocityX[pelvisLane];
            float pvz = view.VelocityZ[pelvisLane];
            float speedSq = pvx * pvx + pelvisVy * pelvisVy + pvz * pvz;
            if (speedSq <= GetUpMaxStartSpeedSq)
            {
                state.PhaseTicks++;
            }
            else if (state.PhaseTicks > 0)
            {
                state.PhaseTicks = Math.Max(0, state.PhaseTicks - 2);
            }

            if (state.PhaseTicks >= GetUpSettleTicks)
            {
                state.RollSign = state.NextRollSign;
                state.Mode = BalanceMode.RollTuck;
                state.PhaseTicks = 0;
                state.TuckScale = 0f;
            }
            return;
        }

        if (state.Mode == BalanceMode.RollTuck)
        {
            state.PhaseTicks++;
            float t = Math.Clamp((float)state.PhaseTicks / GetUpRollTuckTicks, 0f, 1f);
            float ease = t * t * (3f - 2f * t);
            state.TuckScale = ease;

            PlanCrouchOrRiseLegs(
                in rig,
                ragdoll,
                in view,
                pelvisQ,
                ragdoll.BodyLane(rig.ShinLPart),
                ragdoll.BodyLane(rig.ShinRPart),
                riseBlend: 0f,
                tuckScale: ease,
                strengthFrac: 0.85f * ease,
                physiology,
                strengths,
                targets);

            if (hasSupport)
            {
                float targetPelvisY = state.RestSupportY + RollTuckPelvisOffsetY;
                float rawUp = PelvisVerticalKp * (targetPelvisY - pelvisY) - PelvisVerticalKd * pelvisVy;
                float upScale = authority * ease;
                float rollRiseVelScale = Math.Clamp((RollTuckMaxRiseVy - pelvisVy) / 0.35f, 0f, 1f);
                if (rawUp > 0f && rollRiseVelScale > 0f)
                {
                    float upForce = MathF.Min(rawUp * upScale, RollTuckMaxUpForce * upScale) * rollRiseVelScale;
                    view.ForceY[pelvisLane] += upForce * 0.25f;
                    view.ForceY[torsoLane] += upForce * 0.75f;
                }
                if (pelvisVy > RollTuckMaxRiseVy)
                {
                    float dampForce = MathF.Max(-PushUpVelDampKd * (pelvisVy - RollTuckMaxRiseVy) * authority, -PushUpVelDampMaxForce * authority);
                    view.ForceY[pelvisLane] += dampForce * 0.25f;
                    view.ForceY[torsoLane] += dampForce * 0.75f;
                }

                float rollScale = authority * ease;
                ApplyUprightAlignmentTorque(view, pelvisLane, pelvisQ, GetUpPelvisUprightKp, GetUpPelvisUprightKd, GetUpPelvisUprightMaxTorque, rollScale, state.RollSign);
                ApplyUprightAlignmentTorque(view, torsoLane, torsoQ, GetUpTorsoUprightKp, GetUpTorsoUprightKd, GetUpTorsoUprightMaxTorque, rollScale, state.RollSign);
            }

            if (state.PhaseTicks >= GetUpRollTuckTicks && pTiltDeg < RollTuckDoneTiltDeg)
            {
                state.Mode = BalanceMode.PushUp;
                state.PhaseTicks = 0;
                state.RiseBlend = 0f;
                state.TuckScale = 0f;
            }
            else if (state.PhaseTicks >= MaxRollTuckTicks)
            {
                state.NextRollSign = -state.RollSign;
                state.Mode = BalanceMode.Untuck;
                state.PhaseTicks = 0;
            }
            return;
        }

        // BalanceMode.PushUp
        if (!ComputeWholeBodyCom(
                in rig,
                ragdoll,
                physiology,
                in view,
                out float comX,
                out _,
                out float comZ,
                out float comVx,
                out float comVz,
                out float totalMass))
        {
            state.Reset();
            return;
        }

        state.PhaseTicks++;
        float pushT = Math.Clamp((float)state.PhaseTicks / GetUpPushUpTicks, 0f, 1f);
        float pushEase = pushT * pushT * (3f - 2f * pushT);

        // Advance leg extension smoothly while upward velocity stays below the rise cap,
        // so prone knee/hip extension cannot catapult Fella off the floor before handoff.
        float tiltGate = Math.Clamp((65f - pTiltDeg) / 35f, 0.20f, 1f);
        float velGate = Math.Clamp((PushUpMaxRiseVy - pelvisVy) / 0.55f, bodySupport ? 0f : 0.40f, 1f);
        state.RiseBlend = Math.Clamp(state.RiseBlend + (1f / 95f) * tiltGate * velGate, 0f, 1f);
        float legEase = state.RiseBlend * state.RiseBlend * (3f - 2f * state.RiseBlend);
        PlanCrouchOrRiseLegs(
            in rig,
            ragdoll,
            in view,
            pelvisQ,
            ragdoll.BodyLane(rig.ShinLPart),
            ragdoll.BodyLane(rig.ShinRPart),
            riseBlend: legEase,
            tuckScale: 1f,
            strengthFrac: 0.78f,
            physiology,
            strengths,
            targets);

        if (hasSupport)
        {
            float targetOffsetY = RollTuckPelvisOffsetY + (StandPelvisOffsetY - RollTuckPelvisOffsetY) * legEase;
            float pushTargetPelvisY = state.RestSupportY + targetOffsetY;
            float pushRawUp = PelvisVerticalKp * (pushTargetPelvisY - pelvisY) - PelvisVerticalKd * pelvisVy;
            float riseVelScale = Math.Clamp((PushUpMaxRiseVy + 0.10f - pelvisVy) / 0.35f, 0f, 1f);
            float attachedWeight = totalMass * gravMag;
            float pushUpCap = MathF.Min(PushUpMaxUpForce, attachedWeight * (1.05f + 0.45f * authority)) * authority;
            if (pushRawUp > 0f && riseVelScale > 0f)
            {
                float upForce = MathF.Min(pushRawUp * authority, pushUpCap) * riseVelScale;
                view.ForceY[pelvisLane] += upForce * 0.25f;
                view.ForceY[torsoLane] += upForce * 0.75f;
            }
            else if (pelvisVy > PushUpMaxRiseVy)
            {
                float dampForce = MathF.Max(-PushUpVelDampKd * (pelvisVy - PushUpMaxRiseVy) * authority, -PushUpVelDampMaxForce * authority);
                view.ForceY[pelvisLane] += dampForce * 0.25f;
                view.ForceY[torsoLane] += dampForce * 0.75f;
            }

            float footMidX = 0.5f * (view.PositionX[footLLane] + view.PositionX[footRLane]);
            float footMidZ = 0.5f * (view.PositionZ[footLLane] + view.PositionZ[footRLane]);
            float centerScale = authority * pushEase;
            float centerFx = Math.Clamp((CenterKp * (footMidX - comX) - PushUpCenterKd * comVx) * centerScale, -CenterMaxForce * centerScale, CenterMaxForce * centerScale);
            float centerFz = Math.Clamp((CenterKp * (footMidZ - comZ) - PushUpCenterKd * comVz) * centerScale, -CenterMaxForce * centerScale, CenterMaxForce * centerScale);
            view.ForceX[pelvisLane] += centerFx * 0.60f;
            view.ForceZ[pelvisLane] += centerFz * 0.60f;
            view.ForceX[torsoLane] += centerFx * 0.40f;
            view.ForceZ[torsoLane] += centerFz * 0.40f;

            ApplyUprightAlignmentTorque(view, pelvisLane, pelvisQ, GetUpPelvisUprightKp, GetUpPelvisUprightKd, GetUpPelvisUprightMaxTorque, authority, state.RollSign);
            ApplyUprightAlignmentTorque(view, torsoLane, torsoQ, GetUpTorsoUprightKp, GetUpTorsoUprightKd, GetUpTorsoUprightMaxTorque, authority, state.RollSign);
        }

        float pushRelY = pelvisY - state.RestSupportY;
        if (state.RiseBlend >= 0.98f && pushRelY >= GetUpDonePelvisY && pTiltDeg < GetUpDoneTiltDeg && (touchL || touchR))
        {
            TransitionToStanding(state, footSupportY);
        }
        else if (state.PhaseTicks >= MaxPushUpTicks)
        {
            if (pushRelY >= 0.75f && pTiltDeg < TiltFadeStartDeg && (touchL || touchR))
                TransitionToStanding(state, footSupportY);
            else if (ShouldEnterUntuck(state))
                EnterUntuck(state);
            else
                state.Reset();
        }
    }

    private static void PlanCrouchOrRiseLegs(
        in BalanceRig rig,
        Ragdoll ragdoll,
        in Box3DSoaView view,
        in Quat pelvisQ,
        int shinLLane,
        int shinRLane,
        float riseBlend,
        float tuckScale,
        float strengthFrac,
        Physiology physiology,
        Span<float> strengths,
        Span<Quat> targets)
    {
        pelvisQ.Conjugate().Rotate(0f, -1f, 0f, out float dlx, out float dly, out float dlz);
        float negDly = MathF.Max(-dly, 0.25f);
        float stanceHipPitchX = Math.Clamp(-MathF.Atan2(dlz, negDly), -0.5f, 0.5f);
        float stanceHipRollZ = Math.Clamp(MathF.Atan2(dlx, negDly), -0.45f, 0.45f);

        float crouchHipPitchX = RollTuckHipPitchX * tuckScale;
        float crouchKneeFlex = RollTuckKneeFlex * tuckScale;
        float crouchAnklePitch = RollTuckAnklePitch * tuckScale;

        float hipPitchX = crouchHipPitchX + (stanceHipPitchX - crouchHipPitchX) * riseBlend;
        float hipRollZ = stanceHipRollZ * riseBlend;
        var hipCreation = Quat.FromAxisAngle(0f, 0f, 1f, hipRollZ) * Quat.FromAxisAngle(1f, 0f, 0f, hipPitchX);
        var hipTarget = rig.HipFrameInv * hipCreation * rig.HipFrame;

        float kneeFlex = crouchKneeFlex * (1f - riseBlend);
        var kneeTarget = Quat.FromAxisAngle(0f, 0f, 1f, kneeFlex);

        bool hipL = !ragdoll.IsSevered(rig.HipLJoint) && !physiology.IsPartSevered(rig.ThighLPart);
        bool kneeL = hipL && !ragdoll.IsSevered(rig.KneeLJoint) && !physiology.IsPartSevered(rig.ShinLPart);
        bool ankleL = kneeL && !ragdoll.IsSevered(rig.AnkleLJoint) && !physiology.IsPartSevered(rig.FootLPart);

        bool hipR = !ragdoll.IsSevered(rig.HipRJoint) && !physiology.IsPartSevered(rig.ThighRPart);
        bool kneeR = hipR && !ragdoll.IsSevered(rig.KneeRJoint) && !physiology.IsPartSevered(rig.ShinRPart);
        bool ankleR = kneeR && !ragdoll.IsSevered(rig.AnkleRJoint) && !physiology.IsPartSevered(rig.FootRPart);

        ApplyLegJoint(physiology, strengths, targets, rig.HipLJoint, hipL, in hipTarget, strengthFrac);
        ApplyLegJoint(physiology, strengths, targets, rig.HipRJoint, hipR, in hipTarget, strengthFrac);
        ApplyLegJoint(physiology, strengths, targets, rig.KneeLJoint, kneeL, in kneeTarget, strengthFrac);
        ApplyLegJoint(physiology, strengths, targets, rig.KneeRJoint, kneeR, in kneeTarget, strengthFrac);
        if (ankleL)
        {
            var ankleTargetL = PlanBlendAnkle(in view, shinLLane, crouchAnklePitch, riseBlend);
            ApplyLegJoint(physiology, strengths, targets, rig.AnkleLJoint, true, in ankleTargetL, strengthFrac);
        }
        else
        {
            strengths[rig.AnkleLJoint] = 0f;
        }
        if (ankleR)
        {
            var ankleTargetR = PlanBlendAnkle(in view, shinRLane, crouchAnklePitch, riseBlend);
            ApplyLegJoint(physiology, strengths, targets, rig.AnkleRJoint, true, in ankleTargetR, strengthFrac);
        }
        else
        {
            strengths[rig.AnkleRJoint] = 0f;
        }
    }

    private static void ApplyLegJoint(
        Physiology physiology,
        Span<float> strengths,
        Span<Quat> targets,
        int joint,
        bool attached,
        in Quat target,
        float strengthFrac)
    {
        if (attached)
        {
            targets[joint] = target;
            EnsureJointStrength(physiology, strengths, joint, strengthFrac);
        }
        else
        {
            strengths[joint] = 0f;
        }
    }

    private static Quat PlanBlendAnkle(in Box3DSoaView view, int shinLane, float crouchAnklePitch, float riseBlend)
    {
        var shinQ = new Quat(view.RotationX[shinLane], view.RotationY[shinLane], view.RotationZ[shinLane], view.RotationW[shinLane]);
        shinQ.Conjugate().Rotate(0f, 1f, 0f, out _, out float uShinY, out float uShinZ);
        float levelAnkle = MathF.Atan2(uShinZ, MathF.Max(uShinY, 0.2f));
        float ankleAngle = Math.Clamp(crouchAnklePitch + (levelAnkle - crouchAnklePitch) * riseBlend, -0.58f, 0.58f);
        return Quat.FromAxisAngle(0f, 0f, 1f, ankleAngle);
    }

    private static void ApplyUprightAlignmentTorque(
        in Box3DSoaView view,
        int lane,
        in Quat q,
        float kp,
        float kd,
        float maxTorque,
        float scale,
        float rollSign)
    {
        q.Rotate(0f, 1f, 0f, out float upX, out float upY, out float upZ);
        float sinMag = MathF.Sqrt(upX * upX + upZ * upZ);
        float angle = MathF.Atan2(sinMag, upY);

        float ax, az;
        if (sinMag > 1e-4f)
        {
            float invSin = 1f / sinMag;
            ax = -upZ * invSin;
            az = upX * invSin;
        }
        else if (upY < 0f)
        {
            q.Rotate(1f, 0f, 0f, out float rx, out _, out float rz);
            float rLen = MathF.Sqrt(rx * rx + rz * rz);
            if (rLen > 1e-4f)
            {
                float invR = rollSign / rLen;
                ax = rx * invR;
                az = rz * invR;
            }
            else
            {
                ax = rollSign;
                az = 0f;
            }
        }
        else
        {
            ax = 0f;
            az = 0f;
        }

        float tx = (kp * angle * ax - kd * view.AngularVelocityX[lane]) * scale;
        float ty = (-kd * 0.20f * view.AngularVelocityY[lane]) * scale;
        float tz = (kp * angle * az - kd * view.AngularVelocityZ[lane]) * scale;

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
