using System;
using BadDay.Core;
using Lodur;
using Lodur.Body.Ymir;
using Ymir.Box3D;

namespace BadDay.Ymir;

/// <summary>Per-Fella physical touch memory carried across ticks for proper acceleration, hit cooldown, acute stimulus, and batched tear.</summary>
internal sealed class FellaTouchState
{
    public readonly float[] PrevVx;
    public readonly float[] PrevVy;
    public readonly float[] PrevVz;
    public readonly long[] HitCooldownUntilTick;
    public readonly double[] PendingTear;
    public double TouchStimulus;
    public long SpawnTick;

    public FellaTouchState(int partCount, int jointCount, long spawnTick, in Box3DSoaView view, Ragdoll ragdoll)
    {
        PrevVx = new float[partCount];
        PrevVy = new float[partCount];
        PrevVz = new float[partCount];
        HitCooldownUntilTick = new long[partCount];
        PendingTear = new double[jointCount];
        Reset(spawnTick, view, ragdoll);
    }

    public void Reset(long spawnTick, in Box3DSoaView view, Ragdoll ragdoll)
    {
        SpawnTick = spawnTick;
        TouchStimulus = 0.0;
        Array.Clear(HitCooldownUntilTick);
        Array.Clear(PendingTear);
        for (int p = 0; p < PrevVx.Length; p++)
        {
            int lane = ragdoll.BodyLane(p);
            PrevVx[p] = view.VelocityX[lane];
            PrevVy[p] = view.VelocityY[lane];
            PrevVz[p] = view.VelocityZ[lane];
        }
    }
}

/// <summary>Drains Physiology severance decisions, executes Ragdoll.SeverJoint safely, and opens stump bleed emitters on both halves.</summary>
internal static class BodySeverance
{
    public static void ConfigureJointThresholds(Ragdoll ragdoll, TouchParameters p)
    {
        int count = ragdoll.Plan.Joints.Count;
        for (int j = 0; j < count; j++)
        {
            double threshold = p.PullTearForceBase * p.JointTearMultiplier(ragdoll.Plan.Joints[j].Label);
            ragdoll.SetJointThresholds(j, (float)threshold, float.PositiveInfinity);
        }
    }

    public static int Apply(
        Physiology physiology,
        Ragdoll ragdoll,
        Blood blood,
        in Box3DSoaView view,
        Span<int> scratch)
    {
        int drained = physiology.DrainSeveredJoints(scratch);
        int applied = 0;
        for (int i = 0; i < drained; i++)
        {
            int joint = scratch[i];
            if (ragdoll.IsSevered(joint)) continue;

            // Capture live JointOrigin BEFORE SeverJoint retires the joint in Ymir (which zeroes JointOrigin).
            int jLane = ragdoll.JointLane(joint);
            float jx = view.JointOriginX[jLane];
            float jy = view.JointOriginY[jLane];
            float jz = view.JointOriginZ[jLane];

            var jd = ragdoll.Plan.Joints[joint];
            int parentPart = jd.Parent;
            int childPart = jd.Child;
            int parentLane = ragdoll.BodyLane(parentPart);
            int childLane = ragdoll.BodyLane(childPart);

            float dx = view.PositionX[childLane] - view.PositionX[parentLane];
            float dy = view.PositionY[childLane] - view.PositionY[parentLane];
            float dz = view.PositionZ[childLane] - view.PositionZ[parentLane];
            float len = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
            float nx, ny, nz;
            if (len > 1e-5f)
            {
                nx = dx / len;
                ny = dy / len;
                nz = dz / len;
            }
            else
            {
                nx = 0f;
                ny = -1f;
                nz = 0f;
            }

            var qParent = new Quat(view.RotationX[parentLane], view.RotationY[parentLane], view.RotationZ[parentLane], view.RotationW[parentLane]);
            var qParentInv = qParent.Conjugate();
            float ppx, ppy, ppz, pnx, pny, pnz;
            if (view.Size2[parentLane] <= 0f)
            {
                // Capsule parent: place stump emitter on the lateral rim just proximal to the joint tip so drops clear both parent and child cleanly.
                float rx = jd.Side == Side.Left ? 1f : jd.Side == Side.Right ? -1f : 0f;
                float rz = jd.Side == Side.Center ? 1f : 0f;
                float dot = nx * rx + nz * rz;
                float pxw = rx - dot * nx, pyw = -dot * ny, pzw = rz - dot * nz;
                float plen = MathF.Sqrt(pxw * pxw + pyw * pyw + pzw * pzw);
                if (plen < 1e-4f)
                {
                    rx = 0f; rz = 1f;
                    dot = nx * rx + nz * rz;
                    pxw = rx - dot * nx; pyw = -dot * ny; pzw = rz - dot * nz;
                    plen = MathF.Sqrt(pxw * pxw + pyw * pyw + pzw * pzw);
                }
                if (plen > 1e-5f) { pxw /= plen; pyw /= plen; pzw /= plen; }
                else { pxw = 1f; pyw = 0f; pzw = 0f; }

                float rim = view.Size0[parentLane];
                float pWorldX = jx - nx * rim + pxw * rim;
                float pWorldY = jy - ny * rim + pyw * rim;
                float pWorldZ = jz - nz * rim + pzw * rim;
                qParentInv.Rotate(pWorldX - view.PositionX[parentLane], pWorldY - view.PositionY[parentLane], pWorldZ - view.PositionZ[parentLane],
                    out ppx, out ppy, out ppz);
                qParentInv.Rotate(pxw, pyw, pzw, out pnx, out pny, out pnz);
            }
            else
            {
                // Box parent: clamp JointOrigin to the box surface, and shift forward slightly for lateral sockets (Shoulder) so drops clear the hanging child limb.
                qParentInv.Rotate(jx - view.PositionX[parentLane], jy - view.PositionY[parentLane], jz - view.PositionZ[parentLane],
                    out ppx, out ppy, out ppz);
                ppx = Math.Clamp(ppx, -view.Size0[parentLane], view.Size0[parentLane]);
                ppy = Math.Clamp(ppy, -view.Size1[parentLane], view.Size1[parentLane]);
                ppz = Math.Clamp(ppz, -view.Size2[parentLane], view.Size2[parentLane]);
                qParentInv.Rotate(nx, ny, nz, out pnx, out pny, out pnz);
                if (MathF.Abs(pnx) > 0.7f)
                {
                    ppz = Math.Clamp(ppz + view.Size0[childLane] + 0.01f, -view.Size2[parentLane], view.Size2[parentLane]);
                    pnz += 0.7f;
                    float nlen = MathF.Sqrt(pnx * pnx + pny * pny + pnz * pnz);
                    pnx /= nlen; pny /= nlen; pnz /= nlen;
                }
            }

            var qChildInv = new Quat(view.RotationX[childLane], view.RotationY[childLane], view.RotationZ[childLane], view.RotationW[childLane]).Conjugate();
            qChildInv.Rotate(jx - view.PositionX[childLane], jy - view.PositionY[childLane], jz - view.PositionZ[childLane],
                out float cpx, out float cpy, out float cpz);
            qChildInv.Rotate(-nx, -ny, -nz, out float cnx, out float cny, out float cnz);

            if (!ragdoll.SeverJoint(joint)) continue;

            blood.Open(ragdoll, parentPart, ppx, ppy, ppz, pnx, pny, pnz);
            blood.Open(ragdoll, childPart, cpx, cpy, cpz, cnx, cny, cnz);
            scratch[applied++] = joint;
        }
        return applied;
    }

    public static uint SeveredJointMask(Ragdoll ragdoll)
    {
        uint mask = 0u;
        int count = Math.Min(ragdoll.Plan.Joints.Count, 32);
        for (int j = 0; j < count; j++)
        {
            if (ragdoll.IsSevered(j)) mask |= 1u << j;
        }
        return mask;
    }
}

/// <summary>Stateless translator from Ymir physics facts and kinematics into Lodur Physiology afflictions and acute BoxStimulus.</summary>
internal static class BodyTouch
{
    private const float CorePartMinMassKg = 0.5f;
    private const double MinTearFlushSeverity = 2.0;

    public static ReadOnlySpan<BoxStimulus> PrepareBoxes(
        FellaTouchState touch,
        ReadOnlySpan<BoxStimulus> worldBoxes,
        float headX,
        float headY,
        float headZ,
        double maxTouchStimulus,
        ref BoxStimulus[] scratch)
    {
        if (touch.TouchStimulus <= 1e-6) return worldBoxes;

        int need = worldBoxes.Length + 1;
        if (scratch.Length < need) scratch = new BoxStimulus[Math.Max(need, 4)];
        worldBoxes.CopyTo(scratch);
        scratch[worldBoxes.Length] = new BoxStimulus(
            headX,
            headY,
            headZ,
            0.01f,
            0.01f,
            0.01f,
            Math.Min(touch.TouchStimulus, maxTouchStimulus));
        return scratch.AsSpan(0, need);
    }

    public static void IngestStep(
        FellaTouchState touch,
        Ragdoll ragdoll,
        Physiology physiology,
        PhysiologyPlan physiologyPlan,
        int[] stackOf,
        int bruiseIndex,
        int concussionIndex,
        int tearIndex,
        int headPart,
        ulong firstStableId,
        in Box3DSoaView view,
        in Box3DSoaFacts facts,
        (float X, float Y, float Z) gravity,
        TouchParameters p,
        long tick,
        double dt)
    {
        int partCount = ragdoll.Plan.Parts.Count;

        if (physiology.Dead)
        {
            touch.TouchStimulus = 0.0;
            UpdatePrevVelocities(touch, ragdoll, view, partCount);
            return;
        }

        if (p.TouchStimulusDecaySeconds > 0.0 && touch.TouchStimulus > 0.0)
        {
            touch.TouchStimulus *= Math.Exp(-dt / p.TouchStimulusDecaySeconds);
            if (touch.TouchStimulus < 1e-6) touch.TouchStimulus = 0.0;
        }

        // 1. Contact hits -> Bruise (+ head Concussion & Brain blunt share) + acute TouchStimulus.
        Span<double> worstBlunt = stackalloc double[partCount];
        var hits = facts.Hit;
        for (int i = 0; i < hits.Length; i++)
        {
            ref readonly var hit = ref hits[i];
            if (hit.ApproachSpeed < p.ImpactSpeedThreshold && hit.Impulse < p.ImpactImpulseThreshold) continue;

            double blunt = Math.Max(0.0, hit.ApproachSpeed - p.ImpactSpeedThreshold) * p.BluntSeverityPerSpeed
                         + Math.Max(0.0, hit.Impulse - p.ImpactImpulseThreshold) * p.BluntSeverityPerImpulse;
            if (blunt <= 0.0) continue;

            int partA = ResolvePart(ragdoll, firstStableId, partCount, hit.LaneA, hit.StableIdA);
            if (partA >= 0 && !physiology.IsPartSevered(partA) && tick >= touch.HitCooldownUntilTick[partA])
            {
                if (blunt > worstBlunt[partA]) worstBlunt[partA] = blunt;
            }

            int partB = ResolvePart(ragdoll, firstStableId, partCount, hit.LaneB, hit.StableIdB);
            if (partB >= 0 && !physiology.IsPartSevered(partB) && tick >= touch.HitCooldownUntilTick[partB])
            {
                if (blunt > worstBlunt[partB]) worstBlunt[partB] = blunt;
            }
        }

        long cooldownTicks = Math.Max(1L, (long)Math.Round(p.ImpactCooldownSeconds / dt));
        for (int part = 0; part < partCount; part++)
        {
            double blunt = worstBlunt[part];
            if (blunt <= 0.0) continue;

            touch.HitCooldownUntilTick[part] = tick + cooldownTicks;
            ApplyOuterBruise(physiology, physiologyPlan, stackOf, bruiseIndex, part, blunt);

            if (part == headPart && blunt >= p.HeadConcussionThreshold)
            {
                double concussionSeverity = blunt / p.HeadConcussionThreshold;
                physiology.Afflict(concussionIndex, part, 0, concussionSeverity);
                int brainLayer = FindTissueLayer(physiologyPlan.Parts[stackOf[part]], "Brain");
                if (brainLayer >= 0 && p.HeadBrainBluntShare > 0.0)
                    physiology.Afflict(bruiseIndex, part, brainLayer, blunt * p.HeadBrainBluntShare);
            }

            touch.TouchStimulus = Math.Min(p.MaxTouchStimulus, touch.TouchStimulus + blunt * 0.15);
        }

        // 2. Proper acceleration (dv/dt - g) -> violent-motion pain (free fall reads 0).
        if (tick - touch.SpawnTick >= p.MotionWarmupTicks)
        {
            double maxExcessAccel = 0.0;
            for (int part = 0; part < partCount; part++)
            {
                if (physiology.IsPartSevered(part)) continue;
                int lane = ragdoll.BodyLane(part);
                if (view.Mass[lane] < CorePartMinMassKg) continue;

                double ax = (view.VelocityX[lane] - touch.PrevVx[part]) / dt - gravity.X;
                double ay = (view.VelocityY[lane] - touch.PrevVy[part]) / dt - gravity.Y;
                double az = (view.VelocityZ[lane] - touch.PrevVz[part]) / dt - gravity.Z;
                double mag = Math.Sqrt(ax * ax + ay * ay + az * az);
                double excess = mag - p.ViolentMotionAccelThreshold;
                if (excess > maxExcessAccel) maxExcessAccel = excess;
            }

            if (maxExcessAccel > 0.0 && p.ViolentMotionAccelScale > 0.0)
            {
                double add = (maxExcessAccel / p.ViolentMotionAccelScale) * 2.5 * dt;
                touch.TouchStimulus = Math.Min(p.MaxTouchStimulus, touch.TouchStimulus + add);
            }
        }

        // 3. Joint constraint force -> pull pain, and Facts.Overloads -> Tear.
        int jointCount = ragdoll.Plan.Joints.Count;
        double maxPullExcess = 0.0;
        for (int j = 0; j < jointCount; j++)
        {
            if (ragdoll.IsSevered(j)) continue;
            int jLane = ragdoll.JointLane(j);
            float fx = view.JointConstraintForceX[jLane];
            float fy = view.JointConstraintForceY[jLane];
            float fz = view.JointConstraintForceZ[jLane];
            double force = Math.Sqrt(fx * fx + fy * fy + fz * fz);
            double excess = force - p.PullPainForceBase;
            if (excess > maxPullExcess) maxPullExcess = excess;
        }
        if (maxPullExcess > 0.0 && p.PullPainForceScale > 0.0)
        {
            double add = (maxPullExcess / p.PullPainForceScale) * 2.5 * dt;
            touch.TouchStimulus = Math.Min(p.MaxTouchStimulus, touch.TouchStimulus + add);
        }

        Span<bool> overloadedThisTick = stackalloc bool[jointCount];
        var overloads = facts.Overloads;
        for (int i = 0; i < overloads.Length; i++)
        {
            ref readonly var ov = ref overloads[i];
            int joint = ResolveJoint(ragdoll, jointCount, ov.JointLane, ov.JointGeneration);
            if (joint < 0 || ragdoll.IsSevered(joint)) continue;

            double force = Math.Sqrt(ov.ForceX * ov.ForceX + ov.ForceY * ov.ForceY + ov.ForceZ * ov.ForceZ);
            double jointThreshold = p.PullTearForceBase * p.JointTearMultiplier(ragdoll.Plan.Joints[joint].Label);
            double excess = force - jointThreshold;
            if (excess <= 0.0) continue;

            overloadedThisTick[joint] = true;
            touch.PendingTear[joint] += excess * dt * p.TearSeverityPerNewtonSecond;
        }

        for (int j = 0; j < jointCount; j++)
        {
            if (ragdoll.IsSevered(j))
            {
                touch.PendingTear[j] = 0.0;
                continue;
            }
            double pending = touch.PendingTear[j];
            if (pending >= MinTearFlushSeverity || (!overloadedThisTick[j] && pending > 0.0))
            {
                int childPart = ragdoll.Plan.Joints[j].Child;
                if (!physiology.IsPartSevered(childPart))
                {
                    int muscleLayer = FindTissueLayer(physiologyPlan.Parts[stackOf[childPart]], "Muscle");
                    int targetLayer = muscleLayer >= 0 ? muscleLayer : 0;
                    physiology.Afflict(tearIndex, childPart, targetLayer, pending);
                }
                touch.PendingTear[j] = 0.0;
            }
        }

        UpdatePrevVelocities(touch, ragdoll, view, partCount);
    }

    private static void ApplyOuterBruise(
        Physiology physiology,
        PhysiologyPlan physiologyPlan,
        int[] stackOf,
        int bruiseIndex,
        int part,
        double severity)
    {
        var stack = physiologyPlan.Parts[stackOf[part]];
        Span<int> layers = stackalloc int[stack.Tissues.Count];
        int n = 0;
        for (int l = 0; l < stack.Tissues.Count; l++)
        {
            string label = stack.Tissues[l].Label;
            if (label == "Skin" || label == "Fat" || label == "Muscle")
                layers[n++] = l;
        }
        if (n > 0) physiology.Afflict(bruiseIndex, part, layers[..n], severity);
    }

    private static int FindTissueLayer(PartTissuesDef partDef, string label)
    {
        for (int l = 0; l < partDef.Tissues.Count; l++)
        {
            if (partDef.Tissues[l].Label == label) return l;
        }
        return -1;
    }

    private static int ResolvePart(Ragdoll ragdoll, ulong firstStableId, int partCount, int lane, ulong stableId)
    {
        if (stableId < firstStableId) return -1;
        ulong offset = stableId - firstStableId;
        if (offset >= (ulong)partCount) return -1;
        int part = (int)offset;
        return ragdoll.BodyLane(part) == lane ? part : -1;
    }

    private static int ResolveJoint(Ragdoll ragdoll, int jointCount, int jointLane, uint jointGeneration)
    {
        for (int j = 0; j < jointCount; j++)
        {
            var handle = ragdoll.JointHandle(j);
            if (handle.Lane == jointLane && handle.Generation == jointGeneration) return j;
        }
        return -1;
    }

    private static void UpdatePrevVelocities(FellaTouchState touch, Ragdoll ragdoll, in Box3DSoaView view, int partCount)
    {
        for (int p = 0; p < partCount; p++)
        {
            int lane = ragdoll.BodyLane(p);
            touch.PrevVx[p] = view.VelocityX[lane];
            touch.PrevVy[p] = view.VelocityY[lane];
            touch.PrevVz[p] = view.VelocityZ[lane];
        }
    }
}
