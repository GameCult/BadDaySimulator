using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BadDay.Core;
using Lodur;
using Lodur.Body.Ymir;
using Ymir.Box3D;

namespace BadDay.Ymir;

public enum SandboxMode
{
    Edit = 0,
    Play = 1,
    Pause = 2,
}

public readonly record struct SandboxEvent(long Tick, string EntityId, TickEvents Events, string? BrokenJointId = null);

public readonly record struct SandboxImpactEvent(long Tick, BodyPoint Point, float ApproachSpeed, float Impulse);

public readonly record struct SandboxPickHit(
    string EntityId,
    int PartIndex,
    int Lane,
    ulong StableId,
    BodyPoint Point,
    BodyPoint Normal,
    bool IsGround);

public readonly record struct SandboxFellaState(
    string Id,
    FellaBrainKind Brain,
    bool Restrained,
    bool Frozen,
    double Pain,
    double Strain,
    double Arousal,
    double Will,
    double Resolve,
    double AirHunger,
    bool WillBroken,
    int Breaks,
    double Consciousness,
    double BloodLoss,
    bool Dead,
    DeathCause DeathCause,
    double AirwayLiquid,
    double Occlusion,
    bool LiquidAtAirway,
    double AirwayBleed,
    double AirwayOwed,
    int GoalIndex,
    string GoalId,
    BodyPoint Pelvis,
    BodyPoint Head,
    BodyPoint HandL,
    BodyPoint HandR,
    int Wounds = 0,
    double Horny = 0.0,
    double Analgesia = 0.0,
    double Clotting = 0.0,
    bool PainGuarding = false,
    bool Stroking = false,
    bool SeesDeadBody = false,
    ulong WoundedPartMask = 0,
    uint SeveredJointMask = 0);

/// <summary>
/// Single-owner sandbox simulation over one <see cref="Box3DSoaWorld"/>, one <see cref="Blood"/> instance,
/// a retained authored <see cref="SandboxSceneDef"/> (<c>_setup</c>), and an optional caller-owned <see cref="SandboxSceneStore"/>.
/// </summary>
public sealed class SandboxSession : IDisposable
{
    public const int DefaultMaxBodies = 512;
    public const int DefaultMaxJoints = 512;
    public const int DefaultMaxSensors = 64;
    public const int MaxRopes = 32;
    private const int MaxRopeSlots = MaxRopes * 4;
    public const int RopeParticles = 12;
    public const int RopeMaterial = 2;
    public const double TickSeconds = BodyPainBox.TickSeconds;

    private const uint RopePhaseGroup = 2u;
    private const float RopeParticleRadius = 0.018f;
    private const float RopeParticleMass = 0.12f;
    private const float RopeCompliance = 1e-5f;
    private const int RopeBreakGraceTicks = 4;
    private const float RopeTensionAlpha = 0.15f;

    public const float DefaultGrabStiffness = 24f;
    public const float DefaultGrabDamping = 0.95f;
    public const float GrabAccelBudget = 150f;
    public const float MinGrabForce = 2000f;
    public const float MaxGrabForce = 2000000f;

    internal const float DeadBodySightRange = 10.0f;
    internal const float DeadBodySightCosHalfFov = 0.5f;
    internal const double DeadBodyExternalStrain = 0.85;

    private static readonly Quat[][] PassiveBreathingKeys = BuildPassiveBreathingKeys(SeatedPuppet.Plan);

    private const ulong GroundStableId = 1;
    private const ulong CursorAnchorStableId = 2;
    private const ulong FirstEntityStableId = 100;

    private sealed class FellaState
    {
        public required SandboxEntityDef Def;
        public required Ragdoll Ragdoll;
        public required Box3DSoaBodyHandle[] PartBodies;
        public required ulong FirstStableId;
        public Box3DSoaBodyHandle? StoolBody;
        public ulong StoolStableId;
        public string? StoolSeatEntityId;
        public Box3DSoaJointHandle? StoolJoint;
        public Box3DSoaBodyHandle? FreezeAnchor;
        public Box3DSoaJointHandle? FreezeJoint;
        public required Physiology Physiology;
        public required Actor Actor;
        public required FellaTouchState Touch;
        public required FellaBalanceState Balance;
        public bool LiveRestrained;
        public double Owed;
        public int WoundCount;
        public ulong WoundedPartMask;
        public ulong TraitSeed;
        public bool SeesDeadBody;
    }

    private sealed class PropState
    {
        public required SandboxEntityDef Def;
        public required Box3DSoaBodyHandle Body;
        public required ulong StableId;
        public Box3DSoaBodyHandle? FreezeAnchor;
        public Box3DSoaJointHandle? FreezeJoint;
    }

    private sealed class PainBoxState
    {
        public required SandboxEntityDef Def;
        public required SplitMix64 Rng;
        public double LastIntensity;
    }

    private sealed class EmitterState
    {
        public required SandboxEntityDef Def;
        public required SplitMix64 Rng;
        public double LastIntensity;
    }

    private sealed class RopeRuntime
    {
        public required Box3DSoaParticleHandle[] Particles;
        public required Box3DSoaConstraintHandle[] Distances;
        public required Box3DSoaConstraintHandle[] Attachments;
        public int AgeTicks;
        public float SmoothedTension;
        public float SmoothedForceA;
        public float SmoothedForceB;
    }

    private sealed class UserJointState
    {
        public required SandboxJointDef Def;
        public Box3DSoaJointHandle? Handle;
        public RopeRuntime? Rope;
    }

    private readonly Box3DSoaWorld _world;
    private readonly Blood _blood;
    private readonly BloodParameters _bloodParameters;
    private readonly SandboxSceneStore? _store;
    private readonly Box3DSoaBodyHandle _groundHandle;
    private readonly Box3DSoaBodyHandle _grabAnchor;
    private readonly PhysiologyPlan _physiologyPlan;
    private readonly int[] _stackOf;
    private readonly int _cutIndex, _bruiseIndex, _concussionIndex, _tearIndex, _analgesiaIndex, _clottingIndex, _strokeIndex;
    private readonly int _pelvisPart, _torsoPart, _headPart, _neckJoint, _headSense, _handLSense, _handRSense;
    private readonly uint _distalArmPartMask;
    private readonly BalanceRig _balanceRig;
    private readonly TouchParameters _touchParameters;
    private readonly int[] _severScratch;
    private readonly float[] _senseX, _senseY, _senseZ;
    private readonly float[] _strengths;
    private readonly Quat[] _targets;
    private readonly float[] _airLive, _airPooled, _airDrop;
    private readonly double[] _bleeds;

    private readonly List<string> _entityOrder = new();
    private readonly Dictionary<string, FellaState> _fellas = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PropState> _props = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PainBoxState> _painBoxes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EmitterState> _emitters = new(StringComparer.Ordinal);
    private readonly List<string> _jointOrder = new();
    private readonly Dictionary<string, UserJointState> _joints = new(StringComparer.Ordinal);
    private readonly Dictionary<ulong, (string EntityId, int PartIndex)> _stableToOwner = new();
    private const float MinAudioImpactSpeed = 1.2f;
    private const float MinAudioImpactImpulse = 25f;
    private const int MaxImpactQueue = 32;

    private readonly Queue<SandboxEvent> _events = new(32);
    private readonly Queue<SandboxImpactEvent> _impacts = new(MaxImpactQueue);

    private BoxStimulus[] _boxScratch = Array.Empty<BoxStimulus>();
    private BoxStimulus[] _fellaBoxScratch = Array.Empty<BoxStimulus>();
    private Emitter[] _emitterScratch = Array.Empty<Emitter>();
    private string[] _grabQueueScratch = Array.Empty<string>();
    private bool[] _grabJointVisited = Array.Empty<bool>();
    private bool _ropeSlotsDirty;

    private SandboxSceneDef _setup = SandboxPresets.EmptyFloor();
    private ulong _nextStableId = FirstEntityStableId;
    private int _idCounter;
    private long _tickIndex;
    private bool _disposed;

    private Box3DSoaJointHandle? _grabJoint;
    private string? _grabEntityId;
    private int _grabPartIndex = -1;
    private BodyPoint _grabTarget;
    private BodyPoint _grabAnchorOffset;

    public SandboxSession(
        SandboxSceneStore? store = null,
        BloodParameters? blood = null,
        int maxBodies = DefaultMaxBodies,
        int maxJoints = DefaultMaxJoints,
        int maxSensors = DefaultMaxSensors,
        TouchParameters? touch = null)
    {
        if (maxBodies <= 0) throw new ArgumentOutOfRangeException(nameof(maxBodies));
        if (maxJoints <= 0) throw new ArgumentOutOfRangeException(nameof(maxJoints));
        if (maxSensors < 0) throw new ArgumentOutOfRangeException(nameof(maxSensors));

        _store = store;
        _bloodParameters = blood ?? new BloodParameters();
        _touchParameters = touch ?? new TouchParameters();
        int factCapacity = checked(maxBodies * 8);

        _world = new Box3DSoaWorld(
            capacity: maxBodies,
            jointCapacity: maxJoints,
            factCapacity: factCapacity,
            particles: new Box3DSoaParticleCapacities(
                Particles: _bloodParameters.LiveCap + MaxRopeSlots * RopeParticles,
                Distances: MaxRopeSlots * (RopeParticles - 1),
                Bends: 0,
                Attachments: MaxRopeSlots * 2,
                Tethers: Math.Max(1024, MaxRopeSlots * 32),
                Materials: Math.Max(_bloodParameters.Material + 1, RopeMaterial + 1),
                Fluid: _bloodParameters.LiveCap,
                Wets: _bloodParameters.WetLanes,
                Sensors: maxSensors));

        try
        {
            _bloodParameters.ApplyTo(_world);
            _world.SetMaterial(RopeMaterial, friction: 0.6f, viscosity: 0f, wetFriction: 0.3f);
            _groundHandle = _world.AddStaticBox(GroundStableId, (0f, -0.5f, 0f), (20f, 0.5f, 20f), friction: 0.8f);
            _grabAnchor = _world.AddAnchor(CursorAnchorStableId, (0f, 0f, 0f));
            _blood = new Blood(_world, _bloodParameters);

            var plan = SeatedPuppet.Plan;
            _physiologyPlan = BuildSandboxPhysiologyPlan();
            _stackOf = _physiologyPlan.Resolve(plan);
            _cutIndex = _physiologyPlan.AfflictionIndex("Cut");
            _bruiseIndex = _physiologyPlan.AfflictionIndex("Bruise");
            _concussionIndex = _physiologyPlan.AfflictionIndex("Concussion");
            _tearIndex = _physiologyPlan.AfflictionIndex("Tear");
            _analgesiaIndex = _physiologyPlan.AfflictionIndex("Analgesia");
            _clottingIndex = _physiologyPlan.AfflictionIndex("Clotting");
            _strokeIndex = _physiologyPlan.AfflictionIndex("Stroke");
            _pelvisPart = plan.PartIndex("Pelvis");
            _torsoPart = plan.PartIndex("Torso");
            _headPart = plan.PartIndex("Head");
            _neckJoint = plan.JointIndex("Neck");
            _balanceRig = new BalanceRig(plan);
            _severScratch = new int[plan.Joints.Count];
            _headSense = plan.SenseIndex("Head");
            _handLSense = plan.SenseIndex("Hand", Side.Left);
            _handRSense = plan.SenseIndex("Hand", Side.Right);
            uint distalMask = 0u;
            foreach (var side in new[] { Side.Left, Side.Right })
            {
                distalMask |= 1u << plan.PartIndex("LowerArm", side);
                distalMask |= 1u << plan.PartIndex("Palm", side);
                distalMask |= 1u << plan.PartIndex("Thumb", side);
                distalMask |= 1u << plan.PartIndex("Fingers", side);
            }
            _distalArmPartMask = distalMask;

            _senseX = new float[plan.SensePoints.Count];
            _senseY = new float[plan.SensePoints.Count];
            _senseZ = new float[plan.SensePoints.Count];
            _strengths = new float[plan.Joints.Count];
            _targets = new Quat[plan.Joints.Count];
            _airLive = new float[plan.AirwayOpenings.Count];
            _airPooled = new float[plan.AirwayOpenings.Count];
            _airDrop = new float[plan.AirwayOpenings.Count];
            _bleeds = new double[plan.Parts.Count];
        }
        catch
        {
            _world.Dispose();
            throw;
        }
    }

    public SandboxMode Mode { get; private set; } = SandboxMode.Edit;

    public long TickIndex { get { Live(); return _tickIndex; } }

    public Box3DSoaView View { get { Live(); return _world.View; } }

    public BloodView BloodView { get { Live(); return _blood.Snapshot(); } }

    public BodyPlan FellaPlan => SeatedPuppet.Plan;

    public IReadOnlyList<SandboxEntityDef> Entities
    {
        get
        {
            Live();
            var list = new List<SandboxEntityDef>(_entityOrder.Count);
            var v = _world.View;
            foreach (string id in _entityOrder)
            {
                if (_fellas.TryGetValue(id, out var fella))
                {
                    var snap = fella.Def.Clone();
                    int lane = fella.Ragdoll.BodyLane(_pelvisPart);
                    snap.X = v.PositionX[lane];
                    snap.Y = v.PositionY[lane];
                    snap.Z = v.PositionZ[lane];
                    snap.RotX = v.RotationX[lane];
                    snap.RotY = v.RotationY[lane];
                    snap.RotZ = v.RotationZ[lane];
                    snap.RotW = v.RotationW[lane];
                    snap.Restrained = fella.LiveRestrained;
                    snap.SeatEntityId = fella.StoolSeatEntityId;
                    list.Add(snap);
                }
                else if (_props.TryGetValue(id, out var prop))
                {
                    var snap = prop.Def.Clone();
                    int lane = prop.Body.Lane;
                    snap.X = v.PositionX[lane];
                    snap.Y = v.PositionY[lane];
                    snap.Z = v.PositionZ[lane];
                    snap.RotX = v.RotationX[lane];
                    snap.RotY = v.RotationY[lane];
                    snap.RotZ = v.RotationZ[lane];
                    snap.RotW = v.RotationW[lane];
                    list.Add(snap);
                }
                else if (_painBoxes.TryGetValue(id, out var pb))
                {
                    list.Add(pb.Def.Clone());
                }
                else if (_emitters.TryGetValue(id, out var em))
                {
                    list.Add(em.Def.Clone());
                }
            }
            return list;
        }
    }

    public IReadOnlyList<SandboxJointDef> Joints
    {
        get
        {
            Live();
            var list = new List<SandboxJointDef>(_jointOrder.Count);
            foreach (string id in _jointOrder)
            {
                if (_joints.TryGetValue(id, out var joint))
                    list.Add(joint.Def.Clone());
            }
            return list;
        }
    }

    public void Play()
    {
        Live();
        Mode = SandboxMode.Play;
    }

    public void Pause()
    {
        Live();
        Mode = SandboxMode.Pause;
    }

    public void Step()
    {
        Live();
        if (Mode != SandboxMode.Play) return;
        StepTick();
    }

    public void StepOnce()
    {
        Live();
        if (Mode == SandboxMode.Edit) Mode = SandboxMode.Pause;
        StepTick();
    }

    public void ResetToSetup()
    {
        Live();
        ClearLiveWorld();
        _tickIndex = 0;
        _events.Clear();
        _impacts.Clear();
        Mode = SandboxMode.Edit;
        BuildFromSetup();
    }

    public void LoadScene(SandboxSceneDef scene)
    {
        Live();
        if (scene is null) throw new ArgumentNullException(nameof(scene));
        var validated = scene.Clone();
        validated.Validate();
        _setup = validated;
        ResetToSetup();
    }

    public SandboxSceneDef ExportScene()
    {
        Live();
        return _setup.Clone();
    }

    public void SaveScene(string key, string? name = null)
    {
        Live();
        var store = RequireStore();
        var toSave = _setup.Clone();
        if (!string.IsNullOrWhiteSpace(name))
            toSave.Name = name;
        store.Save(key, toSave);
        if (!string.IsNullOrWhiteSpace(name))
            _setup.Name = name;
    }

    public bool LoadSavedScene(string key)
    {
        Live();
        var loaded = RequireStore().Load(key);
        if (loaded is null) return false;
        LoadScene(loaded);
        return true;
    }

    public bool DeleteSavedScene(string key)
    {
        Live();
        return RequireStore().Delete(key);
    }

    public IReadOnlyList<SandboxSceneEntry> ListSavedScenes()
    {
        Live();
        return RequireStore().List();
    }

    public string SpawnFella(
        (float X, float Y, float Z) position = default,
        FellaBrainKind brain = FellaBrainKind.Office,
        bool restrained = true,
        double payment = 100.0,
        double slowScale = 20.0,
        string? name = null,
        string? id = null)
    {
        Live();
        string entityId = AllocEntityId(id, "fella");
        var def = new SandboxEntityDef
        {
            Id = entityId,
            Name = string.IsNullOrWhiteSpace(name) ? "Fella" : name,
            Kind = SandboxEntityKind.Fella,
            X = position.X,
            Y = position.Y,
            Z = position.Z,
            Brain = brain,
            Restrained = restrained,
            Payment = payment,
            SlowScale = slowScale,
        };
        var scene = new SandboxSceneDef { Entities = new List<SandboxEntityDef> { def } };
        scene.Validate();

        SpawnFellaInternal(def.Clone());
        if (Mode == SandboxMode.Edit) _setup.Entities.Add(def);
        return entityId;
    }

    public string SpawnProp(
        SandboxPropShape shape,
        (float X, float Y, float Z) position,
        (float X, float Y, float Z) size,
        float density = 500f,
        float friction = 0.6f,
        float restitution = 0f,
        bool frozen = false,
        (float X, float Y, float Z, float W) rotation = default,
        string? name = null,
        string? id = null)
    {
        Live();
        if (rotation == default) rotation = (0f, 0f, 0f, 1f);
        string entityId = AllocEntityId(id, "prop");
        var def = new SandboxEntityDef
        {
            Id = entityId,
            Name = string.IsNullOrWhiteSpace(name) ? shape.ToString() : name,
            Kind = SandboxEntityKind.Prop,
            Shape = shape,
            X = position.X,
            Y = position.Y,
            Z = position.Z,
            RotX = rotation.X,
            RotY = rotation.Y,
            RotZ = rotation.Z,
            RotW = rotation.W,
            Frozen = frozen,
            SizeX = size.X,
            SizeY = size.Y,
            SizeZ = size.Z,
            Density = density,
            Friction = friction,
            Restitution = restitution,
        };
        var scene = new SandboxSceneDef { Entities = new List<SandboxEntityDef> { def } };
        scene.Validate();

        SpawnPropInternal(def.Clone());
        if (Mode == SandboxMode.Edit) _setup.Entities.Add(def);
        return entityId;
    }

    public string SpawnPainBox(
        (float X, float Y, float Z) position,
        (float X, float Y, float Z) halfExtents,
        double intensity = 0.8,
        double rampSeconds = 2.0,
        double jitter = 0.1,
        string? name = null,
        string? id = null)
    {
        Live();
        string entityId = AllocEntityId(id, "pain-box");
        var def = new SandboxEntityDef
        {
            Id = entityId,
            Name = string.IsNullOrWhiteSpace(name) ? "Pain Box" : name,
            Kind = SandboxEntityKind.PainBox,
            X = position.X,
            Y = position.Y,
            Z = position.Z,
            SizeX = halfExtents.X,
            SizeY = halfExtents.Y,
            SizeZ = halfExtents.Z,
            Intensity = intensity,
            RampSeconds = rampSeconds,
            Jitter = jitter,
        };
        var scene = new SandboxSceneDef { Entities = new List<SandboxEntityDef> { def } };
        scene.Validate();

        SpawnPainBoxInternal(def.Clone());
        if (Mode == SandboxMode.Edit) _setup.Entities.Add(def);
        return entityId;
    }

    public string SpawnEmitter(
        Channel channel,
        (float X, float Y, float Z) position,
        float radius = 10f,
        double intensity = 0.3,
        double onsetSeconds = 0.0,
        double? periodSeconds = null,
        double durationSeconds = 0.0,
        double jitter = 0.1,
        double rampSeconds = 0.0,
        string? name = null,
        string? id = null)
    {
        Live();
        string entityId = AllocEntityId(id, "emitter");
        var def = new SandboxEntityDef
        {
            Id = entityId,
            Name = string.IsNullOrWhiteSpace(name) ? $"Emitter ({channel})" : name,
            Kind = SandboxEntityKind.Emitter,
            Channel = channel,
            X = position.X,
            Y = position.Y,
            Z = position.Z,
            Radius = radius,
            Intensity = intensity,
            OnsetSeconds = onsetSeconds,
            PeriodSeconds = periodSeconds,
            DurationSeconds = durationSeconds,
            Jitter = jitter,
            RampSeconds = rampSeconds,
        };
        var scene = new SandboxSceneDef { Entities = new List<SandboxEntityDef> { def } };
        scene.Validate();

        SpawnEmitterInternal(def.Clone());
        if (Mode == SandboxMode.Edit) _setup.Entities.Add(def);
        return entityId;
    }

    public string DuplicateEntity(string id, (float X, float Y, float Z) offset = default, string? newId = null)
    {
        Live();
        var src = FindLiveDef(id) ?? throw new ArgumentException($"Unknown entity '{id}'.", nameof(id));
        var copy = src.Clone();
        string prefix = copy.Kind switch
        {
            SandboxEntityKind.Fella => "fella",
            SandboxEntityKind.Prop => "prop",
            SandboxEntityKind.PainBox => "pain-box",
            SandboxEntityKind.Emitter => "emitter",
            _ => "entity",
        };
        copy.Id = AllocEntityId(newId, prefix);
        copy.Name = $"{src.Name} Copy";
        copy.X += offset.X;
        copy.Y += offset.Y;
        copy.Z += offset.Z;
        if (copy.Kind == SandboxEntityKind.Fella
            && (_fellas.TryGetValue(id, out var srcFella) && srcFella.StoolSeatEntityId is not null
                || !string.IsNullOrEmpty(copy.SeatEntityId)))
        {
            copy.SeatEntityId = null;
            copy.Restrained = false;
        }

        switch (copy.Kind)
        {
            case SandboxEntityKind.Fella:
                SpawnFellaInternal(copy.Clone());
                break;
            case SandboxEntityKind.Prop:
                SpawnPropInternal(copy.Clone());
                break;
            case SandboxEntityKind.PainBox:
                SpawnPainBoxInternal(copy.Clone());
                break;
            case SandboxEntityKind.Emitter:
                SpawnEmitterInternal(copy.Clone());
                break;
        }
        if (Mode == SandboxMode.Edit) _setup.Entities.Add(copy);
        return copy.Id;
    }

    public bool RemoveEntity(string id)
    {
        Live();
        if (string.IsNullOrWhiteSpace(id)) return false;

        if (_grabEntityId == id) EndGrab();

        // Drop connected user joints first.
        for (int i = _jointOrder.Count - 1; i >= 0; i--)
        {
            string jid = _jointOrder[i];
            if (_joints.TryGetValue(jid, out var j) && (j.Def.EntityAId == id || j.Def.EntityBId == id))
                RemoveUserJointInternal(jid, updateSetup: Mode == SandboxMode.Edit);
        }

        bool removed = false;
        if (_fellas.TryGetValue(id, out var fella))
        {
            TeardownFella(fella);
            _fellas.Remove(id);
            removed = true;
        }
        else if (_props.TryGetValue(id, out var prop))
        {
            foreach (var seated in _fellas.Values)
            {
                if (seated.StoolSeatEntityId == id)
                {
                    ReleaseStoolRestraint(seated);
                    seated.LiveRestrained = false;
                    seated.Def.Restrained = false;
                    seated.Def.SeatEntityId = null;
                    if (Mode == SandboxMode.Edit)
                    {
                        var fs = FindSetupEntity(seated.Def.Id);
                        if (fs is not null)
                        {
                            fs.Restrained = false;
                            fs.SeatEntityId = null;
                        }
                    }
                }
            }
            TeardownProp(prop);
            _props.Remove(id);
            removed = true;
        }
        else if (_painBoxes.Remove(id) || _emitters.Remove(id))
        {
            removed = true;
        }

        if (!removed) return false;
        _entityOrder.Remove(id);
        if (Mode == SandboxMode.Edit)
            _setup.Entities.RemoveAll(e => e.Id == id);
        return true;
    }

    public void RenameEntity(string id, string name)
    {
        Live();
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Entity name must be non-empty.", nameof(name));
        var def = FindLiveDef(id) ?? throw new ArgumentException($"Unknown entity '{id}'.", nameof(id));
        def.Name = name;
        if (Mode == SandboxMode.Edit)
        {
            var setupDef = FindSetupEntity(id);
            if (setupDef is not null) setupDef.Name = name;
        }
    }

    public void SetEntityTransform(string id, (float X, float Y, float Z) position, (float X, float Y, float Z, float W)? rotation = null)
    {
        Live();
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z))
            throw new ArgumentException("Position must be finite.", nameof(position));
        (float X, float Y, float Z, float W)? normalizedRotation = null;
        if (rotation is { } r)
        {
            float len2 = r.X * r.X + r.Y * r.Y + r.Z * r.Z + r.W * r.W;
            if (!float.IsFinite(len2) || len2 <= 0f) throw new ArgumentException("Rotation must be finite and non-zero.", nameof(rotation));
            var u = NormalizeQuat(r);
            normalizedRotation = (u.X, u.Y, u.Z, u.W);
        }

        if (_props.TryGetValue(id, out var prop))
        {
            var q = normalizedRotation ?? NormalizeTuple((prop.Def.RotX, prop.Def.RotY, prop.Def.RotZ, prop.Def.RotW));
            bool wasFrozen = prop.Def.Frozen;
            if (wasFrozen) UnfreezeBody(ref prop.FreezeAnchor, ref prop.FreezeJoint);
            _world.SetBodyMotion(prop.Body, position: position, rotation: q, linearVelocity: (0f, 0f, 0f), angularVelocity: (0f, 0f, 0f));
            prop.Def.X = position.X; prop.Def.Y = position.Y; prop.Def.Z = position.Z;
            prop.Def.RotX = q.X; prop.Def.RotY = q.Y; prop.Def.RotZ = q.Z; prop.Def.RotW = q.W;
            if (wasFrozen) FreezeBody(prop.Body, ref prop.FreezeAnchor, ref prop.FreezeJoint);
            if (Mode == SandboxMode.Edit)
            {
                var s = FindSetupEntity(id)!;
                s.X = position.X; s.Y = position.Y; s.Z = position.Z;
                s.RotX = q.X; s.RotY = q.Y; s.RotZ = q.Z; s.RotW = q.W;
            }
            List<string>? seatedIds = null;
            foreach (var (fid, seated) in _fellas)
            {
                if (seated.StoolSeatEntityId == id && !seated.Physiology.Dead)
                    (seatedIds ??= new List<string>()).Add(fid);
            }
            if (seatedIds is not null)
            {
                foreach (string fid in seatedIds)
                    SitFellaOnInternal(fid, id, updateSetup: false);
            }
            return;
        }

        if (_painBoxes.TryGetValue(id, out var pb))
        {
            pb.Def.X = position.X; pb.Def.Y = position.Y; pb.Def.Z = position.Z;
            if (normalizedRotation is { } rot) { pb.Def.RotX = rot.X; pb.Def.RotY = rot.Y; pb.Def.RotZ = rot.Z; pb.Def.RotW = rot.W; }
            if (Mode == SandboxMode.Edit)
            {
                var s = FindSetupEntity(id)!;
                s.X = pb.Def.X; s.Y = pb.Def.Y; s.Z = pb.Def.Z;
                s.RotX = pb.Def.RotX; s.RotY = pb.Def.RotY; s.RotZ = pb.Def.RotZ; s.RotW = pb.Def.RotW;
            }
            return;
        }

        if (_emitters.TryGetValue(id, out var em))
        {
            em.Def.X = position.X; em.Def.Y = position.Y; em.Def.Z = position.Z;
            if (normalizedRotation is { } rot) { em.Def.RotX = rot.X; em.Def.RotY = rot.Y; em.Def.RotZ = rot.Z; em.Def.RotW = rot.W; }
            if (Mode == SandboxMode.Edit)
            {
                var s = FindSetupEntity(id)!;
                s.X = em.Def.X; s.Y = em.Def.Y; s.Z = em.Def.Z;
                s.RotX = em.Def.RotX; s.RotY = em.Def.RotY; s.RotZ = em.Def.RotZ; s.RotW = em.Def.RotW;
            }
            return;
        }

        if (_fellas.TryGetValue(id, out var fella))
        {
            if (Mode != SandboxMode.Edit)
                throw new InvalidOperationException("Cannot reposition a Fella via SetEntityTransform outside Edit mode; use grab or ResetToSetup.");
            var s = FindSetupEntity(id)!;
            var q = normalizedRotation ?? NormalizeTuple((s.RotX, s.RotY, s.RotZ, s.RotW));
            s.X = position.X; s.Y = position.Y; s.Z = position.Z;
            s.RotX = q.X; s.RotY = q.Y; s.RotZ = q.Z; s.RotW = q.W;
            fella.Def.X = position.X; fella.Def.Y = position.Y; fella.Def.Z = position.Z;
            fella.Def.RotX = q.X; fella.Def.RotY = q.Y; fella.Def.RotZ = q.Z; fella.Def.RotW = q.W;
            if (!string.IsNullOrEmpty(s.SeatEntityId) || !string.IsNullOrEmpty(fella.Def.SeatEntityId))
            {
                s.SeatEntityId = null;
                s.Restrained = false;
                fella.Def.SeatEntityId = null;
                fella.Def.Restrained = false;
            }
            ResetToSetup();
            return;
        }

        throw new ArgumentException($"Unknown entity '{id}'.", nameof(id));
    }

    public void SetEntityFrozen(string id, bool frozen)
    {
        Live();
        if (_props.TryGetValue(id, out var prop))
        {
            if (prop.Def.Frozen != frozen)
            {
                if (frozen)
                {
                    _world.SetBodyMotion(prop.Body, linearVelocity: (0f, 0f, 0f), angularVelocity: (0f, 0f, 0f));
                    FreezeBody(prop.Body, ref prop.FreezeAnchor, ref prop.FreezeJoint);
                }
                else
                {
                    UnfreezeBody(ref prop.FreezeAnchor, ref prop.FreezeJoint);
                }
                prop.Def.Frozen = frozen;
            }
            if (Mode == SandboxMode.Edit)
            {
                var s = FindSetupEntity(id);
                if (s is not null) s.Frozen = frozen;
            }
            return;
        }

        if (_fellas.TryGetValue(id, out var fella))
        {
            if (fella.Def.Frozen != frozen)
            {
                var pelvis = fella.PartBodies[_pelvisPart];
                if (frozen)
                {
                    _world.SetBodyMotion(pelvis, linearVelocity: (0f, 0f, 0f), angularVelocity: (0f, 0f, 0f));
                    FreezeBody(pelvis, ref fella.FreezeAnchor, ref fella.FreezeJoint);
                }
                else
                {
                    UnfreezeBody(ref fella.FreezeAnchor, ref fella.FreezeJoint);
                }
                fella.Def.Frozen = frozen;
            }
            if (Mode == SandboxMode.Edit)
            {
                var s = FindSetupEntity(id);
                if (s is not null) s.Frozen = frozen;
            }
            return;
        }

        throw new ArgumentException($"Entity '{id}' cannot be frozen (unknown or not a Fella/Prop).", nameof(id));
    }

    public void SetPropSize(string id, (float X, float Y, float Z) size)
    {
        Live();
        if (!_props.TryGetValue(id, out var prop))
            throw new ArgumentException($"Unknown prop '{id}'.", nameof(id));

        if (!float.IsFinite(size.X) || size.X <= 0f) throw new ArgumentOutOfRangeException(nameof(size));
        if (prop.Def.Shape != SandboxPropShape.Sphere && (!float.IsFinite(size.Y) || size.Y <= 0f))
            throw new ArgumentOutOfRangeException(nameof(size));
        if (prop.Def.Shape == SandboxPropShape.Box && (!float.IsFinite(size.Z) || size.Z <= 0f))
            throw new ArgumentOutOfRangeException(nameof(size));

        if (_grabEntityId == id) EndGrab();

        var v = _world.View;
        int lane = prop.Body.Lane;
        var pos = (v.PositionX[lane], v.PositionY[lane], v.PositionZ[lane]);
        var rot = (v.RotationX[lane], v.RotationY[lane], v.RotationZ[lane], v.RotationW[lane]);
        var vel = (v.VelocityX[lane], v.VelocityY[lane], v.VelocityZ[lane]);

        // Detach live user joints referencing this prop, rebuild body, then reattach.
        var connected = new List<SandboxJointDef>();
        int connectedRopes = 0;
        for (int i = _jointOrder.Count - 1; i >= 0; i--)
        {
            string jid = _jointOrder[i];
            if (_joints.TryGetValue(jid, out var j) && (j.Def.EntityAId == id || j.Def.EntityBId == id))
            {
                connected.Add(j.Def.Clone());
                if (j.Rope is not null) connectedRopes++;
            }
        }

        if (connectedRopes > 0 &&
            (_world.FreeParticleSlots < connectedRopes * RopeParticles ||
             _world.FreeDistanceSlots < connectedRopes * (RopeParticles - 1) ||
             _world.FreeAttachmentSlots < connectedRopes * 2))
        {
            if (Mode == SandboxMode.Edit)
            {
                var setupEntity = FindSetupEntity(id)!;
                setupEntity.SizeX = size.X; setupEntity.SizeY = size.Y; setupEntity.SizeZ = size.Z;
                ClearLiveWorld();
                BuildFromSetup();
                return;
            }
            throw new InvalidOperationException($"Cannot resize '{id}' while paused: insufficient non-tombstoned rope slots for {connectedRopes} attached rope(s) until the simulation steps.");
        }

        for (int i = 0; i < connected.Count; i++)
            RemoveUserJointInternal(connected[i].Id, updateSetup: false);

        List<string>? seatedIds = null;
        foreach (var (fid, seated) in _fellas)
        {
            if (seated.StoolSeatEntityId != id) continue;
            ReleaseStoolRestraint(seated);
            if (!seated.Physiology.Dead)
            {
                (seatedIds ??= new List<string>()).Add(fid);
            }
            else
            {
                seated.LiveRestrained = false;
                seated.Def.Restrained = false;
                seated.Def.SeatEntityId = null;
                if (Mode == SandboxMode.Edit)
                {
                    var fs = FindSetupEntity(fid);
                    if (fs is not null)
                    {
                        fs.Restrained = false;
                        fs.SeatEntityId = null;
                    }
                }
            }
        }

        bool frozen = prop.Def.Frozen;
        if (frozen) UnfreezeBody(ref prop.FreezeAnchor, ref prop.FreezeJoint);
        _stableToOwner.Remove(prop.StableId);
        _world.RemoveBody(prop.Body);

        prop.Def.SizeX = size.X;
        prop.Def.SizeY = size.Y;
        prop.Def.SizeZ = size.Z;
        prop.Def.X = pos.Item1; prop.Def.Y = pos.Item2; prop.Def.Z = pos.Item3;
        prop.Def.RotX = rot.Item1; prop.Def.RotY = rot.Item2; prop.Def.RotZ = rot.Item3; prop.Def.RotW = rot.Item4;

        prop.StableId = _nextStableId++;
        prop.Body = CreatePropBody(prop.Def, prop.StableId, pos, rot);
        if (!frozen) _world.SetBodyMotion(prop.Body, linearVelocity: vel);
        _stableToOwner[prop.StableId] = (id, -1);
        if (frozen) FreezeBody(prop.Body, ref prop.FreezeAnchor, ref prop.FreezeJoint);

        for (int i = connected.Count - 1; i >= 0; i--)
            CreateUserJointInternal(connected[i], updateSetup: false);

        if (seatedIds is not null)
        {
            foreach (string fid in seatedIds)
                SitFellaOnInternal(fid, id, updateSetup: false);
        }

        if (Mode == SandboxMode.Edit)
        {
            var s = FindSetupEntity(id)!;
            s.SizeX = size.X; s.SizeY = size.Y; s.SizeZ = size.Z;
        }
    }

    public void SetPainBoxIntensity(string id, double intensity)
    {
        Live();
        if (!_painBoxes.TryGetValue(id, out var pb))
            throw new ArgumentException($"Unknown PainBox '{id}'.", nameof(id));
        if (!double.IsFinite(intensity) || intensity < 0.0 || intensity > PainBox.MaxLevel)
            throw new ArgumentOutOfRangeException(nameof(intensity), intensity, $"Intensity must be in [0, {PainBox.MaxLevel}].");
        pb.Def.Intensity = intensity;
        pb.LastIntensity = Math.Min(pb.LastIntensity, intensity);
        if (Mode == SandboxMode.Edit)
        {
            var s = FindSetupEntity(id);
            if (s is not null) s.Intensity = intensity;
        }
    }

    public void SetPainBoxExtents(string id, (float X, float Y, float Z) halfExtents)
    {
        Live();
        if (!_painBoxes.TryGetValue(id, out var pb))
            throw new ArgumentException($"Unknown PainBox '{id}'.", nameof(id));
        if (!float.IsFinite(halfExtents.X) || halfExtents.X <= 0f ||
            !float.IsFinite(halfExtents.Y) || halfExtents.Y <= 0f ||
            !float.IsFinite(halfExtents.Z) || halfExtents.Z <= 0f)
            throw new ArgumentOutOfRangeException(nameof(halfExtents));
        pb.Def.SizeX = halfExtents.X; pb.Def.SizeY = halfExtents.Y; pb.Def.SizeZ = halfExtents.Z;
        if (Mode == SandboxMode.Edit)
        {
            var s = FindSetupEntity(id);
            if (s is not null) { s.SizeX = halfExtents.X; s.SizeY = halfExtents.Y; s.SizeZ = halfExtents.Z; }
        }
    }

    public void SetPainBoxSchedule(string id, double rampSeconds, double jitter)
    {
        Live();
        if (!_painBoxes.TryGetValue(id, out var pb))
            throw new ArgumentException($"Unknown PainBox '{id}'.", nameof(id));
        if (!double.IsFinite(rampSeconds) || rampSeconds < 0.0) throw new ArgumentOutOfRangeException(nameof(rampSeconds));
        if (!double.IsFinite(jitter) || jitter < 0.0) throw new ArgumentOutOfRangeException(nameof(jitter));
        pb.Def.RampSeconds = rampSeconds;
        pb.Def.Jitter = jitter;
        if (Mode == SandboxMode.Edit)
        {
            var s = FindSetupEntity(id);
            if (s is not null) { s.RampSeconds = rampSeconds; s.Jitter = jitter; }
        }
    }

    public void SetEmitterIntensity(string id, double intensity)
    {
        Live();
        if (!_emitters.TryGetValue(id, out var em))
            throw new ArgumentException($"Unknown Emitter '{id}'.", nameof(id));
        if (!double.IsFinite(intensity) || intensity < 0.0) throw new ArgumentOutOfRangeException(nameof(intensity));
        em.Def.Intensity = intensity;
        em.LastIntensity = Math.Min(em.LastIntensity, intensity);
        if (Mode == SandboxMode.Edit)
        {
            var s = FindSetupEntity(id);
            if (s is not null) s.Intensity = intensity;
        }
    }

    public void SetEmitterChannel(string id, Channel channel)
    {
        Live();
        if (!_emitters.TryGetValue(id, out var em))
            throw new ArgumentException($"Unknown Emitter '{id}'.", nameof(id));
        em.Def.Channel = channel;
        if (Mode == SandboxMode.Edit)
        {
            var s = FindSetupEntity(id);
            if (s is not null) s.Channel = channel;
        }
    }

    public void SetEmitterRadius(string id, float radius)
    {
        Live();
        if (!_emitters.TryGetValue(id, out var em))
            throw new ArgumentException($"Unknown Emitter '{id}'.", nameof(id));
        if (!float.IsFinite(radius) || radius <= 0f) throw new ArgumentOutOfRangeException(nameof(radius));
        em.Def.Radius = radius;
        if (Mode == SandboxMode.Edit)
        {
            var s = FindSetupEntity(id);
            if (s is not null) s.Radius = radius;
        }
    }

    public void SetEmitterSchedule(string id, double onsetSeconds, double? periodSeconds, double durationSeconds, double jitter, double rampSeconds = 0.0)
    {
        Live();
        if (!_emitters.TryGetValue(id, out var em))
            throw new ArgumentException($"Unknown Emitter '{id}'.", nameof(id));
        if (!double.IsFinite(onsetSeconds) || onsetSeconds < 0.0) throw new ArgumentOutOfRangeException(nameof(onsetSeconds));
        if (periodSeconds is { } p && (!double.IsFinite(p) || p <= 0.0)) throw new ArgumentOutOfRangeException(nameof(periodSeconds));
        if (!double.IsFinite(durationSeconds) || durationSeconds < 0.0) throw new ArgumentOutOfRangeException(nameof(durationSeconds));
        if (!double.IsFinite(jitter) || jitter < 0.0) throw new ArgumentOutOfRangeException(nameof(jitter));
        if (!double.IsFinite(rampSeconds) || rampSeconds < 0.0) throw new ArgumentOutOfRangeException(nameof(rampSeconds));

        em.Def.OnsetSeconds = onsetSeconds;
        em.Def.PeriodSeconds = periodSeconds;
        em.Def.DurationSeconds = durationSeconds;
        em.Def.Jitter = jitter;
        em.Def.RampSeconds = rampSeconds;
        if (Mode == SandboxMode.Edit)
        {
            var s = FindSetupEntity(id);
            if (s is not null)
            {
                s.OnsetSeconds = onsetSeconds;
                s.PeriodSeconds = periodSeconds;
                s.DurationSeconds = durationSeconds;
                s.Jitter = jitter;
                s.RampSeconds = rampSeconds;
            }
        }
    }

    public void SetFellaBrain(string id, FellaBrainKind brain, double? payment = null)
    {
        Live();
        if (!_fellas.TryGetValue(id, out var fella))
            throw new ArgumentException($"Unknown Fella '{id}'.", nameof(id));
        if (payment is { } pay && (!double.IsFinite(pay) || pay < 0.0))
            throw new ArgumentOutOfRangeException(nameof(payment));

        fella.Def.Brain = brain;
        if (payment.HasValue) fella.Def.Payment = payment.Value;

        if (SeveredJointMask(id) != 0u)
        {
            if (_grabEntityId == id) EndGrab();
            for (int i = _jointOrder.Count - 1; i >= 0; i--)
            {
                string jid = _jointOrder[i];
                if (_joints.TryGetValue(jid, out var uj) && (uj.Def.EntityAId == id || uj.Def.EntityBId == id))
                    RemoveUserJointInternal(jid, updateSetup: Mode == SandboxMode.Edit);
            }
            string? seatEntityId = fella.StoolSeatEntityId;
            int orderIndex = _entityOrder.IndexOf(id);
            TeardownFella(fella);
            _fellas.Remove(id);
            if (orderIndex >= 0) _entityOrder.RemoveAt(orderIndex);

            if (!string.IsNullOrEmpty(seatEntityId))
            {
                fella.Def.SeatEntityId = seatEntityId;
                fella.Def.Restrained = _props.ContainsKey(seatEntityId);
            }
            SpawnFellaInternal(fella.Def);
            if (orderIndex >= 0 && orderIndex < _entityOrder.Count - 1)
            {
                _entityOrder.RemoveAt(_entityOrder.Count - 1);
                _entityOrder.Insert(orderIndex, id);
            }
            if (!string.IsNullOrEmpty(seatEntityId) && _props.ContainsKey(seatEntityId))
            {
                SitFellaOnInternal(id, seatEntityId, updateSetup: false);
            }
        }
        else
        {
            var (phys, actor) = CreateFellaMind(fella.Def, fella.TraitSeed);
            fella.Physiology = phys;
            fella.Actor = actor;
            fella.Owed = 0.0;
            fella.WoundCount = 0;
            fella.WoundedPartMask = 0;
            _blood.ClearWounds(fella.Ragdoll);
            fella.Touch.Reset(_tickIndex, _world.View, fella.Ragdoll);
            fella.Balance.Reset();
            fella.SeesDeadBody = false;
        }

        if (Mode == SandboxMode.Edit)
        {
            var s = FindSetupEntity(id);
            if (s is not null)
            {
                s.Brain = brain;
                if (payment.HasValue) s.Payment = payment.Value;
            }
        }
    }

    public void ReleaseFellaRestraints(string id)
    {
        Live();
        if (!_fellas.TryGetValue(id, out var fella))
            throw new ArgumentException($"Unknown Fella '{id}'.", nameof(id));

        ReleaseStoolRestraint(fella);
        fella.LiveRestrained = false;
        fella.Def.Restrained = false;
        fella.Def.SeatEntityId = null;
        fella.Balance.Reset();

        if (Mode == SandboxMode.Edit)
        {
            var s = FindSetupEntity(id);
            if (s is not null)
            {
                s.Restrained = false;
                s.SeatEntityId = null;
            }
        }
    }

    public void SitFellaOn(string fellaId, string seatEntityId) =>
        SitFellaOnInternal(fellaId, seatEntityId, updateSetup: Mode == SandboxMode.Edit);

    private void SitFellaOnInternal(string fellaId, string seatEntityId, bool updateSetup)
    {
        Live();
        if (!_fellas.TryGetValue(fellaId, out var fella))
            throw new ArgumentException($"Unknown Fella '{fellaId}'.", nameof(fellaId));
        if (fella.Physiology.Dead)
            throw new InvalidOperationException($"Cannot sit dead Fella '{fellaId}'.");
        if (!_props.TryGetValue(seatEntityId, out var seat))
            throw new ArgumentException($"Unknown seat prop '{seatEntityId}'.", nameof(seatEntityId));

        ReleaseStoolRestraint(fella);
        bool wasFrozen = fella.Def.Frozen;
        if (wasFrozen) UnfreezeBody(ref fella.FreezeAnchor, ref fella.FreezeJoint);

        var v = _world.View;
        int seatLane = seat.Body.Lane;
        float seatX = v.PositionX[seatLane];
        float seatY = v.PositionY[seatLane];
        float seatZ = v.PositionZ[seatLane];
        float seatTopY = seatY + seat.Def.SizeY;

        int pelvisLane = fella.PartBodies[_pelvisPart].Lane;
        var plan = SeatedPuppet.Plan;
        var pelvisPlan = plan.Parts[_pelvisPart];
        float targetX = seatX;
        float targetY = seatTopY + 0.14f;
        float targetZ = seatZ;
        float dx = targetX - pelvisPlan.Position.X;
        float dy = targetY - pelvisPlan.Position.Y;
        float dz = targetZ - pelvisPlan.Position.Z;

        // Pose from the canonical plan so thighs clear the chair seat (+Z) and shins/feet rest
        // above the floor (-Y) instead of plunging straight legs half a meter underground.
        var thighSpin = Quat.FromAxisAngle(1f, 0f, 0f, -MathF.PI * 0.5f);
        var partPos = new (float X, float Y, float Z)[plan.Parts.Count];
        var partRot = new Quat[plan.Parts.Count];
        for (int p = 0; p < plan.Parts.Count; p++)
        {
            var pd = plan.Parts[p];
            partPos[p] = (pd.Position.X + dx, pd.Position.Y + dy, pd.Position.Z + dz);
            partRot[p] = pd.Rotation;
        }
        foreach (var side in new[] { Side.Left, Side.Right })
        {
            int thighIdx = plan.PartIndex("Thigh", side);
            int shinIdx = plan.PartIndex("Shin", side);
            int footIdx = plan.PartIndex("Foot", side);
            int hipIdx = plan.JointIndex("Hip", side);
            int kneeIdx = plan.JointIndex("Knee", side);

            var hipAnchor = plan.Joints[hipIdx].Anchor;
            var kneeAnchor = plan.Joints[kneeIdx].Anchor;

            var thighRel = (
                plan.Parts[thighIdx].Position.X - hipAnchor.X,
                plan.Parts[thighIdx].Position.Y - hipAnchor.Y,
                plan.Parts[thighIdx].Position.Z - hipAnchor.Z);
            thighSpin.Rotate(thighRel.Item1, thighRel.Item2, thighRel.Item3, out float tRx, out float tRy, out float tRz);
            partPos[thighIdx] = (hipAnchor.X + dx + tRx, hipAnchor.Y + dy + tRy, hipAnchor.Z + dz + tRz);
            partRot[thighIdx] = MultiplyQuat(thighSpin, plan.Parts[thighIdx].Rotation);

            var kneeRel = (
                kneeAnchor.X - hipAnchor.X,
                kneeAnchor.Y - hipAnchor.Y,
                kneeAnchor.Z - hipAnchor.Z);
            thighSpin.Rotate(kneeRel.Item1, kneeRel.Item2, kneeRel.Item3, out float kRx, out float kRy, out float kRz);
            float seatedKneeX = hipAnchor.X + dx + kRx;
            float seatedKneeY = hipAnchor.Y + dy + kRy;
            float seatedKneeZ = hipAnchor.Z + dz + kRz;

            float sDx = seatedKneeX - kneeAnchor.X;
            float sDy = seatedKneeY - kneeAnchor.Y;
            float sDz = seatedKneeZ - kneeAnchor.Z;
            partPos[shinIdx] = (plan.Parts[shinIdx].Position.X + sDx, plan.Parts[shinIdx].Position.Y + sDy, plan.Parts[shinIdx].Position.Z + sDz);
            partPos[footIdx] = (plan.Parts[footIdx].Position.X + sDx, plan.Parts[footIdx].Position.Y + sDy, plan.Parts[footIdx].Position.Z + sDz);
        }

        for (int p = 0; p < fella.PartBodies.Length; p++)
        {
            var handle = fella.PartBodies[p];
            var q = partRot[p];
            _world.SetBodyMotion(
                handle,
                position: partPos[p],
                rotation: (q.X, q.Y, q.Z, q.W),
                linearVelocity: (0f, 0f, 0f),
                angularVelocity: (0f, 0f, 0f));
        }

        var stoolJoint = _world.AddJoint(Box3DSoaJointKind.Weld, seat.Body.Lane, pelvisLane, (targetX, targetY, targetZ - 0.09f), (0f, 1f, 0f));

        fella.StoolBody = null;
        fella.StoolStableId = 0;
        fella.StoolSeatEntityId = seatEntityId;
        fella.StoolJoint = stoolJoint;
        fella.LiveRestrained = true;
        fella.Def.Restrained = true;
        fella.Def.SeatEntityId = seatEntityId;
        fella.Balance.Reset();

        if (wasFrozen) FreezeBody(fella.PartBodies[_pelvisPart], ref fella.FreezeAnchor, ref fella.FreezeJoint);

        if (updateSetup)
        {
            var s = FindSetupEntity(fellaId);
            if (s is not null)
            {
                s.SeatEntityId = seatEntityId;
                s.Restrained = true;
            }
        }
    }

    public string CreateJoint(
        SandboxJointKind kind,
        string entityAId,
        int partAIndex,
        string? entityBId,
        int? partBIndex,
        (float X, float Y, float Z) anchor,
        (float X, float Y, float Z) axis = default,
        float breakForce = float.PositiveInfinity,
        float breakTorque = float.PositiveInfinity,
        string? id = null,
        (float X, float Y, float Z)? anchorB = null,
        float restLength = 0f)
    {
        Live();
        if (axis == default) axis = (0f, 1f, 0f);
        var bPt = anchorB ?? anchor;
        if (!float.IsFinite(bPt.X) || !float.IsFinite(bPt.Y) || !float.IsFinite(bPt.Z))
            throw new ArgumentException("Joint anchorB must be finite.", nameof(anchorB));
        if (!float.IsFinite(restLength) || restLength < 0f)
            throw new ArgumentOutOfRangeException(nameof(restLength));
        string jointId = AllocJointId(id);
        var def = new SandboxJointDef
        {
            Id = jointId,
            Kind = kind,
            EntityAId = entityAId,
            PartAIndex = partAIndex,
            EntityBId = entityBId,
            PartBIndex = partBIndex,
            AnchorX = anchor.X,
            AnchorY = anchor.Y,
            AnchorZ = anchor.Z,
            AxisX = axis.X,
            AxisY = axis.Y,
            AxisZ = axis.Z,
            BreakForce = breakForce,
            BreakTorque = breakTorque,
            AnchorBX = bPt.X,
            AnchorBY = bPt.Y,
            AnchorBZ = bPt.Z,
            RestLength = restLength,
        };
        if (!float.IsFinite(def.AnchorX) || !float.IsFinite(def.AnchorY) || !float.IsFinite(def.AnchorZ))
            throw new ArgumentException("Joint anchor must be finite.", nameof(anchor));
        float axisLen2 = def.AxisX * def.AxisX + def.AxisY * def.AxisY + def.AxisZ * def.AxisZ;
        if (!float.IsFinite(axisLen2) || axisLen2 <= 0f)
            throw new ArgumentException("Joint axis must be finite and non-zero.", nameof(axis));
        if (float.IsNaN(def.BreakForce) || def.BreakForce < 0f)
            throw new ArgumentOutOfRangeException(nameof(breakForce));
        if (float.IsNaN(def.BreakTorque) || def.BreakTorque < 0f)
            throw new ArgumentOutOfRangeException(nameof(breakTorque));

        CreateUserJointInternal(def.Clone(), updateSetup: Mode == SandboxMode.Edit);
        return jointId;
    }

    public bool RemoveJoint(string jointId)
    {
        Live();
        return RemoveUserJointInternal(jointId, updateSetup: Mode == SandboxMode.Edit);
    }

    public (string EntityId, int PartIndex)? PartOf(ulong stableId)
    {
        Live();
        return _stableToOwner.TryGetValue(stableId, out var owner) ? owner : null;
    }

    public float BodyMass(string entityId, int partIndex)
    {
        Live();
        return _world.View.Mass[ResolveDynamicBodyLane(entityId, partIndex)];
    }

    public (float X, float Y, float Z)? JointOrigin(string jointId)
    {
        Live();
        if (string.IsNullOrWhiteSpace(jointId) || !_joints.TryGetValue(jointId, out var j)) return null;
        var v = _world.View;
        if (j.Rope is { } rope)
        {
            var pA = rope.Particles[RopeParticles / 2 - 1];
            var pB = rope.Particles[RopeParticles / 2];
            if ((uint)pA.Lane >= (uint)v.ParticleCount || v.ParticleLive[pA.Lane] == 0 || v.ParticleGeneration[pA.Lane] != pA.Generation)
                return null;
            if ((uint)pB.Lane >= (uint)v.ParticleCount || v.ParticleLive[pB.Lane] == 0 || v.ParticleGeneration[pB.Lane] != pB.Generation)
                return null;
            return (
                (v.ParticleX[pA.Lane] + v.ParticleX[pB.Lane]) * 0.5f,
                (v.ParticleY[pA.Lane] + v.ParticleY[pB.Lane]) * 0.5f,
                (v.ParticleZ[pA.Lane] + v.ParticleZ[pB.Lane]) * 0.5f);
        }
        if (j.Handle is not { } handle) return null;
        int lane = handle.Lane;
        if ((uint)lane >= (uint)v.JointCount ||
            v.JointGeneration[lane] != handle.Generation ||
            (Box3DSoaJointKind)v.JointKind[lane] == Box3DSoaJointKind.Removed)
            return null;
        return (v.JointOriginX[lane], v.JointOriginY[lane], v.JointOriginZ[lane]);
    }

    public bool TryGetRopePoints(string jointId, Span<BodyPoint> points, out int count)
    {
        Live();
        count = 0;
        if (string.IsNullOrWhiteSpace(jointId) || !_joints.TryGetValue(jointId, out var j) || j.Rope is not { } rope)
            return false;
        var v = _world.View;
        int n = Math.Min(points.Length, rope.Particles.Length);
        for (int i = 0; i < n; i++)
        {
            var ph = rope.Particles[i];
            if ((uint)ph.Lane >= (uint)v.ParticleCount ||
                v.ParticleLive[ph.Lane] == 0 ||
                v.ParticleGeneration[ph.Lane] != ph.Generation)
            {
                count = 0;
                return false;
            }
            points[i] = new BodyPoint(v.ParticleX[ph.Lane], v.ParticleY[ph.Lane], v.ParticleZ[ph.Lane]);
        }
        count = n;
        return true;
    }

    public SandboxPickHit? Raycast(BodyPoint origin, BodyPoint translation)
    {
        Live();
        var hit = _world.CastRayClosest((origin.X, origin.Y, origin.Z), (translation.X, translation.Y, translation.Z));
        if (!hit.Hit) return null;
        var pt = new BodyPoint(hit.Point.X, hit.Point.Y, hit.Point.Z);
        var nm = new BodyPoint(hit.Normal.X, hit.Normal.Y, hit.Normal.Z);
        if (hit.StableId == GroundStableId)
            return new SandboxPickHit(string.Empty, -1, hit.Lane, hit.StableId, pt, nm, IsGround: true);
        if (_stableToOwner.TryGetValue(hit.StableId, out var owner))
            return new SandboxPickHit(owner.EntityId, owner.PartIndex, hit.Lane, hit.StableId, pt, nm, IsGround: false);
        return null;
    }

    public void BeginGrab(
        string entityId,
        int partIndex,
        BodyPoint worldPoint,
        float stiffness = DefaultGrabStiffness,
        float damping = DefaultGrabDamping,
        float? maxForce = null)
    {
        Live();
        if (_grabJoint is not null) EndGrab();
        if (_world.FreeJointSlots < 1) throw new InvalidOperationException("No free joint slots available for grab.");

        int targetLane = ResolveDynamicBodyLane(entityId, partIndex);
        var v = _world.View;
        FellaState? grabFella = null;
        bool isFella = partIndex >= 0 && _fellas.TryGetValue(entityId, out grabFella);
        bool isSeveredPart = isFella && grabFella!.Physiology.IsPartSevered(partIndex);
        float resolvedStiffness = stiffness == DefaultGrabStiffness && isFella && !isSeveredPart
            ? Math.Clamp(DefaultGrabStiffness * MathF.Sqrt(0.85f / MathF.Max(v.Mass[targetLane], 0.15f)), DefaultGrabStiffness, 56f)
            : stiffness;
        float resolvedMaxForce;
        if (maxForce.HasValue)
        {
            resolvedMaxForce = maxForce.Value;
        }
        else
        {
            float connectedMass = ComputeConnectedDynamicMass(targetLane);
            float minFloor = isFella && !isSeveredPart ? 11250f : (isSeveredPart ? 30f : MinGrabForce);
            resolvedMaxForce = Math.Clamp(connectedMass * GrabAccelBudget, minFloor, MaxGrabForce);
        }
        int anchorLane = _grabAnchor.Lane;
        float ax = v.PositionX[anchorLane], ay = v.PositionY[anchorLane], az = v.PositionZ[anchorLane];
        _grabAnchorOffset = new BodyPoint(ax - worldPoint.X, ay - worldPoint.Y, az - worldPoint.Z);
        _grabTarget = worldPoint;
        _grabEntityId = entityId;
        _grabPartIndex = partIndex;
        _grabJoint = _world.AddMotorJoint(
            anchorLane,
            targetLane,
            (worldPoint.X, worldPoint.Y, worldPoint.Z),
            (resolvedStiffness, damping, resolvedMaxForce),
            (0f, 0f, 0f));
    }

    public void MoveGrab(BodyPoint worldPoint)
    {
        Live();
        if (_grabJoint is null) return;
        _grabTarget = worldPoint with { Y = MathF.Max(0f, worldPoint.Y) };
    }

    public void EndGrab()
    {
        Live();
        if (_grabJoint is { } joint)
        {
            _world.DestroyJoint(joint);
            _grabJoint = null;
        }
        _grabEntityId = null;
        _grabPartIndex = -1;
    }

    public void Poke(string entityId, int partIndex, BodyPoint worldPoint, BodyPoint impulse)
    {
        Live();
        int lane = ResolveDynamicBodyLane(entityId, partIndex);
        _world.ApplyImpulse(lane, (impulse.X, impulse.Y, impulse.Z), (worldPoint.X, worldPoint.Y, worldPoint.Z));
        if (Mode == SandboxMode.Play &&
            partIndex == _pelvisPart &&
            _fellas.TryGetValue(entityId, out var fella) &&
            !fella.Def.Frozen &&
            !fella.Physiology.Dead)
        {
            var v = _world.View;
            var inv = new Quat(v.RotationX[lane], v.RotationY[lane], v.RotationZ[lane], v.RotationW[lane]).Conjugate();
            inv.Rotate(
                worldPoint.X - v.PositionX[lane],
                worldPoint.Y - v.PositionY[lane],
                worldPoint.Z - v.PositionZ[lane],
                out float lx, out float ly, out float lz);

            if (MathF.Abs(lx) <= (float)_touchParameters.CrotchHalfWidth &&
                ly >= (float)_touchParameters.CrotchMinY &&
                ly <= (float)_touchParameters.CrotchMaxY &&
                lz >= (float)_touchParameters.CrotchMinZ &&
                lz <= (float)_touchParameters.CrotchMaxZ)
            {
                fella.Touch.Horny = Math.Min(1.0, fella.Touch.Horny + _touchParameters.PelvisPokeHornyBump);
            }
        }
    }

    public bool InjectPainkiller(string entityId)
    {
        Live();
        if (Mode != SandboxMode.Play) return false;
        if (!_fellas.TryGetValue(entityId, out var fella)) return false;
        if (fella.Physiology.Dead) return false;
        return fella.Physiology.AfflictRecycling(_analgesiaIndex, _pelvisPart, 0, 1.0);
    }

    public bool InjectClotting(string entityId) => InjectClotting(entityId, out _);

    public bool InjectClotting(string entityId, out bool causedStroke)
    {
        causedStroke = false;
        Live();
        if (Mode != SandboxMode.Play) return false;
        if (!_fellas.TryGetValue(entityId, out var fella)) return false;
        if (fella.Physiology.Dead) return false;
        if (fella.Physiology.HasActiveBleed)
            return fella.Physiology.AfflictRecycling(_clottingIndex, _pelvisPart, 0, 1.0);
        causedStroke = fella.Physiology.AfflictRecycling(_strokeIndex, _headPart, 0, 1.0);
        return causedStroke;
    }

    public bool InjectHorny(string entityId)
    {
        Live();
        if (Mode != SandboxMode.Play) return false;
        if (!_fellas.TryGetValue(entityId, out var fella)) return false;
        if (fella.Physiology.Dead) return false;
        fella.Touch.Horny = Math.Min(1.0, fella.Touch.Horny + _touchParameters.HornySyringeBump);
        return true;
    }

    private bool IsNeckRegion(int partIndex, float localX, float localY)
    {
        if (partIndex == _torsoPart)
            return localY >= _touchParameters.NeckTorsoMinLocalY && MathF.Abs(localX) <= _touchParameters.NeckTorsoHalfWidth;
        if (partIndex == _headPart)
            return localY <= _touchParameters.NeckRopeHeadMaxLocalY;
        return false;
    }

    public int ResolveWoundPart(string entityId, int partIndex, BodyPoint worldPoint)
    {
        Live();
        if (partIndex != _torsoPart) return partIndex;
        if (!_fellas.TryGetValue(entityId, out var fella)) return partIndex;
        if (fella.Ragdoll.IsSevered(_neckJoint)) return partIndex;

        int torsoLane = fella.Ragdoll.BodyLane(_torsoPart);
        var v = _world.View;
        var inv = new Quat(v.RotationX[torsoLane], v.RotationY[torsoLane], v.RotationZ[torsoLane], v.RotationW[torsoLane]).Conjugate();
        inv.Rotate(worldPoint.X - v.PositionX[torsoLane], worldPoint.Y - v.PositionY[torsoLane], worldPoint.Z - v.PositionZ[torsoLane],
            out float px, out float py, out _);
        return IsNeckRegion(_torsoPart, px, py) ? _headPart : partIndex;
    }

    public bool Wound(string entityId, int partIndex, BodyPoint worldPoint, BodyPoint worldNormal, WoundTool? tool = null)
    {
        Live();
        if (!_fellas.TryGetValue(entityId, out var fella)) return false;
        if ((uint)partIndex >= (uint)SeatedPuppet.Plan.Parts.Count) return false;

        partIndex = ResolveWoundPart(entityId, partIndex, worldPoint);
        tool ??= WoundTool.Knife;
        int lane = fella.Ragdoll.BodyLane(partIndex);
        var v = _world.View;
        var inv = new Quat(v.RotationX[lane], v.RotationY[lane], v.RotationZ[lane], v.RotationW[lane]).Conjugate();
        inv.Rotate(worldPoint.X - v.PositionX[lane], worldPoint.Y - v.PositionY[lane], worldPoint.Z - v.PositionZ[lane],
            out float px, out float py, out float pz);
        inv.Rotate(worldNormal.X, worldNormal.Y, worldNormal.Z, out float nx, out float ny, out float nz);

        if (!WoundTool.ApplyCut(fella.Physiology, _physiologyPlan, _stackOf, _cutIndex, partIndex, (px, py, pz), tool, recycle: true))
            return false;

        _blood.Open(fella.Ragdoll, partIndex, px, py, pz, nx, ny, nz);
        fella.WoundCount++;
        fella.WoundedPartMask |= 1UL << partIndex;
        if (!fella.Physiology.Dead)
            fella.Touch.TouchStimulus = Math.Min(_touchParameters.MaxTouchStimulus, fella.Touch.TouchStimulus + _touchParameters.CutTouchStimulusBump);
        return true;
    }

    public SandboxFellaState? GetFellaState(string id)
    {
        Live();
        if (!_fellas.TryGetValue(id, out var fella)) return null;

        fella.Ragdoll.ReadSensePoints(_senseX, _senseY, _senseZ);
        var v = _world.View;
        int pelvisLane = fella.Ragdoll.BodyLane(_pelvisPart);
        var d = fella.Actor.Drive;
        var p = fella.Physiology;
        return new SandboxFellaState(
            Id: fella.Def.Id,
            Brain: fella.Def.Brain,
            Restrained: fella.LiveRestrained,
            Frozen: fella.Def.Frozen,
            Pain: d.Pain,
            Strain: d.Strain,
            Arousal: d.Arousal,
            Will: d.Will,
            Resolve: p.Dead ? 0.0 : d.Resolve,
            AirHunger: d.AirHunger,
            WillBroken: d.WillBroken,
            Breaks: d.Breaks,
            Consciousness: p.Consciousness,
            BloodLoss: p.BloodLoss,
            Dead: p.Dead,
            DeathCause: p.Cause,
            AirwayLiquid: p.AirwayLiquid,
            Occlusion: p.Occlusion,
            LiquidAtAirway: p.LiquidAtAirway,
            AirwayBleed: p.AirwayBleed,
            AirwayOwed: fella.Owed,
            GoalIndex: fella.Actor.GoalIndex,
            GoalId: fella.Actor.Brain.Goals[fella.Actor.GoalIndex].Id,
            Pelvis: new BodyPoint(v.PositionX[pelvisLane], v.PositionY[pelvisLane], v.PositionZ[pelvisLane]),
            Head: new BodyPoint(_senseX[_headSense], _senseY[_headSense], _senseZ[_headSense]),
            HandL: new BodyPoint(_senseX[_handLSense], _senseY[_handLSense], _senseZ[_handLSense]),
            HandR: new BodyPoint(_senseX[_handRSense], _senseY[_handRSense], _senseZ[_handRSense]),
            Wounds: fella.WoundCount,
            Horny: p.Dead ? 0.0 : fella.Touch.Horny,
            Analgesia: p.Dead ? 0.0 : Math.Clamp(1.0 - p.PainGain, 0.0, 1.0),
            Clotting: p.Dead ? 0.0 : Math.Clamp(1.0 - p.BleedGain, 0.0, 1.0),
            PainGuarding: d.PainGuarding,
            Stroking: p.Dead ? false : p.HasAffliction(_strokeIndex),
            SeesDeadBody: !p.Dead && p.Consciousness > _touchParameters.UnconsciousConsciousnessThreshold && fella.SeesDeadBody,
            WoundedPartMask: fella.WoundedPartMask,
            SeveredJointMask: BodySeverance.SeveredJointMask(fella.Ragdoll));
    }

    internal int FellaPhysiologyRefused(string id)
    {
        Live();
        if (!_fellas.TryGetValue(id, out var fella))
            throw new ArgumentException($"Unknown Fella '{id}'.", nameof(id));
        return fella.Physiology.Refused;
    }

    public int DrainEvents(Span<SandboxEvent> buffer)
    {
        Live();
        int n = 0;
        while (n < buffer.Length && _events.Count > 0) buffer[n++] = _events.Dequeue();
        return n;
    }

    public int DrainImpacts(Span<SandboxImpactEvent> buffer)
    {
        Live();
        int n = 0;
        while (n < buffer.Length && _impacts.Count > 0) buffer[n++] = _impacts.Dequeue();
        return n;
    }

    public double GetLiveIntensity(string id)
    {
        Live();
        if (_painBoxes.TryGetValue(id, out var pb)) return pb.LastIntensity;
        if (_emitters.TryGetValue(id, out var em)) return em.LastIntensity;
        return 0.0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _world.Dispose();
    }

    private void StepTick()
    {
        long tick = _tickIndex;

        int boxCount = _painBoxes.Count;
        if (_boxScratch.Length < boxCount) _boxScratch = new BoxStimulus[Math.Max(boxCount, 4)];
        int bi = 0;
        foreach (string id in _entityOrder)
        {
            if (!_painBoxes.TryGetValue(id, out var pb)) continue;
            double jitter = pb.Rng.NextSigned();
            double ramp = pb.Def.RampSeconds > 0.0 ? Math.Min(1.0, tick * TickSeconds / pb.Def.RampSeconds) : 1.0;
            double intensity = Math.Max(0.0, pb.Def.Intensity * ramp * (1.0 + pb.Def.Jitter * jitter));
            pb.LastIntensity = intensity;
            _boxScratch[bi++] = new BoxStimulus(pb.Def.X, pb.Def.Y, pb.Def.Z, pb.Def.SizeX, pb.Def.SizeY, pb.Def.SizeZ, intensity);
        }

        int emitterCount = _emitters.Count;
        if (_emitterScratch.Length < emitterCount) _emitterScratch = new Emitter[Math.Max(emitterCount, 4)];
        int ei = 0;
        foreach (string id in _entityOrder)
        {
            if (!_emitters.TryGetValue(id, out var em)) continue;
            double intensity = EvaluateEmitterIntensity(em, tick);
            em.LastIntensity = intensity;
            _emitterScratch[ei++] = new Emitter(em.Def.Channel, em.Def.X, em.Def.Y, em.Def.Z, em.Def.Radius, intensity);
        }

        if (_grabJoint is not null)
        {
            _world.SetAnchorTarget(
                _grabAnchor.Lane,
                (_grabTarget.X + _grabAnchorOffset.X, _grabTarget.Y + _grabAnchorOffset.Y, _grabTarget.Z + _grabAnchorOffset.Z),
                (0f, 0f, 0f, 1f),
                (float)TickSeconds);
        }

        var boxSpan = _boxScratch.AsSpan(0, boxCount);
        var emitterSpan = _emitterScratch.AsSpan(0, emitterCount);

        foreach (string id in _entityOrder)
        {
            if (!_fellas.TryGetValue(id, out var fella)) continue;
            fella.Ragdoll.ReadSensePoints(_senseX, _senseY, _senseZ);
            fella.Ragdoll.ReadAirway(_airLive, _airPooled, _airDrop, _world.Gravity);
            var airway = AirwaySample.Of(_airLive, _airPooled, _airDrop);

            var fellaBoxes = BodyTouch.PrepareBoxes(
                fella.Touch,
                fella.Ragdoll,
                fella.Physiology,
                _world.View,
                boxSpan,
                _senseX[_headSense],
                _senseY[_headSense],
                _senseZ[_headSense],
                _touchParameters,
                ref _fellaBoxScratch);

            double extOcclusion = ComputeNeckRopeOcclusion(fella);
            var obsPhys = fella.Physiology;
            fella.SeesDeadBody = !obsPhys.Dead
                && obsPhys.Consciousness > _touchParameters.UnconsciousConsciousnessThreshold
                && EvaluateSeesDeadBody(fella);
            double externalStrain = fella.SeesDeadBody
                ? DeadBodyExternalStrain * fella.Actor.Drive.SensoryGain
                : 0.0;
            var events = fella.Actor.Tick(
                _senseX,
                _senseY,
                _senseZ,
                fellaBoxes,
                _strengths,
                _targets,
                emitterSpan,
                airway,
                externalOcclusion: extOcclusion,
                movementPain: fella.Touch.LastMovementPain,
                externalStrain: externalStrain);
            if (events != TickEvents.None) _events.Enqueue(new SandboxEvent(tick, fella.Def.Id, events));

            int severedCount = BodySeverance.Apply(fella.Physiology, fella.Ragdoll, _blood, _world.View, _severScratch);
            for (int si = 0; si < severedCount; si++)
            {
                var jd = SeatedPuppet.Plan.Joints[_severScratch[si]];
                string jointLabel = jd.Side == Side.Center ? jd.Label : $"{jd.Label}.{jd.Side}";
                _events.Enqueue(new SandboxEvent(tick, fella.Def.Id, TickEvents.None, $"{fella.Def.Id}:{jointLabel}"));
            }
            if (severedCount > 0 &&
                _grabJoint is not null &&
                _grabPartIndex >= 0 &&
                string.Equals(_grabEntityId, fella.Def.Id, StringComparison.Ordinal) &&
                fella.Physiology.IsPartSevered(_grabPartIndex))
            {
                // Release grab immediately when the held limb severs so the pull spring never catapults a detached 0.2 kg hand into blood drops.
                EndGrab();
            }

            double taken = fella.Ragdoll.TakeDrawn(fella.Physiology.DrawnPooled);
            fella.Owed += fella.Physiology.DrawnLive + fella.Physiology.DrawnPooled - taken;
            fella.Owed -= _blood.TakeLive(fella.Ragdoll, fella.Owed);
            if (fella.Physiology.Coughed + fella.Physiology.Drained > 0.0)
                _blood.Expel(fella.Ragdoll, fella.Ragdoll.LowestOpening(_world.Gravity), fella.Physiology.Coughed, fella.Physiology.Drained);

            for (int p = 0; p < _bleeds.Length; p++) _bleeds[p] = fella.Physiology.Bleed(p);
            _blood.Accumulate(fella.Ragdoll, _bleeds, TickSeconds);
            GroundedBalance.Apply(
                fella.Balance,
                in _balanceRig,
                fella.Ragdoll,
                fella.Physiology,
                fella.Actor,
                _world.View,
                _world.Facts,
                _world.Gravity,
                fella.FirstStableId,
                _touchParameters,
                fella.LiveRestrained,
                fella.Def.Frozen,
                IsFellaGrabbed(fella),
                IsFellaWorldAnchored(fella),
                _strengths,
                _targets);
            fella.Ragdoll.Drive(_strengths, _targets);
        }

        _blood.BeforeStep(ReadOnlySpan<double>.Empty, TickSeconds);
        _world.Step((float)TickSeconds, SeatedPuppet.Substeps);
        _blood.AfterStep(TickSeconds);
        _ropeSlotsDirty = false;

        var overloads = _world.Facts.Overloads;
        for (int i = 0; i < overloads.Length; i++)
        {
            var ov = overloads[i];
            string? brokenId = FindUserJointId(ov.JointLane, ov.JointGeneration);
            if (brokenId is not null && _joints.TryGetValue(brokenId, out var j) && j.Handle is { } h)
            {
                _world.DestroyJoint(h);
                _joints.Remove(brokenId);
                _jointOrder.Remove(brokenId);
                _events.Enqueue(new SandboxEvent(tick, brokenId, TickEvents.None, brokenId));
            }
        }

        for (int i = _jointOrder.Count - 1; i >= 0; i--)
        {
            string jid = _jointOrder[i];
            if (!_joints.TryGetValue(jid, out var uj) || uj.Rope is not { } rope) continue;
            if (rope.AgeTicks < RopeBreakGraceTicks)
            {
                rope.AgeTicks++;
                continue;
            }
            var dv = _world.View;
            if (rope.Attachments.Length >= 2)
            {
                var att0 = rope.Attachments[0];
                if ((uint)att0.Lane < (uint)dv.AttachmentCount &&
                    dv.AttachmentGeneration[att0.Lane] == att0.Generation &&
                    dv.AttachmentKind[att0.Lane] == (uint)Box3DSoaAttachKind.Body)
                {
                    float fx = dv.AttachmentForceX[att0.Lane];
                    float fy = dv.AttachmentForceY[att0.Lane];
                    float fz = dv.AttachmentForceZ[att0.Lane];
                    float mag = MathF.Sqrt(fx * fx + fy * fy + fz * fz);
                    rope.SmoothedForceA += (mag - rope.SmoothedForceA) * RopeTensionAlpha;
                }
                var att1 = rope.Attachments[1];
                if ((uint)att1.Lane < (uint)dv.AttachmentCount &&
                    dv.AttachmentGeneration[att1.Lane] == att1.Generation &&
                    dv.AttachmentKind[att1.Lane] == (uint)Box3DSoaAttachKind.Body)
                {
                    float fx = dv.AttachmentForceX[att1.Lane];
                    float fy = dv.AttachmentForceY[att1.Lane];
                    float fz = dv.AttachmentForceZ[att1.Lane];
                    float mag = MathF.Sqrt(fx * fx + fy * fy + fz * fz);
                    rope.SmoothedForceB += (mag - rope.SmoothedForceB) * RopeTensionAlpha;
                }
            }
            if (!float.IsFinite(uj.Def.BreakForce)) continue;
            float maxTension = 0f;
            foreach (var d in rope.Distances)
            {
                if ((uint)d.Lane < (uint)dv.DistanceCount &&
                    dv.DistanceLive[d.Lane] != 0 &&
                    dv.DistanceGeneration[d.Lane] == d.Generation)
                {
                    float ten = dv.DistanceTension[d.Lane];
                    if (ten > maxTension) maxTension = ten;
                }
            }
            rope.SmoothedTension += (maxTension - rope.SmoothedTension) * RopeTensionAlpha;
            if (rope.SmoothedTension >= uj.Def.BreakForce)
            {
                RemoveUserJointInternal(jid, updateSetup: false);
                _events.Enqueue(new SandboxEvent(tick, jid, TickEvents.None, jid));
            }
        }

        var postView = _world.View;
        var facts = _world.Facts;
        var gravity = _world.Gravity;
        var hits = facts.Hit;
        int bestHitIndex = -1;
        float bestHitScore = 0f;
        for (int i = 0; i < hits.Length; i++)
        {
            ref readonly var h = ref hits[i];
            if (h.ApproachSpeed < MinAudioImpactSpeed && h.Impulse < MinAudioImpactImpulse) continue;
            float score = MathF.Max(h.ApproachSpeed / MinAudioImpactSpeed, h.Impulse / MinAudioImpactImpulse);
            if (score > bestHitScore)
            {
                bestHitScore = score;
                bestHitIndex = i;
            }
        }
        if (bestHitIndex >= 0)
        {
            ref readonly var best = ref hits[bestHitIndex];
            if (_impacts.Count >= MaxImpactQueue) _impacts.Dequeue();
            _impacts.Enqueue(new SandboxImpactEvent(
                tick,
                new BodyPoint(best.PointX, best.PointY, best.PointZ),
                best.ApproachSpeed,
                best.Impulse));
        }

        foreach (string id in _entityOrder)
        {
            if (!_fellas.TryGetValue(id, out var fella)) continue;
            BodyTouch.IngestStep(
                fella.Touch,
                fella.Ragdoll,
                fella.Physiology,
                _physiologyPlan,
                _stackOf,
                _bruiseIndex,
                _concussionIndex,
                _tearIndex,
                _headPart,
                fella.FirstStableId,
                postView,
                facts,
                gravity,
                _touchParameters,
                tick,
                TickSeconds);

            if (BodySeverance.SeveredJointMask(fella.Ragdoll) != 0u)
            {
                BodySeverance.DampSeveredParts(
                    _world,
                    fella.Ragdoll,
                    fella.Physiology,
                    fella.FirstStableId,
                    postView,
                    facts,
                    TickSeconds);
            }
        }

        _tickIndex++;
    }

    private static double EvaluateEmitterIntensity(EmitterState em, long tick)
    {
        double draw = em.Rng.NextSigned();
        long t = tick - (long)Math.Round(em.Def.OnsetSeconds / TickSeconds);
        if (t < 0) return 0.0;

        if (em.Def.DurationSeconds > 0.0)
        {
            long phase = em.Def.PeriodSeconds is { } p
                ? t % Math.Max(1L, (long)Math.Round(p / TickSeconds))
                : t;
            if (phase >= (long)Math.Round(em.Def.DurationSeconds / TickSeconds)) return 0.0;
            long ramp = (long)Math.Round(em.Def.RampSeconds / TickSeconds);
            double rise = ramp > 0 ? Math.Min(1.0, (double)phase / ramp) : 1.0;
            return Math.Max(0.0, em.Def.Intensity * rise * (1.0 + em.Def.Jitter * draw));
        }
        else
        {
            long ramp = (long)Math.Round(em.Def.RampSeconds / TickSeconds);
            double rise = ramp > 0 ? Math.Min(1.0, (double)t / ramp) : 1.0;
            return Math.Max(0.0, em.Def.Intensity * rise * (1.0 + em.Def.Jitter * draw));
        }
    }

    private double ComputeNeckRopeOcclusion(FellaState fella)
    {
        if (fella.Physiology.Dead || fella.Ragdoll.IsSevered(_neckJoint)) return 0.0;
        if (_joints.Count == 0) return 0.0;

        string fellaId = fella.Def.Id;
        var dv = _world.View;
        double maxForce = 0.0;

        for (int i = 0; i < _jointOrder.Count; i++)
        {
            if (!_joints.TryGetValue(_jointOrder[i], out var uj) || uj.Rope is not { } rope) continue;
            if (rope.AgeTicks < RopeBreakGraceTicks || rope.Attachments.Length < 2) continue;

            if (string.Equals(uj.Def.EntityAId, fellaId, StringComparison.Ordinal))
            {
                int partA = uj.Def.PartAIndex;
                if (partA == _torsoPart || partA == _headPart)
                {
                    var att0 = rope.Attachments[0];
                    if ((uint)att0.Lane < (uint)dv.AttachmentCount &&
                        dv.AttachmentGeneration[att0.Lane] == att0.Generation &&
                        dv.AttachmentKind[att0.Lane] == (uint)Box3DSoaAttachKind.Body &&
                        dv.AttachmentBody[att0.Lane] == fella.Ragdoll.BodyLane(partA) &&
                        IsNeckRegion(partA, dv.AttachmentPointX[att0.Lane], dv.AttachmentPointY[att0.Lane]))
                    {
                        if (rope.SmoothedForceA > maxForce) maxForce = rope.SmoothedForceA;
                    }
                }
            }

            if (uj.Def.EntityBId is { } bId &&
                string.Equals(bId, fellaId, StringComparison.Ordinal) &&
                uj.Def.PartBIndex is { } partB &&
                (partB == _torsoPart || partB == _headPart))
            {
                var att1 = rope.Attachments[1];
                if ((uint)att1.Lane < (uint)dv.AttachmentCount &&
                    dv.AttachmentGeneration[att1.Lane] == att1.Generation &&
                    dv.AttachmentKind[att1.Lane] == (uint)Box3DSoaAttachKind.Body &&
                    dv.AttachmentBody[att1.Lane] == fella.Ragdoll.BodyLane(partB) &&
                    IsNeckRegion(partB, dv.AttachmentPointX[att1.Lane], dv.AttachmentPointY[att1.Lane]))
                {
                    if (rope.SmoothedForceB > maxForce) maxForce = rope.SmoothedForceB;
                }
            }
        }

        double start = _touchParameters.NeckRopeStrangleForceStart;
        double full = _touchParameters.NeckRopeStrangleForceFull;
        if (full <= start) return maxForce >= full ? 1.0 : 0.0;
        return Math.Clamp((maxForce - start) / (full - start), 0.0, 1.0);
    }

    private void BuildFromSetup()
    {
        foreach (var entity in _setup.Entities)
        {
            var copy = entity.Clone();
            switch (copy.Kind)
            {
                case SandboxEntityKind.Fella:
                    SpawnFellaInternal(copy);
                    break;
                case SandboxEntityKind.Prop:
                    SpawnPropInternal(copy);
                    break;
                case SandboxEntityKind.PainBox:
                    SpawnPainBoxInternal(copy);
                    break;
                case SandboxEntityKind.Emitter:
                    SpawnEmitterInternal(copy);
                    break;
            }
        }
        foreach (var joint in _setup.Joints)
            CreateUserJointInternal(joint.Clone(), updateSetup: false);
        foreach (var entity in _setup.Entities)
        {
            if (entity.Kind == SandboxEntityKind.Fella
                && !string.IsNullOrEmpty(entity.SeatEntityId)
                && _props.ContainsKey(entity.SeatEntityId)
                && _fellas.TryGetValue(entity.Id, out var seatedFella)
                && !seatedFella.Physiology.Dead)
            {
                SitFellaOnInternal(entity.Id, entity.SeatEntityId, updateSetup: false);
            }
        }
    }

    private void ClearLiveWorld()
    {
        EndGrab();
        for (int i = _jointOrder.Count - 1; i >= 0; i--)
            RemoveUserJointInternal(_jointOrder[i], updateSetup: false);

        foreach (string id in _entityOrder)
        {
            if (_fellas.TryGetValue(id, out var fella)) TeardownFella(fella);
            else if (_props.TryGetValue(id, out var prop)) TeardownProp(prop);
        }

        _entityOrder.Clear();
        _fellas.Clear();
        _props.Clear();
        _painBoxes.Clear();
        _emitters.Clear();
        _jointOrder.Clear();
        _joints.Clear();
        _stableToOwner.Clear();
        _blood.Reset();
        if (_ropeSlotsDirty)
        {
            _world.Step((float)TickSeconds, 1);
            _ropeSlotsDirty = false;
        }
    }

    private void SpawnFellaInternal(SandboxEntityDef def)
    {
        ulong firstStableId = _nextStableId;
        _nextStableId += (ulong)SeatedPuppet.Plan.Parts.Count;

        var ragdoll = Ragdoll.Build(_world, SeatedPuppet.Plan, (def.X, def.Z), firstStableId);
        var v = _world.View;
        var partBodies = new Box3DSoaBodyHandle[SeatedPuppet.Plan.Parts.Count];
        for (int p = 0; p < partBodies.Length; p++)
        {
            int lane = ragdoll.BodyLane(p);
            partBodies[p] = new Box3DSoaBodyHandle(lane, v.BodyGeneration[lane]);
            _stableToOwner[firstStableId + (ulong)p] = (def.Id, p);
        }

        if (def.Y != 0f || !IsIdentityRotation(def))
        {
            var qDelta = NormalizeQuat((def.RotX, def.RotY, def.RotZ, def.RotW));
            for (int p = 0; p < partBodies.Length; p++)
            {
                int lane = partBodies[p].Lane;
                float lx = v.PositionX[lane] - def.X;
                float ly = v.PositionY[lane];
                float lz = v.PositionZ[lane] - def.Z;
                qDelta.Rotate(lx, ly, lz, out float rx, out float ry, out float rz);
                var pq = new Quat(v.RotationX[lane], v.RotationY[lane], v.RotationZ[lane], v.RotationW[lane]);
                var nq = MultiplyQuat(qDelta, pq);
                _world.SetBodyMotion(partBodies[p], position: (def.X + rx, def.Y + ry, def.Z + rz), rotation: (nq.X, nq.Y, nq.Z, nq.W));
            }
        }

        Box3DSoaBodyHandle? stoolBody = null;
        Box3DSoaJointHandle? stoolJoint = null;
        ulong stoolStableId = 0;
        bool hasPropSeat = !string.IsNullOrEmpty(def.SeatEntityId);
        if (def.Restrained && !hasPropSeat)
        {
            var qDelta = IsIdentityRotation(def) ? Quat.Identity : NormalizeQuat((def.RotX, def.RotY, def.RotZ, def.RotW));
            qDelta.Rotate(0f, 1.11f, -0.115f, out float sx, out float sy, out float sz);
            qDelta.Rotate(0f, 1.11f, -0.09f, out float wx, out float wy, out float wz);
            stoolStableId = _nextStableId++;
            stoolBody = _world.AddStaticBox(stoolStableId, (def.X + sx, def.Y + sy, def.Z + sz), (0.05f, 0.05f, 0.025f), friction: 0.8f);
            stoolJoint = _world.AddJoint(Box3DSoaJointKind.Weld, stoolBody.Value.Lane, ragdoll.BodyLane(_pelvisPart),
                (def.X + wx, def.Y + wy, def.Z + wz), (0f, 1f, 0f));
        }

        _blood.AddRagdoll(ragdoll);
        if (stoolStableId != 0) _blood.AddInternalSupport(stoolStableId);
        BodySeverance.ConfigureJointThresholds(ragdoll, _touchParameters);

        ulong traitSeed = MixSeed(_setup.Seed, HashString(def.Id) ^ 0xD6E8FEB86659FD93UL);

        var (phys, actor) = CreateFellaMind(def, traitSeed);
        var state = new FellaState
        {
            Def = def,
            Ragdoll = ragdoll,
            PartBodies = partBodies,
            FirstStableId = firstStableId,
            StoolBody = stoolBody,
            StoolStableId = stoolStableId,
            StoolJoint = stoolJoint,
            Physiology = phys,
            Actor = actor,
            Touch = new FellaTouchState(SeatedPuppet.Plan.Parts.Count, SeatedPuppet.Plan.Joints.Count, _tickIndex, _world.View, ragdoll),
            Balance = new FellaBalanceState(),
            LiveRestrained = def.Restrained && !hasPropSeat,
            TraitSeed = traitSeed,
        };

        if (def.Frozen) FreezeBody(partBodies[_pelvisPart], ref state.FreezeAnchor, ref state.FreezeJoint);

        _fellas.Add(def.Id, state);
        _entityOrder.Add(def.Id);
    }

    private static PhysiologyPlan BuildSandboxPhysiologyPlan()
    {
        // Game-paced respiration constants for BDS sandbox play (Lodur.Core PhysiologyPlans.Humanoid stays untouched for GoldenParityTests).
        var basePlan = PhysiologyPlans.Humanoid();
        return new PhysiologyPlan(
            basePlan.Parts,
            basePlan.Afflictions,
            basePlan.OrganismEffects,
            basePlan.Blood,
            new RespirationDef(
                UptakePerSecond: 1.0,
                BasalUsePerSecond: 0.010,
                ArousalUse: 0.5,
                EffortUse: 4.0,
                BrainSeconds: 4.0,
                CarbonDioxideRise: 1.0 / 45.0,
                CarbonDioxideClear: 0.5,
                UrgeByCarbonDioxide: new[] { (0.5, 0.0), (1.3, 1.0) },
                UrgeByVentilationDeficit: new[] { (0.5, 0.0), (1.0, 0.75) }),
            basePlan.Airway,
            basePlan.AfflictionSlots);
    }

    private (Physiology Phys, Actor Actor) CreateFellaMind(SandboxEntityDef def, ulong traitSeed)
    {
        var plan = SeatedPuppet.Plan;
        var rng = new SplitMix64(traitSeed);
        var phys = new Physiology(plan, _physiologyPlan, def.SlowScale, _bloodParameters.Gain);

        switch (def.Brain)
        {
            case FellaBrainKind.Office:
            {
                var sp = new StressParameters { TickSeconds = TickSeconds, SlowScale = def.SlowScale };
                double gainTrait = 1.0 + sp.TraitJitter * rng.NextSigned();
                double drainTrait = 1.0 + sp.TraitJitter * rng.NextSigned();
                var actor = new Actor(
                    TickSeconds,
                    plan.SensePoints.Count,
                    sp.Nerve,
                    sp.Reflex,
                    sp.Drive with { DrainTrait = sp.Drive.DrainTrait * drainTrait, ZeroSnapEpsilon = 1e-4, PainDecay = 0.25 },
                    OfficeBrain.Build(sp, OfficeBody.Poses),
                    sp.Character.Senses with { Gain = sp.Character.Senses.Gain * gainTrait },
                    _headSense,
                    physiology: phys,
                    body: plan);
                return (phys, actor);
            }
            case FellaBrainKind.Chamber:
            {
                var pp = new PainBoxParameters { TickSeconds = TickSeconds, Payment = def.Payment };
                double gainTrait = 1.0 + pp.TraitJitter * rng.NextSigned();
                double drainTrait = 1.0 + pp.TraitJitter * rng.NextSigned();
                var (hold, flinch) = BodyPainBox.ChamberPoses(plan);
                var withdraw = BodyPainBox.ChamberWithdrawPose(plan);
                var actor = new Actor(
                    TickSeconds,
                    plan.SensePoints.Count,
                    pp.Nerve with { Gain = pp.Nerve.Gain * gainTrait },
                    pp.Reflex,
                    pp.Drive with { DrainTrait = pp.Drive.DrainTrait * drainTrait, ZeroSnapEpsilon = 1e-4 },
                    ChamberBrain.Build(
                        pp,
                        hold,
                        withdraw,
                        OfficeBody.Poses.ThrashKeys,
                        _touchParameters.ThrashKeySeconds,
                        _touchParameters.ChamberThrashTissuePain,
                        cowerPose: OfficeBody.Poses.Cower,
                        cowerArousalThreshold: _touchParameters.CowerArousalThreshold,
                        clutchPose: OfficeBody.Poses.Clutch,
                        clutchAirHunger: new StressParameters().ClutchAirHunger,
                        flinchPose: flinch),
                    senses: Character.OfficeFella.Senses with { Gain = Character.OfficeFella.Senses.Gain * gainTrait },
                    senseRegion: _headSense,
                    physiology: phys,
                    body: plan);
                return (phys, actor);
            }
            default:
            {
                var sp = new StressParameters { TickSeconds = TickSeconds, SlowScale = def.SlowScale };
                double gainTrait = 1.0 + sp.TraitJitter * rng.NextSigned();
                double drainTrait = 1.0 + sp.TraitJitter * rng.NextSigned();
                var passiveBrain = new Brain
                {
                    Start = 0,
                    Goals = new[]
                    {
                        new GoalSpec
                        {
                            Id = "passive",
                            Priority = 0.0,
                            Pull = 0.0,
                            Behaviour = new PoseBehaviour
                            {
                                Keys = PassiveBreathingKeys,
                                SecondsPerKey = 2.0,
                                FlinchPose = OfficeBody.Poses.Flinch,
                                Hold = sp.Hold,
                            },
                        },
                        new GoalSpec
                        {
                            Id = ChamberBrain.CowerId,
                            Priority = 0.8,
                            Pull = 0.0,
                            MinDwellSeconds = 1.0,
                            When = new[] { new Condition(DriveQuantity.Arousal, ConditionOp.AtLeast, _touchParameters.CowerArousalThreshold) },
                            InvoluntarySeconds = double.PositiveInfinity,
                            Behaviour = new PoseBehaviour
                            {
                                Keys = new[] { OfficeBody.Poses.Cower },
                                FlinchPose = OfficeBody.Poses.Cower,
                                Hold = sp.Hold with { HoldStrength = 1f, FlinchGain = 0.0, StrainShake = 0.0 },
                            },
                        },
                        new GoalSpec
                        {
                            Id = "thrash",
                            Priority = 1.0,
                            Pull = 0.0,
                            GuardedByMovementPain = true,
                            When = new[] { new Condition(DriveQuantity.Pain, ConditionOp.AtLeast, _touchParameters.PainThrashThreshold) },
                            InvoluntarySeconds = double.PositiveInfinity,
                            Behaviour = new PoseBehaviour
                            {
                                Keys = OfficeBody.Poses.ThrashKeys,
                                SecondsPerKey = _touchParameters.ThrashKeySeconds,
                                FlinchPose = OfficeBody.Poses.ThrashKeys[0],
                                Hold = sp.Hold with { HoldStrength = 1f, FlinchGain = 0.0, StrainShake = 0.0 },
                            },
                        },
                        new GoalSpec
                        {
                            Id = OfficeBrain.ClutchId,
                            Priority = 1.5,
                            Pull = 0.0,
                            When = new[] { new Condition(DriveQuantity.AirHunger, ConditionOp.AtLeast, sp.ClutchAirHunger) },
                            InvoluntarySeconds = double.PositiveInfinity,
                            Behaviour = new PoseBehaviour
                            {
                                Keys = new[] { OfficeBody.Poses.Clutch },
                                FlinchPose = OfficeBody.Poses.Clutch,
                                Hold = sp.Hold with { FlinchGain = 0.0 },
                            },
                        },
                        new GoalSpec
                        {
                            Id = "air-thrash",
                            Priority = 2.0,
                            Pull = 0.0,
                            When = new[]
                            {
                                new Condition(DriveQuantity.WillBroken, ConditionOp.AtLeast, 1.0),
                                new Condition(DriveQuantity.AirHunger, ConditionOp.AtLeast, sp.ClutchAirHunger),
                            },
                            InvoluntarySeconds = double.PositiveInfinity,
                            Behaviour = new PoseBehaviour
                            {
                                Keys = OfficeBody.Poses.ThrashKeys,
                                SecondsPerKey = _touchParameters.ThrashKeySeconds,
                                FlinchPose = OfficeBody.Poses.ThrashKeys[0],
                                Hold = sp.Hold with { HoldStrength = 1f, FlinchGain = 0.0, StrainShake = 0.0 },
                            },
                        },
                    },
                };
                var actor = new Actor(
                    TickSeconds,
                    plan.SensePoints.Count,
                    sp.Nerve with { Gain = sp.Nerve.Gain * gainTrait },
                    sp.Reflex,
                    sp.Drive with { DrainTrait = sp.Drive.DrainTrait * drainTrait, ZeroSnapEpsilon = 1e-4, PainDecay = 0.25 },
                    passiveBrain,
                    senses: Character.OfficeFella.Senses with { Gain = Character.OfficeFella.Senses.Gain * gainTrait },
                    senseRegion: _headSense,
                    physiology: phys,
                    body: plan);
                return (phys, actor);
            }
        }
    }

    private void SpawnPropInternal(SandboxEntityDef def)
    {
        ulong stableId = _nextStableId++;
        var pos = (def.X, def.Y, def.Z);
        var rot = (def.RotX, def.RotY, def.RotZ, def.RotW);
        var body = CreatePropBody(def, stableId, pos, rot);
        _stableToOwner[stableId] = (def.Id, -1);

        var prop = new PropState
        {
            Def = def,
            Body = body,
            StableId = stableId,
        };
        if (def.Frozen) FreezeBody(body, ref prop.FreezeAnchor, ref prop.FreezeJoint);

        _props.Add(def.Id, prop);
        _entityOrder.Add(def.Id);
    }

    private Box3DSoaBodyHandle CreatePropBody(
        SandboxEntityDef def,
        ulong stableId,
        (float X, float Y, float Z) pos,
        (float X, float Y, float Z, float W) rot)
    {
        var q = NormalizeQuat(rot);
        var qTuple = (q.X, q.Y, q.Z, q.W);
        return def.Shape switch
        {
            SandboxPropShape.Sphere => _world.AddSphere(stableId, pos, def.SizeX, def.Density, friction: def.Friction, restitution: def.Restitution),
            SandboxPropShape.Capsule => _world.AddCapsule(stableId, pos, def.SizeX, def.SizeY, def.Density, qTuple, friction: def.Friction, restitution: def.Restitution),
            _ => _world.AddBox(stableId, pos, (def.SizeX, def.SizeY, def.SizeZ), def.Density, qTuple, friction: def.Friction, restitution: def.Restitution),
        };
    }

    private void SpawnPainBoxInternal(SandboxEntityDef def)
    {
        ulong seed = MixSeed(_setup.Seed, HashString(def.Id) ^ 0x9E3779B97F4A7C15UL);
        _painBoxes.Add(def.Id, new PainBoxState { Def = def, Rng = new SplitMix64(seed) });
        _entityOrder.Add(def.Id);
    }

    private void SpawnEmitterInternal(SandboxEntityDef def)
    {
        ulong seed = MixSeed(_setup.Seed, HashString(def.Id) ^ 0xBF58476D1CE4E5B9UL);
        _emitters.Add(def.Id, new EmitterState { Def = def, Rng = new SplitMix64(seed) });
        _entityOrder.Add(def.Id);
    }

    private void TeardownFella(FellaState fella)
    {
        _blood.RemoveRagdoll(fella.Ragdoll);
        ReleaseStoolRestraint(fella);
        UnfreezeBody(ref fella.FreezeAnchor, ref fella.FreezeJoint);

        // Remove View sensors for all 19 body lanes BEFORE RemoveBody.
        var v = _world.View;
        var laneSet = new HashSet<int>();
        for (int p = 0; p < fella.PartBodies.Length; p++) laneSet.Add(fella.PartBodies[p].Lane);
        var sensors = new List<Box3DSoaConstraintHandle>();
        for (int s = 0; s < v.SensorCount; s++)
        {
            if (v.SensorLive[s] != 0 && laneSet.Contains(v.SensorBody[s]))
                sensors.Add(new Box3DSoaConstraintHandle(Box3DSoaConstraintType.Sensor, s, v.SensorGeneration[s]));
        }
        if (sensors.Count > 0) _world.Remove(CollectionsMarshal.AsSpan(sensors));

        for (int p = 0; p < fella.PartBodies.Length; p++)
        {
            _stableToOwner.Remove(fella.FirstStableId + (ulong)p);
            _world.RemoveBody(fella.PartBodies[p]);
        }
    }

    private void TeardownProp(PropState prop)
    {
        UnfreezeBody(ref prop.FreezeAnchor, ref prop.FreezeJoint);
        _blood.RemoveSupport(prop.StableId);
        _stableToOwner.Remove(prop.StableId);
        _world.RemoveBody(prop.Body);
    }

    private void ReleaseStoolRestraint(FellaState fella)
    {
        if (fella.StoolJoint is { } sj)
        {
            _world.DestroyJoint(sj);
            fella.StoolJoint = null;
        }
        if (fella.StoolBody is { } sb)
        {
            _world.RemoveBody(sb);
            fella.StoolBody = null;
        }
        if (fella.StoolStableId != 0)
        {
            _blood.RemoveInternalSupport(fella.StoolStableId);
            fella.StoolStableId = 0;
        }
        fella.StoolSeatEntityId = null;
    }

    private void FreezeBody(Box3DSoaBodyHandle body, ref Box3DSoaBodyHandle? anchor, ref Box3DSoaJointHandle? joint)
    {
        if (anchor.HasValue || joint.HasValue) return;
        var v = _world.View;
        int lane = body.Lane;
        var pos = (v.PositionX[lane], v.PositionY[lane], v.PositionZ[lane]);
        var rot = (v.RotationX[lane], v.RotationY[lane], v.RotationZ[lane], v.RotationW[lane]);
        var a = _world.AddAnchor(_nextStableId++, pos, rot);
        var j = _world.AddJoint(Box3DSoaJointKind.Weld, a.Lane, lane, pos, (0f, 1f, 0f));
        anchor = a;
        joint = j;
    }

    private void UnfreezeBody(ref Box3DSoaBodyHandle? anchor, ref Box3DSoaJointHandle? joint)
    {
        if (joint is { } j)
        {
            _world.DestroyJoint(j);
            joint = null;
        }
        if (anchor is { } a)
        {
            _world.RemoveBody(a);
            anchor = null;
        }
    }

    private static int RagdollComponentRoot(Ragdoll ragdoll, int part)
    {
        var joints = ragdoll.Plan.Joints;
        int cur = part;
        while (true)
        {
            int parent = -1;
            for (int j = 0; j < joints.Count; j++)
            {
                if (joints[j].Child == cur)
                {
                    if (!ragdoll.IsSevered(j))
                        parent = joints[j].Parent;
                    break;
                }
            }
            if (parent < 0) return cur;
            cur = parent;
        }
    }

    private static bool IsSameRagdollComponent(FellaState fella, int partA, int partB)
    {
        if (partA < 0 || partB < 0) return true;
        if (partA == partB) return true;
        return RagdollComponentRoot(fella.Ragdoll, partA) == RagdollComponentRoot(fella.Ragdoll, partB);
    }

    private void CreateUserJointInternal(SandboxJointDef def, bool updateSetup)
    {
        if (def.Kind == SandboxJointKind.Rope)
        {
            CreateRopeInternal(def, updateSetup);
            return;
        }

        if (def.EntityBId is { } bId && bId == def.EntityAId)
        {
            if (!_fellas.TryGetValue(def.EntityAId, out var selfFella))
                throw new ArgumentException($"Joint '{def.Id}' cannot attach entity '{def.EntityAId}' to itself.");
            int partB = def.PartBIndex ?? -1;
            if (def.PartAIndex == partB || IsSameRagdollComponent(selfFella, def.PartAIndex, partB))
                throw new ArgumentException($"Joint '{def.Id}' cannot attach connected parts of '{def.EntityAId}' to itself.");
        }

        int resolvedA = ResolveJointBodyLane(def.EntityAId, def.PartAIndex);
        int bodyA, bodyB;
        if (def.EntityBId is null)
        {
            // Box3D requires bodyB to be dynamic/awake when joining to a static body such as Ground.
            bodyA = _groundHandle.Lane;
            bodyB = resolvedA;
        }
        else
        {
            bodyA = resolvedA;
            bodyB = ResolveJointBodyLane(def.EntityBId, def.PartBIndex ?? -1);
        }
        if (bodyA == bodyB) throw new ArgumentException("Joint cannot attach a body to itself.");

        var ymirKind = def.Kind switch
        {
            SandboxJointKind.Weld => Box3DSoaJointKind.Weld,
            SandboxJointKind.Revolute => Box3DSoaJointKind.Revolute,
            SandboxJointKind.Pin => Box3DSoaJointKind.Spherical,
            _ => throw new ArgumentOutOfRangeException(nameof(def.Kind)),
        };

        var handle = _world.AddJoint(
            ymirKind,
            bodyA,
            bodyB,
            (def.AnchorX, def.AnchorY, def.AnchorZ),
            (def.AxisX, def.AxisY, def.AxisZ),
            forceThreshold: def.BreakForce,
            torqueThreshold: def.BreakTorque);

        _joints.Add(def.Id, new UserJointState { Def = def, Handle = handle });
        _jointOrder.Add(def.Id);
        if (updateSetup) _setup.Joints.Add(def.Clone());
    }

    private void CreateRopeInternal(SandboxJointDef def, bool updateSetup)
    {
        if (def.EntityBId is { } bId && bId == def.EntityAId)
        {
            if (!_fellas.ContainsKey(def.EntityAId) || def.PartAIndex == (def.PartBIndex ?? -1))
                throw new ArgumentException($"Rope '{def.Id}' cannot attach '{def.EntityAId}' to the same body.");
        }

        int liveRopes = 0;
        foreach (var j in _joints.Values)
            if (j.Rope is not null) liveRopes++;
        if (liveRopes >= MaxRopes)
        {
            throw new InvalidOperationException(
                $"Rope capacity full (MaxRopes={MaxRopes}, live={liveRopes}).");
        }

        if (_world.FreeParticleSlots < RopeParticles ||
            _world.FreeDistanceSlots < RopeParticles - 1 ||
            _world.FreeAttachmentSlots < 2)
        {
            if (Mode == SandboxMode.Edit)
            {
                ClearLiveWorld();
                BuildFromSetup();
            }
            if (_world.FreeParticleSlots < RopeParticles ||
                _world.FreeDistanceSlots < RopeParticles - 1 ||
                _world.FreeAttachmentSlots < 2)
            {
                throw new InvalidOperationException(
                    $"Rope capacity full (MaxRopes={MaxRopes}, live={liveRopes}, free particles={_world.FreeParticleSlots}, distances={_world.FreeDistanceSlots}, attachments={_world.FreeAttachmentSlots}).");
            }
        }

        int laneA = ResolveJointBodyLane(def.EntityAId, def.PartAIndex);
        int? laneB = def.EntityBId is not null ? ResolveJointBodyLane(def.EntityBId, def.PartBIndex ?? -1) : null;
        if (laneB is { } lb && lb == laneA)
            throw new ArgumentException("Rope cannot attach a body to itself.");

        var v = _world.View;
        var worldA = (X: def.AnchorX, Y: def.AnchorY, Z: def.AnchorZ);
        var worldB = (X: def.AnchorBX, Y: def.AnchorBY, Z: def.AnchorBZ);

        var qA = new Quat(v.RotationX[laneA], v.RotationY[laneA], v.RotationZ[laneA], v.RotationW[laneA]);
        qA.Conjugate().Rotate(
            worldA.X - v.PositionX[laneA],
            worldA.Y - v.PositionY[laneA],
            worldA.Z - v.PositionZ[laneA],
            out float localAX, out float localAY, out float localAZ);

        float localBX = worldB.X, localBY = worldB.Y, localBZ = worldB.Z;
        if (laneB is { } bodyBLane)
        {
            var qB = new Quat(v.RotationX[bodyBLane], v.RotationY[bodyBLane], v.RotationZ[bodyBLane], v.RotationW[bodyBLane]);
            qB.Conjugate().Rotate(
                worldB.X - v.PositionX[bodyBLane],
                worldB.Y - v.PositionY[bodyBLane],
                worldB.Z - v.PositionZ[bodyBLane],
                out localBX, out localBY, out localBZ);
        }

        float dx = worldB.X - worldA.X;
        float dy = worldB.Y - worldA.Y;
        float dz = worldB.Z - worldA.Z;
        float chord = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
        float restLength = def.RestLength > 0f ? def.RestLength : MathF.Max(chord, 0.01f);
        float segLen = restLength / (RopeParticles - 1);
        float sag = restLength > chord
            ? (chord > 1e-4f
                ? MathF.Sqrt(0.375f * chord * (restLength - chord))
                : (restLength - chord) * 0.5f)
            : 0f;

        uint phase = Box3DSoaPhase.Of(RopePhaseGroup, noParticleContact: true);
        Span<Box3DSoaParticleDesc> pDescs = stackalloc Box3DSoaParticleDesc[RopeParticles];
        for (int i = 0; i < RopeParticles; i++)
        {
            float t = (float)i / (RopeParticles - 1);
            float px = worldA.X + dx * t;
            float py = worldA.Y + dy * t - 4f * sag * t * (1f - t);
            float pz = worldA.Z + dz * t;
            pDescs[i] = new Box3DSoaParticleDesc((px, py, pz), RopeParticleMass, RopeParticleRadius, phase, RopeMaterial);
        }

        var particles = new Box3DSoaParticleHandle[RopeParticles];
        var distances = new Box3DSoaConstraintHandle[RopeParticles - 1];
        var attachments = new Box3DSoaConstraintHandle[2];

        _world.CreateParticles(pDescs, particles);
        try
        {
            Span<Box3DSoaDistanceDesc> dDescs = stackalloc Box3DSoaDistanceDesc[RopeParticles - 1];
            for (int i = 0; i < RopeParticles - 1; i++)
                dDescs[i] = new Box3DSoaDistanceDesc(particles[i], particles[i + 1], RopeCompliance, segLen);
            _world.CreateDistances(dDescs, distances);

            Span<Box3DSoaAttachmentDesc> aDescs = stackalloc Box3DSoaAttachmentDesc[2];
            aDescs[0] = new Box3DSoaAttachmentDesc(
                Box3DSoaAttachKind.Body,
                particles[0],
                laneA,
                (localAX, localAY, localAZ),
                compliance: 0f,
                tether: true);
            aDescs[1] = laneB is { } bl
                ? new Box3DSoaAttachmentDesc(
                    Box3DSoaAttachKind.Body,
                    particles[RopeParticles - 1],
                    bl,
                    (localBX, localBY, localBZ),
                    compliance: 0f,
                    tether: true)
                : new Box3DSoaAttachmentDesc(
                    Box3DSoaAttachKind.Static,
                    particles[RopeParticles - 1],
                    -1,
                    (worldB.X, worldB.Y, worldB.Z),
                    compliance: 0f,
                    tether: true);
            _world.Attach(aDescs, attachments);
        }
        catch
        {
            _world.DestroyParticles(particles);
            _ropeSlotsDirty = true;
            throw;
        }

        var runtime = new RopeRuntime
        {
            Particles = particles,
            Distances = distances,
            Attachments = attachments,
        };
        _joints.Add(def.Id, new UserJointState { Def = def, Rope = runtime });
        _jointOrder.Add(def.Id);
        if (updateSetup) _setup.Joints.Add(def.Clone());
    }

    private bool RemoveUserJointInternal(string jointId, bool updateSetup)
    {
        if (!_joints.TryGetValue(jointId, out var j)) return false;
        if (j.Rope is { } rope)
        {
            _world.DestroyParticles(rope.Particles);
            _ropeSlotsDirty = true;
        }
        else if (j.Handle is { } handle)
        {
            _world.DestroyJoint(handle);
        }
        _joints.Remove(jointId);
        _jointOrder.Remove(jointId);
        if (updateSetup) _setup.Joints.RemoveAll(x => x.Id == jointId);
        return true;
    }

    private string? FindUserJointId(int lane, uint generation)
    {
        foreach (string id in _jointOrder)
        {
            if (_joints.TryGetValue(id, out var j) && j.Handle is { } h && h.Lane == lane && h.Generation == generation)
                return id;
        }
        return null;
    }

    private int ResolveDynamicBodyLane(string entityId, int partIndex)
    {
        if (_props.TryGetValue(entityId, out var prop)) return prop.Body.Lane;
        if (_fellas.TryGetValue(entityId, out var fella))
        {
            if ((uint)partIndex >= (uint)fella.PartBodies.Length)
                throw new ArgumentOutOfRangeException(nameof(partIndex));
            return fella.PartBodies[partIndex].Lane;
        }
        throw new ArgumentException($"Entity '{entityId}' is not a dynamic Prop or Fella.", nameof(entityId));
    }

    private int ResolveJointBodyLane(string entityId, int partIndex)
    {
        if (_props.TryGetValue(entityId, out var prop)) return prop.Body.Lane;
        if (_fellas.TryGetValue(entityId, out var fella))
        {
            if ((uint)partIndex >= (uint)fella.PartBodies.Length)
                throw new ArgumentOutOfRangeException(nameof(partIndex));
            return fella.PartBodies[partIndex].Lane;
        }
        throw new ArgumentException($"Entity '{entityId}' cannot be jointed (unknown or not a Fella/Prop).", nameof(entityId));
    }

    private SandboxEntityDef? FindLiveDef(string id)
    {
        if (_fellas.TryGetValue(id, out var f)) return f.Def;
        if (_props.TryGetValue(id, out var p)) return p.Def;
        if (_painBoxes.TryGetValue(id, out var pb)) return pb.Def;
        if (_emitters.TryGetValue(id, out var em)) return em.Def;
        return null;
    }

    private SandboxEntityDef? FindSetupEntity(string id)
    {
        foreach (var e in _setup.Entities)
            if (e.Id == id) return e;
        return null;
    }

    private string AllocEntityId(string? requested, string prefix)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            if (FindLiveDef(requested) is not null)
                throw new ArgumentException($"Entity id '{requested}' already exists.", nameof(requested));
            return requested;
        }
        string candidate;
        do { candidate = $"{prefix}-{++_idCounter}"; }
        while (FindLiveDef(candidate) is not null);
        return candidate;
    }

    private string AllocJointId(string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            if (_joints.ContainsKey(requested))
                throw new ArgumentException($"Joint id '{requested}' already exists.", nameof(requested));
            return requested;
        }
        string candidate;
        do { candidate = $"joint-{++_idCounter}"; }
        while (_joints.ContainsKey(candidate));
        return candidate;
    }

    private SandboxSceneStore RequireStore() =>
        _store ?? throw new InvalidOperationException("No SandboxSceneStore was provided to this SandboxSession.");

    private static bool IsIdentityRotation(SandboxEntityDef def) =>
        def.RotX == 0f && def.RotY == 0f && def.RotZ == 0f && (def.RotW == 1f || def.RotW == 0f);

    private static (float X, float Y, float Z, float W) NormalizeTuple((float X, float Y, float Z, float W) q)
    {
        var u = NormalizeQuat(q);
        return (u.X, u.Y, u.Z, u.W);
    }

    private static Quat NormalizeQuat((float X, float Y, float Z, float W) q)
    {
        if (q == default) return Quat.Identity;
        float len = MathF.Sqrt(q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W);
        return len > 0f ? new Quat(q.X / len, q.Y / len, q.Z / len, q.W / len) : Quat.Identity;
    }

    private static Quat MultiplyQuat(Quat a, Quat b) => new(
        a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
        a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
        a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
        a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);

    private static ulong MixSeed(ulong seed, ulong salt)
    {
        ulong z = seed ^ salt;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    private static ulong HashString(string s)
    {
        ulong h = 14695981039346656037UL;
        for (int i = 0; i < s.Length; i++)
        {
            h ^= s[i];
            h *= 1099511628211UL;
        }
        return h;
    }

    private float ComputeConnectedDynamicMass(int startLane)
    {
        var v = _world.View;
        if ((uint)startLane >= (uint)v.Count || !IsDynamicLane(v, startLane))
            return 0f;

        var visited = new HashSet<int> { startLane };
        var queue = new Queue<int>();
        queue.Enqueue(startLane);
        float totalMass = v.Mass[startLane];

        int jointCount = v.JointCount;
        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            for (int ji = 0; ji < jointCount; ji++)
            {
                var kind = (Box3DSoaJointKind)v.JointKind[ji];
                if (kind == Box3DSoaJointKind.Removed) continue;
                int a = v.JointBodyA[ji];
                int b = v.JointBodyB[ji];
                int other;
                if (a == cur) other = b;
                else if (b == cur) other = a;
                else continue;

                if ((uint)other >= (uint)v.Count || !IsDynamicLane(v, other)) continue;
                if (visited.Add(other))
                {
                    totalMass += v.Mass[other];
                    queue.Enqueue(other);
                }
            }
        }
        return totalMass;
    }

    private static bool IsDynamicLane(Box3DSoaView v, int lane)
    {
        var kind = (Box3DSoaKind)v.Kind[lane];
        return (kind == Box3DSoaKind.Box || kind == Box3DSoaKind.Sphere || kind == Box3DSoaKind.Capsule) && v.Mass[lane] > 0f;
    }

    public uint SeveredJointMask(string entityId)
    {
        Live();
        return _fellas.TryGetValue(entityId, out var fella)
            ? BodySeverance.SeveredJointMask(fella.Ragdoll)
            : 0u;
    }

    public bool TryGetStains(string entityId, out ulong token, out int version, out ReadOnlySpan<BloodStainMark> marks)
    {
        Live();
        if (_fellas.TryGetValue(entityId, out var fella))
            return _blood.TryGetStains(fella.Ragdoll, out token, out version, out marks);
        token = 0;
        version = 0;
        marks = default;
        return false;
    }

    public bool IsExcludedWetSupport(ulong stableId)
    {
        Live();
        return _blood.IsExcludedWetSupport(stableId);
    }

    public ReadOnlySpan<StaticBloodPool> StaticBloodPools
    {
        get
        {
            Live();
            return _blood.StaticPools;
        }
    }

    public ReadOnlySpan<BloodFilmNode> BloodFilms
    {
        get
        {
            Live();
            return _blood.FilmNodes;
        }
    }

    public ReadOnlySpan<SurfaceBloodStain> SurfaceBloodStains
    {
        get
        {
            Live();
            return _blood.SurfaceStains;
        }
    }

    public ReadOnlySpan<BloodDrip> BloodDrips
    {
        get
        {
            Live();
            return _blood.Drips;
        }
    }

    private bool IsFellaWorldAnchored(FellaState fella) =>
        AnyConnectedJoint(fella.Def.Id, checkWorldAnchor: true, targetEntityId: null);

    private bool IsDistalArmPart(int partIndex) =>
        (uint)partIndex < 32u && (_distalArmPartMask & (1u << partIndex)) != 0u;

    private bool IsFellaGrabbed(FellaState fella)
    {
        if (_grabEntityId is null) return false;
        if (string.Equals(_grabEntityId, fella.Def.Id, StringComparison.Ordinal))
            return !IsDistalArmPart(_grabPartIndex);
        return AnyConnectedJoint(_grabEntityId, checkWorldAnchor: false, targetEntityId: fella.Def.Id);
    }

    private bool AnyConnectedJoint(string startId, bool checkWorldAnchor, string? targetEntityId)
    {
        int jointCount = _jointOrder.Count;
        if (jointCount == 0) return false;

        if (_grabJointVisited.Length < jointCount)
            _grabJointVisited = new bool[Math.Max(jointCount, 8)];
        Array.Clear(_grabJointVisited, 0, jointCount);

        int maxQueue = jointCount + 1;
        if (_grabQueueScratch.Length < maxQueue)
            _grabQueueScratch = new string[Math.Max(maxQueue, 8)];

        int qHead = 0;
        int qTail = 0;
        _grabQueueScratch[qTail++] = startId;

        try
        {
            while (qHead < qTail)
            {
                string cur = _grabQueueScratch[qHead++];
                for (int i = 0; i < jointCount; i++)
                {
                    if (_grabJointVisited[i]) continue;
                    if (!_joints.TryGetValue(_jointOrder[i], out var uj)) continue;
                    var def = uj.Def;
                    if (checkWorldAnchor && def.Kind == SandboxJointKind.Rope) continue;
                    if (!checkWorldAnchor && def.EntityBId is null) continue;

                    string? next = null;
                    if (string.Equals(def.EntityAId, cur, StringComparison.Ordinal))
                    {
                        if (checkWorldAnchor && def.EntityBId is null) return true;
                        next = def.EntityBId;
                    }
                    else if (def.EntityBId is not null && string.Equals(def.EntityBId, cur, StringComparison.Ordinal))
                    {
                        next = def.EntityAId;
                    }
                    if (next is null) continue;

                    _grabJointVisited[i] = true;
                    if (targetEntityId is not null && string.Equals(next, targetEntityId, StringComparison.Ordinal))
                        return true;
                    if (checkWorldAnchor)
                    {
                        if (_props.TryGetValue(next, out var prop) && prop.Def.Frozen) return true;
                        if (_fellas.TryGetValue(next, out var other) && (other.Def.Frozen || other.LiveRestrained)) return true;
                    }

                    bool seen = false;
                    for (int q = 0; q < qTail; q++)
                    {
                        if (string.Equals(_grabQueueScratch[q], next, StringComparison.Ordinal))
                        {
                            seen = true;
                            break;
                        }
                    }
                    if (!seen) _grabQueueScratch[qTail++] = next;
                }
            }
            return false;
        }
        finally
        {
            Array.Clear(_grabQueueScratch, 0, qTail);
        }
    }

    private static Quat[][] BuildPassiveBreathingKeys(BodyPlan plan)
    {
        int count = plan.Joints.Count;
        int spine = plan.JointIndex("Spine");
        int neck = plan.JointIndex("Neck");
        int shoulderL = plan.JointIndex("Shoulder", Side.Left);
        int shoulderR = plan.JointIndex("Shoulder", Side.Right);

        var k0 = new Quat[count];
        var k1 = new Quat[count];
        Array.Fill(k0, Quat.Identity);
        Array.Fill(k1, Quat.Identity);

        k0[spine] = Quat.FromAxisAngle(1f, 0f, 0f, 0.02f);
        k0[neck] = Quat.FromAxisAngle(1f, 0f, 0f, -0.02f);
        k0[shoulderL] = Quat.FromAxisAngle(0f, 0f, 1f, 0.05f);
        k0[shoulderR] = Quat.FromAxisAngle(0f, 0f, 1f, -0.05f);

        k1[spine] = Quat.FromAxisAngle(1f, 0f, 0f, -0.05f);
        k1[neck] = Quat.FromAxisAngle(1f, 0f, 0f, 0.05f);
        k1[shoulderL] = Quat.FromAxisAngle(0f, 0f, 1f, 0.12f) * Quat.FromAxisAngle(1f, 0f, 0f, -0.04f);
        k1[shoulderR] = Quat.FromAxisAngle(0f, 0f, 1f, -0.12f) * Quat.FromAxisAngle(1f, 0f, 0f, -0.04f);

        return new[] { k0, k1 };
    }

    private bool EvaluateSeesDeadBody(FellaState observer)
    {
        var v = _world.View;
        int headLane = observer.Ragdoll.BodyLane(_headPart);
        float ox = v.PositionX[headLane];
        float oy = v.PositionY[headLane];
        float oz = v.PositionZ[headLane];

        var hq = new Quat(v.RotationX[headLane], v.RotationY[headLane], v.RotationZ[headLane], v.RotationW[headLane]);
        hq.Rotate(0f, 0f, 1f, out float fx, out float fy, out float fz);
        float fLenSq = fx * fx + fy * fy + fz * fz;
        if (fLenSq <= 1e-12f) return false;
        float invFLen = 1f / MathF.Sqrt(fLenSq);
        fx *= invFLen;
        fy *= invFLen;
        fz *= invFLen;

        float maxRangeSq = DeadBodySightRange * DeadBodySightRange;
        foreach (var kv in _fellas)
        {
            var other = kv.Value;
            if (ReferenceEquals(other, observer) || !other.Physiology.Dead) continue;

            if (CanSeeBodyPoint(v, ox, oy, oz, fx, fy, fz, maxRangeSq, other.Ragdoll.BodyLane(_headPart)) ||
                CanSeeBodyPoint(v, ox, oy, oz, fx, fy, fz, maxRangeSq, other.Ragdoll.BodyLane(_torsoPart)) ||
                CanSeeBodyPoint(v, ox, oy, oz, fx, fy, fz, maxRangeSq, other.Ragdoll.BodyLane(_pelvisPart)))
            {
                return true;
            }
        }

        return false;
    }

    private bool CanSeeBodyPoint(
        Box3DSoaView v,
        float ox, float oy, float oz,
        float fx, float fy, float fz,
        float maxRangeSq,
        int targetLane)
    {
        float tx = v.PositionX[targetLane];
        float ty = v.PositionY[targetLane];
        float tz = v.PositionZ[targetLane];

        float dx = tx - ox;
        float dy = ty - oy;
        float dz = tz - oz;
        float distSq = dx * dx + dy * dy + dz * dz;
        if (distSq > maxRangeSq) return false;
        if (distSq < 1e-8f) return true;

        float invDist = 1f / MathF.Sqrt(distSq);
        float cosAngle = (dx * fx + dy * fy + dz * fz) * invDist;
        if (cosAngle < DeadBodySightCosHalfFov) return false;

        return IsLineOfSightClear(ox, oy, oz, tx, ty, tz);
    }

    private bool IsLineOfSightClear(float ox, float oy, float oz, float tx, float ty, float tz)
    {
        float dx = tx - ox;
        float dy = ty - oy;
        float dz = tz - oz;

        // Ground static box: center (0, -0.5, 0), half-extents (20, 0.5, 20) -> [-20,20] x [-1,0] x [-20,20].
        if (RayIntersectsBox(ox, oy, oz, dx, dy, dz, -20f, 20f, -1f, 0f, -20f, 20f))
            return false;

        var v = _world.View;
        foreach (var kv in _props)
        {
            var prop = kv.Value;
            int lane = prop.Body.Lane;
            float px = v.PositionX[lane];
            float py = v.PositionY[lane];
            float pz = v.PositionZ[lane];

            float qx = v.RotationX[lane];
            float qy = v.RotationY[lane];
            float qz = v.RotationZ[lane];
            float qw = v.RotationW[lane];
            float qLenSq = qx * qx + qy * qy + qz * qz + qw * qw;
            Quat qInv;
            if (qLenSq > 1e-12f)
            {
                float invQ = 1f / MathF.Sqrt(qLenSq);
                qInv = new Quat(-qx * invQ, -qy * invQ, -qz * invQ, qw * invQ);
            }
            else
            {
                qInv = Quat.Identity;
            }

            qInv.Rotate(ox - px, oy - py, oz - pz, out float lox, out float loy, out float loz);
            qInv.Rotate(dx, dy, dz, out float ldx, out float ldy, out float ldz);

            var def = prop.Def;
            bool hit = def.Shape switch
            {
                SandboxPropShape.Sphere => RayIntersectsSphere(lox, loy, loz, ldx, ldy, ldz, def.SizeX),
                SandboxPropShape.Capsule => RayIntersectsCapsuleY(lox, loy, loz, ldx, ldy, ldz, def.SizeX, def.SizeY),
                _ => RayIntersectsBox(lox, loy, loz, ldx, ldy, ldz, -def.SizeX, def.SizeX, -def.SizeY, def.SizeY, -def.SizeZ, def.SizeZ),
            };
            if (hit) return false;
        }

        return true;
    }

    private static bool RayIntersectsBox(
        float ox, float oy, float oz,
        float dx, float dy, float dz,
        float minX, float maxX,
        float minY, float maxY,
        float minZ, float maxZ)
    {
        float tMin = 0f;
        float tMax = 1f;
        if (!ClipSlab(ox, dx, minX, maxX, ref tMin, ref tMax)) return false;
        if (!ClipSlab(oy, dy, minY, maxY, ref tMin, ref tMax)) return false;
        if (!ClipSlab(oz, dz, minZ, maxZ, ref tMin, ref tMax)) return false;
        return tMin <= tMax;
    }

    private static bool ClipSlab(float o, float d, float min, float max, ref float tMin, ref float tMax)
    {
        if (MathF.Abs(d) < 1e-8f)
            return o >= min && o <= max;
        float invD = 1f / d;
        float t1 = (min - o) * invD;
        float t2 = (max - o) * invD;
        if (t1 > t2) (t1, t2) = (t2, t1);
        if (t1 > tMin) tMin = t1;
        if (t2 < tMax) tMax = t2;
        return tMin <= tMax;
    }

    private static bool RayIntersectsSphere(
        float ox, float oy, float oz,
        float dx, float dy, float dz,
        float radius)
    {
        float c = ox * ox + oy * oy + oz * oz - radius * radius;
        if (c <= 0f) return true;
        float a = dx * dx + dy * dy + dz * dz;
        if (a < 1e-12f) return false;
        float b = ox * dx + oy * dy + oz * dz;
        float disc = b * b - a * c;
        if (disc < 0f) return false;
        float s = MathF.Sqrt(disc);
        float t0 = (-b - s) / a;
        float t1 = (-b + s) / a;
        return t1 >= 0f && t0 <= 1f;
    }

    private static bool RayIntersectsCapsuleY(
        float ox, float oy, float oz,
        float dx, float dy, float dz,
        float radius, float halfLength)
    {
        if (RayIntersectsSphere(ox, oy - halfLength, oz, dx, dy, dz, radius)) return true;
        if (RayIntersectsSphere(ox, oy + halfLength, oz, dx, dy, dz, radius)) return true;

        float tMin = 0f;
        float tMax = 1f;
        if (!ClipSlab(oy, dy, -halfLength, halfLength, ref tMin, ref tMax)) return false;

        float c = ox * ox + oz * oz - radius * radius;
        float a = dx * dx + dz * dz;
        if (a < 1e-12f) return c <= 0f;
        float b = ox * dx + oz * dz;
        float disc = b * b - a * c;
        if (disc < 0f) return false;
        float s = MathF.Sqrt(disc);
        float t0 = (-b - s) / a;
        float t1 = (-b + s) / a;
        return t1 >= tMin && t0 <= tMax;
    }

    private void Live() => ObjectDisposedException.ThrowIf(_disposed, this);
}
