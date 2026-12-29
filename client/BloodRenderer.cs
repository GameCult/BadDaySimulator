using System;
using System.Collections.Generic;
using BadDay.Ymir;
using Godot;
using Ymir.Box3D;

namespace BadDay.Client;

public delegate ReadOnlySpan<BloodFilmNode> BloodFilmsProvider();
public delegate ReadOnlySpan<SurfaceBloodStain> SurfaceBloodStainsProvider();
public delegate ReadOnlySpan<BloodDrip> BloodDripsProvider();

/// <summary>
/// Draws all world/prop surface blood and falling blood particles from <see cref="Blood"/> and Ymir's live fluid lanes,
/// writing nothing back:
/// - <c>_stains</c>: flush object-local surface stains (<see cref="StainLift"/>, binary-alpha PS1 blotch, dried via <c>COLOR.a = 0</c>).
/// - <c>_films</c>: flush dynamic surface film nodes (<see cref="FilmLift"/>, flow-elongated, <c>COLOR.a = Freshness</c>).
/// - <c>_drops</c>: live Ymir fluid particles (velocity-stretched in flight, flattened below 0.15 m/s).
/// - <c>_drips</c>: ballistic drips detached from prop edges and curved undersides.
/// </summary>
public partial class BloodRenderer : Node3D
{
    /// <summary>Surface lifts (m) above the support face so flush quads never z-fight.</summary>
    public const float StainLift = 0.0012f;
    public const float FilmLift = 0.0018f;

    private readonly MultiMeshInstance3D _stains = Instances(new PlaneMesh { Size = new Vector2(2f, 2f) }, "Stains", useColors: true);
    private readonly MultiMeshInstance3D _films = Instances(new PlaneMesh { Size = new Vector2(2f, 2f) }, "Films", useColors: true);
    private readonly MultiMeshInstance3D _drops = Instances(new BoxMesh { Size = Vector3.One }, "Drops", useColors: false);
    private readonly MultiMeshInstance3D _drips = Instances(new BoxMesh { Size = Vector3.One }, "Drips", useColors: false);

    private readonly List<Transform3D> _dropPoses = new(), _patchPoses = new();

    public Func<ulong, bool>? ExcludeWetBody { get; set; }
    public BloodFilmsProvider? FilmNodes { get; set; }
    public SurfaceBloodStainsProvider? SurfaceStains { get; set; }
    public BloodDripsProvider? Drips { get; set; }

    /// <summary>The transforms the latest Sync gave the live drops and the flush surface stains/films (display-only).</summary>
    public IReadOnlyList<Transform3D> Drops => _dropPoses;
    public IReadOnlyList<Transform3D> Patches => _patchPoses;

    public int DropCount { get; private set; }
    public int StainCount { get; private set; }
    public int FilmCount { get; private set; }
    public int DripCount { get; private set; }
    public int PatchCount { get; private set; }
    public int ExcludedWetCount { get; private set; }

    public override void _Ready()
    {
        var stainMat = Look.Ps1(Look.BloodSplatTexture, Look.Blood, alpha: 0.88f);
        var filmMat = Look.Ps1(Look.BloodSplatTexture, Look.Blood, alpha: 0.94f);
        var dropMat = Look.Ps1(null, Look.Blood);

        _stains.MaterialOverride = stainMat;
        _films.MaterialOverride = filmMat;
        _drops.MaterialOverride = dropMat;
        _drips.MaterialOverride = dropMat;

        var bounds = new Aabb(new Vector3(-50, -5, -50), new Vector3(100, 20, 100));
        foreach (var node in new[] { _stains, _films, _drops, _drips })
        {
            node.Multimesh.CustomAabb = bounds; // instances move every frame: never culled on a stale box
            AddChild(node);
        }
    }

    public void Sync(in Box3DSoaView view)
    {
        SyncDrops(in view);
        SyncExcludedWetTally(in view);
        _patchPoses.Clear();
        SyncStains(in view);
        SyncFilms(in view);
        PatchCount = StainCount + FilmCount;
        SyncDrips();
    }

    private void SyncDrops(in Box3DSoaView view)
    {
        var live = view.ParticleLive;
        var phase = view.ParticlePhase;
        var radius = view.ParticleRadius;
        int drops = 0;
        for (int i = 0; i < live.Length; i++)
            if (live[i] != 0 && (phase[i] & Box3DSoaPhase.Fluid) != 0) drops++;

        Reserve(_drops.Multimesh, drops);
        _dropPoses.Clear();
        int d = 0;
        for (int i = 0; i < live.Length && d < drops; i++)
        {
            if (live[i] == 0 || (phase[i] & Box3DSoaPhase.Fluid) == 0) continue;
            float r = radius[i];
            var pos = new Vector3(view.ParticleX[i], view.ParticleY[i], view.ParticleZ[i]);
            var vel = new Vector3(view.ParticleVx[i], view.ParticleVy[i], view.ParticleVz[i]);
            float speed = vel.Length();
            Basis basis;
            if (speed < 0.15f)
            {
                basis = Basis.FromScale(new Vector3(2.2f * r, 0.9f * r, 2.2f * r));
            }
            else
            {
                Vector3 dir = vel / speed;
                float along = 2f * r * MathF.Min(4.5f, 1f + speed * 0.45f);
                float perp = 2f * r * 0.65f;
                basis = AlignUp(dir) * Basis.FromScale(new Vector3(perp, along, perp));
            }
            var pose = new Transform3D(basis, pos);
            _dropPoses.Add(pose);
            _drops.Multimesh.SetInstanceTransform(d++, pose);
        }
        DropCount = drops;
        _drops.Multimesh.VisibleInstanceCount = drops;
    }

    private void SyncExcludedWetTally(in Box3DSoaView view)
    {
        var wet = view.WetLive;
        var stableIds = view.StableId;
        int excluded = 0;
        for (int i = 0; i < wet.Length; i++)
        {
            if (wet[i] == 0) continue;
            int body = view.WetBody[i];
            if (body < 0 || (uint)body >= (uint)stableIds.Length || (ExcludeWetBody is { } ex && ex(stableIds[body])))
                excluded++;
        }
        ExcludedWetCount = excluded;
    }

    private void SyncStains(in Box3DSoaView view)
    {
        var stains = SurfaceStains is { } provider ? provider() : default;
        Reserve(_stains.Multimesh, stains.Length);
        int count = 0;
        for (int i = 0; i < stains.Length; i++)
        {
            ref readonly var st = ref stains[i];
            int lane = FindSupportLane(in view, st.SupportStableId, st.SupportLane);
            if (lane < 0) continue;

            var localPos = new Vector3(st.Lx, st.Ly, st.Lz);
            var localNormal = new Vector3(st.Nx, st.Ny, st.Nz).Normalized();
            var uLocal = new Vector3(st.Tx, st.Ty, st.Tz);
            float rU = st.RadiusU;
            float rV = st.RadiusV;
            if (MathF.Abs(rU - rV) <= 0.005f)
            {
                float yaw = (st.Seed & 255u) * (MathF.Tau / 256f);
                uLocal = RotateAround(uLocal, localNormal, yaw);
            }

            if (!BuildSurfaceTransform(in view, lane, localPos, localNormal, uLocal, rU, rV, StainLift, out var pose))
                continue;

            _patchPoses.Add(pose);
            _stains.Multimesh.SetInstanceTransform(count, pose);
            _stains.Multimesh.SetInstanceColor(count, new Color(1f, 1f, 1f, 0f)); // COLOR.a = 0 -> dried BloodStain
            count++;
        }
        StainCount = count;
        _stains.Multimesh.VisibleInstanceCount = count;
    }

    private void SyncFilms(in Box3DSoaView view)
    {
        var films = FilmNodes is { } provider ? provider() : default;
        Reserve(_films.Multimesh, films.Length);
        int count = 0;
        for (int i = 0; i < films.Length; i++)
        {
            ref readonly var f = ref films[i];
            int lane = FindSupportLane(in view, f.SupportStableId, f.SupportLane);
            if (lane < 0) continue;

            var localPos = new Vector3(f.Lx, f.Ly, f.Lz);
            var localNormal = new Vector3(f.Nx, f.Ny, f.Nz).Normalized();
            var localVel = new Vector3(f.Vx, f.Vy, f.Vz);
            float speed = localVel.Length();
            Vector3 uLocal = speed > 1e-4f
                ? localVel / speed
                : RotateAround(FallbackTangent(localNormal), localNormal, (f.Seed & 255u) * (MathF.Tau / 256f));
            float rV = f.Radius;
            float rU = rV * (1f + MathF.Min(1.6f, speed * 1.8f));

            if (!BuildSurfaceTransform(in view, lane, localPos, localNormal, uLocal, rU, rV, FilmLift, out var pose))
                continue;

            _patchPoses.Add(pose);
            _films.Multimesh.SetInstanceTransform(count, pose);
            _films.Multimesh.SetInstanceColor(count, new Color(1f, 1f, 1f, Math.Clamp(f.Freshness, 0f, 1f)));
            count++;
        }
        FilmCount = count;
        _films.Multimesh.VisibleInstanceCount = count;
    }

    private void SyncDrips()
    {
        var drips = Drips is { } provider ? provider() : default;
        Reserve(_drips.Multimesh, drips.Length);
        for (int i = 0; i < drips.Length; i++)
        {
            ref readonly var drip = ref drips[i];
            var pos = new Vector3(drip.Px, drip.Py, drip.Pz);
            var vel = new Vector3(drip.Vx, drip.Vy, drip.Vz);
            float speed = vel.Length();
            Vector3 dir = speed > 1e-4f ? vel / speed : Vector3.Down;
            float along = 2f * drip.Radius * Math.Clamp(1f + speed * 0.6f, 1f, 5f);
            float perp = 2f * drip.Radius * 0.55f;
            var basis = AlignUp(dir) * Basis.FromScale(new Vector3(perp, along, perp));
            _drips.Multimesh.SetInstanceTransform(i, new Transform3D(basis, pos));
        }
        DripCount = drips.Length;
        _drips.Multimesh.VisibleInstanceCount = drips.Length;
    }

    private static bool BuildSurfaceTransform(
        in Box3DSoaView view,
        int lane,
        Vector3 localPos,
        Vector3 localNormal,
        Vector3 uLocal,
        float rU,
        float rV,
        float lift,
        out Transform3D pose)
    {
        var kind = (Box3DSoaKind)view.Kind[lane];
        uLocal = (uLocal - localNormal * uLocal.Dot(localNormal));
        if (uLocal.LengthSquared() < 1e-8f)
            uLocal = FallbackTangent(localNormal);
        else
            uLocal = uLocal.Normalized();
        Vector3 vLocal = uLocal.Cross(localNormal).Normalized();
        uLocal = localNormal.Cross(vLocal).Normalized();

        if (kind is Box3DSoaKind.Box or Box3DSoaKind.StaticBox)
        {
            if (!ClipToBoxFace(view.Size0[lane], view.Size1[lane], view.Size2[lane],
                ref localPos, localNormal, uLocal, vLocal, ref rU, ref rV))
            {
                pose = Transform3D.Identity;
                return false;
            }
        }
        else if (kind is Box3DSoaKind.Sphere or Box3DSoaKind.Capsule)
        {
            float maxR = 0.35f * view.Size0[lane];
            if (maxR <= 1e-5f)
            {
                pose = Transform3D.Identity;
                return false;
            }
            rU = MathF.Min(rU, maxR);
            rV = MathF.Min(rV, maxR);
        }

        if (rU <= 1e-5f || rV <= 1e-5f)
        {
            pose = Transform3D.Identity;
            return false;
        }

        var q = new Quaternion(view.RotationX[lane], view.RotationY[lane], view.RotationZ[lane], view.RotationW[lane]);
        Vector3 worldPos = new Vector3(view.PositionX[lane], view.PositionY[lane], view.PositionZ[lane]) + q * localPos;
        Vector3 worldNormal = (q * localNormal).Normalized();
        Vector3 worldU = (q * uLocal).Normalized();
        Vector3 worldV = (q * vLocal).Normalized();
        var basis = new Basis(worldU * rU, worldNormal, worldV * rV);
        pose = new Transform3D(basis, worldPos + worldNormal * lift);
        return true;
    }

    private static bool ClipToBoxFace(
        float sx, float sy, float sz,
        ref Vector3 localPos,
        Vector3 localNormal,
        Vector3 uLocal,
        Vector3 vLocal,
        ref float rU,
        ref float rV)
    {
        float ax = MathF.Abs(localNormal.X), ay = MathF.Abs(localNormal.Y), az = MathF.Abs(localNormal.Z);
        if (ay >= ax && ay >= az)
        {
            if (sx <= 1e-5f || sz <= 1e-5f) return false;
            float extX = MathF.Abs(rU * uLocal.X) + MathF.Abs(rV * vLocal.X);
            float extZ = MathF.Abs(rU * uLocal.Z) + MathF.Abs(rV * vLocal.Z);
            float scale = 1f;
            if (extX > sx && extX > 1e-6f) scale = MathF.Min(scale, sx / extX);
            if (extZ > sz && extZ > 1e-6f) scale = MathF.Min(scale, sz / extZ);
            rU *= scale; rV *= scale; extX *= scale; extZ *= scale;
            localPos = new Vector3(
                Math.Clamp(localPos.X, -sx + extX, sx - extX),
                localNormal.Y >= 0f ? sy : -sy,
                Math.Clamp(localPos.Z, -sz + extZ, sz - extZ));
            return true;
        }
        if (ax >= az)
        {
            if (sy <= 1e-5f || sz <= 1e-5f) return false;
            float extY = MathF.Abs(rU * uLocal.Y) + MathF.Abs(rV * vLocal.Y);
            float extZ = MathF.Abs(rU * uLocal.Z) + MathF.Abs(rV * vLocal.Z);
            float scale = 1f;
            if (extY > sy && extY > 1e-6f) scale = MathF.Min(scale, sy / extY);
            if (extZ > sz && extZ > 1e-6f) scale = MathF.Min(scale, sz / extZ);
            rU *= scale; rV *= scale; extY *= scale; extZ *= scale;
            localPos = new Vector3(
                localNormal.X >= 0f ? sx : -sx,
                Math.Clamp(localPos.Y, -sy + extY, sy - extY),
                Math.Clamp(localPos.Z, -sz + extZ, sz - extZ));
            return true;
        }
        if (sx <= 1e-5f || sy <= 1e-5f) return false;
        float extX2 = MathF.Abs(rU * uLocal.X) + MathF.Abs(rV * vLocal.X);
        float extY2 = MathF.Abs(rU * uLocal.Y) + MathF.Abs(rV * vLocal.Y);
        float scale2 = 1f;
        if (extX2 > sx && extX2 > 1e-6f) scale2 = MathF.Min(scale2, sx / extX2);
        if (extY2 > sy && extY2 > 1e-6f) scale2 = MathF.Min(scale2, sy / extY2);
        rU *= scale2; rV *= scale2; extX2 *= scale2; extY2 *= scale2;
        localPos = new Vector3(
            Math.Clamp(localPos.X, -sx + extX2, sx - extX2),
            Math.Clamp(localPos.Y, -sy + extY2, sy - extY2),
            localNormal.Z >= 0f ? sz : -sz);
        return true;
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

    private static Vector3 FallbackTangent(Vector3 normal)
    {
        Vector3 refAxis = MathF.Abs(normal.Y) < 0.9f ? Vector3.Up : Vector3.Back;
        Vector3 t = refAxis.Cross(normal);
        return t.LengthSquared() > 1e-8f ? t.Normalized() : Vector3.Right;
    }

    private static Vector3 RotateAround(Vector3 v, Vector3 axis, float angle) =>
        v * MathF.Cos(angle) + axis.Cross(v) * MathF.Sin(angle) + axis * axis.Dot(v) * (1f - MathF.Cos(angle));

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

    private static MultiMeshInstance3D Instances(Mesh mesh, string name, bool useColors) => new()
    {
        Name = name,
        Multimesh = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = useColors,
            Mesh = mesh,
        },
    };
}
