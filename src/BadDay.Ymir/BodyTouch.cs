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
    public readonly double[] EmaAccelX;
    public readonly double[] EmaAccelY;
    public readonly double[] EmaAccelZ;
    public readonly double[] EmaJointForce;
    public readonly long[] HitCooldownUntilTick;
    public readonly double[] PendingTear;
    public double TouchStimulus;
    public double LastMovementPain;
    public double Horny;
    public long SpawnTick;

    public FellaTouchState(int partCount, int jointCount, long spawnTick, in Box3DSoaView view, Ragdoll ragdoll)
    {
        PrevVx = new float[partCount];
        PrevVy = new float[partCount];
        PrevVz = new float[partCount];
        EmaAccelX = new double[partCount];
        EmaAccelY = new double[partCount];
        EmaAccelZ = new double[partCount];
        EmaJointForce = new double[jointCount];
        HitCooldownUntilTick = new long[partCount];
        PendingTear = new double[jointCount];
        Reset(spawnTick, view, ragdoll);
    }

    public void Reset(long spawnTick, in Box3DSoaView view, Ragdoll ragdoll)
    {
        SpawnTick = spawnTick;
        TouchStimulus = 0.0;
        LastMovementPain = 0.0;
        Horny = 0.0;
        Array.Clear(EmaAccelX);
        Array.Clear(EmaAccelY);
        Array.Clear(EmaAccelZ);
        Array.Clear(EmaJointForce);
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

            var parentDef = ragdoll.Plan.Parts[parentPart];
            var childDef = ragdoll.Plan.Parts[childPart];
            parentDef.Rotation.Conjugate().Rotate(
                jd.Anchor.X - parentDef.Position.X,
                jd.Anchor.Y - parentDef.Position.Y,
                jd.Anchor.Z - parentDef.Position.Z,
                out float jlx, out float jly, out float jlz);
            childDef.Rotation.Conjugate().Rotate(
                jd.Anchor.X - childDef.Position.X,
                jd.Anchor.Y - childDef.Position.Y,
                jd.Anchor.Z - childDef.Position.Z,
                out float cpx, out float cpy, out float cpz);

            var qParent = new Quat(view.RotationX[parentLane], view.RotationY[parentLane], view.RotationZ[parentLane], view.RotationW[parentLane]);
            var qParentInv = qParent.Conjugate();
            qParentInv.Rotate(nx, ny, nz, out float lnx, out float lny, out float lnz);

            float ppx, ppy, ppz, pnx, pny, pnz;
            float? parentSpeed = null;
            if (view.Size2[parentLane] <= 0f)
            {
                // Capsule parent: place stump emitter on the body-local lateral rim just proximal to the joint tip so drops clear both halves cleanly regardless of world rotation.
                float rx = jd.Side == Side.Left ? 1f : jd.Side == Side.Right ? -1f : 0f;
                float rz = jd.Side == Side.Center ? 1f : 0f;
                float dot = lnx * rx + lnz * rz;
                float lpx = rx - dot * lnx, lpy = -dot * lny, lpz = rz - dot * lnz;
                float plen = MathF.Sqrt(lpx * lpx + lpy * lpy + lpz * lpz);
                if (plen < 1e-4f)
                {
                    rx = 0f; rz = 1f;
                    dot = lnx * rx + lnz * rz;
                    lpx = rx - dot * lnx; lpy = -dot * lny; lpz = rz - dot * lnz;
                    plen = MathF.Sqrt(lpx * lpx + lpy * lpy + lpz * lpz);
                }
                if (plen > 1e-5f) { lpx /= plen; lpy /= plen; lpz /= plen; }
                else { lpx = 1f; lpy = 0f; lpz = 0f; }

                float rim = view.Size0[parentLane];
                ppx = jlx - lnx * rim + lpx * rim;
                ppy = jly - lny * rim + lpy * rim;
                ppz = jlz - lnz * rim + lpz * rim;
                pnx = lpx; pny = lpy; pnz = lpz;
            }
            else
            {
                // Box parent: clamp joint anchor to the box surface in parent-local coordinates; lateral sockets (Shoulder) emit straight out from the lateral socket.
                ppx = Math.Clamp(jlx, -view.Size0[parentLane], view.Size0[parentLane]);
                ppy = Math.Clamp(jly, -view.Size1[parentLane], view.Size1[parentLane]);
                ppz = Math.Clamp(jlz, -view.Size2[parentLane], view.Size2[parentLane]);
                if (MathF.Abs(jlx) > view.Size0[parentLane])
                {
                    pnx = MathF.Sign(jlx);
                    pny = 0f;
                    pnz = 0f;
                    parentSpeed = 1.5f;
                }
                else
                {
                    pnx = lnx; pny = lny; pnz = lnz;
                }
            }

            var qChildInv = new Quat(view.RotationX[childLane], view.RotationY[childLane], view.RotationZ[childLane], view.RotationW[childLane]).Conjugate();
            qChildInv.Rotate(-nx, -ny, -nz, out float cnx, out float cny, out float cnz);

            if (!ragdoll.SeverJoint(joint)) continue;

            blood.Open(ragdoll, parentPart, ppx, ppy, ppz, pnx, pny, pnz, speed: parentSpeed);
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

    public static void DampSeveredParts(
        Box3DSoaWorld world,
        Ragdoll ragdoll,
        Physiology physiology,
        ulong firstStableId,
        in Box3DSoaView view,
        in Box3DSoaFacts facts,
        double dt)
    {
        const float AngularDampRate = 4.0f;
        const float AngularZeroSnap = 0.05f;
        const float LinearZeroSnap = 0.08f;

        int partCount = ragdoll.Plan.Parts.Count;
        Span<bool> touchesExternal = stackalloc bool[partCount];
        var touching = facts.Touching;
        for (int i = 0; i < touching.Length; i++)
        {
            ref readonly var t = ref touching[i];
            int partA = BodyTouch.ResolvePart(ragdoll, firstStableId, partCount, t.LaneA, t.StableIdA);
            int partB = BodyTouch.ResolvePart(ragdoll, firstStableId, partCount, t.LaneB, t.StableIdB);
            if (partA >= 0 && partB >= 0) continue;
            if (partA >= 0) touchesExternal[partA] = true;
            else if (partB >= 0) touchesExternal[partB] = true;
        }

        float damp = MathF.Exp(-AngularDampRate * (float)dt);
        for (int p = 0; p < partCount; p++)
        {
            if (!touchesExternal[p] || !physiology.IsPartSevered(p)) continue;
            int lane = ragdoll.BodyLane(p);
            float wx = view.AngularVelocityX[lane];
            float wy = view.AngularVelocityY[lane];
            float wz = view.AngularVelocityZ[lane];
            float vx = view.VelocityX[lane];
            float vy = view.VelocityY[lane];
            float vz = view.VelocityZ[lane];
            if (wx == 0f && wy == 0f && wz == 0f && vx == 0f && vz == 0f) continue;

            float w2 = wx * wx + wy * wy + wz * wz;
            float v2 = vx * vx + vy * vy + vz * vz;

            var handle = new Box3DSoaBodyHandle(lane, view.BodyGeneration[lane]);
            if (w2 < AngularZeroSnap * AngularZeroSnap && v2 < LinearZeroSnap * LinearZeroSnap)
                world.SetBodyMotion(handle, linearVelocity: (0f, vy, 0f), angularVelocity: (0f, 0f, 0f));
            else
                world.SetBodyMotion(handle, linearVelocity: (vx * damp, vy, vz * damp), angularVelocity: (wx * damp, wy * damp, wz * damp));
        }
    }
}

/// <summary>Stateless translator from Ymir physics facts and kinematics into Lodur Physiology afflictions and acute BoxStimulus.</summary>
internal static class BodyTouch
{
    private const float CorePartMinMassKg = 0.5f;
    private const double MinTearFlushSeverity = 2.0;

    public static ReadOnlySpan<BoxStimulus> PrepareBoxes(
        FellaTouchState touch,
        Ragdoll ragdoll,
        Physiology physiology,
        in Box3DSoaView view,
        ReadOnlySpan<BoxStimulus> worldBoxes,
        float headX,
        float headY,
        float headZ,
        TouchParameters p,
        ref BoxStimulus[] scratch)
    {
        if (physiology.Dead) return ReadOnlySpan<BoxStimulus>.Empty;

        double painBoxStimulus = EvaluatePainBoxes(ragdoll, physiology, view, worldBoxes, p.PainBoxOverlapBonusScale);
        double touchStimulus = Math.Min(touch.TouchStimulus, p.MaxTouchStimulus);
        double combined = Math.Max(touchStimulus, painBoxStimulus);
        if (combined <= 1e-6) return ReadOnlySpan<BoxStimulus>.Empty;

        if (scratch.Length < 1) scratch = new BoxStimulus[4];
        scratch[0] = new BoxStimulus(headX, headY, headZ, 0.01f, 0.01f, 0.01f, combined);
        return scratch.AsSpan(0, 1);
    }

    internal static double EvaluatePainBoxes(
        Ragdoll ragdoll,
        Physiology physiology,
        in Box3DSoaView view,
        ReadOnlySpan<BoxStimulus> worldBoxes,
        double overlapBonusScale)
    {
        if (worldBoxes.IsEmpty) return 0.0;

        bool anyActiveBox = false;
        for (int b = 0; b < worldBoxes.Length; b++)
        {
            if (worldBoxes[b].Intensity > 0.0) { anyActiveBox = true; break; }
        }
        if (!anyActiveBox) return 0.0;

        var parts = ragdoll.Plan.Parts;
        int partCount = parts.Count;
        double totalUnseveredMass = 0.0;
        double overlappingMass = 0.0;
        double strongestIntensity = 0.0;
        double strongestPartMass = 0.0;

        for (int p = 0; p < partCount; p++)
        {
            if (physiology.IsPartSevered(p)) continue;
            int lane = ragdoll.BodyLane(p);
            double mass = view.Mass[lane];
            totalUnseveredMass += mass;

            double partIntensity = 0.0;
            for (int b = 0; b < worldBoxes.Length; b++)
            {
                ref readonly var box = ref worldBoxes[b];
                if (box.Intensity <= partIntensity) continue;
                if (PartOverlapsAabb(parts[p].Shape, lane, view, box))
                    partIntensity = box.Intensity;
            }

            if (partIntensity > 0.0)
            {
                overlappingMass += mass;
                if (partIntensity > strongestIntensity || (partIntensity == strongestIntensity && mass > strongestPartMass))
                {
                    strongestIntensity = partIntensity;
                    strongestPartMass = mass;
                }
            }
        }

        if (strongestIntensity <= 0.0 || totalUnseveredMass <= 0.0) return 0.0;
        double extraMass = Math.Max(0.0, overlappingMass - strongestPartMass);
        return strongestIntensity * (1.0 + overlapBonusScale * (extraMass / totalUnseveredMass));
    }

    private static bool PartOverlapsAabb(PartShape shape, int lane, in Box3DSoaView view, in BoxStimulus box)
    {
        float cx = view.PositionX[lane];
        float cy = view.PositionY[lane];
        float cz = view.PositionZ[lane];
        float minX = box.CenterX - box.HalfX, maxX = box.CenterX + box.HalfX;
        float minY = box.CenterY - box.HalfY, maxY = box.CenterY + box.HalfY;
        float minZ = box.CenterZ - box.HalfZ, maxZ = box.CenterZ + box.HalfZ;

        switch (shape)
        {
            case PartShape.Sphere:
            {
                float r = view.Size0[lane];
                float dx = cx < minX ? minX - cx : cx > maxX ? cx - maxX : 0f;
                float dy = cy < minY ? minY - cy : cy > maxY ? cy - maxY : 0f;
                float dz = cz < minZ ? minZ - cz : cz > maxZ ? cz - maxZ : 0f;
                return dx * dx + dy * dy + dz * dz <= r * r;
            }
            case PartShape.Box:
            {
                var q = new Quat(view.RotationX[lane], view.RotationY[lane], view.RotationZ[lane], view.RotationW[lane]);
                q.Rotate(1f, 0f, 0f, out float u0x, out float u0y, out float u0z);
                q.Rotate(0f, 1f, 0f, out float u1x, out float u1y, out float u1z);
                q.Rotate(0f, 0f, 1f, out float u2x, out float u2y, out float u2z);

                float ex = view.Size0[lane], ey = view.Size1[lane], ez = view.Size2[lane];
                float hx = box.HalfX, hy = box.HalfY, hz = box.HalfZ;
                float tx = cx - box.CenterX, ty = cy - box.CenterY, tz = cz - box.CenterZ;

                float a00 = MathF.Abs(u0x), a01 = MathF.Abs(u0y), a02 = MathF.Abs(u0z);
                float a10 = MathF.Abs(u1x), a11 = MathF.Abs(u1y), a12 = MathF.Abs(u1z);
                float a20 = MathF.Abs(u2x), a21 = MathF.Abs(u2y), a22 = MathF.Abs(u2z);

                // 3 AABB face axes
                if (MathF.Abs(tx) > hx + ex * a00 + ey * a10 + ez * a20) return false;
                if (MathF.Abs(ty) > hy + ex * a01 + ey * a11 + ez * a21) return false;
                if (MathF.Abs(tz) > hz + ex * a02 + ey * a12 + ez * a22) return false;

                // 3 OBB face axes
                if (MathF.Abs(tx * u0x + ty * u0y + tz * u0z) > ex + hx * a00 + hy * a01 + hz * a02) return false;
                if (MathF.Abs(tx * u1x + ty * u1y + tz * u1z) > ey + hx * a10 + hy * a11 + hz * a12) return false;
                if (MathF.Abs(tx * u2x + ty * u2y + tz * u2z) > ez + hx * a20 + hy * a21 + hz * a22) return false;

                // 9 cross-product axes L = u_i x a_j
                if (!CrossAxesOverlap(tx, ty, tz, u0x, u0y, u0z, ey, a20, a21, a22, ez, a10, a11, a12, hx, hy, hz)) return false;
                if (!CrossAxesOverlap(tx, ty, tz, u1x, u1y, u1z, ez, a00, a01, a02, ex, a20, a21, a22, hx, hy, hz)) return false;
                if (!CrossAxesOverlap(tx, ty, tz, u2x, u2y, u2z, ex, a10, a11, a12, ey, a00, a01, a02, hx, hy, hz)) return false;

                return true;
            }
            case PartShape.Capsule:
            default:
            {
                float r = view.Size0[lane];
                float halfLen = view.Size1[lane];
                var q = new Quat(view.RotationX[lane], view.RotationY[lane], view.RotationZ[lane], view.RotationW[lane]);
                q.Rotate(0f, 1f, 0f, out float ax, out float ay, out float az);

                float p0x = cx - ax * halfLen, p0y = cy - ay * halfLen, p0z = cz - az * halfLen;
                float dx = 2f * halfLen * ax, dy = 2f * halfLen * ay, dz = 2f * halfLen * az;
                float r2 = r * r;

                if (PointAabbDistSq(p0x, p0y, p0z, minX, maxX, minY, maxY, minZ, maxZ) <= r2) return true;
                if (PointAabbDistSq(p0x + dx, p0y + dy, p0z + dz, minX, maxX, minY, maxY, minZ, maxZ) <= r2) return true;

                Span<float> cuts = stackalloc float[8];
                int n = 0;
                cuts[n++] = 0f;
                cuts[n++] = 1f;
                AddAxisCuts(p0x, dx, minX, maxX, cuts, ref n);
                AddAxisCuts(p0y, dy, minY, maxY, cuts, ref n);
                AddAxisCuts(p0z, dz, minZ, maxZ, cuts, ref n);

                for (int i = 1; i < n; i++)
                {
                    float key = cuts[i];
                    int j = i - 1;
                    while (j >= 0 && cuts[j] > key)
                    {
                        cuts[j + 1] = cuts[j];
                        j--;
                    }
                    cuts[j + 1] = key;
                }

                for (int i = 0; i < n - 1; i++)
                {
                    float a = cuts[i], b = cuts[i + 1];
                    if (b - a <= 1e-6f) continue;
                    float m = 0.5f * (a + b);
                    float quadA = 0f, quadB = 0f;

                    AccumAxisQuad(p0x, dx, m, minX, maxX, ref quadA, ref quadB);
                    AccumAxisQuad(p0y, dy, m, minY, maxY, ref quadA, ref quadB);
                    AccumAxisQuad(p0z, dz, m, minZ, maxZ, ref quadA, ref quadB);

                    float sStar = quadA > 1e-12f ? Math.Clamp(-quadB / (2f * quadA), a, b) : a;
                    float distSq = PointAabbDistSq(p0x + sStar * dx, p0y + sStar * dy, p0z + sStar * dz, minX, maxX, minY, maxY, minZ, maxZ);
                    if (distSq <= r2) return true;
                }

                return false;
            }
        }
    }

    private static bool CrossAxesOverlap(
        float tx, float ty, float tz,
        float uix, float uiy, float uiz,
        float ek1, float uk2x, float uk2y, float uk2z,
        float ek2, float uk1x, float uk1y, float uk1z,
        float hx, float hy, float hz)
    {
        float auix = MathF.Abs(uix), auiy = MathF.Abs(uiy), auiz = MathF.Abs(uiz);
        // j = 0: L = (0, uiz, -uiy)
        if (auiz * auiz + auiy * auiy > 1e-10f)
        {
            if (MathF.Abs(ty * uiz - tz * uiy) > hy * auiz + hz * auiy + ek1 * uk2x + ek2 * uk1x) return false;
        }
        // j = 1: L = (-uiz, 0, uix)
        if (auiz * auiz + auix * auix > 1e-10f)
        {
            if (MathF.Abs(tz * uix - tx * uiz) > hx * auiz + hz * auix + ek1 * uk2y + ek2 * uk1y) return false;
        }
        // j = 2: L = (uiy, -uix, 0)
        if (auiy * auiy + auix * auix > 1e-10f)
        {
            if (MathF.Abs(tx * uiy - ty * uix) > hx * auiy + hy * auix + ek1 * uk2z + ek2 * uk1z) return false;
        }
        return true;
    }

    private static void AddAxisCuts(float p0, float d, float minV, float maxV, Span<float> cuts, ref int n)
    {
        if (MathF.Abs(d) <= 1e-8f) return;
        float s0 = (minV - p0) / d;
        float s1 = (maxV - p0) / d;
        if (s0 > 0f && s0 < 1f) cuts[n++] = s0;
        if (s1 > 0f && s1 < 1f) cuts[n++] = s1;
    }

    private static void AccumAxisQuad(float p0, float d, float m, float minV, float maxV, ref float quadA, ref float quadB)
    {
        float vm = p0 + m * d;
        if (vm < minV)
        {
            quadA += d * d;
            quadB += 2f * d * (p0 - minV);
        }
        else if (vm > maxV)
        {
            quadA += d * d;
            quadB += 2f * d * (p0 - maxV);
        }
    }

    private static float PointAabbDistSq(float x, float y, float z, float minX, float maxX, float minY, float maxY, float minZ, float maxZ)
    {
        float dx = x < minX ? minX - x : x > maxX ? x - maxX : 0f;
        float dy = y < minY ? minY - y : y > maxY ? y - maxY : 0f;
        float dz = z < minZ ? minZ - z : z > maxZ ? z - maxZ : 0f;
        return dx * dx + dy * dy + dz * dz;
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
            touch.LastMovementPain = 0.0;
            touch.Horny = 0.0;
            UpdatePrevVelocities(touch, ragdoll, view, partCount);
            return;
        }

        double hitPainAdded = 0.0;
        double accelPainAdded = 0.0;
        double pullPainAdded = 0.0;

        if (p.TouchStimulusDecaySeconds > 0.0 && touch.TouchStimulus > 0.0)
        {
            touch.TouchStimulus *= Math.Exp(-dt / p.TouchStimulusDecaySeconds);
            if (touch.TouchStimulus < 1e-6) touch.TouchStimulus = 0.0;
        }

        if (touch.Horny > 0.0)
        {
            touch.Horny = Math.Max(0.0, touch.Horny - p.HornyDecayRate * dt);
            if (touch.Horny < p.ZeroSnapEpsilon) touch.Horny = 0.0;
        }

        // 1. Contact hits -> Bruise (+ external Head Concussion & Brain blunt share) + acute TouchStimulus.
        Span<double> worstBlunt = stackalloc double[partCount];
        double worstHeadExternalBlunt = 0.0;
        double worstHeadExternalSpeed = 0.0;
        double worstHeadExternalImpulse = 0.0;
        var hits = facts.Hit;
        for (int i = 0; i < hits.Length; i++)
        {
            ref readonly var hit = ref hits[i];
            if (hit.ApproachSpeed < p.ImpactSpeedThreshold && hit.Impulse < p.ImpactImpulseThreshold) continue;

            double blunt = Math.Max(0.0, hit.ApproachSpeed - p.ImpactSpeedThreshold) * p.BluntSeverityPerSpeed
                         + Math.Max(0.0, hit.Impulse - p.ImpactImpulseThreshold) * p.BluntSeverityPerImpulse;
            if (p.MaxHitBluntSeverity > 0.0 && blunt > p.MaxHitBluntSeverity) blunt = p.MaxHitBluntSeverity;
            if (blunt <= 0.0) continue;

            int partA = ResolvePart(ragdoll, firstStableId, partCount, hit.LaneA, hit.StableIdA);
            int partB = ResolvePart(ragdoll, firstStableId, partCount, hit.LaneB, hit.StableIdB);
            bool selfCollision = partA >= 0 && partB >= 0;

            if (partA >= 0 && !physiology.IsPartSevered(partA) && tick >= touch.HitCooldownUntilTick[partA])
            {
                if (blunt > worstBlunt[partA]) worstBlunt[partA] = blunt;
                if (!selfCollision && partA == headPart)
                {
                    if (blunt > worstHeadExternalBlunt) worstHeadExternalBlunt = blunt;
                    if (hit.ApproachSpeed > worstHeadExternalSpeed) worstHeadExternalSpeed = hit.ApproachSpeed;
                    if (hit.Impulse > worstHeadExternalImpulse) worstHeadExternalImpulse = hit.Impulse;
                }
            }

            if (partB >= 0 && !physiology.IsPartSevered(partB) && tick >= touch.HitCooldownUntilTick[partB])
            {
                if (blunt > worstBlunt[partB]) worstBlunt[partB] = blunt;
                if (!selfCollision && partB == headPart)
                {
                    if (blunt > worstHeadExternalBlunt) worstHeadExternalBlunt = blunt;
                    if (hit.ApproachSpeed > worstHeadExternalSpeed) worstHeadExternalSpeed = hit.ApproachSpeed;
                    if (hit.Impulse > worstHeadExternalImpulse) worstHeadExternalImpulse = hit.Impulse;
                }
            }
        }

        long cooldownTicks = Math.Max(1L, (long)Math.Round(p.ImpactCooldownSeconds / dt));
        for (int part = 0; part < partCount; part++)
        {
            double blunt = worstBlunt[part];
            if (blunt <= 0.0) continue;

            touch.HitCooldownUntilTick[part] = tick + cooldownTicks;
            ApplyOuterBruise(physiology, physiologyPlan, stackOf, bruiseIndex, part, blunt);

            if (part == headPart && p.HeadConcussionThreshold > 0.0 && worstHeadExternalBlunt >= p.HeadConcussionThreshold)
            {
                double concussionSeverity = worstHeadExternalBlunt / p.HeadConcussionThreshold;
                if (p.MaxHitConcussionSeverity > 0.0 && concussionSeverity > p.MaxHitConcussionSeverity)
                    concussionSeverity = p.MaxHitConcussionSeverity;
                physiology.AfflictRecycling(concussionIndex, part, 0, concussionSeverity);
                int brainLayer = FindTissueLayer(physiologyPlan.Parts[stackOf[part]], "Brain");
                if (brainLayer >= 0)
                {
                    double brainDmg = worstHeadExternalBlunt * p.HeadBrainBluntShare;
                    if (worstHeadExternalSpeed >= p.HeadFatalSpeedThreshold && worstHeadExternalImpulse >= 25.0)
                        brainDmg = Math.Max(brainDmg, p.HeadFatalBrainSeverity);
                    if (brainDmg > 0.0)
                        physiology.AfflictRecycling(bruiseIndex, part, brainLayer, brainDmg);
                }
            }

            double hitPain = blunt * 0.45;
            hitPainAdded += hitPain;
            touch.TouchStimulus = Math.Min(p.MaxTouchStimulus, touch.TouchStimulus + hitPain);
        }

        // 2. Smoothed proper acceleration (dv/dt - g) -> violent-motion pain (free fall reads 0; 1-tick solver spikes are attenuated).
        double alpha = p.MotionFilterSeconds > 0.0 ? 1.0 - Math.Exp(-dt / p.MotionFilterSeconds) : 1.0;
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
                touch.EmaAccelX[part] += alpha * (ax - touch.EmaAccelX[part]);
                touch.EmaAccelY[part] += alpha * (ay - touch.EmaAccelY[part]);
                touch.EmaAccelZ[part] += alpha * (az - touch.EmaAccelZ[part]);
                double mag = Math.Sqrt(
                    touch.EmaAccelX[part] * touch.EmaAccelX[part]
                    + touch.EmaAccelY[part] * touch.EmaAccelY[part]
                    + touch.EmaAccelZ[part] * touch.EmaAccelZ[part]);
                double excess = mag - p.ViolentMotionAccelThreshold;
                if (excess > maxExcessAccel) maxExcessAccel = excess;
            }

            if (maxExcessAccel > 0.0 && p.ViolentMotionAccelScale > 0.0)
            {
                double add = (maxExcessAccel / p.ViolentMotionAccelScale) * 2.5 * dt;
                accelPainAdded = add;
                touch.TouchStimulus = Math.Min(p.MaxTouchStimulus, touch.TouchStimulus + add);
            }
        }

        // 3. Smoothed joint constraint force -> pull pain and sustained overload Tear.
        int jointCount = ragdoll.Plan.Joints.Count;
        double maxPullExcess = 0.0;
        for (int j = 0; j < jointCount; j++)
        {
            if (ragdoll.IsSevered(j))
            {
                touch.EmaJointForce[j] = 0.0;
                touch.PendingTear[j] = 0.0;
                continue;
            }
            int jLane = ragdoll.JointLane(j);
            float fx = view.JointConstraintForceX[jLane];
            float fy = view.JointConstraintForceY[jLane];
            float fz = view.JointConstraintForceZ[jLane];
            double force = Math.Sqrt(fx * fx + fy * fy + fz * fz);
            double emaForce = touch.EmaJointForce[j] + alpha * (force - touch.EmaJointForce[j]);
            touch.EmaJointForce[j] = emaForce;

            double painExcess = emaForce - p.PullPainForceBase;
            if (painExcess > maxPullExcess) maxPullExcess = painExcess;

            double tearThreshold = p.PullTearForceBase * p.JointTearMultiplier(ragdoll.Plan.Joints[j].Label);
            double tearExcess = emaForce - tearThreshold;
            bool overloaded = tearExcess > 0.0;
            if (overloaded)
                touch.PendingTear[j] += tearExcess * dt * p.TearSeverityPerNewtonSecond;

            double pending = touch.PendingTear[j];
            if (pending >= MinTearFlushSeverity || (!overloaded && pending > 0.0))
            {
                int childPart = ragdoll.Plan.Joints[j].Child;
                if (!physiology.IsPartSevered(childPart))
                {
                    int muscleLayer = FindTissueLayer(physiologyPlan.Parts[stackOf[childPart]], "Muscle");
                    int targetLayer = muscleLayer >= 0 ? muscleLayer : 0;
                    physiology.AfflictRecycling(tearIndex, childPart, targetLayer, pending);
                }
                touch.PendingTear[j] = 0.0;
            }
        }
        if (maxPullExcess > 0.0 && p.PullPainForceScale > 0.0)
        {
            double add = (maxPullExcess / p.PullPainForceScale) * 2.5 * dt;
            pullPainAdded = add;
            touch.TouchStimulus = Math.Min(p.MaxTouchStimulus, touch.TouchStimulus + add);
        }

        touch.LastMovementPain = hitPainAdded + accelPainAdded + pullPainAdded;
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
        if (n > 0) physiology.AfflictRecycling(bruiseIndex, part, layers[..n], severity / n);
    }

    private static int FindTissueLayer(PartTissuesDef partDef, string label)
    {
        for (int l = 0; l < partDef.Tissues.Count; l++)
        {
            if (partDef.Tissues[l].Label == label) return l;
        }
        return -1;
    }

    internal static int ResolvePart(Ragdoll ragdoll, ulong firstStableId, int partCount, int lane, ulong stableId)
    {
        if (stableId < firstStableId) return -1;
        ulong offset = stableId - firstStableId;
        if (offset >= (ulong)partCount) return -1;
        int part = (int)offset;
        return ragdoll.BodyLane(part) == lane ? part : -1;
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
