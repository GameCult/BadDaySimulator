using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Lodur;
using Lodur.Body.Ymir;
using Ymir.Box3D;

namespace BadDay.Ymir;

/// <summary>Read-only blood state snapshot for sandbox rendering and HUD inspection.</summary>
public readonly record struct BloodView(
    int LiveDrops,
    int LiveCap,
    int WetCount,
    double TotalEmitted,
    double TotalBacklog,
    double TotalExpelled,
    double TotalExpelBacklog);

/// <summary>A blood stain mark in a ragdoll part's local frame (24 bytes).</summary>
public readonly record struct BloodStainMark(int Part, float Px, float Py, float Pz, float Radius, float Amount);

/// <summary>A static-surface blood pool captured when Ymir's body-contact rule hijacks a floor/platform drop onto a Fella or stool lane.</summary>
public readonly record struct StaticBloodPool(ulong SupportStableId, int SupportLane, float Lx, float Ly, float Lz, float Radius, float Volume);

/// <summary>
/// Content for the blood of a seated body: every number is a balance knob (ruling economy-numbers-are-sim-tuned-knobs).
/// <see cref="Gain"/> is how many times the real volume is drawn and spilled (ruling bds-blood-gain-simulated); the
/// drops are fluid particles of one size, <see cref="DropVolume"/> each.
/// </summary>
public sealed record BloodParameters
{
    /// <summary>Visible volume per real volume bled; the physiology's own blood volume is never scaled.</summary>
    public double Gain { get; init; } = 10.0;
    /// <summary>Drop radius in m; a drop's volume is (2 r)^3, as Ymir's Settle reads it (0.0125 m: 15.625 mL).</summary>
    public float DropRadius { get; init; } = 0.0125f;
    /// <summary>kg/m^3; a drop's mass is this times <see cref="DropVolume"/>.</summary>
    public double Density { get; init; } = 1060.0;
    /// <summary>m/s along the wound's normal, over the part's own velocity.</summary>
    public float ExitSpeed { get; init; } = 0.5f;
    /// <summary>m/s along an airway opening's outward normal: a cough's drops leave the mouth or nose at this speed (a balance knob).</summary>
    public float CoughSpeed { get; init; } = 3.0f;
    /// <summary>m/s along an airway opening's outward normal: what drains by gravity leaves at this speed (a balance knob).</summary>
    public float DrainSpeed { get; init; } = 0.2f;
    /// <summary>m/s: a supported drop slower than this is calm.</summary>
    public float SettleSpeed { get; init; } = 0.05f;
    /// <summary>Consecutive calm ticks before a drop settles into a wet patch.</summary>
    public int SettleTicks { get; init; } = 30;
    /// <summary>Fluid particle lanes: the most drops that are live at once (ruling ymir-fluid-live-cap-512).</summary>
    public int LiveCap { get; init; } = 512;
    /// <summary>Drops emitted over all wounds in one tick; the rest of the volume waits as backlog.</summary>
    public int MaxDropsPerTick { get; init; } = 8;
    /// <summary>Wet patch lanes.</summary>
    public int WetLanes { get; init; } = 256;
    /// <summary>The blood material's table index and its friction, viscosity and wet friction.</summary>
    public int Material { get; init; } = 1;
    // Sweep across 0.05f/0.10f/0.15f/0.20f/0.30f: <=0.20f fails LowerArm x5 drop speed cap (42-88 m/s vs 12 m/s) and 0.05f leaks carotid cut into airway (0.0059); 0.30f keeps peak live 69 and all blood/airway bounds green.
    public float Friction { get; init; } = 0.30f;
    public float Viscosity { get; init; } = 0.01f;
    public float WetFriction { get; init; } = 0.1f;
    public float WoundStainRadius { get; init; } = 0.09f;
    public float WoundStainAmount { get; init; } = 0.90f;
    public float DropStainRadius { get; init; } = 0.055f;
    public float DropStainAmount { get; init; } = 0.18f;
    public float StainMergeRadius { get; init; } = 0.04f;
    public int MaxStainMarks { get; init; } = 256;
    public int StaticPoolLanes { get; init; } = 256;

    /// <summary>Sets the blood material in <paramref name="world"/>: the one place the table entry is written, used by the seated body.</summary>
    public void ApplyTo(Box3DSoaWorld world) => world.SetMaterial(Material, Friction, viscosity: Viscosity, wetFriction: WetFriction);

    /// <summary>One drop's volume in m^3.</summary>
    public double DropVolume => Math.Pow(2.0 * DropRadius, 3.0);
}

/// <summary>
/// The blood of a <see cref="SeatedBody"/>, and the one writer of fluid particles and wet patches in BDS. Lodur's
/// physiology alone decides how much bleeds; this decides how that volume is drawn: each wound point gathers
/// <see cref="BloodParameters.Gain"/> times its part's bleed (shared by the part's points) as visible volume and sheds
/// it as drops of <see cref="BloodParameters.DropVolume"/> from where the wound is, carried by the part's pose, at most
/// <see cref="BloodParameters.MaxDropsPerTick"/> a tick; volume that cannot be shed yet waits as backlog and none is
/// dropped. After every step a drop that has rested on something for <see cref="BloodParameters.SettleTicks"/> ticks
/// settles into a wet patch, and the oldest supported drops settle until the live drops are at most LiveCap - MaxDropsPerTick, so
/// they stay under <see cref="BloodParameters.LiveCap"/>. A lane Settle frees cannot be taken before the next Step, so a cap-bound run sheds fewer drops
/// than it could (measured 50% of 8 a tick at saturation, 19268 of 38400 drops over 4800 ticks at SettleTicks 30; the rest waits as backlog, none is lost); a lethal bleed (2.5 drops a tick) never reaches it. Ymir never settles by itself; this is the policy.
/// Allocation-free once the wound points are open.
/// <para>
/// The airway trades liquid with the world through this too (<see cref="SeatedBody.Exchange"/> owns the ledger): <see cref="TakeLive"/> destroys the live drops a breath drew in at an
/// opening, and <see cref="Expel"/> gathers what the body coughed and drained at the lowest opening as world volume, never scaled by the gain. Each opening carries two expulsion points
/// (cough at <see cref="BloodParameters.CoughSpeed"/>, drain at <see cref="BloodParameters.DrainSpeed"/>) just outside its sensor sphere, so a drop is not read back the tick it is born; they shed
/// through the same loop as the wounds' points (speed per point, <see cref="BloodParameters.MaxDropsPerTick"/> shared, volume waiting as <see cref="ExpelBacklog"/>).
/// </para>
/// </summary>
public sealed class Blood
{
    private sealed class RagdollEntry
    {
        public readonly Ragdoll Ragdoll;
        public readonly int[] PointsOnPart;
        public readonly int[] ExpelPoint; // per airway opening: index of cough point, drain point at +1
        public readonly BloodStainMark[] Stains;
        public int StainCount;
        public readonly ulong StainToken;
        public int StainVersion;

        public RagdollEntry(Ragdoll ragdoll, int[] pointsOnPart, int[] expelPoint, int maxStainMarks, ulong stainToken)
        {
            Ragdoll = ragdoll;
            PointsOnPart = pointsOnPart;
            ExpelPoint = expelPoint;
            Stains = new BloodStainMark[maxStainMarks];
            StainToken = stainToken;
        }
    }

    private struct WoundPoint
    {
        public Ragdoll Owner;
        public int Part;
        public float Px, Py, Pz, Nx, Ny, Nz; // the part's frame
        public double Volume;                 // m^3 gathered and not yet shed: visible (the gain applied) at a wound, world volume at an expulsion point
        public float Speed;                   // m/s along the normal over the part's own velocity
        public bool Expel;                    // an airway expulsion point: gathers only through Expel, never a part's bleed or the gain
        public int Opening;                   // airway opening index when Expel is true
        public sbyte ExpelKind;               // -1 wound, 0 cough, 1 drain
    }

    internal const int MaxWoundPointsPerPart = 16;
    private const int SpiralSpots = 40;
    private static long _nextStainToken;
    private readonly Box3DSoaWorld _world;
    private readonly List<RagdollEntry> _ragdolls = new();
    private readonly List<ulong> _internalSupports = new();
    private readonly HashSet<ulong> _excludedStableIds = new();
    private int[] _laneOwnerIndex = Array.Empty<int>();
    private int[] _lanePart = Array.Empty<int>();
    private readonly StaticBloodPool[] _staticPools;
    private int _staticPoolCount;
    private readonly BloodParameters _p;
    private readonly double _dropVolume;
    private readonly float _mass;
    private readonly uint _phase;
    private WoundPoint[] _points = new WoundPoint[8];
    private int _pointCount, _cursor;
    // The live drops, oldest first.
    private readonly Box3DSoaParticleHandle[] _live;
    private readonly int[] _calm;
    private readonly bool[] _supported, _chosen;
    private int _liveCount;
    private readonly Box3DSoaParticleDesc[] _descs;
    private readonly Box3DSoaParticleHandle[] _created;
    private readonly Box3DSoaParticleHandle[] _settling;
    private readonly Box3DSoaParticleHandle[] _doomed;

    internal Blood(Box3DSoaWorld world, Ragdoll ragdoll, BloodParameters parameters)
        : this(world, parameters)
    {
        AddRagdoll(ragdoll);
    }

    internal Blood(Box3DSoaWorld world, BloodParameters parameters)
    {
        _world = world;
        _p = parameters;
        _staticPools = new StaticBloodPool[parameters.StaticPoolLanes];
        _dropVolume = parameters.DropVolume;
        _mass = (float)(parameters.Density * _dropVolume);
        _phase = Box3DSoaPhase.Of(1, fluid: true);
        _live = new Box3DSoaParticleHandle[parameters.LiveCap];
        _calm = new int[parameters.LiveCap];
        _supported = new bool[parameters.LiveCap];
        _chosen = new bool[parameters.LiveCap];
        _descs = new Box3DSoaParticleDesc[parameters.MaxDropsPerTick];
        _created = new Box3DSoaParticleHandle[parameters.MaxDropsPerTick];
        _settling = new Box3DSoaParticleHandle[parameters.LiveCap];
        _doomed = new Box3DSoaParticleHandle[parameters.LiveCap];
    }

    internal void AddRagdoll(Ragdoll ragdoll)
    {
        if (ragdoll is null) throw new ArgumentNullException(nameof(ragdoll));
        if (FindEntry(ragdoll) is not null) return;

        var pointsOnPart = new int[ragdoll.Plan.Parts.Count];
        var openings = ragdoll.Plan.AirwayOpenings;
        var expelPoint = new int[openings.Count];
        for (int k = 0; k < openings.Count; k++)
        {
            var (ox, oy, oz) = openings[k].Offset;
            float length = MathF.Sqrt(ox * ox + oy * oy + oz * oz);
            if (!(length > 0f)) throw new ArgumentException($"Airway opening {openings[k].Label} sits at its part's origin: it has no outward normal.");
            float outward = 1f + (openings[k].Radius + _p.DropRadius) / length;
            expelPoint[k] = _pointCount;
            for (int kind = 0; kind < 2; kind++)
            {
                AddPoint(new WoundPoint
                {
                    Owner = ragdoll,
                    Part = openings[k].Part,
                    Px = ox * outward,
                    Py = oy * outward,
                    Pz = oz * outward,
                    Nx = ox / length,
                    Ny = oy / length,
                    Nz = oz / length,
                    Speed = kind == 0 ? _p.CoughSpeed : _p.DrainSpeed,
                    Expel = true,
                    Opening = k,
                    ExpelKind = (sbyte)kind,
                });
            }
        }

        ulong token = (ulong)Interlocked.Increment(ref _nextStainToken);
        _ragdolls.Add(new RagdollEntry(ragdoll, pointsOnPart, expelPoint, _p.MaxStainMarks, token));
        RebuildLaneMap();
    }

    internal void AddInternalSupport(ulong stableId)
    {
        if (stableId == 0) return;
        if (!_internalSupports.Contains(stableId))
        {
            _internalSupports.Add(stableId);
            _excludedStableIds.Add(stableId);
        }
    }

    internal void RemoveInternalSupport(ulong stableId)
    {
        if (stableId == 0) return;
        if (_internalSupports.Remove(stableId))
            RebuildLaneMap();
    }

    internal void RemoveRagdoll(Ragdoll ragdoll)
    {
        int entryIndex = -1;
        for (int i = 0; i < _ragdolls.Count; i++)
        {
            if (ReferenceEquals(_ragdolls[i].Ragdoll, ragdoll)) { entryIndex = i; break; }
        }
        if (entryIndex < 0) return;

        _ragdolls.RemoveAt(entryIndex);
        int kept = 0;
        for (int i = 0; i < _pointCount; i++)
        {
            if (ReferenceEquals(_points[i].Owner, ragdoll)) continue;
            _points[kept++] = _points[i];
        }
        Array.Clear(_points, kept, _pointCount - kept);
        _pointCount = kept;
        _cursor = _pointCount > 0 ? _cursor % _pointCount : 0;
        RefreshExpelPoints();
        RebuildLaneMap();
    }

    internal void ClearWounds(Ragdoll ragdoll)
    {
        var entry = FindEntry(ragdoll);
        if (entry is null) return;

        Array.Clear(entry.PointsOnPart);
        Array.Clear(entry.Stains, 0, entry.StainCount);
        entry.StainCount = 0;
        entry.StainVersion++;
        int kept = 0;
        for (int i = 0; i < _pointCount; i++)
        {
            if (ReferenceEquals(_points[i].Owner, ragdoll))
            {
                if (!_points[i].Expel) continue;
                _points[i].Volume = 0.0;
            }
            _points[kept++] = _points[i];
        }
        Array.Clear(_points, kept, _pointCount - kept);
        _pointCount = kept;
        _cursor = _pointCount > 0 ? _cursor % _pointCount : 0;
        RefreshExpelPoints();
    }

    internal void Reset()
    {
        if (_liveCount > 0)
        {
            _world.DestroyParticles(_live.AsSpan(0, _liveCount));
            _liveCount = 0;
        }
        var v = _world.View;
        var wetLive = v.WetLive;
        var wetGen = v.WetGeneration;
        var wets = new List<Box3DSoaConstraintHandle>();
        for (int i = 0; i < wetLive.Length; i++)
        {
            if (wetLive[i] != 0)
                wets.Add(new Box3DSoaConstraintHandle(Box3DSoaConstraintType.Wet, i, wetGen[i]));
        }
        if (wets.Count > 0)
            _world.Remove(CollectionsMarshal.AsSpan(wets));

        Array.Clear(_points, 0, _pointCount);
        _pointCount = 0;
        _cursor = 0;
        _ragdolls.Clear();
        _internalSupports.Clear();
        _excludedStableIds.Clear();
        Array.Fill(_laneOwnerIndex, -1);
        Array.Fill(_lanePart, -1);
        Array.Clear(_staticPools, 0, _staticPoolCount);
        _staticPoolCount = 0;
        Emitted = 0.0;
        Expelled = 0.0;
    }

    private void RebuildLaneMap()
    {
        var v = _world.View;
        int cap = Math.Max(v.Capacity, v.Count);
        if (_laneOwnerIndex.Length < cap)
        {
            _laneOwnerIndex = new int[cap];
            _lanePart = new int[cap];
        }
        Array.Fill(_laneOwnerIndex, -1);
        Array.Fill(_lanePart, -1);
        _excludedStableIds.Clear();
        for (int i = 0; i < _internalSupports.Count; i++)
            _excludedStableIds.Add(_internalSupports[i]);

        var stableIds = v.StableId;
        for (int i = 0; i < _ragdolls.Count; i++)
        {
            var r = _ragdolls[i].Ragdoll;
            int parts = r.Plan.Parts.Count;
            for (int p = 0; p < parts; p++)
            {
                int lane = r.BodyLane(p);
                if ((uint)lane < (uint)_laneOwnerIndex.Length)
                {
                    _laneOwnerIndex[lane] = i;
                    _lanePart[lane] = p;
                    if ((uint)lane < (uint)stableIds.Length && stableIds[lane] != 0)
                        _excludedStableIds.Add(stableIds[lane]);
                }
            }
        }
    }

    private RagdollEntry? FindEntry(Ragdoll ragdoll)
    {
        for (int i = 0; i < _ragdolls.Count; i++)
        {
            if (ReferenceEquals(_ragdolls[i].Ragdoll, ragdoll)) return _ragdolls[i];
        }
        return null;
    }

    private void RefreshExpelPoints()
    {
        for (int i = 0; i < _pointCount; i++)
        {
            ref readonly var w = ref _points[i];
            if (w.Expel && w.ExpelKind == 0)
            {
                var entry = FindEntry(w.Owner);
                if (entry is not null) entry.ExpelPoint[w.Opening] = i;
            }
        }
    }

    private void AddPoint(in WoundPoint point)
    {
        if (_pointCount == _points.Length) Array.Resize(ref _points, _points.Length * 2);
        _points[_pointCount++] = point;
    }

    /// <summary>Visible volume (m^3) shed as drops so far, settled or live.</summary>
    public double Emitted { get; private set; }

    /// <summary>Visible volume (m^3) shed as drops by the expulsion points (what the body coughed and drained): part of <see cref="Emitted"/>, display only.</summary>
    public double Expelled { get; private set; }

    /// <summary>Visible volume (m^3) gathered at the wounds and not yet shed.</summary>
    public double Backlog { get { double b = 0.0; for (int i = 0; i < _pointCount; i++) if (!_points[i].Expel) b += _points[i].Volume; return b; } }

    /// <summary>World volume (m^3) coughed or drained and not yet shed as drops: display only.</summary>
    public double ExpelBacklog { get { double b = 0.0; for (int i = 0; i < _pointCount; i++) if (_points[i].Expel) b += _points[i].Volume; return b; } }

    /// <summary>Drops in the air or resting, not yet settled.</summary>
    public int Live => _liveCount;

    public BloodView Snapshot()
    {
        var wetLive = _world.View.WetLive;
        int wetCount = 0;
        for (int i = 0; i < wetLive.Length; i++)
        {
            if (wetLive[i] != 0) wetCount++;
        }
        return new BloodView(_liveCount, _p.LiveCap, wetCount, Emitted, Backlog, Expelled, ExpelBacklog);
    }

    /// <summary>Opens a wound point on <paramref name="part"/> of the first registered ragdoll, in the part's frame.</summary>
    internal void Open(int part, float px, float py, float pz, float nx, float ny, float nz) =>
        Open(_ragdolls[0].Ragdoll, part, px, py, pz, nx, ny, nz);

    /// <summary>Opens a wound point on <paramref name="part"/> of <paramref name="ragdoll"/>, in the part's frame; from now on it gathers its share of the part's bleed.</summary>
    internal void Open(Ragdoll ragdoll, int part, float px, float py, float pz, float nx, float ny, float nz, float? speed = null)
    {
        var entry = FindEntry(ragdoll) ?? throw new ArgumentException("Ragdoll is not registered with this Blood instance.", nameof(ragdoll));
        if ((uint)part >= (uint)entry.PointsOnPart.Length) throw new ArgumentOutOfRangeException(nameof(part));
        if (entry.PointsOnPart[part] < MaxWoundPointsPerPart)
        {
            AddPoint(new WoundPoint
            {
                Owner = ragdoll,
                Part = part,
                Px = px,
                Py = py,
                Pz = pz,
                Nx = nx,
                Ny = ny,
                Nz = nz,
                Speed = speed ?? _p.ExitSpeed,
                ExpelKind = -1,
            });
            entry.PointsOnPart[part]++;
        }
        RecordStain(entry, part, px, py, pz, _p.WoundStainRadius, _p.WoundStainAmount);
    }

    internal bool TryGetStains(Ragdoll ragdoll, out ulong token, out int version, out ReadOnlySpan<BloodStainMark> marks)
    {
        var entry = FindEntry(ragdoll);
        if (entry is null)
        {
            token = 0;
            version = 0;
            marks = default;
            return false;
        }
        token = entry.StainToken;
        version = entry.StainVersion;
        marks = entry.Stains.AsSpan(0, entry.StainCount);
        return true;
    }

    public bool IsExcludedWetSupport(ulong stableId) =>
        stableId != 0 && _excludedStableIds.Contains(stableId);

    public ReadOnlySpan<StaticBloodPool> StaticPools => _staticPools.AsSpan(0, _staticPoolCount);

    /// <summary>Gathers a tick's cough and drain (world m^3, the gain not applied) at <paramref name="opening"/>'s expulsion points on the first registered ragdoll.</summary>
    internal void Expel(int opening, double cough, double drain) =>
        Expel(_ragdolls[0].Ragdoll, opening, cough, drain);

    /// <summary>Gathers a tick's cough and drain (world m^3, the gain not applied) at <paramref name="opening"/>'s expulsion points on <paramref name="ragdoll"/>; they shed at the next <see cref="BeforeStep"/>.</summary>
    internal void Expel(Ragdoll ragdoll, int opening, double cough, double drain)
    {
        var entry = FindEntry(ragdoll) ?? throw new ArgumentException("Ragdoll is not registered with this Blood instance.", nameof(ragdoll));
        if ((uint)opening >= (uint)entry.ExpelPoint.Length) throw new ArgumentOutOfRangeException(nameof(opening));
        if (!(cough >= 0.0 && drain >= 0.0) || double.IsInfinity(cough + drain)) throw new ArgumentOutOfRangeException(nameof(cough), "A cough and a drain are finite volumes of 0 or more.");
        _points[entry.ExpelPoint[opening]].Volume += cough;
        _points[entry.ExpelPoint[opening] + 1].Volume += drain;
    }

    internal double TakeLive(double owed) => _ragdolls.Count > 0 ? TakeLive(_ragdolls[0].Ragdoll, owed) : 0.0;

    /// <summary>
    /// Destroys, oldest first, whole live drops whose centre lies inside an airway opening's sphere of <paramref name="ragdoll"/> while
    /// <paramref name="owed"/> is at least half a drop, so the volume the airway owes the world stays within half a drop of 0; returns the volume destroyed (m^3). Nothing is destroyed for an owed below half a drop.
    /// </summary>
    internal double TakeLive(Ragdoll ragdoll, double owed)
    {
        double half = 0.5 * _dropVolume;
        if (owed < half || _liveCount == 0) return 0.0;
        var v = _world.View;
        var openings = ragdoll.Plan.AirwayOpenings;
        int doomed = 0, kept = 0;
        for (int i = 0; i < _liveCount; i++)
        {
            bool take = false;
            if (owed >= half)
            {
                int lane = _live[i].Lane;
                for (int k = 0; k < openings.Count && !take; k++)
                {
                    var o = openings[k];
                    int body = ragdoll.BodyLane(o.Part);
                    new Quat(v.RotationX[body], v.RotationY[body], v.RotationZ[body], v.RotationW[body]).Rotate(o.Offset.X, o.Offset.Y, o.Offset.Z, out var cx, out var cy, out var cz);
                    float dx = v.ParticleX[lane] - (v.PositionX[body] + cx), dy = v.ParticleY[lane] - (v.PositionY[body] + cy), dz = v.ParticleZ[lane] - (v.PositionZ[body] + cz);
                    take = dx * dx + dy * dy + dz * dz <= o.Radius * o.Radius;
                }
            }
            if (take)
            {
                _doomed[doomed++] = _live[i];
                owed -= _dropVolume;
                continue;
            }
            _live[kept] = _live[i];
            _calm[kept] = _calm[i];
            kept++;
        }
        if (doomed == 0) return 0.0;
        _world.DestroyParticles(_doomed.AsSpan(0, doomed));
        _liveCount = kept;
        return doomed * _dropVolume;
    }

    internal void Accumulate(Ragdoll ragdoll, ReadOnlySpan<double> bleedPerPart, double dt)
    {
        if (bleedPerPart.IsEmpty) return;
        var entry = FindEntry(ragdoll);
        if (entry is null) return;
        for (int i = 0; i < _pointCount; i++)
        {
            ref var w = ref _points[i];
            if (ReferenceEquals(w.Owner, ragdoll) && !w.Expel && (uint)w.Part < (uint)bleedPerPart.Length && entry.PointsOnPart[w.Part] > 0)
                w.Volume += _p.Gain * bleedPerPart[w.Part] / entry.PointsOnPart[w.Part] * dt;
        }
    }

    /// <summary>Gathers this tick's volume from <paramref name="bleedPerPart"/> (real m^3/s per part, empty for none) and sheds what whole drops it makes, before the step.</summary>
    internal void BeforeStep(ReadOnlySpan<double> bleedPerPart, double dt)
    {
        if (!bleedPerPart.IsEmpty && _ragdolls.Count > 0)
            Accumulate(_ragdolls[0].Ragdoll, bleedPerPart, dt);
        if (_pointCount == 0) return;

        // A lane Settle freed is reusable only after the next Step, so the room is what the world says, not the cap alone.
        int budget = Math.Min(_p.MaxDropsPerTick, Math.Min(_world.FreeParticleSlots, _p.LiveCap - _liveCount));
        int n = 0;
        var v = _world.View;
        float r = _p.DropRadius;
        for (bool any = true; any && n < budget;)
        {
            any = false;
            for (int k = 0; k < _pointCount && n < budget; k++)
            {
                ref var w = ref _points[(_cursor + k) % _pointCount];
                if (w.Volume < _dropVolume) continue;

                const float MaxSpawnSpeed = 10.0f;
                int lane = w.Owner.BodyLane(w.Part);
                float bvx = v.VelocityX[lane], bvy = v.VelocityY[lane], bvz = v.VelocityZ[lane];
                if (bvx * bvx + bvy * bvy + bvz * bvz > MaxSpawnSpeed * MaxSpawnSpeed) continue;
                var q = new Quat(v.RotationX[lane], v.RotationY[lane], v.RotationZ[lane], v.RotationW[lane]);
                q.Rotate(w.Px, w.Py, w.Pz, out var px, out var py, out var pz);
                q.Rotate(w.Nx, w.Ny, w.Nz, out var nx, out var ny, out var nz);
                // Outside the surface at the picked point; when a live drop or one shed this tick is in the way (coincident cuts, a wound that sheds faster
                // than a drop leaves), at a free spot on the cut around the point (a spiral over the tangent plane, so a cut spreads), then outward. Overlapped
                // fluid blows up. A point with no free spot at all waits; its volume stays gathered.
                float lift = r + 0.002f;
                float bx = v.PositionX[lane] + px + nx * lift, by = v.PositionY[lane] + py + ny * lift, bz = v.PositionZ[lane] + pz + nz * lift;
                (float X, float Y, float Z) at = (bx, by, bz);
                bool clear = Clear(at, n, v);
                if (!clear)
                {
                    // The tangent basis: a deterministic pair across the normal.
                    float ax = MathF.Abs(ny) < 0.9f ? 0f : 1f, ay = MathF.Abs(ny) < 0.9f ? 1f : 0f;
                    float tx = -nz * ay, ty = nz * ax, tz = nx * ay - ny * ax; // n x axis
                    float tl = MathF.Sqrt(tx * tx + ty * ty + tz * tz);
                    tx /= tl; ty /= tl; tz /= tl;
                    float ux = ny * tz - nz * ty, uy = nz * tx - nx * tz, uz = nx * ty - ny * tx; // n x t
                    for (int spot = 1; spot <= SpiralSpots && !clear; spot++)
                    {
                        float angle = spot * 2.39996323f; // the golden angle
                        float radius = 1.8f * r * MathF.Sqrt(spot);
                        float c = MathF.Cos(angle) * radius, d = MathF.Sin(angle) * radius;
                        at = (bx + tx * c + ux * d, by + ty * c + uy * d, bz + tz * c + uz * d);
                        clear = Clear(at, n, v);
                    }
                    for (int step = 1; step <= 12 && !clear; step++)
                    {
                        at = (bx + nx * step * r, by + ny * step * r, bz + nz * step * r);
                        clear = Clear(at, n, v);
                    }
                }
                if (!clear) continue;
                w.Volume -= _dropVolume;
                if (w.Expel) Expelled += _dropVolume;
                any = true;
                const float MaxTangentialSpeed = 4.0f;
                float wx = v.AngularVelocityX[lane], wy = v.AngularVelocityY[lane], wz = v.AngularVelocityZ[lane];
                float rvx = wy * pz - wz * py;
                float rvy = wz * px - wx * pz;
                float rvz = wx * py - wy * px;
                float rvMag2 = rvx * rvx + rvy * rvy + rvz * rvz;
                if (rvMag2 > MaxTangentialSpeed * MaxTangentialSpeed)
                {
                    float scale = MaxTangentialSpeed / MathF.Sqrt(rvMag2);
                    rvx *= scale; rvy *= scale; rvz *= scale;
                }
                float vx = v.VelocityX[lane] + rvx + nx * w.Speed;
                float vy = v.VelocityY[lane] + rvy + ny * w.Speed;
                float vz = v.VelocityZ[lane] + rvz + nz * w.Speed;
                float vMag2 = vx * vx + vy * vy + vz * vz;
                if (vMag2 > MaxSpawnSpeed * MaxSpawnSpeed)
                {
                    float scale = MaxSpawnSpeed / MathF.Sqrt(vMag2);
                    vx *= scale; vy *= scale; vz *= scale;
                }
                var velocity = (vx, vy, vz);
                _descs[n++] = new Box3DSoaParticleDesc(at, _mass, r, _phase, (uint)_p.Material, velocity: velocity);
            }
        }
        _cursor = (_cursor + 1) % _pointCount;
        if (n == 0) return;

        _world.CreateParticles(_descs.AsSpan(0, n), _created.AsSpan(0, n));
        for (int i = 0; i < n; i++)
        {
            _live[_liveCount] = _created[i];
            _calm[_liveCount] = 0;
            _liveCount++;
        }
        Emitted += n * _dropVolume;
    }

    /// <summary>True when a drop at <paramref name="at"/> touches none of the live drops nor the <paramref name="placed"/> drops of this tick.</summary>
    private bool Clear((float X, float Y, float Z) at, int placed, Box3DSoaView v)
    {
        float min = 2f * _p.DropRadius * 0.999f;
        float min2 = min * min;
        for (int i = 0; i < placed; i++)
        {
            float dx = _descs[i].X - at.X, dy = _descs[i].Y - at.Y, dz = _descs[i].Z - at.Z;
            if (dx * dx + dy * dy + dz * dz < min2) return false;
        }
        var px = v.ParticleX; var py = v.ParticleY; var pz = v.ParticleZ;
        for (int i = 0; i < _liveCount; i++)
        {
            int lane = _live[i].Lane;
            float dx = px[lane] - at.X, dy = py[lane] - at.Y, dz = pz[lane] - at.Z;
            if (dx * dx + dy * dy + dz * dz < min2) return false;
        }
        return true;
    }

    /// <summary>Settles the drops that have come to rest, then the oldest supported ones until at most LiveCap - MaxDropsPerTick are live, after the step.</summary>
    internal void AfterStep()
    {
        if (_liveCount == 0) return;
        var v = _world.View;
        var support = v.SupportBody;
        var onParticle = v.SupportParticle;
        var vx = v.ParticleVx; var vy = v.ParticleVy; var vz = v.ParticleVz;
        var px = v.ParticleX; var py = v.ParticleY; var pz = v.ParticleZ;
        var bx = v.PositionX; var by = v.PositionY; var bz = v.PositionZ;
        var rx = v.RotationX; var ry = v.RotationY; var rz = v.RotationZ; var rw = v.RotationW;
        float slow2 = _p.SettleSpeed * _p.SettleSpeed;
        int settling = 0;
        for (int i = 0; i < _liveCount; i++)
        {
            int lane = _live[i].Lane;
            int supportLane = support[lane];
            if ((uint)supportLane < (uint)_laneOwnerIndex.Length)
            {
                int ownerIdx = _laneOwnerIndex[supportLane];
                if (ownerIdx >= 0)
                {
                    RotateInverse(
                        rx[supportLane], ry[supportLane], rz[supportLane], rw[supportLane],
                        px[lane] - bx[supportLane], py[lane] - by[supportLane], pz[lane] - bz[supportLane],
                        out float lx, out float ly, out float lz);
                    RecordStain(_ragdolls[ownerIdx], _lanePart[supportLane], lx, ly, lz, _p.DropStainRadius, _p.DropStainAmount);
                }
            }
            bool supported = supportLane >= 0 || onParticle[lane] >= 0;
            bool still = vx[lane] * vx[lane] + vy[lane] * vy[lane] + vz[lane] * vz[lane] < slow2;
            _calm[i] = supported && still ? _calm[i] + 1 : 0;
            _supported[i] = supported;
            _chosen[i] = supported && _calm[i] >= _p.SettleTicks;
            if (_chosen[i]) settling++;
        }
        int room = _p.LiveCap - _p.MaxDropsPerTick;
        for (int i = 0; i < _liveCount && _liveCount - settling > room; i++)
        {
            if (_chosen[i] || !_supported[i]) continue;
            _chosen[i] = true;
            settling++;
        }
        if (settling == 0) return;

        var stableIds = v.StableId;
        var radii = v.ParticleRadius;
        int s = 0, kept = 0;
        for (int i = 0; i < _liveCount; i++)
        {
            if (!_chosen[i]) continue;
            int lane = _live[i].Lane;
            int supportLane = support[lane];
            if ((uint)supportLane < (uint)stableIds.Length && IsExcludedWetSupport(stableIds[supportLane]))
                RecordStaticPool(in v, px[lane], py[lane], pz[lane], radii[lane]);
            _settling[s++] = _live[i];
        }
        _world.Settle(_settling.AsSpan(0, s));
        for (int i = 0; i < _liveCount; i++)
        {
            if (_chosen[i]) continue;
            _live[kept] = _live[i];
            _calm[kept] = _calm[i];
            kept++;
        }
        _liveCount = kept;
    }

    private void RecordStain(RagdollEntry entry, int part, float px, float py, float pz, float radius, float amount)
    {
        if (entry.Stains.Length == 0 || amount <= 0f || radius <= 0f) return;
        float merge2 = _p.StainMergeRadius * _p.StainMergeRadius;
        float clampedAmount = Math.Clamp(amount, 0f, 1f);
        for (int i = 0; i < entry.StainCount; i++)
        {
            var existing = entry.Stains[i];
            if (existing.Part != part) continue;
            float dx = existing.Px - px, dy = existing.Py - py, dz = existing.Pz - pz;
            if (dx * dx + dy * dy + dz * dz <= merge2)
            {
                float nextAmount = Math.Min(1f, existing.Amount + clampedAmount);
                float nextRadius = MathF.Max(existing.Radius, radius);
                if (nextAmount != existing.Amount || nextRadius != existing.Radius)
                {
                    entry.Stains[i] = existing with { Radius = nextRadius, Amount = nextAmount };
                    entry.StainVersion++;
                }
                return;
            }
        }
        if (entry.StainCount >= entry.Stains.Length) return;
        entry.Stains[entry.StainCount++] = default(BloodStainMark) with
        {
            Part = part,
            Px = px,
            Py = py,
            Pz = pz,
            Radius = radius,
            Amount = clampedAmount,
        };
        entry.StainVersion++;
    }

    private void RecordStaticPool(in Box3DSoaView v, float px, float py, float pz, float r)
    {
        if (_staticPools.Length == 0) return;
        var kinds = v.Kind;
        var stableIds = v.StableId;
        var posX = v.PositionX; var posY = v.PositionY; var posZ = v.PositionZ;
        var rotX = v.RotationX; var rotY = v.RotationY; var rotZ = v.RotationZ; var rotW = v.RotationW;
        var size0 = v.Size0; var size1 = v.Size1; var size2 = v.Size2;

        int bestBox = -1;
        ulong bestId = 0;
        float bestLx = 0f, bestSy = 0f, bestLz = 0f;
        float bestGap = float.MaxValue;
        int bodyCount = v.Count;
        for (int b = 0; b < bodyCount; b++)
        {
            if ((Box3DSoaKind)kinds[b] != Box3DSoaKind.StaticBox) continue;
            ulong bId = stableIds[b];
            if (bId == 0 || IsExcludedWetSupport(bId)) continue;
            float sx = size0[b], sy = size1[b], sz = size2[b];
            RotateInverse(rotX[b], rotY[b], rotZ[b], rotW[b], px - posX[b], py - posY[b], pz - posZ[b], out float lx, out float ly, out float lz);
            if (MathF.Abs(ly - sy) <= r + 0.015f && MathF.Abs(lx) <= sx && MathF.Abs(lz) <= sz)
            {
                float gap = MathF.Abs(ly - (sy + r));
                if (gap < bestGap)
                {
                    bestGap = gap;
                    bestBox = b;
                    bestId = bId;
                    bestLx = lx;
                    bestSy = sy;
                    bestLz = lz;
                }
            }
        }
        if (bestBox < 0) return;

        float dropVol = (float)_dropVolume;
        int into = -1;
        int nearest = -1;
        float nearestD2 = float.MaxValue;
        for (int i = 0; i < _staticPoolCount; i++)
        {
            var pool = _staticPools[i];
            if (pool.SupportStableId != bestId) continue;
            float dx = bestLx - pool.Lx, dy = bestSy - pool.Ly, dz = bestLz - pool.Lz;
            float d2 = dx * dx + dy * dy + dz * dz;
            if (d2 <= pool.Radius * pool.Radius && into < 0)
                into = i;
            if (d2 < nearestD2)
            {
                nearestD2 = d2;
                nearest = i;
            }
        }

        if (into < 0 && _staticPoolCount < _staticPools.Length)
        {
            float rad = MathF.Sqrt(dropVol / (MathF.PI * 0.001f));
            _staticPools[_staticPoolCount++] = default(StaticBloodPool) with
            {
                SupportStableId = bestId,
                SupportLane = bestBox,
                Lx = bestLx,
                Ly = bestSy,
                Lz = bestLz,
                Radius = rad,
                Volume = dropVol,
            };
            return;
        }

        if (into < 0) into = nearest;
        if (into >= 0)
        {
            var existing = _staticPools[into];
            float vol = existing.Volume + dropVol;
            float rad = MathF.Sqrt(vol / (MathF.PI * 0.001f));
            _staticPools[into] = existing with { SupportLane = bestBox, Volume = vol, Radius = rad };
        }
    }

    private static void RotateInverse(float qx, float qy, float qz, float qw, float vx, float vy, float vz, out float rx, out float ry, out float rz)
    {
        float cx = -qx, cy = -qy, cz = -qz;
        float tx = 2f * (cy * vz - cz * vy);
        float ty = 2f * (cz * vx - cx * vz);
        float tz = 2f * (cx * vy - cy * vx);
        rx = vx + qw * tx + (cy * tz - cz * ty);
        ry = vy + qw * ty + (cz * tx - cx * tz);
        rz = vz + qw * tz + (cx * ty - cy * tx);
    }
}
