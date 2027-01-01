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

/// <summary>A dynamic surface blood film node in its support body's local frame.</summary>
public readonly record struct BloodFilmNode(
    ulong SupportStableId,
    int SupportLane,
    float Lx, float Ly, float Lz,
    float Nx, float Ny, float Nz,
    float Vx, float Vy, float Vz,
    float Volume,
    float Radius,
    float Age,
    float Freshness,
    uint Seed);

/// <summary>A persistent object-local surface blood stain in its support body's local frame.</summary>
public readonly record struct SurfaceBloodStain(
    ulong SupportStableId,
    int SupportLane,
    float Lx, float Ly, float Lz,
    float Nx, float Ny, float Nz,
    float Tx, float Ty, float Tz,
    float RadiusU,
    float RadiusV,
    float Amount,
    uint Seed);

/// <summary>A falling ballistic blood drip detached from a surface edge or underside.</summary>
public readonly record struct BloodDrip(
    float Px, float Py, float Pz,
    float Vx, float Vy, float Vz,
    float Volume,
    float Radius,
    ulong IgnoreStableId,
    float Age);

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
    public int FilmLanes { get; init; } = 512;
    public int SurfaceStainLanes { get; init; } = 768;
    public int DripLanes { get; init; } = 256;
    public float FilmHeight { get; init; } = 0.002f;
    public float MaxFilmNodeRadius { get; init; } = 0.14f;
    public float FilmDrag { get; init; } = 6.0f;
    public float FilmYieldAccel { get; init; } = 0.25f;
    public float FilmSpreadAccel { get; init; } = 2.8f;
    public float FilmStainMergeRadius { get; init; } = 0.035f;
    public float MaxFilmNodeVolumeFactor { get; init; } = 4.0f;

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
    private const int HashBuckets = 256;
    private const float HashCellSize = 0.12f;
    private static long _nextStainToken;
    private readonly Box3DSoaWorld _world;
    private readonly List<RagdollEntry> _ragdolls = new();
    private readonly List<ulong> _internalSupports = new();
    private readonly HashSet<ulong> _excludedStableIds = new();
    private int[] _laneOwnerIndex = Array.Empty<int>();
    private int[] _lanePart = Array.Empty<int>();
    private readonly StaticBloodPool[] _staticPools;
    private int _staticPoolCount;
    private readonly BloodFilmNode[] _film;
    private readonly SurfaceBloodStain[] _surfaceStains;
    private readonly BloodDrip[] _drips;
    private readonly int[] _hashHead = new int[HashBuckets];
    private readonly int[] _hashNext;
    private readonly int[] _stainHashHead = new int[HashBuckets];
    private readonly int[] _stainHashNext;
    private int _filmCount, _surfaceStainCount, _dripCount, _stainReplaceCursor;
    private uint _filmSpawnOrdinal;
    private readonly BloodParameters _p;
    private readonly double _dropVolume;
    private readonly float _mass;
    private readonly uint _phase;
    private WoundPoint[] _points = new WoundPoint[8];
    private int _pointCount, _cursor;
    // The live drops, oldest first.
    private readonly Box3DSoaParticleHandle[] _live;
    private readonly int[] _calm;
    private readonly ulong[] _contactedPropStableId;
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
        _film = new BloodFilmNode[parameters.FilmLanes];
        _surfaceStains = new SurfaceBloodStain[parameters.SurfaceStainLanes];
        _drips = new BloodDrip[parameters.DripLanes];
        _hashNext = new int[parameters.FilmLanes];
        _stainHashNext = new int[parameters.SurfaceStainLanes];
        Array.Fill(_hashHead, -1);
        Array.Fill(_hashNext, -1);
        Array.Fill(_stainHashHead, -1);
        Array.Fill(_stainHashNext, -1);
        _dropVolume = parameters.DropVolume;
        _mass = (float)(parameters.Density * _dropVolume);
        _phase = Box3DSoaPhase.Of(1, fluid: true);
        _live = new Box3DSoaParticleHandle[parameters.LiveCap];
        _calm = new int[parameters.LiveCap];
        _contactedPropStableId = new ulong[parameters.LiveCap];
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
        Array.Clear(_contactedPropStableId, 0, _contactedPropStableId.Length);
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
        Array.Clear(_film, 0, _filmCount);
        _filmCount = 0;
        Array.Clear(_surfaceStains, 0, _surfaceStainCount);
        _surfaceStainCount = 0;
        Array.Clear(_drips, 0, _dripCount);
        _dripCount = 0;
        Array.Fill(_hashHead, -1);
        Array.Fill(_hashNext, -1);
        Array.Fill(_stainHashHead, -1);
        Array.Fill(_stainHashNext, -1);
        _filmSpawnOrdinal = 0;
        _stainReplaceCursor = 0;
        Emitted = 0.0;
        Expelled = 0.0;
    }

    /// <summary>Removes all film nodes, surface stains, and static pool entries attached to <paramref name="stableId"/>.</summary>
    internal void RemoveSupport(ulong stableId)
    {
        if (stableId == 0) return;
        int keptFilm = 0;
        for (int i = 0; i < _filmCount; i++)
        {
            if (_film[i].SupportStableId != stableId)
                _film[keptFilm++] = _film[i];
        }
        if (keptFilm < _filmCount)
        {
            Array.Clear(_film, keptFilm, _filmCount - keptFilm);
            _filmCount = keptFilm;
        }

        int keptStains = 0;
        for (int i = 0; i < _surfaceStainCount; i++)
        {
            if (_surfaceStains[i].SupportStableId != stableId)
                _surfaceStains[keptStains++] = _surfaceStains[i];
        }
        if (keptStains < _surfaceStainCount)
        {
            Array.Clear(_surfaceStains, keptStains, _surfaceStainCount - keptStains);
            _surfaceStainCount = keptStains;
            RebuildStainHash();
        }

        int keptPools = 0;
        for (int i = 0; i < _staticPoolCount; i++)
        {
            if (_staticPools[i].SupportStableId != stableId)
                _staticPools[keptPools++] = _staticPools[i];
        }
        if (keptPools < _staticPoolCount)
        {
            Array.Clear(_staticPools, keptPools, _staticPoolCount - keptPools);
            _staticPoolCount = keptPools;
        }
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
    public ReadOnlySpan<BloodFilmNode> FilmNodes => _film.AsSpan(0, _filmCount);
    public ReadOnlySpan<SurfaceBloodStain> SurfaceStains => _surfaceStains.AsSpan(0, _surfaceStainCount);
    public ReadOnlySpan<BloodDrip> Drips => _drips.AsSpan(0, _dripCount);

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
            _contactedPropStableId[kept] = _contactedPropStableId[i];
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
                float nl = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
                if (nl <= 1e-6f) { nx = 0f; ny = 1f; nz = 0f; }
                else if (MathF.Abs(nl - 1f) > 1e-3f) { nx /= nl; ny /= nl; nz /= nl; }
                // Outside the surface at the picked point; when a live drop or one shed this tick is in the way (coincident cuts, a wound that sheds faster
                // than a drop leaves), at a free spot on the cut around the point (a spiral over the tangent plane, so a cut spreads), then outward. Overlapped
                // fluid blows up. A point with no free spot at all waits; its volume stays gathered.
                float lift = r + 0.002f;
                float bx = v.PositionX[lane] + px + nx * lift, by = v.PositionY[lane] + py + ny * lift, bz = v.PositionZ[lane] + pz + nz * lift;
                (float X, float Y, float Z) at = (bx, by, bz);
                bool clear = Clear(at, n, v);
                if (!clear)
                {
                    // The tangent basis: a deterministic pair across the unit normal.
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
            _contactedPropStableId[_liveCount] = 0;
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

    /// <summary>Settles the drops that have come to rest, then the oldest supported ones until at most LiveCap - MaxDropsPerTick are live, and advances surface films and drips.</summary>
    internal void AfterStep(double dt)
    {
        var v = _world.View;
        if (_liveCount > 0)
        {
            var support = v.SupportBody;
            var onParticle = v.SupportParticle;
            var vx = v.ParticleVx; var vy = v.ParticleVy; var vz = v.ParticleVz;
            var px = v.ParticleX; var py = v.ParticleY; var pz = v.ParticleZ;
            var bx = v.PositionX; var by = v.PositionY; var bz = v.PositionZ;
            var rx = v.RotationX; var ry = v.RotationY; var rz = v.RotationZ; var rw = v.RotationW;
            var stableIds = v.StableId;
            var kinds = v.Kind;
            var size0 = v.Size0; var size1 = v.Size1; var size2 = v.Size2;
            var radii = v.ParticleRadius;
            var gW = _world.Gravity;
            float gMag = MathF.Sqrt(gW.X * gW.X + gW.Y * gW.Y + gW.Z * gW.Z);
            float slow2 = _p.SettleSpeed * _p.SettleSpeed;
            int settling = 0;

            for (int i = 0; i < _liveCount; i++)
            {
                int lane = _live[i].Lane;
                int supportLane = support[lane];
                if ((uint)supportLane < (uint)_laneOwnerIndex.Length && _laneOwnerIndex[supportLane] >= 0)
                {
                    int ownerIdx = _laneOwnerIndex[supportLane];
                    RotateInverse(
                        rx[supportLane], ry[supportLane], rz[supportLane], rw[supportLane],
                        px[lane] - bx[supportLane], py[lane] - by[supportLane], pz[lane] - bz[supportLane],
                        out float lx, out float ly, out float lz);
                    RecordStain(_ragdolls[ownerIdx], _lanePart[supportLane], lx, ly, lz, _p.DropStainRadius, _p.DropStainAmount);
                }
                else if ((uint)supportLane < (uint)v.Count)
                {
                    ulong sid = stableIds[supportLane];
                    if (sid != 0 && sid != 1 && !IsExcludedWetSupport(sid))
                    {
                        var kind = (Box3DSoaKind)kinds[supportLane];
                        if (kind is Box3DSoaKind.Box or Box3DSoaKind.StaticBox or Box3DSoaKind.Sphere or Box3DSoaKind.Capsule)
                        {
                            RotateInverse(
                                rx[supportLane], ry[supportLane], rz[supportLane], rw[supportLane],
                                px[lane] - bx[supportLane], py[lane] - by[supportLane], pz[lane] - bz[supportLane],
                                out float lx, out float ly, out float lz);
                            ProjectToBodySurface(kind, size0[supportLane], size1[supportLane], size2[supportLane],
                                lx, ly, lz, out float plx, out float ply, out float plz, out float nlx, out float nly, out float nlz, out _);
                            RotateInverse(
                                rx[supportLane], ry[supportLane], rz[supportLane], rw[supportLane],
                                vx[lane] - v.VelocityX[supportLane], vy[lane] - v.VelocityY[supportLane], vz[lane] - v.VelocityZ[supportLane],
                                out float vlx, out float vly, out float vlz);
                            ProjectTangent(vlx, vly, vlz, nlx, nly, nlz, out float tlx, out float tly, out float tlz, out float vTang);
                            float baseR = MathF.Max(0.025f, radii[lane] * 2.2f);
                            float rU = MathF.Min(_p.MaxFilmNodeRadius, baseR * (1f + MathF.Min(1.5f, vTang * 0.4f)));
                            AddSurfaceStain(sid, supportLane, plx, ply, plz, nlx, nly, nlz, tlx, tly, tlz, rU, baseR, 0.28f, HashSeed(++_filmSpawnOrdinal));

                            if (_contactedPropStableId[i] != sid)
                            {
                                Rotate(rx[supportLane], ry[supportLane], rz[supportLane], rw[supportLane], nlx, nly, nlz, out float wnx, out float wny, out float wnz);
                                float upDot = gMag > 1e-4f ? -(wnx * gW.X + wny * gW.Y + wnz * gW.Z) / gMag : wny;
                                if (upDot < 0.95f || kind is Box3DSoaKind.Sphere or Box3DSoaKind.Capsule)
                                {
                                    _contactedPropStableId[i] = sid;
                                    AddFilmNode(sid, supportLane, plx, ply, plz, nlx, nly, nlz, tlx * vTang, tly * vTang, tlz * vTang, (float)(0.6 * _dropVolume));
                                }
                            }
                        }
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

            if (settling > 0)
            {
                int s = 0, kept = 0;
                for (int i = 0; i < _liveCount; i++)
                {
                    if (!_chosen[i]) continue;
                    int lane = _live[i].Lane;
                    int supportLane = support[lane];
                    if ((uint)supportLane < (uint)stableIds.Length && IsExcludedWetSupport(stableIds[supportLane]))
                        RecordStaticPool(in v, supportLane, px[lane], py[lane], pz[lane], radii[lane]);

                    if (ResolveDropSurface(in v, supportLane, px[lane], py[lane], pz[lane], radii[lane], staticBoxOnly: false,
                        out int resLane, out ulong resId, out float lx, out float ly, out float lz, out float nlx, out float nly, out float nlz))
                    {
                        RotateInverse(
                            rx[resLane], ry[resLane], rz[resLane], rw[resLane],
                            vx[lane] - v.VelocityX[resLane], vy[lane] - v.VelocityY[resLane], vz[lane] - v.VelocityZ[resLane],
                            out float vlx, out float vly, out float vlz);
                        ProjectTangent(vlx, vly, vlz, nlx, nly, nlz, out float tlx, out float tly, out float tlz, out float vTang);
                        float vol = (float)_dropVolume;
                        float rad = MathF.Min(_p.MaxFilmNodeRadius, MathF.Sqrt(vol / (MathF.PI * _p.FilmHeight)));
                        AddFilmNode(resId, resLane, lx, ly, lz, nlx, nly, nlz, tlx * vTang, tly * vTang, tlz * vTang, vol);
                        AddSurfaceStain(resId, resLane, lx, ly, lz, nlx, nly, nlz, tlx, tly, tlz, rad, rad, 0.65f, HashSeed(++_filmSpawnOrdinal));
                    }
                    _settling[s++] = _live[i];
                }
                _world.Settle(_settling.AsSpan(0, s));
                for (int i = 0; i < _liveCount; i++)
                {
                    if (_chosen[i]) continue;
                    _live[kept] = _live[i];
                    _calm[kept] = _calm[i];
                    _contactedPropStableId[kept] = _contactedPropStableId[i];
                    kept++;
                }
                _liveCount = kept;
            }
        }

        if (dt > 0.0)
            StepFilmAndDrips((float)dt, in v);
    }

    private void RecordStain(RagdollEntry entry, int part, float px, float py, float pz, float radius, float amount)
    {
        if (entry.Stains.Length == 0 || amount <= 0f || radius <= 0f) return;
        float merge2 = _p.StainMergeRadius * _p.StainMergeRadius;
        float clampedAmount = Math.Clamp(amount, 0f, 1f);
        int nearestSamePart = -1;
        float nearestSamePartD2 = float.MaxValue;
        int faintestIdx = 0;
        float faintestAmount = float.MaxValue;

        for (int i = 0; i < entry.StainCount; i++)
        {
            var existing = entry.Stains[i];
            if (existing.Amount < faintestAmount)
            {
                faintestAmount = existing.Amount;
                faintestIdx = i;
            }
            if (existing.Part != part) continue;
            float dx = existing.Px - px, dy = existing.Py - py, dz = existing.Pz - pz;
            float d2 = dx * dx + dy * dy + dz * dz;
            if (d2 <= merge2)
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
            if (d2 < nearestSamePartD2)
            {
                nearestSamePartD2 = d2;
                nearestSamePart = i;
            }
        }

        if (entry.StainCount >= entry.Stains.Length)
        {
            if (nearestSamePart >= 0)
            {
                var existing = entry.Stains[nearestSamePart];
                float nextAmount = Math.Min(1f, existing.Amount + clampedAmount);
                float nextRadius = MathF.Min(0.20f, MathF.Max(existing.Radius, radius) + radius * 0.25f);
                if (nextAmount != existing.Amount || nextRadius != existing.Radius)
                {
                    entry.Stains[nearestSamePart] = existing with { Radius = nextRadius, Amount = nextAmount };
                    entry.StainVersion++;
                }
                return;
            }
            entry.Stains[faintestIdx] = new BloodStainMark(part, px, py, pz, radius, clampedAmount);
            entry.StainVersion++;
            return;
        }

        entry.Stains[entry.StainCount++] = new BloodStainMark(part, px, py, pz, radius, clampedAmount);
        entry.StainVersion++;
    }

    private void RecordStaticPool(in Box3DSoaView v, int supportLane, float px, float py, float pz, float r)
    {
        if (_staticPools.Length == 0) return;
        if (!ResolveDropSurface(in v, supportLane, px, py, pz, r, staticBoxOnly: true,
            out int bestBox, out ulong bestId, out float bestLx, out float bestSy, out float bestLz, out _, out _, out _))
            return;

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
            _staticPools[_staticPoolCount++] = new StaticBloodPool(bestId, bestBox, bestLx, bestSy, bestLz, rad, dropVol);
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

    private bool ResolveDropSurface(
        in Box3DSoaView v,
        int supportLane,
        float px, float py, float pz, float r,
        bool staticBoxOnly,
        out int resolvedLane,
        out ulong resolvedStableId,
        out float lx, out float ly, out float lz,
        out float nlx, out float nly, out float nlz)
    {
        var kinds = v.Kind;
        var stableIds = v.StableId;
        var posX = v.PositionX; var posY = v.PositionY; var posZ = v.PositionZ;
        var rotX = v.RotationX; var rotY = v.RotationY; var rotZ = v.RotationZ; var rotW = v.RotationW;
        var size0 = v.Size0; var size1 = v.Size1; var size2 = v.Size2;

        if ((uint)supportLane < (uint)v.Count)
        {
            ulong sid = stableIds[supportLane];
            var kind = (Box3DSoaKind)kinds[supportLane];
            if (sid != 0 && !IsExcludedWetSupport(sid) &&
                (!staticBoxOnly ? kind is Box3DSoaKind.Box or Box3DSoaKind.StaticBox or Box3DSoaKind.Sphere or Box3DSoaKind.Capsule
                                : kind == Box3DSoaKind.StaticBox))
            {
                RotateInverse(rotX[supportLane], rotY[supportLane], rotZ[supportLane], rotW[supportLane],
                    px - posX[supportLane], py - posY[supportLane], pz - posZ[supportLane],
                    out float slx, out float sly, out float slz);
                ProjectToBodySurface(kind, size0[supportLane], size1[supportLane], size2[supportLane],
                    slx, sly, slz, out lx, out ly, out lz, out nlx, out nly, out nlz, out _);
                if (!staticBoxOnly || nly > 0.5f)
                {
                    resolvedLane = supportLane;
                    resolvedStableId = sid;
                    return true;
                }
            }
        }

        int bestBody = -1;
        ulong bestId = 0;
        float bestLx = 0f, bestLy = 0f, bestLz = 0f;
        float bestNlx = 0f, bestNly = 1f, bestNlz = 0f;
        float bestGap = float.MaxValue;
        int bodyCount = v.Count;

        for (int b = 0; b < bodyCount; b++)
        {
            var kind = (Box3DSoaKind)kinds[b];
            if (staticBoxOnly)
            {
                if (kind != Box3DSoaKind.StaticBox) continue;
            }
            else if (kind is not (Box3DSoaKind.StaticBox or Box3DSoaKind.Box or Box3DSoaKind.Sphere or Box3DSoaKind.Capsule))
            {
                continue;
            }

            ulong bId = stableIds[b];
            if (bId == 0 || IsExcludedWetSupport(bId)) continue;

            RotateInverse(rotX[b], rotY[b], rotZ[b], rotW[b],
                px - posX[b], py - posY[b], pz - posZ[b],
                out float blx, out float bly, out float blz);
            ProjectToBodySurface(kind, size0[b], size1[b], size2[b],
                blx, bly, blz, out float plx, out float ply, out float plz, out float pnlx, out float pnly, out float pnlz, out float signedDist);

            if (staticBoxOnly)
            {
                float sy = size1[b];
                if (MathF.Abs(bly - sy) <= r + 0.015f && MathF.Abs(blx) <= size0[b] && MathF.Abs(blz) <= size2[b])
                {
                    float gap = MathF.Abs(bly - (sy + r));
                    if (gap < bestGap)
                    {
                        bestGap = gap;
                        bestBody = b;
                        bestId = bId;
                        bestLx = blx; bestLy = sy; bestLz = blz;
                        bestNlx = 0f; bestNly = 1f; bestNlz = 0f;
                    }
                }
            }
            else if (signedDist <= r + 0.02f && signedDist >= -(r + 0.025f))
            {
                float gap = MathF.Abs(signedDist - r);
                if (gap < bestGap)
                {
                    bestGap = gap;
                    bestBody = b;
                    bestId = bId;
                    bestLx = plx; bestLy = ply; bestLz = plz;
                    bestNlx = pnlx; bestNly = pnly; bestNlz = pnlz;
                }
            }
        }

        if (bestBody < 0)
        {
            resolvedLane = -1;
            resolvedStableId = 0;
            lx = ly = lz = nlx = nly = nlz = 0f;
            return false;
        }

        resolvedLane = bestBody;
        resolvedStableId = bestId;
        lx = bestLx; ly = bestLy; lz = bestLz;
        nlx = bestNlx; nly = bestNly; nlz = bestNlz;
        return true;
    }

    private void AddFilmNode(ulong stableId, int lane, float lx, float ly, float lz, float nlx, float nly, float nlz, float vx, float vy, float vz, float volume)
    {
        if (_film.Length == 0 || volume <= 0f || stableId == 0) return;
        float merge2 = _p.FilmStainMergeRadius * _p.FilmStainMergeRadius;
        float maxMergeVol = _p.MaxFilmNodeVolumeFactor * (float)_dropVolume;

        for (int i = 0; i < _filmCount; i++)
        {
            ref var existing = ref _film[i];
            if (existing.SupportStableId != stableId) continue;
            if (existing.Nx * nlx + existing.Ny * nly + existing.Nz * nlz <= 0.7f) continue;
            float dx = existing.Lx - lx, dy = existing.Ly - ly, dz = existing.Lz - lz;
            if (dx * dx + dy * dy + dz * dz <= merge2 && existing.Volume + volume <= maxMergeVol)
            {
                float newVol = existing.Volume + volume;
                float w = volume / newVol;
                float newRad = MathF.Min(_p.MaxFilmNodeRadius, MathF.Sqrt(newVol / (MathF.PI * _p.FilmHeight)));
                existing = existing with
                {
                    SupportLane = lane,
                    Lx = existing.Lx + (lx - existing.Lx) * w,
                    Ly = existing.Ly + (ly - existing.Ly) * w,
                    Lz = existing.Lz + (lz - existing.Lz) * w,
                    Vx = existing.Vx + (vx - existing.Vx) * w,
                    Vy = existing.Vy + (vy - existing.Vy) * w,
                    Vz = existing.Vz + (vz - existing.Vz) * w,
                    Volume = newVol,
                    Radius = newRad,
                    Freshness = 1f,
                };
                return;
            }
        }

        float rad = MathF.Min(_p.MaxFilmNodeRadius, MathF.Sqrt(volume / (MathF.PI * _p.FilmHeight)));
        if (_filmCount < _film.Length)
        {
            _film[_filmCount++] = new BloodFilmNode(
                stableId, lane, lx, ly, lz, nlx, nly, nlz, vx, vy, vz,
                volume, rad, Age: 0f, Freshness: 1f, Seed: HashSeed(++_filmSpawnOrdinal));
            return;
        }

        int target = -1;
        float minVol = float.MaxValue;
        for (int i = 0; i < _filmCount; i++)
        {
            if (_film[i].SupportStableId == stableId && _film[i].Volume < minVol)
            {
                minVol = _film[i].Volume;
                target = i;
            }
        }
        if (target < 0)
        {
            float oldestAge = -1f;
            for (int i = 0; i < _filmCount; i++)
            {
                if (_film[i].Age > oldestAge)
                {
                    oldestAge = _film[i].Age;
                    target = i;
                }
            }
        }
        if (target >= 0)
        {
            ref var slot = ref _film[target];
            if (slot.SupportStableId == stableId)
            {
                float newVol = slot.Volume + volume;
                float newRad = MathF.Min(_p.MaxFilmNodeRadius, MathF.Sqrt(newVol / (MathF.PI * _p.FilmHeight)));
                slot = slot with { SupportLane = lane, Volume = newVol, Radius = newRad, Freshness = 1f };
            }
            else
            {
                slot = new BloodFilmNode(
                    stableId, lane, lx, ly, lz, nlx, nly, nlz, vx, vy, vz,
                    volume, rad, Age: 0f, Freshness: 1f, Seed: HashSeed(++_filmSpawnOrdinal));
            }
        }
    }

    private void RebuildStainHash()
    {
        Array.Fill(_stainHashHead, -1);
        const float invCell = 1f / HashCellSize;
        for (int i = 0; i < _surfaceStainCount; i++)
        {
            ref readonly var st = ref _surfaceStains[i];
            int ix = (int)MathF.Floor(st.Lx * invCell);
            int iy = (int)MathF.Floor(st.Ly * invCell);
            int iz = (int)MathF.Floor(st.Lz * invCell);
            int bucket = FilmBucket(st.SupportStableId, ix, iy, iz);
            _stainHashNext[i] = _stainHashHead[bucket];
            _stainHashHead[bucket] = i;
        }
    }

    private void AddSurfaceStain(
        ulong stableId, int lane,
        float lx, float ly, float lz,
        float nlx, float nly, float nlz,
        float tlx, float tly, float tlz,
        float radiusU, float radiusV, float amount, uint seed)
    {
        if (_surfaceStains.Length == 0 || stableId == 0 || amount <= 0f || radiusU <= 0f || radiusV <= 0f) return;
        ProjectTangent(tlx, tly, tlz, nlx, nly, nlz, out float tx, out float ty, out float tz, out _);

        float merge2 = _p.FilmStainMergeRadius * _p.FilmStainMergeRadius;
        float clampedAmount = Math.Clamp(amount, 0f, 1f);
        const float invCell = 1f / HashCellSize;
        int cix = (int)MathF.Floor(lx * invCell);
        int ciy = (int)MathF.Floor(ly * invCell);
        int ciz = (int)MathF.Floor(lz * invCell);

        int nearestSame = -1;
        float nearestD2 = float.MaxValue;
        for (int dz = -1; dz <= 1; dz++)
        {
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    int bucket = FilmBucket(stableId, cix + dx, ciy + dy, ciz + dz);
                    for (int i = _stainHashHead[bucket]; i >= 0; i = _stainHashNext[i])
                    {
                        ref readonly var st = ref _surfaceStains[i];
                        if (st.SupportStableId != stableId) continue;
                        if (st.Nx * nlx + st.Ny * nly + st.Nz * nlz <= 0.7f) continue;
                        float ox = st.Lx - lx, oy = st.Ly - ly, oz = st.Lz - lz;
                        float d2 = ox * ox + oy * oy + oz * oz;
                        if (d2 <= merge2)
                        {
                            _surfaceStains[i] = st with
                            {
                                SupportLane = lane,
                                RadiusU = MathF.Min(_p.MaxFilmNodeRadius, MathF.Max(st.RadiusU, radiusU)),
                                RadiusV = MathF.Min(_p.MaxFilmNodeRadius, MathF.Max(st.RadiusV, radiusV)),
                                Amount = Math.Min(1f, MathF.Max(st.Amount, clampedAmount) + clampedAmount * 0.25f),
                            };
                            return;
                        }
                        if (d2 < nearestD2)
                        {
                            nearestD2 = d2;
                            nearestSame = i;
                        }
                    }
                }
            }
        }

        if (_surfaceStainCount < _surfaceStains.Length)
        {
            int idx = _surfaceStainCount++;
            _surfaceStains[idx] = new SurfaceBloodStain(
                stableId, lane, lx, ly, lz, nlx, nly, nlz, tx, ty, tz, radiusU, radiusV, clampedAmount, seed);
            int bucket = FilmBucket(stableId, cix, ciy, ciz);
            _stainHashNext[idx] = _stainHashHead[bucket];
            _stainHashHead[bucket] = idx;
            return;
        }

        if (nearestSame >= 0)
        {
            ref readonly var st = ref _surfaceStains[nearestSame];
            _surfaceStains[nearestSame] = st with
            {
                SupportLane = lane,
                RadiusU = MathF.Min(_p.MaxFilmNodeRadius, MathF.Max(st.RadiusU, radiusU)),
                RadiusV = MathF.Min(_p.MaxFilmNodeRadius, MathF.Max(st.RadiusV, radiusV)),
                Amount = Math.Min(1f, st.Amount + clampedAmount * 0.35f),
            };
            return;
        }

        int replaceIdx = _stainReplaceCursor;
        _stainReplaceCursor = (_stainReplaceCursor + 1) % _surfaceStains.Length;
        _surfaceStains[replaceIdx] = new SurfaceBloodStain(
            stableId, lane, lx, ly, lz, nlx, nly, nlz, tx, ty, tz, radiusU, radiusV, clampedAmount, seed);
        RebuildStainHash();
    }

    private void AddDrip(float px, float py, float pz, float vx, float vy, float vz, float volume, ulong ignoreStableId)
    {
        if (_drips.Length == 0 || volume <= 0f) return;
        float r = Math.Clamp(MathF.Pow(volume, 1f / 3f) * 0.45f, 0.005f, _p.DropRadius);
        if (_dripCount < _drips.Length)
        {
            _drips[_dripCount++] = new BloodDrip(px, py, pz, vx, vy, vz, volume, r, ignoreStableId, Age: 0f);
            return;
        }

        int oldest = 0;
        float maxAge = -1f;
        for (int i = 0; i < _dripCount; i++)
        {
            if (_drips[i].Age > maxAge)
            {
                maxAge = _drips[i].Age;
                oldest = i;
            }
        }
        _drips[oldest] = new BloodDrip(px, py, pz, vx, vy, vz, volume, r, ignoreStableId, Age: 0f);
    }

    private void StepFilmAndDrips(float dt, in Box3DSoaView v)
    {
        if (_filmCount == 0 && _dripCount == 0 && _surfaceStainCount == 0) return;

        var gW = _world.Gravity;
        var kinds = v.Kind;
        var posX = v.PositionX; var posY = v.PositionY; var posZ = v.PositionZ;
        var rotX = v.RotationX; var rotY = v.RotationY; var rotZ = v.RotationZ; var rotW = v.RotationW;
        var size0 = v.Size0; var size1 = v.Size1; var size2 = v.Size2;

        // Refresh SupportLane and prune entries whose support body was removed.
        int keptStains = 0;
        for (int i = 0; i < _surfaceStainCount; i++)
        {
            var st = _surfaceStains[i];
            int lane = FindBodyLane(in v, st.SupportStableId, st.SupportLane);
            if (lane < 0) continue;
            _surfaceStains[keptStains++] = lane == st.SupportLane ? st : st with { SupportLane = lane };
        }
        if (keptStains < _surfaceStainCount)
        {
            Array.Clear(_surfaceStains, keptStains, _surfaceStainCount - keptStains);
            _surfaceStainCount = keptStains;
            RebuildStainHash();
        }

        int keptFilm = 0;
        for (int i = 0; i < _filmCount; i++)
        {
            var f = _film[i];
            if (f.Volume <= 1e-10f) continue;
            int lane = FindBodyLane(in v, f.SupportStableId, f.SupportLane);
            if (lane < 0) continue;
            _film[keptFilm++] = lane == f.SupportLane ? f : f with { SupportLane = lane };
        }
        if (keptFilm < _filmCount)
        {
            Array.Clear(_film, keptFilm, _filmCount - keptFilm);
            _filmCount = keptFilm;
        }

        // Build O(N) spatial hash over active film nodes in their support-local frames.
        if (_filmCount > 0)
        {
            Array.Fill(_hashHead, -1);
            const float invCell = 1f / HashCellSize;
            for (int i = 0; i < _filmCount; i++)
            {
                ref readonly var node = ref _film[i];
                int ix = (int)MathF.Floor(node.Lx * invCell);
                int iy = (int)MathF.Floor(node.Ly * invCell);
                int iz = (int)MathF.Floor(node.Lz * invCell);
                int bucket = FilmBucket(node.SupportStableId, ix, iy, iz);
                _hashNext[i] = _hashHead[bucket];
                _hashHead[bucket] = i;
            }

            float damp = 1f / (1f + _p.FilmDrag * dt);
            int writeIdx = 0;
            for (int i = 0; i < _filmCount; i++)
            {
                var node = _film[i];
                int lane = node.SupportLane;
                var kind = (Box3DSoaKind)kinds[lane];

                float spreadX = 0f, spreadY = 0f, spreadZ = 0f;
                int cix = (int)MathF.Floor(node.Lx * invCell);
                int ciy = (int)MathF.Floor(node.Ly * invCell);
                int ciz = (int)MathF.Floor(node.Lz * invCell);
                for (int dz = -1; dz <= 1; dz++)
                {
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int bucket = FilmBucket(node.SupportStableId, cix + dx, ciy + dy, ciz + dz);
                            for (int j = _hashHead[bucket]; j >= 0; j = _hashNext[j])
                            {
                                if (j == i) continue;
                                ref readonly var other = ref _film[j];
                                if (other.SupportStableId != node.SupportStableId) continue;
                                if (node.Nx * other.Nx + node.Ny * other.Ny + node.Nz * other.Nz <= 0.7f) continue;

                                float ox = node.Lx - other.Lx, oy = node.Ly - other.Ly, oz = node.Lz - other.Lz;
                                float on = ox * node.Nx + oy * node.Ny + oz * node.Nz;
                                ox -= node.Nx * on; oy -= node.Ny * on; oz -= node.Nz * on;
                                float range = (node.Radius + other.Radius) * 0.95f;
                                float d2 = ox * ox + oy * oy + oz * oz;
                                if (d2 >= range * range) continue;

                                float ux, uy, uz, overlap;
                                if (d2 > 1e-8f)
                                {
                                    float dist = MathF.Sqrt(d2);
                                    ux = ox / dist; uy = oy / dist; uz = oz / dist;
                                    overlap = 1f - dist / range;
                                }
                                else
                                {
                                    uint pairSeed = node.Seed ^ (other.Seed * 0x9E3779B9u);
                                    float ang = (pairSeed & 1023u) * (2f * MathF.PI / 1024f);
                                    ProjectTangent(1f, 0f, 0f, node.Nx, node.Ny, node.Nz, out float b1x, out float b1y, out float b1z, out _);
                                    Cross(node.Nx, node.Ny, node.Nz, b1x, b1y, b1z, out float b2x, out float b2y, out float b2z);
                                    float ca = MathF.Cos(ang), sa = MathF.Sin(ang);
                                    ux = b1x * ca + b2x * sa; uy = b1y * ca + b2y * sa; uz = b1z * ca + b2z * sa;
                                    overlap = 1f;
                                }

                                float mag = _p.FilmSpreadAccel * overlap * (0.5f + 0.5f * other.Freshness);
                                spreadX += ux * mag; spreadY += uy * mag; spreadZ += uz * mag;
                            }
                        }
                    }
                }

                // Deterministic organic lobe modulation so puddles break into multi-lobed shapes.
                float spreadMag = MathF.Sqrt(spreadX * spreadX + spreadY * spreadY + spreadZ * spreadZ);
                if (spreadMag > 0.05f && node.Freshness > 0.01f)
                {
                    float lobeScale = (0.75f + 0.5f * ((node.Seed & 255u) / 255f)) * node.Freshness;
                    float swirl = (((node.Seed >> 8) & 255u) / 255f - 0.5f) * 0.5f * node.Freshness;
                    Cross(node.Nx, node.Ny, node.Nz, spreadX, spreadY, spreadZ, out float px, out float py, out float pz);
                    spreadX = spreadX * lobeScale + px * swirl;
                    spreadY = spreadY * lobeScale + py * swirl;
                    spreadZ = spreadZ * lobeScale + pz * swirl;
                }
                else
                {
                    spreadX *= node.Freshness; spreadY *= node.Freshness; spreadZ *= node.Freshness;
                }

                // Tangent gravity in support-local frame (updated every tick so tilting a stained plank pours downhill).
                RotateInverse(rotX[lane], rotY[lane], rotZ[lane], rotW[lane], gW.X, gW.Y, gW.Z, out float glx, out float gly, out float glz);
                float gn = glx * node.Nx + gly * node.Ny + glz * node.Nz;
                float gtx = glx - node.Nx * gn, gty = gly - node.Ny * gn, gtz = glz - node.Nz * gn;
                float gtMag = MathF.Sqrt(gtx * gtx + gty * gty + gtz * gtz);

                float ax = spreadX, ay = spreadY, az = spreadZ;
                if (gtMag > _p.FilmYieldAccel)
                {
                    float gScale = (gtMag - _p.FilmYieldAccel) / gtMag;
                    ax += gtx * gScale; ay += gty * gScale; az += gtz * gScale;
                }

                float vDotN = node.Vx * node.Nx + node.Vy * node.Ny + node.Vz * node.Nz;
                float vx = ((node.Vx - node.Nx * vDotN) + ax * dt) * damp;
                float vy = ((node.Vy - node.Ny * vDotN) + ay * dt) * damp;
                float vz = ((node.Vz - node.Nz * vDotN) + az * dt) * damp;
                float speed2 = vx * vx + vy * vy + vz * vz;
                const float maxFilmSpeed = 2.5f;
                if (speed2 > maxFilmSpeed * maxFilmSpeed)
                {
                    float sc = maxFilmSpeed / MathF.Sqrt(speed2);
                    vx *= sc; vy *= sc; vz *= sc;
                    speed2 = maxFilmSpeed * maxFilmSpeed;
                }
                float speed = MathF.Sqrt(speed2);

                float lx = node.Lx + vx * dt;
                float ly = node.Ly + vy * dt;
                float lz = node.Lz + vz * dt;
                float nx = node.Nx, ny = node.Ny, nz = node.Nz;
                float vol = node.Volume;
                float age = node.Age + dt;
                float freshness = MathF.Max(0f, node.Freshness - dt * 0.08f);
                bool alive = true;

                if (kind is Box3DSoaKind.Box or Box3DSoaKind.StaticBox)
                {
                    float sx = size0[lane], sy = size1[lane], sz = size2[lane];
                    if (node.SupportStableId == 1)
                    {
                        lx = Math.Clamp(lx, -sx, sx);
                        lz = Math.Clamp(lz, -sz, sz);
                        ly = ny >= 0f ? sy : -sy;
                    }
                    else
                    {
                        alive = StepBoxFilmBoundary(
                            in v, lane, node.SupportStableId, sx, sy, sz,
                            glx, gly, glz, gtx, gty, gtz,
                            ref lx, ref ly, ref lz, ref nx, ref ny, ref nz, ref vx, ref vy, ref vz, ref vol, node.Seed);
                    }
                }
                else if (kind == Box3DSoaKind.Sphere)
                {
                    float rad = size0[lane];
                    float len = MathF.Sqrt(lx * lx + ly * ly + lz * lz);
                    if (len > 1e-6f) { nx = lx / len; ny = ly / len; nz = lz / len; }
                    else { nx = 0f; ny = 1f; nz = 0f; }
                    lx = nx * rad; ly = ny * rad; lz = nz * rad;
                    float vn = vx * nx + vy * ny + vz * nz;
                    vx -= nx * vn; vy -= ny * vn; vz -= nz * vn;

                    float gnNow = glx * nx + gly * ny + glz * nz;
                    if (gnNow > 2.5f && vol > 1e-9f)
                    {
                        DetachDripFromLocal(in v, lane, node.SupportStableId, lx, ly, lz, nx, ny, nz, vx, vy, vz, vol);
                        alive = false;
                    }
                }
                else if (kind == Box3DSoaKind.Capsule)
                {
                    float rad = size0[lane], halfLen = size1[lane];
                    float cy = Math.Clamp(ly, -halfLen, halfLen);
                    float rx = lx, ry = ly - cy, rz = lz;
                    float len = MathF.Sqrt(rx * rx + ry * ry + rz * rz);
                    if (len > 1e-6f) { nx = rx / len; ny = ry / len; nz = rz / len; }
                    else { nx = 0f; ny = 1f; nz = 0f; }
                    lx = nx * rad; ly = cy + ny * rad; lz = nz * rad;
                    float vn = vx * nx + vy * ny + vz * nz;
                    vx -= nx * vn; vy -= ny * vn; vz -= nz * vn;

                    float gnNow = glx * nx + gly * ny + glz * nz;
                    if (gnNow > 2.5f && vol > 1e-9f)
                    {
                        DetachDripFromLocal(in v, lane, node.SupportStableId, lx, ly, lz, nx, ny, nz, vx, vy, vz, vol);
                        alive = false;
                    }
                }

                if (!alive || vol <= 1e-10f) continue;

                float radius = MathF.Min(_p.MaxFilmNodeRadius, MathF.Sqrt(vol / (MathF.PI * _p.FilmHeight)));
                if (age < dt * 1.5f || (speed > 0.025f && (int)(age * 15f) != (int)(node.Age * 15f)))
                {
                    ProjectTangent(vx, vy, vz, nx, ny, nz, out float tlx, out float tly, out float tlz, out _);
                    float rU = MathF.Min(_p.MaxFilmNodeRadius, radius * (1f + MathF.Min(1.2f, speed * 1.5f)));
                    float rV = MathF.Min(_p.MaxFilmNodeRadius, radius * 0.85f);
                    AddSurfaceStain(node.SupportStableId, lane, lx, ly, lz, nx, ny, nz, tlx, tly, tlz, rU, rV, 0.45f + 0.35f * freshness, node.Seed);
                }

                _film[writeIdx++] = node with
                {
                    Lx = lx, Ly = ly, Lz = lz,
                    Nx = nx, Ny = ny, Nz = nz,
                    Vx = vx, Vy = vy, Vz = vz,
                    Volume = vol, Radius = radius,
                    Age = age, Freshness = freshness,
                };
            }
            if (writeIdx < _filmCount)
            {
                Array.Clear(_film, writeIdx, _filmCount - writeIdx);
                _filmCount = writeIdx;
            }
        }

        if (_dripCount > 0)
            StepDrips(dt, in v);
    }

    private bool StepBoxFilmBoundary(
        in Box3DSoaView v, int lane, ulong stableId, float sx, float sy, float sz,
        float glx, float gly, float glz, float gtx, float gty, float gtz,
        ref float lx, ref float ly, ref float lz,
        ref float nx, ref float ny, ref float nz,
        ref float vx, ref float vy, ref float vz,
        ref float vol, uint seed)
    {
        int nAxis = MathF.Abs(ny) >= MathF.Abs(nx) && MathF.Abs(ny) >= MathF.Abs(nz) ? 1 : (MathF.Abs(nx) >= MathF.Abs(nz) ? 0 : 2);
        int uAxis = (nAxis + 1) % 3;
        int vAxis = (nAxis + 2) % 3;
        float sN = Axis(sx, sy, sz, nAxis);
        float sU = Axis(sx, sy, sz, uAxis);
        float sV = Axis(sx, sy, sz, vAxis);
        float cN = Axis(nx, ny, nz, nAxis) >= 0f ? sN : -sN;
        SetAxis(ref lx, ref ly, ref lz, nAxis, cN);

        float cu = Axis(lx, ly, lz, uAxis);
        float cv = Axis(lx, ly, lz, vAxis);
        float overU = MathF.Abs(cu) - sU;
        float overV = MathF.Abs(cv) - sV;
        if (overU <= 0f && overV <= 0f)
        {
            float gn = glx * nx + gly * ny + glz * nz;
            if (gn > 4.0f && vol > 1e-9f)
            {
                DetachDripFromLocal(in v, lane, stableId, lx, ly, lz, nx, ny, nz, vx, vy, vz, vol);
                return false;
            }
            return true;
        }

        int edgeAxis = overU >= overV ? uAxis : vAxis;
        float sEdge = edgeAxis == uAxis ? sU : sV;
        float cEdge = edgeAxis == uAxis ? cu : cv;
        float eSign = cEdge >= 0f ? 1f : -1f;
        float vEdge = Axis(vx, vy, vz, edgeAxis);
        float gEdge = Axis(gtx, gty, gtz, edgeAxis);

        if (vEdge * eSign <= 0.02f && gEdge * eSign <= _p.FilmYieldAccel)
        {
            SetAxis(ref lx, ref ly, ref lz, uAxis, Math.Clamp(cu, -sU, sU));
            SetAxis(ref lx, ref ly, ref lz, vAxis, Math.Clamp(cv, -sV, sV));
            SetAxis(ref vx, ref vy, ref vz, edgeAxis, 0f);
            return true;
        }

        float overshoot = MathF.Abs(cEdge) - sEdge;
        SetAxis(ref lx, ref ly, ref lz, uAxis, Math.Clamp(cu, -sU, sU));
        SetAxis(ref lx, ref ly, ref lz, vAxis, Math.Clamp(cv, -sV, sV));
        float newNx = 0f, newNy = 0f, newNz = 0f;
        SetAxis(ref newNx, ref newNy, ref newNz, edgeAxis, eSign);
        float gnNew = glx * newNx + gly * newNy + glz * newNz;

        if (gnNew > 0.5f)
        {
            DetachDripFromLocal(in v, lane, stableId, lx, ly, lz, newNx, newNy, newNz, vx, vy, vz, vol);
            return false;
        }

        float clingVol = vol;
        if (vol >= 0.25f * (float)_dropVolume)
        {
            float dripVol = vol * 0.75f;
            clingVol = vol * 0.25f;
            DetachDripFromLocal(in v, lane, stableId, lx, ly, lz, newNx, newNy, newNz, vx, vy, vz, dripVol);
        }

        float nSignOld = Axis(nx, ny, nz, nAxis) >= 0f ? 1f : -1f;
        float wrapMove = MathF.Max(0.002f, overshoot);
        float oldAxisCoord = Axis(lx, ly, lz, nAxis) - nSignOld * wrapMove;
        SetAxis(ref lx, ref ly, ref lz, nAxis, Math.Clamp(oldAxisCoord, -sN, sN));
        float oldSpeed = MathF.Abs(vEdge);
        nx = newNx; ny = newNy; nz = newNz;
        SetAxis(ref vx, ref vy, ref vz, edgeAxis, 0f);
        SetAxis(ref vx, ref vy, ref vz, nAxis, -nSignOld * oldSpeed * 0.6f);
        vol = clingVol;
        ProjectTangent(vx, vy, vz, nx, ny, nz, out float tlx, out float tly, out float tlz, out _);
        float clingR = MathF.Min(_p.MaxFilmNodeRadius, MathF.Sqrt(clingVol / (MathF.PI * _p.FilmHeight)));
        AddSurfaceStain(stableId, lane, lx, ly, lz, nx, ny, nz, tlx, tly, tlz, clingR, clingR, 0.5f, seed);
        return true;
    }

    private void DetachDripFromLocal(
        in Box3DSoaView v, int lane, ulong stableId,
        float lx, float ly, float lz,
        float nlx, float nly, float nlz,
        float vlx, float vly, float vlz,
        float volume)
    {
        float rx = v.RotationX[lane], ry = v.RotationY[lane], rz = v.RotationZ[lane], rw = v.RotationW[lane];
        Rotate(rx, ry, rz, rw, lx, ly, lz, out float wx, out float wy, out float wz);
        Rotate(rx, ry, rz, rw, nlx, nly, nlz, out float wnx, out float wny, out float wnz);
        Rotate(rx, ry, rz, rw, vlx, vly, vlz, out float wvx, out float wvy, out float wvz);

        float ax = v.AngularVelocityX[lane], ay = v.AngularVelocityY[lane], az = v.AngularVelocityZ[lane];
        float rvx = ay * wz - az * wy;
        float rvy = az * wx - ax * wz;
        float rvz = ax * wy - ay * wx;

        float dripR = Math.Clamp(MathF.Pow(volume, 1f / 3f) * 0.45f, 0.005f, _p.DropRadius);
        float offset = dripR + 0.008f;
        AddDrip(
            v.PositionX[lane] + wx + wnx * offset,
            v.PositionY[lane] + wy + wny * offset,
            v.PositionZ[lane] + wz + wnz * offset,
            v.VelocityX[lane] + rvx + wvx,
            v.VelocityY[lane] + rvy + wvy,
            v.VelocityZ[lane] + rvz + wvz,
            volume,
            stableId);
    }

    private void StepDrips(float dt, in Box3DSoaView v)
    {
        var gW = _world.Gravity;
        var stableIds = v.StableId;
        var kinds = v.Kind;
        var posX = v.PositionX; var posY = v.PositionY; var posZ = v.PositionZ;
        var rotX = v.RotationX; var rotY = v.RotationY; var rotZ = v.RotationZ; var rotW = v.RotationW;
        var size0 = v.Size0; var size1 = v.Size1; var size2 = v.Size2;

        int writeIdx = 0;
        for (int i = 0; i < _dripCount; i++)
        {
            var drip = _drips[i];
            float age = drip.Age + dt;
            float vx = drip.Vx + gW.X * dt;
            float vy = drip.Vy + gW.Y * dt;
            float vz = drip.Vz + gW.Z * dt;
            float dx = vx * dt, dy = vy * dt, dz = vz * dt;
            float nx = drip.Px + dx, ny = drip.Py + dy, nz = drip.Pz + dz;

            if (age > 4.0f || ny < -5.0f) continue;

            float disp2 = dx * dx + dy * dy + dz * dz;
            if (disp2 > 1e-10f)
            {
                var hit = _world.CastRayClosest((drip.Px, drip.Py, drip.Pz), (dx, dy, dz));
                bool hitOk = hit.Hit;
                int hitLane = hit.Lane;
                ulong hitStableId = hit.StableId;
                float hitPx = hit.Point.X, hitPy = hit.Point.Y, hitPz = hit.Point.Z;

                if (hitOk && hitStableId == drip.IgnoreStableId && age < 0.12f)
                {
                    hitOk = RaycastExcluding(in v, drip.Px, drip.Py, drip.Pz, dx, dy, dz, drip.IgnoreStableId,
                        out hitLane, out hitStableId, out hitPx, out hitPy, out hitPz);
                }

                if (hitOk && (uint)hitLane < (uint)v.Count)
                {
                    if ((uint)hitLane < (uint)_laneOwnerIndex.Length && _laneOwnerIndex[hitLane] >= 0)
                    {
                        int ownerIdx = _laneOwnerIndex[hitLane];
                        RotateInverse(rotX[hitLane], rotY[hitLane], rotZ[hitLane], rotW[hitLane],
                            hitPx - posX[hitLane], hitPy - posY[hitLane], hitPz - posZ[hitLane],
                            out float lx, out float ly, out float lz);
                        float stainAmt = Math.Clamp(drip.Volume / (float)_dropVolume * 0.55f, 0.20f, 0.90f);
                        RecordStain(_ragdolls[ownerIdx], _lanePart[hitLane], lx, ly, lz, _p.DropStainRadius, stainAmt);
                        continue;
                    }

                    if (hitStableId != 0 && !IsExcludedWetSupport(hitStableId))
                    {
                        var kind = (Box3DSoaKind)kinds[hitLane];
                        if (kind is Box3DSoaKind.Box or Box3DSoaKind.StaticBox or Box3DSoaKind.Sphere or Box3DSoaKind.Capsule)
                        {
                            RotateInverse(rotX[hitLane], rotY[hitLane], rotZ[hitLane], rotW[hitLane],
                                hitPx - posX[hitLane], hitPy - posY[hitLane], hitPz - posZ[hitLane],
                                out float lx, out float ly, out float lz);
                            ProjectToBodySurface(kind, size0[hitLane], size1[hitLane], size2[hitLane],
                                lx, ly, lz, out float plx, out float ply, out float plz, out float nlx, out float nly, out float nlz, out _);
                            RotateInverse(rotX[hitLane], rotY[hitLane], rotZ[hitLane], rotW[hitLane],
                                vx - v.VelocityX[hitLane], vy - v.VelocityY[hitLane], vz - v.VelocityZ[hitLane],
                                out float vlx, out float vly, out float vlz);
                            ProjectTangent(vlx, vly, vlz, nlx, nly, nlz, out float tlx, out float tly, out float tlz, out float vTang);
                            float rad = MathF.Min(_p.MaxFilmNodeRadius, MathF.Sqrt(drip.Volume / (MathF.PI * _p.FilmHeight)));
                            AddFilmNode(hitStableId, hitLane, plx, ply, plz, nlx, nly, nlz, tlx * vTang, tly * vTang, tlz * vTang, drip.Volume);
                            AddSurfaceStain(hitStableId, hitLane, plx, ply, plz, nlx, nly, nlz, tlx, tly, tlz, rad, rad, 0.65f, HashSeed(++_filmSpawnOrdinal));
                            continue;
                        }
                    }

                    if (IsExcludedWetSupport(hitStableId)) continue;
                }
            }

            _drips[writeIdx++] = drip with { Px = nx, Py = ny, Pz = nz, Vx = vx, Vy = vy, Vz = vz, Age = age };
        }

        if (writeIdx < _dripCount)
        {
            Array.Clear(_drips, writeIdx, _dripCount - writeIdx);
            _dripCount = writeIdx;
        }
    }

    private static bool RaycastExcluding(
        in Box3DSoaView v, float ox, float oy, float oz, float dx, float dy, float dz, ulong excludeStableId,
        out int hitLane, out ulong hitStableId, out float hx, out float hy, out float hz)
    {
        float bestT = 1.0001f;
        hitLane = -1;
        hitStableId = 0;
        hx = hy = hz = 0f;

        var kinds = v.Kind;
        var stableIds = v.StableId;
        var posX = v.PositionX; var posY = v.PositionY; var posZ = v.PositionZ;
        var rotX = v.RotationX; var rotY = v.RotationY; var rotZ = v.RotationZ; var rotW = v.RotationW;
        var size0 = v.Size0; var size1 = v.Size1; var size2 = v.Size2;

        for (int b = 0; b < v.Count; b++)
        {
            ulong sid = stableIds[b];
            if (sid == 0 || sid == excludeStableId) continue;
            var kind = (Box3DSoaKind)kinds[b];
            if (kind is not (Box3DSoaKind.Box or Box3DSoaKind.StaticBox or Box3DSoaKind.Sphere or Box3DSoaKind.Capsule)) continue;

            RotateInverse(rotX[b], rotY[b], rotZ[b], rotW[b], ox - posX[b], oy - posY[b], oz - posZ[b], out float lox, out float loy, out float loz);
            RotateInverse(rotX[b], rotY[b], rotZ[b], rotW[b], dx, dy, dz, out float ldx, out float ldy, out float ldz);

            float t = float.MaxValue;
            if (kind == Box3DSoaKind.Sphere)
            {
                float r = size0[b];
                float a = ldx * ldx + ldy * ldy + ldz * ldz;
                float hb = lox * ldx + loy * ldy + loz * ldz;
                float c = lox * lox + loy * loy + loz * loz - r * r;
                float disc = hb * hb - a * c;
                if (disc >= 0f && a > 1e-12f)
                {
                    float cand = (-hb - MathF.Sqrt(disc)) / a;
                    if (cand >= 0f && cand <= 1f) t = cand;
                }
            }
            else if (kind == Box3DSoaKind.Capsule)
            {
                if (IntersectCapsule(lox, loy, loz, ldx, ldy, ldz, size0[b], size1[b], out float cand))
                    t = cand;
            }
            else
            {
                if (IntersectBox(lox, loy, loz, ldx, ldy, ldz, size0[b], size1[b], size2[b], out float cand))
                    t = cand;
            }

            if (t < bestT)
            {
                bestT = t;
                hitLane = b;
                hitStableId = sid;
                hx = ox + dx * t;
                hy = oy + dy * t;
                hz = oz + dz * t;
            }
        }
        return hitLane >= 0;
    }

    internal static bool IntersectCapsule(
        float ox, float oy, float oz, float dx, float dy, float dz, float r, float hh, out float tHit)
    {
        float best = float.MaxValue;

        // Infinite Y-axis cylinder clipped to |y| <= hh.
        float a = dx * dx + dz * dz;
        if (a > 1e-12f)
        {
            float hb = ox * dx + oz * dz;
            float c = ox * ox + oz * oz - r * r;
            float disc = hb * hb - a * c;
            if (disc >= 0f)
            {
                float cand = (-hb - MathF.Sqrt(disc)) / a;
                if (cand >= 0f && cand <= 1f && MathF.Abs(oy + dy * cand) <= hh)
                    best = cand;
            }
        }

        // Endcap spheres at (0, +hh, 0) and (0, -hh, 0).
        float sa = dx * dx + dy * dy + dz * dz;
        if (sa > 1e-12f)
        {
            for (int cap = -1; cap <= 1; cap += 2)
            {
                float oyCap = oy - cap * hh;
                float hb = ox * dx + oyCap * dy + oz * dz;
                float c = ox * ox + oyCap * oyCap + oz * oz - r * r;
                float disc = hb * hb - sa * c;
                if (disc >= 0f)
                {
                    float cand = (-hb - MathF.Sqrt(disc)) / sa;
                    if (cand >= 0f && cand <= 1f && cand < best && cap * (oy + dy * cand) >= hh)
                        best = cand;
                }
            }
        }

        tHit = best;
        return best <= 1f;
    }

    private static bool IntersectBox(float ox, float oy, float oz, float dx, float dy, float dz, float sx, float sy, float sz, out float tHit)
    {
        float tMin = 0f, tMax = 1f;
        if (!ClipAxis(ox, dx, sx, ref tMin, ref tMax) ||
            !ClipAxis(oy, dy, sy, ref tMin, ref tMax) ||
            !ClipAxis(oz, dz, sz, ref tMin, ref tMax))
        {
            tHit = 0f;
            return false;
        }
        tHit = tMin;
        return true;
    }

    private static bool ClipAxis(float o, float d, float s, ref float tMin, ref float tMax)
    {
        if (MathF.Abs(d) < 1e-8f) return MathF.Abs(o) <= s;
        float inv = 1f / d;
        float t0 = (-s - o) * inv;
        float t1 = (s - o) * inv;
        if (t0 > t1) (t0, t1) = (t1, t0);
        tMin = MathF.Max(tMin, t0);
        tMax = MathF.Min(tMax, t1);
        return tMin <= tMax;
    }

    private static int FindBodyLane(in Box3DSoaView v, ulong stableId, int hintLane)
    {
        if (stableId == 0) return -1;
        var ids = v.StableId;
        var kinds = v.Kind;
        if ((uint)hintLane < (uint)ids.Length && ids[hintLane] == stableId && (Box3DSoaKind)kinds[hintLane] != Box3DSoaKind.Removed)
            return hintLane;
        for (int b = 0; b < ids.Length; b++)
        {
            if (ids[b] == stableId && (Box3DSoaKind)kinds[b] != Box3DSoaKind.Removed)
                return b;
        }
        return -1;
    }

    private static void ProjectToBodySurface(
        Box3DSoaKind kind, float sx, float sy, float sz,
        float lx, float ly, float lz,
        out float plx, out float ply, out float plz,
        out float nlx, out float nly, out float nlz,
        out float signedDist)
    {
        switch (kind)
        {
            case Box3DSoaKind.Box:
            case Box3DSoaKind.StaticBox:
            {
                bool inside = MathF.Abs(lx) <= sx && MathF.Abs(ly) <= sy && MathF.Abs(lz) <= sz;
                if (inside)
                {
                    float dx = sx - MathF.Abs(lx), dy = sy - MathF.Abs(ly), dz = sz - MathF.Abs(lz);
                    if (dy <= dx && dy <= dz)
                    {
                        float s = ly >= 0f ? 1f : -1f;
                        plx = lx; ply = s * sy; plz = lz;
                        nlx = 0f; nly = s; nlz = 0f;
                        signedDist = -dy;
                    }
                    else if (dx <= dz)
                    {
                        float s = lx >= 0f ? 1f : -1f;
                        plx = s * sx; ply = ly; plz = lz;
                        nlx = s; nly = 0f; nlz = 0f;
                        signedDist = -dx;
                    }
                    else
                    {
                        float s = lz >= 0f ? 1f : -1f;
                        plx = lx; ply = ly; plz = s * sz;
                        nlx = 0f; nly = 0f; nlz = s;
                        signedDist = -dz;
                    }
                }
                else
                {
                    float cx = Math.Clamp(lx, -sx, sx), cy = Math.Clamp(ly, -sy, sy), cz = Math.Clamp(lz, -sz, sz);
                    float ex = lx - cx, ey = ly - cy, ez = lz - cz;
                    signedDist = MathF.Sqrt(ex * ex + ey * ey + ez * ez);
                    float ax = MathF.Abs(ex), ay = MathF.Abs(ey), az = MathF.Abs(ez);
                    if (ay >= ax && ay >= az)
                    {
                        float s = ey >= 0f ? 1f : -1f;
                        plx = cx; ply = s * sy; plz = cz;
                        nlx = 0f; nly = s; nlz = 0f;
                    }
                    else if (ax >= az)
                    {
                        float s = ex >= 0f ? 1f : -1f;
                        plx = s * sx; ply = cy; plz = cz;
                        nlx = s; nly = 0f; nlz = 0f;
                    }
                    else
                    {
                        float s = ez >= 0f ? 1f : -1f;
                        plx = cx; ply = cy; plz = s * sz;
                        nlx = 0f; nly = 0f; nlz = s;
                    }
                }
                return;
            }
            case Box3DSoaKind.Sphere:
            {
                float len = MathF.Sqrt(lx * lx + ly * ly + lz * lz);
                if (len > 1e-6f) { nlx = lx / len; nly = ly / len; nlz = lz / len; }
                else { nlx = 0f; nly = 1f; nlz = 0f; }
                plx = nlx * sx; ply = nly * sx; plz = nlz * sx;
                signedDist = len - sx;
                return;
            }
            case Box3DSoaKind.Capsule:
            {
                float cy = Math.Clamp(ly, -sy, sy);
                float rx = lx, ry = ly - cy, rz = lz;
                float len = MathF.Sqrt(rx * rx + ry * ry + rz * rz);
                if (len > 1e-6f) { nlx = rx / len; nly = ry / len; nlz = rz / len; }
                else { nlx = 0f; nly = 1f; nlz = 0f; }
                plx = nlx * sx; ply = cy + nly * sx; plz = nlz * sx;
                signedDist = len - sx;
                return;
            }
            default:
            {
                plx = lx; ply = ly; plz = lz;
                nlx = 0f; nly = 1f; nlz = 0f;
                signedDist = 0f;
                return;
            }
        }
    }

    private static void ProjectTangent(
        float vx, float vy, float vz,
        float nx, float ny, float nz,
        out float tx, out float ty, out float tz,
        out float speed)
    {
        float vn = vx * nx + vy * ny + vz * nz;
        float px = vx - nx * vn, py = vy - ny * vn, pz = vz - nz * vn;
        float mag = MathF.Sqrt(px * px + py * py + pz * pz);
        speed = mag;
        if (mag > 1e-5f)
        {
            tx = px / mag; ty = py / mag; tz = pz / mag;
            return;
        }
        if (MathF.Abs(ny) < 0.9f)
        {
            Cross(nx, ny, nz, 0f, 1f, 0f, out tx, out ty, out tz);
        }
        else
        {
            Cross(nx, ny, nz, 0f, 0f, 1f, out tx, out ty, out tz);
        }
        float tLen = MathF.Sqrt(tx * tx + ty * ty + tz * tz);
        if (tLen > 1e-6f) { tx /= tLen; ty /= tLen; tz /= tLen; }
        else { tx = 1f; ty = 0f; tz = 0f; }
    }

    private static int FilmBucket(ulong stableId, int ix, int iy, int iz)
    {
        uint h = (uint)stableId ^ (uint)(stableId >> 32);
        h = (h * 0x9E3779B1u) ^ (uint)(ix * 73856093) ^ (uint)(iy * 19349663) ^ (uint)(iz * 83492791);
        return (int)(h & (HashBuckets - 1));
    }

    private static uint HashSeed(uint x)
    {
        x += 0x9E3779B9u;
        x = (x ^ (x >> 16)) * 0x85EBCA6Bu;
        x = (x ^ (x >> 13)) * 0xC2B2AE35u;
        return x ^ (x >> 16);
    }

    private static float Axis(float x, float y, float z, int axis) => axis == 0 ? x : (axis == 1 ? y : z);

    private static void SetAxis(ref float x, ref float y, ref float z, int axis, float value)
    {
        if (axis == 0) x = value;
        else if (axis == 1) y = value;
        else z = value;
    }

    private static void Cross(float ax, float ay, float az, float bx, float by, float bz, out float rx, out float ry, out float rz)
    {
        rx = ay * bz - az * by;
        ry = az * bx - ax * bz;
        rz = ax * by - ay * bx;
    }

    private static void Rotate(float qx, float qy, float qz, float qw, float vx, float vy, float vz, out float rx, out float ry, out float rz)
    {
        float tx = 2f * (qy * vz - qz * vy);
        float ty = 2f * (qz * vx - qx * vz);
        float tz = 2f * (qx * vy - qy * vx);
        rx = vx + qw * tx + (qy * tz - qz * ty);
        ry = vy + qw * ty + (qz * tx - qx * tz);
        rz = vz + qw * tz + (qx * ty - qy * tx);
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
