using System;

namespace BadDay.Core;

/// <summary>
/// Thresholds and scaling constants for physical touch, impact, violent motion, joint pull/tear,
/// pain thrashing, and unconsciousness collapse [P].
/// </summary>
public sealed record TouchParameters
{
    public double ImpactSpeedThreshold { get; init; } = 2.5;
    public double ImpactImpulseThreshold { get; init; } = 15.0;
    public double BluntSeverityPerSpeed { get; init; } = 1.6;
    public double BluntSeverityPerImpulse { get; init; } = 0.08;
    public double HeadConcussionThreshold { get; init; } = 4.0;
    public double HeadBrainBluntShare { get; init; } = 0.35;
    public double ImpactCooldownSeconds { get; init; } = 0.15;

    public double ViolentMotionAccelThreshold { get; init; } = 35.0;
    public double ViolentMotionAccelScale { get; init; } = 80.0;
    public int MotionWarmupTicks { get; init; } = 12;

    public double PullPainForceBase { get; init; } = 600.0;
    public double PullPainForceScale { get; init; } = 3000.0;
    public double PullTearForceBase { get; init; } = 4500.0;
    public double TearSeverityPerNewtonSecond { get; init; } = 0.18;

    public double ThumbFingersMultiplier { get; init; } = 0.35;
    public double WristAnkleMultiplier { get; init; } = 0.65;
    public double ElbowKneeMultiplier { get; init; } = 0.85;
    public double ShoulderNeckMultiplier { get; init; } = 1.0;
    public double HipMultiplier { get; init; } = 1.2;
    public double SpineMultiplier { get; init; } = 1.5;

    public double TouchStimulusDecaySeconds { get; init; } = 0.6;
    public double MaxTouchStimulus { get; init; } = 2.0;

    public double PainThrashThreshold { get; init; } = 0.35;
    public double ChamberThrashTissuePain { get; init; } = 0.30;
    public double ThrashKeySeconds { get; init; } = 0.2;
    public double CutTouchStimulusBump { get; init; } = 0.25;
    public double UnconsciousConsciousnessThreshold { get; init; } = 0.25;

    public double JointTearMultiplier(string label) => label switch
    {
        "Thumb" or "Fingers" => ThumbFingersMultiplier,
        "Wrist" or "Ankle" => WristAnkleMultiplier,
        "Elbow" or "Knee" => ElbowKneeMultiplier,
        "Hip" => HipMultiplier,
        "Spine" => SpineMultiplier,
        _ => ShoulderNeckMultiplier,
    };
}
