using System;
using System.Collections.Generic;
using GameCult.Caching;
using Lodur;
using MessagePack;

namespace BadDay.Core;

public enum SandboxEntityKind
{
    Fella = 0,
    Prop = 1,
    PainBox = 2,
    Emitter = 3,
}

public enum SandboxPropShape
{
    Box = 0,
    Sphere = 1,
    Capsule = 2,
}

public enum FellaBrainKind
{
    Office = 0,
    Chamber = 1,
    Passive = 2,
}

public enum SandboxJointKind
{
    Weld = 0,
    Revolute = 1,
    Pin = 2,
    Rope = 3,
}

[MessagePackObject]
public sealed class SandboxEntityDef
{
    [Key(0)] public string Id { get; set; } = string.Empty;
    [Key(1)] public string Name { get; set; } = string.Empty;
    [Key(2)] public SandboxEntityKind Kind { get; set; }

    [Key(3)] public float X { get; set; }
    [Key(4)] public float Y { get; set; }
    [Key(5)] public float Z { get; set; }
    [Key(6)] public float RotX { get; set; }
    [Key(7)] public float RotY { get; set; }
    [Key(8)] public float RotZ { get; set; }
    [Key(9)] public float RotW { get; set; } = 1f;
    [Key(10)] public bool Frozen { get; set; }

    // Prop dimensions and PainBox half-extents.
    [Key(11)] public SandboxPropShape Shape { get; set; } = SandboxPropShape.Box;
    [Key(12)] public float SizeX { get; set; } = 0.25f;
    [Key(13)] public float SizeY { get; set; } = 0.25f;
    [Key(14)] public float SizeZ { get; set; } = 0.25f;
    [Key(15)] public float Density { get; set; } = 500f;
    [Key(16)] public float Friction { get; set; } = 0.6f;
    [Key(17)] public float Restitution { get; set; }

    // Fella settings.
    [Key(18)] public FellaBrainKind Brain { get; set; } = FellaBrainKind.Office;
    [Key(19)] public bool Restrained { get; set; } = true;
    [Key(20)] public double Payment { get; set; } = 100.0;
    [Key(21)] public double SlowScale { get; set; } = 20.0;

    // PainBox & Emitter settings (DurationSeconds == 0 denotes continuous emitter).
    [Key(22)] public double Intensity { get; set; } = 0.8;
    [Key(23)] public Channel Channel { get; set; } = Channel.Audio;
    [Key(24)] public float Radius { get; set; } = 10f;
    [Key(25)] public double OnsetSeconds { get; set; }
    [Key(26)] public double? PeriodSeconds { get; set; }
    [Key(27)] public double DurationSeconds { get; set; }
    [Key(28)] public double Jitter { get; set; }
    [Key(29)] public double RampSeconds { get; set; }

    [Key(30), CultElementId(nameof(Id))]
    public string ElementId { get; set; } = string.Empty;

    [Key(31)] public string? SeatEntityId { get; set; }

    public SandboxEntityDef Clone() => new()
    {
        Id = Id,
        Name = Name,
        Kind = Kind,
        X = X,
        Y = Y,
        Z = Z,
        RotX = RotX,
        RotY = RotY,
        RotZ = RotZ,
        RotW = RotW,
        Frozen = Frozen,
        Shape = Shape,
        SizeX = SizeX,
        SizeY = SizeY,
        SizeZ = SizeZ,
        Density = Density,
        Friction = Friction,
        Restitution = Restitution,
        Brain = Brain,
        Restrained = Restrained,
        Payment = Payment,
        SlowScale = SlowScale,
        Intensity = Intensity,
        Channel = Channel,
        Radius = Radius,
        OnsetSeconds = OnsetSeconds,
        PeriodSeconds = PeriodSeconds,
        DurationSeconds = DurationSeconds,
        Jitter = Jitter,
        RampSeconds = RampSeconds,
        ElementId = string.Empty,
        SeatEntityId = SeatEntityId,
    };
}

[MessagePackObject]
public sealed class SandboxJointDef
{
    [Key(0)] public string Id { get; set; } = string.Empty;
    [Key(1)] public SandboxJointKind Kind { get; set; } = SandboxJointKind.Weld;
    [Key(2)] public string EntityAId { get; set; } = string.Empty;
    [Key(3)] public int PartAIndex { get; set; } = -1;
    [Key(4)] public string? EntityBId { get; set; }
    [Key(5)] public int? PartBIndex { get; set; }
    [Key(6)] public float AnchorX { get; set; }
    [Key(7)] public float AnchorY { get; set; }
    [Key(8)] public float AnchorZ { get; set; }
    [Key(9)] public float AxisX { get; set; }
    [Key(10)] public float AxisY { get; set; } = 1f;
    [Key(11)] public float AxisZ { get; set; }
    [Key(12)] public float BreakForce { get; set; } = float.PositiveInfinity;
    [Key(13)] public float BreakTorque { get; set; } = float.PositiveInfinity;

    [Key(14), CultElementId(nameof(Id))]
    public string ElementId { get; set; } = string.Empty;

    [Key(15)] public float AnchorBX { get; set; }
    [Key(16)] public float AnchorBY { get; set; }
    [Key(17)] public float AnchorBZ { get; set; }
    [Key(18)] public float RestLength { get; set; }

    public SandboxJointDef Clone() => new()
    {
        Id = Id,
        Kind = Kind,
        EntityAId = EntityAId,
        PartAIndex = PartAIndex,
        EntityBId = EntityBId,
        PartBIndex = PartBIndex,
        AnchorX = AnchorX,
        AnchorY = AnchorY,
        AnchorZ = AnchorZ,
        AxisX = AxisX,
        AxisY = AxisY,
        AxisZ = AxisZ,
        BreakForce = BreakForce,
        BreakTorque = BreakTorque,
        ElementId = string.Empty,
        AnchorBX = AnchorBX,
        AnchorBY = AnchorBY,
        AnchorBZ = AnchorBZ,
        RestLength = RestLength,
    };
}

[CultDocument("bds.sandbox_scene", "bds.sandbox_scene.v1")]
[MessagePackObject]
public sealed class SandboxSceneDef
{
    [Key(0)] public string Name { get; set; } = "Untitled";
    [Key(1)] public ulong Seed { get; set; } = 1;
    [Key(2)] public List<SandboxEntityDef> Entities { get; set; } = new();
    [Key(3)] public List<SandboxJointDef> Joints { get; set; } = new();

    public SandboxSceneDef Clone()
    {
        var copy = new SandboxSceneDef
        {
            Name = Name,
            Seed = Seed,
            Entities = new List<SandboxEntityDef>(Entities.Count),
            Joints = new List<SandboxJointDef>(Joints.Count),
        };
        foreach (var entity in Entities) copy.Entities.Add(entity.Clone());
        foreach (var joint in Joints) copy.Joints.Add(joint.Clone());
        return copy;
    }

    private static readonly int FellaPartCount = BodyPlans.Humanoid().Parts.Count;

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
            throw new ArgumentException("Scene Name must be non-empty.", nameof(Name));

        var entitiesById = new Dictionary<string, SandboxEntityDef>(StringComparer.Ordinal);
        foreach (var e in Entities)
        {
            if (e is null) throw new ArgumentException("Scene contains a null entity.");
            if (string.IsNullOrWhiteSpace(e.Id)) throw new ArgumentException("Entity Id must be non-empty.");
            if (!entitiesById.TryAdd(e.Id, e)) throw new ArgumentException($"Duplicate entity Id '{e.Id}'.");
            if (!float.IsFinite(e.X) || !float.IsFinite(e.Y) || !float.IsFinite(e.Z))
                throw new ArgumentException($"Entity '{e.Id}' has non-finite position.");

            float qLen2 = e.RotX * e.RotX + e.RotY * e.RotY + e.RotZ * e.RotZ + e.RotW * e.RotW;
            if (!float.IsFinite(qLen2) || qLen2 <= 0f)
                throw new ArgumentException($"Entity '{e.Id}' has invalid rotation.");

            switch (e.Kind)
            {
                case SandboxEntityKind.Prop:
                    if (!float.IsFinite(e.SizeX) || e.SizeX <= 0f)
                        throw new ArgumentException($"Prop '{e.Id}' SizeX must be finite and positive.");
                    if (e.Shape != SandboxPropShape.Sphere && (!float.IsFinite(e.SizeY) || e.SizeY <= 0f))
                        throw new ArgumentException($"Prop '{e.Id}' SizeY must be finite and positive.");
                    if (e.Shape == SandboxPropShape.Box && (!float.IsFinite(e.SizeZ) || e.SizeZ <= 0f))
                        throw new ArgumentException($"Prop '{e.Id}' SizeZ must be finite and positive.");
                    if (!float.IsFinite(e.Density) || e.Density <= 0f)
                        throw new ArgumentException($"Prop '{e.Id}' Density must be finite and positive.");
                    if (!float.IsFinite(e.Friction) || e.Friction < 0f)
                        throw new ArgumentException($"Prop '{e.Id}' Friction must be finite and non-negative.");
                    if (!float.IsFinite(e.Restitution) || e.Restitution < 0f)
                        throw new ArgumentException($"Prop '{e.Id}' Restitution must be finite and non-negative.");
                    break;

                case SandboxEntityKind.PainBox:
                    if (!float.IsFinite(e.SizeX) || e.SizeX <= 0f ||
                        !float.IsFinite(e.SizeY) || e.SizeY <= 0f ||
                        !float.IsFinite(e.SizeZ) || e.SizeZ <= 0f)
                        throw new ArgumentException($"PainBox '{e.Id}' half-extents must be finite and positive.");
                    if (!double.IsFinite(e.Intensity) || e.Intensity < 0.0 || e.Intensity > PainBox.MaxLevel)
                        throw new ArgumentOutOfRangeException(nameof(e.Intensity), e.Intensity, $"PainBox '{e.Id}' intensity must be in [0, {PainBox.MaxLevel}].");
                    if (!double.IsFinite(e.RampSeconds) || e.RampSeconds < 0.0)
                        throw new ArgumentException($"PainBox '{e.Id}' RampSeconds must be finite and non-negative.");
                    if (!double.IsFinite(e.Jitter) || e.Jitter < 0.0)
                        throw new ArgumentException($"PainBox '{e.Id}' Jitter must be finite and non-negative.");
                    break;

                case SandboxEntityKind.Emitter:
                    if (!float.IsFinite(e.Radius) || e.Radius <= 0f)
                        throw new ArgumentException($"Emitter '{e.Id}' Radius must be finite and positive.");
                    if (!double.IsFinite(e.Intensity) || e.Intensity < 0.0)
                        throw new ArgumentException($"Emitter '{e.Id}' Intensity must be finite and non-negative.");
                    if (!double.IsFinite(e.OnsetSeconds) || e.OnsetSeconds < 0.0)
                        throw new ArgumentException($"Emitter '{e.Id}' OnsetSeconds must be finite and non-negative.");
                    if (e.PeriodSeconds is { } period && (!double.IsFinite(period) || period <= 0.0))
                        throw new ArgumentException($"Emitter '{e.Id}' PeriodSeconds must be finite and positive.");
                    if (!double.IsFinite(e.DurationSeconds) || e.DurationSeconds < 0.0)
                        throw new ArgumentException($"Emitter '{e.Id}' DurationSeconds must be finite and non-negative.");
                    if (!double.IsFinite(e.RampSeconds) || e.RampSeconds < 0.0)
                        throw new ArgumentException($"Emitter '{e.Id}' RampSeconds must be finite and non-negative.");
                    if (!double.IsFinite(e.Jitter) || e.Jitter < 0.0)
                        throw new ArgumentException($"Emitter '{e.Id}' Jitter must be finite and non-negative.");
                    break;

                case SandboxEntityKind.Fella:
                    if (!double.IsFinite(e.Payment) || e.Payment < 0.0)
                        throw new ArgumentException($"Fella '{e.Id}' Payment must be finite and non-negative.");
                    if (!double.IsFinite(e.SlowScale) || e.SlowScale <= 0.0)
                        throw new ArgumentException($"Fella '{e.Id}' SlowScale must be finite and positive.");
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(e.Kind), $"Unknown entity kind {e.Kind}.");
            }
        }

        foreach (var e in Entities)
        {
            if (e.Kind != SandboxEntityKind.Fella || e.SeatEntityId is null) continue;
            if (string.IsNullOrWhiteSpace(e.SeatEntityId) || !entitiesById.TryGetValue(e.SeatEntityId, out var seatEntity))
                throw new ArgumentException($"Fella '{e.Id}' references unknown SeatEntityId '{e.SeatEntityId}'.");
            if (seatEntity.Kind != SandboxEntityKind.Prop)
                throw new ArgumentException($"Fella '{e.Id}' SeatEntityId '{e.SeatEntityId}' has kind {seatEntity.Kind}, which cannot be used as a seat.");
        }

        var jointIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var j in Joints)
        {
            if (j is null) throw new ArgumentException("Scene contains a null joint.");
            if (string.IsNullOrWhiteSpace(j.Id)) throw new ArgumentException("Joint Id must be non-empty.");
            if (!jointIds.Add(j.Id)) throw new ArgumentException($"Duplicate joint Id '{j.Id}'.");
            if (j.Kind is not (SandboxJointKind.Weld or SandboxJointKind.Revolute or SandboxJointKind.Pin or SandboxJointKind.Rope))
                throw new ArgumentOutOfRangeException(nameof(j.Kind), j.Kind, $"Joint '{j.Id}' has unknown kind {j.Kind}.");
            if (string.IsNullOrWhiteSpace(j.EntityAId) || !entitiesById.TryGetValue(j.EntityAId, out var entityA))
                throw new ArgumentException($"Joint '{j.Id}' references unknown EntityAId '{j.EntityAId}'.");
            if (entityA.Kind is not (SandboxEntityKind.Fella or SandboxEntityKind.Prop))
                throw new ArgumentException($"Joint '{j.Id}' EntityAId '{j.EntityAId}' has kind {entityA.Kind}, which cannot be jointed.");
            if (entityA.Kind == SandboxEntityKind.Fella && (j.PartAIndex < 0 || j.PartAIndex >= FellaPartCount))
                throw new ArgumentOutOfRangeException(nameof(j.PartAIndex), j.PartAIndex, $"Joint '{j.Id}' Fella PartAIndex must be in [0, {FellaPartCount - 1}].");

            if (j.EntityBId is not null)
            {
                if (string.IsNullOrWhiteSpace(j.EntityBId) || !entitiesById.TryGetValue(j.EntityBId, out var entityB))
                    throw new ArgumentException($"Joint '{j.Id}' references unknown EntityBId '{j.EntityBId}'.");
                if (entityB.Kind is not (SandboxEntityKind.Fella or SandboxEntityKind.Prop))
                    throw new ArgumentException($"Joint '{j.Id}' EntityBId '{j.EntityBId}' has kind {entityB.Kind}, which cannot be jointed.");
                if (entityB.Kind == SandboxEntityKind.Fella && (j.PartBIndex is not int partB || partB < 0 || partB >= FellaPartCount))
                    throw new ArgumentOutOfRangeException(nameof(j.PartBIndex), j.PartBIndex, $"Joint '{j.Id}' Fella PartBIndex must be in [0, {FellaPartCount - 1}].");
                if (j.EntityAId == j.EntityBId)
                {
                    if (j.Kind != SandboxJointKind.Rope || entityA.Kind != SandboxEntityKind.Fella || j.PartAIndex == j.PartBIndex)
                        throw new ArgumentException($"Joint '{j.Id}' cannot attach entity '{j.EntityAId}' to itself.");
                }
            }

            if (!float.IsFinite(j.AnchorX) || !float.IsFinite(j.AnchorY) || !float.IsFinite(j.AnchorZ))
                throw new ArgumentException($"Joint '{j.Id}' has non-finite anchor.");
            if (j.Kind == SandboxJointKind.Rope)
            {
                if (!float.IsFinite(j.AnchorBX) || !float.IsFinite(j.AnchorBY) || !float.IsFinite(j.AnchorBZ))
                    throw new ArgumentException($"Joint '{j.Id}' has non-finite AnchorB.");
                if (!float.IsFinite(j.RestLength) || j.RestLength < 0f)
                    throw new ArgumentException($"Joint '{j.Id}' RestLength must be finite and non-negative.");
            }
            float axisLen2 = j.AxisX * j.AxisX + j.AxisY * j.AxisY + j.AxisZ * j.AxisZ;
            if (!float.IsFinite(axisLen2) || axisLen2 <= 0f)
                throw new ArgumentException($"Joint '{j.Id}' has zero or non-finite axis.");
            if (float.IsNaN(j.BreakForce) || j.BreakForce < 0f)
                throw new ArgumentException($"Joint '{j.Id}' BreakForce must be non-negative.");
            if (float.IsNaN(j.BreakTorque) || j.BreakTorque < 0f)
                throw new ArgumentException($"Joint '{j.Id}' BreakTorque must be non-negative.");
        }
    }
}
