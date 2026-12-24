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
    private readonly Dictionary<string, MeshInstance3D> _painBoxes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MeshInstance3D> _emitters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (MeshInstance3D Anchor, MeshInstance3D Beam)> _joints = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    private MeshInstance3D _selectionBox = null!;
    private MeshInstance3D _weldSourceBox = null!;

    public int PainBoxCount => _painBoxes.Count;
    public int EmitterCount => _emitters.Count;
    public int JointMarkerCount => _joints.Count;
    public Vector3? JointPositionOf(string jointId) => _joints.TryGetValue(jointId, out var pair) ? pair.Anchor.Position : null;
    public bool SelectionVisible => _selectionBox.Visible;
    public Vector3 SelectionPosition => _selectionBox.Position;
    public Vector3 SelectionScale => _selectionBox.Scale;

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
        Vector3 dragPreviewDelta)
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
        foreach (var e in entities)
        {
            if (e.Kind != SandboxEntityKind.Emitter) continue;
            _seen.Add(e.Id);
            if (!_emitters.TryGetValue(e.Id, out var mesh))
            {
                mesh = new MeshInstance3D
                {
                    Name = $"Emitter_{e.Id}",
                    Mesh = new SphereMesh { Radius = 0.14f, Height = 0.28f, RadialSegments = 6, Rings = 4 },
                    MaterialOverride = Look.Ps1(null, Colors.White, alpha: 0.85f, emissive: true),
                };
                AddChild(mesh);
                _emitters[e.Id] = mesh;
            }
            bool active = e.Intensity > 0.0;
            Color baseColor = e.Channel == Lodur.Channel.Audio
                ? Color.Color8(0xf0, 0xa8, 0x30)
                : Color.Color8(0x38, 0xc8, 0xe8);
            Color tint = active ? baseColor : baseColor * 0.35f;
            var mat = (ShaderMaterial)mesh.MaterialOverride;
            mat.SetShaderParameter("tint", Look.Rgb(tint));
            mat.SetShaderParameter("alpha", active ? 0.88f : 0.45f);
            mat.SetShaderParameter("emissive", active);
            mesh.Position = new Vector3(e.X, e.Y, e.Z);
        }
        RemoveMissing(_emitters, _seen);

        // 3. User Joints
        _seen.Clear();
        foreach (var j in joints)
        {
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

            bool isSelected = j.Id == selectedJointId;
            Color jc = isSelected ? Color.Color8(0xff, 0xe0, 0x60) : JointColor(j.Kind);
            ((ShaderMaterial)pair.Anchor.MaterialOverride).SetShaderParameter("tint", Look.Rgb(jc));
            ((ShaderMaterial)pair.Beam.MaterialOverride).SetShaderParameter("tint", Look.Rgb(jc));

            var anchorPos = session.JointOrigin(j.Id) is { } jo
                ? new Vector3(jo.X, jo.Y, jo.Z)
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

        // 4. Selection highlight box
        UpdateHighlightBox(_selectionBox, entities, joints, bodies, selectedEntityId, selectedJointId, dragPreviewDelta);

        // 5. Weld source highlight box
        UpdateHighlightBox(_weldSourceBox, entities, joints, bodies, weldSourceEntityId, null, Vector3.Zero);
    }

    private static void UpdateHighlightBox(
        MeshInstance3D box,
        IReadOnlyList<SandboxEntityDef> entities,
        IReadOnlyList<SandboxJointDef> joints,
        BodyRenderer bodies,
        string? entityId,
        string? jointId,
        Vector3 dragPreviewDelta)
    {
        if (entityId is not null)
        {
            foreach (var e in entities)
            {
                if (e.Id != entityId) continue;
                switch (e.Kind)
                {
                    case SandboxEntityKind.Fella:
                        if (bodies.SkinOf(e.Id)?.Bounds is { } b)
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
                box.Transform = new Transform3D(Basis.Identity, new Vector3(j.AnchorX, j.AnchorY, j.AnchorZ));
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
        _ => Colors.White,
    };

    private static Quaternion NormalizeQuat(SandboxEntityDef e)
    {
        var q = new Quaternion(e.RotX, e.RotY, e.RotZ, e.RotW);
        return q.LengthSquared() > 1e-8f ? q.Normalized() : Quaternion.Identity;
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
