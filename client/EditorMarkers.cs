using System;
using System.Collections.Generic;
using BadDay.Core;
using BadDay.Ymir;
using Godot;

namespace BadDay.Client;

/// <summary>
/// PS1-shader-only visual markers for non-physics sandbox devices (PainBoxes, Emitters), user Joints,
/// and entity/joint selection highlights. Uses zero Light3D nodes; drives ps1_glow_* from the brightest active PainBox.
/// </summary>
public partial class EditorMarkers : Node3D
{
    private sealed class EmitterMarker
    {
        public required Node3D Root;
        public required Lodur.Channel Channel;
        public MeshInstance3D? Sphere;
        public ShaderMaterial? SphereMat;
        public MeshInstance3D? Housing;
        public MeshInstance3D? Lens;
        public ShaderMaterial? LensMat;
        public MultiMeshInstance3D? Particles;
    }

    private sealed class RopeMarker
    {
        public required MeshInstance3D AnchorA;
        public required MeshInstance3D AnchorB;
        public required MeshInstance3D[] Segments;
        public Vector3 Midpoint;
    }

    private const int VisualParticleSparkCount = 16;

    private readonly Dictionary<string, MeshInstance3D> _painBoxes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EmitterMarker> _emitters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (MeshInstance3D Anchor, MeshInstance3D Beam)> _joints = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RopeMarker> _ropes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenRopes = new(StringComparer.Ordinal);
    private readonly BodyPoint[] _ropePointsScratch = new BodyPoint[SandboxSession.RopeParticles];

    private MeshInstance3D _selectionBox = null!;
    private MeshInstance3D _weldSourceBox = null!;

    public int PainBoxCount => _painBoxes.Count;
    public int EmitterCount => _emitters.Count;
    public int JointMarkerCount => _joints.Count + _ropes.Count;
    public Vector3? JointPositionOf(string jointId) =>
        _joints.TryGetValue(jointId, out var pair)
            ? pair.Anchor.Position
            : (_ropes.TryGetValue(jointId, out var rope) ? rope.Midpoint : null);
    public bool SelectionVisible => _selectionBox.Visible;
    public Vector3 SelectionPosition => _selectionBox.Position;
    public Vector3 SelectionScale => _selectionBox.Scale;
    public bool WeldSourceVisible => _weldSourceBox.Visible;
    public Vector3 WeldSourcePosition => _weldSourceBox.Position;
    public Vector3 WeldSourceScale => _weldSourceBox.Scale;
    public float SpotEnergy { get; private set; }
    public Vector3 SpotPosition { get; private set; }
    public Vector3 SpotDirection { get; private set; } = Vector3.Down;
    public int VisualParticleCount(string emitterId) =>
        _emitters.TryGetValue(emitterId, out var m) && m.Particles is { } mm ? mm.Multimesh.VisibleInstanceCount : 0;
    public bool HasVisualFixture(string emitterId) =>
        _emitters.TryGetValue(emitterId, out var m) && m.Channel == Lodur.Channel.Visual && m.Housing is not null && m.Lens is not null && m.Particles is not null;

    public override void _Ready()
    {
        _selectionBox = new MeshInstance3D
        {
            Name = "SelectionHighlight",
            Mesh = new BoxMesh { Size = Vector3.One },
            MaterialOverride = Look.Ps1(null, Color.Color8(0xff, 0xc0, 0x38), alpha: 0.22f, emissive: true),
            Visible = false,
        };
        AddChild(_selectionBox);

        _weldSourceBox = new MeshInstance3D
        {
            Name = "WeldSourceHighlight",
            Mesh = new BoxMesh { Size = Vector3.One },
            MaterialOverride = Look.Ps1(null, Color.Color8(0x40, 0xe8, 0xff), alpha: 0.26f, emissive: true),
            Visible = false,
        };
        AddChild(_weldSourceBox);
    }

    public void Sync(
        SandboxSession session,
        BodyRenderer bodies,
        string? selectedEntityId,
        string? selectedJointId,
        string? weldSourceEntityId,
        Vector3 dragPreviewDelta,
        int weldSourcePartIndex = -1)
    {
        var entities = session.Entities;
        var joints = session.Joints;

        // 1. PainBoxes
        _seen.Clear();
        SandboxEntityDef? brightest = null;
        double brightestIntensity = 0.0;
        foreach (var e in entities)
        {
            if (e.Kind != SandboxEntityKind.PainBox) continue;
            _seen.Add(e.Id);
            if (e.Intensity > brightestIntensity)
            {
                brightestIntensity = e.Intensity;
                brightest = e;
            }
            if (!_painBoxes.TryGetValue(e.Id, out var mesh))
            {
                mesh = new MeshInstance3D
                {
                    Name = $"PainBox_{e.Id}",
                    Mesh = new BoxMesh { Size = Vector3.One },
                    MaterialOverride = Look.Ps1(null, Look.Glow, 0.06f, emissive: true),
                };
                AddChild(mesh);
                _painBoxes[e.Id] = mesh;
            }
            float glow = (float)Math.Min(1.0, e.Intensity / 1.5);
            var q = NormalizeQuat(e);
            mesh.Transform = new Transform3D(new Basis(q), new Vector3(e.X, e.Y, e.Z));
            mesh.Scale = new Vector3(2f * e.SizeX, 2f * e.SizeY, 2f * e.SizeZ);
            ((ShaderMaterial)mesh.MaterialOverride).SetShaderParameter("alpha", 0.06f + 0.30f * glow);
        }
        RemoveMissing(_painBoxes, _seen);

        if (brightest is not null && brightestIntensity > 0.0)
        {
            float maxGlow = (float)Math.Min(1.0, brightestIntensity / 1.5);
            Look.Set("ps1_glow_pos", new Vector3(brightest.X, brightest.Y, brightest.Z));
            Look.Set("ps1_glow_color", Look.Rgb(Look.Glow));
            Look.Set("ps1_glow_energy", Look.GlowLightEnergy * maxGlow);
        }
        else
        {
            Look.Set("ps1_glow_energy", 0f);
        }

        // 2. Emitters
        _seen.Clear();
        double timeSec = session.TickIndex * SandboxSession.TickSeconds;
        double brightestSpotScore = 0.0;
        Vector3 spotPos = Vector3.Zero;
        Vector3 spotDir = Vector3.Down;
        float spotEnergy = 0f;

        foreach (var e in entities)
        {
            if (e.Kind != SandboxEntityKind.Emitter) continue;
            _seen.Add(e.Id);
            if (!_emitters.TryGetValue(e.Id, out var marker) || marker.Channel != e.Channel)
            {
                if (marker is not null)
                {
                    marker.Root.QueueFree();
                    _emitters.Remove(e.Id);
                }
                marker = CreateEmitterMarker(e);
                AddChild(marker.Root);
                _emitters[e.Id] = marker;
            }

            if (e.Channel == Lodur.Channel.Visual)
            {
                var emitterPos = new Vector3(e.X, e.Y, e.Z);
                Vector3? nearestHead = FindNearestFellaHead(session, entities, emitterPos);
                Vector3 aimDir = nearestHead is { } nh && emitterPos.DistanceSquaredTo(nh) > 1e-6f
                    ? (nh - emitterPos).Normalized()
                    : Vector3.Down;
                var up = Math.Abs(aimDir.Y) < 0.95f ? Vector3.Up : Vector3.Right;
                marker.Root.Transform = new Transform3D(Basis.LookingAt(aimDir, up), emitterPos);

                double live = session.Mode == SandboxMode.Play ? session.GetLiveIntensity(e.Id) : 0.0;
                bool active = session.Mode == SandboxMode.Play && live > 0.0 && e.Intensity > 0.0;
                double pulse = active
                    ? 0.25 + 0.75 * Math.Pow(0.5 + 0.5 * Math.Sin(timeSec * Math.PI * 10.0), 2.0)
                    : 0.0;

                float level = active ? (float)Math.Clamp(live / 0.8, 0.0, 2.5) : 0f;
                float normLevel = Math.Clamp(level, 0f, 1f);
                Color baseColor = Color.Color8(0x38, 0xc8, 0xe8);
                Color lensTint = active
                    ? baseColor * (0.25f + (float)(0.30 + 0.90 * pulse) * MathF.Min(level, 1.5f))
                    : baseColor * 0.25f;
                marker.LensMat!.SetShaderParameter("tint", Look.Rgb(lensTint));
                marker.LensMat.SetShaderParameter("alpha", active ? 0.55f + 0.40f * normLevel : 0.55f);
                marker.LensMat.SetShaderParameter("emissive", active);

                var mm = marker.Particles!.Multimesh;
                if (active)
                {
                    int sparkCount = Math.Clamp((int)MathF.Ceiling(normLevel * VisualParticleSparkCount), 1, VisualParticleSparkCount);
                    float travel = nearestHead is { } target ? Math.Clamp(emitterPos.DistanceTo(target), 0.4f, 4.5f) : 1.6f;
                    for (int i = 0; i < sparkCount; i++)
                    {
                        float u = (float)((timeSec * 1.8 + i / (double)sparkCount) % 1.0);
                        float angle = i * 2.39996323f;
                        float spread = (0.04f + 0.20f * u) * (0.5f + 0.5f * ((i % 3) / 2f));
                        var localPos = new Vector3(MathF.Cos(angle) * spread, MathF.Sin(angle) * spread, -0.13f - u * travel);
                        float scale = (1.0f - 0.5f * u) * (0.5f + 0.5f * normLevel);
                        var pBasis = new Basis(Vector3.Forward, angle) * Basis.FromScale(Vector3.One * scale);
                        mm.SetInstanceTransform(i, new Transform3D(pBasis, localPos));
                    }
                    mm.VisibleInstanceCount = sparkCount;

                    double score = live * pulse;
                    if (score > brightestSpotScore)
                    {
                        brightestSpotScore = score;
                        spotPos = emitterPos;
                        spotDir = aimDir;
                        spotEnergy = (float)(Math.Min(live * 2.5, 2.5) * pulse);
                    }
                }
                else
                {
                    mm.VisibleInstanceCount = 0;
                }
            }
            else
            {
                bool active = e.Intensity > 0.0;
                Color baseColor = e.Channel == Lodur.Channel.Audio
                    ? Color.Color8(0xf0, 0xa8, 0x30)
                    : Color.Color8(0x38, 0xc8, 0xe8);
                Color tint = active ? baseColor : baseColor * 0.35f;
                marker.SphereMat!.SetShaderParameter("tint", Look.Rgb(tint));
                marker.SphereMat.SetShaderParameter("alpha", active ? 0.88f : 0.45f);
                marker.SphereMat.SetShaderParameter("emissive", active);
                marker.Root.Transform = new Transform3D(Basis.Identity, new Vector3(e.X, e.Y, e.Z));
            }
        }
        foreach (var key in new List<string>(_emitters.Keys))
        {
            if (_seen.Contains(key)) continue;
            _emitters[key].Root.QueueFree();
            _emitters.Remove(key);
        }

        SpotEnergy = spotEnergy;
        SpotPosition = spotPos;
        SpotDirection = spotDir;
        Look.Set("ps1_spot_pos", spotPos);
        Look.Set("ps1_spot_dir", spotDir);
        Look.Set("ps1_spot_color", new Vector3(0.4f, 0.9f, 1f));
        Look.Set("ps1_spot_energy", spotEnergy);

        // 3. User Joints & Ropes
        _seen.Clear();
        _seenRopes.Clear();
        foreach (var j in joints)
        {
            bool isSelected = j.Id == selectedJointId;
            Color jc = isSelected ? Color.Color8(0xff, 0xe0, 0x60) : JointColor(j.Kind);

            if (j.Kind == SandboxJointKind.Rope)
            {
                _seenRopes.Add(j.Id);
                if (!_ropes.TryGetValue(j.Id, out var rope))
                {
                    var ropeColor = JointColor(SandboxJointKind.Rope);
                    var anchorA = new MeshInstance3D
                    {
                        Name = $"JointAnchor_{j.Id}",
                        Mesh = new BoxMesh { Size = new Vector3(0.055f, 0.055f, 0.055f) },
                        MaterialOverride = Look.Ps1(null, ropeColor, alpha: 0.9f, emissive: true),
                    };
                    var anchorB = new MeshInstance3D
                    {
                        Name = $"JointAnchorB_{j.Id}",
                        Mesh = new BoxMesh { Size = new Vector3(0.055f, 0.055f, 0.055f) },
                        MaterialOverride = Look.Ps1(null, ropeColor, alpha: 0.9f, emissive: true),
                    };
                    AddChild(anchorA);
                    AddChild(anchorB);

                    var segs = new MeshInstance3D[SandboxSession.RopeParticles - 1];
                    for (int s = 0; s < segs.Length; s++)
                    {
                        var seg = new MeshInstance3D
                        {
                            Name = $"RopeSeg_{j.Id}_{s}",
                            Mesh = new BoxMesh { Size = new Vector3(0.028f, 0.028f, 1f) },
                            MaterialOverride = Look.Ps1(null, ropeColor, alpha: 1f, emissive: false),
                        };
                        AddChild(seg);
                        segs[s] = seg;
                    }
                    rope = new RopeMarker { AnchorA = anchorA, AnchorB = anchorB, Segments = segs };
                    _ropes[j.Id] = rope;
                }

                ((ShaderMaterial)rope.AnchorA.MaterialOverride).SetShaderParameter("tint", Look.Rgb(jc));
                ((ShaderMaterial)rope.AnchorB.MaterialOverride).SetShaderParameter("tint", Look.Rgb(jc));
                rope.AnchorA.Scale = isSelected ? Vector3.One * 1.4f : Vector3.One;
                rope.AnchorB.Scale = isSelected ? Vector3.One * 1.4f : Vector3.One;

                if (session.TryGetRopePoints(j.Id, _ropePointsScratch, out int count) && count >= 2)
                {
                    var pFirst = new Vector3(_ropePointsScratch[0].X, _ropePointsScratch[0].Y, _ropePointsScratch[0].Z);
                    var pLast = new Vector3(_ropePointsScratch[count - 1].X, _ropePointsScratch[count - 1].Y, _ropePointsScratch[count - 1].Z);
                    rope.AnchorA.Position = pFirst;
                    rope.AnchorB.Position = pLast;
                    rope.AnchorA.Visible = true;
                    rope.AnchorB.Visible = true;
                    rope.Midpoint = session.JointOrigin(j.Id) is { } jo
                        ? new Vector3(jo.X, jo.Y, jo.Z)
                        : pFirst.Lerp(pLast, 0.5f);

                    for (int s = 0; s < rope.Segments.Length; s++)
                    {
                        var seg = rope.Segments[s];
                        ((ShaderMaterial)seg.MaterialOverride).SetShaderParameter("tint", Look.Rgb(jc));
                        if (s + 1 >= count)
                        {
                            seg.Visible = false;
                            continue;
                        }
                        var p0 = new Vector3(_ropePointsScratch[s].X, _ropePointsScratch[s].Y, _ropePointsScratch[s].Z);
                        var p1 = new Vector3(_ropePointsScratch[s + 1].X, _ropePointsScratch[s + 1].Y, _ropePointsScratch[s + 1].Z);
                        var segDelta = p1 - p0;
                        float segLen = segDelta.Length();
                        if (segLen > 1e-4f)
                        {
                            seg.Visible = true;
                            var dir = segDelta / segLen;
                            var up = Math.Abs(dir.Y) < 0.95f ? Vector3.Up : Vector3.Right;
                            seg.Transform = new Transform3D(Basis.LookingAt(dir, up), (p0 + p1) * 0.5f);
                            seg.Scale = new Vector3(1f, 1f, segLen);
                        }
                        else
                        {
                            seg.Visible = false;
                        }
                    }
                }
                else
                {
                    rope.AnchorA.Visible = false;
                    rope.AnchorB.Visible = false;
                    foreach (var seg in rope.Segments) seg.Visible = false;
                }
                continue;
            }

            _seen.Add(j.Id);
            if (!_joints.TryGetValue(j.Id, out var pair))
            {
                var color = JointColor(j.Kind);
                var anchor = new MeshInstance3D
                {
                    Name = $"JointAnchor_{j.Id}",
                    Mesh = new BoxMesh { Size = new Vector3(0.06f, 0.06f, 0.06f) },
                    MaterialOverride = Look.Ps1(null, color, alpha: 0.9f, emissive: true),
                };
                var beam = new MeshInstance3D
                {
                    Name = $"JointBeam_{j.Id}",
                    Mesh = new BoxMesh { Size = new Vector3(0.025f, 0.025f, 1f) },
                    MaterialOverride = Look.Ps1(null, color, alpha: 0.78f, emissive: true),
                };
                AddChild(anchor);
                AddChild(beam);
                pair = (anchor, beam);
                _joints[j.Id] = pair;
            }

            ((ShaderMaterial)pair.Anchor.MaterialOverride).SetShaderParameter("tint", Look.Rgb(jc));
            ((ShaderMaterial)pair.Beam.MaterialOverride).SetShaderParameter("tint", Look.Rgb(jc));

            var anchorPos = session.JointOrigin(j.Id) is { } jOrigin
                ? new Vector3(jOrigin.X, jOrigin.Y, jOrigin.Z)
                : new Vector3(j.AnchorX, j.AnchorY, j.AnchorZ);
            var posA = bodies.EntityPoseOf(j.EntityAId, j.PartAIndex)?.Origin ?? anchorPos;
            var posB = j.EntityBId is not null
                ? bodies.EntityPoseOf(j.EntityBId, j.PartBIndex ?? -1)?.Origin ?? anchorPos
                : anchorPos;

            pair.Anchor.Position = anchorPos;
            pair.Anchor.Scale = isSelected ? Vector3.One * 1.4f : Vector3.One;

            var delta = posB - posA;
            float len = delta.Length();
            if (len > 0.01f)
            {
                pair.Beam.Visible = true;
                var mid = (posA + posB) * 0.5f;
                var dir = delta / len;
                var up = Math.Abs(dir.Y) < 0.95f ? Vector3.Up : Vector3.Right;
                var basis = Basis.LookingAt(dir, up);
                pair.Beam.Transform = new Transform3D(basis, mid);
                pair.Beam.Scale = new Vector3(1f, 1f, len);
            }
            else
            {
                pair.Beam.Visible = false;
            }
        }
        foreach (var key in new List<string>(_joints.Keys))
        {
            if (_seen.Contains(key)) continue;
            _joints[key].Anchor.QueueFree();
            _joints[key].Beam.QueueFree();
            _joints.Remove(key);
        }
        foreach (var key in new List<string>(_ropes.Keys))
        {
            if (_seenRopes.Contains(key)) continue;
            var rope = _ropes[key];
            rope.AnchorA.QueueFree();
            rope.AnchorB.QueueFree();
            foreach (var seg in rope.Segments) seg.QueueFree();
            _ropes.Remove(key);
        }

        // 4. Selection highlight box
        UpdateHighlightBox(_selectionBox, session, entities, joints, bodies, selectedEntityId, selectedJointId, dragPreviewDelta);

        // 5. Weld/Rope source highlight box
        UpdateHighlightBox(_weldSourceBox, session, entities, joints, bodies, weldSourceEntityId, null, Vector3.Zero, weldSourcePartIndex);
    }

    private static void UpdateHighlightBox(
        MeshInstance3D box,
        SandboxSession session,
        IReadOnlyList<SandboxEntityDef> entities,
        IReadOnlyList<SandboxJointDef> joints,
        BodyRenderer bodies,
        string? entityId,
        string? jointId,
        Vector3 dragPreviewDelta,
        int partIndex = -1)
    {
        if (entityId is not null)
        {
            foreach (var e in entities)
            {
                if (e.Id != entityId) continue;
                switch (e.Kind)
                {
                    case SandboxEntityKind.Fella:
                        if (partIndex >= 0 && bodies.EntityPoseOf(e.Id, partIndex) is { } partPose)
                        {
                            box.Transform = partPose;
                            box.Scale = new Vector3(0.24f, 0.24f, 0.24f);
                        }
                        else if (bodies.SkinOf(e.Id)?.Bounds is { } b)
                        {
                            box.Transform = new Transform3D(Basis.Identity, b.Position + b.Size * 0.5f + dragPreviewDelta);
                            box.Scale = b.Size + Vector3.One * 0.04f;
                        }
                        else
                        {
                            var origin = bodies.EntityPoseOf(e.Id)?.Origin ?? new Vector3(e.X, e.Y + 0.9f, e.Z);
                            box.Transform = new Transform3D(Basis.Identity, origin + dragPreviewDelta);
                            box.Scale = new Vector3(0.75f, 1.75f, 0.75f);
                        }
                        box.Visible = true;
                        return;

                    case SandboxEntityKind.Prop:
                        var pose = bodies.EntityPoseOf(e.Id) ?? new Transform3D(new Basis(NormalizeQuat(e)), new Vector3(e.X, e.Y, e.Z));
                        box.Transform = pose;
                        box.Scale = e.Shape switch
                        {
                            SandboxPropShape.Sphere => new Vector3(2f * e.SizeX, 2f * e.SizeX, 2f * e.SizeX) + Vector3.One * 0.04f,
                            SandboxPropShape.Capsule => new Vector3(2f * e.SizeX, 2f * (e.SizeY + e.SizeX), 2f * e.SizeX) + Vector3.One * 0.04f,
                            _ => new Vector3(2f * e.SizeX, 2f * e.SizeY, 2f * e.SizeZ) + Vector3.One * 0.04f,
                        };
                        box.Visible = true;
                        return;

                    case SandboxEntityKind.PainBox:
                        box.Transform = new Transform3D(new Basis(NormalizeQuat(e)), new Vector3(e.X, e.Y, e.Z));
                        box.Scale = new Vector3(2f * e.SizeX, 2f * e.SizeY, 2f * e.SizeZ) + Vector3.One * 0.04f;
                        box.Visible = true;
                        return;

                    case SandboxEntityKind.Emitter:
                        box.Transform = new Transform3D(Basis.Identity, new Vector3(e.X, e.Y, e.Z));
                        box.Scale = new Vector3(0.36f, 0.36f, 0.36f);
                        box.Visible = true;
                        return;
                }
            }
        }

        if (jointId is not null)
        {
            foreach (var j in joints)
            {
                if (j.Id != jointId) continue;
                var pos = session.JointOrigin(j.Id) is { } jo
                    ? new Vector3(jo.X, jo.Y, jo.Z)
                    : new Vector3(j.AnchorX, j.AnchorY, j.AnchorZ);
                box.Transform = new Transform3D(Basis.Identity, pos);
                box.Scale = new Vector3(0.14f, 0.14f, 0.14f);
                box.Visible = true;
                return;
            }
        }

        box.Visible = false;
    }

    private static Color JointColor(SandboxJointKind kind) => kind switch
    {
        SandboxJointKind.Weld => Color.Color8(0xe8, 0xb8, 0x40),
        SandboxJointKind.Revolute => Color.Color8(0x40, 0xd8, 0x90),
        SandboxJointKind.Pin => Color.Color8(0xd8, 0x58, 0xb8),
        SandboxJointKind.Rope => Color.Color8(0xc8, 0xa0, 0x60),
        _ => Colors.White,
    };

    private static Quaternion NormalizeQuat(SandboxEntityDef e)
    {
        var q = new Quaternion(e.RotX, e.RotY, e.RotZ, e.RotW);
        return q.LengthSquared() > 1e-8f ? q.Normalized() : Quaternion.Identity;
    }

    private static EmitterMarker CreateEmitterMarker(SandboxEntityDef e)
    {
        if (e.Channel == Lodur.Channel.Visual)
        {
            var root = new Node3D { Name = $"Emitter_{e.Id}" };
            var housing = new MeshInstance3D
            {
                Name = "Housing",
                Mesh = new BoxMesh { Size = new Vector3(0.22f, 0.22f, 0.28f) },
                MaterialOverride = Look.Ps1(null, Color.Color8(0x1a, 0x20, 0x28), alpha: 1.0f, emissive: false),
                Position = new Vector3(0f, 0f, 0.04f),
            };
            root.AddChild(housing);

            var lensMat = Look.Ps1(null, Color.Color8(0x38, 0xc8, 0xe8), alpha: 0.95f, emissive: false);
            var lens = new MeshInstance3D
            {
                Name = "Lens",
                Mesh = new CylinderMesh { TopRadius = 0.085f, BottomRadius = 0.085f, Height = 0.03f, RadialSegments = 8, Rings = 0 },
                MaterialOverride = lensMat,
                Position = new Vector3(0f, 0f, -0.105f),
                Rotation = new Vector3(MathF.PI * 0.5f, 0f, 0f),
            };
            root.AddChild(lens);

            var particles = new MultiMeshInstance3D
            {
                Name = "Particles",
                MaterialOverride = Look.Ps1(null, Color.Color8(0x60, 0xe8, 0xff), alpha: 0.85f, emissive: true),
                Multimesh = new MultiMesh
                {
                    TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                    InstanceCount = VisualParticleSparkCount,
                    VisibleInstanceCount = 0,
                    Mesh = new QuadMesh { Size = new Vector2(0.032f, 0.032f) },
                    CustomAabb = new Aabb(new Vector3(-4f, -4f, -8f), new Vector3(8f, 8f, 9f)),
                },
            };
            root.AddChild(particles);

            return new EmitterMarker
            {
                Root = root,
                Channel = e.Channel,
                Housing = housing,
                Lens = lens,
                LensMat = lensMat,
                Particles = particles,
            };
        }

        var sphereMat = Look.Ps1(null, Colors.White, alpha: 0.85f, emissive: true);
        var sphere = new MeshInstance3D
        {
            Name = $"Emitter_{e.Id}",
            Mesh = new SphereMesh { Radius = 0.14f, Height = 0.28f, RadialSegments = 6, Rings = 4 },
            MaterialOverride = sphereMat,
        };
        return new EmitterMarker
        {
            Root = sphere,
            Channel = e.Channel,
            Sphere = sphere,
            SphereMat = sphereMat,
        };
    }

    private static Vector3? FindNearestFellaHead(SandboxSession session, IReadOnlyList<SandboxEntityDef> entities, Vector3 from)
    {
        Vector3? best = null;
        float bestD2 = float.MaxValue;
        foreach (var fe in entities)
        {
            if (fe.Kind != SandboxEntityKind.Fella) continue;
            if (session.GetFellaState(fe.Id) is not { } st) continue;
            var hp = new Vector3(st.Head.X, st.Head.Y, st.Head.Z);
            float d2 = from.DistanceSquaredTo(hp);
            if (d2 < bestD2)
            {
                bestD2 = d2;
                best = hp;
            }
        }
        return best;
    }

    private static void RemoveMissing(Dictionary<string, MeshInstance3D> map, HashSet<string> seen)
    {
        foreach (var key in new List<string>(map.Keys))
        {
            if (seen.Contains(key)) continue;
            map[key].QueueFree();
            map.Remove(key);
        }
    }
}
