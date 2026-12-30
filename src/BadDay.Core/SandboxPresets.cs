using System;
using System.Collections.Generic;

namespace BadDay.Core;

public sealed record SandboxPresetEntry(string Key, string Name, Func<SandboxSceneDef> Build);

public static class SandboxPresets
{
    public static IReadOnlyList<SandboxPresetEntry> All { get; } = new SandboxPresetEntry[]
    {
        new("preset:empty-floor", "Empty Floor", EmptyFloor),
        new("preset:pain-box-chamber", "Pain Box Chamber", PainBoxChamber),
        new("preset:office", "Bad Day at the Office", Office),
    };

    public static SandboxSceneDef EmptyFloor() => new()
    {
        Name = "Empty Floor",
        Seed = 1,
    };

    public static SandboxSceneDef PainBoxChamber() => new()
    {
        Name = "Pain Box Chamber",
        Seed = 1,
        Entities = new List<SandboxEntityDef>
        {
            new()
            {
                Id = "fella-1",
                Name = "Fella",
                Kind = SandboxEntityKind.Fella,
                Brain = FellaBrainKind.Chamber,
                Restrained = true,
                Payment = 100.0,
                SlowScale = 20.0,
            },
            new()
            {
                Id = "pain-box-1",
                Name = "Pain Box",
                Kind = SandboxEntityKind.PainBox,
                // Matches BodyPainBox.HoldPoint (-0.210f, 1.116f, 0.441f)
                X = -0.210f,
                Y = 1.116f,
                Z = 0.441f,
                SizeX = 0.155f,
                SizeY = 0.155f,
                SizeZ = 0.155f,
                Intensity = 0.8,
                RampSeconds = 2.0,
                Jitter = 0.1,
            },
        },
    };

    public static SandboxSceneDef Office()
    {
        var entities = new List<SandboxEntityDef>
        {
            new()
            {
                Id = "fella-1",
                Name = "Fella",
                Kind = SandboxEntityKind.Fella,
                Brain = FellaBrainKind.Office,
                Restrained = true,
                SlowScale = 20.0,
            },
            // Desk in front of Fella (+Z). Top surface at Y = 0.76 m.
            new()
            {
                Id = "office-desk-top",
                Name = "Desk Top",
                Kind = SandboxEntityKind.Prop,
                Shape = SandboxPropShape.Box,
                X = 0f,
                Y = 0.735f,
                Z = 0.68f,
                SizeX = 0.70f,
                SizeY = 0.025f,
                SizeZ = 0.325f,
                Frozen = true,
            },
            new()
            {
                Id = "office-desk-leg-l",
                Name = "Desk Leg (L)",
                Kind = SandboxEntityKind.Prop,
                Shape = SandboxPropShape.Box,
                X = -0.64f,
                Y = 0.355f,
                Z = 0.68f,
                SizeX = 0.03f,
                SizeY = 0.355f,
                SizeZ = 0.28f,
                Frozen = true,
            },
            new()
            {
                Id = "office-desk-leg-r",
                Name = "Desk Leg (R)",
                Kind = SandboxEntityKind.Prop,
                Shape = SandboxPropShape.Box,
                X = 0.64f,
                Y = 0.355f,
                Z = 0.68f,
                SizeX = 0.03f,
                SizeY = 0.355f,
                SizeZ = 0.28f,
                Frozen = true,
            },
            // Chair placed clear behind Fella so standing spawn does not collide.
            new()
            {
                Id = "office-chair-seat",
                Name = "Chair Seat",
                Kind = SandboxEntityKind.Prop,
                Shape = SandboxPropShape.Box,
                X = 0f,
                Y = 0.44f,
                Z = -0.45f,
                SizeX = 0.23f,
                SizeY = 0.03f,
                SizeZ = 0.23f,
                Frozen = true,
            },
            new()
            {
                Id = "office-chair-back",
                Name = "Chair Back",
                Kind = SandboxEntityKind.Prop,
                Shape = SandboxPropShape.Box,
                X = 0f,
                Y = 0.72f,
                Z = -0.65f,
                SizeX = 0.23f,
                SizeY = 0.25f,
                SizeZ = 0.03f,
                Frozen = true,
            },
            new()
            {
                Id = "office-chair-base",
                Name = "Chair Base",
                Kind = SandboxEntityKind.Prop,
                Shape = SandboxPropShape.Box,
                X = 0f,
                Y = 0.205f,
                Z = -0.45f,
                SizeX = 0.05f,
                SizeY = 0.205f,
                SizeZ = 0.05f,
                Frozen = true,
            },
        };

        var settingEmitters = new Dictionary<string, NamedEmitter>(StringComparer.Ordinal);
        foreach (var ne in Setting.Office.Emitters)
            settingEmitters[ne.Id] = ne;

        foreach (var s in Cause.Office.Stressors)
        {
            var ne = settingEmitters[s.EmitterId];
            var (ex, ey, ez) = s.Id switch
            {
                "printer" => (0.52f, 0.92f, 0.68f),
                "desk-phone" => (-0.46f, 0.84f, 0.60f),
                "desktop-interrupt" => (0.0f, 1.05f, 0.72f),
                "ceiling-light" => (0.0f, 2.55f, 0.25f),
                _ => (ne.Emitter.X, 1.6f + ne.Emitter.Y, ne.Emitter.Z),
            };
            entities.Add(new SandboxEntityDef
            {
                Id = $"emitter-{s.Id}",
                Name = s.Id,
                Kind = SandboxEntityKind.Emitter,
                X = ex,
                Y = ey,
                Z = ez,
                Channel = ne.Emitter.Channel,
                Radius = ne.Emitter.Radius,
                Intensity = s.Intensity,
                OnsetSeconds = s.OnsetSeconds,
                PeriodSeconds = s.PeriodSeconds,
                DurationSeconds = s.DurationSeconds,
                RampSeconds = s.RampSeconds,
                Jitter = s.Jitter,
            });
        }

        return new SandboxSceneDef
        {
            Name = "Bad Day at the Office",
            Seed = 1,
            Entities = entities,
        };
    }
}
