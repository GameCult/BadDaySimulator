using System;
using Lodur;

namespace BadDay.Core;

/// <summary>
/// The Synaptic Induction Chamber's Brain: what the volunteer wants to be doing, authored as data for Lodur's Actor to
/// run. He holds his hand in the box for the payment (the objective, pulling Payment / (Payment + DollarsAtHalfPull))
/// until the will breaks, then withdraws. No session decides a switch; the Actor commits the Brain's choice, so the
/// goal column of every timeline is read back from <see cref="Actor.GoalIndex"/>.
/// </summary>
public static class ChamberBrain
{
    public const int HoldIndex = 0;
    public const int WithdrawIndex = 1;
    public const int PainThrashIndex = 2;

    /// <summary>The withdraw goal's id: what the pain box's release waits for (<see cref="PainBoxParameters.ReleaseGoalId"/>).</summary>
    public const string WithdrawId = "withdraw";

    /// <summary>The involuntary pain-thrash goal's id when <c>thrashKeys</c> are provided.</summary>
    public const string PainThrashId = "pain-thrash";

    /// <summary>The involuntary overwhelmed-cower goal's id when <c>cowerPose</c> is provided.</summary>
    public const string CowerId = "cower";

    /// <summary>The objective's pull for the payment: 0 for nothing, 0.5 at <see cref="PainBoxParameters.DollarsAtHalfPull"/>, toward 1 for more.</summary>
    public static double Pull(PainBoxParameters p)
    {
        if (!(p.Payment >= 0.0 && double.IsFinite(p.Payment))) throw new ArgumentException($"Payment must be finite and not negative, got {p.Payment}.");
        if (!(p.DollarsAtHalfPull > 0.0 && double.IsFinite(p.DollarsAtHalfPull))) throw new ArgumentException($"DollarsAtHalfPull must be finite and positive, got {p.DollarsAtHalfPull}.");
        return p.Payment / (p.Payment + p.DollarsAtHalfPull);
    }

    /// <summary>The chamber's display name for the goal at <paramref name="index"/> of this Brain.</summary>
    public static Goal GoalAt(int index) => index == WithdrawIndex ? Goal.Withdraw : Goal.HoldHand;

    /// <summary>
    /// hold-hand: always eligible, priority 0, the payment's pull, the hold pose with the reflex leak and strain shake
    /// pulling toward the withdraw pose. withdraw: eligible once the will has broken (<see cref="DriveQuantity.Breaks"/>, which
    /// never falls, so the goal is one-way: the will mending does not give the hand back), priority 1, no pull, involuntary
    /// for good (the withdrawal is the body's, it costs no will and does not weaken as the will mends), the withdraw pose
    /// with no leak or shake.
    /// </summary>
    public static Brain Build(
        PainBoxParameters p,
        ReadOnlySpan<Quat> hold,
        ReadOnlySpan<Quat> withdraw,
        Quat[][]? thrashKeys = null,
        double thrashKeySeconds = 0.2,
        double thrashTissuePain = 0.30,
        Quat[]? cowerPose = null,
        double cowerArousalThreshold = 0.75,
        double cowerMinDwellSeconds = 1.0,
        Quat[]? clutchPose = null,
        double clutchAirHunger = 0.3,
        Quat[]? flinchPose = null)
    {
        var holdPose = hold.ToArray();
        var withdrawPose = withdraw.ToArray();
        var holdGoal = new GoalSpec
        {
            Id = "hold-hand",
            Priority = 0.0,
            Pull = Pull(p),
            Behaviour = new PoseBehaviour { Keys = new[] { holdPose }, FlinchPose = flinchPose ?? withdrawPose, Hold = p.Hold },
        };
        var withdrawGoal = new GoalSpec
        {
            Id = WithdrawId,
            Priority = 1.0,
            Pull = 0.0,
            When = new[] { new Condition(DriveQuantity.Breaks, ConditionOp.AtLeast, 1.0) },
            InvoluntarySeconds = double.PositiveInfinity,
            Behaviour = new PoseBehaviour
            {
                Keys = new[] { withdrawPose },
                FlinchPose = withdrawPose,
                Hold = p.Hold with { FlinchGain = 0.0, StrainShake = 0.0 },
            },
        };
        var goals = new System.Collections.Generic.List<GoalSpec>(4) { holdGoal, withdrawGoal };
        if (thrashKeys is not null)
        {
            goals.Add(new GoalSpec
            {
                Id = PainThrashId,
                Priority = 2.0,
                Pull = 0.0,
                GuardedByMovementPain = true,
                When = new[] { new Condition(DriveQuantity.TissuePain, ConditionOp.AtLeast, thrashTissuePain) },
                InvoluntarySeconds = double.PositiveInfinity,
                Behaviour = new PoseBehaviour
                {
                    Keys = thrashKeys,
                    SecondsPerKey = thrashKeySeconds,
                    FlinchPose = thrashKeys[0],
                    Hold = p.Hold with { HoldStrength = 1f, FlinchGain = 0.0, StrainShake = 0.0 },
                },
            });
        }
        if (cowerPose is not null)
        {
            goals.Add(new GoalSpec
            {
                Id = CowerId,
                Priority = 1.5,
                Pull = 0.0,
                MinDwellSeconds = cowerMinDwellSeconds,
                When = new[] { new Condition(DriveQuantity.Arousal, ConditionOp.AtLeast, cowerArousalThreshold) },
                InvoluntarySeconds = double.PositiveInfinity,
                Behaviour = new PoseBehaviour
                {
                    Keys = new[] { cowerPose },
                    FlinchPose = cowerPose,
                    Hold = p.Hold with { HoldStrength = 1f, FlinchGain = 0.0, StrainShake = 0.0 },
                },
            });
        }
        if (clutchPose is not null)
        {
            goals.Add(new GoalSpec
            {
                Id = OfficeBrain.ClutchId,
                Priority = 2.5,
                Pull = 0.0,
                When = new[] { new Condition(DriveQuantity.AirHunger, ConditionOp.AtLeast, clutchAirHunger) },
                InvoluntarySeconds = double.PositiveInfinity,
                Behaviour = new PoseBehaviour
                {
                    Keys = new[] { clutchPose },
                    FlinchPose = clutchPose,
                    Hold = p.Hold with { FlinchGain = 0.0 },
                },
            });
            if (thrashKeys is not null)
            {
                goals.Add(new GoalSpec
                {
                    Id = OfficeBrain.ThrashId,
                    Priority = 3.0,
                    Pull = 0.0,
                    When = new[]
                    {
                        new Condition(DriveQuantity.WillBroken, ConditionOp.AtLeast, 1.0),
                        new Condition(DriveQuantity.AirHunger, ConditionOp.AtLeast, clutchAirHunger),
                    },
                    InvoluntarySeconds = double.PositiveInfinity,
                    Behaviour = new PoseBehaviour
                    {
                        Keys = thrashKeys,
                        SecondsPerKey = thrashKeySeconds,
                        FlinchPose = thrashKeys[0],
                        Hold = p.Hold with { HoldStrength = 1f, FlinchGain = 0.0, StrainShake = 0.0 },
                    },
                });
            }
        }
        return new Brain
        {
            Start = HoldIndex,
            Goals = goals.ToArray(),
        };
    }
}
