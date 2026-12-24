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

    private sealed class CapTemplate
    {
        public required int JointIndex;
        public required int OwnerPart;
        public required bool HasFat;
        public required ArrayMesh Mesh;
        public required Vector3[] Vertices;
        public required Vector3 PlaneNormal;
    }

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
        public required CapTemplate[] Caps;
        public required ShaderMaterial CapMaterialFat;
        public required ShaderMaterial CapMaterialNoFat;
    }

    private static SkinTemplate? _template;

    private SkinTemplate _t = null!;
    private Vector3[] _rest = Array.Empty<Vector3>();
    private Vector3[] _drawn = Array.Empty<Vector3>();
    private int[] _indices = Array.Empty<int>();
    private int[] _partA = Array.Empty<int>(), _partB = Array.Empty<int>(), _ownerPart = Array.Empty<int>();
    private float[] _weightA = Array.Empty<float>(), _weightB = Array.Empty<float>();
    private uint _severedMask;
    private MeshInstance3D?[] _capNodes = Array.Empty<MeshInstance3D?>();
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

    /// <summary>Number of currently visible stump-cap MeshInstance3D nodes on this skin instance.</summary>
    public int VisibleStumpCapCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _capNodes.Length; i++)
                if (_capNodes[i] is { Visible: true }) count++;
            return count;
        }
    }

    /// <summary>True when the stump cap for (<paramref name="jointIndex"/>, <paramref name="childSide"/>) is currently instantiated and visible.</summary>
    public bool IsStumpCapVisible(int jointIndex, bool childSide)
    {
        int idx = 2 * jointIndex + (childSide ? 1 : 0);
        return (uint)idx < (uint)_capNodes.Length && _capNodes[idx] is { Visible: true };
    }

    /// <summary>Current local Transform of the visible stump cap for (<paramref name="jointIndex"/>, <paramref name="childSide"/>), or null if hidden/uncreated.</summary>
    public Transform3D? StumpCapTransform(int jointIndex, bool childSide)
    {
        int idx = 2 * jointIndex + (childSide ? 1 : 0);
        return (uint)idx < (uint)_capNodes.Length && _capNodes[idx] is { Visible: true } node ? node.Transform : null;
    }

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

        var physPlan = PhysiologyPlans.Humanoid();
        int[] stackOf = physPlan.Resolve(plan);
        var partHasFat = new bool[plan.Parts.Count];
        for (int p = 0; p < plan.Parts.Count; p++)
        {
            foreach (var tissue in physPlan.Parts[stackOf[p]].Tissues)
            {
                if (string.Equals(tissue.Label, "Fat", StringComparison.Ordinal))
                {
                    partHasFat[p] = true;
                    break;
                }
            }
        }

        var caps = BuildCapTemplates(plan, rest, indices.ToArray(), ownerPart.ToArray(), byPosition, creation, partHasFat);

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
            Caps = caps,
            CapMaterialFat = Look.Ps1(Look.StumpTexture, Colors.White),
            CapMaterialNoFat = Look.Ps1(Look.StumpExtremityTexture, Colors.White),
        };
        return _template;
    }

    private static CapTemplate[] BuildCapTemplates(
        BodyPlan plan,
        Vector3[] rest,
        int[] indices,
        int[] ownerPart,
        Dictionary<Vector3, List<int>> byPosition,
        Transform3D[] creation,
        bool[] partHasFat)
    {
        var halfEdges = new HashSet<(int Part, Vector3 A, Vector3 B)>();
        for (int k = 0; k + 2 < indices.Length; k += 3)
        {
            int i0 = indices[k], i1 = indices[k + 1], i2 = indices[k + 2];
            int part = ownerPart[i0];
            if (ownerPart[i1] != part || ownerPart[i2] != part)
                throw new InvalidOperationException($"{ResourceName}: triangle {k / 3} spans multiple owner parts");
            Vector3 p0 = rest[i0], p1 = rest[i1], p2 = rest[i2];
            if (!halfEdges.Add((part, p0, p1)) || !halfEdges.Add((part, p1, p2)) || !halfEdges.Add((part, p2, p0)))
                throw new InvalidOperationException($"{ResourceName}: non-manifold duplicate half-edge in part {part}");
        }

        var boundaryByPair = new Dictionary<(int Owner, int Other), List<(Vector3 A, Vector3 B)>>();
        int totalBoundaryEdges = 0;
        foreach (var (part, a, b) in halfEdges)
        {
            if (halfEdges.Contains((part, b, a))) continue;
            totalBoundaryEdges++;

            int sharedOther = -1;
            var listA = byPosition[a];
            var listB = byPosition[b];
            for (int ia = 0; ia < listA.Count; ia++)
            {
                int oa = ownerPart[listA[ia]];
                if (oa == part) continue;
                for (int ib = 0; ib < listB.Count; ib++)
                {
                    if (ownerPart[listB[ib]] != oa) continue;
                    if (sharedOther >= 0 && sharedOther != oa)
                        throw new InvalidOperationException($"{ResourceName}: boundary edge in part {part} touches multiple parts ({sharedOther}, {oa})");
                    sharedOther = oa;
                }
            }
            if (sharedOther < 0)
                throw new InvalidOperationException($"{ResourceName}: unclosed boundary edge in part {part} has no paired neighbor part");

            var key = (part, sharedOther);
            if (!boundaryByPair.TryGetValue(key, out var list))
                boundaryByPair[key] = list = new List<(Vector3 A, Vector3 B)>();
            list.Add((a, b));
        }

        int jointCount = plan.Joints.Count;
        var caps = new CapTemplate[2 * jointCount];
        int assignedEdges = 0;
        for (int j = 0; j < jointCount; j++)
        {
            var jd = plan.Joints[j];
            for (int side = 0; side < 2; side++)
            {
                int owner = side == 0 ? jd.Parent : jd.Child;
                int other = side == 0 ? jd.Child : jd.Parent;
                if (!boundaryByPair.TryGetValue((owner, other), out var edges) || edges.Count < 3)
                    throw new InvalidOperationException($"{ResourceName}: missing or degenerate boundary loop for joint {j} ({jd.Label}.{jd.Side}) owner={owner} other={other}");
                assignedEdges += edges.Count;
                caps[2 * j + side] = BuildCapForLoop(j, owner, other, partHasFat[owner], edges, creation);
            }
        }
        if (assignedEdges != totalBoundaryEdges)
            throw new InvalidOperationException($"{ResourceName}: {totalBoundaryEdges - assignedEdges} boundary edges did not map to any plan joint");
        return caps;
    }

    private static CapTemplate BuildCapForLoop(
        int jointIndex,
        int ownerPart,
        int otherPart,
        bool hasFat,
        List<(Vector3 A, Vector3 B)> edges,
        Transform3D[] creation)
    {
        int n = edges.Count;
        var next = new Dictionary<Vector3, Vector3>(n);
        var inDeg = new Dictionary<Vector3, int>(n);
        for (int i = 0; i < n; i++)
        {
            var (a, b) = edges[i];
            if (!next.TryAdd(a, b))
                throw new InvalidOperationException($"{ResourceName}: branching vertex in boundary loop joint={jointIndex} owner={ownerPart}");
            inDeg[b] = inDeg.GetValueOrDefault(b) + 1;
        }
        if (inDeg.Count != n)
            throw new InvalidOperationException($"{ResourceName}: non-manifold vertex count in boundary loop joint={jointIndex} owner={ownerPart}");
        foreach (int deg in inDeg.Values)
            if (deg != 1)
                throw new InvalidOperationException($"{ResourceName}: in-degree != 1 in boundary loop joint={jointIndex} owner={ownerPart}");

        var loop = new Vector3[n];
        Vector3 cur = edges[0].A;
        Vector3 centroid = Vector3.Zero;
        for (int i = 0; i < n; i++)
        {
            loop[i] = cur;
            centroid += cur;
            cur = next[cur];
        }
        if (cur != loop[0])
            throw new InvalidOperationException($"{ResourceName}: boundary loop has multiple components for joint={jointIndex} owner={ownerPart}");
        centroid /= n;

        Vector3 newell = Vector3.Zero;
        for (int i = 0; i < n; i++)
        {
            Vector3 a = loop[i];
            Vector3 b = loop[(i + 1) % n];
            newell.X += (a.Y - b.Y) * (a.Z + b.Z);
            newell.Y += (a.Z - b.Z) * (a.X + b.X);
            newell.Z += (a.X - b.X) * (a.Y + b.Y);
        }
        float newellLen = newell.Length();
        if (newellLen <= 1e-8f)
            throw new InvalidOperationException($"{ResourceName}: degenerate Newell normal for joint={jointIndex} owner={ownerPart}");
        Vector3 planeNormal = newell / newellLen;
        Vector3 expectedAxis = creation[otherPart].Origin - creation[ownerPart].Origin;
        if (planeNormal.Dot(expectedAxis) <= 0f)
            throw new InvalidOperationException($"{ResourceName}: Newell normal points opposite to creation[other]-creation[owner] for joint={jointIndex} owner={ownerPart}");

        static float MinEdgeSignedMargin(Vector3[] ring, Vector3 cand, Vector3 nrm)
        {
            float worst = float.MaxValue;
            for (int i = 0; i < ring.Length; i++)
            {
                Vector3 u = ring[i];
                Vector3 v = ring[(i + 1) % ring.Length];
                float edgeLen = (u - v).Length();
                float signedDist = edgeLen > 1e-8f ? (cand - v).Cross(u - v).Dot(nrm) / edgeLen : 0f;
                if (signedDist < worst) worst = signedDist;
            }
            return worst;
        }

        Vector3 center = centroid;
        float centroidMargin = MinEdgeSignedMargin(loop, centroid, planeNormal);
        if (centroidMargin <= 0f)
        {
            Vector3 refAxis = MathF.Abs(planeNormal.Y) < 0.9f ? Vector3.Up : Vector3.Right;
            Vector3 tangent = refAxis.Cross(planeNormal).Normalized();
            Vector3 bitangent = planeNormal.Cross(tangent).Normalized();
            float minU = float.MaxValue, maxU = float.MinValue;
            float minV = float.MaxValue, maxV = float.MinValue;
            for (int i = 0; i < n; i++)
            {
                float pu = loop[i].Dot(tangent);
                float pv = loop[i].Dot(bitangent);
                if (pu < minU) minU = pu;
                if (pu > maxU) maxU = pu;
                if (pv < minV) minV = pv;
                if (pv > maxV) maxV = pv;
            }
            float centN = centroid.Dot(planeNormal);
            float bestMargin = centroidMargin;
            for (int ix = 0; ix <= 32; ix++)
            {
                float cu = Mathf.Lerp(minU, maxU, ix / 32f);
                for (int iy = 0; iy <= 32; iy++)
                {
                    float cv = Mathf.Lerp(minV, maxV, iy / 32f);
                    Vector3 cand = cu * tangent + cv * bitangent + centN * planeNormal;
                    float margin = MinEdgeSignedMargin(loop, cand, planeNormal);
                    if (margin > bestMargin)
                    {
                        bestMargin = margin;
                        center = cand;
                    }
                }
            }
        }

        const float uCenter = 0.5f / 32f;
        const float uRim = 31.5f / 32f;
        var verts = new List<Vector3>(n * 3);
        var norms = new List<Vector3>(n * 3);
        var capUvs = new List<Vector2>(n * 3);

        for (int i = 0; i < n; i++)
        {
            Vector3 u = loop[i];
            Vector3 v = loop[(i + 1) % n];
            float v0 = i / (float)n;
            float v1 = (i + 1) / (float)n;
            float vc = (i + 0.5f) / (float)n;
            float dot = (center - v).Cross(u - v).Dot(planeNormal);
            if (dot > 0f)
            {
                Vector3 fn = FaceNormal(v, u, center);
                verts.Add(v); verts.Add(u); verts.Add(center);
                norms.Add(fn); norms.Add(fn); norms.Add(fn);
                capUvs.Add(new Vector2(uRim, v1)); capUvs.Add(new Vector2(uRim, v0)); capUvs.Add(new Vector2(uCenter, vc));
            }
            else
            {
                verts.Add(v); verts.Add(u); verts.Add(center);
                norms.Add(planeNormal); norms.Add(planeNormal); norms.Add(planeNormal);
                capUvs.Add(new Vector2(uRim, v1)); capUvs.Add(new Vector2(uRim, v0)); capUvs.Add(new Vector2(uCenter, vc));

                verts.Add(u); verts.Add(v); verts.Add(center);
                norms.Add(planeNormal); norms.Add(planeNormal); norms.Add(planeNormal);
                capUvs.Add(new Vector2(uRim, v0)); capUvs.Add(new Vector2(uRim, v1)); capUvs.Add(new Vector2(uCenter, vc));
            }
        }

        var vertArr = verts.ToArray();
        var colors = new Color[vertArr.Length];
        Array.Fill(colors, Colors.White);

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = vertArr;
        arrays[(int)Mesh.ArrayType.Normal] = norms.ToArray();
        arrays[(int)Mesh.ArrayType.TexUV] = capUvs.ToArray();
        arrays[(int)Mesh.ArrayType.Color] = colors;
        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);

        return new CapTemplate
        {
            JointIndex = jointIndex,
            OwnerPart = ownerPart,
            HasFat = hasFat,
            Mesh = mesh,
            Vertices = vertArr,
            PlaneNormal = planeNormal,
        };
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
        _rings = _t.Rings;
        _owned = _t.Owned;
        _creation = _t.Creation;
        _inverseCreation = _t.InverseCreation;
        _stain = new float[_rest.Length];
        _skin = new Transform3D[_inverseCreation.Length];
        for (int p = 0; p < _skin.Length; p++) _skin[p] = Transform3D.Identity;
        _capNodes = new MeshInstance3D?[2 * SeatedPuppet.Plan.Joints.Count];
        if (_severedMask != 0u) ApplySeveredMask();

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
            for (int i = 0; i < _capNodes.Length; i++)
                if (_capNodes[i] is { } existing) existing.Visible = false;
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

        int jointCount = Math.Min(SeatedPuppet.Plan.Joints.Count, 32);
        for (int j = 0; j < jointCount; j++)
        {
            bool severed = (_severedMask & (1u << j)) != 0u;
            for (int side = 0; side < 2; side++)
            {
                int capIdx = 2 * j + side;
                if (severed)
                {
                    var cap = _t.Caps[capIdx];
                    var node = _capNodes[capIdx];
                    if (node is null)
                    {
                        node = new MeshInstance3D
                        {
                            Name = $"Cap_{capIdx}",
                            Mesh = cap.Mesh,
                            MaterialOverride = cap.HasFat ? _t.CapMaterialFat : _t.CapMaterialNoFat,
                            PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
                        };
                        AddChild(node);
                        _capNodes[capIdx] = node;
                    }
                    node.Transform = _skin[cap.OwnerPart];
                    node.Visible = true;
                }
                else if (_capNodes[capIdx] is { } existing)
                {
                    existing.Visible = false;
                }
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
        if (_severedMask != 0u)
        {
            int jointCount = Math.Min(SeatedPuppet.Plan.Joints.Count, 32);
            for (int j = 0; j < jointCount; j++)
            {
                if ((_severedMask & (1u << j)) == 0u) continue;
                for (int side = 0; side < 2; side++)
                {
                    int capIdx = 2 * j + side;
                    if (_capNodes[capIdx] is { } node)
                        node.Transform = _skin[_t.Caps[capIdx].OwnerPart];
                }
            }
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
        int bestCapOwnerPart = -1;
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

        if (_severedMask != 0u)
        {
            int jointCount = Math.Min(SeatedPuppet.Plan.Joints.Count, 32);
            for (int j = 0; j < jointCount; j++)
            {
                if ((_severedMask & (1u << j)) == 0u) continue;
                for (int side = 0; side < 2; side++)
                {
                    var cap = _t.Caps[2 * j + side];
                    var skin = _skin[cap.OwnerPart];
                    var inv = skin.AffineInverse();
                    Vector3 localOrigin = inv * origin;
                    Vector3 localDir = inv.Basis * dir;
                    var verts = cap.Vertices;
                    for (int k = 0; k + 2 < verts.Length; k += 3)
                    {
                        Vector3 p0 = verts[k];
                        Vector3 p1 = verts[k + 1];
                        Vector3 p2 = verts[k + 2];

                        Vector3 e1 = p1 - p0;
                        Vector3 e2 = p2 - p0;
                        Vector3 pvec = localDir.Cross(e2);
                        float det = e1.Dot(pvec);
                        if (MathF.Abs(det) < eps) continue;

                        float invDet = 1f / det;
                        Vector3 tvec = localOrigin - p0;
                        float u = tvec.Dot(pvec) * invDet;
                        if (u < 0f || u > 1f) continue;

                        Vector3 qvec = tvec.Cross(e1);
                        float v = localDir.Dot(qvec) * invDet;
                        if (v < 0f || u + v > 1f) continue;

                        float t = e2.Dot(qvec) * invDet;
                        if (t >= 0f && t < bestT)
                        {
                            bestT = t;
                            bestCapOwnerPart = cap.OwnerPart;
                            bestNormal = skin.Basis * FaceNormal(p0, p1, p2);
                        }
                    }
                }
            }
        }

        if (bestCapOwnerPart < 0 && bestK < 0) return false;

        ownerPart = bestCapOwnerPart >= 0 ? bestCapOwnerPart : _ownerPart[_indices[bestK]];
        point = origin + dir * bestT;
        if (bestNormal.Dot(dir) > 0f) bestNormal = -bestNormal;
        normal = bestNormal.Normalized();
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
