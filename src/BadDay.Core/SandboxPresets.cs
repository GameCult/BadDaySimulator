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
        };

        var settingEmitters = new Dictionary<string, NamedEmitter>(StringComparer.Ordinal);
        foreach (var ne in Setting.Office.Emitters)
            settingEmitters[ne.Id] = ne;

        foreach (var s in Cause.Office.Stressors)
        {
            var ne = settingEmitters[s.EmitterId];
            entities.Add(new SandboxEntityDef
            {
                Id = $"emitter-{s.Id}",
                Name = s.Id,
                Kind = SandboxEntityKind.Emitter,
                X = ne.Emitter.X,
                Y = 1.6f + ne.Emitter.Y,
                Z = ne.Emitter.Z,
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
