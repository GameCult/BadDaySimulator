using System;
using BadDay.Ymir;
using Godot;
using Ymir.Box3D;

namespace BadDay.Client;

public delegate ReadOnlySpan<StaticBloodPool> StaticBloodPoolsProvider();

/// <summary>
/// Draws the body's blood from Ymir's lanes and writes nothing back: one MultiMesh of the live fluid drops (a small box of side 2 x the
/// particle's radius) and one of the wet patches (a flat disc of the patch's radius, oriented along the support's surface normal, lifted along it,
/// and clamped to the body's footprint). Excluded supports (Fella parts and internal stool anchors) are skipped in world-disc rendering, while
/// hijacked floor/platform pools are drawn from <see cref="StaticPools"/>. The drawing is not scaled (lodur:ruling:bds-blood-gain-simulated):
/// the volume the physiology loses is scaled where the blood is emitted, and what is shown is what the world holds.
/// </summary>
public partial class BloodRenderer : Node3D
{
    /// <summary>A patch is a disc this thick (m), lifted this far (m) along the surface normal so it does not z-fight the surface it lies on.</summary>
    public const float PatchThickness = 0.004f, PatchLift = 0.003f;

    private readonly MultiMeshInstance3D _drops = Instances(new BoxMesh { Size = Vector3.One }, "Drops");
    private readonly MultiMeshInstance3D _patches = Instances(new CylinderMesh { TopRadius = 1f, BottomRadius = 1f, Height = 1f, RadialSegments = 8, Rings = 0 }, "Patches");

    private readonly System.Collections.Generic.List<Transform3D> _dropPoses = new(), _patchPoses = new();

    public Func<ulong, bool>? ExcludeWetBody { get; set; }
    public StaticBloodPoolsProvider? StaticPools { get; set; }

    /// <summary>The transforms the latest Sync gave the drops and the patches (a copy of what the MultiMeshes were told, display-only).</summary>
    public System.Collections.Generic.IReadOnlyList<Transform3D> Drops => _dropPoses;
    public System.Collections.Generic.IReadOnlyList<Transform3D> Patches => _patchPoses;

    /// <summary>Drops, wet/static patches drawn, and excluded wet lanes skipped by the latest <see cref="Sync"/>.</summary>
    public int DropCount { get; private set; }
    public int PatchCount { get; private set; }
    public int ExcludedWetCount { get; private set; }

    public override void _Ready()
    {
        var material = Look.Ps1(null, Look.Blood);
        foreach (var node in new[] { _drops, _patches })
        {
            node.MaterialOverride = material;
            node.Multimesh.CustomAabb = new Aabb(new Vector3(-50, -5, -50), new Vector3(100, 20, 100)); // instances move every frame: never culled on a stale box
        }
        AddChild(_drops);
        AddChild(_patches);
    }

    public void Sync(in Box3DSoaView view)
    {
        var live = view.ParticleLive;
        var phase = view.ParticlePhase;
        var radius = view.ParticleRadius;
        int drops = 0;
        for (int i = 0; i < live.Length; i++) if (live[i] != 0 && (phase[i] & Box3DSoaPhase.Fluid) != 0) drops++;
        Reserve(_drops.Multimesh, drops);
        _dropPoses.Clear();
        int d = 0;
        for (int i = 0; i < live.Length && d < drops; i++)
        {
            if (live[i] == 0 || (phase[i] & Box3DSoaPhase.Fluid) == 0) continue;
            var pose = new Transform3D(Basis.FromScale(Vector3.One * 2f * radius[i]), new Vector3(view.ParticleX[i], view.ParticleY[i], view.ParticleZ[i]));
            _dropPoses.Add(pose);
            _drops.Multimesh.SetInstanceTransform(d++, pose);
        }
        DropCount = drops;
        _drops.Multimesh.VisibleInstanceCount = drops;

        var wet = view.WetLive;
        var stableIds = view.StableId;
        var kinds = view.Kind;
        int excluded = 0;
        int wetPatches = 0;
        for (int i = 0; i < wet.Length; i++)
        {
            if (wet[i] == 0) continue;
            int body = view.WetBody[i];
            if (body >= 0 && (uint)body < (uint)stableIds.Length && ExcludeWetBody is { } ex && ex(stableIds[body]))
            {
                excluded++;
                continue;
            }
            wetPatches++;
        }
        ExcludedWetCount = excluded;

        var pools = StaticPools is { } provider ? provider() : default;
        int liveStaticPools = 0;
        for (int i = 0; i < pools.Length; i++)
        {
            if (FindSupportLane(in view, pools[i].SupportStableId, pools[i].SupportLane) >= 0)
                liveStaticPools++;
        }

        int totalPatches = wetPatches + liveStaticPools;
        Reserve(_patches.Multimesh, totalPatches);
        _patchPoses.Clear();
        int p = 0;
        for (int i = 0; i < wet.Length && p < wetPatches; i++)
        {
            if (wet[i] == 0) continue;
            int body = view.WetBody[i], particle = view.WetParticle[i];
            if (body >= 0 && (uint)body < (uint)stableIds.Length && ExcludeWetBody is { } ex && ex(stableIds[body]))
                continue;

            var local = new Vector3(view.WetX[i], view.WetY[i], view.WetZ[i]);
            float r = view.WetRadius[i];
            Vector3 at;
            Vector3 worldNormal = Vector3.Up;
            if (body >= 0)
            {
                var q = new Quaternion(view.RotationX[body], view.RotationY[body], view.RotationZ[body], view.RotationW[body]);
                at = new Vector3(view.PositionX[body], view.PositionY[body], view.PositionZ[body]) + q * local;
                var (localNormal, maxR) = SurfaceNormalAndFootprint((Box3DSoaKind)kinds[body], view.Size0[body], view.Size1[body], view.Size2[body], local);
                worldNormal = (q * localNormal).Normalized();
                r = MathF.Min(r, maxR);
            }
            else if (particle >= 0)
            {
                at = new Vector3(view.ParticleX[particle], view.ParticleY[particle], view.ParticleZ[particle]);
            }
            else
            {
                at = local;
            }

            var basis = AlignUp(worldNormal) * Basis.FromScale(new Vector3(r, PatchThickness, r));
            var pose = new Transform3D(basis, at + worldNormal * PatchLift);
            _patchPoses.Add(pose);
            _patches.Multimesh.SetInstanceTransform(p++, pose);
        }

        for (int i = 0; i < pools.Length && p < totalPatches; i++)
        {
            var pool = pools[i];
            int lane = FindSupportLane(in view, pool.SupportStableId, pool.SupportLane);
            if (lane < 0) continue;

            var q = new Quaternion(view.RotationX[lane], view.RotationY[lane], view.RotationZ[lane], view.RotationW[lane]);
            var local = new Vector3(pool.Lx, pool.Ly, pool.Lz);
            Vector3 at = new Vector3(view.PositionX[lane], view.PositionY[lane], view.PositionZ[lane]) + q * local;
            Vector3 worldNormal = (q * Vector3.Up).Normalized();
            float maxR = MathF.Min(view.Size0[lane], view.Size2[lane]);
            float r = MathF.Min(pool.Radius, maxR);
            var basis = AlignUp(worldNormal) * Basis.FromScale(new Vector3(r, PatchThickness, r));
            var pose = new Transform3D(basis, at + worldNormal * (PatchLift + 0.0005f));
            _patchPoses.Add(pose);
            _patches.Multimesh.SetInstanceTransform(p++, pose);
        }

        PatchCount = totalPatches;
        _patches.Multimesh.VisibleInstanceCount = totalPatches;
    }

    private static int FindSupportLane(in Box3DSoaView view, ulong stableId, int hintLane)
    {
        if (stableId == 0) return -1;
        var ids = view.StableId;
        var kinds = view.Kind;
        if ((uint)hintLane < (uint)ids.Length && ids[hintLane] == stableId && (Box3DSoaKind)kinds[hintLane] != Box3DSoaKind.Removed)
            return hintLane;
        for (int b = 0; b < ids.Length; b++)
        {
            if (ids[b] == stableId && (Box3DSoaKind)kinds[b] != Box3DSoaKind.Removed)
                return b;
        }
        return -1;
    }

    private static (Vector3 Normal, float MaxRadius) SurfaceNormalAndFootprint(Box3DSoaKind kind, float sx, float sy, float sz, Vector3 local)
    {
        switch (kind)
        {
            case Box3DSoaKind.Box:
            case Box3DSoaKind.StaticBox:
            {
                float dx = sx > 1e-6f ? MathF.Abs(MathF.Abs(local.X) - sx) : float.MaxValue;
                float dy = sy > 1e-6f ? MathF.Abs(MathF.Abs(local.Y) - sy) : float.MaxValue;
                float dz = sz > 1e-6f ? MathF.Abs(MathF.Abs(local.Z) - sz) : float.MaxValue;
                if (dy <= dx && dy <= dz)
                    return (local.Y >= 0f ? Vector3.Up : Vector3.Down, MathF.Min(sx, sz));
                if (dx <= dz)
                    return (local.X >= 0f ? Vector3.Right : Vector3.Left, MathF.Min(sy, sz));
                return (local.Z >= 0f ? Vector3.Back : Vector3.Forward, MathF.Min(sx, sy));
            }
            case Box3DSoaKind.Sphere:
                return (local.LengthSquared() > 1e-10f ? local.Normalized() : Vector3.Up, sx);
            case Box3DSoaKind.Capsule:
            {
                float cy = Math.Clamp(local.Y, -sy, sy);
                var radial = new Vector3(local.X, local.Y - cy, local.Z);
                return (radial.LengthSquared() > 1e-10f ? radial.Normalized() : Vector3.Up, sx);
            }
            default:
                return (Vector3.Up, float.MaxValue);
        }
    }

    private static Basis AlignUp(Vector3 normal)
    {
        if (normal.DistanceSquaredTo(Vector3.Up) < 1e-10f) return Basis.Identity;
        if (normal.DistanceSquaredTo(Vector3.Down) < 1e-10f) return new Basis(Vector3.Right, MathF.PI);
        Vector3 axis = Vector3.Up.Cross(normal).Normalized();
        float angle = MathF.Acos(Math.Clamp(Vector3.Up.Dot(normal), -1f, 1f));
        return new Basis(axis, angle);
    }

    /// <summary>Grows the multimesh's capacity (doubling) so <paramref name="count"/> instances fit; it never shrinks, and only the visible ones are drawn.</summary>
    private static void Reserve(MultiMesh mm, int count)
    {
        if (count <= mm.InstanceCount) return;
        mm.InstanceCount = Math.Max(count, Math.Max(16, mm.InstanceCount * 2));
    }

    private static MultiMeshInstance3D Instances(Mesh mesh, string name) => new()
    {
        Name = name,
        Multimesh = new MultiMesh { TransformFormat = MultiMesh.TransformFormatEnum.Transform3D, Mesh = mesh },
    };
}
