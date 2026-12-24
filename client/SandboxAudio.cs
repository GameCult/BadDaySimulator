using System;
using System.Collections.Generic;
using BadDay.Core;
using Godot;
using Lodur;

namespace BadDay.Client;

/// <summary>
/// Reusable 3D spatial audio node owning ambient <see cref="AudioStreamPlayer3D"/> slots (sync/pause/free)
/// and a fixed 12-voice one-shot pool with a 75 ms wall-clock impact cooldown. Headless-safe via <see cref="Node.IsInsideTree"/> guards.
/// </summary>
public partial class SandboxAudio : Node3D
{
    public const int FixedVoicePoolSize = 12;
    public const ulong ImpactCooldownMsec = 75;
    private const float AmbientUnitSize = 2.5f;
    private const float AmbientMaxDistance = 16.0f;

    private sealed class AmbientSlot
    {
        public required AudioStreamPlayer3D Player;
        public AmbientSoundKind Kind;
        public bool Active;
    }

    private readonly Dictionary<string, AmbientSlot> _ambient = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenAmbient = new(StringComparer.Ordinal);
    private readonly List<string> _removeKeys = new();
    private readonly AudioStreamPlayer3D[] _oneShots = new AudioStreamPlayer3D[FixedVoicePoolSize];

    private int _nextVoice;
    private bool _paused;
    private bool _hasPlayedImpact;
    private ulong _lastImpactMsec;
    private bool _poolInitialized;

    public int VoicePoolSize => FixedVoicePoolSize;
    public int AmbientSlotCount => _ambient.Count;
    public int ActiveAmbientCount
    {
        get
        {
            int count = 0;
            foreach (var slot in _ambient.Values)
            {
                if (slot.Active && !_paused) count++;
            }
            return count;
        }
    }
    public bool IsAmbientPaused => _paused;
    public int OneShotPlayCount { get; private set; }
    public OneShotSoundKind? LastOneShotKind { get; private set; }

    public bool IsAmbientPlaying(string id)
    {
        if (_paused || !_ambient.TryGetValue(id, out var slot)) return false;
        return slot.Active && !slot.Player.StreamPaused && (slot.Player.Playing || !IsInsideTree());
    }

    public override void _Ready()
    {
        EnsurePool();
    }

    private void EnsurePool()
    {
        if (_poolInitialized) return;
        _poolInitialized = true;
        for (int i = 0; i < _oneShots.Length; i++)
        {
            var player = new AudioStreamPlayer3D
            {
                Name = $"OneShot_{i}",
                UnitSize = AmbientUnitSize,
                MaxDistance = AmbientMaxDistance,
                AttenuationModel = AudioStreamPlayer3D.AttenuationModelEnum.InverseDistance,
            };
            AddChild(player);
            _oneShots[i] = player;
        }
    }

    public static AmbientSoundKind? ClassifyEmitter(SandboxEntityDef def) =>
        ClassifyNamedEmitter(def.Id, def.Name, def.Channel);

    public static AmbientSoundKind? ClassifyNamedEmitter(string id, string? name, Channel channel)
    {
        if (channel == Channel.Visual) return null;
        if (channel == Channel.Interrupt) return AmbientSoundKind.InterruptChime;
        if (ContainsIgnoreCase(id, "phone") || ContainsIgnoreCase(name, "phone"))
            return AmbientSoundKind.Phone;
        if (ContainsIgnoreCase(id, "print") || ContainsIgnoreCase(name, "print"))
            return AmbientSoundKind.Printer;
        return AmbientSoundKind.AudioGeneric;
    }

    private static bool ContainsIgnoreCase(string? haystack, string needle) =>
        !string.IsNullOrEmpty(haystack) && haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;

    public void BeginAmbientSync()
    {
        _seenAmbient.Clear();
    }

    public void SyncAmbient(string id, AmbientSoundKind kind, Vector3 pos, double liveIntensity)
    {
        if (!double.IsFinite(liveIntensity) || liveIntensity <= 1e-6)
        {
            if (_ambient.TryGetValue(id, out var existing))
            {
                existing.Active = false;
                existing.Player.Stop();
                existing.Player.Stream = null;
                existing.Player.QueueFree();
                _ambient.Remove(id);
            }
            return;
        }

        _seenAmbient.Add(id);
        if (!_ambient.TryGetValue(id, out var slot))
        {
            var player = new AudioStreamPlayer3D
            {
                Name = $"Ambient_{id}",
                UnitSize = AmbientUnitSize,
                MaxDistance = AmbientMaxDistance,
                AttenuationModel = AudioStreamPlayer3D.AttenuationModelEnum.InverseDistance,
                Stream = SoundBank.GetAmbient(kind),
                StreamPaused = _paused,
            };
            AddChild(player);
            slot = new AmbientSlot
            {
                Player = player,
                Kind = kind,
                Active = true,
            };
            _ambient[id] = slot;
        }
        else if (slot.Kind != kind)
        {
            slot.Kind = kind;
            slot.Player.Stop();
            slot.Player.Stream = SoundBank.GetAmbient(kind);
        }

        slot.Active = true;
        slot.Player.Position = pos;
        float linear = Math.Clamp((float)(liveIntensity / 0.8), 0.05f, 1.35f);
        slot.Player.VolumeDb = Math.Clamp(Mathf.LinearToDb(linear), -30f, 3f);
        slot.Player.StreamPaused = _paused;
        if (!_paused && !slot.Player.Playing && IsInsideTree())
            slot.Player.Play();
    }

    public void EndAmbientSync()
    {
        _removeKeys.Clear();
        foreach (var id in _ambient.Keys)
        {
            if (!_seenAmbient.Contains(id)) _removeKeys.Add(id);
        }
        for (int i = 0; i < _removeKeys.Count; i++)
        {
            string id = _removeKeys[i];
            var slot = _ambient[id];
            slot.Active = false;
            slot.Player.Stop();
            slot.Player.Stream = null;
            slot.Player.QueueFree();
            _ambient.Remove(id);
        }
        _removeKeys.Clear();
    }

    public void SetPaused(bool paused)
    {
        if (_paused == paused) return;
        _paused = paused;
        foreach (var slot in _ambient.Values)
        {
            slot.Player.StreamPaused = paused;
            if (!paused && slot.Active && !slot.Player.Playing && IsInsideTree())
                slot.Player.Play();
        }
    }

    public void ClearAmbient()
    {
        _seenAmbient.Clear();
        foreach (var slot in _ambient.Values)
        {
            slot.Active = false;
            slot.Player.Stop();
            slot.Player.Stream = null;
            slot.Player.QueueFree();
        }
        _ambient.Clear();
    }

    public void StopAll()
    {
        ClearAmbient();
        _paused = false;
        _hasPlayedImpact = false;
        if (_poolInitialized)
        {
            for (int i = 0; i < _oneShots.Length; i++)
            {
                var p = _oneShots[i];
                if (!IsInstanceValid(p)) continue;
                p.Stop();
                p.Stream = null;
            }
        }
    }

    public void PlayOneShot(OneShotSoundKind kind, Vector3 pos, float gainDb = 0f, float pitch = 1f)
    {
        if (!IsInsideTree()) return;
        EnsurePool();

        AudioStreamPlayer3D? chosen = null;
        for (int i = 0; i < _oneShots.Length; i++)
        {
            int idx = (_nextVoice + i) % _oneShots.Length;
            if (!_oneShots[idx].Playing)
            {
                chosen = _oneShots[idx];
                _nextVoice = (idx + 1) % _oneShots.Length;
                break;
            }
        }
        if (chosen is null)
        {
            chosen = _oneShots[_nextVoice];
            _nextVoice = (_nextVoice + 1) % _oneShots.Length;
            chosen.Stop();
        }

        chosen.Position = pos;
        chosen.Stream = SoundBank.GetOneShot(kind);
        chosen.VolumeDb = Math.Clamp(gainDb, -36f, 6f);
        chosen.PitchScale = Math.Clamp(pitch, 0.25f, 4f);
        chosen.Play();
        OneShotPlayCount++;
        LastOneShotKind = kind;
    }

    public void PlayImpact(Vector3 pos, float strength)
    {
        if (!IsInsideTree()) return;
        ulong now = Time.GetTicksMsec();
        if (_hasPlayedImpact && now - _lastImpactMsec < ImpactCooldownMsec) return;
        _hasPlayedImpact = true;
        _lastImpactMsec = now;

        float s = Math.Clamp(strength, 0.1f, 1.5f);
        float gainDb = Mathf.LinearToDb(Math.Clamp(s, 0.15f, 1.25f));
        float pitch = 0.92f + 0.16f * (1f - Math.Clamp(s / 1.5f, 0f, 1f));
        PlayOneShot(OneShotSoundKind.ImpactThud, pos, gainDb, pitch);
    }
}
