using System;
using System.Collections.Generic;
using BadDay.Ymir;
using Godot;
using Ymir.Box3D;

namespace BadDay.Client;

public delegate bool BloodStainResolver(string entityId, out ulong token, out int version, out ReadOnlySpan<BloodStainMark> marks);

/// <summary>
/// Draws Ymir's world from its lanes and writes nothing back: one carrier Node3D per live stable id, posed each frame from the lanes so
/// physics interpolation has something to interpolate. Fella parts (resolved via <see cref="PartResolver"/> with <c>PartIndex &gt;= 0</c>) are
/// drawn by per-Fella <see cref="FellaSkin"/> instances from their carriers' poses; every other shaped body holds one MeshInstance3D of its
/// own primitive (a capsule, box or sphere of the lane's size), and anchors/tombstones draw nothing.
/// </summary>
public partial class BodyRenderer : Node3D
{
    private static readonly int PelvisPartIndex = SeatedPuppet.Plan.PartIndex("Pelvis");

    private readonly Dictionary<ulong, Node3D> _carriers = new();
    private readonly Dictionary<string, FellaSkin> _skins = new(StringComparer.Ordinal);
    private readonly Dictionary<(string EntityId, int PartIndex), ulong> _entityToStableId = new();
    private readonly HashSet<ulong> _seen = new();
    private readonly Dictionary<string, ulong[]> _fellaPartsScratch = new(StringComparer.Ordinal);
    private readonly ShaderMaterial _figure = Look.Ps1(Look.SkinTexture, Colors.White);
    private readonly ShaderMaterial _prop = Look.Ps1(Look.PropTexture, Colors.White, tile: 0.5f, tileLocal: true);
    private readonly ShaderMaterial _scenery = Look.Ps1(Look.TileTexture, Colors.White, tile: 1f);

    /// <summary>Resolves a lane's StableId to its owning entity and part index (-1 for props, &gt;= 0 for Fella parts).</summary>
    public Func<ulong, (string EntityId, int PartIndex)?>? PartResolver { get; set; }

    /// <summary>Resolves a Fella entity id to its severed joint bitmask.</summary>
    public Func<string, uint>? SeveredJointsResolver { get; set; }

    /// <summary>Resolves a Fella entity id to its blood stain marks, monotonic token, and version.</summary>
    public BloodStainResolver? StainResolver { get; set; }

    /// <summary>Live bodies drawn, static and dynamic.</summary>
    public int BodyCount => _carriers.Count;

    /// <summary>Number of live <see cref="FellaSkin"/> instances managed by this renderer.</summary>
    public int SkinCount => _skins.Count;

    /// <summary>How many primitive MeshInstance3D this renderer has made: a Reset with the same bodies makes none.</summary>
    public int MeshBuilds { get; private set; }

    public ShaderMaterial PropMaterial => _prop;
    public ShaderMaterial SceneryMaterial => _scenery;

    /// <summary>Legacy accessor returning the first live Fella skin.</summary>
    public FellaSkin Skin
    {
        get
        {
            foreach (var skin in _skins.Values) return skin;
            throw new InvalidOperationException("BodyRenderer has no live FellaSkin.");
        }
    }

    /// <summary>Returns the <see cref="FellaSkin"/> for entity <paramref name="entityId"/>, or null if none.</summary>
    public FellaSkin? SkinOf(string entityId) => _skins.TryGetValue(entityId, out var skin) ? skin : null;

    /// <summary>The world centre of the first live Fella's drawn bounds as of the last frame, or null before the skin has posed once.</summary>
    public Vector3? PuppetCentre
    {
        get
        {
            foreach (var skin in _skins.Values) return skin.Centre;
            return null;
        }
    }

    /// <summary>Where body <paramref name="stableId"/> is drawn now, or null if it is not drawn.</summary>
    public Transform3D? PoseOf(ulong stableId) => _carriers.TryGetValue(stableId, out var c) ? c.Transform : null;

    /// <summary>The same pose as rendered this frame, between the last two ticks (a static body does not move).</summary>
    public Transform3D? InterpolatedPoseOf(ulong stableId) => _carriers.TryGetValue(stableId, out var c) ? c.GetGlobalTransformInterpolated() : null;

    /// <summary>World pose of <paramref name="entityId"/> (and optional <paramref name="partIndex"/>), or null if absent.</summary>
    public Transform3D? EntityPoseOf(string entityId, int partIndex = -1)
    {
        if (_entityToStableId.TryGetValue((entityId, partIndex), out ulong stableId))
            return PoseOf(stableId);
        if (partIndex < 0 && _entityToStableId.TryGetValue((entityId, PelvisPartIndex), out ulong pelvisId))
            return PoseOf(pelvisId);
        return null;
    }

    /// <summary>Raycasts all live <see cref="FellaSkin"/> meshes, returning the closest hit strictly nearer than <paramref name="maxDist"/>.</summary>
    public bool TryPickSkin(Vector3 origin, Vector3 dir, float maxDist, out string? entityId, out int partIndex, out Vector3 point, out Vector3 normal, out float distance)
    {
        entityId = null;
        partIndex = -1;
        point = default;
        normal = default;
        distance = maxDist;
        bool any = false;

        foreach (var (id, skin) in _skins)
        {
            if (skin.TryRaycast(origin, dir, distance, out int part, out var pt, out var nm, out float d))
            {
                any = true;
                entityId = id;
                partIndex = part;
                point = pt;
                normal = nm;
                distance = d;
            }
        }
        return any;
    }

    /// <summary>Makes the carriers and skins match the live lanes (creates the missing, frees the gone, poses every one). <paramref name="teleport"/> skips interpolation from the previous pose.</summary>
    public void Sync(in Box3DSoaView view, bool teleport = false)
    {
        var ids = view.StableId;
        var kinds = view.Kind;
        int liveCount = 0;
        for (int i = 0; i < ids.Length; i++)
        {
            if (ids[i] != 0 && (Box3DSoaKind)kinds[i] != Box3DSoaKind.Removed)
                liveCount++;
        }

        if (liveCount != _carriers.Count || !AllPresent(ids, kinds))
        {
            _seen.Clear();
            _entityToStableId.Clear();
            _fellaPartsScratch.Clear();
            int partCount = SeatedPuppet.Plan.Parts.Count;

            for (int i = 0; i < ids.Length; i++)
            {
                ulong id = ids[i];
                var kind = (Box3DSoaKind)kinds[i];
                if (id == 0 || kind == Box3DSoaKind.Removed) continue;
                _seen.Add(id);

                var resolved = PartResolver?.Invoke(id);
                if (resolved is { } r)
                {
                    _entityToStableId[(r.EntityId, r.PartIndex)] = id;
                    if (r.PartIndex >= 0 && r.PartIndex < partCount)
                    {
                        if (!_fellaPartsScratch.TryGetValue(r.EntityId, out var arr))
                            _fellaPartsScratch[r.EntityId] = arr = new ulong[partCount];
                        arr[r.PartIndex] = id;
                    }
                }
            }

            foreach (var id in new List<ulong>(_carriers.Keys))
            {
                if (_seen.Contains(id)) continue;
                _carriers[id].QueueFree();
                _carriers.Remove(id);
            }

            foreach (var entityId in new List<string>(_skins.Keys))
            {
                if (_fellaPartsScratch.ContainsKey(entityId)) continue;
                _skins[entityId].QueueFree();
                _skins.Remove(entityId);
            }

            foreach (var (entityId, partIds) in _fellaPartsScratch)
            {
                if (!_skins.TryGetValue(entityId, out var skin))
                {
                    skin = new FellaSkin { Name = $"Skin_{entityId}" };
                    skin.SetPartStableIds(partIds);
                    AddChild(skin);
                    _skins[entityId] = skin;
                }
                else
                {
                    skin.SetPartStableIds(partIds);
                }
            }

            for (int i = 0; i < ids.Length; i++)
            {
                ulong id = ids[i];
                var kind = (Box3DSoaKind)kinds[i];
                if (id == 0 || kind == Box3DSoaKind.Removed) continue;
                if (_carriers.ContainsKey(id)) continue;

                var node = new Node3D { Name = $"Body{id}" };
                var part = PartResolver?.Invoke(id);
                bool isFellaPart = part is { PartIndex: >= 0 };
                if (!isFellaPart && PrimitiveOf(kind, view.Size0[i], view.Size1[i], view.Size2[i]) is { } primitive)
                {
                    var material = kind == Box3DSoaKind.StaticBox ? _scenery : (isFellaPart ? _figure : _prop);
                    node.AddChild(new MeshInstance3D { Name = "Mesh", Mesh = primitive, MaterialOverride = material });
                    MeshBuilds++;
                }
                AddChild(node);
                _carriers[id] = node;
                teleport = true;
            }
        }

        var px = view.PositionX; var py = view.PositionY; var pz = view.PositionZ;
        var rx = view.RotationX; var ry = view.RotationY; var rz = view.RotationZ; var rw = view.RotationW;
        for (int i = 0; i < ids.Length; i++)
        {
            ulong id = ids[i];
            if (id == 0 || (Box3DSoaKind)kinds[i] == Box3DSoaKind.Removed) continue;
            var node = _carriers[id];
            node.Transform = new Transform3D(new Basis(new Quaternion(rx[i], ry[i], rz[i], rw[i])), new Vector3(px[i], py[i], pz[i]));
            if (teleport) node.ResetPhysicsInterpolation();
        }

        if (SeveredJointsResolver is { } severResolver)
        {
            foreach (var (entityId, skin) in _skins)
                skin.SetSeveredJointMask(severResolver(entityId));
        }

        if (StainResolver is { } stainResolver)
        {
            foreach (var (entityId, skin) in _skins)
            {
                if (stainResolver(entityId, out ulong token, out int version, out var marks))
                    skin.SyncStains(token, version, marks);
                else
                    skin.ClearStains();
            }
        }

        if (teleport)
        {
            foreach (var skin in _skins.Values)
                skin.Deform();
        }
    }

    private bool AllPresent(ReadOnlySpan<ulong> ids, ReadOnlySpan<uint> kinds)
    {
        for (int i = 0; i < ids.Length; i++)
        {
            ulong id = ids[i];
            if (id == 0 || (Box3DSoaKind)kinds[i] == Box3DSoaKind.Removed) continue;
            if (!_carriers.ContainsKey(id)) return false;
        }
        return true;
    }

    /// <summary>The extra cuts along a box edge of half length <paramref name="half"/>: a cell is at most a metre, so affine texturing on the big floor stays small per cell, as the console's own floors were tiled.</summary>
    private static int Cells(float half) => Math.Max(0, (int)(2f * half) - 1);

    /// <summary>The body's own primitive, or null for a body with no shape. A capsule's lane is its radius and half-length along Y; a box's its half extents.</summary>
    private static Mesh? PrimitiveOf(Box3DSoaKind kind, float size0, float size1, float size2) => kind switch
    {
        Box3DSoaKind.Capsule => new CapsuleMesh { Radius = size0, Height = 2f * (size1 + size0), RadialSegments = 6, Rings = 1 },
        Box3DSoaKind.Box or Box3DSoaKind.StaticBox => new BoxMesh
        {
            Size = new Vector3(2f * size0, 2f * size1, 2f * size2),
            SubdivideWidth = Cells(size0), SubdivideHeight = Cells(size1), SubdivideDepth = Cells(size2),
        },
        Box3DSoaKind.Sphere => new SphereMesh { Radius = size0, Height = 2f * size0, RadialSegments = 6, Rings = 4 },
        _ => null,
    };
}
