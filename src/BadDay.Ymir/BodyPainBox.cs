using System;
using System.Collections.Generic;
using BadDay.Core;
using Lodur;
using Lodur.Body.Ymir;
using Ymir.Box3D;

namespace BadDay.Ymir;

/// <summary>Where the right hand was after a step, and whether it was inside the box.</summary>
public readonly record struct HandSample(float X, float Y, float Z, bool InBox);

/// <summary>
/// The body run's result: the same timeline and outcome as the headless run, plus what only a body has.
/// The outcome comes from the Actor's events (the run goes on to the deliberate withdrawal, then settles up to a second
/// for the hand to leave the box for good). <see cref="PainBoxResult.HandOutMs"/> is the start of the first exit after the break
/// that the hand held for <see cref="OutHoldSeconds"/> without re-entering (a flinch excursion is not an exit); null if there was none.
/// <see cref="Run"/>'s EndMs is when the run stopped.
/// </summary>
/// <param name="Excursions">Times the hand left the box between the end of the ramp and the break.</param>
/// <param name="Hand">The hand after every step; the index is the tick.</param>
public sealed record BodyPainBoxResult(
    PainBoxResult Run, int Excursions, IReadOnlyList<HandSample> Hand);

/// <summary>
/// The pain box on the body: <see cref="BodyPainBoxSession"/> is the one owner of the Ymir world and its loop, and
/// <see cref="Run"/> steps one to the end. BDS reaches the puppet only through <see cref="Ragdoll.Build"/>,
/// <see cref="Ragdoll.ReadSensePoints"/> and <see cref="Ragdoll.Drive"/>.
/// </summary>
public static class BodyPainBox
{
    /// <summary>The ragdoll's gains are tuned at 120 Hz.</summary>
    public const double TickSeconds = 1.0 / 120.0;

    /// <summary>Centre of the box and the right hand's hold point: where the hold pose below is fit to put the strength-1 right palm (mean palm 3-4 s of a quiet seed-1 run on <see cref="SeatedBody"/>, 0.15 cm off). The client's orbit camera and render checks centre on it.</summary>
    public static readonly (float X, float Y, float Z) HoldPoint = (-0.210f, 1.116f, 0.441f);

    /// <summary>The hand is out when it has stayed outside the box this long after the break.</summary>
    public const double OutHoldSeconds = 0.2;

    /// <summary>
    /// Fitted hold and withdraw poses for the Chamber Brain: hold puts the strength-1 right palm on <see cref="HoldPoint"/>;
    /// withdraw pulls the arm back and folded.
    /// </summary>
    internal static (Quat[] Hold, Quat[] Withdraw) ChamberPoses(BodyPlan plan)
    {
        int joints = plan.Joints.Count;
        int shoulderR = plan.JointIndex("Shoulder", Side.Right), elbowR = plan.JointIndex("Elbow", Side.Right);
        var hold = new Quat[joints];
        var withdraw = new Quat[joints];
        Array.Fill(hold, Quat.Identity);
        Array.Fill(withdraw, Quat.Identity);
        hold[shoulderR] = Quat.FromAxisAngle(1f, 0f, 0f, -0.68f);
        hold[elbowR] = Quat.FromAxisAngle(0f, 0f, 1f, -0.25f);
        withdraw[shoulderR] = Quat.FromAxisAngle(1f, 0f, 0f, 0.3f);
        withdraw[elbowR] = Quat.FromAxisAngle(0f, 0f, 1f, -2.0f);
        return (hold, withdraw);
    }

    /// <summary>
    /// Full withdraw pose for <see cref="SandboxSession"/>: swings the right shoulder back to 0.6 rad so
    /// <c>Fingers.Right</c> clears <c>pain-box-1</c> (<c>minZ=0.286</c>) along with the palm, while keeping
    /// <see cref="ChamberPoses"/>'s fitted 0.3 rad flinch pose unchanged.
    /// </summary>
    internal static Quat[] ChamberWithdrawPose(BodyPlan plan)
    {
        var (_, withdraw) = ChamberPoses(plan);
        int shoulderR = plan.JointIndex("Shoulder", Side.Right);
        withdraw[shoulderR] = Quat.FromAxisAngle(1f, 0f, 0f, 0.6f);
        return withdraw;
    }

    /// <summary>Steps a <see cref="BodyPainBoxSession"/> to its end and records the hand after every tick (a box disabled at tick 0 leaves the rest pose as the one sample).</summary>
    public static BodyPainBoxResult Run(PainBoxParameters p, ulong seed)
    {
        using var s = new BodyPainBoxSession(p, seed);
        var samples = new List<HandSample>();
        while (!s.Finished)
        {
            long before = s.TickIndex;
            s.Step();
            if (s.TickIndex != before || samples.Count == 0) samples.Add(s.Hand);
        }
        return new BodyPainBoxResult(s.Result(), s.Excursions, samples);
    }
}

/// <summary>
/// One body run, stepped by its caller: it holds a <see cref="SeatedBody"/>, the one owner of the world, and adds the box volume around the right hand's hold
/// point; the nervous session inside it is never exposed, so nothing else can tick it.
/// Per <see cref="Step"/>: the box writes its intensity, the body reports its hand points, Lodur's Actor decides,
/// the ragdoll is driven, the world steps. The run ends on the Actor's events, never on the hand: after the
/// deliberate withdrawal, once the hand is out or the settle is over. After <see cref="Finished"/>
/// <see cref="Step"/> only keeps the body moving: the last strengths and targets are driven again and the world steps,
/// while the result, <see cref="HandOutMs"/> and <see cref="Excursions"/> stay as they were. That free motion is
/// float arithmetic on the platform's math and is not bit-identical across operating systems; everything up to
/// <see cref="Finished"/> is.
/// <see cref="SetIntensity"/> and <see cref="SwitchOff"/> take effect on the next tick. Events queue per tick and a
/// client drains them with <see cref="DrainEvents"/>, so a frame that spans several steps loses none. After
/// <see cref="Dispose"/> every member throws <see cref="ObjectDisposedException"/>.
/// </summary>
public sealed class BodyPainBoxSession : IBodyRun
{
    /// <summary>The box's half extent: the smallest 0.005 m step that keeps the hand in the box from the end of the ramp to the break on <see cref="BodyPainBox.Run"/> (on-body parameters, seed 1) at the hold pose below. Readings by half extent, ticks out from 2 s: 0.140 6, 0.145 3, 0.150 0, 0.155 0; excursions after the ramp: 0.150 1, 0.155 0.</summary>
    private const float BoxHalf = 0.155f;

    /// <summary>After the deliberate withdrawal begins the run waits this long for the hand to come out.</summary>
    private const double SettleSeconds = 1.0;

    private readonly PainBoxParameters _p;
    private readonly SeatedBody _body;
    private readonly PainBoxSession _session;
    private readonly int _handR;
    private readonly long _rampEnd;
    private readonly long _settleTicks;
    private readonly long _outHoldTicks;
    private HandSample _hand;
    private int _excursions;
    private long? _handOutMs;
    private long _outSince = -1; // first tick of the current continuous stay outside the box after the break
    private bool _wasIn;
    private long _breakTick = -1, _withdrewTick = -1;
    private bool _disposed;

    public BodyPainBoxSession(PainBoxParameters p, ulong seed)
    {
        if (Math.Abs(p.TickSeconds - BodyPainBox.TickSeconds) > 1e-12)
        {
            throw new ArgumentException($"The body run steps at 1/120 s; got TickSeconds {p.TickSeconds}.");
        }

        _p = p;
        _body = new SeatedBody();
        try
        {
            var plan = _body.Plan;
            int senses = plan.SensePoints.Count;
            _handR = plan.SenseIndex("Hand", Side.Right);

            var (hold, withdraw) = BodyPainBox.ChamberPoses(plan);

            var hp = BodyPainBox.HoldPoint;
            var volume = new BoxStimulus(hp.X, hp.Y, hp.Z, BoxHalf, BoxHalf, BoxHalf);
            _session = new PainBoxSession(p, seed, volume, senses, hold, withdraw, _handR);
        }
        catch
        {
            _body.Dispose();
            throw;
        }

        _rampEnd = (long)Math.Round(p.BoxRampSeconds / p.TickSeconds);
        _settleTicks = (long)Math.Round(SettleSeconds / p.TickSeconds);
        _outHoldTicks = Math.Max(1, (long)Math.Round(BodyPainBox.OutHoldSeconds / p.TickSeconds));
        _hand = ReadHand();
    }

    /// <summary>The live lanes of the world, for rendering. Read-only: nothing outside this session writes them.</summary>
    public Box3DSoaView View { get { Live(); return _body.View; } }

    /// <summary>The right hand after the latest step (the rest pose before the first).</summary>
    public HandSample Hand { get { Live(); return _hand; } }

    /// <summary>Times the hand left the box between the end of the ramp and the break.</summary>
    public int Excursions { get { Live(); return _excursions; } }

    /// <summary>The start of the first sustained exit after the break; null if there was none (see <see cref="BodyPainBoxResult"/>).</summary>
    public long? HandOutMs { get { Live(); return _handOutMs; } }

    public bool Finished { get { Live(); return _session.Finished; } }

    /// <summary>Ticks run so far; the tick the next <see cref="Step"/> runs.</summary>
    public long TickIndex { get { Live(); return _session.TickIndex; } }

    /// <summary>Whether the box is on: until a switch-off (<see cref="SwitchOff"/>, the disable time), which counts from the call even after the run has ended.</summary>
    public bool BoxOn { get { Live(); return _session.BoxOn; } }

    /// <summary>The box's intensity as written on the latest tick, and 0 once the box is off: what a player sees the box doing.</summary>
    public double BoxIntensity { get { Live(); return _session.BoxOn ? _session.Box.Intensity : 0.0; } }

    /// <summary>The stimulus volume the hand is held in (a copy), for drawing the chamber.</summary>
    public BoxStimulus Chamber { get { Live(); return _session.Box; } }

    /// <summary>The Actor's state at the end of the latest tick.</summary>
    public double Pain { get { Live(); return _session.Actor.Drive.Pain; } }
    public double Strain { get { Live(); return _session.Actor.Drive.Strain; } }
    public double Resolve { get { Live(); return _session.Actor.Drive.Resolve; } }
    public Goal Goal { get { Live(); return ChamberBrain.GoalAt(_session.Actor.GoalIndex); } }

    /// <summary>One step of 1/120 s; see the type's summary for what it does after <see cref="Finished"/>.</summary>
    public void Step()
    {
        Live();
        bool wasFinished = _session.Finished;
        bool ticked = !wasFinished && !_session.Disabled(); // a step that finds the box switched off ends the run without stepping the world
        long tick = _session.TickIndex;
        var events = TickEvents.None;
        if (ticked)
        {
            _body.ReadSenses();
            events = _session.Tick(_body.X, _body.Y, _body.Z, _body.Strengths, _body.Targets);
            if (events != TickEvents.None) _body.Enqueue(tick, events);
        }
        if (ticked || wasFinished)
        {
            _body.DriveAndStep(_p.TickSeconds); // after Finished: the last strengths and targets again
        }

        var sample = ReadHand(); // the rest pose when the box was off at tick 0
        _hand = sample;
        if (!ticked) return;

        // The first break is the only one this run sees: the withdraw pose is terminal (the goal gates on Breaks and is involuntary for good) and nothing moves the hand back into the box, so the will cannot be pushed to a second break here. PainBoxSession, which can be ticked through a mend, guards its own.
        if ((events & TickEvents.WillBroke) != 0) _breakTick = tick;
        bool inBox = sample.InBox;

        if (_breakTick < 0)
        {
            if (tick > _rampEnd && _wasIn && !inBox) _excursions++;
            _wasIn = inBox;
        }
        else if (inBox)
        {
            _outSince = -1; // back in: whatever exit this was, it was a flinch
            _handOutMs = null;
        }
        else
        {
            if (_outSince < 0) _outSince = tick;
            if (tick - _outSince + 1 >= _outHoldTicks) _handOutMs = _session.Ms(_outSince);
        }

        // The run ends on the Actor's events, never on the hand.
        if (_session.Withdrew)
        {
            if (_withdrewTick < 0) _withdrewTick = tick;
            if (_handOutMs is not null || tick - _withdrewTick >= _settleTicks) _session.EndAt(tick);
        }
    }

    /// <summary>Moves the queued events (oldest first) into <paramref name="buffer"/>; see <see cref="SeatedBody.DrainEvents"/>.</summary>
    public int DrainEvents(Span<BodyEvent> buffer) => _body.DrainEvents(buffer);
    public bool TryGetStains(out ulong token, out int version, out ReadOnlySpan<BloodStainMark> marks) { Live(); return _body.TryGetStains(out token, out version, out marks); }
    public bool IsExcludedWetSupport(ulong stableId) { Live(); return _body.IsExcludedWetSupport(stableId); }
    public ReadOnlySpan<StaticBloodPool> StaticBloodPools { get { Live(); return _body.StaticBloodPools; } }
    public ReadOnlySpan<BloodFilmNode> BloodFilms { get { Live(); return _body.BloodFilms; } }
    public ReadOnlySpan<SurfaceBloodStain> SurfaceBloodStains { get { Live(); return _body.SurfaceBloodStains; } }
    public ReadOnlySpan<BloodDrip> BloodDrips { get { Live(); return _body.BloodDrips; } }

    /// <summary>Sets the box intensity from the next tick; refuses a level outside 0 to <see cref="PainBox.MaxLevel"/>.</summary>
    public void SetIntensity(double level)
    {
        Live();
        _session.SetIntensity(level);
    }

    /// <summary>Switches the box off from the next tick; the run ends as BoxDisabled if the will still holds.</summary>
    public void SwitchOff()
    {
        Live();
        _session.SwitchOff();
    }

    /// <summary>The nervous result so far, with <see cref="HandOutMs"/>.</summary>
    public PainBoxResult Result()
    {
        Live();
        return _session.Result() with { HandOutMs = _handOutMs };
    }

    /// <summary>Frees the world; a second call does nothing.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _body.Dispose();
    }

    private void Live() => ObjectDisposedException.ThrowIf(_disposed, this);

    private HandSample ReadHand()
    {
        _body.ReadSenses();
        float hx = _body.X[_handR], hy = _body.Y[_handR], hz = _body.Z[_handR];
        return new HandSample(hx, hy, hz, _session.Box.Contains(hx, hy, hz));
    }
}
