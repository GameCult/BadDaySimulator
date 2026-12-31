using System;
using System.Buffers.Binary;
using BadDay.Core;
using Godot;

namespace BadDay.Client;

public enum AmbientSoundKind
{
    Printer = 0,
    Phone = 1,
    PainBox = 2,
    AudioGeneric = 3,
    InterruptChime = 4,
}

public enum OneShotSoundKind
{
    ImpactThud = 0,
    KnifeSlash = 1,
    SeverSnap = 2,
    PokeTap = 3,
    WeldClink = 4,
    SyringeInject = 5,
}

/// <summary>
/// Deterministic procedural 22050 Hz mono PCM16 AudioStreamWav cache (~400 KB total).
/// Zero external audio asset files; synthesized once per clip on first use via <see cref="SplitMix64"/>.
/// </summary>
public static class SoundBank
{
    public const int SampleRate = 22050;

    private static readonly AudioStreamWav?[] _ambient = new AudioStreamWav?[5];
    private static readonly AudioStreamWav?[] _oneShots = new AudioStreamWav?[6];

    public static AudioStreamWav GetAmbient(AmbientSoundKind kind)
    {
        int idx = (int)kind;
        if ((uint)idx >= (uint)_ambient.Length)
            throw new ArgumentOutOfRangeException(nameof(kind));
        return _ambient[idx] ??= BuildAmbient(kind);
    }

    public static AudioStreamWav GetOneShot(OneShotSoundKind kind)
    {
        int idx = (int)kind;
        if ((uint)idx >= (uint)_oneShots.Length)
            throw new ArgumentOutOfRangeException(nameof(kind));
        return _oneShots[idx] ??= BuildOneShot(kind);
    }

    private static AudioStreamWav BuildAmbient(AmbientSoundKind kind) => kind switch
    {
        AmbientSoundKind.Printer => MakeWav(SynthPrinter(), loop: true),
        AmbientSoundKind.Phone => MakeWav(SynthPhone(), loop: true),
        AmbientSoundKind.PainBox => MakeWav(SynthPainBox(), loop: true),
        AmbientSoundKind.AudioGeneric => MakeWav(SynthAudioGeneric(), loop: true),
        AmbientSoundKind.InterruptChime => MakeWav(SynthInterruptChime(), loop: true),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static AudioStreamWav BuildOneShot(OneShotSoundKind kind) => kind switch
    {
        OneShotSoundKind.ImpactThud => MakeWav(SynthImpactThud(), loop: false),
        OneShotSoundKind.KnifeSlash => MakeWav(SynthKnifeSlash(), loop: false),
        OneShotSoundKind.SeverSnap => MakeWav(SynthSeverSnap(), loop: false),
        OneShotSoundKind.PokeTap => MakeWav(SynthPokeTap(), loop: false),
        OneShotSoundKind.WeldClink => MakeWav(SynthWeldClink(), loop: false),
        OneShotSoundKind.SyringeInject => MakeWav(SynthSyringeInject(), loop: false),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static AudioStreamWav MakeWav(short[] samples, bool loop)
    {
        var bytes = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2, 2), samples[i]);

        return new AudioStreamWav
        {
            Format = AudioStreamWav.FormatEnum.Format16Bits,
            MixRate = SampleRate,
            Stereo = false,
            Data = bytes,
            LoopMode = loop ? AudioStreamWav.LoopModeEnum.Forward : AudioStreamWav.LoopModeEnum.Disabled,
            LoopBegin = 0,
            LoopEnd = loop ? samples.Length : 0,
        };
    }

    private static short ToPcm16(double s) => (short)Math.Clamp((int)Math.Round(s * 32767.0), -32767, 32767);

    private static double LoopSeamFade(int i, int total, int fadeSamples)
    {
        if (i < fadeSamples) return (double)i / fadeSamples;
        int rem = total - 1 - i;
        if (rem < fadeSamples) return (double)rem / fadeSamples;
        return 1.0;
    }

    /// <summary>1.0 s dot-matrix / carriage chatter loop.</summary>
    private static short[] SynthPrinter()
    {
        int n = SampleRate; // 1.0 s
        var pcm = new short[n];
        var rng = new SplitMix64(0x5052494E54455201UL);
        double lp = 0.0;
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / SampleRate;
            bool passA = t >= 0.04 && t < 0.42;
            bool passB = t >= 0.54 && t < 0.92;
            double gate = (passA || passB) ? 1.0 : 0.12;

            // 16 Hz strike cadence inside active print passes
            double strikePhase = (t * 16.0) % 1.0;
            double strikeEnv = Math.Exp(-strikePhase * 22.0);
            double noise = rng.NextSigned();
            lp += 0.35 * (noise - lp);
            double hp = noise - lp;
            double head = strikeEnv * (0.48 * hp + 0.32 * Math.Sin(2.0 * Math.PI * 1240.0 * t) + 0.20 * Math.Sin(2.0 * Math.PI * 2480.0 * t));

            // Carriage stepper hum
            double motor = 0.12 * Math.Sin(2.0 * Math.PI * 180.0 * t) + 0.06 * Math.Sin(2.0 * Math.PI * 360.0 * t);
            double s = (gate * head + motor) * 0.55 * LoopSeamFade(i, n, 110);
            pcm[i] = ToPcm16(s);
        }
        return pcm;
    }

    /// <summary>2.0 s double-ring (440 + 480 Hz with 20 Hz AM) starting immediately at t = 0.</summary>
    private static short[] SynthPhone()
    {
        int n = SampleRate * 2; // 2.0 s
        var pcm = new short[n];
        const double attack = 0.008;
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / SampleRate;
            double burst = 0.0;
            if (t < 0.36)
            {
                double a = Math.Min(1.0, t / attack);
                double r = Math.Min(1.0, (0.36 - t) / attack);
                burst = a * r;
            }
            else if (t >= 0.48 && t < 0.84)
            {
                double u = t - 0.48;
                double a = Math.Min(1.0, u / attack);
                double r = Math.Min(1.0, (0.84 - t) / attack);
                burst = a * r;
            }

            double carrier = 0.5 * Math.Sin(2.0 * Math.PI * 440.0 * t) + 0.5 * Math.Sin(2.0 * Math.PI * 480.0 * t);
            double am = 0.65 + 0.35 * Math.Sin(2.0 * Math.PI * 20.0 * t);
            double s = burst * carrier * am * 0.65;
            pcm[i] = ToPcm16(s);
        }
        return pcm;
    }

    /// <summary>1.0 s warm 60/120/180 Hz induction coil hum with gentle 2 Hz pulse.</summary>
    private static short[] SynthPainBox()
    {
        int n = SampleRate; // 1.0 s
        var pcm = new short[n];
        for (int i = 0; i < n; i++)
        {
            double phase = 2.0 * Math.PI * i / n;
            double hum =
                0.56 * Math.Sin(60.0 * phase) +
                0.28 * Math.Sin(120.0 * phase) +
                0.14 * Math.Sin(180.0 * phase);
            double pulse = 0.82 + 0.18 * Math.Sin(2.0 * phase);
            pcm[i] = ToPcm16(hum * pulse * 0.56);
        }
        return pcm;
    }

    /// <summary>2.0 s soft office HVAC / equipment fan hum with seamless equal-power loop.</summary>
    private static short[] SynthAudioGeneric()
    {
        int n = SampleRate * 2; // 2.0 s
        int fade = (int)(SampleRate * 0.2);
        var air = new double[n + SampleRate];
        var rng = new SplitMix64(0x415544494F47454EUL);
        double lp1 = 0.0;
        double lp2 = 0.0;
        const double alpha = 0.045;
        for (int i = 0; i < air.Length; i++)
        {
            lp1 += alpha * (rng.NextSigned() - lp1);
            lp2 += alpha * (lp1 - lp2);
            air[i] = lp2;
        }

        var pcm = new short[n];
        for (int i = 0; i < n; i++)
        {
            double airSample = air[SampleRate + i];
            int tailIdx = i - (n - fade);
            if (tailIdx >= 0)
            {
                double w = 0.5 * Math.PI * ((double)tailIdx / fade);
                airSample = airSample * Math.Cos(w) + air[SampleRate - fade + tailIdx] * Math.Sin(w);
            }

            double ph = 2.0 * Math.PI * i / n;
            double drone =
                0.20 * Math.Sin(180.0 * ph) +
                0.09 * Math.Sin(270.0 * ph) +
                0.05 * Math.Sin(360.0 * ph);
            pcm[i] = ToPcm16((airSample + drone) * 0.65);
        }
        return pcm;
    }

    /// <summary>2.0 s soft office chime (C5 -> E5) starting at t = 0.</summary>
    private static short[] SynthInterruptChime()
    {
        int n = SampleRate * 2; // 2.0 s
        var pcm = new short[n];
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / SampleRate;
            double s = 0.0;
            if (t < 0.22)
            {
                double env = Math.Min(1.0, t / 0.018) * Math.Min(1.0, (0.22 - t) / 0.012) * Math.Exp(-14.0 * t);
                s = env * (Math.Sin(2.0 * Math.PI * 523.25 * t) + 0.15 * Math.Sin(2.0 * Math.PI * 1046.5 * t));
            }
            else if (t < 0.56)
            {
                double u = t - 0.22;
                double env = Math.Min(1.0, u / 0.018) * Math.Min(1.0, (0.56 - t) / 0.012) * Math.Exp(-10.0 * u);
                s = env * (Math.Sin(2.0 * Math.PI * 659.25 * u) + 0.15 * Math.Sin(2.0 * Math.PI * 1318.5 * u));
            }
            pcm[i] = ToPcm16(s * 0.34);
        }
        return pcm;
    }

    /// <summary>0.22 s impact thud.</summary>
    private static short[] SynthImpactThud()
    {
        int n = (int)(SampleRate * 0.22);
        var pcm = new short[n];
        var rng = new SplitMix64(0x494D504143540001UL);
        double phase = 0.0;
        double lp = 0.0;
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / SampleRate;
            double freq = 48.0 + 96.0 * Math.Exp(-t * 36.0);
            phase += 2.0 * Math.PI * freq / SampleRate;
            double body = Math.Sin(phase) * Math.Exp(-t * 18.0);
            lp += 0.22 * (rng.NextSigned() - lp);
            double slap = lp * Math.Exp(-t * 65.0) * 0.45;
            double fadeOut = i > n - 80 ? (double)(n - i) / 80.0 : 1.0;
            double s = (body * 0.85 + slap) * Math.Min(1.0, t / 0.002) * fadeOut * 0.82;
            pcm[i] = ToPcm16(s);
        }
        return pcm;
    }

    /// <summary>0.18 s knife slash.</summary>
    private static short[] SynthKnifeSlash()
    {
        int n = (int)(SampleRate * 0.18);
        var pcm = new short[n];
        var rng = new SplitMix64(0x4B4E494645000001UL);
        double lp = 0.0;
        double phase = 0.0;
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / SampleRate;
            double noise = rng.NextSigned();
            lp += 0.28 * (noise - lp);
            double hp = noise - lp;
            double env = Math.Min(1.0, t / 0.012) * Math.Exp(-t * 22.0);
            double freq = 1900.0 - 900.0 * (t / 0.18);
            phase += 2.0 * Math.PI * freq / SampleRate;
            double bite = Math.Sin(phase) * Math.Exp(-t * 35.0) * 0.35;
            double fadeOut = i > n - 64 ? (double)(n - i) / 64.0 : 1.0;
            double s = (hp * env * 0.78 + bite) * fadeOut * 0.76;
            pcm[i] = ToPcm16(s);
        }
        return pcm;
    }

    /// <summary>0.30 s sever snap.</summary>
    private static short[] SynthSeverSnap()
    {
        int n = (int)(SampleRate * 0.30);
        var pcm = new short[n];
        var rng = new SplitMix64(0x5345564552000001UL);
        double phase = 0.0;
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / SampleRate;
            double crack = (rng.NextSigned() * 0.65 + Math.Sin(2.0 * Math.PI * 1050.0 * t) * 0.35) * Math.Exp(-t * 58.0);
            double freq = 52.0 + 130.0 * Math.Exp(-t * 26.0);
            phase += 2.0 * Math.PI * freq / SampleRate;
            double thump = Math.Sin(phase) * Math.Exp(-t * 13.0) * 0.65;
            double fadeOut = i > n - 96 ? (double)(n - i) / 96.0 : 1.0;
            double s = (crack + thump) * Math.Min(1.0, t / 0.0015) * fadeOut * 0.55;
            pcm[i] = ToPcm16(s);
        }
        return pcm;
    }

    /// <summary>0.09 s poke tap.</summary>
    private static short[] SynthPokeTap()
    {
        int n = (int)(SampleRate * 0.09);
        var pcm = new short[n];
        double phase = 0.0;
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / SampleRate;
            double freq = 115.0 + 165.0 * Math.Exp(-t * 55.0);
            phase += 2.0 * Math.PI * freq / SampleRate;
            double env = Math.Min(1.0, t / 0.002) * Math.Exp(-t * 42.0);
            double fadeOut = i > n - 48 ? (double)(n - i) / 48.0 : 1.0;
            double s = Math.Sin(phase) * env * fadeOut * 0.72;
            pcm[i] = ToPcm16(s);
        }
        return pcm;
    }

    /// <summary>0.28 s metallic weld clink.</summary>
    private static short[] SynthWeldClink()
    {
        int n = (int)(SampleRate * 0.28);
        var pcm = new short[n];
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / SampleRate;
            double ring =
                0.40 * Math.Sin(2.0 * Math.PI * 780.0 * t) * Math.Exp(-t * 16.0) +
                0.32 * Math.Sin(2.0 * Math.PI * 1340.0 * t) * Math.Exp(-t * 21.0) +
                0.22 * Math.Sin(2.0 * Math.PI * 2190.0 * t) * Math.Exp(-t * 28.0) +
                0.14 * Math.Sin(2.0 * Math.PI * 3120.0 * t) * Math.Exp(-t * 36.0);
            double fadeOut = i > n - 80 ? (double)(n - i) / 80.0 : 1.0;
            double s = ring * Math.Min(1.0, t / 0.0015) * fadeOut * 0.74;
            pcm[i] = ToPcm16(s);
        }
        return pcm;
    }

    /// <summary>0.16 s syringe plunge click + soft high-pass fluid hiss.</summary>
    private static short[] SynthSyringeInject()
    {
        int n = (int)(SampleRate * 0.16);
        var pcm = new short[n];
        var rng = new SplitMix64(0x535952494E474501UL);
        double lp = 0.0;
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / SampleRate;
            double click = (0.55 * Math.Sin(2.0 * Math.PI * 1650.0 * t) + 0.30 * Math.Sin(2.0 * Math.PI * 2900.0 * t)) * Math.Exp(-t * 140.0);
            double noise = rng.NextSigned();
            lp += 0.28 * (noise - lp);
            double hp = noise - lp;
            double hissEnv = t >= 0.012 ? Math.Min(1.0, (t - 0.012) / 0.010) * Math.Exp(-(t - 0.012) * 24.0) : 0.0;
            double fadeOut = i > n - 64 ? (double)(n - i) / 64.0 : 1.0;
            double s = (click * 0.7 + hp * hissEnv * 0.45) * Math.Min(1.0, t / 0.001) * fadeOut * 0.72;
            pcm[i] = ToPcm16(s);
        }
        return pcm;
    }
}
