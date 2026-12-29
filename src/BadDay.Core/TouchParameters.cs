using System;

namespace BadDay.Core;

/// <summary>
/// Thresholds and scaling constants for physical touch, impact, violent motion, joint pull/tear,
/// pain thrashing, and unconsciousness collapse [P].
/// </summary>
public sealed record TouchParameters
{
    public double ImpactSpeedThreshold { get; init; } = 3.8;
    public double ImpactImpulseThreshold { get; init; } = 120.0;
    public double BluntSeverityPerSpeed { get; init; } = 0.25;
    public double BluntSeverityPerImpulse { get; init; } = 0.002;
    public double MaxHitBluntSeverity { get; init; } = 2.0;
    public double HeadConcussionThreshold { get; init; } = 0.35;
    public double MaxHitConcussionSeverity { get; init; } = 1.6;
    public double HeadBrainBluntShare { get; init; } = 1.05;
    public double HeadFatalSpeedThreshold { get; init; } = 16.0;
    public double HeadFatalBrainSeverity { get; init; } = 10.5;
    public double ImpactCooldownSeconds { get; init; } = 0.35;

    public double ViolentMotionAccelThreshold { get; init; } = 55.0;
    public double ViolentMotionAccelScale { get; init; } = 120.0;
    public double MotionFilterSeconds { get; init; } = 0.08;
    public int MotionWarmupTicks { get; init; } = 12;

    public double PullPainForceBase { get; init; } = 2800.0;
    public double PullPainForceScale { get; init; } = 4000.0;
    public double PullTearForceBase { get; init; } = 6000.0;
    public double TearSeverityPerNewtonSecond { get; init; } = 0.22;

    public double ThumbFingersMultiplier { get; init; } = 0.5;
    public double WristMultiplier { get; init; } = 0.467;
    public double WristAnkleMultiplier { get; init; } = 1.0;
    public double ElbowKneeMultiplier { get; init; } = 1.4;
    public double ShoulderNeckMultiplier { get; init; } = 1.38;
    public double NeckMultiplier { get; init; } = 1.70;
    public double HipMultiplier { get; init; } = 1.55;
    public double SpineMultiplier { get; init; } = 2.8;

    public double TouchStimulusDecaySeconds { get; init; } = 0.6;
    public double MaxTouchStimulus { get; init; } = 2.0;

    public double PelvisPokeHornyBump { get; init; } = 0.35;
    public double HornySyringeBump { get; init; } = 0.65;
    public double HornyDecayRate { get; init; } = 0.04;
    public double ZeroSnapEpsilon { get; init; } = 1e-4;

    // Pelvis-local crotch bounds (metres; facing +Z, left +X, up +Y).
    public double CrotchHalfWidth { get; init; } = 0.07;
    public double CrotchMinY { get; init; } = -0.22;
    public double CrotchMaxY { get; init; } = -0.02;
    public double CrotchMinZ { get; init; } = 0.01;
    public double CrotchMaxZ { get; init; } = 0.20;

    public double PainThrashThreshold { get; init; } = 0.35;
    public double CowerArousalThreshold { get; init; } = 0.75;
    public double ChamberThrashTissuePain { get; init; } = 0.30;
    public double ThrashKeySeconds { get; init; } = 0.2;
    public double CutTouchStimulusBump { get; init; } = 0.25;
    public double UnconsciousConsciousnessThreshold { get; init; } = 0.25;
    public double MinBalanceWill { get; init; } = 0.05;

    public double PainBoxOverlapBonusScale { get; init; } = 0.5;
    public float NeckTorsoMinLocalY { get; init; } = 0.13f;
    public float NeckTorsoHalfWidth { get; init; } = 0.08f;
    public float NeckRopeHeadMaxLocalY { get; init; } = 0.03f;
    public double NeckRopeStrangleForceStart { get; init; } = 60.0;
    public double NeckRopeStrangleForceFull { get; init; } = 250.0;

    public double JointTearMultiplier(string label) => label switch
    {
        "Thumb" or "Fingers" => ThumbFingersMultiplier,
        "Wrist" => WristMultiplier,
        "Ankle" => WristAnkleMultiplier,
        "Elbow" or "Knee" => ElbowKneeMultiplier,
        "Neck" => NeckMultiplier,
        "Hip" => HipMultiplier,
        "Spine" => SpineMultiplier,
        _ => ShoulderNeckMultiplier,
    };
}
