using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using BadDay.Ymir;
using Godot;
using Lodur;

namespace BadDay.Client;

/// <summary>
/// Fella's drawn surface: one skinned mesh, MakeHuman's base body fitted to Lodur's plan by tools/FellaMesh (client/fella/fella_skin.glb), drawn on
/// the bones. The rest geometry (<see cref="SkinTemplate"/>) is parsed once and shared across all instances; each instance owns its deformed
/// vertex buffer, dynamic ArrayMesh, and per-part stable-id mapping (<see cref="SetPartStableIds"/>).
/// </summary>
public partial class FellaSkin : Node3D
{
    public const string ResourceName = "fella_skin.glb";

    private const int PositionBytes = 12; // three floats
    private const int NormalBytes = 8;    // octahedral normal and tangent, four 16-bit values each vertex; the tangent is never written
    private const int AttrBytes = 12;     // RGBA8 color (4 bytes) + float2 UV (8 bytes)

    private sealed class SkinTemplate
    {
        public required Vector3[] Rest;
        public required Vector3[] RestNormal;
        public required Vector2[] Uvs;
        public required int[] Indices;
        public required int[] PartA;
        public required int[] PartB;
        public required int[] OwnerPart;
        public required float[] WeightA;
        public required float[] WeightB;
        public required int[][] Rings;
        public required int[] Owned;
        public required Transform3D[] Creation;
        public required Transform3D[] InverseCreation;
    }

    private static SkinTemplate? _template;

    private SkinTemplate _t = null!;
    private Vector3[] _rest = Array.Empty<Vector3>();
    private Vector3[] _drawn = Array.Empty<Vector3>();
    private int[] _indices = Array.Empty<int>();
    private int[] _partA = Array.Empty<int>(), _partB = Array.Empty<int>(), _ownerPart = Array.Empty<int>();
    private float[] _weightA = Array.Empty<float>(), _weightB = Array.Empty<float>();
    private uint _severedMask;
    private int[][] _rings = Array.Empty<int[]>();
    private int[] _owned = Array.Empty<int>();
    private Transform3D[] _creation = Array.Empty<Transform3D>();
    private Transform3D[] _inverseCreation = Array.Empty<Transform3D>();
    private Transform3D[] _skin = Array.Empty<Transform3D>();
    private ulong[] _partStableIds;
    private byte[] _data = Array.Empty<byte>();
    private byte[] _attrData = Array.Empty<byte>();
    private float[] _stain = Array.Empty<float>();
    private ulong _lastStainToken;
    private int _lastStainVersion = -1;
    private ArrayMesh _mesh = null!;
    private Rid _rid;
    private Aabb? _bounds;

    public FellaSkin()
    {
        int count = SeatedPuppet.Plan.Parts.Count;
        _partStableIds = new ulong[count];
        for (int p = 0; p < count; p++)
            _partStableIds[p] = SeatedPuppet.FirstStableId + (ulong)p;
    }

    /// <summary>The surfaces made for this skin instance's life: 1.</summary>
    public int MeshBuilds { get; private set; }

    /// <summary>Vertices drawn, joint-ring copies counted once each.</summary>
    public int VertexCount => _rest.Length;

    /// <summary>The world bounds as of the last pose, or null before the first pose.</summary>
    public Aabb? Bounds => _bounds;

    /// <summary>The world centre of the drawn bounds as of the last pose, or null before the first: where the camera orbits.</summary>
    public Vector3? Centre => _bounds is { } b ? b.Position + b.Size / 2 : null;

    /// <summary>Assigns the Ymir stable IDs for each part in <see cref="SeatedPuppet.Plan"/> order.</summary>
    public void SetPartStableIds(ReadOnlySpan<ulong> partStableIds)
    {
        if (partStableIds.Length != _partStableIds.Length)
            throw new ArgumentException($"Expected {_partStableIds.Length} part stable IDs, got {partStableIds.Length}.", nameof(partStableIds));
        partStableIds.CopyTo(_partStableIds);
    }

    /// <summary>How many vertices part <paramref name="part"/> owns (the copies of joint-ring vertices count for the part each is emitted for).</summary>
    public int OwnedVertices(int part) => _owned[part];

    /// <summary>Number of vertices whose live weights reference a bone outside their owner's unsevered connected component.</summary>
    public int BridgedVertexCount()
    {
        if (_t is null) return 0;
        Span<int> comp = stackalloc int[SeatedPuppet.Plan.Parts.Count];
        ComputeConnectedComponents(_severedMask, comp);
        int bridged = 0;
        for (int i = 0; i < _partA.Length; i++)
        {
            int ownerComp = comp[_ownerPart[i]];
            if (comp[_partA[i]] != ownerComp || (_weightB[i] > 0f && comp[_partB[i]] != ownerComp))
                bridged++;
        }
        return bridged;
    }

    /// <summary>Longest triangle edge length in metres across all drawn triangles as of the last pose.</summary>
    public float MaxTriangleEdgeLength()
    {
        float worst = 0f;
        for (int k = 0; k < _indices.Length; k += 3)
        {
            Vector3 p0 = _drawn[_indices[k]];
            Vector3 p1 = _drawn[_indices[k + 1]];
            Vector3 p2 = _drawn[_indices[k + 2]];
            worst = Math.Max(worst, p0.DistanceTo(p1));
            worst = Math.Max(worst, p1.DistanceTo(p2));
            worst = Math.Max(worst, p2.DistanceTo(p0));
        }
        return worst;
    }

    /// <summary>The largest distance between the drawn copies of any joint-ring vertex, in metres, as of the last pose: 0 while the parts are joined.</summary>
    public float RingGap()
    {
        float worst = 0f;
        foreach (var ring in _rings)
            for (int i = 0; i < ring.Length; i++)
                for (int j = i + 1; j < ring.Length; j++)
                    worst = Math.Max(worst, _drawn[ring[i]].DistanceTo(_drawn[ring[j]]));
        return worst;
    }

    /// <summary>
    /// How far the rest pose is from left-right symmetric, in metres: the largest distance from any rest vertex mirrored across x = 0 to the nearest rest vertex.
    /// The plan is symmetric about x = 0, so a lopsided build shows here whatever the pose.
    /// </summary>
    public float MirrorGap()
    {
        float worst = 0f;
        foreach (var v in _rest)
        {
            float nearest = float.MaxValue;
            var mirrored = new Vector3(-v.X, v.Y, v.Z);
            foreach (var u in _rest) nearest = Math.Min(nearest, mirrored.DistanceTo(u));
            worst = Math.Max(worst, nearest);
        }
        return worst;
    }

    private static SkinTemplate LoadTemplate()
    {
        if (_template is not null) return _template;

        var plan = SeatedPuppet.Plan;
        var state = new GltfState();
        byte[] bytes;
        using (var stream = typeof(FellaSkin).Assembly.GetManifestResourceStream(ResourceName))
        {
            if (stream is null)
                throw new InvalidOperationException($"Embedded resource '{ResourceName}' not found.");
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            bytes = ms.ToArray();
        }
        if (bytes.Length == 0 || new GltfDocument().AppendFromBuffer(bytes, "", state) != Error.Ok) throw new InvalidOperationException($"{ResourceName} cannot be read as glTF");
        var skin = state.GetSkins()[0];
        var nodes = state.GetNodes();
        var joints = skin.Joints;
        if (joints.Length != plan.Parts.Count) throw new InvalidOperationException($"{ResourceName} has {joints.Length} joints for the plan's {plan.Parts.Count} parts");
        var partOfJoint = new int[joints.Length];
        var seen = new HashSet<int>();
        for (int j = 0; j < joints.Length; j++)
        {
            var name = nodes[joints[j]].ResourceName; // "Label" for a Center part, else "Label.Left" or "Label.Right"
            var dot = name.IndexOf('.');
            var side = dot < 0 ? Lodur.Side.Center : Enum.Parse<Lodur.Side>(name[(dot + 1)..]);
            partOfJoint[j] = plan.PartIndex(dot < 0 ? name : name[..dot], side); // throws for a name the plan has no part for
            if (!seen.Add(partOfJoint[j])) throw new InvalidOperationException($"{ResourceName} names part {name} twice");
        }

        var surfaces = state.GetMeshes()[0].Mesh;
        if (surfaces.GetSurfaceCount() != plan.Parts.Count) throw new InvalidOperationException($"{ResourceName} has {surfaces.GetSurfaceCount()} primitives for the plan's {plan.Parts.Count} parts");
        var positions = new List<Vector3>(); var normals = new List<Vector3>(); var uvs = new List<Vector2>(); var indices = new List<int>();
        var partA = new List<int>(); var partB = new List<int>(); var ownerPart = new List<int>();
        var weightA = new List<float>(); var weightB = new List<float>();
        var ownedCounts = new int[plan.Parts.Count];
        for (int s = 0; s < surfaces.GetSurfaceCount(); s++) // the build emits one primitive per part, in the plan's order
        {
            var arrays = surfaces.GetSurfaceArrays(s);
            var v = arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array();
            var n = arrays[(int)Mesh.ArrayType.Normal].AsVector3Array();
            var uv = arrays[(int)Mesh.ArrayType.TexUV].AsVector2Array();
            var bones = arrays[(int)Mesh.ArrayType.Bones].AsInt32Array();
            var weights = arrays[(int)Mesh.ArrayType.Weights].AsFloat32Array();
            var first = positions.Count;
            bool owned = false;
            for (int i = 0; i < v.Length; i++)
            {
                int a = partOfJoint[bones[4 * i]], b = partOfJoint[bones[4 * i + 1]];
                float wa = weights[4 * i], wb = weights[4 * i + 1];
                if (wb == 0f) b = a;
                owned |= a == s || b == s;
                positions.Add(v[i]); normals.Add(n[i]); uvs.Add(uv[i]);
                partA.Add(a); partB.Add(b); ownerPart.Add(s); weightA.Add(wa); weightB.Add(wb);
            }
            if (!owned) throw new InvalidOperationException($"{ResourceName}: primitive {s} has no vertex weighted to its part");
            foreach (var index in arrays[(int)Mesh.ArrayType.Index].AsInt32Array()) indices.Add(first + index);
            ownedCounts[s] = v.Length;
        }
        var rest = positions.ToArray();

        var byPosition = new Dictionary<Vector3, List<int>>(); // the copies of one ring vertex have the same rest position
        for (int i = 0; i < rest.Length; i++)
        {
            if (!byPosition.TryGetValue(rest[i], out var list)) byPosition[rest[i]] = list = new List<int>();
            list.Add(i);
        }
        var rings = new List<int[]>();
        foreach (var list in byPosition.Values) if (list.Count > 1) rings.Add(list.ToArray());

        var creation = new Transform3D[plan.Parts.Count];
        var inverseCreation = new Transform3D[plan.Parts.Count];
        for (int p = 0; p < plan.Parts.Count; p++)
        {
            var def = plan.Parts[p];
            var frame = new Transform3D(new Basis(new Quaternion(def.Rotation.X, def.Rotation.Y, def.Rotation.Z, def.Rotation.W)), new Vector3(def.Position.X, def.Position.Y, def.Position.Z));
            creation[p] = frame;
            inverseCreation[p] = frame.AffineInverse();
        }

        _template = new SkinTemplate
        {
            Rest = rest,
            RestNormal = normals.ToArray(),
            Uvs = uvs.ToArray(),
            Indices = indices.ToArray(),
            PartA = partA.ToArray(),
            PartB = partB.ToArray(),
            OwnerPart = ownerPart.ToArray(),
            WeightA = weightA.ToArray(),
            WeightB = weightB.ToArray(),
            Rings = rings.ToArray(),
            Owned = ownedCounts,
            Creation = creation,
            InverseCreation = inverseCreation,
        };
        return _template;
    }

    public override void _Ready()
    {
        _t = LoadTemplate();
        _rest = _t.Rest;
        _drawn = (Vector3[])_rest.Clone();
        _indices = _t.Indices;
        _partA = _t.PartA;
        _partB = _t.PartB;
        _ownerPart = _t.OwnerPart;
        _weightA = _t.WeightA;
        _weightB = _t.WeightB;
        if (_severedMask != 0u) ApplySeveredMask();
        _rings = _t.Rings;
        _owned = _t.Owned;
        _creation = _t.Creation;
        _inverseCreation = _t.InverseCreation;
        _stain = new float[_rest.Length];
        _skin = new Transform3D[_inverseCreation.Length];
        for (int p = 0; p < _skin.Length; p++) _skin[p] = Transform3D.Identity;

        int drawCount = _indices.Length;
        var flatVerts = new Vector3[drawCount];
        var flatNormals = new Vector3[drawCount];
        var flatUvs = new Vector2[drawCount];
        var flatColors = new Color[drawCount];
        Array.Fill(flatColors, Colors.White);
        for (int k = 0; k < drawCount; k += 3)
        {
            int i0 = _indices[k], i1 = _indices[k + 1], i2 = _indices[k + 2];
            Vector3 p0 = _rest[i0], p1 = _rest[i1], p2 = _rest[i2];
            Vector3 fn = FaceNormal(p0, p1, p2);
            flatVerts[k] = p0; flatVerts[k + 1] = p1; flatVerts[k + 2] = p2;
            flatNormals[k] = fn; flatNormals[k + 1] = fn; flatNormals[k + 2] = fn;
            flatUvs[k] = _t.Uvs[i0]; flatUvs[k + 1] = _t.Uvs[i1]; flatUvs[k + 2] = _t.Uvs[i2];
        }

        var surface = new Godot.Collections.Array();
        surface.Resize((int)Mesh.ArrayType.Max);
        surface[(int)Mesh.ArrayType.Vertex] = flatVerts;
        surface[(int)Mesh.ArrayType.Normal] = flatNormals;
        surface[(int)Mesh.ArrayType.TexUV] = flatUvs;
        surface[(int)Mesh.ArrayType.Color] = flatColors;
        _mesh = new ArrayMesh();
        _mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, surface, flags: Mesh.ArrayFormat.FlagUseDynamicUpdate);
        _rid = _mesh.GetRid();
        var surfaceDict = RenderingServer.MeshGetSurface(_rid, 0);
        _data = surfaceDict["vertex_data"].AsByteArray(); // positions, then normals and tangents: the layout this class rewrites in place
        if (_data.Length != drawCount * (PositionBytes + NormalBytes)) throw new InvalidOperationException($"the dynamic surface holds {_data.Length} vertex bytes, not {drawCount * (PositionBytes + NormalBytes)}");
        var format = (RenderingServer.ArrayFormat)surfaceDict["format"].AsUInt64();
        int attrStride = (int)RenderingServer.MeshSurfaceGetFormatAttributeStride(format, drawCount);
        int colorOffset = (int)RenderingServer.MeshSurfaceGetFormatOffset(format, drawCount, (int)RenderingServer.ArrayType.Color);
        _attrData = surfaceDict["attribute_data"].AsByteArray();
        if (attrStride != AttrBytes || colorOffset != 0 || _attrData.Length != drawCount * AttrBytes)
            throw new InvalidOperationException($"unexpected dynamic attribute layout: stride={attrStride} (expected {AttrBytes}), colorOffset={colorOffset}, bytes={_attrData.Length} (expected {drawCount * AttrBytes})");
        _lastStainToken = 0;
        _lastStainVersion = 0;
        AddChild(new MeshInstance3D { Name = "Mesh", Mesh = _mesh, MaterialOverride = Look.Ps1(Look.SkinTexture, Colors.White) });
        MeshBuilds = 1;
        PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off; // the vertices are already placed from interpolated poses
    }

    public override void _Process(double delta) => Deform();

    /// <summary>Splits skinning rings across any severed joints in <paramref name="mask"/>, or restores intact shared template weights when 0.</summary>
    public void SetSeveredJointMask(uint mask)
    {
        if (_severedMask == mask) return;
        _severedMask = mask;
        if (_t is null) return;
        ApplySeveredMask();
    }

    private void ApplySeveredMask()
    {
        _lastStainVersion = -1;
        if (_severedMask == 0u)
        {
            _partA = _t.PartA;
            _partB = _t.PartB;
            _weightA = _t.WeightA;
            _weightB = _t.WeightB;
            return;
        }

        _partA = (int[])_t.PartA.Clone();
        _partB = (int[])_t.PartB.Clone();
        _weightA = (float[])_t.WeightA.Clone();
        _weightB = (float[])_t.WeightB.Clone();

        Span<int> comp = stackalloc int[SeatedPuppet.Plan.Parts.Count];
        ComputeConnectedComponents(_severedMask, comp);
        for (int i = 0; i < _partA.Length; i++)
        {
            int owner = _ownerPart[i];
            int ownerComp = comp[owner];
            if (comp[_partA[i]] != ownerComp || (_weightB[i] > 0f && comp[_partB[i]] != ownerComp))
            {
                _partA[i] = owner;
                _partB[i] = owner;
                _weightA[i] = 1f;
                _weightB[i] = 0f;
            }
        }
    }

    private static void ComputeConnectedComponents(uint severedMask, Span<int> comp)
    {
        var joints = SeatedPuppet.Plan.Joints;
        int partCount = comp.Length;
        Span<int> parentJoint = stackalloc int[partCount];
        parentJoint.Fill(-1);
        int jointCount = Math.Min(joints.Count, 32);
        for (int j = 0; j < jointCount; j++)
            parentJoint[joints[j].Child] = j;

        for (int p = 0; p < partCount; p++)
        {
            int cur = p;
            while (true)
            {
                int pj = parentJoint[cur];
                if (pj < 0 || (severedMask & (1u << pj)) != 0u) break;
                cur = joints[pj].Parent;
            }
            comp[p] = cur;
        }
    }

    /// <summary>Redraws every vertex from the carriers' interpolated poses: p = sum of w (pose * creation frame inverse) p_rest, normals by the same rotation.</summary>
    public void Deform()
    {
        if (_t is null) return;
        var bodies = GetParent<BodyRenderer>();
        bool anyPose = false;
        for (int p = 0; p < _skin.Length; p++)
        {
            var maybePose = bodies.InterpolatedPoseOf(_partStableIds[p]);
            if (maybePose.HasValue) anyPose = true;
            if (maybePose is { } pose) _skin[p] = pose * _inverseCreation[p];
        }
        var low = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
        var high = new Vector3(float.MinValue, float.MinValue, float.MinValue);
        for (int i = 0; i < _rest.Length; i++)
        {
            var ma = _skin[_partA[i]];
            var p = ma * _rest[i];
            if (_weightB[i] > 0f)
            {
                var mb = _skin[_partB[i]];
                p = p * _weightA[i] + mb * _rest[i] * _weightB[i];
            }
            _drawn[i] = p;
            low = new Vector3(Math.Min(low.X, p.X), Math.Min(low.Y, p.Y), Math.Min(low.Z, p.Z));
            high = new Vector3(Math.Max(high.X, p.X), Math.Max(high.Y, p.Y), Math.Max(high.Z, p.Z));
        }

        int drawCount = _indices.Length;
        int normalBase = drawCount * PositionBytes;
        Span<byte> packedNormal = stackalloc byte[4];
        for (int k = 0; k < drawCount; k += 3)
        {
            Vector3 p0 = _drawn[_indices[k]];
            Vector3 p1 = _drawn[_indices[k + 1]];
            Vector3 p2 = _drawn[_indices[k + 2]];
            WritePos(_data.AsSpan(k * PositionBytes), p0);
            WritePos(_data.AsSpan((k + 1) * PositionBytes), p1);
            WritePos(_data.AsSpan((k + 2) * PositionBytes), p2);
            Octahedral(FaceNormal(p0, p1, p2), packedNormal);
            packedNormal.CopyTo(_data.AsSpan(normalBase + k * NormalBytes));
            packedNormal.CopyTo(_data.AsSpan(normalBase + (k + 1) * NormalBytes));
            packedNormal.CopyTo(_data.AsSpan(normalBase + (k + 2) * NormalBytes));
        }
        RenderingServer.MeshSurfaceUpdateVertexRegion(_rid, 0, 0, _data);
        if (anyPose)
        {
            _bounds = new Aabb(low, high - low);
            _mesh.CustomAabb = _bounds.Value;
        }
    }

    /// <summary>Updates per-vertex RGBA8 stain alpha from <paramref name="marks"/> when (token, version) or severed components change.</summary>
    public void SyncStains(ulong token, int version, ReadOnlySpan<BloodStainMark> marks)
    {
        if (_t is null) return;
        if (token == _lastStainToken && version == _lastStainVersion) return;
        _lastStainToken = token;
        _lastStainVersion = version;

        Array.Clear(_stain);
        if (!marks.IsEmpty)
        {
            Span<int> comp = stackalloc int[SeatedPuppet.Plan.Parts.Count];
            ComputeConnectedComponents(_severedMask, comp);
            for (int m = 0; m < marks.Length; m++)
            {
                var mark = marks[m];
                if ((uint)mark.Part >= (uint)_creation.Length || mark.Radius <= 0f || mark.Amount <= 0f) continue;
                Vector3 center = _creation[mark.Part] * new Vector3(mark.Px, mark.Py, mark.Pz);
                int markComp = comp[mark.Part];
                float r2 = mark.Radius * mark.Radius;
                bool anyHit = false;
                int nearestOwned = -1;
                float nearestOwnedDist2 = float.MaxValue;
                for (int i = 0; i < _rest.Length; i++)
                {
                    if (comp[_ownerPart[i]] != markComp) continue;
                    float d2 = _rest[i].DistanceSquaredTo(center);
                    if (_ownerPart[i] == mark.Part && d2 < nearestOwnedDist2)
                    {
                        nearestOwnedDist2 = d2;
                        nearestOwned = i;
                    }
                    if (d2 <= r2)
                    {
                        float falloff = 1f - MathF.Sqrt(d2) / mark.Radius;
                        float s = Math.Clamp(mark.Amount * falloff, 0f, 1f);
                        if (s > _stain[i]) _stain[i] = s;
                        anyHit = true;
                    }
                }
                if (!anyHit && nearestOwned >= 0)
                {
                    float s = Math.Clamp(mark.Amount, 0f, 1f);
                    if (s > _stain[nearestOwned]) _stain[nearestOwned] = s;
                }
            }
        }
        UploadStainAttributes();
    }

    /// <summary>Clears all vertex blood stains on this skin instance.</summary>
    public void ClearStains()
    {
        if (_t is null) return;
        if (_lastStainToken == 0 && _lastStainVersion == 0) return;
        _lastStainToken = 0;
        _lastStainVersion = 0;
        Array.Clear(_stain);
        UploadStainAttributes();
    }

    public float MaxStain()
    {
        float max = 0f;
        for (int i = 0; i < _stain.Length; i++)
            if (_stain[i] > max) max = _stain[i];
        return max;
    }

    public int StainedVertexCount(float threshold = 0.05f)
    {
        int count = 0;
        for (int i = 0; i < _stain.Length; i++)
            if (_stain[i] >= threshold) count++;
        return count;
    }

    private void UploadStainAttributes()
    {
        int drawCount = _indices.Length;
        for (int k = 0; k < drawCount; k++)
        {
            float stain = _stain[_indices[k]];
            byte a = (byte)(255 - (int)MathF.Round(Math.Clamp(stain, 0f, 1f) * 255f));
            int off = k * AttrBytes;
            _attrData[off] = 255;
            _attrData[off + 1] = 255;
            _attrData[off + 2] = 255;
            _attrData[off + 3] = a;
        }
        RenderingServer.MeshSurfaceUpdateAttributeRegion(_rid, 0, 0, _attrData);
    }

    /// <summary>
    /// Raycasts against the deformed world-space skin triangles, returning the closest hit strictly nearer than <paramref name="maxDist"/>.
    /// Zero-alloc; uses AABB coarse rejection and Möller–Trumbore intersection.
    /// </summary>
    public bool TryRaycast(Vector3 origin, Vector3 dir, float maxDist, out int ownerPart, out Vector3 point, out Vector3 normal, out float distance)
    {
        ownerPart = -1;
        point = default;
        normal = default;
        distance = 0f;

        if (_t is null || _bounds is not { } bounds || _indices.Length == 0 || maxDist <= 0f)
            return false;
        if (!bounds.HasPoint(origin) && !bounds.IntersectsSegment(origin, origin + dir * maxDist))
            return false;

        const float eps = 1e-7f;
        float bestT = maxDist;
        int bestK = -1;
        Vector3 bestNormal = default;

        for (int k = 0; k + 2 < _indices.Length; k += 3)
        {
            Vector3 p0 = _drawn[_indices[k]];
            Vector3 p1 = _drawn[_indices[k + 1]];
            Vector3 p2 = _drawn[_indices[k + 2]];

            Vector3 e1 = p1 - p0;
            Vector3 e2 = p2 - p0;
            Vector3 pvec = dir.Cross(e2);
            float det = e1.Dot(pvec);
            if (MathF.Abs(det) < eps) continue;

            float invDet = 1f / det;
            Vector3 tvec = origin - p0;
            float u = tvec.Dot(pvec) * invDet;
            if (u < 0f || u > 1f) continue;

            Vector3 qvec = tvec.Cross(e1);
            float v = dir.Dot(qvec) * invDet;
            if (v < 0f || u + v > 1f) continue;

            float t = e2.Dot(qvec) * invDet;
            if (t >= 0f && t < bestT)
            {
                bestT = t;
                bestK = k;
                bestNormal = FaceNormal(p0, p1, p2);
            }
        }

        if (bestK < 0) return false;

        ownerPart = _ownerPart[_indices[bestK]];
        point = origin + dir * bestT;
        if (bestNormal.Dot(dir) > 0f) bestNormal = -bestNormal;
        normal = bestNormal;
        distance = bestT;
        return true;
    }

    private static Vector3 FaceNormal(Vector3 p0, Vector3 p1, Vector3 p2)
    {
        var n = (p2 - p0).Cross(p1 - p0);
        float lenSq = n.LengthSquared();
        return lenSq > 1e-12f ? n / MathF.Sqrt(lenSq) : Vector3.Up;
    }

    private static void WritePos(Span<byte> at, Vector3 p)
    {
        BinaryPrimitives.WriteSingleLittleEndian(at, p.X);
        BinaryPrimitives.WriteSingleLittleEndian(at[4..], p.Y);
        BinaryPrimitives.WriteSingleLittleEndian(at[8..], p.Z);
    }

    /// <summary>The median time of <paramref name="frames"/> deforms, in microseconds: the cost line the smoke prints.</summary>
    public double MedianDeformMicroseconds(int frames)
    {
        var ticks = new long[frames];
        for (int f = 0; f < frames; f++)
        {
            long start = Stopwatch.GetTimestamp();
            Deform();
            ticks[f] = Stopwatch.GetTimestamp() - start;
        }
        Array.Sort(ticks);
        return ticks[frames / 2] * 1e6 / Stopwatch.Frequency;
    }

    /// <summary>Godot's surface normal encoding: the octahedral map of the unit normal, two 16-bit values.</summary>
    private static void Octahedral(Vector3 normal, Span<byte> into)
    {
        normal /= Math.Abs(normal.X) + Math.Abs(normal.Y) + Math.Abs(normal.Z);
        float x = normal.X, y = normal.Y;
        if (normal.Z < 0f)
        {
            x = (1f - Math.Abs(normal.Y)) * (normal.X >= 0f ? 1f : -1f);
            y = (1f - Math.Abs(normal.X)) * (normal.Y >= 0f ? 1f : -1f);
        }
        BinaryPrimitives.WriteUInt16LittleEndian(into, (ushort)Math.Clamp((x * 0.5f + 0.5f) * 65535f, 0f, 65535f));
        BinaryPrimitives.WriteUInt16LittleEndian(into[2..], (ushort)Math.Clamp((y * 0.5f + 0.5f) * 65535f, 0f, 65535f));
    }
}
