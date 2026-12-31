using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BadDay.Cli;
using BadDay.Core;
using BadDay.Ymir;
using GameCult.Einherjar;
using GameCult.Hamr;
using Quat = Lodur.Quat;

namespace BadDay.Tests;

public static class Program
{
    private static readonly PainBoxParameters Default = new();
    private static readonly PainBoxParameters OnBody = new() { TickSeconds = BodyPainBox.TickSeconds };
    // Why the flinch test runs on Steady and not on the shipped curve (WillCurve 0.25): its control is the same run with FlinchGain 0, and that is a
    // controlled comparison only while the arm cannot feed back differently into the drive. On the shipped curve the control's strength is lower from the
    // first tick (the leak adds to the weight), so the two hands part by a centimetre before any flinch and the two drives part at tick 96; the gap a flinch
    // adds is then lost in that drift. What the shipped curve adds on top, the flinch's strength recruitment (min(1, weight + leak x FlinchGain)), is
    // defended by "hand stays in the box until the will breaks" (Soul killed the mutant that removes it, in that test).
    /// <summary>OnBody with a will that costs no strength (WillCurve toward 0 makes Will^WillCurve 1): the arm's strength is the same whatever the will, so a flinch-gain-0 control feeds nothing different back into the drive. The flinch test's premise.</summary>
    private static readonly PainBoxParameters Steady = OnBody with { Drive = new Lodur.DriveParameters { WillCurve = 1e-9 } };
    private const int Hz = 120;

    private static readonly (string Name, Action Body)[] Tests =
    {
        ("same seed and parameters render byte-identical timelines", () =>
        {
            var a = PainBoxSimulation.Run(Default, 42);
            var b = PainBoxSimulation.Run(Default, 42);
            Check(a.Render() == b.Render(), "rendered timelines differ");
            Check(a.TimeToBreakMs == b.TimeToBreakMs && a.Flinches == b.Flinches, "results differ");
        }),

        ("the same seed gives the same result no matter what ran before it", () =>
        {
            var alone = PainBoxSimulation.Run(Default, 7).Render();
            for (ulong s = 100; s < 105; s++) PainBoxSimulation.Run(Default, s);
            Check(PainBoxSimulation.Run(Default, 7).Render() == alone, "state leaked between runs");
        }),

        ("different seeds give different characters: break times spread", () =>
        {
            var sweep = SweepSummary.Run(Default, 1, 30);
            var distinct = sweep.Results.Select(r => r.TimeToBreakMs).Distinct().Count();
            Check(distinct > 10, $"only {distinct} distinct break times in 30 seeds");
            Check(sweep.MinBreakMs < sweep.MaxBreakMs, "no spread");
        }),

        ("golden: default parameters, seed 1 breaks at 14730 ms and the hand is out 100 ms later", () =>
        {
            // Pins the placeholder model; a deliberate retune changes this number and this line together.
            var r = PainBoxSimulation.Run(Default, 1);
            Check(r.Outcome == Outcome.WillBroke, $"outcome {r.Outcome}");
            Check(r.TimeToBreakMs == 14730, $"break at {r.TimeToBreakMs}");
            Check(r.EndMs == 14830, $"end at {r.EndMs}");
        }),

        ("break time is the WillBroke entry and the hand leaves after the withdrawal latency", () =>
        {
            var r = PainBoxSimulation.Run(Default, 3);
            var broke = r.Timeline.Single(e => e.Kind == EntryKind.WillBroke);
            var out_ = r.Timeline.Single(e => e.Kind == EntryKind.Withdrew);
            Check(broke.TimeMs == r.TimeToBreakMs, "TimeToBreakMs disagrees with the timeline");
            // The goal is the Actor's: the withdraw goal takes over the latency after the break, not on it.
            Check(broke.Resolve == 0.0 && broke.Goal == Goal.HoldHand, "break entry should show resolve 0, goal still HoldHand");
            Check(out_.TimeMs - broke.TimeMs == 100 && out_.Goal == Goal.Withdraw, $"latency {out_.TimeMs - broke.TimeMs} ms, goal {out_.Goal}");
            Check(r.Timeline.Where(e => e.TimeMs < broke.TimeMs).All(e => e.Resolve > 0.0 && e.Goal == Goal.HoldHand),
                "resolve hit zero or goal changed before the recorded break");
        }),

        ("a stronger box breaks the will sooner", () =>
        {
            long Break(double intensity) =>
                PainBoxSimulation.Run(Default with { BoxIntensity = intensity }, 5).TimeToBreakMs ?? long.MaxValue;
            Check(Break(1.0) < Break(0.8) && Break(0.8) < Break(0.6), "break times not ordered by intensity");
        }),

        ("the volunteer's payment sets the pull: 0 pays 0, the default 100 pulls exactly half, 400 pulls 0.8, and the hold goal carries it", () =>
        {
            double Pull(double pay) => ChamberBrain.Pull(Default with { Payment = pay });
            Check(Pull(0) == 0.0 && Pull(100) == 0.5 && Pull(400) == 0.8, $"pulls {Pull(0)}, {Pull(100)}, {Pull(400)}");
            Check(ChamberBrain.Pull(Default) == 0.5, "the default payment does not pull half");
            Check(ChamberBrain.Pull(Default with { Payment = 50, DollarsAtHalfPull = 50 }) == 0.5, "the pull is not the payment over the payment plus DollarsAtHalfPull");
            var brain = ChamberBrain.Build(Default with { Payment = 400 }, new[] { Quat.Identity }, new[] { Quat.Identity });
            Check(brain.Goals[ChamberBrain.HoldIndex].Pull == 0.8 && brain.Goals[ChamberBrain.WithdrawIndex].Pull == 0.0, "the Brain's pulls are not the payment's");
            foreach (var bad in new[] { Default with { Payment = -1 }, Default with { Payment = double.NaN }, Default with { Payment = double.PositiveInfinity }, Default with { DollarsAtHalfPull = 0 }, Default with { DollarsAtHalfPull = -5 } })
            {
                bool threw = false;
                try { PainBoxSimulation.Run(bad, 1); } catch (ArgumentException) { threw = true; }
                Check(threw, $"payment {bad.Payment}, half-pull {bad.DollarsAtHalfPull} was accepted");
            }
        }),

        ("a better paid volunteer holds the will longer: the break time rises strictly over payments 0, 20, 100, 400 (seed 5)", () =>
        {
            long Break(double pay) => PainBoxSimulation.Run(Default with { Payment = pay }, 5).TimeToBreakMs ?? long.MaxValue;
            Check(Break(0) < Break(20) && Break(20) < Break(100) && Break(100) < Break(400), "break times not ordered by payment");
        }),

        ("disabling the box before the break ends the run with the will intact", () =>
        {
            var r = PainBoxSimulation.Run(Default with { BoxDisableAtSeconds = 5.0 }, 1);
            Check(r.Outcome == Outcome.BoxDisabled, $"outcome {r.Outcome}");
            Check(r.TimeToBreakMs is null && r.EndMs == 5000, $"break {r.TimeToBreakMs}, end {r.EndMs}");
            Check(r.Timeline.Last().Resolve > 0.0, "resolve should be above zero");
        }),

        ("disabling the box after the break changes nothing", () =>
        {
            var plain = PainBoxSimulation.Run(Default, 1);
            var late = PainBoxSimulation.Run(Default with { BoxDisableAtSeconds = 60.0 }, 1);
            Check(plain.Render() == late.Render(), "a box disabled after the break altered the run");
            // Inside the withdrawal latency the goal is still HoldHand, but the will is broken and the box going off does not give it back.
            var inLatency = PainBoxSimulation.Run(Default with { BoxDisableAtSeconds = 14.78 }, 1);
            Check(inLatency.Outcome == Outcome.WillBroke && inLatency.TimeToBreakMs == plain.TimeToBreakMs && inLatency.EndMs == plain.EndMs, $"a box switched off inside the latency gave {inLatency.Outcome} ending at {inLatency.EndMs}");
        }),

        ("no stimulus: nothing flinches and the run endures", () =>
        {
            var r = PainBoxSimulation.Run(Default with { BoxIntensity = 0.0, MaxSeconds = 10.0 }, 1);
            Check(r.Outcome == Outcome.Endured && r.Flinches == 0 && r.TimeToBreakMs is null, r.Summary());
            Check(r.Timeline.All(e => e.Pain == 0.0 && e.Strain == 0.0 && e.Resolve == 1.0), "state moved without a stimulus");
        }),

        ("holding a reflex down costs strain before resolve gives out", () =>
        {
            var r = PainBoxSimulation.Run(Default, 1);
            Check(r.Timeline.Any(e => e.Goal == Goal.HoldHand && e.Strain > 0.5), "no visible strain while holding");
            Check(r.Flinches > 0, "no reflex leaked through before the break");
        }),

        ("sweep summary adds up and orders min <= median <= max", () =>
        {
            var s = SweepSummary.Run(Default, 1, 25);
            Check(s.Broke + s.BoxDisabled + s.Endured == s.Runs, "outcome counts do not sum");
            Check(s.MinBreakMs <= s.MedianBreakMs && s.MedianBreakMs <= s.MaxBreakMs, "order");
            Check(s.Results[0].Seed == 1 && s.Results[24].Seed == 25, "seeds not consecutive");
        }),

        // The body: the same pain box on the Ymir ragdoll, through BodyPainBox. Hands are read from body lanes.
        ("body: the same seed twice in one process gives the same timeline and hand-out time", () =>
        {
            var a = BodyPainBox.Run(OnBody, 1);
            var b = BodyPainBox.Run(OnBody, 1);
            Check(a.Run.Render() == b.Run.Render() && a.Run.HandOutMs == b.Run.HandOutMs && a.Excursions == b.Excursions, "body runs differ");
            Check(a.Hand.Count == b.Hand.Count && a.Hand[^1] == b.Hand[^1], "hand tracks differ");
        }),

        ("body: the hand stays in the box until the will breaks, a flinch moves it, the broken will pulls it out within 300 ms", () =>
        {
            var r = BodyPainBox.Run(OnBody, 1);
            Check(r.Run.Outcome == Outcome.WillBroke && r.Run.TimeToBreakMs is not null, $"outcome {r.Run.Outcome}");
            long broke = r.Run.TimeToBreakMs!.Value;
            Check(r.Excursions == 0, $"{r.Excursions} excursions before the break");
            int breakTick = Tick(broke);
            for (int i = 2 * Hz; i < breakTick; i++) Check(r.Hand[i].InBox, $"hand left the box at tick {i}, will broke at {breakTick}");

            var flinches = r.Run.Timeline.Where(e => e.Kind == EntryKind.Flinch).Select(e => Tick(e.TimeMs)).ToList();
            Check(flinches.Count > 0, "no flinch");
            bool moved = flinches.Any(f => r.Hand.Skip(f).Take(Hz / 5 + 1).Any(h => Dist(h) > 0.023f));
            Check(moved, "no flinch moved the hand over 2.3 cm from the hold point");

            Check(r.Run.HandOutMs is { } o && o - broke <= 300, $"hand out at {r.Run.HandOutMs}, will broke at {broke}");
            Check(r.Run.EndMs >= r.Run.HandOutMs, "the run ended before the hand was out");
        }),

        ("body: switching the box off at 5 s ends the run with the will intact and the hand still in the box", () =>
        {
            var r = BodyPainBox.Run(OnBody with { BoxDisableAtSeconds = 5.0 }, 1);
            Check(r.Run.Outcome == Outcome.BoxDisabled && r.Run.TimeToBreakMs is null, $"outcome {r.Run.Outcome}");
            Check(r.Run.HandOutMs is null && r.Hand[^1].InBox, "the hand left the box");
            Check(r.Run.Timeline.Last().Resolve > 0.0, "resolve should be above zero");
        }),

        ("body: holding costs strain and strain shows: hand speed before the break exceeds hand speed after the ramp", () =>
        {
            var r = BodyPainBox.Run(OnBody, 1);
            int breakTick = Tick(r.Run.TimeToBreakMs!.Value);
            double early = SpeedRms(r, 2 * Hz, 4 * Hz), late = SpeedRms(r, breakTick - 2 * Hz, breakTick);
            Check(late > early, $"speed RMS {late:F4} m/s in the 2 s before the break, {early:F4} m/s in the 2 s after the ramp");
        }),

        ("body: a box at intensity 0 for 10 s: no flinch, no break, the hand stays near its hold point", () =>
        {
            var r = BodyPainBox.Run(OnBody with { BoxIntensity = 0.0, MaxSeconds = 10.0 }, 1);
            Check(r.Run.Outcome == Outcome.Endured && r.Run.Flinches == 0 && r.Run.TimeToBreakMs is null, r.Run.Summary());
            // Measured idle drift of the palm from the hold point (seed 1; without pain the drift is seed-independent): under the gravity feedforward the arm no longer sags,
            // it settles onto the hold pose. At 4 substeps (the tuned count) the largest drift is 1.35 cm from 3 s and 0.66 cm from 8 s, at 8 substeps 1.16 and 0.48 cm: the
            // limits sit 2.6 and 3.0 times the 4-substep reading, 3.0 and 4.2 times the 8-substep one. The limits hold at 4 and 8 substeps only: at 2 the drift is 5.75 cm
            // from 3 s and 0.90 cm from 8 s, at 1 it is 20.5 cm and 20.4 cm.
            // A flinch raises the gap from a leak-free arm by a median 3.32 cm over seeds 1-9 (the flinch control below); the limits stay at 0.035 and 0.020.
            for (int i = 3 * Hz; i < r.Hand.Count; i++) Check(Dist(r.Hand[i]) <= 0.035f, $"drift {Dist(r.Hand[i]):F3} m at tick {i}");
            for (int i = 8 * Hz; i < r.Hand.Count; i++) Check(Dist(r.Hand[i]) <= 0.020f, $"late drift {Dist(r.Hand[i]):F3} m at tick {i}");
        }),

        ("body: the stimulus and the flinches are the right hand's: the timeline's stimulus column is live while the hand is in the box", () =>
        {
            var r = BodyPainBox.Run(OnBody, 1);
            var at3 = r.Run.Timeline.Single(e => e.Kind == EntryKind.Sample && e.TimeMs == 3000);
            Check(at3.Stimulus > 0.3 && at3.Pain > 0.3, $"stimulus {at3.Stimulus}, pain {at3.Pain} at 3 s");
            Check(r.Hand[3 * Hz].InBox && r.Run.Flinches > 0, "right hand not in the box, or no flinch");
        }),

        ("body: a heavy hold (flinch gain 1, shake 0.3) still ends by the Actor's events: WillBroke, one Withdrew row, hand out reported separately", () =>
        {
            var heavy = OnBody with { Hold = new Lodur.HoldParameters { FlinchGain = 1.0, StrainShake = 0.3 } };
            for (ulong seed = 1; seed <= 6; seed++)
            {
                var r = BodyPainBox.Run(heavy, seed);
                Check(r.Run.Outcome == Outcome.WillBroke, $"seed {seed}: outcome {r.Run.Outcome}, break {r.Run.TimeToBreakMs}, hand out {r.Run.HandOutMs}");
                var withdrew = r.Run.Timeline.Single(e => e.Kind == EntryKind.Withdrew);
                Check(withdrew.TimeMs - r.Run.TimeToBreakMs == 100, $"seed {seed}: Withdrew row {withdrew.TimeMs - r.Run.TimeToBreakMs} ms after the break");
                Check(r.Run.EndMs >= withdrew.TimeMs && (r.Run.HandOutMs is null || r.Run.EndMs >= r.Run.HandOutMs), $"seed {seed}: ended before the withdrawal or the hand-out");
            }
        }),

        ("body: the flinch moves the hand: against a flinch-gain-0 control on the same seed, the median over seeds 1-9 of the largest rise of the gap within 200 ms of a pre-break flinch, above the gap at that flinch, is over 1.68 cm", () =>
        {
            // The claim is a distribution (ruling deterministic-bound-margin). Per seed: the largest rise, over the flinches whose 200 ms window ends before the break tick, of
            // max Gap over [f, f+200 ms] minus Gap(f); the gap before the first flinch is the continuous leak of the feedforward, so a rise is read against the gap at its own tick.
            // Pre-break only: the flinch at the break tick has a window that reaches the withdrawal. Measured medians over seeds 1-9: shipped 3.32 cm (per seed 1.92 2.84 2.85 3.22 3.32
            // 3.40 3.46 3.47 4.06), FlinchGain halved 0.85 cm, flinch pose = hold pose 0.30 cm; over seeds 1-50 shipped 3.43 (min 1.40, max 4.62), halved 0.92, no flinch 0.30.
            // The bound 1.68 cm is the geometric mean of 3.32 and 0.85 (separation 3.91 on the halved mutant). The nervous state is checked per seed: the flinches are equal.
            var rises = new List<float>();
            for (ulong seed = 1; seed <= 9; seed++)
            {
                var full = BodyPainBox.Run(Steady, seed);
                var control = BodyPainBox.Run(Steady with { Hold = new Lodur.HoldParameters { FlinchGain = 0.0 } }, seed);
                Check(full.Run.Flinches == control.Run.Flinches, $"seed {seed}: the nervous state changed with the arm");
                var flinches = full.Run.Timeline.Where(e => e.Kind == EntryKind.Flinch).Select(e => Tick(e.TimeMs)).ToList();
                float Gap(int i) => MathF.Sqrt(MathF.Pow(full.Hand[i].X - control.Hand[i].X, 2) + MathF.Pow(full.Hand[i].Y - control.Hand[i].Y, 2) + MathF.Pow(full.Hand[i].Z - control.Hand[i].Z, 2));
                int breakTick = Tick(full.Run.TimeToBreakMs ?? long.MaxValue / 2);
                var pre = flinches.Where(f => f + Hz / 5 < breakTick && f + Hz / 5 < Math.Min(full.Hand.Count, control.Hand.Count)).ToList();
                rises.Add(pre.Count == 0 ? 0f : pre.Max(f => Enumerable.Range(f, Hz / 5 + 1).Max(Gap) - Gap(f)));
            }
            rises.Sort();
            Check(rises[rises.Count / 2] > 0.0168f, $"median largest pre-break rise over seeds 1-9 is {rises[rises.Count / 2]:F4} m: {string.Join(" ", rises.Select(x => (x * 100).ToString("F2")))} cm");
        }),

        ("chamber: the withdrawal is one-way: with the box quiet for 90 s past it and the will mended, the goal stays Withdraw, and switching the box off at that moment does not end the run as if the will held", () =>
        {
            var pose = new[] { Lodur.Quat.Identity };
            var session = new PainBoxSession(Default, 1, new Lodur.BoxStimulus(0f, 0f, 0f, 1f, 1f, 1f), 1, pose, pose);
            var point = new float[1];
            var strengths = new float[1];
            var targets = new Lodur.Quat[1];
            while (!session.Withdrew) session.Tick(point, point, point, strengths, targets);
            session.SetIntensity(0.0); // quiet, with the box still on: the will can mend
            bool mended = false;
            for (int i = 0; i < 9000; i++)
            {
                session.Tick(point, point, point, strengths, targets);
                Check(session.Actor.GoalIndex == ChamberBrain.WithdrawIndex, $"the goal left Withdraw {i} ticks after the withdrawal");
                if (session.Actor.Drive.WillBroken) continue;
                mended = true;
                break;
            }
            Check(mended && session.Actor.Drive.Breaks > 0, "the will never mended: the test no longer exercises the rule");
            // A second past the mend: a withdraw gate that read WillBroken would switch back after DeliberateLatency (10 ticks), so stopping at the first mended tick cannot see it.
            for (int i = 0; i < 100; i++)
            {
                session.Tick(point, point, point, strengths, targets);
                Check(session.Actor.GoalIndex == ChamberBrain.WithdrawIndex && !session.Actor.Drive.WillBroken, $"the goal left Withdraw {i} ticks after the will mended");
            }
            // The box goes off with the will mended: a reader that asked WillBroken would call the run a disabled box with the will intact.
            session.SwitchOff();
            Check(!session.BoxOn && !session.Disabled(), "a box going off after the mend ended the run as a disabled box");
            for (int i = 0; i < 100; i++)
            {
                session.Tick(point, point, point, strengths, targets);
                Check(session.Actor.GoalIndex == ChamberBrain.WithdrawIndex, $"the goal left Withdraw {i} ticks after the box went off");
            }
        }),

        ("pain box: a break after a mend is a row, not the time to break: the result's break is the first one and never after the run's end", () =>
        {
            var pose = new[] { Lodur.Quat.Identity };
            var session = new PainBoxSession(Default with { MaxSeconds = 300.0 }, 1, new Lodur.BoxStimulus(0f, 0f, 0f, 1f, 1f, 1f), 1, pose, pose);
            var point = new float[1];
            var strengths = new float[1];
            var targets = new Lodur.Quat[1];
            while (!session.Withdrew) session.Tick(point, point, point, strengths, targets);
            session.SetIntensity(0.0);
            while (session.Actor.Drive.WillBroken) session.Tick(point, point, point, strengths, targets);
            session.SetIntensity(PainBox.MaxLevel);
            int breaks = 0;
            while (!session.Finished && breaks < 1)
            {
                if ((session.Tick(point, point, point, strengths, targets) & Lodur.TickEvents.WillBroke) != 0) breaks++;
            }
            var r = session.Result();
            Check(breaks == 1 && r.Timeline.Count(e => e.Kind == EntryKind.WillBroke) == 2, "the will did not break a second time: the test no longer exercises the rule");
            Check(r.TimeToBreakMs == 14730 && r.TimeToBreakMs <= r.EndMs, $"break {r.TimeToBreakMs} ms, end {r.EndMs} ms");
        }),

        ("chamber release: the withdrawal is the Brain's release goal by id, not any goal change; an id the Brain lacks is refused", () =>
        {
            var r = PainBoxSimulation.Run(Default with { ReleaseGoalId = "hold-hand", MaxSeconds = 30.0 }, 1);
            Check(r.Outcome == Outcome.Endured && r.Timeline.All(e => e.Kind != EntryKind.Withdrew) && r.TimeToBreakMs == 14730,
                $"releasing on a goal the Brain never switches to: outcome {r.Outcome}, break {r.TimeToBreakMs}");
            bool threw = false;
            try { PainBoxSimulation.Run(Default with { ReleaseGoalId = "nowhere" }, 1); } catch (ArgumentException) { threw = true; }
            Check(threw, "a release goal the Brain lacks was accepted");
        }),

        ("body: the withdrawal is the body's: seeds 1..20 on the chamber end WillBroke with the hand out within 300 ms of the break, and never before it", () =>
        {
            for (ulong seed = 1; seed <= 20; seed++)
            {
                var r = BodyPainBox.Run(OnBody, seed);
                Check(r.Run.Outcome == Outcome.WillBroke && r.Run.HandOutMs is not null, $"seed {seed}: outcome {r.Run.Outcome}, hand out {r.Run.HandOutMs}");
                long late = r.Run.HandOutMs!.Value - r.Run.TimeToBreakMs!.Value;
                Check(late >= 0 && late <= 300, $"seed {seed}: the hand was out {late} ms after the break");
            }
        }),

        ("body: hand-out is the start of a sustained exit: under five non-default holds over 30 seeds a reported hand-out is never followed by re-entry and starts at the first step out", () =>
        {
            var sets = new (string Name, PainBoxParameters P)[]
            {
                ("heavy", OnBody with { Hold = new Lodur.HoldParameters { FlinchGain = 1.0, StrainShake = 0.3 } }),
                ("flinch 1", OnBody with { Hold = new Lodur.HoldParameters { FlinchGain = 1.0 } }),
                ("shake 0.3", OnBody with { Hold = new Lodur.HoldParameters { StrainShake = 0.3 } }),
                ("flinch 2 shake 0.5", OnBody with { Hold = new Lodur.HoldParameters { FlinchGain = 2.0, StrainShake = 0.5 } }),
                ("intensity 1 heavy", OnBody with { BoxIntensity = 1.0, Hold = new Lodur.HoldParameters { FlinchGain = 1.0, StrainShake = 0.3 } }),
            };
            int broke = 0, exited = 0;
            foreach (var (name, p0) in sets)
            {
                var p = p0 with { MaxSeconds = 30.0 }; // a hand that flinches out of the box early stops the pain, and the will may never break
                for (ulong seed = 1; seed <= 30; seed++)
                {
                    var r = BodyPainBox.Run(p, seed);
                    string who = $"{name} seed {seed}";
                    if (r.Run.Outcome != Outcome.WillBroke) continue;
                    broke++;
                    string summary = r.Run.Summary();
                    Check(r.Run.HandOutMs is null == summary.Contains("hand not out"), $"{who}: summary '{summary}' disagrees with hand-out {r.Run.HandOutMs}");
                    if (r.Run.HandOutMs is not { } ms) continue;
                    exited++;
                    int outTick = Tick(ms), breakTick = Tick(r.Run.TimeToBreakMs!.Value);
                    for (int i = outTick; i < r.Hand.Count; i++) Check(!r.Hand[i].InBox, $"{who}: hand out at tick {outTick} but back in the box at tick {i}");
                    Check(outTick >= breakTick && (outTick == breakTick || r.Hand[outTick - 1].InBox), $"{who}: hand-out at tick {outTick} is not the first step out of the exit (break {breakTick})");
                    Check(r.Hand.Count - outTick >= (int)Math.Round(BodyPainBox.OutHoldSeconds * Hz), $"{who}: the exit was held {r.Hand.Count - outTick} ticks");
                }
            }
            Check(broke >= 75 && exited >= 50, $"only {broke} of 150 runs broke the will and {exited} got the hand out; the test no longer exercises the rule");
        }),

        ("body: a box disabled at tick 0 ends at once with the will intact and a hand track to read", () =>
        {
            var r = BodyPainBox.Run(OnBody with { BoxDisableAtSeconds = 0.0 }, 1);
            Check(r.Run.Outcome == Outcome.BoxDisabled && r.Hand.Count == 1 && !r.Hand[0].InBox, $"{r.Run.Outcome}, {r.Hand.Count} samples");
        }),

        ("body: a live SwitchOff at tick T equals BoxDisableAtSeconds = T/120: before the break the will holds, after it the box goes to 0 and the run still ends WillBroke", () =>
        {
            var full = BodyPainBox.Run(OnBody, 1);
            int breakTick = Tick(full.Run.TimeToBreakMs!.Value);
            foreach (int t in new[] { 5 * Hz, breakTick + 2 })
            {
                var scripted = BodyPainBox.Run(OnBody with { BoxDisableAtSeconds = t / (double)Hz }, 1);
                var live = RunLive(OnBody, 1, s => { if (s.TickIndex == t) s.SwitchOff(); });
                SameRun(scripted, live, $"switch-off at tick {t}");
            }
            Check(BodyPainBox.Run(OnBody with { BoxDisableAtSeconds = 5.0 }, 1).Run.Outcome == Outcome.BoxDisabled, "a switch-off with the will holding should end BoxDisabled");
            Check(BodyPainBox.Run(OnBody with { BoxDisableAtSeconds = (breakTick + 2) / (double)Hz }, 1).Run.Outcome == Outcome.WillBroke, "a switch-off after the break should leave the run to end WillBroke");
        }),

        ("body: SetIntensity(x) before the first Step equals BoxIntensity = x", () =>
        {
            var set = RunLive(OnBody, 1, s => { if (s.TickIndex == 0) s.SetIntensity(0.5); });
            SameRun(BodyPainBox.Run(OnBody with { BoxIntensity = 0.5 }, 1), set, "intensity 0.5");
        }),

        ("body: SetIntensity mid-run takes effect on the next tick only", () =>
        {
            const int at = 4 * Hz; // well after the 2 s ramp
            using var control = new BodyPainBoxSession(OnBody, 1);
            using var live = new BodyPainBoxSession(OnBody, 1);
            for (int i = 0; i < at; i++) { control.Step(); live.Step(); }
            double scheduled = control.BoxIntensity;
            Check(scheduled > 0.3 && live.BoxIntensity == scheduled, $"before the command the tick's intensity is the schedule's: {live.BoxIntensity} against {scheduled}");
            live.SetIntensity(0.0);
            Check(live.BoxIntensity == scheduled, "the command rewrote a tick that had already run");
            control.Step(); live.Step();
            Check(control.BoxIntensity > 0.3 && live.BoxIntensity == 0.0, $"next tick: control {control.BoxIntensity}, live {live.BoxIntensity}");
        }),

        ("body: the session owns whether the box is on: on until switched off or its disable time, off at once for the reader after a SwitchOff even when the run is over, and a run ended by the will breaking still takes the switch", () =>
        {
            using var live = new BodyPainBoxSession(OnBody, 1);
            for (int i = 0; i < 4 * Hz; i++) live.Step();
            Check(live.BoxOn && live.BoxIntensity > 0.3, $"on {live.BoxOn}, intensity {live.BoxIntensity}");
            live.SwitchOff();
            Check(!live.BoxOn && live.BoxIntensity == 0.0, "a switched-off box still reads on");
            live.Step();
            Check(live.Finished && live.Result().Outcome == Outcome.BoxDisabled && !live.BoxOn && live.BoxIntensity == 0.0, "a box that ended the run is not off");

            using var scheduled = new BodyPainBoxSession(OnBody with { BoxDisableAtSeconds = 5.0 }, 1);
            for (int i = 0; i < 5 * Hz - 1; i++) scheduled.Step();
            Check(scheduled.BoxOn, "the box was off before its disable tick");
            scheduled.Step();
            Check(!scheduled.BoxOn, "the box was still on once the next tick is its disable tick");

            using var broke = new BodyPainBoxSession(OnBody, 1);
            while (!broke.Finished) broke.Step();
            string render = broke.Result().Render();
            Check(broke.Result().Outcome == Outcome.WillBroke && broke.BoxOn && broke.BoxIntensity > 0.3, "a run ended by the will breaking should leave the box on");
            broke.SwitchOff();
            Check(!broke.BoxOn && broke.BoxIntensity == 0.0 && broke.Result().Render() == render && broke.Result().Outcome == Outcome.WillBroke, "switching off after the run changed the box, or the result");
        }),

        ("body: stepping past Finished keeps the world moving, the arm driven and the result frozen", () =>
        {
            using var s = new BodyPainBoxSession(OnBody, 1);
            while (!s.Finished) s.Step();
            var drained = new BodyEvent[64];
            s.DrainEvents(drained);
            string render = s.Result().Render();
            long? handOut = s.HandOutMs;
            int excursions = s.Excursions;
            var atEnd = s.Hand;
            bool moved = false;
            for (int i = 0; i < Hz; i++)
            {
                s.Step();
                moved |= s.Hand != atEnd;
            }
            Check(moved, "the world did not step after Finished");
            // Once the arm has settled (a second), the driven arm moves 0.01 to 0.03 m in the next second; with the re-drive removed it goes limp and moves 0.3 m.
            var settled = s.Hand;
            float drift = 0f;
            for (int i = 0; i < Hz; i++)
            {
                s.Step();
                drift = MathF.Max(drift, MathF.Sqrt(MathF.Pow(s.Hand.X - settled.X, 2) + MathF.Pow(s.Hand.Y - settled.Y, 2) + MathF.Pow(s.Hand.Z - settled.Z, 2)));
            }
            Check(drift < 0.08f, $"the hand moved {drift:F3} m in the second after settling: the arm is not being driven");
            Check(s.Result().Render() == render && s.HandOutMs == handOut && s.Excursions == excursions && s.DrainEvents(drained) == 0,
                "the result, hand-out, excursions or events changed after Finished");
        }),

        ("body: the run ends on the confirmed hand-out, not on the settle timeout", () =>
        {
            var r = BodyPainBox.Run(OnBody, 1);
            int outTick = Tick(r.Run.HandOutMs!.Value), holdTicks = (int)Math.Round(BodyPainBox.OutHoldSeconds * Hz);
            Check(r.Hand.Count - 1 == outTick + holdTicks - 1, $"the last step is tick {r.Hand.Count - 1}; the hand-out at tick {outTick} is confirmed at tick {outTick + holdTicks - 1}");
        }),

        ("body: before the first Step the hand reads the rest pose, outside the box", () =>
        {
            using var s = new BodyPainBoxSession(OnBody, 1);
            Check(s.TickIndex == 0 && !s.Hand.InBox, "the fresh session's hand is not the rest pose");
            Check(s.Hand == BodyPainBox.Run(OnBody with { BoxDisableAtSeconds = 0.0 }, 1).Hand[0], "the rest pose differs from the track of a box disabled at tick 0");
        }),

        ("body: events queue per tick, so draining every 1, 2, 3 or 7 steps (or through a two-slot buffer) gives the Run's flinch, break and withdrawal rows in order", () =>
        {
            var run = BodyPainBox.Run(OnBody, 1).Run;
            var rows = run.Timeline.Where(e => e.Kind is EntryKind.Flinch or EntryKind.WillBroke or EntryKind.Withdrew).Select(e => (e.TimeMs, e.Kind)).ToList();
            Check(rows.Count >= 10, $"only {rows.Count} event rows in the Run");
            List<BodyEvent> Collect(int every, int slots)
            {
                using var s = new BodyPainBoxSession(OnBody, 1);
                var got = new List<BodyEvent>();
                var buffer = new BodyEvent[slots];
                void Drain() { int n; while ((n = s.DrainEvents(buffer)) > 0) got.AddRange(buffer.Take(n)); }
                for (int i = 1; !s.Finished; i++)
                {
                    s.Step();
                    if (i % every == 0) Drain();
                }
                Drain();
                return got;
            }
            foreach (var (every, slots) in new[] { (1, 8), (2, 8), (3, 8), (7, 8), (7, 2) })
            {
                var got = Collect(every, slots);
                var expanded = new List<(long, EntryKind)>();
                foreach (var e in got)
                {
                    long ms = (long)Math.Round(e.Tick * 1000.0 / Hz);
                    if ((e.Events & Lodur.TickEvents.Flinch) != 0) expanded.Add((ms, EntryKind.Flinch));
                    if ((e.Events & Lodur.TickEvents.WillBroke) != 0) expanded.Add((ms, EntryKind.WillBroke));
                    if ((e.Events & Lodur.TickEvents.GoalChanged) != 0) expanded.Add((ms, EntryKind.Withdrew));
                }
                Check(expanded.SequenceEqual(rows), $"draining every {every} steps through {slots} slots: {expanded.Count} events against the Run's {rows.Count}, or out of order");
            }
        }),

        ("SetIntensity refuses a level that is non-finite, negative or above PainBox.MaxLevel, in the box and in the body session, and a refused call changes nothing", () =>
        {
            double[] bad = { double.PositiveInfinity, double.NegativeInfinity, double.NaN, -0.1, double.MaxValue, PainBox.MaxLevel * 1.000001 };
            var box = new PainBox(Default, new SplitMix64(1));
            foreach (double level in bad)
            {
                bool threw = false;
                try { box.Level = level; } catch (ArgumentOutOfRangeException) { threw = true; }
                Check(threw && box.Level == Default.BoxIntensity, $"PainBox.Level = {level}: threw {threw}, level now {box.Level}");
                using var s = new BodyPainBoxSession(OnBody, 1);
                threw = false;
                try { s.SetIntensity(level); } catch (ArgumentOutOfRangeException) { threw = true; }
                Check(threw, $"SetIntensity({level}) was accepted");
            }
            box.Level = 0.0;
            box.Level = PainBox.MaxLevel;
            bool built = false;
            try { PainBoxSimulation.Run(Default with { BoxIntensity = double.MaxValue }, 1); built = true; } catch (ArgumentOutOfRangeException) { }
            Check(!built, "a session was built with BoxIntensity = double.MaxValue");
            var refused = RunLive(OnBody, 1, s =>
            {
                if (s.TickIndex != 0) return;
                foreach (double level in bad)
                {
                    try { s.SetIntensity(level); } catch (ArgumentOutOfRangeException) { }
                }
            });
            SameRun(BodyPainBox.Run(OnBody, 1), refused, "refused intensities");
        }),

        ("PainBox treats BoxRampSeconds == 0 as instant full intensity without NaN and refuses negative or non-finite values", () =>
        {
            var instant = new PainBox(Default with { BoxRampSeconds = 0.0, BoxNoise = 0.0 }, new SplitMix64(1));
            var stim = new Lodur.BoxStimulus(0f, 0f, 0f, 1f, 1f, 1f);
            instant.Write(0, ref stim);
            Check(double.IsFinite(stim.Intensity) && stim.Intensity == Default.BoxIntensity,
                $"tick 0 with BoxRampSeconds=0 produced intensity {stim.Intensity}");

            foreach (double bad in new[] { -0.1, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            {
                bool threw = false;
                try { _ = new PainBox(Default with { BoxRampSeconds = bad }, new SplitMix64(1)); }
                catch (ArgumentOutOfRangeException) { threw = true; }
                Check(threw, $"BoxRampSeconds = {bad} was accepted");
            }
        }),

        ("body: draining through a buffer smaller than the queue returns a full buffer and keeps the rest, in order", () =>
        {
            using var s = new BodyPainBoxSession(OnBody, 1);
            while (!s.Finished) s.Step();
            var all = new BodyEvent[64];
            int total;
            using (var t = new BodyPainBoxSession(OnBody, 1))
            {
                while (!t.Finished) t.Step();
                total = t.DrainEvents(all);
            }
            Check(total >= 10, $"only {total} events pending");
            var small = new BodyEvent[3];
            var got = new List<BodyEvent>();
            int n = s.DrainEvents(small);
            Check(n == 3, $"the first drain of {total} pending events through 3 slots wrote {n}");
            got.AddRange(small.Take(n));
            while ((n = s.DrainEvents(small)) > 0)
            {
                Check(n == 3 || got.Count + n == total, $"a drain wrote {n} with {total - got.Count} pending");
                got.AddRange(small.Take(n));
            }
            Check(got.Count == total && got.SequenceEqual(all.Take(total)), $"drained {got.Count} of {total}, or out of order");
        }),

        ("body: after Dispose every member throws ObjectDisposedException and a second Dispose does nothing", () =>
        {
            var s = new BodyPainBoxSession(OnBody, 1);
            s.Step();
            s.Dispose();
            s.Dispose();
            var members = new (string Name, Action Call)[]
            {
                ("Step", () => s.Step()), ("Hand", () => _ = s.Hand), ("Result", () => s.Result()), ("SetIntensity", () => s.SetIntensity(0.5)),
                ("SwitchOff", () => s.SwitchOff()), ("DrainEvents", () => s.DrainEvents(new BodyEvent[4])), ("View", () => _ = s.View),
                ("Finished", () => _ = s.Finished), ("TickIndex", () => _ = s.TickIndex), ("Excursions", () => _ = s.Excursions),
                ("HandOutMs", () => _ = s.HandOutMs), ("BoxIntensity", () => _ = s.BoxIntensity), ("Pain", () => _ = s.Pain),
                ("Chamber", () => _ = s.Chamber), ("BoxOn", () => _ = s.BoxOn), ("Strain", () => _ = s.Strain), ("Resolve", () => _ = s.Resolve), ("Goal", () => _ = s.Goal),
            };
            foreach (var (name, call) in members)
            {
                bool threw = false;
                try { call(); } catch (ObjectDisposedException) { threw = true; }
                Check(threw, $"{name} did not throw after Dispose");
            }
        }),

        ("the seed's trait multiplies the caller's nerve gain and drain trait instead of replacing them", () =>
        {
            Check(PainBoxSimulation.Run(Default with { Nerve = new Lodur.NerveParameters { Gain = 0.0 }, MaxSeconds = 20.0 }, 1).Outcome == Outcome.Endured, "gain 0 should leave no pain");
            long Break(double gain) => PainBoxSimulation.Run(Default with { Nerve = new Lodur.NerveParameters { Gain = gain } }, 1).TimeToBreakMs ?? long.MaxValue;
            Check(Break(2.0) < PainBoxSimulation.Run(Default, 1).TimeToBreakMs, "a caller's nerve gain of 2 did not shorten the break");
            long Drain(double d) => PainBoxSimulation.Run(Default with { Drive = new Lodur.DriveParameters { DrainTrait = d } }, 1).TimeToBreakMs ?? long.MaxValue;
            Check(Drain(2.0) < Drain(1.0) && Drain(1.0) == 14730, "a caller's drain trait did not scale the drain");
        }),

        ("CLI run is deterministic and sweep reports a break-time line", () =>
        {
            string Run(params string[] a) { var w = new StringWriter(); BadDay.Cli.Program.Execute(a, w); return w.ToString(); }
            Check(Run("run", "--seed", "9") == Run("run", "--seed", "9"), "CLI output differs between runs");
            Check(Run("run", "--seed", "1").Contains("will broke at 14730 ms"), "CLI summary missing break time");
            Check(Run("sweep", "--seed", "1", "--count", "5").Contains("time to break min/median/max ms:"), "no sweep summary");
            bool threw = false;
            try { Run("run"); } catch (ArgumentException) { threw = true; }
            Check(threw, "missing --seed should be rejected");
            threw = false;
            try { Run("run", "--seed", "1", "--pull", "0.3"); } catch (ArgumentException) { threw = true; }
            Check(threw, "the chamber takes --pay, not --pull");
            Check(Run("run", "--seed", "5", "--pay", "20") != Run("run", "--seed", "5", "--pay", "400"), "--pay changed nothing");
        }),

        ("plan prints the seated puppet's 19 parts and 18 joints as JSON, and PartOf claims exactly the parts' stable ids", () =>
        {
            var w = new StringWriter();
            Check(BadDay.Cli.Program.Execute(new[] { "plan" }, w) == 0, "plan did not succeed");
            using var json = System.Text.Json.JsonDocument.Parse(w.ToString());
            var plan = SeatedPuppet.Plan;
            var parts = json.RootElement.GetProperty("parts");
            var joints = json.RootElement.GetProperty("joints");
            Check(parts.GetArrayLength() == 19 && joints.GetArrayLength() == 18, $"plan has {parts.GetArrayLength()} parts and {joints.GetArrayLength()} joints");
            var neck = joints.EnumerateArray().Single(j => j.GetProperty("label").GetString() == "Neck").GetProperty("anchor");
            var want = plan.Joints[plan.JointIndex("Neck")].Anchor;
            Check(neck[1].GetSingle() == want.Y && neck[0].GetSingle() == want.X && neck[2].GetSingle() == want.Z, "the neck anchor is not the plan's");
            for (ulong id = 0; id < SeatedPuppet.FirstStableId + 25; id++)
            {
                bool part = id >= SeatedPuppet.FirstStableId && id < SeatedPuppet.FirstStableId + 19;
                var owner = SeatedPuppet.PartOf(id);
                Check(part ? owner == (int)(id - SeatedPuppet.FirstStableId) : owner is null, $"PartOf({id}) is {owner}");
            }
        }),

        ("office: a stressor is silent before its onset, on for its duration, and back every period", () =>
        {
            var printer = Cause.Office.Stressors.Single(s => s.Id == "printer"); // 5 s on, 8 s period, 1 s long, 0.25
            double V(double seconds) => printer.Value((long)Math.Round(seconds * 100), 0.01, 0.0);
            Check(V(4.99) == 0.0 && V(5.0) == 0.25 && V(5.99) == 0.25 && V(6.0) == 0.0, "first burst is not [5 s, 6 s)");
            Check(V(12.99) == 0.0 && V(13.0) == 0.25 && V(13.99) == 0.25 && V(14.0) == 0.0, "second burst is not [13 s, 14 s)");
            var once = printer with { PeriodSeconds = null };
            Check(once.Value(1300, 0.01, 0.0) == 0.0 && once.Value(500, 0.01, 0.0) == 0.25, "a stressor with no period repeated");
            var ramped = printer with { RampSeconds = 0.5 };
            Check(ramped.Value(525, 0.01, 0.0) == 0.125 && ramped.Value(560, 0.01, 0.0) == 0.25, "the ramp does not rise over its seconds");
        }),

        ("office: the setting holds the emitters and no schedule, the cause refers to them by id", () =>
        {
            var ids = Setting.Office.Emitters.Select(e => e.Id).ToHashSet();
            Check(Cause.Office.Stressors.All(s => ids.Contains(s.EmitterId)), "a stressor names an emitter the setting lacks");
            Check(Setting.Office.Emitters.All(e => e.Emitter.Intensity == 0.0), "the setting carries an intensity");
            Check(Character.OfficeFella.Senses.Threshold == 0.05 && Character.OfficeFella.Senses.SensitisationGrowth == 0.0 && Character.OfficeFella.Senses.ConductionDelaySeconds == 0.0,
                "Office Fella does not carry his own sense parameters");
        }),

        ("office: the same seed gives the same bytes, and sessions stepped in turn equal each run alone", () =>
        {
            var p = new StressParameters();
            Check(Office(p, 1).Render() == Office(p, 1).Render(), "rendered timelines differ");
            var a = NewOffice(p, 1);
            var b = NewOffice(p, 2);
            while (a.TickIndex < OfficeSeconds / p.TickSeconds)
            {
                Step(a);
                Step(b);
            }
            Check(a.Result().Render() == Office(p, 1).Render() && b.Result().Render() == Office(p, 2).Render(), "stepped sessions differ from runs alone");
        }),

        ("office: an empty cause gives no load, resolve 1 on every row, and the run endures", () =>
        {
            var r = Office(new StressParameters { Cause = Cause.Office with { Stressors = Array.Empty<Stressor>() } }, 1);
            Check(r.Outcome == Outcome.Endured && r.TimeToBreakMs is null && r.EndMs == 180000, $"outcome {r.Outcome} at {r.EndMs}");
            Check(r.Timeline.All(e => e.Load == 0.0 && e.Arousal == 0.0 && e.Resolve == 1.0), "an empty office loaded the character");
        }),

        ("office tuning [P]: seeds 1..50, at least 80% break within 180 s, and p10 and p90 break times differ by more than 20%", () =>
        {
            var sweep = StressSweep.Run(new StressParameters(), 1, 50, OfficeSeconds);
            Check(sweep.Broke >= 40, $"only {sweep.Broke} of 50 broke");
            var b = sweep.Results.Where(r => r.TimeToBreakMs.HasValue).Select(r => (double)r.TimeToBreakMs!.Value).OrderBy(x => x).ToArray();
            double p10 = b[(int)(b.Length * 0.1)], p90 = b[(int)(b.Length * 0.9)];
            Check((p90 - p10) / p10 > 0.2, $"p10 {p10} and p90 {p90} ms differ by under 20%");
        }),

        ("office: the break sits near 90 s at pull 0.6 with the office sense nerve, and Lodur's default nerve breaks later", () =>
        {
            long own = MedianBreak(new StressParameters(), 1, 20);
            long lodurDefault = MedianBreak(new StressParameters { Character = Character.OfficeFella with { Senses = new Lodur.NerveParameters() } }, 1, 20);
            Check(own is > 75000 and < 100000, $"median break {own} ms");
            Check(lodurDefault > own * 1.05, $"default nerve breaks at {lodurDefault} ms, office nerve at {own} ms");
        }),

        ("office: monotone in load: scale 1.5 breaks no later, and removing any stressor breaks no sooner", () =>
        {
            var p = new StressParameters();
            long baseline = MedianBreak(p, 1, 20);
            Check(MedianBreak(p with { Cause = p.Cause.Scaled(1.5) }, 1, 20) <= baseline, "scale 1.5 lengthened the median break");
            foreach (var s in p.Cause.Stressors)
            {
                long without = MedianBreak(p with { Cause = p.Cause.Without(s.Id) }, 1, 20);
                Check(without >= baseline, $"removing {s.Id} shortened the median break ({without} < {baseline})");
            }
        }),

        ("office: silencing is the player lever: the silenced emitter writes nothing from that tick, one Silenced row is logged, and the median break comes later", () =>
        {
            var p = new StressParameters();
            long baseline = MedianBreak(p, 1, 20);
            Check(MedianBreak(p, 1, 20, new SilenceCommand("printer", 20)) > baseline, "silencing the printer at 20 s did not delay the median break");

            var silenced = NewOffice(p, 1);
            var control = NewOffice(p, 1);
            while (silenced.TickIndex < 2000) { Step(silenced); Step(control); }
            silenced.Silence("printer");
            silenced.Silence("printer"); // again: no second row
            bool controlSounded = false;
            while (silenced.TickIndex < 4000)
            {
                Step(silenced); Step(control);
                controlSounded |= control.Emitters[0].Intensity > 0.0;
                Check(silenced.Emitters[0].Intensity == 0.0, $"the silenced printer wrote {silenced.Emitters[0].Intensity} at tick {silenced.TickIndex}");
                // The draws never depend on state: silencing the printer leaves every other stressor's jitter, hence its intensity, as it was.
                for (int e = 1; e < silenced.Emitters.Length; e++)
                    Check(silenced.Emitters[e].Intensity == control.Emitters[e].Intensity, $"silencing the printer changed emitter {e} at tick {silenced.TickIndex}");
            }
            Check(controlSounded, "the control printer never sounded, so the check proved nothing");
            var rows = silenced.Result().Timeline.Where(e => e.Kind == StressEntryKind.Silenced).ToArray();
            Check(rows.Length == 1 && rows[0].TimeMs == 20000, "expected exactly one Silenced row at 20000 ms");
            bool threw = false;
            try { silenced.Silence("no-such-stressor"); } catch (ArgumentException) { threw = true; }
            Check(threw, "an unknown stressor id was accepted");
        }),

        ("office: an emitter takes the largest of its unsilenced stressors, not their sum", () =>
        {
            var weak = new Stressor("weak", "printer", 0, 0, null, 10, 0.2, 0);
            var strong = new Stressor("strong", "printer", 0, 0, null, 10, 0.35, 0);
            var s = NewOffice(new StressParameters { Cause = Cause.Office with { Stressors = new[] { weak, strong } } }, 1);
            Step(s);
            Check(s.Emitters[0].Intensity == 0.35, $"two stressors gave {s.Emitters[0].Intensity}, not the larger 0.35");
            s.Silence("strong");
            Step(s);
            Check(s.Emitters[0].Intensity == 0.2, $"with the strong one silenced the emitter gave {s.Emitters[0].Intensity}, not 0.2");
        }),

        ("office: a stressor naming an emitter the setting lacks is refused before any tick", () =>
        {
            var p = new StressParameters { Cause = Cause.Office with { Stressors = new[] { new Stressor("x", "nowhere", 0, 0, null, 1, 0.5, 0) } } };
            bool threw = false;
            try { NewOffice(p, 1); } catch (ArgumentException) { threw = true; }
            Check(threw, "an unknown emitter id was accepted");
        }),

        ("office: after one 10 s burst resolve does not rise while arousal is at or above the threshold, then it rises", () =>
        {
            var burst = new Stressor("burst", "printer", 0, 0, null, 10, 0.5, 0);
            var p = new StressParameters { Cause = Cause.Office with { Stressors = new[] { burst } } };
            var s = NewOffice(p, 1);
            double gate = p.Drive.ResolveRecoversBelowArousal, prev = 1.0, lowest = 1.0;
            int heldDown = 0, rose = 0;
            while (s.TickIndex < 120.0 / p.TickSeconds)
            {
                Step(s);
                var d = s.Actor.Drive;
                if (d.Arousal >= gate)
                {
                    Check(d.Resolve <= prev, $"resolve rose to {d.Resolve} at tick {s.TickIndex} with arousal {d.Arousal}");
                    if (d.Resolve < 1.0) heldDown++;
                }
                else if (d.Resolve > prev) rose++;
                lowest = Math.Min(lowest, d.Resolve);
                prev = d.Resolve;
            }
            Check(heldDown > 1000, "arousal never held the gate shut, so the check proved nothing");
            Check(rose > 1000 && prev > lowest + 0.001, "resolve never recovered once the room was quiet");
            Check(s.Result().Outcome == Outcome.Endured, "the burst broke the will");
        }),

        ("office: the stress column is the arousal column on every rendered row, through the rage and the calm too (the bar shows arousal, never 1 - resolve)", () =>
        {
            foreach (ulong seed in new ulong[] { 1, 3 })
            {
                var lines = Office(new StressParameters(), seed).Render().Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).ToArray();
                Check(lines.Length > 10, "too few rows");
                bool apart = false;
                foreach (var line in lines)
                {
                    var f = line.Split(' ');
                    Check(f.Length == 10 && f[8] == f[6], $"row '{line}'");
                    apart |= Math.Abs(double.Parse(f[8], System.Globalization.CultureInfo.InvariantCulture) - (1.0 - double.Parse(f[7], System.Globalization.CultureInfo.InvariantCulture))) > 0.05;
                }
                Check(apart, "arousal never differed from 1 - resolve, so the check proved nothing");
            }
        }),

        ("office calm tail: arousal on the calm row starts from where the rage left it, falls without rising to exactly 0 by CalmFadeSeconds and stays 0 to the end, while the stressors keep sounding", () =>
        {
            var p = new StressParameters { SampleEverySeconds = 0.1 };
            int sounding = 0, loaded = 0;
            for (ulong seed = 1; seed <= 20; seed++)
            {
                var r = Office(p, seed);
                var calm = r.Timeline.Single(e => e.Kind == StressEntryKind.GoalChanged && e.Goal == OfficeGoal.Calm);
                var rageLast = r.Timeline.Last(e => e.TimeMs < calm.TimeMs);
                Check(rageLast.Arousal > 0.0 && Math.Abs(calm.Arousal - rageLast.Arousal) < 0.1 * rageLast.Arousal, $"seed {seed}: arousal on the calm row is {calm.Arousal}, the rage's last was {rageLast.Arousal}; calm did not start from where the rage left it");
                var tail = r.Timeline.Where(e => e.TimeMs >= calm.TimeMs).ToList();
                for (int i = 1; i < tail.Count; i++) Check(tail[i].Arousal <= tail[i - 1].Arousal, $"seed {seed}: arousal rose at {tail[i].TimeMs} ms");
                var mid = tail.First(e => e.TimeMs >= calm.TimeMs + 2500);
                Check(mid.Arousal > 0.0, $"seed {seed}: arousal was already {mid.Arousal} at 2.5 s into calm; the fade is a hard cut");
                // The fade is 3 s by the ruling's "a few seconds", written out here rather than read back from CalmFadeSeconds: a fade of 2.6 s is already 0 at 2.8 s, one of 3.9 s is not yet 0 at 3.0 s.
                Check(tail.First(e => e.TimeMs >= calm.TimeMs + 2800).Arousal > 0.0, $"seed {seed}: arousal already 0 at 2.8 s into calm");
                var after = tail.Where(e => e.TimeMs >= calm.TimeMs + 3000).ToList();
                Check(after.Count > 40 && after.All(e => e.Arousal == 0.0), $"seed {seed}: arousal not exactly 0 from 3 s after calm to the end");
                // His senses fade with it: load is 0 from a tick past the fade's end (Sense reads the gain a tick late), and some of the load is still there a second in.
                Check(tail.Where(e => e.TimeMs >= calm.TimeMs + 3100).All(e => e.Load == 0.0), $"seed {seed}: load above 0 after the fade");
                if (tail.Any(e => e.TimeMs >= calm.TimeMs + 500 && e.TimeMs <= calm.TimeMs + 1500 && e.Load > 0.0)) loaded++;
                if (after.Any(e => e.Audio > 0.0 || e.Visual > 0.0 || e.Interrupt > 0.0)) sounding++;
            }
            // The stressors are periodic and some seeds have a quiet 5 s window after the fade; across the seeds the office does keep sounding, so calm silenced his senses and not the office.
            Check(sounding >= 19, $"stressors sounded after the fade on only {sounding} of 20 seeds");
            // A hard cut or a gain that goes to 0 at once leaves no load in the fade's first second; a fade carries it on 10 of seeds 1..20 (the rest have no stressor sounding then).
            Check(loaded >= 10, $"load was above 0 in the first 1.5 s of calm on only {loaded} of 20 seeds");
        }),

        ("pain box parity: sweep --seed 1 --count 20 hashes to the output before rung 4, and run --seed 1 does too once the break row's goal reads Withdraw as it then did", () =>
        {
            string Out(params string[] a)
            {
                var w = new StringWriter();
                BadDay.Cli.Program.Execute(a, w);
                return w.ToString().Replace("\r\n", "\n");
            }
            string Hash(string s) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
            Check(Hash(Out("sweep", "--seed", "1", "--count", "20")) == "2cc88f9ffbbf301b8264c0be600edb34b21a3b572f927ed96ea49eda20dc73db", "sweep --seed 1 --count 20 changed");
            var run = Out("run", "--seed", "1").Split('\n');
            int row = Array.FindIndex(run, l => l.Contains(" WillBroke "));
            Check(row > 0 && run[row].EndsWith(" HoldHand"), "the break row should read HoldHand, the goal in force");
            run[row] = run[row][..^" HoldHand".Length] + " Withdraw";
            Check(Hash(string.Join('\n', run)) == "a3a800612f1e610deb8c648ea74a0a3e2f4639541a46d92af0d1bcfbdd8cfb45", "run --seed 1 differs from the pre-rung-4 output in more than the break row's goal");
        }),

        ("office CLI: office runs a timeline with the stress label, --silence repeats, office-sweep summarises", () =>
        {
            string Run(params string[] a) { var w = new StringWriter(); BadDay.Cli.Program.Execute(a, w); return w.ToString(); }
            var plain = Run("office", "--seed", "1");
            Check(plain == Run("office", "--seed", "1"), "office output differs between runs");
            Check(plain.Contains("stress (arousal)") && plain.Contains("time_ms kind audio visual interrupt load arousal resolve stress goal"), "no label or header");
            Check(plain.Contains("will broke at"), "seed 1 should break at the default settings");
            var quiet = Run("office", "--seed", "1", "--silence", "printer@0", "--silence", "desk-phone@0");
            var silencedLines = quiet.Split('\n').Where(l => l.Contains(" Silenced ")).ToArray();
            Check(silencedLines.Length == 2, "two --silence options should give two Silenced rows");
            Check(silencedLines.Any(l => l.EndsWith(" printer")) && silencedLines.Any(l => l.EndsWith(" desk-phone")), "Silenced rows should name the silenced stressor");
            Check(Run("office", "--seed", "1", "--scale", "0").Contains("will held to 180000 ms"), "--scale 0 should be a quiet office");
            Check(Run("office", "--seed", "1", "--pull", "1").Contains("will held to"), "--pull 1 never drains");
            Check(Run("office-sweep", "--seed", "1", "--count", "5").Contains("min resolve of endured runs:"), "no sweep summary");
            foreach (var bad in new[] { new[] { "office" }, new[] { "office", "--seed", "1", "--silence", "printer" }, new[] { "office", "--seed", "1", "--silence", "nope@1" }, new[] { "office-sweep", "--seed", "1", "--body" }, new[] { "office", "--seed", "1", "--body", "--silence", "printer@1" }, new[] { "office", "--seed", "1", "--pay", "5" } })
            {
                bool threw = false;
                try { Run(bad); } catch (ArgumentException) { threw = true; }
                Check(threw, $"'{string.Join(' ', bad)}' should be rejected");
            }
        }),

        ("office --body: a break whose rage --max clipped is reported as clipped, not as a will that held", () =>
        {
            var w = new StringWriter();
            BadDay.Cli.Program.Execute(new[] { "office", "--seed", "1", "--max", "83.4", "--body" }, w);
            var text = w.ToString();
            Check(text.Contains("will broke at 83358 ms") && text.Contains("--max") && !text.Contains("the will held"), $"clipped run reads: {text.Split((char)10, StringSplitOptions.RemoveEmptyEntries)[^1]}");
        }),

        ("office: a silence at S seconds lands on the tick S falls on: exactly, rounded to nearest, never early or late", () =>
        {
            long SilencedAt(double seconds) =>
                Office(new StressParameters(), 1, new SilenceCommand("printer", seconds)).Timeline.Single(e => e.Kind == StressEntryKind.Silenced).TimeMs;
            Check(SilencedAt(0.0) == 0, $"a silence at 0 s landed at {SilencedAt(0.0)} ms");
            Check(SilencedAt(20.0) == 20000, $"a silence at 20 s landed at {SilencedAt(20.0)} ms");
            Check(SilencedAt(20.004) == 20000, $"a silence at 20.004 s landed at {SilencedAt(20.004)} ms");
            Check(SilencedAt(20.006) == 20010, $"a silence at 20.006 s landed at {SilencedAt(20.006)} ms");
        }),

        ("office: an emitter takes the largest of its stressors whichever one is listed last", () =>
        {
            var weak = new Stressor("weak", "printer", 0, 0, null, 10, 0.2, 0);
            var strong = new Stressor("strong", "printer", 0, 0, null, 10, 0.35, 0);
            var s = NewOffice(new StressParameters { Cause = Cause.Office with { Stressors = new[] { strong, weak } } }, 1);
            Step(s);
            Check(s.Emitters[0].Intensity == 0.35, $"with the strong stressor first the emitter gave {s.Emitters[0].Intensity}, not 0.35");
            s.Silence("strong");
            Step(s);
            Check(s.Emitters[0].Intensity == 0.2, $"with the strong one silenced the emitter gave {s.Emitters[0].Intensity}, not 0.2");
        }),

        ("office: the seed's first draw is the senses' gain trait and its second the resolve-drain trait", () =>
        {
            var steady = Cause.Office with { Stressors = Cause.Office.Stressors.Select(s => s with { Jitter = 0.0 }).ToArray() };
            var p = new StressParameters { SampleEverySeconds = 0.1, Cause = steady };
            for (ulong seed = 1; seed <= 3; seed++)
            {
                var rng = new SplitMix64(seed);
                double gain = 1.0 + p.TraitJitter * rng.NextSigned();
                double drain = 1.0 + p.TraitJitter * rng.NextSigned();
                var spelledOut = p with
                {
                    TraitJitter = 0.0,
                    Character = p.Character with { Senses = p.Character.Senses with { Gain = p.Character.Senses.Gain * gain } },
                    Drive = p.Drive with { DrainTrait = p.Drive.DrainTrait * drain },
                };
                Check(Office(p, seed).Render() == Office(spelledOut, seed).Render(), $"seed {seed}: the traits are not the first two draws, gain then drain");
            }
        }),

        ("office golden [P]: the rows up to the break are rung 3's bytes, the 50-seed sweep ends in its captured line, and the run's own bytes are captured (re-captured with the arc, again for the 8 s settle, and again for the arousal bar, and again when the session lost its end: the old run's bytes are the first 109 lines, then 77 more rows to the 180 s horizon)", () =>
        {
            string Out(params string[] a)
            {
                var w = new StringWriter();
                BadDay.Cli.Program.Execute(a, w);
                return w.ToString().Replace("\r\n", "\n");
            }
            string Hash(string s) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
            var lines = Out("office", "--seed", "1").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
            int brk = lines.FindIndex(l => l.Contains(" WillBroke "));
            // Rung 3 ended at the break and named its goals HoldHand and Withdraw; what it printed up to there is what this prints, goal column aside.
            // The stress column was 1 - resolve then, and is arousal now: each row gets its old column back, in the same format.
            var rung3 = new List<string> { "Bad day at the office, rung 3 (stress = 1 - resolve, \"lost composure\")", lines[1] };
            for (int i = 2; i <= brk; i++)
            {
                var f = lines[i].Replace(" KeepComposure", i == brk ? " Withdraw" : " HoldHand").Split(' ');
                f[8] = (1.0 - double.Parse(f[7], System.Globalization.CultureInfo.InvariantCulture)).ToString("F3", System.Globalization.CultureInfo.InvariantCulture);
                rung3.Add(string.Join(' ', f));
            }
            rung3.Add(lines[^1]);
            Check(Hash(string.Join('\n', rung3) + "\n") == "66098b69834c3c8b5e5b694f0059b8ed566e31d332f36be7e57baf70ae650823", "the office's rows up to the break differ from rung 3's");
            Check(Hash(string.Join('\n', lines) + "\n") == "fd36bb482a2aa8ae2f8992686016e1bfbc21c3db0e7ecc51cab574f4b617b606", $"office --seed 1 changed: {Hash(string.Join('\n', lines) + "\n")}");
            var last = Out("office-sweep", "--seed", "1", "--count", "50").TrimEnd('\n').Split('\n')[^1];
            Check(last == "runs 50: broke 50, endured 0; time to break min/median/max ms: 72670/86570/113420; min resolve of endured runs: -", $"sweep line changed: {last}");
        }),

        ("office arc: the snap, then a rage on a refilled will, a second break 5-20 s later, and calm for good: every switch 100 ms after its break, and nothing changes after calm to the 180 s horizon", () =>
        {
            for (ulong seed = 1; seed <= 20; seed++)
            {
                var r = Office(new StressParameters(), seed);
                var breaks = r.Timeline.Where(e => e.Kind == StressEntryKind.WillBroke).ToList();
                var switches = r.Timeline.Where(e => e.Kind == StressEntryKind.GoalChanged).ToList();
                Check(breaks.Count == 2 && switches.Count == 2, $"seed {seed}: {breaks.Count} breaks and {switches.Count} switches, wanted 2 and 2");
                var rage = switches[0];
                var calm = switches[1];
                Check(breaks[0].TimeMs == r.TimeToBreakMs, $"seed {seed}: the time to break is not the first break");
                Check(rage.Goal == OfficeGoal.Rage && rage.TimeMs - breaks[0].TimeMs == 100 && rage.Resolve == 1.0, $"seed {seed}: the rage row is {rage.Goal} {rage.TimeMs - breaks[0].TimeMs} ms after the snap with resolve {rage.Resolve}");
                long lasted = breaks[1].TimeMs - breaks[0].TimeMs;
                Check(lasted >= 5000 && lasted <= 20000, $"seed {seed}: the second break came {lasted} ms after the snap");
                Check(calm.Goal == OfficeGoal.Calm && calm.TimeMs - breaks[1].TimeMs == 100, $"seed {seed}: the calm row is {calm.Goal} {calm.TimeMs - breaks[1].TimeMs} ms after the second break");
                Check(r.Timeline.Where(e => e.TimeMs < rage.TimeMs).All(e => e.Goal == OfficeGoal.KeepComposure), $"seed {seed}: a row before the rage is not KeepComposure");
                Check(r.Timeline.Where(e => e.TimeMs >= rage.TimeMs && e.TimeMs < calm.TimeMs).All(e => e.Goal == OfficeGoal.Rage), $"seed {seed}: a row in the rage is not Rage");
                Check(r.Timeline.Where(e => e.TimeMs >= calm.TimeMs).All(e => e.Goal == OfficeGoal.Calm), $"seed {seed}: a row from calm on is not Calm");
                Check(r.Outcome == Outcome.WillBroke && r.EndMs == 180000, $"seed {seed}: outcome {r.Outcome}, read at {r.EndMs}, calm was at {calm.TimeMs}");
            }
        }),

        ("office rage onset: the rage is involuntary for RageOnsetSeconds, so it costs no will in that first second and drains at RageEffort after it", () =>
        {
            double ResolveAfter(StressParameters p, long afterMs)
            {
                var r = Office(p with { SampleEverySeconds = 0.1 }, 1);
                long rageMs = r.Timeline.First(e => e.Kind == StressEntryKind.GoalChanged && e.Goal == OfficeGoal.Rage).TimeMs;
                return r.Timeline.First(e => e.Kind == StressEntryKind.Sample && e.TimeMs >= rageMs + afterMs).Resolve;
            }
            var costly = new StressParameters { RageEffort = 0.5 };
            double onsetEnd = ResolveAfter(costly, 900), later = ResolveAfter(costly, 1900), noOnset = ResolveAfter(costly with { RageOnsetSeconds = 0.0 }, 900);
            Check(onsetEnd > 0.8, $"resolve {onsetEnd:F3} at 0.9 s into a rage with a 1 s onset: the onset cost will");
            Check(later < onsetEnd - 0.35, $"resolve {later:F3} at 1.9 s, {onsetEnd:F3} at 0.9 s: the rage did not start costing after the onset");
            Check(noOnset < 0.65, $"resolve {noOnset:F3} at 0.9 s into a rage with no onset: it should already be paying");
        }),

        ("office --body summary: the rage line names its span and how it ended (to calm, or clipped by --max), and a break clipped before the rage says so", () =>
        {
            string Out(params string[] a)
            {
                var w = new StringWriter();
                BadDay.Cli.Program.Execute(a, w);
                return w.ToString().Replace("\r\n", "\n");
            }
            string Rage(string o) => o.Split('\n').First(l => l.StartsWith("rage from ") || l.StartsWith("the will broke") || l.StartsWith("no rage"));
            string full = Rage(Out("office", "--seed", "1", "--body"));
            Check(full.StartsWith("rage from 83458 ms for 11.3 s (to calm at 94717 ms); strikes "), $"full run: {full}");
            string clipped = Rage(Out("office", "--seed", "1", "--body", "--max", "90"));
            Check(clipped.StartsWith("rage from 83458 ms for 6.5 s (clipped by --max, no calm); strikes "), $"clipped in the rage: {clipped}");
            string early = Rage(Out("office", "--seed", "1", "--body", "--max", "83.4"));
            Check(early.Contains("before the rage took over"), $"clipped before the rage: {early}");
        }),

        ("office calm is terminal: after the Calm row the goal never changes again to the 180 s horizon, with the senses still pressing", () =>
        {
            // Calm's fade is longer than the run here, so his senses stay open and the load keeps pressing for all 180 s. A default calm silences them: since that ruling no public path
            // breaks the will a third time after calm (its mend needs arousal under 0.1, which only the quiet fade gives, and the quiet has no load), so "whatever the mending will does" is not yet reached.
            var Bursty = Cause.Office with { Stressors = new[] { new Stressor("printer", "printer", 5.0, 0.0, 100.0, 40.0, 1.0, 0.0) } };
            for (ulong seed = 1; seed <= 5; seed++)
            {
                var r = Office(new StressParameters { Cause = Bursty, CalmFadeSeconds = 1.0e6 }, seed);
                var calm = r.Timeline.Single(e => e.Kind == StressEntryKind.GoalChanged && e.Goal == OfficeGoal.Calm);
                Check(r.EndMs == 180000, $"seed {seed}: ended at {r.EndMs}");
                Check(r.Timeline.Count(e => e.Kind == StressEntryKind.GoalChanged) == 2, $"seed {seed}: a goal changed after calm");
                Check(r.Timeline.Where(e => e.TimeMs >= calm.TimeMs).All(e => e.Goal == OfficeGoal.Calm), $"seed {seed}: the goal column left Calm");
                Check(r.Timeline.Where(e => e.TimeMs >= calm.TimeMs + 5000).Any(e => e.Load > 0.0), $"seed {seed}: no load after calm; the test no longer presses on the goal");
            }
        }),

        ("office calm is terminal on the shipped calm: over a full-length run the goal never leaves Calm, though his will mends in the quiet", () =>
        {
            // The default fade, so the senses are silenced as shipped, and the run read at the 180 s horizon. With no load his arousal stays 0 and resolve mends from 0:
            // a calm that gated on a mended will would be lost here, which the open-senses test above cannot reach.
            for (ulong seed = 1; seed <= 3; seed++)
            {
                var r = Office(new StressParameters(), seed);
                var calm = r.Timeline.Single(e => e.Kind == StressEntryKind.GoalChanged && e.Goal == OfficeGoal.Calm);
                Check(r.EndMs == 180000, $"seed {seed}: ended at {r.EndMs}");
                Check(r.Timeline.Count(e => e.Kind == StressEntryKind.GoalChanged) == 2, $"seed {seed}: a goal changed after calm");
                Check(r.Timeline.Where(e => e.TimeMs >= calm.TimeMs).All(e => e.Goal == OfficeGoal.Calm), $"seed {seed}: the goal column left Calm");
                Check(r.Timeline.Where(e => e.TimeMs >= calm.TimeMs).Max(e => e.Resolve) > 0.05, $"seed {seed}: his will never mended after calm; the test no longer reaches the mend");
            }
        }),

        ("office has no end of its own: the session ticks on past the break and the calm to 600 s, its result is read at the latest tick, and no row says Endured", () =>
        {
            var s = NewOffice(new StressParameters(), 1);
            while (s.TickIndex < 60000) Step(s);
            var r = s.Result();
            Check(r.Outcome == Outcome.WillBroke && r.EndMs == 600000, $"outcome {r.Outcome}, read at {r.EndMs} ms");
            Check(r.Timeline.Count(e => e.Kind == StressEntryKind.GoalChanged) == 2 && r.Timeline.Where(e => e.Kind == StressEntryKind.Sample).Max(e => e.TimeMs) >= 599000, "the session stopped logging");
            Check(r.Timeline[^1].Goal == OfficeGoal.Calm, "the office left calm after its break");
            Check(r.Timeline.All(e => e.Goal != OfficeGoal.Clutch && e.Goal != OfficeGoal.Thrash), "the headless office, which breathes freely, clutched or thrashed");
        }),

        ("office rage: a will that holds never switches, and the job's pull is the composure goal's alone", () =>
        {
            var quiet = Office(new StressParameters { Cause = Cause.Office with { Stressors = Array.Empty<Stressor>() } }, 1);
            Check(quiet.Timeline.All(e => e.Kind != StressEntryKind.GoalChanged && e.Goal == OfficeGoal.KeepComposure), "a will that held switched goals");
            var p = new StressParameters();
            var brain = OfficeBrain.Build(p, OfficePoses.Identity);
            Check(brain.Goals[OfficeBrain.ComposureIndex].Pull == p.Cause.ObjectivePull && brain.Goals[OfficeBrain.RageIndex].Pull == 0.0, "the pulls are not the cause's and zero");
        }),

        ("office brain data: clutch and thrash: priorities thrash > clutch > calm > rage > composure, the two gates, both involuntary throughout", () =>
        {
            var p = new StressParameters();
            var g = OfficeBrain.Build(p, OfficePoses.Identity).Goals;
            Check(OfficeBrain.GoalAt(OfficeBrain.ClutchIndex) == OfficeGoal.Clutch && OfficeBrain.GoalAt(OfficeBrain.ThrashIndex) == OfficeGoal.Thrash, "GoalAt does not name the two goals");
            Check(g[OfficeBrain.ClutchIndex].Id == OfficeBrain.ClutchId && g[OfficeBrain.ThrashIndex].Id == OfficeBrain.ThrashId, "the ids");
            Check(g[OfficeBrain.ThrashIndex].Priority > g[OfficeBrain.ClutchIndex].Priority && g[OfficeBrain.ClutchIndex].Priority > g[OfficeBrain.PainThrashIndex].Priority
                && g[OfficeBrain.PainThrashIndex].Priority > g[OfficeBrain.CalmIndex].Priority
                && g[OfficeBrain.CalmIndex].Priority > g[OfficeBrain.RageIndex].Priority && g[OfficeBrain.RageIndex].Priority > g[OfficeBrain.ComposureIndex].Priority, "the priority order");
            var clutch = g[OfficeBrain.ClutchIndex].When;
            Check(clutch.Count == 1 && clutch[0].Quantity == Lodur.DriveQuantity.AirHunger && clutch[0].Op == Lodur.ConditionOp.AtLeast && clutch[0].Threshold == p.ClutchAirHunger, "the clutch gate is air hunger at ClutchAirHunger");
            var thrash = g[OfficeBrain.ThrashIndex].When;
            Check(thrash.Count == 2 && thrash.Any(c => c.Quantity == Lodur.DriveQuantity.WillBroken && c.Op == Lodur.ConditionOp.AtLeast && c.Threshold == 1.0)
                && thrash.Any(c => c.Quantity == Lodur.DriveQuantity.AirHunger && c.Op == Lodur.ConditionOp.AtLeast && c.Threshold == p.ClutchAirHunger), "the thrash gate is WillBroken and air hunger");
            Check(double.IsPositiveInfinity(g[OfficeBrain.ClutchIndex].InvoluntarySeconds) && double.IsPositiveInfinity(g[OfficeBrain.ThrashIndex].InvoluntarySeconds), "a struggle goal is voluntary at some point");
            Check(g.Where(x => x.Id != OfficeBrain.ClutchId && x.Id != OfficeBrain.ThrashId && x.Id != OfficeBrain.PainThrashId).SelectMany(x => x.When).All(c => c.Quantity == Lodur.DriveQuantity.Breaks), "rage and calm keep their Breaks gates");
        }),

        ("office body: the rage is visible: both hands move at least 3x faster, and over 1 m/s (a limp rage gives 0.6), in the 2 s after the switch than in the 2 s before, the pelvis stays within 1 cm, and two runs agree", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            var a = BodyArc(p, 1);
            var b = BodyArc(p, 1);
            Check(a.Run.Render() == b.Run.Render() && a.HandL.SequenceEqual(b.HandL) && a.HandR.SequenceEqual(b.HandR) && a.Pelvis.SequenceEqual(b.Pelvis), "two body runs differ");
            Check(a.Run.Outcome == Outcome.WillBroke && a.RageTick is not null, $"outcome {a.Run.Outcome}");
            int sw = a.RageTick!.Value;
            var calmRow = a.Run.Timeline.Single(e => e.Kind == StressEntryKind.GoalChanged && e.Goal == OfficeGoal.Calm);
            int calmTick = (int)Math.Round(calmRow.TimeMs * Hz / 1000.0);
            Check(a.HandL.Count == calmTick + 8 * Hz + 1, $"the run has {a.HandL.Count} steps, calm is at {calmTick}");
            double Rms(IReadOnlyList<BodyPoint> h, int from, int to)
            {
                double sum = 0;
                for (int i = from + 1; i < to; i++)
                {
                    double dx = h[i].X - h[i - 1].X, dy = h[i].Y - h[i - 1].Y, dz = h[i].Z - h[i - 1].Z;
                    sum += (dx * dx + dy * dy + dz * dz) * Hz * Hz;
                }
                return Math.Sqrt(sum / (to - from - 1));
            }
            foreach (var (name, hand) in new[] { ("left", a.HandL), ("right", a.HandR) })
            {
                double before = Rms(hand, sw - 2 * Hz, sw), after = Rms(hand, sw, sw + 2 * Hz);
                Check(after >= 3 * before && after > 1.0, $"{name} hand: {after:F3} m/s after the switch, {before:F3} m/s before");
            }
            Check(a.Strikes(0, sw) == 0 && a.Strikes(sw, a.HandL.Count) >= 11, $"strikes: {a.Strikes(0, sw)} before the switch, {a.Strikes(sw, a.HandL.Count)} after");
            // The strike reaches forward: the shoulder's angle shows in how far the fist gets ahead of where the composed hand hung.
            double Reach(IReadOnlyList<BodyPoint> h) => h.Skip(sw).Max(q => q.Z) - h[sw - 1].Z;
            Check(Reach(a.HandL) > 0.58 && Reach(a.HandR) > 0.54, $"the strikes reach {Reach(a.HandL):F3} m (left) and {Reach(a.HandR):F3} m (right) ahead of the composed hand");
            var rage = OfficeBrain.Build(p, OfficeBody.Poses).Goals[OfficeBrain.RageIndex].Behaviour;
            Check(rage.Hold.HoldStrength == 1f, "the rage does not write full muscle strength");
            float drift = a.Pelvis.Max(q => MathF.Sqrt(MathF.Pow(q.X - a.Pelvis[0].X, 2) + MathF.Pow(q.Y - a.Pelvis[0].Y, 2) + MathF.Pow(q.Z - a.Pelvis[0].Z, 2)));
            Check(drift < 0.01f, $"the pelvis moved {drift:F4} m");
        }),

        ("office body: the rage weakens as it drains his will (each hand slower in its last 2 s than in the 2 s after onset), and he settles: no hand moves faster than 0.05 m/s over the run's last second", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            for (ulong seed = 1; seed <= 3; seed++)
            {
                var a = BodyArc(p, seed);
                int rage = a.RageTick!.Value;
                int calm = (int)Math.Round(a.Run.Timeline.Single(e => e.Kind == StressEntryKind.GoalChanged && e.Goal == OfficeGoal.Calm).TimeMs * Hz / 1000.0);
                double Speed(IReadOnlyList<BodyPoint> h, int i)
                {
                    double dx = h[i].X - h[i - 1].X, dy = h[i].Y - h[i - 1].Y, dz = h[i].Z - h[i - 1].Z;
                    return Math.Sqrt(dx * dx + dy * dy + dz * dz) * Hz;
                }
                double Rms(IReadOnlyList<BodyPoint> h, int from, int to) => Math.Sqrt(Enumerable.Range(from + 1, to - from - 1).Average(i => Speed(h, i) * Speed(h, i)));
                foreach (var (name, hand) in new[] { ("left", a.HandL), ("right", a.HandR) })
                {
                    double onset = Rms(hand, rage, rage + 2 * Hz), late = Rms(hand, calm - 2 * Hz, calm);
                    Check(late < onset, $"seed {seed} {name} hand: {late:F3} m/s in the rage's last 2 s, {onset:F3} m/s in the 2 s after onset");
                    double still = Enumerable.Range(hand.Count - Hz, Hz).Max(i => Speed(hand, i));
                    Check(still < 0.05, $"seed {seed} {name} hand: {still:F3} m/s at its fastest in the run's last second");
                }
            }
        }),

        ("office body settle: the seated body is still when the run ends: no hand faster than 0.025 m/s (half the 0.05 limit) over the last second, on the seeds that were tightest at 6 s and every seed 1..100 when BDS_SETTLE_SWEEP is set", () =>
        {
            // The release is a timer (the office never ends on body stillness), so the timer is calibrated and this is where that is checked.
            // 6 s left seeds 55 and 100 at 0.0512 and 0.0521 m/s; at 8 s the worst of seeds 1..100 is 0.0160 m/s (seed 74; 0.0124 m/s, seed 100, before the hands). The full sweep takes about a minute:
            //   BDS_SETTLE_SWEEP=1 dotnet run -c Release --project tests/BadDay.Tests -- "office body settle"
            var seeds = Environment.GetEnvironmentVariable("BDS_SETTLE_SWEEP") is { Length: > 0 }
                ? Enumerable.Range(1, 100).Select(n => (ulong)n)
                : new ulong[] { 1, 2, 3, 7, 55, 69, 100 };
            double worst = 0.0;
            ulong worstSeed = 0;
            foreach (ulong seed in seeds)
            {
                var a = BodyArc(new StressParameters { TickSeconds = OfficeBody.TickSeconds }, seed);
                foreach (var h in new[] { a.HandL, a.HandR })
                {
                    for (int k = h.Count - Hz; k < h.Count; k++)
                    {
                        double dx = h[k].X - h[k - 1].X, dy = h[k].Y - h[k - 1].Y, dz = h[k].Z - h[k - 1].Z;
                        double v = Math.Sqrt(dx * dx + dy * dy + dz * dz) * Hz;
                        if (v > worst) { worst = v; worstSeed = seed; }
                    }
                }
            }
            Check(worst < 0.025, $"seed {worstSeed}: a hand still moves at {worst:F4} m/s in the run's last second");
        }),

        ("office body: the desk's emitters are sensed at the head, so the body breaks within 0.5 s of the headless run (sensed at a hand it is 3.6 s off)", () =>
        {
            var body = OfficeBody.Run(new StressParameters { TickSeconds = OfficeBody.TickSeconds }, 1, OfficeSeconds).Run;
            var headless = Office(new StressParameters(), 1);
            Check(Math.Abs(body.TimeToBreakMs!.Value - headless.TimeToBreakMs!.Value) < 500, $"body {body.TimeToBreakMs} ms, headless {headless.TimeToBreakMs} ms");
        }),

        ("office session: stepping OfficeBodySession to the horizon gives OfficeBody.Run's timeline, seeds 1 and 2, and the pelvis and hands are the ones Run recorded", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            foreach (ulong seed in new ulong[] { 1, 2 })
            {
                var run = OfficeBody.Run(p, seed, OfficeSeconds);
                using var s = new OfficeBodySession(p, seed);
                int steps = 0;
                while (s.TickIndex < Sandbox) { s.Step(); steps++; }
                Check(s.Result().Render() == run.Run.Render(), $"seed {seed}: the stepped session's timeline differs from Run's");
                Check(steps == run.HandL.Count && s.HandL == run.HandL[^1] && s.HandR == run.HandR[^1] && s.Pelvis == run.Pelvis[^1], $"seed {seed}: {steps} steps against {run.HandL.Count} recorded, or the last points differ");
                bool threw = false;
                try { new OfficeBodySession(p with { TickSeconds = 0.01 }, seed).Dispose(); } catch (ArgumentException) { threw = true; }
                Check(threw, "a tick rate other than 1/120 s was accepted");
            }
        }),

        ("an ordinary knife cut bleeds out in 2-4 minutes: Wound(LowerArm L, Knife) at tick 0 gives exactly one Died event, DeathCause BloodLoss, Outcome Died, a death 120-240 s in (ruling bds-bleed-by-vessels; the band is the ruling's; shipped 191.00 s through skin, fat and muscle) that two runs agree on, and a limp body after it", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            var arm = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
            long? diedAt = null;
            for (int run = 0; run < 2; run++)
            {
                using var s = new OfficeBodySession(p, 1);
                Check(s.Wound(Hit(s, arm), WoundTool.Knife), "the knife was refused on the lower arm");
                var buffer = new BodyEvent[16];
                int died = 0;
                bool deadBefore = false;
                while (s.TickIndex < 250 * Hz)
                {
                    s.Step();
                    int n; while ((n = s.DrainEvents(buffer)) > 0) for (int i = 0; i < n; i++) if ((buffer[i].Events & Lodur.TickEvents.Died) != 0) died++;
                    deadBefore |= s.Dead && died == 0;
                }
                var r = s.Result();
                Check(died == 1 && !deadBefore, $"{died} Died events drained");
                Check(s.Dead && s.DeathCause == Lodur.DeathCause.BloodLoss && r.DeathCause == Lodur.DeathCause.BloodLoss, $"cause {s.DeathCause}");
                Check(r.Outcome == Outcome.Died && r.DiedAtMs is long ms && ms >= 120000 && ms <= 240000, $"outcome {r.Outcome}, died at {r.DiedAtMs} ms");
                Check(r.Timeline.Count(e => e.Kind == StressEntryKind.Died) == 1 && r.Summary().Contains("BloodLoss"), "the Died row or the summary is missing");
                Check(s.Consciousness == 0.0 && s.BloodLoss >= 1.0, $"consciousness {s.Consciousness}, blood loss {s.BloodLoss}");
                if (diedAt is null) diedAt = r.DiedAtMs; else Check(diedAt == r.DiedAtMs, $"two runs died at {diedAt} and {r.DiedAtMs} ms");
            }
        }),

        ("a knife cut reaching a major vessel kills in about 30 s: Wound at the side of the neck (either carotid) or the inner thigh (femoral) at tick 0, DeathCause BloodLoss, death within (21.9, 48.6) s, the airway never touched", () =>
        {
            // Shipped 29.73 s at all three sites (ruling bds-bleed-by-vessels, about 30 s, a target and not a band). The bounds are Lodur's (VesselTests, the same physiology: shipped 29.73 s there too), the geometric midpoints
            // sqrt(29.73 x 16.15) = 21.9 for a carotid with no site (reached at the front of the throat as well) and sqrt(29.73 x 79.35) = 48.6 for VesselV 1.0, separations 1.84 and 2.67.
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            var plan = SeatedPuppet.Plan;
            foreach (var (part, side, point) in new[] { ("Head", Lodur.Side.Center, (0.0778f, -0.0778f, 0f)), ("Head", Lodur.Side.Center, (-0.0778f, -0.0778f, 0f)), ("Thigh", Lodur.Side.Left, (-0.0495f, 0.12f, 0.0495f)) })
            {
                using var s = new OfficeBodySession(p, 1);
                int index = plan.PartIndex(part, side);
                Check(s.Wound(HitAtPoint(s, index, point), WoundTool.Knife), $"the knife was refused at {part} {point}");
                double maxOcclusion = 0.0;
                while (!s.Dead && s.TickIndex < 120 * Hz) { s.Step(); maxOcclusion = Math.Max(maxOcclusion, s.Occlusion); }
                double at = s.TickIndex / (double)Hz;
                Console.WriteLine($"  vessel at {part} {side} {point}: dead at {at:F2} s of {s.DeathCause}");
                Check(s.Dead && s.DeathCause == Lodur.DeathCause.BloodLoss && at > 21.9 && at < 48.6, $"{part} {point}: dead {s.Dead} at {at:F2} s of {s.DeathCause}");
                Check(maxOcclusion < 0.005, $"{part} {point}: the airway filled to {maxOcclusion:F4}");
            }
        }),

        ("office death is limp: after the Died tick every strength the session wrote is 0 and the goal never changes again, to 250 s, and before it the body was driving muscles", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            var plan = SeatedPuppet.Plan;
            var physiologyPlan = Lodur.PhysiologyPlans.Humanoid();
            var physiology = new Lodur.Physiology(plan, physiologyPlan, p.SlowScale);
            var session = new StressSession(p, 1, plan.SensePoints.Count, OfficeBody.Poses, plan.SenseIndex("Head"), physiology, plan, physiologyPlan);
            Check(session.Wound(plan.PartIndex("LowerArm", Lodur.Side.Left), default, WoundTool.Knife), "the knife was refused");
            var pts = new float[plan.SensePoints.Count];
            var strengths = new float[plan.Joints.Count];
            var targets = new Quat[plan.Joints.Count];
            float drivenBefore = 0f;
            long diedTick = -1;
            int goalAtDeath = -1;
            while (session.TickIndex < 250 * Hz)
            {
                var ev = session.Tick(pts, pts, pts, strengths, targets);
                if ((ev & Lodur.TickEvents.Died) != 0) { diedTick = session.TickIndex - 1; goalAtDeath = session.Actor.GoalIndex; }
                if (diedTick < 0) drivenBefore = Math.Max(drivenBefore, strengths.Max());
                else Check(strengths.All(v => v == 0f) && session.Actor.GoalIndex == goalAtDeath, $"tick {session.TickIndex - 1}: a strength or the goal moved after the death");
            }
            var r = session.Result();
            Check(diedTick >= 0 && r.Outcome == Outcome.Died, "the body did not die");
            Check(drivenBefore > 0f, "no muscle was driven before the death, so limp proves nothing");
        }),

        ("office wound refusals: an out-of-range part and a headless session refuse, and a palm takes the knife on skin, muscle and metacarpals", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            using (var s = new OfficeBodySession(p, 1))
            {
                Check(!s.Wound(new PartHit(-1, default, default), WoundTool.Knife) && !s.Wound(new PartHit(SeatedPuppet.Plan.Parts.Count, default, default), WoundTool.Knife), "an out-of-range part was wounded");
            }
            Check(!NewOffice(p, 1).Wound(0, default, WoundTool.Knife), "a headless session was wounded");

            var plan = SeatedPuppet.Plan;
            var physiologyPlan = Lodur.PhysiologyPlans.Humanoid();
            var physiology = new Lodur.Physiology(plan, physiologyPlan, p.SlowScale);
            var session = new StressSession(p, 1, plan.SensePoints.Count, OfficeBody.Poses, plan.SenseIndex("Head"), physiology, plan, physiologyPlan);
            int palm = plan.PartIndex("Palm", Lodur.Side.Left);
            Check(session.Wound(palm, default, WoundTool.Knife), "the palm refused the knife");
            var pts = new float[plan.SensePoints.Count];
            session.Tick(pts, pts, pts, new float[plan.Joints.Count], new Quat[plan.Joints.Count]);
            Check(physiology.Integrity(palm, physiology.TissueIndex(palm, "Skin")) < 1.0 && physiology.Integrity(palm, physiology.TissueIndex(palm, "Muscle")) < 1.0, "the palm's skin or muscle is unhurt");
            Check(physiology.Integrity(palm, physiology.TissueIndex(palm, "Metacarpals")) < 1.0, "the palm's metacarpals were not hurt");
        }),

        ("office slow clock: SlowScale reaches the physiology, so a skin wound's bleed ends (it heals on the acute clock) and the blood regrows sooner the larger the scale: 1 > 20 > 1000 ticks to recover", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            var arm = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
            long Recovered(double scale)
            {
                using var s = new OfficeBodySession(p with { SlowScale = scale }, 1);
                Check(s.Wound(Hit(s, arm), new WoundTool(0.001, 0.006)), "the skin wound was refused");
                bool bled = false;
                while (s.TickIndex < Sandbox)
                {
                    s.Step();
                    bled |= s.BloodLoss > 0.0;
                    if (bled && s.BloodLoss == 0.0) return s.TickIndex;
                }
                throw new InvalidOperationException($"scale {scale}: the blood never regrew (bled: {bled})");
            }
            long slow = Recovered(1.0), normal = Recovered(20.0), fast = Recovered(1000.0);
            Check(slow - normal > 100 && normal > fast, $"recovered at tick {slow} (scale 1), {normal} (20), {fast} (1000)");
        }),

        ("office read-outs: Will is Lodur's will (the resolve while unwounded, the lesser of resolve and consciousness wounded), Arousal, Resolve and Goal are the rows' at the same tick, AirHunger is 0 unwounded and rises with both lungs cut", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds, SampleEverySeconds = 1.0 };
            using (var s = new OfficeBodySession(p, 1))
            {
                var arousal = new List<double>(); var resolve = new List<double>(); var goal = new List<OfficeGoal>();
                double firstWill = -1, minWill = 1;
                while (s.TickIndex < Sandbox)
                {
                    s.Step();
                    if (firstWill < 0) firstWill = s.Will;
                    minWill = Math.Min(minWill, s.Will);
                    Check(s.Will == s.Resolve && s.AirHunger == 0.0, $"tick {s.TickIndex}: will {s.Will}, resolve {s.Resolve}, air hunger {s.AirHunger}");
                    arousal.Add(s.Arousal); resolve.Add(s.Resolve); goal.Add(s.Goal);
                }
                Check(firstWill == 1.0 && minWill == 0.0, $"will began at {firstWill} and fell to {minWill}");
                foreach (var e in s.Result().Timeline)
                {
                    int i = (int)Math.Round(e.TimeMs * OfficeBody.Hz / 1000.0);
                    Check(e.Arousal == arousal[i] && e.Resolve == resolve[i] && e.Goal == goal[i], $"{e.Kind} row at {e.TimeMs} ms: arousal {e.Arousal}, resolve {e.Resolve}, goal {e.Goal}; read-outs {arousal[i]}, {resolve[i]}, {goal[i]}");
                }
                Check(goal.Distinct().Count() == 3 && arousal.Max() > 0.3, "the run did not go through all three goals, or arousal never rose");
            }
            using (var s = new OfficeBodySession(p, 1))
            {
                Check(s.Wound(HitAt(s, SeatedPuppet.Plan.PartIndex("Torso", Lodur.Side.Center), (0f, 0.07f, -0.09f), alongZ: true), new WoundTool(0.065, 15.0)), "the lungs were refused");
                double maxHunger = 0.0;
                while (s.TickIndex < Sandbox)
                {
                    s.Step();
                    maxHunger = Math.Max(maxHunger, s.AirHunger);
                    Check(s.Will == Math.Min(s.Resolve, s.Consciousness), $"tick {s.TickIndex}: will {s.Will}, resolve {s.Resolve}, consciousness {s.Consciousness}");
                }
                Check(maxHunger > 0.5, $"air hunger peaked at {maxHunger}");
            }
        }),

        ("office wound is accepted post-mortem while death stays permanent (limp, zero consciousness/pumping/bleed), and a refused wound is whole or nothing: a tool the table lacks room for in full wounds no layer", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            var plan = SeatedPuppet.Plan;
            var arm = plan.PartIndex("LowerArm", Lodur.Side.Left);
            var leg = plan.PartIndex("Shin", Lodur.Side.Left);
            using (var s = new OfficeBodySession(p, 1))
            {
                var legHit = Hit(s, leg);
                Check(s.Wound(Hit(s, arm), WoundTool.Knife), "the knife was refused");
                while (!s.Dead) s.Step();
                var causeAtDeath = s.DeathCause;
                double bloodAtDeath = s.BloodEmitted + s.BloodBacklog;
                Check(s.Wound(legHit, WoundTool.Knife), "post-mortem knife cut was refused");
                for (int t = 0; t < Hz; t++) s.Step();
                Check(s.Dead && s.DeathCause == causeAtDeath && s.Consciousness == 0.0 && s.AirwayBleed == 0.0,
                    $"post-mortem cut altered dead state: dead={s.Dead}, cause={s.DeathCause}, consc={s.Consciousness}, airwayBleed={s.AirwayBleed}");
                Check(Math.Abs((s.BloodEmitted + s.BloodBacklog) - bloodAtDeath) < 1e-12,
                    $"post-mortem cut bled after death: {bloodAtDeath} -> {s.BloodEmitted + s.BloodBacklog}");
                while (s.TickIndex < 250 * Hz) s.Step();
                Check(s.Wound(legHit, WoundTool.Knife), "knife cut on a body dead for a minute was refused");
                s.Step();
                Check(s.Dead && s.DeathCause == causeAtDeath && s.Consciousness == 0.0,
                    $"minute-dead cut altered dead state: dead={s.Dead}, cause={s.DeathCause}, consc={s.Consciousness}");
            }
            {
                var deadPhysPlan = Lodur.PhysiologyPlans.Humanoid();
                var deadPhys = new Lodur.Physiology(plan, deadPhysPlan, p.SlowScale);
                var deadSession = new StressSession(p, 1, plan.SensePoints.Count, OfficeBody.Poses, plan.SenseIndex("Head"), deadPhys, plan, deadPhysPlan);
                var deadSensed = new float[plan.SensePoints.Count];
                var deadStrengths = new float[plan.Joints.Count];
                var deadTargets = new Lodur.Quat[plan.Joints.Count];
                Check(deadSession.Wound(arm, default, WoundTool.Knife), "living knife cut was refused");
                while (!deadPhys.Dead) deadSession.Tick(deadSensed, deadSensed, deadSensed, deadStrengths, deadTargets);
                var cause = deadPhys.Cause;
                Check(deadSession.Wound(leg, default, WoundTool.Knife), "post-mortem StressSession.Wound was refused");
                deadSession.Tick(deadSensed, deadSensed, deadSensed, deadStrengths, deadTargets);
                Check(deadPhys.Dead && deadPhys.Cause == cause && deadPhys.Consciousness == 0.0 && deadPhys.BloodPumping == 0.0 && deadPhys.Bleed(leg) == 0.0,
                    $"post-mortem physiology state failed: dead={deadPhys.Dead}, cause={deadPhys.Cause}, consc={deadPhys.Consciousness}, pump={deadPhys.BloodPumping}, bleed={deadPhys.Bleed(leg)}");
                Check(deadStrengths.All(x => x == 0f), "dead body drove muscles after post-mortem wound");
            }
            using (var s = new OfficeBodySession(p, 1))
            {
                var legHit = Hit(s, leg);
                while (s.TickIndex < Sandbox) s.Step();
                Check(!s.Dead && s.Result().TimeToBreakMs is not null && s.Wound(legHit, WoundTool.Knife), "a living body whose will had broken could not be wounded");
            }

            var physiologyPlan = Lodur.PhysiologyPlans.Humanoid();
            var physiology = new Lodur.Physiology(plan, physiologyPlan, p.SlowScale);
            var session = new StressSession(p, 1, plan.SensePoints.Count, OfficeBody.Poses, plan.SenseIndex("Head"), physiology, plan, physiologyPlan);
            var skin = new WoundTool(0.001, 1.0);
            int knives = physiologyPlan.AfflictionSlots / 3;
            for (int i = 0; i < knives; i++) Check(session.Wound(arm, default, WoundTool.Knife), $"knife {i} was refused with room left");
            int free = physiologyPlan.AfflictionSlots - 3 * knives;
            Check(free > 0 && free < 3, $"the table has {free} slots free; the test needs one or two");
            Check(!session.Wound(arm, default, WoundTool.Knife), "a knife that does not fit was accepted");
            for (int i = 0; i < free; i++) Check(session.Wound(arm, default, skin), $"the refused knife took a slot: skin wound {i} was refused");
            Check(!session.Wound(arm, default, skin), "the table took more wounds than it has slots");

            var foreign = new Lodur.Physiology(plan, physiologyPlan, p.SlowScale);
            var shared = new StressSession(p, 1, plan.SensePoints.Count, OfficeBody.Poses, plan.SenseIndex("Head"), foreign, plan, physiologyPlan);
            for (int i = 0; i < physiologyPlan.AfflictionSlots; i++) Check(foreign.Afflict(physiologyPlan.AfflictionIndex("Cut"), arm, 0, 1.0), "the table filled early");
            int refused = foreign.Refused;
            Check(!shared.Wound(arm, default, skin), "a wound the physiology had no room for was accepted");
            Check(foreign.Refused == refused + 1, "the full table's refusal is the physiology's, counted once");

            var healing = new Lodur.Physiology(plan, physiologyPlan, p.SlowScale);
            var healer = new StressSession(p, 1, plan.SensePoints.Count, OfficeBody.Poses, plan.SenseIndex("Head"), healing, plan, physiologyPlan);
            var graze = new WoundTool(0.001, 1e-3);
            for (int i = 0; i < physiologyPlan.AfflictionSlots; i++) Check(healer.Wound(arm, default, graze), $"graze {i} was refused with room left");
            Check(!healer.Wound(arm, default, graze), "the table took more wounds than it has slots");
            var sensed = new float[plan.SensePoints.Count];
            var strengths = new float[plan.Joints.Count];
            var targets = new Lodur.Quat[plan.Joints.Count];
            for (int t = 0; t < 2000 && !healer.Wound(arm, default, graze); t++) healer.Tick(sensed, sensed, sensed, strengths, targets);
            Check(healer.Wound(arm, default, graze), "healed wounds did not free their room: the session still counts them");
        }),

        ("SeatedBody hands out no ragdoll: nothing public returns or takes a Ragdoll, so DriveAndStep is the one driver", () =>
        {
            var members = typeof(SeatedBody).GetMembers().Where(m => m.DeclaringType == typeof(SeatedBody)).ToArray();
            Check(members.Length > 0, "no members found");
            foreach (var m in members)
            {
                var types = m switch
                {
                    System.Reflection.PropertyInfo pi => new[] { pi.PropertyType },
                    System.Reflection.MethodBase mb => mb.GetParameters().Select(x => x.ParameterType).Concat(m is System.Reflection.MethodInfo mi ? new[] { mi.ReturnType } : Array.Empty<Type>()).ToArray(),
                    _ => Array.Empty<Type>(),
                };
                Check(!types.Contains(typeof(Lodur.Body.Ymir.Ragdoll)), $"SeatedBody.{m.Name} exposes the Ragdoll");
            }
        }),

        ("unwounded office keeps its will: with no wound the body never dies, DeathCause is None and consciousness is 1 at the end, seeds 1-3", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            for (ulong seed = 1; seed <= 3; seed++)
            {
                using var s = new OfficeBodySession(p, seed);
                while (s.TickIndex < Sandbox) s.Step();
                var r = s.Result();
                Check(!s.Dead && s.DeathCause == Lodur.DeathCause.None && r.DiedAtMs is null && r.Outcome != Outcome.Died && s.Consciousness == 1.0, $"seed {seed}: dead {s.Dead}, cause {s.DeathCause}, consciousness {s.Consciousness}");
            }
        }),

        ("office blood is the gain times the spill: one Knife at Hit(s, LowerArm L), 10 s; Emitted + Backlog == 10 x (nominal - BloodVolume) within 1e-9 m^3, the backlog is under one drop, and two runs are equal", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            var blood = Lodur.PhysiologyPlans.Humanoid().Blood;
            var bloodParameters = new BloodParameters();
            var arm = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
            var seen = new List<(double Emitted, double Backlog, int Live)>();
            for (int run = 0; run < 2; run++)
            {
                using var s = new OfficeBodySession(p, 1);
                Check(s.Wound(Hit(s, arm), WoundTool.Knife), "the knife was refused");
                for (int t = 0; t < 10 * Hz; t++) s.Step();
                double spilled = blood.NominalVolume * s.BloodLoss * blood.LethalLossFraction; // nominal - BloodVolume
                double visible = bloodParameters.Gain * spilled;
                // Floor by deterministic-bound-margin and the zero-reading convention: shipped about 2.5 L (the knife at severity 20), the mutant that bleeds nothing reads 0, counted as one unit (1 mL); sqrt(2.5e-3 x 1e-6) = 5e-5 m^3.
                Check(visible > 5e-5, $"only {visible * 1000.0:F1} L was spilled in 10 s");
                Check(Math.Abs(s.BloodEmitted + s.BloodBacklog - visible) < 1e-9, $"emitted {s.BloodEmitted} + backlog {s.BloodBacklog} is not {visible} m^3");
                Check(s.BloodBacklog >= 0.0 && s.BloodBacklog < bloodParameters.DropVolume, $"backlog {s.BloodBacklog} m^3 is not under one drop");
                Console.WriteLine($"  blood: {visible * 1000.0:F2} L visible in 10 s, {s.BloodEmitted / bloodParameters.DropVolume:F0} drops, backlog {s.BloodBacklog * 1e6:F2} mL, live {s.LiveDrops}");
                seen.Add((s.BloodEmitted, s.BloodBacklog, s.LiveDrops));
            }
            Check(seen[0] == seen[1], "two runs shed different blood");
        }),

        ("office blood settles under the cap: six Knife cuts; LiveDrops <= LiveCap - MaxDropsPerTick after every Step, no refused CreateParticles, WetCount > 0 by 15 s, and wet volume + live drops == Emitted within 1e-6 m^3, and the peak live is at most 438 (the geometric mean of the shipped 381 and the cap-only mutant 504)", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            var bloodParameters = new BloodParameters();
            using var s = SixCuts(p);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            int wetAt15 = -1, peak = 0;
            for (int t = 0; t < 40 * Hz; t++)
            {
                s.Step(); // a refused CreateParticles or Settle throws here
                Check(s.LiveDrops <= bloodParameters.LiveCap - bloodParameters.MaxDropsPerTick, $"tick {t}: {s.LiveDrops} drops live");
                peak = Math.Max(peak, s.LiveDrops);
                if (t == 15 * Hz) wetAt15 = s.View.WetCount;
            }
            clock.Stop();
            Check(wetAt15 > 0, "no wet patch by 15 s");
            // Measured: shipped peak 381, the cap-only-settle mutant 504 (SettleTicks 32 gives 456, not claimed). The bound is their geometric mean, sqrt(381 x 504) = 438, the same factor 1.15 either side.
            Check(peak <= 438, $"{peak} drops were live at once: the cap, not the slow-settle rule, is carrying the blood (probe: 256 live at 300 drops/s)");
            double wet = 0.0;
            var volume = s.View.WetPatchVolume;
            var live = s.View.WetLive;
            for (int i = 0; i < volume.Length; i++) if (live[i] != 0u) wet += volume[i];
            double held = wet + s.LiveDrops * bloodParameters.DropVolume;
            Check(Math.Abs(held - s.BloodEmitted) < 1e-6, $"wet {wet} + live {s.LiveDrops} x drop is {held}, emitted {s.BloodEmitted} m^3");
            Console.WriteLine($"  blood: {s.BloodEmitted * 1000.0:F1} L shed, backlog {s.BloodBacklog * 1000.0:F2} L, peak live {peak}, {s.View.WetCount} wet patches, {clock.Elapsed.TotalMilliseconds / (40 * Hz):F2} ms a tick, the whole session (Soul measured the blood alone at +1.03 ms over the idle particle system at 300 drops/s)");
        }),

        ("office blood lands where it falls: every patch's support is the ground, the stool or a Fella lane, and six cuts give a ground patch (stable id 1) by 40 s", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            using var s = SixCuts(p);
            for (int t = 0; t < 40 * Hz; t++) s.Step();
            var view = s.View;
            var ids = view.StableId;
            var patches = new SortedDictionary<ulong, int>();
            for (int i = 0; i < view.WetCount; i++)
            {
                if (view.WetLive[i] == 0u) continue;
                Check(view.WetParticle[i] < 0 && view.WetBody[i] >= 0, $"patch {i} is held by no body ({view.WetBody[i]}, particle {view.WetParticle[i]})");
                ulong id = ids[view.WetBody[i]];
                Check(id == 1 || id == 2 || (id >= SeatedPuppet.FirstStableId && id < SeatedPuppet.FirstStableId + (ulong)SeatedPuppet.Plan.Parts.Count), $"patch {i} sits on stable id {id}");
                patches[id] = patches.GetValueOrDefault(id) + 1;
            }
            Check(patches.GetValueOrDefault(1UL) > 0, "no patch reached the ground");
            Console.WriteLine("  patches per support (stable id): " + string.Join(", ", patches.Select(kv => $"{kv.Key}: {kv.Value}")));
        }),

        ("office blood starts outside the body: the first drop of a cut is, after the step it was shed in, 14.5-30 mm from the picked point: outside the surface by its radius and the lift, and not thrown out of the body (a drop shed on the surface is ejected 50 mm)", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            using var s = new OfficeBodySession(p, 1);
            var hit = Hit(s, SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left));
            Check(s.Wound(hit, WoundTool.Knife), "the knife was refused");
            int tick = 0;
            while (s.LiveDrops == 0 && tick++ < Hz) s.Step();
            Check(s.LiveDrops > 0, "no drop in the first second");
            var v = s.View;
            int lane = 0;
            while (v.ParticleLive[lane] == 0u) lane++;
            double d = Math.Sqrt(Math.Pow(v.ParticleX[lane] - hit.Point.X, 2) + Math.Pow(v.ParticleY[lane] - hit.Point.Y, 2) + Math.Pow(v.ParticleZ[lane] - hit.Point.Z, 2));
            Console.WriteLine($"  first drop {d * 1000.0:F1} mm from the picked point after its step (tick {tick}); radius {new BloodParameters().DropRadius * 1000.0:F1} mm");
            Check(d > new BloodParameters().DropRadius + 0.002 && d < 0.03, $"the first drop is {d * 1000.0:F1} mm from the picked point: it started inside the body or was thrown");
        }),

        ("office airway reads the blood: Wound(MouthHit(s), Knife) at tick 0; within 1 s LiquidAtAirway is true on some tick and AirwayLiquid follows, per Lodur's airway", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            using var s = new OfficeBodySession(p, 1);
            Check(s.Wound(MouthHit(s), WoundTool.Knife), "the knife was refused at the mouth");
            int atAirway = -1, liquid = -1;
            double maxLiquid = 0.0, maxOcclusion = 0.0;
            for (int t = 0; t < Hz; t++)
            {
                s.Step();
                if (atAirway < 0 && s.LiquidAtAirway) atAirway = t;
                if (liquid < 0 && s.AirwayLiquid > 0.0) liquid = t;
                maxLiquid = Math.Max(maxLiquid, s.AirwayLiquid);
                maxOcclusion = Math.Max(maxOcclusion, s.Occlusion);
            }
            Check(atAirway >= 0, "no liquid was ever at the airway in the first second");
            Check(liquid >= 0, "liquid was at the airway but none reached it");
            Console.WriteLine($"  airway: liquid at the opening from tick {atAirway}, in the airway from tick {liquid}, peak {maxLiquid * 1e6:F2} mL, occlusion {maxOcclusion:F3}");
        }),

        ("throat clutch then thrash (the front of the throat drowns him): HitAt(Head, the front of the throat), Wound(hit, Knife) at tick 0 puts more than 20 mL in the airway within 5 s, fills it (occlusion 0.99) within 12.9 s, the goals go Clutch then Thrash, both palms stay within 0.287 m of the throat from 3 s after the cut to the thrash, the thrash starts within 0.2 s of the will's first break, both hands then move at 1.437 m/s or more, and the death is Consciousness", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            using var s = new OfficeBodySession(p, 1);
            var head = SeatedPuppet.Plan.PartIndex("Head", Lodur.Side.Center);
            Check(s.Wound(HitAt(s, head, (0f, -0.0778f, 0.0778f)), WoundTool.Knife), "the knife was refused at the throat");
            double liquidAt5 = 0.0, maxOcclusion = 0.0, occludedAt = -1.0;
            var goals = new List<OfficeGoal>();
            var handL = new List<BodyPoint>();
            var handR = new List<BodyPoint>();
            var palmFar = new List<double>(); // per tick, the farther palm from the throat point
            while (!s.Dead && s.TickIndex < 250 * Hz)
            {
                s.Step();
                if (s.TickIndex <= 5 * Hz) liquidAt5 = Math.Max(liquidAt5, s.AirwayLiquid);
                maxOcclusion = Math.Max(maxOcclusion, s.Occlusion);
                if (occludedAt < 0.0 && s.Occlusion >= 0.99) occludedAt = s.TickIndex / (double)Hz;
                goals.Add(s.Goal);
                handL.Add(s.HandL);
                handR.Add(s.HandR);
                var t = HitAtPoint(s, head, (0f, -0.0778f, 0.0778f)).Point;
                double Dist(BodyPoint h) => Math.Sqrt(Math.Pow(h.X - t.X, 2) + Math.Pow(h.Y - t.Y, 2) + Math.Pow(h.Z - t.Z, 2));
                palmFar.Add(Math.Max(Dist(s.HandL), Dist(s.HandR)));
            }
            var r = s.Result();
            var changes = r.Timeline.Where(e => e.Kind == StressEntryKind.GoalChanged).ToList();
            var broke = r.Timeline.First(e => e.Kind == StressEntryKind.WillBroke);
            Check(changes.Count == 2 && changes[0].Goal == OfficeGoal.Clutch && changes[1].Goal == OfficeGoal.Thrash, $"the goals went {string.Join(", ", changes.Select(e => e.Goal))}");
            int thrash = (int)Math.Round(changes[1].TimeMs * Hz / 1000.0), clutchFrom = 3 * Hz;
            double gap = (changes[1].TimeMs - broke.TimeMs) / 1000.0;
            Check(gap >= 0.0 && gap <= 0.2, $"the thrash came {gap:F3} s after the will broke");
            for (int i = clutchFrom; i < thrash - 1; i++) Check(goals[i] == OfficeGoal.Clutch, $"tick {i + 1}: goal {goals[i]}, not Clutch, between the clutch and the thrash");
            double palm = 0.0;
            for (int i = clutchFrom; i < thrash - 1; i++) palm = Math.Max(palm, palmFar[i]);
            // Bound by deterministic-bound-margin: shipped 0.1075 m, least mutant 0.7663 m (the composed pose in place of the clutch: arms down), separation 7.1, bound sqrt(0.1075 x 0.7663) = 0.287.
            Check(palm <= 0.287, $"a palm was {palm:F4} m from the throat while he clutched");
            double Rms(IReadOnlyList<BodyPoint> h, int from, int to)
            {
                double sum = 0.0;
                for (int i = from + 1; i < to; i++) sum += (Math.Pow(h[i].X - h[i - 1].X, 2) + Math.Pow(h[i].Y - h[i - 1].Y, 2) + Math.Pow(h[i].Z - h[i - 1].Z, 2)) * Hz * Hz;
                return Math.Sqrt(sum / (to - from - 1));
            }
            int from = thrash + Hz / 2, to = thrash + 5 * Hz / 2;
            Check(handL.Count > to, $"he died at tick {handL.Count}, inside the thrash window");
            double rms = Math.Sqrt(0.5 * (Math.Pow(Rms(handL, from, to), 2) + Math.Pow(Rms(handR, from, to), 2)));
            // Bound by deterministic-bound-margin: both hands' RMS speed over [thrash+0.5, thrash+2.5] s: shipped 2.286 m/s, least mutant 0.903 (the thrash goal's InvoluntarySeconds 0: a will-weighted struggle goes limp), separation 2.53, bound sqrt(2.286 x 0.903) = 1.437.
            Check(rms >= 1.437, $"the hands moved at {rms:F3} m/s in the thrash");
            Console.WriteLine($"  throat: {liquidAt5 * 1e6:F1} mL in the airway by 5 s, full at {occludedAt:F1} s, clutch to thrash {changes[0].TimeMs / 1000.0:F2} s to {changes[1].TimeMs / 1000.0:F2} s ({gap:F3} s after the will broke), palms within {palm:F4} m, thrash hands {rms:F3} m/s, died at {s.TickIndex / (double)Hz:F1} s");
            Check(liquidAt5 > 20e-6, $"the airway held {liquidAt5 * 1e6:F2} mL by 5 s");
            // Bounds are Lodur's (VesselTests, the same physiology and the same gain: shipped 1.29 s here and there): full within 12.9 s = sqrt(1.29 x 129.95), the cough-2.0 mutant at 129.95 s; separation 10.
            Check(occludedAt >= 0.0 && occludedAt <= 12.9 && maxOcclusion >= 0.99, $"the airway filled at {occludedAt:F2} s, occlusion peaked at {maxOcclusion:F3}");
            Check(s.Dead && s.DeathCause == Lodur.DeathCause.Consciousness, $"cause {s.DeathCause}");
        }),

        ("a cut during the rage clutches before it thrashes, and the body session never finishes: a throat cut at tick 10800 (the rage from 83.47 s) gives Clutch then Thrash, the thrash 0.2 s or less after the second break of the will, and on every tick past the old end (12300) Finished is false and the tick index grows by one a step", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            using var s = new OfficeBodySession(p, 1);
            var head = SeatedPuppet.Plan.PartIndex("Head", Lodur.Side.Center);
            const int cutTick = 10800, endTick = 12420, oldEnd = 12300;
            while (s.TickIndex < cutTick) s.Step();
            Check(s.Goal == OfficeGoal.Rage, $"the goal at the cut is {s.Goal}, not Rage");
            Check(s.Wound(HitAtPoint(s, head, (0f, -0.0778f, 0.0778f)), WoundTool.Knife), "the knife was refused at the throat");
            while (s.TickIndex < endTick)
            {
                long before = s.TickIndex;
                s.Step();
                if (before >= oldEnd) Check(!s.Finished && s.TickIndex == before + 1, $"tick {before}: Finished {s.Finished}, index {s.TickIndex}");
            }
            var r = s.Result();
            var after = r.Timeline.Where(e => e.TimeMs > cutTick * 1000L / Hz).ToList();
            var changes = after.Where(e => e.Kind == StressEntryKind.GoalChanged).ToList();
            var breaks = after.Where(e => e.Kind == StressEntryKind.WillBroke).ToList();
            Check(changes.Count == 2 && changes[0].Goal == OfficeGoal.Clutch && changes[1].Goal == OfficeGoal.Thrash, $"after the cut the goals went {string.Join(", ", changes.Select(e => e.Goal))}");
            Check(breaks.Count >= 1, "the will did not break a second time");
            double gap = (changes[1].TimeMs - breaks[0].TimeMs) / 1000.0;
            Console.WriteLine($"  rage cut: clutch at {changes[0].TimeMs / 1000.0:F2} s, second break at {breaks[0].TimeMs / 1000.0:F3} s, thrash at {changes[1].TimeMs / 1000.0:F3} s ({gap:F3} s after the break)");
            Check(gap >= 0.0 && gap <= 0.2, $"the thrash came {gap:F3} s after the second break");
            Check(changes[0].TimeMs < breaks[0].TimeMs - 1000, "the clutch did not come before the second break, which gates the thrash");
        }),

        ("the physiology bleeds into the airway at the body's gain: a throat cut at Gain 1 and at Gain 10 fills the airway, in its first tenth of a second, at least 3.16 times as far at Gain 10", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            var head = SeatedPuppet.Plan.PartIndex("Head", Lodur.Side.Center);
            double[] rise = new double[2];
            for (int g = 0; g < 2; g++)
            {
                using var s = new OfficeBodySession(p, 1, new BloodParameters { Gain = g == 0 ? 1.0 : 10.0 });
                Check(s.Wound(HitAt(s, head, (0f, -0.0778f, 0.0778f)), WoundTool.Knife), "the knife was refused at the throat");
                for (int t = 0; t < Hz / 10; t++) s.Step(); // a tenth of a second: at Gain 10 the 150 mL airway is full by 0.3 s
                rise[g] = s.AirwayLiquid;
            }
            double ratio = rise[1] / rise[0];
            Console.WriteLine($"  gain: the airway held {rise[0] * 1e6:F3} mL after 0.1 s at gain 1 and {rise[1] * 1e6:F3} mL at gain 10 (ratio {ratio:F3})");
            // Bound by deterministic-bound-margin: shipped ratio 10.000 (1.380 and 13.803 mL at the Knife's severity 20), least mutant 1.000 (the physiology at gain 1 under a body at gain 10: the airway filling at a tenth of the visible bleed), separation 10, bound sqrt(10.000 x 1.000) = 3.16.
            Check(rise[0] > 0.0 && ratio >= 3.16, $"the airway's first tenth of a second held {rise[0] * 1e6:F3} mL at gain 1 and {rise[1] * 1e6:F3} mL at gain 10 (ratio {ratio:F3}): the physiology did not bleed at the body's gain");
        }),

        ("a cut throat conserves liquid over the whole cycle at Gain 1 and Gain 10: every tick the world's liquid, the airway's and the expulsion backlog, less what the airway owes, the drops the wounds shed and the gain times the blood bled into the airway, is what it started as (1.24e-5 of the world's liquid), and at Gain 10 more than a litre is coughed and drained", () =>
        {
            // Bound by deterministic-bound-margin, as the fraction of the world's liquid over the 1e-9 m^3 constant (read once the world holds 100 mL), each gain run to 1 s past death (167 s at Gain 10, 381 s at Gain 1): shipped worst 3.34e-6 (Gain 10; 2.68e-7 at Gain 1), least mutant 4.62e-5 (the bled-in term 5e-5 short, at Gain 1; 8.41e-5 at Gain 10), separation 13.8, bound sqrt(3.34e-6 x 4.62e-5) = 1.24e-5 (the bound it replaces was 1.76e-5, derived over a Gain 1 run cut at 200 s, before the Gain 1 death). Leaving the gain out of the bled-in term is caught by the constant at the first tick.
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            var head = SeatedPuppet.Plan.PartIndex("Head", Lodur.Side.Center);
            foreach (double gain in new[] { 1.0, 10.0 })
            {
                using var s = new OfficeBodySession(p, 1, new BloodParameters { Gain = gain });
                Check(s.Wound(HitAt(s, head, (0f, -0.0778f, 0.0778f)), WoundTool.Knife), "the knife was refused at the throat");
                double c0 = WorldLiquid(s) + s.AirwayLiquid, bledIn = 0.0, worst = 0.0, worstRel = 0.0, mutantRel = 0.0;
                long worstTick = 0;
                long deadTick = -1;
                for (int t = 0; t < 420 * Hz; t++) // to 1 s past death (167 s at Gain 10, 381 s at Gain 1): the whole bleed, cough and drain
                {
                    s.Step();
                    if (s.Dead && deadTick < 0) deadTick = s.TickIndex;
                    if (deadTick >= 0 && s.TickIndex > deadTick + Hz) break;
                    bledIn += OfficeBody.TickSeconds * gain * s.AirwayBleed;
                    double w = WorldLiquid(s);
                    double rest = w + s.AirwayLiquid + s.ExpelBacklog - s.AirwayOwed - (s.BloodEmitted - s.BloodExpelled) - c0;
                    double residual = rest - bledIn;
                    double bound = 1.24e-5 * w + 1e-9;
                    mutantRel = Math.Max(mutantRel, Over(rest - (1.0 - 5e-5) * bledIn, w));
                    worstRel = Math.Max(worstRel, Over(residual, w));
                    if (Math.Abs(residual) > worst) { worst = Math.Abs(residual); worstTick = s.TickIndex; }
                    Check(Math.Abs(residual) <= bound, $"gain {gain}, tick {s.TickIndex}: residual {residual * 1e6:F4} mL against a bound of {bound * 1e6:F4} mL (world {w * 1e6:F1} mL, airway {s.AirwayLiquid * 1e6:F1}, backlog {s.ExpelBacklog * 1e6:F1}, owed {s.AirwayOwed * 1e6:F2})");
                }
                Check(s.Dead, $"gain {gain}: alive at the 420 s cap");
                if (gain > 1.0) Check(s.BloodExpelled > 1e-3, $"gain {gain}: only {s.BloodExpelled * 1e6:F0} mL was coughed and drained as drops");
                Console.WriteLine($"  throat at gain {gain}: coughed and drained {s.BloodExpelled * 1e6:F0} mL as drops, {s.ExpelBacklog * 1e6:F0} mL waiting, owed {s.AirwayOwed * 1e6:F3} mL, worst residual {worst * 1e6:F4} mL ({worstRel:E2} of the world) at tick {worstTick}; the bled-in term 5e-5 short: {mutantRel:E2}");
            }
        }),

        ("what he breathes at the lips leaves the world and comes back as cough: Wound(MouthHit(s), Knife) for 100 s takes at least one live drop, keeps the airway's debt within half a drop of 0 plus that tick's draw on every tick, and coughs", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            using var s = new OfficeBodySession(p, 1);
            Check(s.Wound(MouthHit(s), WoundTool.Knife), "the knife was refused at the mouth");
            double half = 0.5 * new BloodParameters().DropVolume, lowest = 0.0, highest = 0.0, drawn = 0.0;
            for (int t = 0; t < 100 * Hz; t++)
            {
                s.Step();
                lowest = Math.Min(lowest, s.AirwayOwed);
                highest = Math.Max(highest, s.AirwayOwed);
                drawn += s.AirwayDrawnLive;
                Check(Math.Abs(s.AirwayOwed) <= half + s.AirwayDrawnLive + 1e-12, $"tick {s.TickIndex}: the airway owes {s.AirwayOwed * 1e6:F3} mL (half a drop {half * 1e6:F3}, draw {s.AirwayDrawnLive * 1e6:F3})");
            }
            Check(drawn > 0.0, "nothing was drawn from the lips");
            Check(lowest < -1e-9, $"the debt never went below 0 (lowest {lowest * 1e6:F3} mL): no drop was ever taken against it");
            Check(s.BloodExpelled > 0.0, "nothing was coughed or drained");
            Console.WriteLine($"  lips: drew {drawn * 1e6:F2} mL, owed within [{lowest * 1e6:F2}, {highest * 1e6:F2}] mL, coughed and drained {s.BloodExpelled * 1e6:F1} mL as drops");
        }),

        ("an expelled drop is born outside the openings: the first drop a drain sheds is, after its step, farther than the opening's radius from every opening's centre and not thrown", () =>
        {
            var plan = SeatedPuppet.Plan;
            var parameters = new BloodParameters();
            foreach (var (cough, drain) in new[] { (0.0, parameters.DropVolume), (parameters.DropVolume, 0.0) })
            {
                using var body = new SeatedBody(parameters);
                body.Exchange(0.0, 0.0, cough, drain);
                Check(body.ExpelBacklog > 0.0 && body.BloodExpelled == 0.0, "the volume was shed before the step");
                body.DriveAndStep(OfficeBody.TickSeconds);
                Check(body.BloodExpelled > 0.0 && body.LiveDrops == 1, $"{body.LiveDrops} drops after the first step of an expulsion");
                var v = body.View;
                int lane = 0;
                while (v.ParticleLive[lane] == 0u) lane++;
                double nearest = double.MaxValue;
                foreach (var o in plan.AirwayOpenings)
                {
                    int b = body.BodyLane(o.Part);
                    new Quat(v.RotationX[b], v.RotationY[b], v.RotationZ[b], v.RotationW[b]).Rotate(o.Offset.X, o.Offset.Y, o.Offset.Z, out var cx, out var cy, out var cz);
                    double d = Math.Sqrt(Math.Pow(v.ParticleX[lane] - (v.PositionX[b] + cx), 2) + Math.Pow(v.ParticleY[lane] - (v.PositionY[b] + cy), 2) + Math.Pow(v.ParticleZ[lane] - (v.PositionZ[b] + cz), 2));
                    Check(d > o.Radius, $"{(cough > 0.0 ? "cough" : "drain")} drop born {d * 1000.0:F1} mm from the {o.Label}'s centre, inside its {o.Radius * 1000.0:F1} mm sphere");
                    nearest = Math.Min(nearest, d - o.Radius);
                }
                // Born a radius and a lift outside the point (2 r + 2 mm, Blood's own clearance), then a step at its exit speed; 5 mm is slack.
                double reach = 2.0 * parameters.DropRadius + 0.002 + (cough > 0.0 ? parameters.CoughSpeed : parameters.DrainSpeed) * OfficeBody.TickSeconds + 0.005;
                Check(nearest < reach, $"the drop is {nearest * 1000.0:F1} mm outside the nearest opening (at most {reach * 1000.0:F1}): it was thrown");
            }
        }),

        ("seated frame on a turned head: ToPart returns the point's part-frame coordinates and an opened wound sheds along the normal in that frame, with the neck driven so the head is 0.2+ rad off identity", () =>
        {
            var plan = SeatedPuppet.Plan;
            int head = plan.PartIndex("Head", Lodur.Side.Center);
            int neck = Array.FindIndex(plan.Joints.ToArray(), j => j.Label == "Neck");
            Check(neck >= 0, "no neck joint");
            using var body = new SeatedBody(new BloodParameters { SettleSpeed = 100f, SettleTicks = 1 });
            body.Strengths[neck] = 1f;
            body.Targets[neck] = Quat.FromAxisAngle(1f, 0f, 0f, 0.6f);
            int lane = body.BodyLane(head);
            float turn = 0f;
            for (int t = 0; t < 4 * Hz && turn < 0.5f; t++)
            {
                body.DriveAndStep(1.0 / Hz);
                turn = 2f * MathF.Acos(Math.Min(1f, MathF.Abs(body.View.RotationW[lane])));
            }
            Console.WriteLine($"  head turned {turn:F3} rad");
            Check(turn >= 0.2f, $"the head only turned {turn:F3} rad: the test would not see the frame");
            var v = body.View;
            var q = new Quat(v.RotationX[lane], v.RotationY[lane], v.RotationZ[lane], v.RotationW[lane]);
            var local = (X: 0.03f, Y: 0.03f, Z: 0.1f); // on the face, clear of the torso the turned chin meets
            q.Rotate(local.X, local.Y, local.Z, out var ox, out var oy, out var oz);
            var world = new BodyPoint(v.PositionX[lane] + ox, v.PositionY[lane] + oy, v.PositionZ[lane] + oz);
            var back = body.ToPart(head, world);
            Check(Math.Abs(back.X - local.X) < 1e-4f && Math.Abs(back.Y - local.Y) < 1e-4f && Math.Abs(back.Z - local.Z) < 1e-4f, $"ToPart gave ({back.X}, {back.Y}, {back.Z}) for the part-frame point ({local.X}, {local.Y}, {local.Z})");

            // The wound: picked from outside the throat, opened with its world normal; the first drop leaves along that normal (in the world), not along the normal read as a part-frame vector.
            q.Rotate(0f, 0f, -1f, out var dx, out var dy, out var dz); // the head's own front, travelling in
            var hit = body.Pick(new BodyPoint(world.X - 0.5f * dx, world.Y - 0.5f * dy, world.Z - 0.5f * dz), new BodyPoint(dx, dy, dz));
            Check(hit is { } h && h.Part == head, $"the ray at the throat met part {hit?.Part} at {hit?.Point} first, not the head");
            var pick = hit!.Value;
            body.OpenWound(head, pick.Point, pick.Normal);
            var bleeds = new double[plan.Parts.Count];
            bleeds[head] = 0.0003;
            int tick = 0;
            while (body.LiveDrops == 0 && tick++ < Hz) body.DriveAndStep(1.0 / Hz, bleeds);
            Check(body.LiveDrops > 0, "no drop in the first second");
            var w = body.View;
            int drop = 0;
            while (w.ParticleLive[drop] == 0u) drop++;
            float ex = w.ParticleX[drop] - pick.Point.X, ey = w.ParticleY[drop] - pick.Point.Y, ez = w.ParticleZ[drop] - pick.Point.Z;
            float cos = (ex * pick.Normal.X + ey * pick.Normal.Y + ez * pick.Normal.Z) / MathF.Sqrt(ex * ex + ey * ey + ez * ez);
            Console.WriteLine($"  first drop leaves at cos {cos:F3} to the surface normal");
            // Bound by deterministic-bound-margin, as angle: clean acos(0.998) = 3.6 deg, normal unrotated acos(0.857) = 31.0 deg, geometric mean 10.6 deg, cos 0.983.
            Check(cos > 0.983f, $"the first drop left at cos {cos:F3} to the normal: the wound normal was not taken into the part's frame");
        }),

        ("office reach by point: the throat front cuts the larynx and not the neck muscle; the chin cuts the muscle and not the larynx", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            var plan = SeatedPuppet.Plan;
            var physiologyPlan = Lodur.PhysiologyPlans.Humanoid();
            int head = plan.PartIndex("Head", Lodur.Side.Center);
            foreach (var (point, larynx, muscle) in new[] { ((0f, -0.0778f, 0.0778f), true, false), ((0f, -0.11f, 0f), false, true) })
            {
                var physiology = new Lodur.Physiology(plan, physiologyPlan, p.SlowScale);
                var session = new StressSession(p, 1, plan.SensePoints.Count, OfficeBody.Poses, plan.SenseIndex("Head"), physiology, plan, physiologyPlan);
                Check(session.Wound(head, point, WoundTool.Knife), "the knife was refused");
                var pts = new float[plan.SensePoints.Count];
                session.Tick(pts, pts, pts, new float[plan.Joints.Count], new Quat[plan.Joints.Count]);
                bool cutLarynx = physiology.Integrity(head, physiology.TissueIndex(head, "Larynx")) < 1.0;
                bool cutMuscle = physiology.Integrity(head, physiology.TissueIndex(head, "Muscle")) < 1.0;
                Check(cutLarynx == larynx && cutMuscle == muscle, $"at {point}: larynx cut {cutLarynx}, muscle cut {cutMuscle}");
            }
        }),

        ("WoundTool refuses a depth that is 0, negative, NaN or infinite, and the knife is 2 cm", () =>
        {
            foreach (double depth in new[] { 0.0, -0.01, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            {
                bool threw = false;
                try { _ = new WoundTool(depth, 60.0); } catch (ArgumentException) { threw = true; }
                Check(threw, $"a depth of {depth} was accepted");
            }
            Check(WoundTool.Knife.Depth == 0.02 && WoundTool.Knife.Severity == 20.0, "the knife changed");
        }),

        ("office blood is conserved to death and the death tick's blood is shed: one Knife (and three on one point), run to 250 s, Emitted + Backlog == Gain x the real spill within 1e-9 m^3 (the dying step bleeds, though Bleed reads 0 once dead)", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            var blood = Lodur.PhysiologyPlans.Humanoid().Blood;
            foreach (int cuts in new[] { 1, 3 })
            {
                using var s = new OfficeBodySession(p, 1);
                var hit = Hit(s, SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left));
                for (int i = 0; i < cuts; i++) Check(s.Wound(hit, WoundTool.Knife), "the knife was refused");
                while (s.TickIndex < 250 * Hz) s.Step();
                Check(s.Dead, "the body lived");
                double visible = new BloodParameters().Gain * blood.NominalVolume * s.BloodLoss * blood.LethalLossFraction;
                double shed = s.BloodEmitted + s.BloodBacklog;
                Check(Math.Abs(shed - visible) < 1e-9, $"{cuts} cut(s): shed {shed * 1000.0:F4} L of {visible * 1000.0:F4} L");
            }
        }),

        ("office blood never throws or flies at repeated clicks: the same PartHit cut five or six times (lower arm, upper arm, thigh) and six coincident cuts on a shin run 20 s with every drop under 12 m/s, no refused Settle, and wet volume + live drops == Emitted within 1e-6 m^3", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            var drop = new BloodParameters().DropVolume;
            foreach (var (label, cuts) in new[] { ("LowerArm", 5), ("UpperArm", 6), ("Thigh", 6), ("Shin", 6) })
            {
                using var s = new OfficeBodySession(p, 1);
                var hit = Hit(s, SeatedPuppet.Plan.PartIndex(label, Lodur.Side.Left));
                for (int i = 0; i < cuts; i++) Check(s.Wound(hit, WoundTool.Knife), $"{label} cut {i} was refused");
                double fastest = 0.0;
                int peakWet = 0;
                for (int t = 0; t < 20 * Hz; t++)
                {
                    s.Step(); // a refused Settle or CreateParticles throws here
                    var v = s.View;
                    for (int i = 0; i < v.ParticleCount; i++)
                    {
                        if (v.ParticleLive[i] == 0u) continue;
                        fastest = Math.Max(fastest, Math.Sqrt(v.ParticleVx[i] * v.ParticleVx[i] + v.ParticleVy[i] * v.ParticleVy[i] + v.ParticleVz[i] * v.ParticleVz[i]));
                    }
                    int wets = 0;
                    for (int i = 0; i < v.WetCount; i++) if (v.WetLive[i] != 0u) wets++;
                    peakWet = Math.Max(peakWet, wets);
                }
                double wet = 0.0;
                for (int i = 0; i < s.View.WetCount; i++) if (s.View.WetLive[i] != 0u) wet += s.View.WetPatchVolume[i];
                Console.WriteLine($"  {label} x{cuts}: fastest drop {fastest:F2} m/s, peak {peakWet} wet patches, {s.BloodEmitted * 1000.0:F1} L shed, backlog {s.BloodBacklog * 1000.0:F2} L, live {s.LiveDrops}");
                Check(fastest < 12.0, $"{label} x{cuts}: a drop flew at {fastest:F1} m/s");
                Check(Math.Abs(wet + s.LiveDrops * drop - s.BloodEmitted) < 1e-6, $"{label} x{cuts}: wet {wet} + live {s.LiveDrops} drops is not emitted {s.BloodEmitted} m^3");
            }
        }),

        ("blood never asks for a lane the world has not freed: LiveCap 24 and no calm settling (SettleTicks 100000), six wounds shedding 6 drops a tick for 1200 ticks, neither CreateParticles nor Settle refuses and the live drops stay at most 24", () =>
        {
            var parameters = new BloodParameters { LiveCap = 24, SettleTicks = 100000 };
            using var body = new SeatedBody(parameters);
            var plan = SeatedPuppet.Plan;
            var bleeds = new double[plan.Parts.Count];
            foreach (var label in new[] { "LowerArm", "Thigh", "Shin" })
            {
                foreach (var side in new[] { Lodur.Side.Left, Lodur.Side.Right })
                {
                    int part = plan.PartIndex(label, side);
                    var c = plan.Parts[part].Position;
                    PartHit? hit = null;
                    foreach (var (dx, dy, dz) in new[] { (1f, 0f, 0f), (-1f, 0f, 0f), (0f, 1f, 0f), (0f, -1f, 0f), (0f, 0f, 1f), (0f, 0f, -1f) })
                    {
                        if (body.Pick(new BodyPoint(c.X - dx, c.Y - dy, c.Z - dz), new BodyPoint(dx, dy, dz)) is { } h && h.Part == part) { hit = h; break; }
                    }
                    Check(hit is not null, $"no hit on {label} {side}");
                    body.OpenWound(part, hit!.Value.Point, hit.Value.Normal);
                    bleeds[part] = 6.0 * parameters.DropVolume * Hz / parameters.Gain / 6.0;
                }
            }
            int peak = 0;
            for (int t = 0; t < 1200; t++)
            {
                body.DriveAndStep(1.0 / Hz, bleeds); // a refused CreateParticles or Settle throws here
                peak = Math.Max(peak, body.LiveDrops);
            }
            Check(peak <= 24, $"{peak} drops were live under a cap of 24");
            Check(body.BloodEmitted > 24 * parameters.DropVolume, "the cap was never reached: the test pins nothing");
        }),

        ("office blood keeps pace with the bleed at coincident and near-coincident cuts: five clicks on one PartHit and six points 1 cm apart on a lower arm; the unshed backlog never passes 0.42 L (shipped 0.08-0.09 L, a degraded spread 1.9 L and more) and, two ticks after the death, nothing more than a drop a point is left to shed", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            var parameters = new BloodParameters();
            var arm = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
            foreach (var spread in new[] { 0.0, 0.01 })
            {
                using var s = new OfficeBodySession(p, 1);
                var hits = new List<PartHit> { Hit(s, arm) };
                if (spread == 0.0) { while (hits.Count < 5) hits.Add(hits[0]); }
                else
                {
                    var c = SeatedPuppet.Plan.Parts[arm].Position;
                    for (float u = -0.1f; u <= 0.1f && hits.Count < 6; u += 0.0025f)
                    {
                        // Rays along -Z... from the front, sliding up the arm: a point on the arm at least 1 cm from each chosen one.
                        if (s.Pick(new BodyPoint(c.X, c.Y + u, c.Z + 1f), new BodyPoint(0f, 0f, -1f)) is { } h && h.Part == arm &&
                            hits.All(o => Math.Sqrt(Math.Pow(o.Point.X - h.Point.X, 2) + Math.Pow(o.Point.Y - h.Point.Y, 2) + Math.Pow(o.Point.Z - h.Point.Z, 2)) >= 0.01)) hits.Add(h);
                    }
                    Check(hits.Count == 6, $"only {hits.Count} points 1 cm apart");
                }
                foreach (var h in hits) Check(s.Wound(h, WoundTool.Knife), "the knife was refused");
                // Measured peak backlog: shipped 0.078 L (5 coincident clicks) and 0.094 L (6 points 1 cm apart); with the spread cut to 2 and 3 spots, 4.24 and 1.86 L at 1 cm; with no spread 14.84 and 7.36 L.
                // One bound for both, 0.42 L = sqrt(0.094 x 1.86), the geometric mean of the shipped worst (0.094 L) and the least degraded claimed reading (3 spots at 1 cm, 1.86 L); 2 spots gave 4.24 L, no spread 14.84 and 7.36 L.
                double bound = 0.42e-3, worst = 0.0, atDeath = -1.0;
                int deadAt = -1;
                for (int t = 0; t < Sandbox; t++)
                {
                    s.Step();
                    worst = Math.Max(worst, s.BloodBacklog);
                    if (s.Dead && deadAt < 0) deadAt = t;
                    if (deadAt >= 0 && t == deadAt + 2) atDeath = s.BloodEmitted;
                }
                Console.WriteLine($"  {hits.Count} points, spread {spread}: peak backlog {worst * 1000.0:F2} L (bound {bound * 1000.0:F2}), shed {s.BloodEmitted * 1000.0:F1} L, backlog at the end {s.BloodBacklog * 1e6:F1} mL");
                Check(worst <= bound, $"{hits.Count} points, spread {spread}: the backlog peaked at {worst * 1000.0:F2} L, over {bound * 1000.0:F2} L");
                Check(atDeath >= 0.0 && s.BloodEmitted - atDeath < 2.0 * parameters.DropVolume, $"{hits.Count} points: {(s.BloodEmitted - atDeath) * 1e6:F1} mL was still being shed after the death");
                Check(s.BloodBacklog < hits.Count * parameters.DropVolume, $"{hits.Count} points: {s.BloodBacklog * 1e6:F1} mL was never shed");
            }
        }),

        ("blood makes a surface slippery: the seated body's blood material (BloodParameters.ApplyTo, the one SeatedBody uses) lets a pushed box slide at least 5 cm further over a settled drop than over a dry floor", () =>
        {
            var parameters = new BloodParameters();
            double Slide(bool patch)
            {
                float drop = 0.03f, scale = drop / parameters.DropRadius;
                using var world = new global::Ymir.Box3D.Box3DSoaWorld(capacity: 8, gravityY: -9.81f,
                    particles: new global::Ymir.Box3D.Box3DSoaParticleCapacities(8, 0, 0, 0, 0, parameters.Material + 1, Fluid: 8, Wets: 4));
                world.AddStaticBox(1, (0f, -0.5f, 0f), (4f, 0.5f, 2f), friction: 0.6f);
                world.SetMaterial(0, 0.6f);
                parameters.ApplyTo(world);
                world.CreateParticles(new[] { new global::Ymir.Box3D.Box3DSoaParticleDesc((0f, drop, 0f), (float)(parameters.Density * Math.Pow(2.0 * drop, 3.0)), drop,
                    global::Ymir.Box3D.Box3DSoaPhase.Of(1, fluid: true), (uint)parameters.Material) });
                for (int t = 0; t < 20; t++) world.Step(1f / 60f, 4);
                var handle = new global::Ymir.Box3D.Box3DSoaParticleHandle(0, world.View.ParticleGeneration[0]);
                if (patch) world.Settle(new[] { handle }); else world.DestroyParticles(new[] { handle });
                int box = world.AddBox(10, (0f, 0.1f, 0f), (0.1f, 0.1f, 0.1f), 5f / 0.008f, friction: 0.6f);
                double x0 = world.View.PositionX[box];
                for (int t = 0; t < 40; t++) { world.View.ForceX[box] = 20f; world.Step(1f / 60f, 4); } // below the dry friction (29 N), above the wet one
                return world.View.PositionX[box] - x0;
            }
            double dry = Slide(false), wet = Slide(true);
            Console.WriteLine($"  slide over 40 ticks: dry {dry * 100.0:F1} cm, over blood {wet * 100.0:F1} cm");
            Check(wet - dry >= 0.05, $"the box slid {wet * 100.0:F1} cm over blood and {dry * 100.0:F1} cm dry");
        }),

        ("seated airway pins: the pooled liquid reaches Lodur (a wound above the mouth settling on the face reads Pooled), down is the world's gravity (an upright mouth has no drop), and the blood material is slippery (wet friction 0.1, friction 0.3)", () =>
        {
            var plan = SeatedPuppet.Plan;
            var mouth = plan.AirwayOpenings.First(a => a.Label == "Mouth");
            var c = plan.Parts[mouth.Part].Position;
            using var body = new SeatedBody(new BloodParameters { SettleSpeed = 100f, SettleTicks = 1 }); // drops settle on first touch: they pool where they land
            Check(body.ReadAirway().Drop == 0.0, $"an upright seated mouth has a drop of {body.ReadAirway().Drop} m");
            Check(body.View.MaterialWetFriction[1] == 0.1f && body.View.MaterialFriction[1] == 0.3f, $"material 1: friction {body.View.MaterialFriction[1]}, wet friction {body.View.MaterialWetFriction[1]}");
            var hit = body.Pick(new BodyPoint(c.X, c.Y + mouth.Offset.Y + 0.04f, c.Z + 1f), new BodyPoint(0f, 0f, -1.5f));
            Check(hit is { } h && h.Part == mouth.Part, "no hit on the face above the mouth");
            body.OpenWound(hit!.Value.Part, hit.Value.Point, hit.Value.Normal);
            var bleeds = new double[plan.Parts.Count];
            bleeds[hit.Value.Part] = 0.0003;
            double pooled = 0.0;
            for (int t = 0; t < 300; t++)
            {
                body.DriveAndStep(1.0 / Hz, bleeds);
                pooled = Math.Max(pooled, body.ReadAirway().Pooled);
            }
            Check(pooled > 1e-5, $"the pooled liquid at the mouth peaked at {pooled} m^3");
            Console.WriteLine($"  airway: pooled peak {pooled * 1e6:F1} mL");
        }),

        ("a take on the seated body: what Exchange asks of the pool leaves the patches the openings read, the ledger books the volume taken (a breath's share at 1/120 of the pool within 5e-8 of the pool, a 101 % ask of the pool takes the pool and owes the 1 % it did not get)", () =>
        {
            var plan = SeatedPuppet.Plan;
            var mouth = plan.AirwayOpenings.First(a => a.Label == "Mouth");
            var c = plan.Parts[mouth.Part].Position;
            using var body = new SeatedBody(new BloodParameters { SettleSpeed = 100f, SettleTicks = 1 });
            var hit = body.Pick(new BodyPoint(c.X, c.Y + mouth.Offset.Y + 0.04f, c.Z + 1f), new BodyPoint(0f, 0f, -1.5f));
            Check(hit is { } h && h.Part == mouth.Part, "no hit on the face above the mouth");
            body.OpenWound(hit!.Value.Part, hit.Value.Point, hit.Value.Normal);
            var bleeds = new double[plan.Parts.Count];
            bleeds[hit.Value.Part] = 0.0003;
            for (int t = 0; t < 300; t++) body.DriveAndStep(1.0 / Hz, bleeds);
            for (int t = 0; t < 120 && body.LiveDrops > 0; t++) body.DriveAndStep(1.0 / Hz); // the bleed stops and what is in the air settles, so no live drop is at an opening
            Check(body.LiveDrops == 0, $"{body.LiveDrops} drops still live");
            double pool = body.ReadAirway().Pooled;
            Check(pool > 1e-5, $"the pool at the openings read {pool} m^3");

            double ask = pool / 120.0;
            body.Exchange(0.0, ask, 0.0, 0.0);
            double owed = body.Owed;
            Check(Math.Abs(owed) <= 5e-8 * pool, $"a take of {ask * 1e6:F3} mL from {pool * 1e6:F1} mL left {owed * 1e6:F6} mL owed (the budget is {5e-8 * pool * 1e6:F6})");
            body.DriveAndStep(1.0 / Hz);
            double after = body.ReadAirway().Pooled;
            Check(Math.Abs((pool - after) - (ask - owed)) <= 1e-6 * pool, $"the pool fell {(pool - after) * 1e6:F4} mL for a take of {(ask - owed) * 1e6:F4} mL");

            // The take returns the whole pool, 99.0 % of this ask: the ledger books the 1 % it did not get, not the ask. A ledger booking the ask leaves 0.01 of the pool less owed (reading 9.9e-3 of the pool) against the shipped 1.02e-16 (float noise), separation 9.7e13, bound sqrt(1.02e-16 x 9.9e-3) = 1.0e-9; the bound is 1e-9 of the pool.
            body.Exchange(0.0, 1.01 * after, 0.0, 0.0);
            double shortfall = Math.Abs(body.Owed - (owed + 0.01 * after)) / pool;
            Console.WriteLine($"  take: a 101 % ask of the pool left {body.Owed * 1e6:F4} mL owed, expected {(owed + 0.01 * after) * 1e6:F4}, off by {shortfall:E2} of the pool");
            Check(shortfall <= 1e-9, $"asking for 101 % of the pool left {body.Owed * 1e6:F4} mL owed, expected {(owed + 0.01 * after) * 1e6:F4}: the ledger booked the ask, not the take");
            body.DriveAndStep(1.0 / Hz);
            Check(body.ReadAirway().Pooled <= 1e-6 * pool, $"{body.ReadAirway().Pooled * 1e6:F4} mL still pooled after the pool was taken");
            Console.WriteLine($"  take: pool {pool * 1e6:F1} mL, a 1/120 take owed {owed * 1e6:E2} mL");
        }),

        ("seated world identity: a SeatedBody (a particle system, no wound) steps to the same positions and rotations as the same world with no particle system, 1200 driven ticks", () =>
        {
            using var body = new SeatedBody();
            var needs = SeatedPuppet.Needs;
            using var control = new global::Ymir.Box3D.Box3DSoaWorld(capacity: needs.Bodies, jointCapacity: needs.Joints);
            var ragdoll = SeatedPuppet.Build(control);
            var strengths = new float[SeatedPuppet.Plan.Joints.Count];
            var targets = new Quat[strengths.Length];
            for (int i = 0; i < strengths.Length; i++) { strengths[i] = 0.4f; targets[i] = Quat.FromAxisAngle(0f, 0f, 1f, 0.05f * (i % 5)); body.Strengths[i] = strengths[i]; body.Targets[i] = targets[i]; }
            for (int t = 0; t < 1200; t++)
            {
                ragdoll.Drive(strengths, targets);
                control.Step(1f / Hz, SeatedPuppet.Substeps);
                body.DriveAndStep(1.0 / Hz);
                var a = body.View;
                var b = control.View;
                Check(a.Count == b.Count, "the lane counts differ");
                for (int i = 0; i < a.Count; i++)
                {
                    Check(a.PositionX[i] == b.PositionX[i] && a.PositionY[i] == b.PositionY[i] && a.PositionZ[i] == b.PositionZ[i] &&
                          a.RotationX[i] == b.RotationX[i] && a.RotationY[i] == b.RotationY[i] && a.RotationZ[i] == b.RotationZ[i] && a.RotationW[i] == b.RotationW[i],
                        $"tick {t}, lane {i}: the particle world moved a body");
                }
            }
        }),

        ("sandbox: determinism across two runs of the same scene and operations", () =>
        {
            static (float[] PosX, float[] PosY, float[] PosZ, float[] RotW, SandboxFellaState Fella, BloodView Blood) RunOnce()
            {
                using var s = new SandboxSession();
                s.LoadScene(SandboxPresets.PainBoxChamber());
                var boxId = s.SpawnProp(SandboxPropShape.Box, (1.5f, 1.0f, 0.2f), (0.2f, 0.2f, 0.2f), density: 400f, id: "crate-1");
                s.CreateJoint(SandboxJointKind.Pin, boxId, -1, null, null, (1.5f, 1.2f, 0.2f));
                s.Play();
                for (int t = 0; t < 240; t++) s.Step();
                s.Poke(boxId, -1, new BodyPoint(1.5f, 1.0f, 0.2f), new BodyPoint(2.0f, 0.5f, 0f));
                var hit = s.Raycast(new BodyPoint(0f, 1.3f, 2f), new BodyPoint(0f, 0f, -4f));
                Check(hit is { IsGround: false, EntityId: "fella-1" }, "expected raycast to hit fella-1");
                Check(s.Wound(hit!.Value.EntityId, hit.Value.PartIndex, hit.Value.Point, hit.Value.Normal), "wound failed");
                for (int t = 0; t < 240; t++) s.Step();

                var v = s.View;
                return (v.PositionX.ToArray(), v.PositionY.ToArray(), v.PositionZ.ToArray(), v.RotationW.ToArray(),
                    s.GetFellaState("fella-1")!.Value, s.BloodView);
            }

            var a = RunOnce();
            var b = RunOnce();
            Check(a.PosX.Length == b.PosX.Length, "lane count differs");
            for (int i = 0; i < a.PosX.Length; i++)
            {
                Check(a.PosX[i] == b.PosX[i] && a.PosY[i] == b.PosY[i] && a.PosZ[i] == b.PosZ[i] && a.RotW[i] == b.RotW[i],
                    $"lane {i} diverged between deterministic runs");
            }
            Check(a.Fella == b.Fella, "Fella state diverged");
            Check(a.Blood == b.Blood, "BloodView diverged");
        }),

        ("sandbox: multi-Fella + prop spawn, duplicate, resize, freeze, and remove with airway sensor teardown", () =>
        {
            using var s = new SandboxSession();
            var fella1 = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Office, name: "Worker 1");
            var fella2 = s.SpawnFella((2f, 0f, 0f), FellaBrainKind.Chamber, name: "Worker 2");
            var prop1 = s.SpawnProp(SandboxPropShape.Sphere, (0f, 3f, 2f), (0.2f, 0.2f, 0.2f), frozen: true, name: "Orb");
            var prop2 = s.DuplicateEntity(prop1, (1f, 0f, 0f));
            s.RenameEntity(prop2, "Orb Copy");
            s.SetPropSize(prop2, (0.35f, 0.35f, 0.35f));

            Check(s.Entities.Count == 4, $"expected 4 entities, got {s.Entities.Count}");
            Check(s.Entities.Single(e => e.Id == prop2).Name == "Orb Copy", "rename failed");

            s.Play();
            for (int t = 0; t < 120; t++) s.Step();
            float frozenY = s.Entities.Single(e => e.Id == prop1).Y;
            Check(MathF.Abs(frozenY - 3f) < 0.01f, $"frozen prop moved to Y={frozenY}");

            s.SetEntityFrozen(prop1, false);
            for (int t = 0; t < 60; t++) s.Step();
            float fallingY = s.Entities.Single(e => e.Id == prop1).Y;
            Check(fallingY < 2.8f, $"unfrozen prop did not fall (Y={fallingY})");

            // Wound fella1, step, then remove fella1 (including airway sensors) while fella2 survives.
            var hit1 = s.Raycast(new BodyPoint(0f, 1.3f, 2f), new BodyPoint(0f, 0f, -4f));
            Check(hit1 is { IsGround: false } && hit1.Value.EntityId == fella1, "did not hit fella1");
            Check(s.Wound(fella1, hit1!.Value.PartIndex, hit1.Value.Point, hit1.Value.Normal), "wound fella1 failed");
            for (int t = 0; t < 120; t++) s.Step();
            Check(s.RemoveEntity(fella1), "RemoveEntity fella1 returned false");
            Check(s.GetFellaState(fella1) is null, "removed fella1 still returned state");

            // Wound fella2 and step; switch brain via SetFellaBrain to verify fresh Physiology + Blood.ClearWounds.
            var hit2 = s.Raycast(new BodyPoint(2f, 1.3f, 2f), new BodyPoint(0f, 0f, -4f));
            Check(hit2 is { IsGround: false } && hit2.Value.EntityId == fella2, "did not hit fella2");
            Check(s.Wound(fella2, hit2!.Value.PartIndex, hit2.Value.Point, hit2.Value.Normal), "wound fella2 failed");
            for (int t = 0; t < 120; t++) s.Step();
            double emittedBefore = s.BloodView.TotalEmitted;
            Check(emittedBefore > 0.0, "no blood emitted");

            s.SetFellaBrain(fella2, FellaBrainKind.Passive);
            var st2 = s.GetFellaState(fella2)!.Value;
            Check(st2.Brain == FellaBrainKind.Passive && st2.BloodLoss == 0.0 && st2.GoalId == "passive", "SetFellaBrain did not reset mind/physiology");
            Check(s.BloodView.TotalBacklog == 0.0, $"ClearWounds left backlog {s.BloodView.TotalBacklog}");
            for (int t = 0; t < 120; t++) s.Step();
            Check(s.BloodView.TotalEmitted == emittedBefore, "cleared wounds continued emitting blood");
        }),

        ("sandbox: raycast, cursor grab, poke, and wound emit blood and report pick hit metadata", () =>
        {
            using var s = new SandboxSession();
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive);
            var box = s.SpawnProp(SandboxPropShape.Box, (2f, 0.25f, 0f), (0.25f, 0.25f, 0.25f), density: 200f);

            var groundHit = s.Raycast(new BodyPoint(-3f, 2f, 0f), new BodyPoint(0f, -5f, 0f));
            Check(groundHit is { IsGround: true, PartIndex: -1, StableId: 1 }, "expected ground pick hit");
            Check(s.PartOf(1) is null, "ground should not map in PartOf");

            var propHit = s.Raycast(new BodyPoint(2f, 2f, 0f), new BodyPoint(0f, -4f, 0f));
            Check(propHit is { IsGround: false, PartIndex: -1 } && propHit.Value.EntityId == box, "expected prop pick hit");
            Check(s.PartOf(propHit!.Value.StableId) == (box, -1), "PartOf failed for prop");

            s.Play();
            s.BeginGrab(box, -1, propHit.Value.Point, stiffness: 15f, damping: 0.8f, maxForce: 1000f);
            s.MoveGrab(new BodyPoint(2f, 2.0f, 1.0f));
            for (int t = 0; t < 60; t++) s.Step();
            s.EndGrab();
            var movedProp = s.Entities.Single(e => e.Id == box);
            Check(movedProp.Y > 1.0f && movedProp.Z > 0.3f, $"grab did not move prop: ({movedProp.X}, {movedProp.Y}, {movedProp.Z})");

            var fellaHit = s.Raycast(new BodyPoint(0f, 1.3f, 2f), new BodyPoint(0f, 0f, -4f));
            Check(fellaHit is { IsGround: false } && fellaHit.Value.EntityId == fella && fellaHit.Value.PartIndex >= 0, "expected Fella part hit");
            Check(s.PartOf(fellaHit!.Value.StableId) == (fella, fellaHit.Value.PartIndex), "PartOf failed for Fella");

            s.Poke(fella, fellaHit.Value.PartIndex, fellaHit.Value.Point, new BodyPoint(0f, 0f, -8f));
            Check(s.Wound(fella, fellaHit.Value.PartIndex, fellaHit.Value.Point, fellaHit.Value.Normal), "Wound failed");
            for (int t = 0; t < 240; t++) s.Step();
            Check(s.BloodView.TotalEmitted > 0.0, "wound did not emit blood");
            Check(s.GetFellaState(fella)!.Value.BloodLoss > 0.0, "physiology did not lose blood");
        }),

        ("sandbox: user weld joint create, remove, overload-break, and ResetToSetup restore", () =>
        {
            using var s = new SandboxSession();
            var heavy = s.SpawnProp(SandboxPropShape.Box, (0f, 3f, 0f), (0.4f, 0.4f, 0.4f), density: 2000f);
            var j1 = s.CreateJoint(SandboxJointKind.Weld, heavy, -1, null, null, (0f, 3f, 0f), breakForce: 10f);
            var j2 = s.CreateJoint(SandboxJointKind.Revolute, heavy, -1, null, null, (0f, 3f, 0f));
            Check(s.Joints.Count == 2, "expected 2 user joints");
            Check(s.RemoveJoint(j2) && s.Joints.Count == 1, "RemoveJoint failed");

            s.Play();
            for (int t = 0; t < 40; t++) s.Step();
            Check(s.Joints.Count == 0, $"expected overloaded weld '{j1}' to break, still have {s.Joints.Count}");
            for (int t = 0; t < 120; t++) s.Step();
            float fallenY = s.Entities.Single(e => e.Id == heavy).Y;
            Check(fallenY < 2.2f, $"prop did not fall after joint broke (Y={fallenY})");

            s.ResetToSetup();
            Check(s.Mode == SandboxMode.Edit && s.TickIndex == 0, "ResetToSetup did not reset mode/tick");
            Check(s.Joints.Count == 1 && s.Joints[0].Id == j1, "ResetToSetup did not restore authored joint");
            Check(MathF.Abs(s.Entities.Single(e => e.Id == heavy).Y - 3f) < 1e-4f, "ResetToSetup did not restore prop position");
        }),

        ("sandbox: default BeginGrab lifts Crate, Heavy Sphere, Steel Block, and unrestrained Fella", () =>
        {
            using var s = new SandboxSession();
            var crate = s.SpawnProp(SandboxPropShape.Box, (-2f, 0.30f, 0f), (0.25f, 0.25f, 0.25f), density: 400f, name: "Crate");
            var sphere = s.SpawnProp(SandboxPropShape.Sphere, (0f, 0.35f, 0f), (0.25f, 0.25f, 0.25f), density: 3000f, name: "Heavy Sphere");
            var steel = s.SpawnProp(SandboxPropShape.Box, (2f, 0.35f, 0f), (0.25f, 0.25f, 0.25f), density: 7800f, name: "Steel Block");
            var fella = s.SpawnFella((4f, 0f, 0f), FellaBrainKind.Passive, restrained: false, name: "Fella");

            s.Play();
            foreach (var (id, part, target) in new[]
            {
                (crate, -1, new BodyPoint(-2f, 1.4f, 0f)),
                (sphere, -1, new BodyPoint(0f, 1.45f, 0f)),
                (steel, -1, new BodyPoint(2f, 1.45f, 0f)),
                (fella, SeatedPuppet.Plan.PartIndex("Torso"), new BodyPoint(4f, 2.2f, 0f)),
            })
            {
                float y0 = s.Entities.Single(e => e.Id == id).Y;
                var pos = s.Entities.Single(e => e.Id == id);
                s.BeginGrab(id, part, new BodyPoint(pos.X, part >= 0 ? y0 + 0.3f : y0, pos.Z));
                s.MoveGrab(target);
                for (int t = 0; t < 60; t++) s.Step();
                s.EndGrab();
                float y1 = s.Entities.Single(e => e.Id == id).Y;
                Check(y1 - y0 > 0.3f, $"default BeginGrab did not lift {id} > 0.3 m ({y0:0.00} -> {y1:0.00})");
            }
        }),

        ("sandbox: two welded 50 kg Crates lift together under default BeginGrab with live JointOrigin", () =>
        {
            using var s = new SandboxSession();
            var a = s.SpawnProp(SandboxPropShape.Box, (-0.5f, 0.30f, 0f), (0.25f, 0.25f, 0.25f), density: 400f, name: "Crate A");
            var b = s.SpawnProp(SandboxPropShape.Box, (0.05f, 0.30f, 0f), (0.25f, 0.25f, 0.25f), density: 400f, name: "Crate B");
            var jid = s.CreateJoint(SandboxJointKind.Weld, a, -1, b, -1, (-0.225f, 0.30f, 0f));

            var a0 = s.Entities.Single(e => e.Id == a);
            var b0 = s.Entities.Single(e => e.Id == b);
            float initialGap = MathF.Sqrt((a0.X - b0.X) * (a0.X - b0.X) + (a0.Y - b0.Y) * (a0.Y - b0.Y) + (a0.Z - b0.Z) * (a0.Z - b0.Z));
            var jo0 = s.JointOrigin(jid);
            Check(jo0.HasValue, "JointOrigin should return live coordinates");

            s.Play();
            s.BeginGrab(a, -1, new BodyPoint(a0.X, a0.Y, a0.Z));
            s.MoveGrab(new BodyPoint(a0.X, 1.5f, 0f));
            for (int t = 0; t < 60; t++) s.Step();
            s.EndGrab();

            var a1 = s.Entities.Single(e => e.Id == a);
            var b1 = s.Entities.Single(e => e.Id == b);
            float finalGap = MathF.Sqrt((a1.X - b1.X) * (a1.X - b1.X) + (a1.Y - b1.Y) * (a1.Y - b1.Y) + (a1.Z - b1.Z) * (a1.Z - b1.Z));
            var jo1 = s.JointOrigin(jid)!.Value;
            Check(a1.Y - a0.Y > 0.3f && b1.Y - b0.Y > 0.3f, $"welded crates did not lift together (A={a1.Y:0.00}, B={b1.Y:0.00})");
            Check(MathF.Abs(finalGap - initialGap) < 0.05f, $"welded crates separated (gap {initialGap:0.00} -> {finalGap:0.00})");
            Check(jo1.Y - jo0!.Value.Y > 0.3f, $"JointOrigin did not move with welded pair ({jo0.Value.Y:0.00} -> {jo1.Y:0.00})");
        }),

        ("sandbox: 3 consecutive Pokes each strictly increase Crate displacement and BodyMass matches View.Mass", () =>
        {
            using var s = new SandboxSession();
            var crate = s.SpawnProp(SandboxPropShape.Box, (0f, 0.30f, 0f), (0.25f, 0.25f, 0.25f), density: 400f, name: "Crate");
            float mass = s.BodyMass(crate, -1);
            Check(MathF.Abs(mass - 50f) < 0.5f, $"expected ~50 kg Crate mass, got {mass}");

            var start = s.Entities.Single(e => e.Id == crate);
            float impulseMag = Math.Clamp(mass * 4.5f, 15f, 5000f);
            s.Play();
            float prevDisp = 0f;
            for (int k = 0; k < 3; k++)
            {
                var cur = s.Entities.Single(e => e.Id == crate);
                s.Poke(crate, -1, new BodyPoint(cur.X, cur.Y, cur.Z), new BodyPoint(0f, impulseMag * 0.12f, -impulseMag));
                for (int t = 0; t < 15; t++) s.Step();
                var after = s.Entities.Single(e => e.Id == crate);
                float disp = MathF.Sqrt((after.X - start.X) * (after.X - start.X) + (after.Z - start.Z) * (after.Z - start.Z));
                Check(disp > prevDisp + 0.05f, $"poke {k + 1} did not strictly increase displacement ({prevDisp:0.000} -> {disp:0.000})");
                prevDisp = disp;
            }
        }),

        ("sandbox: free Passive Fella stands upright with breathing, drops from Y=3.0 m, and collapses when dead", () =>
        {
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false, slowScale: 200.0);
                s.Play();
                for (int t = 0; t < 360; t++) s.Step();
                var st1 = s.GetFellaState(fella)!.Value;
                Check(st1.Pelvis.Y > 0.90f && st1.Head.Y > 1.50f,
                    $"free Fella did not stay upright after 360 ticks (Pelvis.Y={st1.Pelvis.Y:0.00}, Head.Y={st1.Head.Y:0.00})");

                // Measure breathing motion over 2 s (240 ticks)
                var minHand = st1.HandL;
                var maxHand = st1.HandL;
                var minHead = st1.Head;
                var maxHead = st1.Head;
                for (int t = 0; t < 240; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    minHand = new BodyPoint(MathF.Min(minHand.X, st.HandL.X), MathF.Min(minHand.Y, st.HandL.Y), MathF.Min(minHand.Z, st.HandL.Z));
                    maxHand = new BodyPoint(MathF.Max(maxHand.X, st.HandL.X), MathF.Max(maxHand.Y, st.HandL.Y), MathF.Max(maxHand.Z, st.HandL.Z));
                    minHead = new BodyPoint(MathF.Min(minHead.X, st.Head.X), MathF.Min(minHead.Y, st.Head.Y), MathF.Min(minHead.Z, st.Head.Z));
                    maxHead = new BodyPoint(MathF.Max(maxHead.X, st.Head.X), MathF.Max(maxHead.Y, st.Head.Y), MathF.Max(maxHead.Z, st.Head.Z));
                }
                float handSpan = MathF.Sqrt((maxHand.X - minHand.X) * (maxHand.X - minHand.X) + (maxHand.Y - minHand.Y) * (maxHand.Y - minHand.Y) + (maxHand.Z - minHand.Z) * (maxHand.Z - minHand.Z));
                float headSpan = MathF.Sqrt((maxHead.X - minHead.X) * (maxHead.X - minHead.X) + (maxHead.Y - minHead.Y) * (maxHead.Y - minHead.Y) + (maxHead.Z - minHead.Z) * (maxHead.Z - minHead.Z));
                Check(MathF.Max(handSpan, headSpan) > 0.002f, $"Passive Fella showed no breathing motion over 2 s (hand={handSpan:0.0000}, head={headSpan:0.0000})");

                // Wound major vessels (both carotids + femoral) so blood loss kills Fella -> must collapse to floor (Head.Y < 0.60)
                int headPart = SeatedPuppet.Plan.PartIndex("Head");
                int thighLPart = SeatedPuppet.Plan.PartIndex("Thigh", Lodur.Side.Left);
                int thighRPart = SeatedPuppet.Plan.PartIndex("Thigh", Lodur.Side.Right);
                var v = s.View;
                foreach (var (part, localPt) in new[]
                {
                    (headPart, (0.0778f, -0.0778f, 0f)),
                    (headPart, (-0.0778f, -0.0778f, 0f)),
                    (thighLPart, (-0.0495f, 0.12f, 0.0495f)),
                    (thighRPart, (0.0495f, 0.12f, 0.0495f)),
                })
                {
                    var wp = new BodyPoint(st1.Pelvis.X, st1.Pelvis.Y, st1.Pelvis.Z);
                    // Raycast or transform via part center from View
                    for (int lane = 0; lane < v.Count; lane++)
                    {
                        if (s.PartOf(v.StableId[lane]) == (fella, part))
                        {
                            var q = new Quat(v.RotationX[lane], v.RotationY[lane], v.RotationZ[lane], v.RotationW[lane]);
                            q.Rotate(localPt.Item1, localPt.Item2, localPt.Item3, out float rx, out float ry, out float rz);
                            wp = new BodyPoint(v.PositionX[lane] + rx, v.PositionY[lane] + ry, v.PositionZ[lane] + rz);
                            break;
                        }
                    }
                    Check(s.Wound(fella, part, wp, new BodyPoint(0f, 0f, 1f)), $"vessel wound failed on part {part}");
                }
                for (int t = 0; t < 4800 && !s.GetFellaState(fella)!.Value.Dead; t++) s.Step();
                Check(s.GetFellaState(fella)!.Value.Dead, "heavily wounded Fella did not die");
                for (int t = 0; t < 360; t++) s.Step();
                var deadSt = s.GetFellaState(fella)!.Value;
                Check(deadSt.Head.Y < 0.60f, $"dead Fella did not collapse (Head.Y={deadSt.Head.Y:0.00})");
            }

            // Drop from Y=3.0 m: upright assist must fade above AssistFadeEndY so Fella falls under gravity
            using (var sDrop = new SandboxSession())
            {
                var fella = sDrop.SpawnFella((0f, 3.0f, 0f), FellaBrainKind.Passive, restrained: false);
                float y0 = sDrop.GetFellaState(fella)!.Value.Pelvis.Y;
                sDrop.Play();
                for (int t = 0; t < 120; t++) sDrop.Step();
                float y1 = sDrop.GetFellaState(fella)!.Value.Pelvis.Y;
                Check(y0 > 3.8f && y1 < 1.6f, $"free Fella dropped from Y=3.0 m did not fall under gravity ({y0:0.00} -> {y1:0.00})");
            }
        }),

        ("sandbox: ResetToSetup restores Play-mode ReleaseFellaRestraints, moved props, and clears blood", () =>
        {
            using var s = new SandboxSession();
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Office, restrained: true);
            var prop = s.SpawnProp(SandboxPropShape.Capsule, (2f, 1.5f, 0f), (0.15f, 0.3f, 0f));

            s.Play();
            s.ReleaseFellaRestraints(fella);
            Check(!s.GetFellaState(fella)!.Value.Restrained, "Play-mode ReleaseFellaRestraints did not release");
            s.Poke(prop, -1, new BodyPoint(2f, 1.5f, 0f), new BodyPoint(5f, 2f, 0f));
            var hit = s.Raycast(new BodyPoint(0f, 1.3f, 2f), new BodyPoint(0f, 0f, -4f));
            Check(hit is not null && s.Wound(fella, hit.Value.PartIndex, hit.Value.Point, hit.Value.Normal), "wound failed");
            for (int t = 0; t < 360; t++) s.Step();
            Check(s.BloodView.TotalEmitted > 0.0, "expected blood emitted");

            s.ResetToSetup();
            var st = s.GetFellaState(fella)!.Value;
            Check(st.Restrained, "ResetToSetup did not restore Fella restraint");
            var restoredProp = s.Entities.Single(e => e.Id == prop);
            Check(MathF.Abs(restoredProp.X - 2f) < 1e-4f && MathF.Abs(restoredProp.Y - 1.5f) < 1e-4f, "ResetToSetup did not restore prop");
            Check(s.BloodView.LiveDrops == 0 && s.BloodView.WetCount == 0 && s.BloodView.TotalEmitted == 0.0, "ResetToSetup did not clear Blood");
        }),

        ("sandbox: all 3 presets load and step (PainBoxChamber pain/break, Office arousal)", () =>
        {
            using (var empty = new SandboxSession())
            {
                empty.LoadScene(SandboxPresets.EmptyFloor());
                Check(empty.Entities.Count == 0, "EmptyFloor should have 0 entities");
                empty.Play();
                for (int t = 0; t < 60; t++) empty.Step();
                Check(empty.TickIndex == 60, "EmptyFloor did not step");
            }

            foreach (ulong chamberSeed in new ulong[] { 1, 42 })
            {
                using var chamber = new SandboxSession();
                var scene = SandboxPresets.PainBoxChamber();
                scene.Seed = chamberSeed;
                chamber.LoadScene(scene);
                chamber.Play();
                double maxPain = 0.0;
                for (int t = 0; t < 2400; t++)
                {
                    chamber.Step();
                    var st = chamber.GetFellaState("fella-1")!.Value;
                    if (st.Pain > maxPain) maxPain = st.Pain;
                    if (st.WillBroken && st.GoalId == ChamberBrain.WithdrawId) break;
                }
                var finalSt = chamber.GetFellaState("fella-1")!.Value;
                Check(maxPain > 0.0, $"PainBoxChamber (seed={chamberSeed}) pain never rose");
                Check(finalSt.WillBroken && finalSt.GoalId == ChamberBrain.WithdrawId,
                    $"PainBoxChamber (seed={chamberSeed}) did not break and withdraw (WillBroken={finalSt.WillBroken}, Goal={finalSt.GoalId})");

                // After withdrawal, the arm must clear pain-box-1 completely so pain decays instead of staying pinned.
                double painAt2 = 0, painAt5 = 0, painAt10 = 0;
                for (int t = 1; t <= 1200; t++)
                {
                    chamber.Step();
                    if (t == 240) painAt2 = chamber.GetFellaState("fella-1")!.Value.Pain;
                    if (t == 600) painAt5 = chamber.GetFellaState("fella-1")!.Value.Pain;
                    if (t == 1200) painAt10 = chamber.GetFellaState("fella-1")!.Value.Pain;
                }
                var settledSt = chamber.GetFellaState("fella-1")!.Value;
                Check(painAt10 < painAt5 && painAt5 < painAt2 && settledSt.Consciousness > 0.85,
                    $"PainBoxChamber (seed={chamberSeed}) pain stayed pinned after withdrawal (pain@2s={painAt2:F3}, pain@5s={painAt5:F3}, pain@10s={painAt10:F3}, cons={settledSt.Consciousness:F3})");
            }

            using (var office = new SandboxSession())
            {
                office.LoadScene(SandboxPresets.Office());
                Check(office.Entities.Count == 11, $"expected 11 entities in Office preset, got {office.Entities.Count}");
                var printer = office.Entities.Single(e => e.Id == "emitter-printer");
                var phone = office.Entities.Single(e => e.Id == "emitter-desk-phone");
                var light = office.Entities.Single(e => e.Id == "emitter-ceiling-light");
                var desktop = office.Entities.Single(e => e.Id == "emitter-desktop-interrupt");
                Check(printer.X != phone.X && light.Y > desktop.Y && desktop.Y > 0.76f,
                    "Office emitters should be spread out on desk and ceiling instead of stacked");
                office.Play();
                double maxArousal = 0.0;
                for (int t = 0; t < 1200; t++)
                {
                    office.Step();
                    var st = office.GetFellaState("fella-1")!.Value;
                    if (st.Arousal > maxArousal) maxArousal = st.Arousal;
                }
                Check(maxArousal > 0.0, $"Office arousal never rose (max={maxArousal})");
            }
        }),

        ("sandbox: CultCache .cc SaveScene, reopen, ListSavedScenes, LoadSavedScene, deterministic sim, and DeleteSavedScene", () =>
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"bds-cc-{Guid.NewGuid():N}");
            string storePath = Path.Combine(tempDir, "scenes.cc");
            try
            {
                SandboxFellaState refFella;
                float refPropY;
                using (var store = new SandboxSceneStore(storePath))
                using (var s = new SandboxSession(store))
                {
                    s.LoadScene(SandboxPresets.PainBoxChamber());
                    var prop = s.SpawnProp(SandboxPropShape.Box, (1f, 2f, 0f), (0.2f, 0.2f, 0.2f), id: "crate-1");
                    s.CreateJoint(SandboxJointKind.Weld, prop, -1, null, null, (1f, 2f, 0f), id: "weld-1");
                    s.SaveScene("arena-1", "My Arena");
                    s.Play();
                    for (int t = 0; t < 180; t++) s.Step();
                    refFella = s.GetFellaState("fella-1")!.Value;
                    refPropY = s.Entities.Single(e => e.Id == "crate-1").Y;
                }

                Check(File.Exists(storePath), ".cc store file was not created");
                Check(!Directory.EnumerateFiles(tempDir, "*.json").Any(), "JSON file should not exist in store directory");

                using (var store2 = new SandboxSceneStore(storePath))
                using (var s2 = new SandboxSession(store2))
                {
                    var list = s2.ListSavedScenes();
                    Check(list.Count == 1 && list[0].Key == "arena-1" && list[0].Name == "My Arena",
                        $"unexpected scene list count={list.Count}");
                    Check(s2.LoadSavedScene("arena-1"), "LoadSavedScene returned false");
                    Check(s2.Entities.Count == 3 && s2.Joints.Count == 1, "loaded entity/joint count mismatch");

                    s2.Play();
                    for (int t = 0; t < 180; t++) s2.Step();
                    Check(s2.GetFellaState("fella-1")!.Value == refFella, "reloaded scene simulation diverged");
                    Check(s2.Entities.Single(e => e.Id == "crate-1").Y == refPropY, "reloaded prop Y diverged");

                    Check(s2.DeleteSavedScene("arena-1"), "DeleteSavedScene returned false");
                    Check(s2.ListSavedScenes().Count == 0, "scene list not empty after delete");
                }

                using (var store3 = new SandboxSceneStore(storePath))
                {
                    Check(store3.List().Count == 0 && store3.Load("arena-1") is null, "deleted scene survived store reopen");
                }
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    try { Directory.Delete(tempDir, recursive: true); } catch { }
                }
            }
        }),

        ("sandbox: Validate rejects non-body joints, self-joints, and out-of-range Fella parts; LoadScene is atomic on failure", () =>
        {
            using var s = new SandboxSession();
            s.LoadScene(SandboxPresets.PainBoxChamber());
            var crate = s.SpawnProp(SandboxPropShape.Box, (1.5f, 1.0f, 0f), (0.2f, 0.2f, 0.2f), id: "crate-1");
            s.CreateJoint(SandboxJointKind.Weld, crate, -1, null, null, (1.5f, 1.0f, 0f), id: "weld-1");
            var beforeSetup = s.ExportScene();

            static SandboxSceneDef MakeBaseScene(SandboxJointDef badJoint)
            {
                var scene = SandboxPresets.Office();
                scene.Entities.Add(new SandboxEntityDef
                {
                    Id = "prop-1",
                    Name = "Prop",
                    Kind = SandboxEntityKind.Prop,
                    Shape = SandboxPropShape.Box,
                    X = 1f, Y = 1f, Z = 0f,
                    SizeX = 0.2f, SizeY = 0.2f, SizeZ = 0.2f,
                });
                scene.Entities.Add(new SandboxEntityDef
                {
                    Id = "pain-1",
                    Name = "Pain",
                    Kind = SandboxEntityKind.PainBox,
                    X = 0f, Y = 1f, Z = 0.5f,
                    SizeX = 0.2f, SizeY = 0.2f, SizeZ = 0.2f,
                });
                scene.Joints.Add(badJoint);
                return scene;
            }

            var emitterId = SandboxPresets.Office().Entities.First(e => e.Kind == SandboxEntityKind.Emitter).Id;
            var invalidJoints = new SandboxJointDef[]
            {
                new() { Id = "j-pain-a", EntityAId = "pain-1", PartAIndex = -1 },
                new() { Id = "j-emit-b", EntityAId = "prop-1", PartAIndex = -1, EntityBId = emitterId, PartBIndex = -1 },
                new() { Id = "j-self-prop", EntityAId = "prop-1", PartAIndex = -1, EntityBId = "prop-1", PartBIndex = -1 },
                new() { Id = "j-self-fella", EntityAId = "fella-1", PartAIndex = 0, EntityBId = "fella-1", PartBIndex = 0 },
                new() { Id = "j-self-fella-diff", EntityAId = "fella-1", PartAIndex = 0, EntityBId = "fella-1", PartBIndex = 1 },
                new() { Id = "j-fella-neg-a", EntityAId = "fella-1", PartAIndex = -1 },
                new() { Id = "j-fella-oob-a", EntityAId = "fella-1", PartAIndex = 19 },
                new() { Id = "j-fella-null-b", EntityAId = "prop-1", PartAIndex = -1, EntityBId = "fella-1", PartBIndex = null },
                new() { Id = "j-fella-oob-b", EntityAId = "prop-1", PartAIndex = -1, EntityBId = "fella-1", PartBIndex = 19 },
            };

            foreach (var badJoint in invalidJoints)
            {
                var badScene = MakeBaseScene(badJoint);
                bool validateThrew = false;
                try { badScene.Validate(); } catch (ArgumentException) { validateThrew = true; }
                Check(validateThrew, $"Validate did not reject invalid joint '{badJoint.Id}'");

                bool loadThrew = false;
                try { s.LoadScene(badScene); } catch (ArgumentException) { loadThrew = true; }
                Check(loadThrew, $"LoadScene did not reject invalid joint '{badJoint.Id}'");

                Check(s.Entities.Count == 3 && s.Joints.Count == 1,
                    $"failed LoadScene '{badJoint.Id}' mutated live world (entities={s.Entities.Count}, joints={s.Joints.Count})");
                var currentSetup = s.ExportScene();
                Check(currentSetup.Name == beforeSetup.Name && currentSetup.Entities.Count == beforeSetup.Entities.Count && currentSetup.Joints.Count == beforeSetup.Joints.Count,
                    $"failed LoadScene '{badJoint.Id}' mutated _setup");
            }

            // Valid Fella-to-Prop joint with part index in 0..18 loads cleanly.
            var validScene = MakeBaseScene(new SandboxJointDef
            {
                Id = "j-valid-fella",
                Kind = SandboxJointKind.Pin,
                EntityAId = "fella-1",
                PartAIndex = 0,
                EntityBId = "prop-1",
                PartBIndex = -1,
                AnchorX = 0f, AnchorY = 1.11f, AnchorZ = 0f,
            });
            s.LoadScene(validScene);
            Check(s.Joints.Count == 1 && s.Joints[0].Id == "j-valid-fella", "valid Fella-to-Prop joint failed to load");
        }),

        ("sandbox: SetFellaBrain clears airway Expel backlog and prevents phantom drops", () =>
        {
            using var s = new SandboxSession(blood: new BloodParameters { MaxDropsPerTick = 1 });
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Office);
            int headPart = SeatedPuppet.Plan.PartIndex("Head");
            var v = s.View;
            int headLane = -1;
            for (int i = 0; i < v.Count; i++)
            {
                if (s.PartOf(v.StableId[i]) == (fella, headPart)) { headLane = i; break; }
            }
            Check(headLane >= 0, "could not locate Head lane");
            var q = new Quat(v.RotationX[headLane], v.RotationY[headLane], v.RotationZ[headLane], v.RotationW[headLane]);
            q.Rotate(0f, -0.0778f, 0.0778f, out float ox, out float oy, out float oz);
            q.Rotate(0f, -0.70710677f, 0.70710677f, out float nx, out float ny, out float nz);
            var hitPoint = new BodyPoint(v.PositionX[headLane] + ox, v.PositionY[headLane] + oy, v.PositionZ[headLane] + oz);
            var hitNormal = new BodyPoint(nx, ny, nz);
            Check(s.Wound(fella, headPart, hitPoint, hitNormal), "larynx wound failed");

            s.Play();
            for (int t = 0; t < 1200; t++)
            {
                s.Step();
                if (s.BloodView.TotalExpelBacklog > 2.0 * new BloodParameters().DropVolume) break;
            }
            Check(s.BloodView.TotalExpelBacklog > 0.0, $"expected airway expel backlog > 0, got {s.BloodView.TotalExpelBacklog}");

            double emittedBefore = s.BloodView.TotalEmitted;
            double expelledBefore = s.BloodView.TotalExpelled;
            s.SetFellaBrain(fella, FellaBrainKind.Passive);

            Check(s.BloodView.TotalBacklog == 0.0, $"SetFellaBrain left wound backlog {s.BloodView.TotalBacklog}");
            Check(s.BloodView.TotalExpelBacklog == 0.0, $"SetFellaBrain left airway expel backlog {s.BloodView.TotalExpelBacklog}");

            for (int t = 0; t < 120; t++) s.Step();
            Check(s.BloodView.TotalExpelled == expelledBefore, $"phantom airway drops expelled after SetFellaBrain ({expelledBefore} -> {s.BloodView.TotalExpelled})");
            Check(s.BloodView.TotalEmitted == emittedBefore, $"phantom drops emitted after SetFellaBrain ({emittedBefore} -> {s.BloodView.TotalEmitted})");
        }),

        ("sandbox: DuplicateEntity followed by SaveScene, reopen, and LoadSavedScene preserves distinct ElementIds", () =>
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"bds-dup-cc-{Guid.NewGuid():N}");
            string storePath = Path.Combine(tempDir, "scenes.cc");
            try
            {
                string prop1, prop2;
                using (var store1 = new SandboxSceneStore(storePath))
                using (var s1 = new SandboxSession(store1))
                {
                    prop1 = s1.SpawnProp(SandboxPropShape.Box, (0f, 1f, 0f), (0.2f, 0.2f, 0.2f), id: "crate-orig");
                    s1.SaveScene("base-scene", "Base");
                }

                using (var store2 = new SandboxSceneStore(storePath))
                using (var s2 = new SandboxSession(store2))
                {
                    Check(s2.LoadSavedScene("base-scene"), "failed to load base-scene");
                    prop2 = s2.DuplicateEntity(prop1, (1f, 0f, 0f), newId: "crate-dup");
                    s2.SaveScene("dup-scene", "Duplicated");
                }

                using (var store3 = new SandboxSceneStore(storePath))
                using (var s3 = new SandboxSession(store3))
                {
                    Check(s3.LoadSavedScene("dup-scene"), "failed to load dup-scene");
                    Check(s3.Entities.Count == 2, $"expected 2 entities after reload, got {s3.Entities.Count}");
                    var e1 = s3.Entities.Single(e => e.Id == prop1);
                    var e2 = s3.Entities.Single(e => e.Id == prop2);
                    Check(MathF.Abs(e1.X - 0f) < 1e-4f && MathF.Abs(e2.X - 1f) < 1e-4f, "loaded entity positions mismatch");
                }

                var reg = global::GameCult.Caching.CultDocumentRegistry.ForTypes(new[] { typeof(SandboxSceneDef) });
                using (var rawCache = global::GameCult.Caching.MessagePack.CultCacheMessagePack.Create(
                    storePath,
                    new global::GameCult.Caching.MessagePack.CultCacheOpenOptions { Registry = reg }))
                {
                    var doc = rawCache.Get<SandboxSceneDef>(new global::GameCult.Caching.CultRecordKey("dup-scene"));
                    Check(doc is not null && doc.Entities.Count == 2, "raw CultCache document missing duplicated entities");
                    string eid1 = doc!.Entities[0].ElementId;
                    string eid2 = doc.Entities[1].ElementId;
                    Check(!string.IsNullOrWhiteSpace(eid1) && !string.IsNullOrWhiteSpace(eid2) && eid1 != eid2,
                        $"expected distinct non-empty ElementIds, got '{eid1}' and '{eid2}'");
                }
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    try { Directory.Delete(tempDir, recursive: true); } catch { }
                }
            }
        }),

        ("sandbox: failed SaveScene does not mutate setup Name", () =>
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"bds-save-name-{Guid.NewGuid():N}");
            string storePath = Path.Combine(tempDir, "scenes.cc");
            try
            {
                using var store = new SandboxSceneStore(storePath);
                using var s = new SandboxSession(store);
                s.LoadScene(SandboxPresets.PainBoxChamber());
                string originalName = s.ExportScene().Name;

                bool threw = false;
                try { s.SaveScene("   ", "Mutated Name"); }
                catch (ArgumentException) { threw = true; }
                Check(threw, "SaveScene with whitespace key did not throw");
                Check(s.ExportScene().Name == originalName,
                    $"failed SaveScene mutated _setup.Name: '{originalName}' -> '{s.ExportScene().Name}'");
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    try { Directory.Delete(tempDir, recursive: true); } catch { }
                }
            }

            using var storeless = new SandboxSession();
            storeless.LoadScene(SandboxPresets.Office());
            bool missingStoreThrew = false;
            try { storeless.SaveScene("k", "Mutated"); }
            catch (InvalidOperationException) { missingStoreThrew = true; }
            Check(missingStoreThrew, "storeless SaveScene did not throw");
            Check(storeless.ExportScene().Name == "Bad Day at the Office", "storeless SaveScene mutated _setup.Name");
        }),

        ("sandbox: SetEntityTransform normalizes finite non-zero quaternions and rejects invalid rotations", () =>
        {
            using var s = new SandboxSession();
            var prop = s.SpawnProp(SandboxPropShape.Box, (0f, 1f, 0f), (0.2f, 0.2f, 0.2f));
            s.SetEntityTransform(prop, (1f, 2f, 3f), (0f, 0f, 0f, 2f));
            var snap = s.Entities.Single(e => e.Id == prop);
            float len = MathF.Sqrt(snap.RotX * snap.RotX + snap.RotY * snap.RotY + snap.RotZ * snap.RotZ + snap.RotW * snap.RotW);
            Check(MathF.Abs(len - 1f) < 1e-5f && MathF.Abs(snap.RotW - 1f) < 1e-5f,
                $"expected unit quaternion (0,0,0,1), got ({snap.RotX},{snap.RotY},{snap.RotZ},{snap.RotW})");

            s.SetEntityTransform(prop, (1f, 2f, 3f), (0f, 3f, 0f, 4f));
            snap = s.Entities.Single(e => e.Id == prop);
            Check(MathF.Abs(snap.RotY - 0.6f) < 1e-5f && MathF.Abs(snap.RotW - 0.8f) < 1e-5f,
                $"expected normalized (0,0.6,0,0.8), got ({snap.RotX},{snap.RotY},{snap.RotZ},{snap.RotW})");

            foreach (var badRot in new (float, float, float, float)[]
            {
                (0f, 0f, 0f, 0f),
                (float.NaN, 0f, 0f, 1f),
                (float.PositiveInfinity, 0f, 0f, 1f),
            })
            {
                bool threw = false;
                try { s.SetEntityTransform(prop, (1f, 2f, 3f), badRot); }
                catch (ArgumentException) { threw = true; }
                Check(threw, $"SetEntityTransform did not reject invalid rotation {badRot}");
            }

            s.Play();
            for (int t = 0; t < 10; t++) s.Step();
        }),

        ("sandbox: Fella traitSeed derives from Entity Id so removing an earlier Fella survives save/reload deterministically", () =>
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"bds-fella-seed-{Guid.NewGuid():N}");
            string storePath = Path.Combine(tempDir, "scenes.cc");
            try
            {
                SandboxFellaState before;
                string f2;
                using (var store1 = new SandboxSceneStore(storePath))
                using (var s1 = new SandboxSession(store1))
                {
                    var f1 = s1.SpawnFella((0f, 0f, 0f), FellaBrainKind.Office, id: "fella-a");
                    f2 = s1.SpawnFella((2f, 0f, 0f), FellaBrainKind.Office, id: "fella-b");
                    Check(s1.RemoveEntity(f1), "failed to remove first Fella");
                    s1.SpawnEmitter(Lodur.Channel.Audio, (2f, 1.6f, 1f), intensity: 0.5, id: "emit-1");
                    s1.SaveScene("det-f2", "Det F2");
                    s1.Play();
                    for (int t = 0; t < 240; t++) s1.Step();
                    before = s1.GetFellaState(f2)!.Value;
                }

                using (var store2 = new SandboxSceneStore(storePath))
                using (var s2 = new SandboxSession(store2))
                {
                    Check(s2.LoadSavedScene("det-f2"), "failed to load det-f2");
                    s2.Play();
                    for (int t = 0; t < 240; t++) s2.Step();
                    var after = s2.GetFellaState(f2)!.Value;
                    Check(before == after, $"Fella state diverged after remove-first + save + reload: {before} vs {after}");
                }
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    try { Directory.Delete(tempDir, recursive: true); } catch { }
                }
            }
        }),

        ("sandbox p2: untouched Office, Chamber, and Passive Fellas stay calm (pain < 0.05, no thrash) over 10 s", () =>
        {
            foreach (var (brain, restrained) in new[]
            {
                (FellaBrainKind.Office, false),
                (FellaBrainKind.Chamber, false),
                (FellaBrainKind.Passive, false),
                (FellaBrainKind.Chamber, true),
            })
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), brain, restrained: restrained);
                s.Play();
                double maxPain = 0.0;
                bool thrashed = false;
                for (int t = 0; t < 1200; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    if (st.Pain > maxPain) maxPain = st.Pain;
                    if (st.GoalId.Contains("thrash", StringComparison.Ordinal)) thrashed = true;
                }
                Console.WriteLine($"  rest {brain} (restr={restrained}): maxPain={maxPain:0.000}, thrash={thrashed}");
                Check(maxPain < 0.05, $"{brain} (restr={restrained}) rest pain exceeded 0.05 ({maxPain:0.000})");
                Check(!thrashed, $"{brain} (restr={restrained}) triggered involuntary thrash at rest");
            }
        }),

        ("sandbox p2: gentle Palm.Left pickup/hold and gentle torso sway stay pain < 0.15 with no KO or sever", () =>
        {
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                int palmL = SeatedPuppet.Plan.PartIndex("Palm", Lodur.Side.Left);
                var p0 = SeatedPuppet.Plan.Parts[palmL].Position;
                s.BeginGrab(fella, palmL, new BodyPoint(p0.X, p0.Y, p0.Z));
                s.Play();
                double maxPain = 0.0;
                double minConsc = 1.0;
                for (int t = 0; t < 1200; t++)
                {
                    float lift = MathF.Min(1f, t / 120f) * 0.6f;
                    s.MoveGrab(new BodyPoint(p0.X, p0.Y + lift, p0.Z));
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    if (st.Pain > maxPain) maxPain = st.Pain;
                    if (st.Consciousness < minConsc) minConsc = st.Consciousness;
                    Check(s.SeveredJointMask(fella) == 0u, $"gentle Palm.Left hold severed joint at tick {t}");
                }
                Console.WriteLine($"  gentle PalmL hold: maxPain={maxPain:0.000}, minConsc={minConsc:0.000}");
                Check(maxPain < 0.15, $"gentle Palm.Left hold pain >= 0.15 ({maxPain:0.000})");
                Check(minConsc > 0.25, $"gentle Palm.Left hold caused KO ({minConsc:0.000})");
            }

            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 10f, 0f), FellaBrainKind.Passive, restrained: false);
                int torso = SeatedPuppet.Plan.PartIndex("Torso");
                var st0 = s.GetFellaState(fella)!.Value;
                s.BeginGrab(fella, torso, new BodyPoint(st0.Pelvis.X, st0.Pelvis.Y + 0.30f, st0.Pelvis.Z));
                s.Play();
                double maxPain = 0.0;
                for (int t = 0; t < 600; t++)
                {
                    float x = t < 24 ? 0f : 0.25f * MathF.Sin(2f * MathF.PI * 1.0f * ((t - 24) / (float)Hz));
                    s.MoveGrab(new BodyPoint(x, 11.4f, 0f));
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    if (st.Pain > maxPain) maxPain = st.Pain;
                    Check(s.SeveredJointMask(fella) == 0u, $"gentle torso sway severed joint at tick {t}");
                }
                Console.WriteLine($"  gentle sway 0.25m@1Hz: maxPain={maxPain:0.000}");
                Check(maxPain < 0.15, $"gentle 0.25m@1Hz torso sway pain >= 0.15 ({maxPain:0.000})");
            }
        }),

        ("sandbox p2: Y=0.5 m drop causes no thrash or KO", () =>
        {
            using var s = new SandboxSession();
            var fella = s.SpawnFella((0f, 0.5f, 0f), FellaBrainKind.Passive, restrained: false);
            s.Play();
            double maxPain = 0.0;
            double minConsc = 1.0;
            bool thrashed = false;
            for (int t = 0; t < 1200; t++)
            {
                s.Step();
                var st = s.GetFellaState(fella)!.Value;
                if (st.Pain > maxPain) maxPain = st.Pain;
                if (st.Consciousness < minConsc) minConsc = st.Consciousness;
                if (st.GoalId.Contains("thrash", StringComparison.Ordinal)) thrashed = true;
            }
            Console.WriteLine($"  fall Y=0.5m: maxPain={maxPain:0.000}, minConsc={minConsc:0.000}, thrash={thrashed}");
            Check(!thrashed, "Y=0.5 m drop triggered thrash");
            Check(minConsc > 0.50, $"Y=0.5 m drop caused KO/low consciousness ({minConsc:0.000})");
        }),

        ("sandbox p2: head bash / fall from Y=4 m causes pain spike, collapse, temporary KO, and recovery within 15 s", () =>
        {
            using (var sUpright = new SandboxSession())
            {
                var fella = sUpright.SpawnFella((0f, 4.0f, 0f), FellaBrainKind.Passive, restrained: false);
                sUpright.Play();
                double maxPain = 0.0;
                double minConsc = 1.0;
                for (int t = 0; t < 600; t++)
                {
                    sUpright.Step();
                    var st = sUpright.GetFellaState(fella)!.Value;
                    if (st.Pain > maxPain) maxPain = st.Pain;
                    if (st.Consciousness < minConsc) minConsc = st.Consciousness;
                }
                var finalSt = sUpright.GetFellaState(fella)!.Value;
                Console.WriteLine($"  fall Y=4m upright: maxPain={maxPain:0.000}, minConsc={minConsc:0.000}, dead={finalSt.Dead}");
                Check(maxPain > 0.25, $"upright fall from Y=4.0 m did not spike pain enough ({maxPain:0.000})");
                Check(minConsc > 0.90, $"upright foot landing jumped Concussion to KO (minConsc={minConsc:0.000})");
                Check(!finalSt.Dead, $"upright fall from Y=4.0 m killed Fella ({finalSt.DeathCause})");
            }

            using var s = new SandboxSession();
            var tilted = s.SpawnFella((0f, 4.0f, 0f), FellaBrainKind.Passive, restrained: false);
            float rad = 45f * MathF.PI / 180f;
            s.SetEntityTransform(tilted, (0f, 4.0f, 0f), (MathF.Sin(rad / 2f), 0f, 0f, MathF.Cos(rad / 2f)));
            s.Play();
            double tiltedMaxPain = 0.0;
            double minConsciousness = 1.0;
            float minPelvisY = float.MaxValue;
            float minHeadY = float.MaxValue;
            bool koSeen = false;
            bool recovered = false;
            for (int t = 0; t < 1800; t++)
            {
                s.Step();
                var st = s.GetFellaState(tilted)!.Value;
                if (st.Pain > tiltedMaxPain) tiltedMaxPain = st.Pain;
                if (st.Consciousness < minConsciousness) minConsciousness = st.Consciousness;
                if (st.Consciousness <= 0.25)
                {
                    koSeen = true;
                    if (st.Pelvis.Y < minPelvisY) minPelvisY = st.Pelvis.Y;
                    if (st.Head.Y < minHeadY) minHeadY = st.Head.Y;
                }
                else if (koSeen && st.Consciousness > 0.50)
                {
                    recovered = true;
                }
            }
            var tiltedFinal = s.GetFellaState(tilted)!.Value;
            Console.WriteLine($"  fall Y=4m tilted: maxPain={tiltedMaxPain:0.000}, minConsc={minConsciousness:0.000}, endConsc={tiltedFinal.Consciousness:0.000}, dead={tiltedFinal.Dead}, minPY={minPelvisY:0.00}, minHY={minHeadY:0.00}, recovered={recovered}");
            Check(tiltedMaxPain > 0.25, $"tilted fall from Y=4.0 m did not spike pain enough ({tiltedMaxPain:0.000})");
            Check(minConsciousness <= 0.25, $"tilted fall from Y=4.0 m head strike did not knock Fella unconscious (minConsc={minConsciousness:0.000})");
            Check(!tiltedFinal.Dead, $"tilted fall from Y=4.0 m killed Fella ({tiltedFinal.DeathCause})");
            Check(minPelvisY < 0.55f && minHeadY < 0.60f,
                $"knocked-out Fella did not collapse (minPelvisY={minPelvisY:0.00}, minHeadY={minHeadY:0.00})");
            Check(recovered && tiltedFinal.Consciousness > 0.50,
                $"tilted fall from Y=4.0 m did not recover consciousness > 0.50 within 15 s (endConsc={tiltedFinal.Consciousness:0.000})");
        }),

        ("sandbox p2: 2x head slam causes Concussion KO without death and recovers within 15 s", () =>
        {
            using var s = new SandboxSession();
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
            int head = SeatedPuppet.Plan.PartIndex("Head");
            var h0 = SeatedPuppet.Plan.Parts[head].Position;
            s.BeginGrab(fella, head, new BodyPoint(h0.X, h0.Y, h0.Z));
            s.Play();
            double minConsc = 1.0;
            bool koSeen = false;
            bool recovered = false;
            for (int t = 0; t < 1800; t++)
            {
                if (t < 40) s.MoveGrab(new BodyPoint(0f, 1.5f, 0.3f));
                else if (t < 75) s.MoveGrab(new BodyPoint(0f, -0.5f, 0.3f));
                else if (t < 115) s.MoveGrab(new BodyPoint(0f, 1.65f, 0.3f));
                else if (t < 150) s.MoveGrab(new BodyPoint(0f, -0.5f, 0.3f));
                else if (t == 150) s.EndGrab();
                s.Step();
                var st = s.GetFellaState(fella)!.Value;
                if (st.Consciousness < minConsc) minConsc = st.Consciousness;
                if (st.Consciousness <= 0.25) koSeen = true;
                else if (koSeen && st.Consciousness > 0.50) recovered = true;
            }
            var finalSt = s.GetFellaState(fella)!.Value;
            Console.WriteLine($"  2x head slam: minConsc={minConsc:0.000}, endConsc={finalSt.Consciousness:0.000}, dead={finalSt.Dead}, recovered={recovered}");
            Check(minConsc <= 0.25, $"2x head slam did not knock Fella unconscious (minConsc={minConsc:0.000})");
            Check(!finalSt.Dead, $"2x head slam killed Fella ({finalSt.DeathCause})");
            Check(recovered && finalSt.Consciousness > 0.50, $"2x head slam did not recover within 15 s (endConsc={finalSt.Consciousness:0.000})");
        }),

        ("sandbox p2: violent midair motion raises pain > 0.30 with zero collisions without severing Spine or Elbow", () =>
        {
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 10.0f, 0f), FellaBrainKind.Passive, restrained: false);
                int torsoPart = SeatedPuppet.Plan.PartIndex("Torso");
                var st0 = s.GetFellaState(fella)!.Value;
                s.BeginGrab(fella, torsoPart, new BodyPoint(st0.Pelvis.X, st0.Pelvis.Y + 0.30f, st0.Pelvis.Z), stiffness: 45f, maxForce: 20000f);
                s.Play();
                for (int t = 0; t < 20; t++)
                {
                    s.Step();
                    Check(s.GetFellaState(fella)!.Value.Pelvis.Y > 5.0f, $"Fella fell near ground during warmup tick {t}");
                }
                double maxPain = 0.0;
                double minConsc = 1.0;
                for (int t = 0; t < 120; t++)
                {
                    float x = 0.9f * MathF.Sin(2f * MathF.PI * 4.0f * (t / (float)Hz));
                    s.MoveGrab(new BodyPoint(x, 11.4f, 0f));
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    Check(st.Pelvis.Y > 5.0f, $"Fella hit ground during midair whip tick {t} (Pelvis.Y={st.Pelvis.Y:0.00})");
                    if (st.Pain > maxPain) maxPain = st.Pain;
                    if (st.Consciousness < minConsc) minConsc = st.Consciousness;
                }
                Console.WriteLine($"  midair whip Torso: maxPain={maxPain:0.000}, minConsc={minConsc:0.000}, mask=0x{s.SeveredJointMask(fella):X}");
                Check(maxPain > 0.30, $"violent midair Torso motion did not raise pain > 0.30 ({maxPain:0.000})");
                Check(minConsc > 0.70, $"midair Torso whip stacked self-collision concussion (minConsc={minConsc:0.000})");
                Check(s.SeveredJointMask(fella) == 0u, $"violent midair Torso shake severed joint (mask=0x{s.SeveredJointMask(fella):X})");
            }

            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 10.0f, 0f), FellaBrainKind.Passive, restrained: false);
                int lowerArmL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
                var p0 = SeatedPuppet.Plan.Parts[lowerArmL].Position;
                s.BeginGrab(fella, lowerArmL, new BodyPoint(p0.X, 10f + p0.Y, p0.Z));
                s.Play();
                double maxPain = 0.0;
                for (int t = 0; t < 240; t++)
                {
                    if (t >= 20)
                    {
                        float x = p0.X + 0.7f * MathF.Sin(2f * MathF.PI * 3.0f * ((t - 20) / (float)Hz));
                        s.MoveGrab(new BodyPoint(x, 10f + p0.Y + 0.3f, p0.Z));
                    }
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    if (st.Pain > maxPain) maxPain = st.Pain;
                }
                Console.WriteLine($"  midair whip LowerArmL: maxPain={maxPain:0.000}, mask=0x{s.SeveredJointMask(fella):X}");
                Check(maxPain > 0.30, $"violent midair LowerArm.Left motion did not raise pain > 0.30 ({maxPain:0.000})");
                Check(s.SeveredJointMask(fella) == 0u, $"violent midair LowerArm.Left shake severed joint (mask=0x{s.SeveredJointMask(fella):X})");
            }
        }),

        ("sandbox p2: knife cut raises pain and triggers thrash in Passive, Office, and Chamber", () =>
        {
            int lowerArmL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
            foreach (var brain in new[] { FellaBrainKind.Passive, FellaBrainKind.Office, FellaBrainKind.Chamber })
            {
                using var sIdle = new SandboxSession();
                var fIdle = sIdle.SpawnFella((0f, 0f, 0f), brain, restrained: true);
                sIdle.Play();
                var idleHands = new List<BodyPoint>();
                for (int t = 0; t < 120; t++)
                {
                    sIdle.Step();
                    idleHands.Add(sIdle.GetFellaState(fIdle)!.Value.HandL);
                }

                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), brain, restrained: true);
                var c = SeatedPuppet.Plan.Parts[lowerArmL].Position;
                var hit = s.Raycast(new BodyPoint(c.X + 0.5f, c.Y, c.Z), new BodyPoint(-1f, 0f, 0f));
                Check(hit is { PartIndex: var pi } && pi == lowerArmL, $"raycast missed LowerArm.Left for {brain}");
                Check(s.Wound(fella, lowerArmL, hit!.Value.Point, hit.Value.Normal, WoundTool.Knife), $"knife refused for {brain}");

                s.Play();
                var cutHands = new List<BodyPoint>();
                string lastGoal = string.Empty;
                double maxPain = 0.0;
                bool sawThrash = false;
                bool sawGuard = false;
                string expectedGoal = brain == FellaBrainKind.Passive ? "thrash" : "pain-thrash";
                for (int t = 0; t < 120; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    cutHands.Add(st.HandL);
                    lastGoal = st.GoalId;
                    if (st.Pain > maxPain) maxPain = st.Pain;
                    if (st.GoalId == expectedGoal) sawThrash = true;
                    if (st.PainGuarding) sawGuard = true;
                }

                double Rms(List<BodyPoint> pts, int from, int to)
                {
                    double sum = 0.0;
                    for (int i = from + 1; i < to; i++)
                    {
                        double dx = pts[i].X - pts[i - 1].X, dy = pts[i].Y - pts[i - 1].Y, dz = pts[i].Z - pts[i - 1].Z;
                        sum += (dx * dx + dy * dy + dz * dz) * Hz * Hz;
                    }
                    return Math.Sqrt(sum / (to - from - 1));
                }
                double idleRms = Rms(idleHands, 24, 120);
                double cutRms = Rms(cutHands, 24, 120);
                Console.WriteLine($"  knife thrash {brain}: maxPain={maxPain:0.000}, goal={lastGoal}, sawThrash={sawThrash}, guard={sawGuard}, idleRms={idleRms:0.000}, cutRms={cutRms:0.000}");
                Check(maxPain >= 0.35, $"{brain}: Pain did not reach 0.35 after knife cut ({maxPain:0.000})");
                Check(sawThrash, $"{brain}: never entered '{expectedGoal}' after knife cut");
                if (!sawGuard)
                {
                    Check(lastGoal == expectedGoal, $"{brain}: expected GoalId '{expectedGoal}', got '{lastGoal}'");
                }
                Check(cutRms > Math.Max(0.4, idleRms * 3.0), $"{brain}: hand RMS speed did not jump sharply ({idleRms:0.000} -> {cutRms:0.000})");
            }
        }),

        ("sandbox p2: extreme PainBox triggers pain-shock KO without death", () =>
        {
            using (var s = new SandboxSession())
            {
                var scene = SandboxPresets.PainBoxChamber();
                scene.Entities[1].Intensity = 6.0;
                scene.Entities[1].RampSeconds = 0.0;
                s.LoadScene(scene);
                s.Play();
                double maxPain = 0.0;
                double minConsc = 1.0;
                for (int t = 0; t < 1200; t++)
                {
                    s.Step();
                    var st = s.GetFellaState("fella-1")!.Value;
                    if (st.Pain > maxPain) maxPain = st.Pain;
                    if (st.Consciousness < minConsc) minConsc = st.Consciousness;
                    if (maxPain >= 0.96 && minConsc <= 0.25) break;
                }
                var finalSt = s.GetFellaState("fella-1")!.Value;
                Console.WriteLine($"  extreme PainBox restrained: maxPain={maxPain:0.000}, consc={finalSt.Consciousness:0.000}, dead={finalSt.Dead}");
                Check(maxPain >= 0.96, $"PainBox Intensity=6.0 did not reach Pain >= 0.96 ({maxPain:0.000})");
                Check(finalSt.Consciousness <= 0.25 && finalSt.Consciousness > 0.0, $"expected non-lethal KO Consciousness in (0, 0.25], got {finalSt.Consciousness:0.000}");
                Check(!finalSt.Dead, $"extreme PainBox killed Fella ({finalSt.DeathCause})");
            }

            using (var sFree = new SandboxSession())
            {
                var fella = sFree.SpawnFella((0f, 0f, 0f), FellaBrainKind.Chamber, restrained: false);
                sFree.SpawnPainBox((0f, 1.0f, 0f), (2.0f, 2.0f, 2.0f), intensity: 6.0, rampSeconds: 0.0);
                sFree.Play();
                for (int t = 0; t < 1200; t++) sFree.Step();
                var st = sFree.GetFellaState(fella)!.Value;
                Console.WriteLine($"  extreme PainBox free: pain={st.Pain:0.000}, consc={st.Consciousness:0.000}, dead={st.Dead}, headY={st.Head.Y:0.00}");
                Check(!st.Dead && st.Consciousness <= 0.25 && st.Head.Y < 0.60f,
                    $"free Fella under extreme PainBox did not KO-collapse (dead={st.Dead}, consc={st.Consciousness:0.000}, headY={st.Head.Y:0.00})");
            }
        }),

        ("sandbox p2: extreme pull force severs joint cleanly with stump blood", () =>
        {
            using var s = new SandboxSession();
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
            int palmL = SeatedPuppet.Plan.PartIndex("Palm", Lodur.Side.Left);
            var palmPos = SeatedPuppet.Plan.Parts[palmL].Position;
            s.BeginGrab(fella, palmL, new BodyPoint(palmPos.X, palmPos.Y, palmPos.Z), stiffness: 60f, maxForce: 20000f);
            s.Play();

            bool severed = false;
            double maxPain = 0.0;
            string? brokenEvent = null;
            var eventBuf = new SandboxEvent[16];
            for (int t = 0; t < 120; t++)
            {
                s.MoveGrab(new BodyPoint(palmPos.X + 3.0f, palmPos.Y, palmPos.Z));
                s.Step();
                double pain = s.GetFellaState(fella)!.Value.Pain;
                if (pain > maxPain) maxPain = pain;
                int n = s.DrainEvents(eventBuf);
                for (int i = 0; i < n; i++)
                {
                    if (eventBuf[i].BrokenJointId is { } b) brokenEvent = b;
                }
                if (s.SeveredJointMask(fella) != 0u)
                {
                    severed = true;
                    break;
                }
            }
            uint mask = s.SeveredJointMask(fella);
            int spineJoint = SeatedPuppet.Plan.JointIndex("Spine");
            Check(maxPain > 0.30, $"hard pull did not raise pain > 0.30 ({maxPain:0.000})");
            Check(severed && brokenEvent is not null && mask != 0u, $"pull overload did not sever a joint (mask={mask}, event={brokenEvent})");
            Check((mask & (1u << spineJoint)) == 0u, $"limb pull fatally snapped Spine (mask=0x{mask:X})");

            for (int t = 0; t < 120; t++) s.Step(); // Ragdoll.Drive must not throw after sever

            int severedJoint = -1;
            for (int j = 0; j < SeatedPuppet.Plan.Joints.Count; j++)
            {
                if ((mask & (1u << j)) != 0u) { severedJoint = j; break; }
            }
            var jd = SeatedPuppet.Plan.Joints[severedJoint];
            var v = s.View;
            BodyPoint pPos = default, cPos = default;
            for (int i = 0; i < v.Count; i++)
            {
                if (s.PartOf(v.StableId[i]) is { EntityId: var eid, PartIndex: var p } && eid == fella)
                {
                    if (p == jd.Parent) pPos = new BodyPoint(v.PositionX[i], v.PositionY[i], v.PositionZ[i]);
                    else if (p == jd.Child) cPos = new BodyPoint(v.PositionX[i], v.PositionY[i], v.PositionZ[i]);
                }
            }
            float sep = MathF.Sqrt((cPos.X - pPos.X) * (cPos.X - pPos.X) + (cPos.Y - pPos.Y) * (cPos.Y - pPos.Y) + (cPos.Z - pPos.Z) * (cPos.Z - pPos.Z));
            Console.WriteLine($"  pull sever: event={brokenEvent}, mask=0x{mask:X}, sep={sep:0.00} m, blood={s.BloodView.TotalEmitted * 1000:0.00} L");
            Check(sep > 0.3f, $"severed child did not separate > 0.3 m ({sep:0.00} m)");
            Check(s.BloodView.TotalEmitted > 0.0, "severed stump did not emit blood");
        }),

        ("sandbox p2: repeated blade cuts sever nearest joint in both SandboxSession and OfficeBodySession", () =>
        {
            int lowerArmL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
            int elbowL = SeatedPuppet.Plan.JointIndex("Elbow", Lodur.Side.Left);

            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                var c = SeatedPuppet.Plan.Parts[lowerArmL].Position;
                var hit = s.Raycast(new BodyPoint(c.X + 0.5f, c.Y, c.Z), new BodyPoint(-1f, 0f, 0f))!.Value;
                for (int i = 0; i < 3; i++)
                    Check(s.Wound(fella, lowerArmL, hit.Point, hit.Normal, WoundTool.Knife), $"Sandbox knife cut {i} refused");
                s.Play();
                var eventBuf = new SandboxEvent[16];
                string? broken = null;
                for (int t = 0; t < 180; t++)
                {
                    s.Step();
                    int n = s.DrainEvents(eventBuf);
                    for (int i = 0; i < n; i++)
                        if (eventBuf[i].BrokenJointId is { } b) broken = b;
                }
                uint mask = s.SeveredJointMask(fella);
                Console.WriteLine($"  blade sever Sandbox: mask=0x{mask:X}, broken={broken}, blood={s.BloodView.TotalEmitted * 1000:0.00} L");
                Check((mask & (1u << elbowL)) != 0u, $"Elbow.Left was not severed (mask=0x{mask:X})");
                Check(broken == $"{fella}:Elbow.Left", $"expected BrokenJointId '{fella}:Elbow.Left', got '{broken}'");
                Check(s.BloodView.TotalEmitted > 0.0, "blade sever did not emit stump blood");
            }

            using (var ob = new OfficeBodySession(new StressParameters { TickSeconds = OfficeBody.TickSeconds }, 1))
            {
                var hit = Hit(ob, lowerArmL);
                for (int i = 0; i < 3; i++)
                    Check(ob.Wound(hit, WoundTool.Knife), $"Office knife cut {i} refused");
                for (int t = 0; t < 240; t++) ob.Step();
                Check((ob.SeveredJointMask & (1u << elbowL)) != 0u, $"OfficeBodySession did not expose SeveredJointMask for Elbow.Left (0x{ob.SeveredJointMask:X})");
                Check(ob.BloodEmitted > 0.0, "Office blade sever did not shed stump blood");
            }
        }),

        ("sandbox p2: Shoulder.Left stump sits on lateral socket and Elbow.Left stump is 180-deg rotation invariant", () =>
        {
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                int upperArmL = SeatedPuppet.Plan.PartIndex("UpperArm", Lodur.Side.Left);
                int torso = SeatedPuppet.Plan.PartIndex("Torso");
                var c = SeatedPuppet.Plan.Parts[upperArmL].Position;
                var hit = s.Raycast(new BodyPoint(c.X + 0.5f, c.Y, c.Z), new BodyPoint(-1f, 0f, 0f))!.Value;
                for (int i = 0; i < 3; i++)
                    Check(s.Wound(fella, upperArmL, hit.Point, hit.Normal, WoundTool.Knife), $"Shoulder knife {i} refused");
                s.Play();
                float firstRelZ = float.NaN;
                double maxSpeed = 0.0;
                for (int t = 0; t < 240; t++)
                {
                    s.Step();
                    var v = s.View;
                    int torsoLane = -1;
                    for (int i = 0; i < v.Count; i++)
                        if (s.PartOf(v.StableId[i]) is { EntityId: var eid, PartIndex: var p } && eid == fella && p == torso) { torsoLane = i; break; }
                    for (int i = 0; i < v.ParticleCount; i++)
                    {
                        if (v.ParticleLive[i] == 0) continue;
                        double spd = Math.Sqrt(v.ParticleVx[i] * v.ParticleVx[i] + v.ParticleVy[i] * v.ParticleVy[i] + v.ParticleVz[i] * v.ParticleVz[i]);
                        if (spd > maxSpeed) maxSpeed = spd;
                        if (float.IsNaN(firstRelZ)) firstRelZ = v.ParticleZ[i] - v.PositionZ[torsoLane];
                    }
                }
                Console.WriteLine($"  Shoulder.Left stump: firstRelZ={firstRelZ:0.000}, maxDropSpd={maxSpeed:0.00} m/s");
                Check(!float.IsNaN(firstRelZ) && MathF.Abs(firstRelZ) < 0.03f, $"Shoulder.Left stump spawned off-socket in Z ({firstRelZ:0.000})");
                Check(maxSpeed < 12.0, $"Shoulder.Left stump drop speed spiked to {maxSpeed:0.00} m/s");
            }

            (float Lx, float Ly, float Lz, double MaxSpd) RunRotatedElbow(float rotYDeg)
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                if (rotYDeg != 0f)
                {
                    float rad = rotYDeg * MathF.PI / 180f;
                    s.SetEntityTransform(fella, (0f, 0f, 0f), (0f, MathF.Sin(rad / 2f), 0f, MathF.Cos(rad / 2f)));
                }
                int lowerArmL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
                int upperArmL = SeatedPuppet.Plan.PartIndex("UpperArm", Lodur.Side.Left);
                var v0 = s.View;
                int uaLane = -1, laLane = -1;
                for (int i = 0; i < v0.Count; i++)
                {
                    if (s.PartOf(v0.StableId[i]) is { EntityId: var eid, PartIndex: var p } && eid == fella)
                    {
                        if (p == upperArmL) uaLane = i;
                        if (p == lowerArmL) laLane = i;
                    }
                }
                float dirX = rotYDeg == 0f ? -1f : 1f;
                var hit = s.Raycast(new BodyPoint(v0.PositionX[laLane] - dirX * 0.5f, v0.PositionY[laLane], v0.PositionZ[laLane]), new BodyPoint(dirX, 0f, 0f))!.Value;
                for (int i = 0; i < 3; i++)
                    Check(s.Wound(fella, lowerArmL, hit.Point, hit.Normal, WoundTool.Knife), $"rot={rotYDeg} knife {i} refused");
                s.Play();
                double maxSpeed = 0.0;
                float lx = float.NaN, ly = float.NaN, lz = float.NaN;
                int severTick = -1;
                for (int t = 0; t < 240; t++)
                {
                    s.Step();
                    if (severTick < 0 && s.SeveredJointMask(fella) != 0u) severTick = t;
                    if (severTick >= 0 && t > severTick)
                    {
                        var v = s.View;
                        for (int i = 0; i < v.ParticleCount; i++)
                        {
                            if (v.ParticleLive[i] == 0) continue;
                            double spd = Math.Sqrt(v.ParticleVx[i] * v.ParticleVx[i] + v.ParticleVy[i] * v.ParticleVy[i] + v.ParticleVz[i] * v.ParticleVz[i]);
                            if (spd > maxSpeed) maxSpeed = spd;
                            if (float.IsNaN(lx))
                            {
                                var qInv = new Quat(v.RotationX[uaLane], v.RotationY[uaLane], v.RotationZ[uaLane], v.RotationW[uaLane]).Conjugate();
                                qInv.Rotate(v.ParticleX[i] - v.PositionX[uaLane], v.ParticleY[i] - v.PositionY[uaLane], v.ParticleZ[i] - v.PositionZ[uaLane],
                                    out lx, out ly, out lz);
                            }
                        }
                    }
                }
                return (lx, ly, lz, maxSpeed);
            }
            var r0 = RunRotatedElbow(0f);
            var r180 = RunRotatedElbow(180f);
            Console.WriteLine($"  Elbow.Left rot0=({r0.Lx:0.000},{r0.Ly:0.000},{r0.Lz:0.000}) spd={r0.MaxSpd:0.00}, rot180=({r180.Lx:0.000},{r180.Ly:0.000},{r180.Lz:0.000}) spd={r180.MaxSpd:0.00}");
            Check(!float.IsNaN(r0.Lx) && !float.IsNaN(r180.Lx), "rotated Elbow.Left sever emitted no drops");
            Check(MathF.Abs(r0.Lx - r180.Lx) < 0.02f && MathF.Abs(r0.Ly - r180.Ly) < 0.02f,
                $"180-deg Y rotation shifted stump drop local offset: ({r0.Lx:0.000},{r0.Ly:0.000}) vs ({r180.Lx:0.000},{r180.Ly:0.000})");
            Check(r180.MaxSpd < 12.0, $"180-deg rotated Elbow.Left drop speed spiked to {r180.MaxSpd:0.00} m/s");
        }),

        ("sandbox p2: dropping 25 kg box from Y=4 m onto pinned Foot.Left causes foot pain without KO", () =>
        {
            using var s = new SandboxSession();
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
            int footL = SeatedPuppet.Plan.PartIndex("Foot", Lodur.Side.Left);
            var fPos = SeatedPuppet.Plan.Parts[footL].Position;
            s.SpawnProp(SandboxPropShape.Box, (fPos.X, 4.0f, fPos.Z + 0.33f), (0.25f, 0.25f, 0.25f), density: 200f);
            s.Play();
            double maxPain = 0.0;
            double minConsc = 1.0;
            for (int t = 0; t < 600; t++)
            {
                s.Step();
                var st = s.GetFellaState(fella)!.Value;
                if (st.Pain > maxPain) maxPain = st.Pain;
                if (st.Consciousness < minConsc) minConsc = st.Consciousness;
            }
            Console.WriteLine($"  25kg box on Foot.Left: maxPain={maxPain:0.000}, minConsc={minConsc:0.000}");
            Check(maxPain > 0.15, $"25 kg box onto Foot.Left did not bruise/hurt foot ({maxPain:0.000})");
            Check(minConsc > 0.90, $"25 kg box onto Foot.Left knocked Fella unconscious (minConsc={minConsc:0.000})");
        }),

        ("sandbox p2: post-sever Wrist.Left pull-sever blood drops stay <= 12.0 m/s", () =>
        {
            int wristL = SeatedPuppet.Plan.JointIndex("Wrist", Lodur.Side.Left);
            int palmL = SeatedPuppet.Plan.PartIndex("Palm", Lodur.Side.Left);
            foreach (float rotYDeg in new[] { 0f, 90f, 180f })
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                if (rotYDeg != 0f)
                {
                    float rad = rotYDeg * MathF.PI / 180f;
                    s.SetEntityTransform(fella, (0f, 0f, 0f), (0f, MathF.Sin(rad / 2f), 0f, MathF.Cos(rad / 2f)));
                }
                var v0 = s.View;
                BodyPoint pPos = default;
                for (int i = 0; i < v0.Count; i++)
                {
                    if (s.PartOf(v0.StableId[i]) is { EntityId: var eid, PartIndex: var p } && eid == fella && p == palmL)
                    {
                        pPos = new BodyPoint(v0.PositionX[i], v0.PositionY[i], v0.PositionZ[i]);
                        break;
                    }
                }
                s.BeginGrab(fella, palmL, pPos, stiffness: 80f, maxForce: 40000f);
                s.Play();
                int severTick = -1;
                double maxSpeed = 0.0;
                float dirX = rotYDeg == 180f ? -1f : rotYDeg == 0f ? 1f : 0f;
                float dirZ = rotYDeg == 90f ? -1f : 0f;
                for (int t = 0; t < 150; t++)
                {
                    if (severTick < 0) s.MoveGrab(new BodyPoint(pPos.X + dirX * 3f, pPos.Y, pPos.Z + dirZ * 3f));
                    else if (t == severTick + 1) s.EndGrab();
                    s.Step();
                    if (severTick < 0 && (s.SeveredJointMask(fella) & (1u << wristL)) != 0u) severTick = t;
                    var v = s.View;
                    for (int i = 0; i < v.ParticleCount; i++)
                    {
                        if (v.ParticleLive[i] == 0) continue;
                        double spd = Math.Sqrt(v.ParticleVx[i] * v.ParticleVx[i] + v.ParticleVy[i] * v.ParticleVy[i] + v.ParticleVz[i] * v.ParticleVz[i]);
                        if (spd > maxSpeed) maxSpeed = spd;
                    }
                }
                Console.WriteLine($"  Wrist.Left pull-sever rot={rotYDeg:0}: severTick={severTick}, maxDropSpd={maxSpeed:0.00} m/s");
                Check(severTick >= 0, $"rot={rotYDeg}: Wrist.Left did not pull-sever");
                Check(s.BloodView.TotalEmitted > 0.0, $"rot={rotYDeg}: Wrist.Left sever emitted no blood");
                Check(maxSpeed <= 12.0, $"rot={rotYDeg}: Wrist.Left post-sever blood drop exceeded 12.0 m/s ({maxSpeed:0.00} m/s)");
            }
        }),

        ("sandbox p2: default-grab sustained pull severs UpperArm.Left cleanly", () =>
        {
            using var s = new SandboxSession();
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
            int upperArmL = SeatedPuppet.Plan.PartIndex("UpperArm", Lodur.Side.Left);
            int shoulderL = SeatedPuppet.Plan.JointIndex("Shoulder", Lodur.Side.Left);
            int spine = SeatedPuppet.Plan.JointIndex("Spine");
            var pos = SeatedPuppet.Plan.Parts[upperArmL].Position;
            s.BeginGrab(fella, upperArmL, new BodyPoint(pos.X, pos.Y, pos.Z));
            s.Play();
            int severTick = -1;
            for (int t = 0; t < 1200; t++)
            {
                s.MoveGrab(new BodyPoint(pos.X + 3.0f, pos.Y, pos.Z));
                s.Step();
                if ((s.SeveredJointMask(fella) & (1u << shoulderL)) != 0u)
                {
                    severTick = t;
                    break;
                }
            }
            for (int t = 0; t < 60; t++) s.Step();
            uint mask = s.SeveredJointMask(fella);
            Console.WriteLine($"  default grab UpperArm.Left pull: severTick={severTick}, mask=0x{mask:X}, blood={s.BloodView.TotalEmitted * 1000:0.00} L");
            Check(severTick >= 0 && (mask & (1u << shoulderL)) != 0u, $"default grab sustained pull did not sever Shoulder.Left (mask=0x{mask:X})");
            Check((mask & (1u << spine)) == 0u, $"UpperArm.Left default pull snapped Spine (mask=0x{mask:X})");
            Check(s.BloodView.TotalEmitted > 0.0, "default-grab Shoulder.Left sever emitted no blood");
        }),

        ("p3 blood: Knife wound immediately stamps stain mark and stepping adds drop contact marks", () =>
        {
            using var s = new SandboxSession();
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
            int thighL = SeatedPuppet.Plan.PartIndex("Thigh", Lodur.Side.Left);
            var pos = SeatedPuppet.Plan.Parts[thighL].Position;
            Check(s.TryGetStains(fella, out ulong t0, out int v0, out var m0) && t0 > 0 && m0.Length == 0,
                "unwounded Fella had initial stain marks");
            Check(s.Wound(fella, thighL, new BodyPoint(pos.X, pos.Y + 0.055f, pos.Z), new BodyPoint(0f, 1f, 0f), WoundTool.Knife),
                "Knife refused on Thigh.Left");
            Check(s.TryGetStains(fella, out ulong t1, out int v1, out var m1) && t1 == t0 && v1 > v0 && m1.Length == 1 && m1[0].Part == thighL,
                $"Knife cut did not immediately stamp Thigh.Left stain mark (count={m1.Length}, v={v0}->{v1})");

            s.Play();
            for (int t = 0; t < 480; t++) s.Step();
            Check(s.TryGetStains(fella, out ulong t2, out int v2, out var m2) && t2 == t0 && v2 > v1 && m2.Length > 1,
                $"bleeding over 480 ticks did not add drop contact marks (marks={m2.Length}, v={v1}->{v2})");
            Console.WriteLine($"  p3 stain marks: immediate={m1.Length} (v={v1}), after 4s={m2.Length} (v={v2})");
        }),

        ("p3 blood: IsExcludedWetSupport claims Fella parts and stool, leaves ground and props", () =>
        {
            var p = new StressParameters { TickSeconds = OfficeBody.TickSeconds };
            using (var office = new OfficeBodySession(p, 1))
            {
                Check(office.IsExcludedWetSupport(2), "SeatedBody stool (id 2) must be excluded");
                Check(office.IsExcludedWetSupport(SeatedPuppet.FirstStableId), "SeatedBody Pelvis must be excluded");
                Check(office.IsExcludedWetSupport(SeatedPuppet.FirstStableId + (ulong)SeatedPuppet.Plan.PartIndex("Head")), "SeatedBody Head must be excluded");
                Check(!office.IsExcludedWetSupport(1), "SeatedBody Ground (id 1) must not be excluded");
                Check(!office.IsExcludedWetSupport(0), "id 0 must not be excluded");
            }

            using var s = new SandboxSession();
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
            var propId = s.SpawnProp(SandboxPropShape.Box, (1.5f, 0.25f, 0f), (0.2f, 0.2f, 0.2f));
            var v = s.View;
            ulong stoolId = 0, propStableId = 0;
            int fellaPartsChecked = 0;
            for (int i = 0; i < v.Count; i++)
            {
                ulong id = v.StableId[i];
                if (id == 0 || (global::Ymir.Box3D.Box3DSoaKind)v.Kind[i] == global::Ymir.Box3D.Box3DSoaKind.Removed) continue;
                var part = s.PartOf(id);
                if (part is { PartIndex: >= 0 })
                {
                    Check(s.IsExcludedWetSupport(id), $"SandboxSession Fella part stableId {id} not excluded");
                    fellaPartsChecked++;
                }
                else if (part is { EntityId: var eid } && eid == propId)
                {
                    propStableId = id;
                    Check(!s.IsExcludedWetSupport(id), $"SandboxSession prop stableId {id} was excluded");
                }
                else if (id != 1 && (global::Ymir.Box3D.Box3DSoaKind)v.Kind[i] == global::Ymir.Box3D.Box3DSoaKind.StaticBox)
                {
                    stoolId = id;
                    Check(s.IsExcludedWetSupport(id), $"SandboxSession stool stableId {id} not excluded");
                }
            }
            Check(fellaPartsChecked == SeatedPuppet.Plan.Parts.Count, $"checked {fellaPartsChecked} Fella parts");
            Check(!s.IsExcludedWetSupport(1), "SandboxSession Ground (id 1) was excluded");
            Check(propStableId != 0 && stoolId != 0, $"missing prop ({propStableId}) or stool ({stoolId})");

            s.ReleaseFellaRestraints(fella);
            Check(!s.IsExcludedWetSupport(stoolId), $"released stool stableId {stoolId} remained excluded");
        }),

        ("p3 blood: standing/lying Fella bleeding to floor preserves floor pool via Ground wet or StaticBloodPools", () =>
        {
            using var s = new SandboxSession();
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
            int shinL = SeatedPuppet.Plan.PartIndex("Shin", Lodur.Side.Left);
            int armL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
            var shinPos = SeatedPuppet.Plan.Parts[shinL].Position;
            var armPos = SeatedPuppet.Plan.Parts[armL].Position;
            Check(s.Wound(fella, shinL, new BodyPoint(shinPos.X, shinPos.Y, shinPos.Z + 0.045f), new BodyPoint(0f, 0f, 1f), WoundTool.Knife),
                "Knife refused on Shin.Left");
            Check(s.Wound(fella, armL, new BodyPoint(armPos.X, armPos.Y, armPos.Z + 0.04f), new BodyPoint(0f, 0f, 1f), WoundTool.Knife),
                "Knife refused on LowerArm.Left");
            s.Play();
            for (int t = 0; t < 720; t++) s.Step();

            var v = s.View;
            int groundWet = 0;
            for (int i = 0; i < v.WetCount; i++)
            {
                if (v.WetLive[i] != 0u && v.WetBody[i] >= 0 && v.StableId[v.WetBody[i]] == 1)
                    groundWet++;
            }
            var pools = s.StaticBloodPools;
            for (int i = 0; i < pools.Length; i++)
                Check(pools[i].SupportStableId == 1 && pools[i].Radius > 0f, $"unexpected StaticBloodPool {pools[i]}");
            Console.WriteLine($"  p3 floor pool: groundWet={groundWet}, staticPools={pools.Length}");
            Check(groundWet + pools.Length > 0, "standing/lying Fella left neither Ground wet patches nor StaticBloodPools");
        }),

        ("p3 blood: multi-Fella stain isolation, SetFellaBrain clear, and ResetToSetup clear with fresh StainToken", () =>
        {
            using var s = new SandboxSession();
            var fella1 = s.SpawnFella((-0.8f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
            var fella2 = s.SpawnFella((0.8f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
            int torso = SeatedPuppet.Plan.PartIndex("Torso");
            var pos = SeatedPuppet.Plan.Parts[torso].Position;
            Check(s.TryGetStains(fella1, out ulong tok1, out int ver0, out _), "TryGetStains failed for fella1");
            Check(s.Wound(fella1, torso, new BodyPoint(pos.X - 0.8f, pos.Y, pos.Z + 0.08f), new BodyPoint(0f, 0f, 1f), WoundTool.Knife),
                "Knife refused on fella-1 Torso");
            s.Play();
            for (int t = 0; t < 120; t++) s.Step();

            Check(s.TryGetStains(fella1, out ulong tok1Now, out int ver1, out var m1) && tok1Now == tok1 && ver1 > ver0 && m1.Length > 0,
                "fella-1 was not stained");
            Check(s.TryGetStains(fella2, out ulong tok2, out _, out var m2) && tok2 != tok1 && m2.Length == 0,
                $"cutting fella-1 leaked stains onto fella-2 (count={m2.Length})");

            s.SetFellaBrain(fella1, FellaBrainKind.Office);
            Check(s.TryGetStains(fella1, out _, out int verBrain, out var mBrain) && verBrain > ver1 && mBrain.Length == 0,
                $"SetFellaBrain did not clear stains (count={mBrain.Length}, ver={ver1}->{verBrain})");

            Check(s.Wound(fella1, torso, new BodyPoint(pos.X - 0.8f, pos.Y, pos.Z + 0.08f), new BodyPoint(0f, 0f, 1f), WoundTool.Knife), "re-cut Knife refused on fella-1 Torso");
            s.ResetToSetup();
            Check(s.TryGetStains(fella1, out ulong tokReset, out _, out var mReset) && tokReset > tok1 && mReset.Length == 0,
                $"ResetToSetup did not clear stains with fresh token (tok={tok1}->{tokReset}, count={mReset.Length})");
            Check(s.StaticBloodPools.Length == 0, $"ResetToSetup left {s.StaticBloodPools.Length} StaticBloodPools");
        }),

        ("p3 blood: zero steady-state heap allocations over 1000 bleeding ticks", () =>
        {
            var bp = new BloodParameters();
            using var body = new SeatedBody(bp);
            int armL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
            int shinL = SeatedPuppet.Plan.PartIndex("Shin", Lodur.Side.Left);
            var bleeds = new double[SeatedPuppet.Plan.Parts.Count];
            var armPos = SeatedPuppet.Plan.Parts[armL].Position;
            var shinPos = SeatedPuppet.Plan.Parts[shinL].Position;
            body.OpenWound(armL, new BodyPoint(armPos.X, armPos.Y, armPos.Z + 0.04f), new BodyPoint(0f, 0f, 1f));
            body.OpenWound(shinL, new BodyPoint(shinPos.X, shinPos.Y, shinPos.Z + 0.045f), new BodyPoint(0f, 0f, 1f));
            bleeds[armL] = 2.0 * bp.DropVolume * Hz / bp.Gain;
            bleeds[shinL] = 2.0 * bp.DropVolume * Hz / bp.Gain;

            for (int t = 0; t < 300; t++)
            {
                body.DriveAndStep(1.0 / Hz, bleeds);
                _ = body.TryGetStains(out _, out _, out _);
                _ = body.IsExcludedWetSupport(2);
                _ = body.StaticBloodPools.Length;
                _ = body.BloodFilms.Length;
                _ = body.SurfaceBloodStains.Length;
                _ = body.BloodDrips.Length;
            }

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int t = 0; t < 1000; t++)
            {
                body.DriveAndStep(1.0 / Hz, bleeds);
                _ = body.TryGetStains(out _, out _, out _);
                _ = body.IsExcludedWetSupport(2);
                _ = body.StaticBloodPools.Length;
                _ = body.BloodFilms.Length;
                _ = body.SurfaceBloodStains.Length;
                _ = body.BloodDrips.Length;
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine($"  p3 steady-state 1000 ticks allocated: {allocated} bytes");
            Check(allocated == 0, $"steady-state bleeding allocated {allocated} bytes over 1000 ticks");
        }),

        ("p4 horny: pelvis poke raises Horny across Passive, Office, and Chamber with Arousal == 0 and Pain == 0", () =>
        {
            int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");
            foreach (var brain in new[] { FellaBrainKind.Passive, FellaBrainKind.Office, FellaBrainKind.Chamber })
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), brain, restrained: true);
                s.Play();
                for (int t = 0; t < 10; t++) s.Step();
                var st0 = s.GetFellaState(fella)!.Value;
                Check(st0.Horny == 0.0 && st0.Arousal == 0.0 && st0.Pain == 0.0,
                    $"{brain} baseline not quiet (H={st0.Horny}, A={st0.Arousal}, P={st0.Pain})");

                var crotchPt = PelvisWorldPoint(s, fella, pelvis, 0f, -0.06f, 0.09f);
                s.Poke(fella, pelvis, crotchPt, new BodyPoint(0f, 0f, 2f));
                for (int t = 0; t < 36; t++) s.Step();
                var st1 = s.GetFellaState(fella)!.Value;
                Console.WriteLine($"  p4 pelvis poke {brain}: Horny={st1.Horny:F4}, Arousal={st1.Arousal:F4}, Pain={st1.Pain:F4}");
                Check(st1.Horny > 0.01 && st1.Arousal == 0.0 && st1.Pain == 0.0,
                    $"{brain} crotch poke failed (Horny={st1.Horny}, Arousal={st1.Arousal}, Pain={st1.Pain})");
            }
        }),

        ("p4 horny: non-pelvis, prop, Edit, Pause, Frozen, Dead pokes leave Horny == 0 and Arousal == 0; Office Calm leaves Arousal == 0", () =>
        {
            int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");
            int torso = SeatedPuppet.Plan.PartIndex("Torso");

            // Non-pelvis (Torso) poke in Play
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                s.Play();
                for (int t = 0; t < 10; t++) s.Step();
                var st0 = s.GetFellaState(fella)!.Value;
                s.Poke(fella, torso, st0.Pelvis, new BodyPoint(0f, 0f, 2f));
                for (int t = 0; t < 36; t++) s.Step();
                var st1 = s.GetFellaState(fella)!.Value;
                Check(st1.Horny == 0.0 && st1.Arousal == 0.0, "Torso poke raised Horny or Arousal");
            }

            // Prop poke in Play
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                var prop = s.SpawnProp(SandboxPropShape.Box, (1.2f, 0.25f, 0f), (0.2f, 0.2f, 0.2f));
                s.Play();
                for (int t = 0; t < 10; t++) s.Step();
                s.Poke(prop, -1, new BodyPoint(1.2f, 0.25f, 0f), new BodyPoint(0f, 0f, 5f));
                for (int t = 0; t < 36; t++) s.Step();
                var st1 = s.GetFellaState(fella)!.Value;
                Check(st1.Horny == 0.0 && st1.Arousal == 0.0, "Prop poke raised Horny or Arousal");
            }

            // Edit and Pause pokes
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                var st0 = s.GetFellaState(fella)!.Value;
                s.Poke(fella, pelvis, st0.Pelvis, new BodyPoint(0f, 0f, 2f));
                s.Play();
                for (int t = 0; t < 36; t++) s.Step();
                var st1 = s.GetFellaState(fella)!.Value;
                Check(st1.Horny == 0.0 && st1.Arousal == 0.0, "Edit-mode poke raised Horny or Arousal");

                s.Pause();
                s.Poke(fella, pelvis, st0.Pelvis, new BodyPoint(0f, 0f, 2f));
                s.Play();
                for (int t = 0; t < 36; t++) s.Step();
                var st2 = s.GetFellaState(fella)!.Value;
                Check(st2.Horny == 0.0 && st2.Arousal == 0.0, "Pause-mode poke raised Horny or Arousal");
            }

            // Frozen Fella
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                s.SetEntityFrozen(fella, true);
                s.Play();
                for (int t = 0; t < 10; t++) s.Step();
                var st0 = s.GetFellaState(fella)!.Value;
                s.Poke(fella, pelvis, st0.Pelvis, new BodyPoint(0f, 0f, 2f));
                for (int t = 0; t < 36; t++) s.Step();
                var st1 = s.GetFellaState(fella)!.Value;
                Check(st1.Horny == 0.0 && st1.Arousal == 0.0, "Frozen Fella poke raised Horny or Arousal");
            }

            // Dead Fella
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                int headPart = SeatedPuppet.Plan.PartIndex("Head");
                int thighLPart = SeatedPuppet.Plan.PartIndex("Thigh", Lodur.Side.Left);
                int thighRPart = SeatedPuppet.Plan.PartIndex("Thigh", Lodur.Side.Right);
                var v = s.View;
                foreach (var (part, localPt) in new[]
                {
                    (headPart, (0.0778f, -0.0778f, 0f)),
                    (headPart, (-0.0778f, -0.0778f, 0f)),
                    (thighLPart, (-0.0495f, 0.12f, 0.0495f)),
                    (thighRPart, (0.0495f, 0.12f, 0.0495f)),
                })
                {
                    BodyPoint wp = default;
                    for (int lane = 0; lane < v.Count; lane++)
                    {
                        if (s.PartOf(v.StableId[lane]) == (fella, part))
                        {
                            var q = new Quat(v.RotationX[lane], v.RotationY[lane], v.RotationZ[lane], v.RotationW[lane]);
                            q.Rotate(localPt.Item1, localPt.Item2, localPt.Item3, out float rx, out float ry, out float rz);
                            wp = new BodyPoint(v.PositionX[lane] + rx, v.PositionY[lane] + ry, v.PositionZ[lane] + rz);
                            break;
                        }
                    }
                    Check(s.Wound(fella, part, wp, new BodyPoint(0f, 0f, 1f)), $"vessel wound failed on part {part}");
                }
                s.Play();
                for (int t = 0; t < 4800 && !s.GetFellaState(fella)!.Value.Dead; t++) s.Step();
                Check(s.GetFellaState(fella)!.Value.Dead, "Fella did not die for dead-poke test");
                var deadSt0 = s.GetFellaState(fella)!.Value;
                s.Poke(fella, pelvis, deadSt0.Pelvis, new BodyPoint(0f, 0f, 2f));
                for (int t = 0; t < 36; t++) s.Step();
                var deadSt1 = s.GetFellaState(fella)!.Value;
                Check(deadSt1.Horny == 0.0 && deadSt1.Arousal == 0.0, "Dead Fella poke raised Horny or Arousal");
            }

            // Office Calm (SensoryGain = 0 silences Channel.Interrupt)
            using (var s = new SandboxSession())
            {
                s.LoadScene(SandboxPresets.Office());
                s.SetEmitterSchedule("emitter-printer", onsetSeconds: 0.0, periodSeconds: null, durationSeconds: 0.0, jitter: 0.0, rampSeconds: 0.0);
                s.SetEmitterIntensity("emitter-printer", 10.0);
                s.Play();
                for (int t = 0; t < 12000; t++)
                {
                    s.Step();
                    var st = s.GetFellaState("fella-1")!.Value;
                    if (st.GoalId == OfficeBrain.CalmId && st.Arousal == 0.0) break;
                }
                var calmSt = s.GetFellaState("fella-1")!.Value;
                Check(calmSt.GoalId == OfficeBrain.CalmId && calmSt.Arousal == 0.0,
                    $"Office Fella did not settle in Calm (Goal={calmSt.GoalId}, Arousal={calmSt.Arousal})");
                s.Poke("fella-1", pelvis, calmSt.Pelvis, new BodyPoint(0f, 0f, 2f));
                for (int t = 0; t < 36; t++) s.Step();
                Check(s.GetFellaState("fella-1")!.Value.Arousal == 0.0, "Office Calm pelvis poke raised Arousal");
            }
        }),

        ("p4 horny: Office printer+pelvis leaves Arousal equal to control while raising Horny, and ResetToSetup/SetFellaBrain clear Horny", () =>
        {
            int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");

            using var ctrl = new SandboxSession();
            using var poked = new SandboxSession();
            ctrl.LoadScene(SandboxPresets.Office());
            poked.LoadScene(SandboxPresets.Office());
            ctrl.Play();
            poked.Play();

            for (int t = 0; t < 610; t++)
            {
                ctrl.Step();
                poked.Step();
            }
            var crotchPt = PelvisWorldPoint(poked, "fella-1", pelvis, 0f, -0.06f, 0.09f);
            poked.Poke("fella-1", pelvis, crotchPt, new BodyPoint(0f, 0f, 2f));
            for (int t = 0; t < 36; t++)
            {
                ctrl.Step();
                poked.Step();
            }
            var ctrlSt = ctrl.GetFellaState("fella-1")!.Value;
            var pokedSt = poked.GetFellaState("fella-1")!.Value;
            Console.WriteLine($"  p4 office separation: ctrlA={ctrlSt.Arousal:F4}, pokedA={pokedSt.Arousal:F4}, pokedH={pokedSt.Horny:F4}");
            Check(ctrlSt.Arousal > 0.0 && Math.Abs(pokedSt.Arousal - ctrlSt.Arousal) < 1e-6,
                $"Office crotch poke altered Arousal (ctrl={ctrlSt.Arousal}, poked={pokedSt.Arousal})");
            Check(ctrlSt.Horny == 0.0 && pokedSt.Horny > 0.01,
                $"Office crotch poke did not isolate Horny (ctrlH={ctrlSt.Horny}, pokedH={pokedSt.Horny})");

            // SetFellaBrain and ResetToSetup clear Horny
            using var clr = new SandboxSession();
            var cf = clr.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
            clr.Play();
            var clrCrotch = PelvisWorldPoint(clr, cf, pelvis, 0f, -0.06f, 0.09f);
            clr.Poke(cf, pelvis, clrCrotch, new BodyPoint(0f, 0f, 2f));
            Check(clr.GetFellaState(cf)!.Value.Horny > 0.01, "Crotch poke did not raise Horny before SetFellaBrain");
            clr.SetFellaBrain(cf, FellaBrainKind.Chamber);
            for (int t = 0; t < 20; t++) clr.Step();
            Check(clr.GetFellaState(cf)!.Value.Horny == 0.0 && clr.GetFellaState(cf)!.Value.Arousal == 0.0,
                "SetFellaBrain did not clear Horny");

            clrCrotch = PelvisWorldPoint(clr, cf, pelvis, 0f, -0.06f, 0.09f);
            clr.Poke(cf, pelvis, clrCrotch, new BodyPoint(0f, 0f, 2f));
            clr.ResetToSetup();
            clr.Play();
            for (int t = 0; t < 20; t++) clr.Step();
            Check(clr.GetFellaState(cf)!.Value.Horny == 0.0 && clr.GetFellaState(cf)!.Value.Arousal == 0.0,
                "ResetToSetup did not clear Horny");
        }),

        ("p4 audio telemetry: GetLiveIntensity tracks printer, phone, PainBox, silence, and reset", () =>
        {
            using var s = new SandboxSession();
            s.LoadScene(SandboxPresets.Office());
            Check(s.GetLiveIntensity("emitter-printer") == 0.0, "printer non-zero before play");
            s.Play();
            for (int t = 0; t < 590; t++) s.Step();
            Check(s.GetLiveIntensity("emitter-printer") == 0.0, "printer non-zero before 5s onset");
            for (int t = 0; t < 20; t++) s.Step();
            Check(s.GetLiveIntensity("emitter-printer") > 0.1, "printer did not activate at 5s");

            s.Pause();
            s.SetEmitterIntensity("emitter-printer", 0.0);
            Check(s.GetLiveIntensity("emitter-printer") == 0.0, "silencing printer while paused did not zero GetLiveIntensity immediately");

            s.Play();
            while (s.TickIndex < 3010) s.Step();
            Check(s.GetLiveIntensity("emitter-desk-phone") > 0.1, "desk-phone did not activate at 25s");

            s.ResetToSetup();
            Check(s.GetLiveIntensity("emitter-printer") == 0.0 && s.GetLiveIntensity("emitter-desk-phone") == 0.0,
                "ResetToSetup did not clear emitter LastIntensity");

            s.LoadScene(SandboxPresets.PainBoxChamber());
            Check(s.GetLiveIntensity("pain-box-1") == 0.0, "PainBox non-zero before step");
            s.Play();
            s.Step(); // tick 0 ramp = 0
            s.Step(); // tick 1 ramp > 0
            Check(s.GetLiveIntensity("pain-box-1") > 0.0, "PainBox did not rise after tick 1");
            s.SetPainBoxIntensity("pain-box-1", 0.0);
            Check(s.GetLiveIntensity("pain-box-1") == 0.0, "SetPainBoxIntensity(0) did not zero GetLiveIntensity immediately");
        }),

        ("p4 audio telemetry: DrainImpacts emits on prop drop, stays quiet at rest, caps at 32, and clears on reset", () =>
        {
            using var s = new SandboxSession();
            s.SpawnProp(SandboxPropShape.Box, (0f, 1.5f, 0f), (0.2f, 0.2f, 0.2f), density: 400f);
            s.Play();
            for (int t = 0; t < 120; t++) s.Step();
            var buf = new SandboxImpactEvent[64];
            int count = s.DrainImpacts(buf);
            Check(count >= 1, $"expected >= 1 impact from 1.5m drop, got {count}");
            for (int i = 0; i < count; i++)
                Check(buf[i].ApproachSpeed >= 1.2f || buf[i].Impulse >= 25f, $"impact below threshold: {buf[i]}");

            for (int t = 0; t < 120; t++) s.Step();
            int restCount = s.DrainImpacts(buf);
            Check(restCount == 0, $"resting prop emitted {restCount} impacts");

            // Queue cap at 32 (40 distinct drop heights so hits land across >32 distinct ticks)
            s.Pause();
            s.ResetToSetup();
            for (int i = 0; i < 40; i++)
                s.SpawnProp(SandboxPropShape.Box, ((i % 8) * 1.2f - 4.0f, 0.6f + i * 0.35f, (i / 8) * 1.2f), (0.2f, 0.2f, 0.2f), density: 400f);
            s.Play();
            for (int t = 0; t < 360; t++) s.Step();
            int capped = s.DrainImpacts(buf);
            Check(capped == 32, $"expected impact queue capped at 32, got {capped}");

            // Clears on reset
            s.ResetToSetup();
            Check(s.DrainImpacts(buf) == 0, "ResetToSetup did not clear impacts");
        }),

        ("p4 zero-alloc: 1000 steady-state ticks with GetLiveIntensity and DrainImpacts allocate 0 bytes", () =>
        {
            using var s = new SandboxSession();
            s.LoadScene(SandboxPresets.Office());
            s.Play();
            var impactBuf = new SandboxImpactEvent[16];
            int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");

            for (int t = 0; t < 300; t++)
            {
                if (t == 280)
                {
                    s.Poke("fella-1", pelvis, PelvisWorldPoint(s, "fella-1", pelvis, 0f, -0.06f, 0.09f), new BodyPoint(0f, 0f, 2f));
                }
                s.Step();
                _ = s.GetLiveIntensity("emitter-printer");
                _ = s.GetLiveIntensity("emitter-desk-phone");
                _ = s.DrainImpacts(impactBuf);
            }
            s.Poke("fella-1", pelvis, PelvisWorldPoint(s, "fella-1", pelvis, 0f, -0.06f, 0.09f), new BodyPoint(0f, 0f, 2f));

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int t = 0; t < 1000; t++)
            {
                s.Step();
                _ = s.GetLiveIntensity("emitter-printer");
                _ = s.GetLiveIntensity("emitter-desk-phone");
                _ = s.DrainImpacts(impactBuf);
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine($"  p4 steady-state 1000 ticks allocated: {allocated} bytes");
            Check(allocated == 0, $"p4 steady-state loop allocated {allocated} bytes over 1000 ticks");
        }),

        ("p7 horny: crotch poke gates strictly on Pelvis-local lower-front region at 0 and 180 deg Y rotation", () =>
        {
            int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");
            foreach (float yawDeg in new[] { 0f, 180f })
            {
                float halfRad = yawDeg * (MathF.PI / 180f) * 0.5f;
                var rot = (0f, MathF.Sin(halfRad), 0f, MathF.Cos(halfRad));

                // Positive cases: lower-front collider crotch and skin crotch
                foreach (var (label, lx, ly, lz) in new[]
                {
                    ("collider-crotch", 0f, -0.06f, 0.09f),
                    ("skin-crotch", 0f, -0.12f, 0.11f),
                })
                {
                    using var s = new SandboxSession();
                    var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                    s.SetEntityTransform(fella, (0f, 0f, 0f), rot);
                    s.Play();
                    for (int t = 0; t < 10; t++) s.Step();
                    var pt = PelvisWorldPoint(s, fella, pelvis, lx, ly, lz);
                    s.Poke(fella, pelvis, pt, new BodyPoint(0f, 0f, 1f));
                    for (int t = 0; t < 36; t++) s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    Check(st.Horny > 0.01 && st.Arousal == 0.0 && st.Pain == 0.0,
                        $"yaw={yawDeg} {label} failed (Horny={st.Horny:F4}, Arousal={st.Arousal:F4}, Pain={st.Pain:F4})");
                }

                // Negative cases: belly, center, outer hips, back
                foreach (var (label, lx, ly, lz) in new[]
                {
                    ("belly", 0f, 0.04f, 0.09f),
                    ("center", 0f, 0f, 0f),
                    ("hip-left", 0.12f, -0.06f, 0.09f),
                    ("hip-right", -0.12f, -0.06f, 0.09f),
                    ("back", 0f, -0.06f, -0.09f),
                })
                {
                    using var s = new SandboxSession();
                    var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                    s.SetEntityTransform(fella, (0f, 0f, 0f), rot);
                    s.Play();
                    for (int t = 0; t < 10; t++) s.Step();
                    var pt = PelvisWorldPoint(s, fella, pelvis, lx, ly, lz);
                    s.Poke(fella, pelvis, pt, new BodyPoint(0f, 0f, 1f));
                    for (int t = 0; t < 36; t++) s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    Check(st.Horny == 0.0 && st.Arousal == 0.0,
                        $"yaw={yawDeg} {label} raised Horny or Arousal (Horny={st.Horny:F4}, Arousal={st.Arousal:F4})");
                }
            }
        }),

        ("p7 balance: grab, welded-prop grab, and airborne lifting zero balance force/torque immediately", () =>
        {
            int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");
            int torso = SeatedPuppet.Plan.PartIndex("Torso");
            int footL = SeatedPuppet.Plan.PartIndex("Foot", Lodur.Side.Left);

            // 1. Direct grab lifted to Y=1.25 m (below old AssistFadeStartY!) and moved sideways: zero hip-pin
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.Play();
                for (int t = 0; t < 60; t++) s.Step();

                var st0 = s.GetFellaState(fella)!.Value;
                s.BeginGrab(fella, torso, st0.Head);
                // Lift slightly so feet clear ground while Pelvis stays < 1.35 m (inside old hip-pin range)
                for (int t = 0; t < 90; t++)
                {
                    s.MoveGrab(new BodyPoint(1.2f * MathF.Min(1f, t / 45f), 1.95f, 0f));
                    s.Step();
                }
                var stGrab = s.GetFellaState(fella)!.Value;
                Check(stGrab.Pelvis.X > 0.60f, $"grabbed Fella resisted horizontal drag (Pelvis.X={stGrab.Pelvis.X:F2})");
                s.EndGrab();

                // While airborne after release (before foot hits ground), Pelvis must fall freely with zero sky-hook
                float py0 = s.GetFellaState(fella)!.Value.Pelvis.Y;
                for (int t = 0; t < 20; t++) s.Step();
                float py1 = s.GetFellaState(fella)!.Value.Pelvis.Y;
                Check(py1 < py0 - 0.10f, $"released airborne Fella was sky-hooked ({py0:F2} -> {py1:F2})");
            }

            // 2. Welded prop grab: dragging prop welded to Fella zeroes balance assist
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                var prop = s.SpawnProp(SandboxPropShape.Box, (0f, 1.45f, 0.25f), (0.12f, 0.12f, 0.12f), density: 200f);
                s.CreateJoint(SandboxJointKind.Weld, fella, torso, prop, -1, (0f, 1.45f, 0.15f));
                s.Play();
                for (int t = 0; t < 30; t++) s.Step();

                s.BeginGrab(prop, -1, new BodyPoint(0f, 1.45f, 0.25f));
                for (int t = 0; t < 90; t++)
                {
                    s.MoveGrab(new BodyPoint(1.4f * MathF.Min(1f, t / 45f), 2.1f, 0.25f));
                    s.Step();
                }
                var st = s.GetFellaState(fella)!.Value;
                float footLY = PartPose(s, fella, footL).Pos.Y;
                Console.WriteLine($"  p7 welded-prop grab: Pelvis=({st.Pelvis.X:F2},{st.Pelvis.Y:F2}), FootL.Y={footLY:F2}");
                Check(st.Pelvis.X > 0.70f && footLY > 0.20f,
                    $"welded-prop grab had hip-pin resistance (Pelvis.X={st.Pelvis.X:F2}, FootL.Y={footLY:F2})");
            }

            // 3. Spawned high airborne (Y=0.8 m -> Pelvis.Y=1.91 m) and falling past Y=1.2 m: zero assist until foot touches
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0.8f, 0f), FellaBrainKind.Passive, restrained: false);
                s.Play();
                float maxVelY = float.NegativeInfinity;
                for (int t = 0; t < 40; t++)
                {
                    s.Step();
                    int pLane = PartLane(s, fella, pelvis);
                    float vy = s.View.VelocityY[pLane];
                    if (t == 30) maxVelY = vy;
                }
                // Free-fall at t=30 (0.25 s): v = -9.81 * 0.25 = -2.45 m/s
                Check(maxVelY < -2.2f, $"airborne drop slowed before foot contact (vy={maxVelY:F2})");
            }
        }),

        ("p7 balance: Chamber rel@0/rel@240, Office rel@0, and Passive poke60 settle upright (< 10 deg); broken will collapses", () =>
        {
            string? firstError = null;
            void CheckUpright(string label, SandboxSession s, string fellaId)
            {
                var st = s.GetFellaState(fellaId)!.Value;
                var (pTilt, tTilt, legLean) = MeasureTilts(s, fellaId);
                var fl = PartPose(s, fellaId, SeatedPuppet.Plan.PartIndex("Foot", Lodur.Side.Left)).Pos;
                var fr = PartPose(s, fellaId, SeatedPuppet.Plan.PartIndex("Foot", Lodur.Side.Right)).Pos;
                Console.WriteLine($"  p7 {label}: pTilt={pTilt:F2}, tTilt={tTilt:F2}, legLean={legLean:F2}, P=({st.Pelvis.X:F2},{st.Pelvis.Y:F2},{st.Pelvis.Z:F2}), FL=({fl.X:F2},{fl.Y:F2},{fl.Z:F2}), FR=({fr.X:F2},{fr.Y:F2},{fr.Z:F2}), Head.Y={st.Head.Y:F2}");
                if (firstError is null)
                {
                    if (!(st.Pelvis.Y > 0.90f && st.Head.Y > 1.50f))
                        firstError = $"{label} did not stay standing (Pelvis.Y={st.Pelvis.Y:F2}, Head.Y={st.Head.Y:F2})";
                    else if (!(pTilt < 10f && tTilt < 10f && legLean < 10f))
                        firstError = $"{label} locked in diagonal lean (pTilt={pTilt:F2}, tTilt={tTilt:F2}, legLean={legLean:F2})";
                }
            }

            // Chamber rel@0
            using (var s = new SandboxSession())
            {
                s.LoadScene(SandboxPresets.PainBoxChamber());
                s.Play();
                s.ReleaseFellaRestraints("fella-1");
                for (int t = 0; t < 720; t++) s.Step();
                CheckUpright("Chamber rel@0", s, "fella-1");
            }

            // Chamber rel@240
            using (var s = new SandboxSession())
            {
                s.LoadScene(SandboxPresets.PainBoxChamber());
                s.Play();
                for (int t = 0; t < 240; t++) s.Step();
                s.ReleaseFellaRestraints("fella-1");
                for (int t = 0; t < 720; t++) s.Step();
                CheckUpright("Chamber rel@240", s, "fella-1");
            }

            // Office rel@0
            using (var s = new SandboxSession())
            {
                s.LoadScene(SandboxPresets.Office());
                s.Play();
                s.ReleaseFellaRestraints("fella-1");
                for (int t = 0; t < 720; t++) s.Step();
                CheckUpright("Office rel@0", s, "fella-1");
            }

            // Passive 60 N*s forward poke recovery
            using (var s = new SandboxSession())
            {
                int torso = SeatedPuppet.Plan.PartIndex("Torso");
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.Play();
                for (int t = 0; t < 120; t++) s.Step();
                var tp = PartPose(s, fella, torso).Pos;
                s.Poke(fella, torso, tp, new BodyPoint(0f, 0f, 60f));
                for (int t = 0; t < 720; t++) s.Step();
                CheckUpright("Passive poke60", s, fella);
            }

            if (firstError is not null) throw new InvalidOperationException(firstError);

            // Chamber broken will (rel@1800+ when Will <= 0.05 -> collapses)
            using (var s = new SandboxSession())
            {
                s.LoadScene(SandboxPresets.PainBoxChamber());
                s.Play();
                for (int t = 0; t < 2400 && (t < 1800 || s.GetFellaState("fella-1")!.Value.Will > 0.05); t++) s.Step();
                var brokenSt = s.GetFellaState("fella-1")!.Value;
                Check(brokenSt.Will <= 0.05, $"Chamber did not break will <= 0.05 within 2400 ticks (Will={brokenSt.Will:F3})");
                s.ReleaseFellaRestraints("fella-1");
                for (int t = 0; t < 480; t++) s.Step();
                var endSt = s.GetFellaState("fella-1")!.Value;
                Console.WriteLine($"  p7 Chamber broken-will collapse (t={s.TickIndex - 480}): Will={brokenSt.Will:F3}, Head.Y={endSt.Head.Y:F2}");
                Check(endSt.Head.Y < 0.60f, $"Chamber broken-will release did not collapse (Head.Y={endSt.Head.Y:F2})");
            }
        }),

        ("p7 balance: Ankle.Left severance and weak leg MotorCeiling collapse instead of levitating", () =>
        {
            // 1. Sever Ankle.Left -> collapses
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false, slowScale: 200.0);
                int footL = SeatedPuppet.Plan.PartIndex("Foot", Lodur.Side.Left);
                int ankleL = SeatedPuppet.Plan.JointIndex("Ankle", Lodur.Side.Left);
                s.Play();
                for (int t = 0; t < 60; t++) s.Step();
                var fp = PartPose(s, fella, footL).Pos;
                var hit = s.Raycast(new BodyPoint(fp.X + 0.4f, fp.Y, fp.Z), new BodyPoint(-1f, 0f, 0f));
                Check(hit is { PartIndex: var hpi } && hpi == footL, "raycast missed Foot.Left for ankle sever test");
                for (int k = 0; k < 5 && !((s.SeveredJointMask(fella) & (1u << ankleL)) != 0); k++)
                {
                    s.Wound(fella, footL, hit!.Value.Point, hit.Value.Normal, WoundTool.Knife);
                    s.Step();
                }
                Check((s.SeveredJointMask(fella) & (1u << ankleL)) != 0,
                    $"Ankle.Left did not sever (mask=0x{s.SeveredJointMask(fella):X})");
                for (int t = 0; t < 480; t++) s.Step();
                var st = s.GetFellaState(fella)!.Value;
                Console.WriteLine($"  p7 Ankle.Left sever: Pelvis.Y={st.Pelvis.Y:F2}, Head.Y={st.Head.Y:F2}");
                Check(st.Head.Y < 0.80f || st.Pelvis.Y < 0.65f,
                    $"Ankle.Left severed Fella levitated instead of collapsing (Pelvis.Y={st.Pelvis.Y:F2}, Head.Y={st.Head.Y:F2})");
            }

            // 2. Weak leg MotorCeiling (single severe Shin.Left muscle cut without severing joint or knocking unconscious) -> collapses
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false, slowScale: 1.0);
                int shinL = SeatedPuppet.Plan.PartIndex("Shin", Lodur.Side.Left);
                s.Play();
                for (int t = 0; t < 60; t++) s.Step();
                var muscleShred = new WoundTool(0.015, 24.0);
                var spL = PartPose(s, fella, shinL).Pos;
                s.Wound(fella, shinL, new BodyPoint(spL.X, spL.Y, spL.Z + 0.055f), new BodyPoint(0f, 0f, 1f), muscleShred);
                for (int t = 0; t < 480; t++) s.Step();
                var st = s.GetFellaState(fella)!.Value;
                var fellasObj = typeof(SandboxSession).GetField("_fellas", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(s)!;
                var tryGet = fellasObj.GetType().GetMethod("TryGetValue")!;
                var argsArr = new object?[] { fella, null };
                tryGet.Invoke(fellasObj, argsArr);
                var fellaObj = argsArr[1]!;
                var phys = (Lodur.Physiology)fellaObj.GetType().GetField("Physiology")!.GetValue(fellaObj)!;
                int hipL = SeatedPuppet.Plan.JointIndex("Hip", Lodur.Side.Left);
                int hipR = SeatedPuppet.Plan.JointIndex("Hip", Lodur.Side.Right);
                int kneeL = SeatedPuppet.Plan.JointIndex("Knee", Lodur.Side.Left);
                int kneeR = SeatedPuppet.Plan.JointIndex("Knee", Lodur.Side.Right);
                int ankleL = SeatedPuppet.Plan.JointIndex("Ankle", Lodur.Side.Left);
                int ankleR = SeatedPuppet.Plan.JointIndex("Ankle", Lodur.Side.Right);
                double minCeiling = Math.Min(
                    Math.Min(phys.MotorCeiling(hipL), phys.MotorCeiling(hipR)),
                    Math.Min(Math.Min(phys.MotorCeiling(kneeL), phys.MotorCeiling(kneeR)),
                             Math.Min(phys.MotorCeiling(ankleL), phys.MotorCeiling(ankleR))));
                double rawLegFactor = Math.Clamp(minCeiling / phys.Consciousness, 0.0, 1.0);
                Console.WriteLine($"  p7 weak leg MotorCeiling: mask=0x{s.SeveredJointMask(fella):X}, Consc={st.Consciousness:F2}, Pain={st.Pain:F2}, rawLegFactor={rawLegFactor:F3} (minCeiling={minCeiling:F3}), Pelvis.Y={st.Pelvis.Y:F2}, Head.Y={st.Head.Y:F2}");
                Check(s.SeveredJointMask(fella) == 0u, $"muscleShred severed a joint unexpectedly (mask=0x{s.SeveredJointMask(fella):X})");
                Check(st.Consciousness > 0.25, $"Consciousness dropped to KO ({st.Consciousness:F2}), masking MotorCeiling test");
                Check(st.Head.Y < 0.80f || st.Pelvis.Y < 0.65f,
                    $"leg-weakened Fella levitated instead of collapsing (Pelvis.Y={st.Pelvis.Y:F2}, Head.Y={st.Head.Y:F2})");
            }
        }),

        ("p7 balance: 1000 steady-state grounded + stepping ticks allocate 0 bytes", () =>
        {
            using var s = new SandboxSession();
            int torso = SeatedPuppet.Plan.PartIndex("Torso");
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
            s.Play();
            for (int t = 0; t < 180; t++) s.Step();
            var tp = PartPose(s, fella, torso).Pos;
            s.Poke(fella, torso, tp, new BodyPoint(0f, 0f, 45f));
            for (int t = 0; t < 60; t++) s.Step();
            s.Poke(fella, torso, PartPose(s, fella, torso).Pos, new BodyPoint(30f, 0f, 0f));
            for (int t = 0; t < 180; t++) s.Step();

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int t = 0; t < 1000; t++)
            {
                if (t == 250)
                {
                    var p2 = PartPose(s, fella, torso).Pos;
                    s.Poke(fella, torso, p2, new BodyPoint(30f, 0f, 0f));
                }
                s.Step();
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine($"  p7 steady-state balance 1000 ticks allocated: {allocated} bytes");
            Check(allocated == 0, $"p7 steady-state balance allocated {allocated} bytes over 1000 ticks");
        }),

        ("sandbox p8: 320 repeated knife cuts succeed with 0 steady-state alloc", () =>
        {
            using var s = new SandboxSession();
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
            int lowerArmL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
            s.Play();
            for (int t = 0; t < 10; t++) s.Step();

            var pos = PartPose(s, fella, lowerArmL).Pos;
            var hit = s.Raycast(new BodyPoint(pos.X + 0.5f, pos.Y, pos.Z), new BodyPoint(-1f, 0f, 0f));
            Check(hit is { PartIndex: var pIdx } && pIdx == lowerArmL, "raycast missed LowerArm.Left");

            for (int c = 0; c < 320; c++)
            {
                if (c == 20)
                {
                    long cutBefore = GC.GetAllocatedBytesForCurrentThread();
                    for (; c < 320; c++)
                    {
                        if (!s.Wound(fella, lowerArmL, hit!.Value.Point, hit.Value.Normal, WoundTool.Knife))
                            throw new InvalidOperationException($"cut {c} was refused");
                    }
                    long cutAlloc = GC.GetAllocatedBytesForCurrentThread() - cutBefore;
                    Console.WriteLine($"  p8 cuts 20..319 allocated: {cutAlloc} bytes");
                    Check(cutAlloc == 0, $"cuts 20..319 allocated {cutAlloc} bytes");
                    break;
                }
                if (!s.Wound(fella, lowerArmL, hit!.Value.Point, hit.Value.Normal, WoundTool.Knife))
                    throw new InvalidOperationException($"cut {c} was refused");
            }
            Check(s.GetFellaState(fella)!.Value.Wounds == 320,
                $"expected Wounds == 320, got {s.GetFellaState(fella)!.Value.Wounds}");

            for (int t = 0; t < 240; t++) s.Step();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int t = 0; t < 240; t++) s.Step();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine($"  p8 320 cuts steady-state 240 ticks allocated: {allocated} bytes");
            Check(allocated == 0, $"steady-state after 320 cuts allocated {allocated} bytes");
        }),

        ("sandbox p8: 320 LowerArm.Left cuts do not starve BodyTouch head concussion or increment Refused", () =>
        {
            using var s = new SandboxSession();
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
            int lowerArmL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
            int head = SeatedPuppet.Plan.PartIndex("Head");
            s.Play();
            for (int t = 0; t < 10; t++) s.Step();

            var armPos = PartPose(s, fella, lowerArmL).Pos;
            var hit = s.Raycast(new BodyPoint(armPos.X + 0.5f, armPos.Y, armPos.Z), new BodyPoint(-1f, 0f, 0f));
            Check(hit is { PartIndex: var pIdx } && pIdx == lowerArmL, "raycast missed LowerArm.Left");
            for (int c = 0; c < 320; c++)
                Check(s.Wound(fella, lowerArmL, hit!.Value.Point, hit.Value.Normal, WoundTool.Knife), $"cut {c} refused");

            var headPos = PartPose(s, fella, head).Pos;
            var prop = s.SpawnProp(SandboxPropShape.Box, (headPos.X, headPos.Y, headPos.Z + 0.35f), (0.15f, 0.15f, 0.15f), density: 800f);
            float propMass = s.BodyMass(prop, -1);
            s.Poke(prop, -1, new BodyPoint(headPos.X, headPos.Y, headPos.Z + 0.35f), new BodyPoint(0f, 0f, -15f * propMass));

            double minConsc = 1.0;
            for (int t = 0; t < 30; t++)
            {
                s.Step();
                double consc = s.GetFellaState(fella)!.Value.Consciousness;
                if (consc < minConsc) minConsc = consc;
            }
            int refused = s.FellaPhysiologyRefused(fella);
            var endSt = s.GetFellaState(fella)!.Value;
            Console.WriteLine($"  p8 320 cuts + 15 m/s head impact: Refused={refused}, minConsc={minConsc:F3}, endConsc={endSt.Consciousness:F3}, dead={endSt.Dead}");
            Check(refused == 0, $"BodyTouch starved after 320 cuts: Physiology.Refused={refused}");
            Check(!endSt.Dead && minConsc <= 0.25, $"head concussion did not trigger after 320 cuts (minConsc={minConsc:F3}, dead={endSt.Dead})");
        }),

        ("sandbox p8: Pain, Strain, Horny, and Analgesia decay to exact 0.0 after PainBox turns off", () =>
        {
            using var s = new SandboxSession();
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Chamber, restrained: true);
            var pb = s.SpawnPainBox((0f, 1.15f, 0f), (0.6f, 0.8f, 0.6f), intensity: 1.0);
            int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");
            s.Play();
            for (int t = 0; t < 360; t++) s.Step();
            var hot = s.GetFellaState(fella)!.Value;
            Check(hot.Pain > 0.1 && hot.Strain > 0.05,
                $"expected Pain>0.1 & Strain>0.05 under PainBox, got Pain={hot.Pain:F4}, Strain={hot.Strain:F4}");

            s.Poke(fella, pelvis, PelvisWorldPoint(s, fella, pelvis, 0f, -0.06f, 0.09f), new BodyPoint(0f, 0f, 1f));
            Check(s.InjectPainkiller(fella), "InjectPainkiller failed");
            s.Step();
            Check(s.GetFellaState(fella)!.Value.Horny > 0.1 && s.GetFellaState(fella)!.Value.Analgesia > 0.5,
                "Horny / Analgesia did not activate before quiet decay");

            s.SetPainBoxIntensity(pb, 0.0);
            for (int t = 0; t < 120 * 210; t++)
            {
                s.Step();
                var cur = s.GetFellaState(fella)!.Value;
                if (cur.Pain == 0.0 && cur.Strain == 0.0 && cur.Arousal == 0.0 && cur.Horny == 0.0 && cur.Analgesia == 0.0) break;
            }
            var quiet = s.GetFellaState(fella)!.Value;
            Console.WriteLine($"  p8 quiet decay: Pain={quiet.Pain}, Strain={quiet.Strain}, Arousal={quiet.Arousal}, Horny={quiet.Horny}, Analgesia={quiet.Analgesia}");
            Check(quiet.Pain == 0.0 && quiet.Strain == 0.0 && quiet.Arousal == 0.0 && quiet.Horny == 0.0 && quiet.Analgesia == 0.0,
                $"expected exact 0.0 after quiet decay, got Pain={quiet.Pain}, Strain={quiet.Strain}, Arousal={quiet.Arousal}, Horny={quiet.Horny}, Analgesia={quiet.Analgesia}");
        }),

        ("sandbox p8: BloodLoss death zeroes all non-BloodLoss bars while BloodLoss >= 1.0", () =>
        {
            using var s = new SandboxSession();
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
            var pb = s.SpawnPainBox((0f, 1.15f, 0f), (0.6f, 0.8f, 0.6f), intensity: 0.9);
            int torso = SeatedPuppet.Plan.PartIndex("Torso");
            int head = SeatedPuppet.Plan.PartIndex("Head");
            int thighL = SeatedPuppet.Plan.PartIndex("Thigh", Lodur.Side.Left);
            s.Play();
            for (int t = 0; t < 10; t++) s.Step();
            Check(s.InjectHorny(fella), "InjectHorny failed before BloodLoss death");
            Check(s.InjectPainkiller(fella), "InjectPainkiller failed before BloodLoss death");

            foreach (int part in new[] { head, torso, thighL })
            {
                var pt = PartPose(s, fella, part).Pos;
                var hit = s.Raycast(new BodyPoint(pt.X, pt.Y, pt.Z + 0.5f), new BodyPoint(0f, 0f, -1f));
                if (hit is { PartIndex: var pi } && pi == part)
                {
                    for (int c = 0; c < 4; c++)
                        s.Wound(fella, part, hit.Value.Point, hit.Value.Normal, WoundTool.Knife);
                }
            }

            bool died = false;
            for (int t = 0; t < 120 * 240; t++)
            {
                s.Step();
                if (s.GetFellaState(fella)!.Value.Dead)
                {
                    s.SetPainBoxIntensity(pb, 0.0);
                    s.Step();
                    died = true;
                    break;
                }
            }
            var st = s.GetFellaState(fella)!.Value;
            Console.WriteLine($"  p8 death state: Dead={st.Dead}, Cause={st.DeathCause}, BloodLoss={st.BloodLoss:F3}, Pain={st.Pain}, Strain={st.Strain}, Arousal={st.Arousal}, Horny={st.Horny}, Analgesia={st.Analgesia}, Will={st.Will}, Resolve={st.Resolve}, AirHunger={st.AirHunger}, Consc={st.Consciousness}");
            Check(died && st.Dead && st.DeathCause == Lodur.DeathCause.BloodLoss,
                $"expected BloodLoss death, got Dead={st.Dead}, Cause={st.DeathCause}");
            Check(st.BloodLoss >= 1.0, $"expected BloodLoss >= 1.0, got {st.BloodLoss}");
            Check(st.Pain == 0.0 && st.Strain == 0.0 && st.Arousal == 0.0 && st.Horny == 0.0 && st.Analgesia == 0.0 &&
                  st.Will == 0.0 && st.Resolve == 0.0 && st.AirHunger == 0.0 && st.Consciousness == 0.0,
                $"death left non-zero bar: Pain={st.Pain}, Strain={st.Strain}, Arousal={st.Arousal}, Horny={st.Horny}, Analgesia={st.Analgesia}, Will={st.Will}, Resolve={st.Resolve}, AirHunger={st.AirHunger}, Consc={st.Consciousness}");
        }),

        ("sandbox p8: severed Head and LowerArm stop rolling (|w| < 0.05 rad/s) within 3 s on ground", () =>
        {
            using var s = new SandboxSession();
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
            int head = SeatedPuppet.Plan.PartIndex("Head");
            int lowerArmL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
            int neckJoint = SeatedPuppet.Plan.JointIndex("Neck");
            int elbowL = SeatedPuppet.Plan.JointIndex("Elbow", Lodur.Side.Left);
            s.Play();
            for (int t = 0; t < 20; t++) s.Step();

            for (int k = 0; k < 10 && (s.SeveredJointMask(fella) & (1u << neckJoint)) == 0u; k++)
            {
                var hp = PartPose(s, fella, head).Pos;
                var hit = s.Raycast(new BodyPoint(hp.X, hp.Y - 0.04f, hp.Z + 0.5f), new BodyPoint(0f, 0f, -1f));
                if (hit is { PartIndex: var pi } && pi == head)
                    s.Wound(fella, head, hit.Value.Point, hit.Value.Normal, WoundTool.Knife);
                s.Step();
            }
            for (int k = 0; k < 10 && (s.SeveredJointMask(fella) & (1u << elbowL)) == 0u; k++)
            {
                var ap = PartPose(s, fella, lowerArmL).Pos;
                var hit = s.Raycast(new BodyPoint(ap.X + 0.5f, ap.Y, ap.Z), new BodyPoint(-1f, 0f, 0f));
                if (hit is { PartIndex: var pi } && pi == lowerArmL)
                    s.Wound(fella, lowerArmL, hit.Value.Point, hit.Value.Normal, WoundTool.Knife);
                s.Step();
            }
            uint mask = s.SeveredJointMask(fella);
            Check((mask & (1u << neckJoint)) != 0u && (mask & (1u << elbowL)) != 0u,
                $"expected Neck & Elbow.Left severed (mask=0x{mask:X})");

            // Let severed parts settle onto the ground, then spin them tangentially and verify damping settles |w| < 0.05 within 3 s.
            for (int t = 0; t < 240; t++) s.Step();
            var headPos = PartPose(s, fella, head).Pos;
            var armPos = PartPose(s, fella, lowerArmL).Pos;
            s.Poke(fella, head, new BodyPoint(headPos.X, headPos.Y + 0.06f, headPos.Z), new BodyPoint(8f, 0f, 0f));
            s.Poke(fella, lowerArmL, new BodyPoint(armPos.X, armPos.Y + 0.04f, armPos.Z), new BodyPoint(0f, 0f, 6f));

            for (int t = 0; t < 360; t++) s.Step();
            var v = s.View;
            int headLane = PartLane(s, fella, head);
            int armLane = PartLane(s, fella, lowerArmL);
            float hw = MathF.Sqrt(v.AngularVelocityX[headLane] * v.AngularVelocityX[headLane] + v.AngularVelocityY[headLane] * v.AngularVelocityY[headLane] + v.AngularVelocityZ[headLane] * v.AngularVelocityZ[headLane]);
            float aw = MathF.Sqrt(v.AngularVelocityX[armLane] * v.AngularVelocityX[armLane] + v.AngularVelocityY[armLane] * v.AngularVelocityY[armLane] + v.AngularVelocityZ[armLane] * v.AngularVelocityZ[armLane]);
            Console.WriteLine($"  p8 severed ground angular speeds after 3s: Head={hw:F4}, LowerArm.L={aw:F4}");
            Check(hw < 0.05f && aw < 0.05f, $"severed parts kept rolling: Head={hw:F4}, LowerArm.L={aw:F4}");
        }),

        ("sandbox p8: severed Thigh with roll spin (w=8 rad/s, v.z=0.5 m/s) on floor damps to < 0.05 rad/s and < 0.01 m/s horizontal within 3 s", () =>
        {
            using var s = new SandboxSession();
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
            int thighL = SeatedPuppet.Plan.PartIndex("Thigh", Lodur.Side.Left);
            int shinL = SeatedPuppet.Plan.PartIndex("Shin", Lodur.Side.Left);
            int hipL = SeatedPuppet.Plan.JointIndex("Hip", Lodur.Side.Left);
            int kneeL = SeatedPuppet.Plan.JointIndex("Knee", Lodur.Side.Left);

            s.Play();
            for (int t = 0; t < 20; t++) s.Step();

            for (int k = 0; k < 10 && (s.SeveredJointMask(fella) & (1u << hipL)) == 0u; k++)
            {
                var tp = PartPose(s, fella, thighL).Pos;
                s.Wound(fella, thighL, tp, new BodyPoint(0f, 1f, 0f), WoundTool.Knife);
                s.Step();
            }
            for (int k = 0; k < 10 && (s.SeveredJointMask(fella) & (1u << kneeL)) == 0u; k++)
            {
                var sp = PartPose(s, fella, shinL).Pos;
                s.Wound(fella, shinL, sp, new BodyPoint(0f, 0f, 1f), WoundTool.Knife);
                s.Step();
            }
            uint mask = s.SeveredJointMask(fella);
            Check((mask & (1u << hipL)) != 0u && (mask & (1u << kneeL)) != 0u,
                $"expected Hip.Left & Knee.Left severed (mask=0x{mask:X})");

            // Place the severed Thigh capsule horizontally along world X on the floor away from the Fella,
            // give it pure roll spin (w.x = 8 rad/s, v.z = 0.5 m/s), and verify ground contact damping settles |w| < 0.05 and |vh| < 0.01 within 3 s.
            var worldField = typeof(SandboxSession).GetField("_world", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var world = (global::Ymir.Box3D.Box3DSoaWorld)worldField.GetValue(s)!;
            int thighLane = PartLane(s, fella, thighL);
            var v0 = s.View;
            var thighHandle = new global::Ymir.Box3D.Box3DSoaBodyHandle(thighLane, v0.BodyGeneration[thighLane]);
            float thighRadius = v0.Size0[thighLane];
            var rotXAlongWorldX = (0f, 0f, MathF.Sin(MathF.PI / 4f), MathF.Cos(MathF.PI / 4f));
            world.SetBodyMotion(
                thighHandle,
                position: (3f, thighRadius, 0f),
                rotation: rotXAlongWorldX,
                linearVelocity: (0f, 0f, 0.5f),
                angularVelocity: (8f, 0f, 0f));

            for (int t = 0; t < 360; t++) s.Step();
            var v = s.View;
            float tw = MathF.Sqrt(
                v.AngularVelocityX[thighLane] * v.AngularVelocityX[thighLane] +
                v.AngularVelocityY[thighLane] * v.AngularVelocityY[thighLane] +
                v.AngularVelocityZ[thighLane] * v.AngularVelocityZ[thighLane]);
            float tvh = MathF.Sqrt(
                v.VelocityX[thighLane] * v.VelocityX[thighLane] +
                v.VelocityZ[thighLane] * v.VelocityZ[thighLane]);
            Console.WriteLine($"  p8 severed Thigh roll after 3s: |w|={tw:F4} rad/s, |vh|={tvh:F4} m/s");
            Check(tw < 0.05f && tvh < 0.01f, $"severed Thigh kept rolling: |w|={tw:F4} rad/s, |vh|={tvh:F4} m/s");
        }),

        ("sandbox p8: intact same-Fella weld throws while severed Palm.Left <-> Torso and Head <-> Crate welds succeed", () =>
        {
            using var s = new SandboxSession();
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
            var crate = s.SpawnProp(SandboxPropShape.Box, (0.6f, 0.5f, 0f), (0.2f, 0.2f, 0.2f));
            int torso = SeatedPuppet.Plan.PartIndex("Torso");
            int head = SeatedPuppet.Plan.PartIndex("Head");
            int palmL = SeatedPuppet.Plan.PartIndex("Palm", Lodur.Side.Left);
            int lowerArmL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
            int upperArmL = SeatedPuppet.Plan.PartIndex("UpperArm", Lodur.Side.Left);
            int wristL = SeatedPuppet.Plan.JointIndex("Wrist", Lodur.Side.Left);
            int neckJoint = SeatedPuppet.Plan.JointIndex("Neck");

            bool threwIntact = false;
            try
            {
                s.CreateJoint(SandboxJointKind.Weld, fella, palmL, fella, torso, (0f, 1f, 0f));
            }
            catch (ArgumentException)
            {
                threwIntact = true;
            }
            Check(threwIntact, "intact same-Fella Palm.Left <-> Torso weld did not throw");

            s.Play();
            for (int t = 0; t < 15; t++) s.Step();
            for (int k = 0; k < 10 && (s.SeveredJointMask(fella) & (1u << wristL)) == 0u; k++)
            {
                var pp = PartPose(s, fella, palmL).Pos;
                var hit = s.Raycast(new BodyPoint(pp.X + 0.4f, pp.Y, pp.Z), new BodyPoint(-1f, 0f, 0f));
                if (hit is { PartIndex: var pi } && pi == palmL)
                    s.Wound(fella, palmL, hit.Value.Point, hit.Value.Normal, WoundTool.Knife);
                s.Step();
            }
            for (int k = 0; k < 10 && (s.SeveredJointMask(fella) & (1u << neckJoint)) == 0u; k++)
            {
                var hp = PartPose(s, fella, head).Pos;
                var hit = s.Raycast(new BodyPoint(hp.X, hp.Y - 0.04f, hp.Z + 0.5f), new BodyPoint(0f, 0f, -1f));
                if (hit is { PartIndex: var pi } && pi == head)
                    s.Wound(fella, head, hit.Value.Point, hit.Value.Normal, WoundTool.Knife);
                s.Step();
            }
            uint mask = s.SeveredJointMask(fella);
            Check((mask & (1u << wristL)) != 0u && (mask & (1u << neckJoint)) != 0u,
                $"expected Wrist.Left & Neck severed (mask=0x{mask:X})");

            // Connected parts in the same limb component must still reject self-weld.
            bool threwConnected = false;
            try
            {
                s.CreateJoint(SandboxJointKind.Weld, fella, lowerArmL, fella, upperArmL, (0f, 1f, 0f));
            }
            catch (ArgumentException)
            {
                threwConnected = true;
            }
            Check(threwConnected, "connected LowerArm.Left <-> UpperArm.Left weld did not throw");

            var palmPos = PartPose(s, fella, palmL).Pos;
            string jSelf = s.CreateJoint(SandboxJointKind.Weld, fella, palmL, fella, torso, (palmPos.X, palmPos.Y, palmPos.Z));
            var headPos = PartPose(s, fella, head).Pos;
            string jCrate = s.CreateJoint(SandboxJointKind.Weld, fella, head, crate, null, (headPos.X, headPos.Y, headPos.Z));
            Check(!string.IsNullOrEmpty(jSelf) && !string.IsNullOrEmpty(jCrate),
                "severed Palm.Left <-> Torso or Head <-> Crate weld returned empty joint id");
        }),

        ("sandbox p9: Painkiller syringe suppresses PainBox and wound Pain, stops Chamber thrash, allows Frozen, refuses Dead/Edit, and decays back", () =>
        {
            using var s = new SandboxSession();
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Chamber, restrained: true);
            s.SpawnPainBox((0f, 1.15f, 0f), (0.6f, 0.8f, 0.6f), intensity: 1.0);
            int lowerArmL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);

            // Refused in Edit mode
            Check(!s.InjectPainkiller(fella), "InjectPainkiller should be refused in Edit mode");

            s.Play();
            // First verify PainBox drives Pain up, then wound LowerArm.Left so TissuePain triggers ChamberBrain.PainThrashId
            for (int t = 0; t < 180; t++) s.Step();
            var pbPain = s.GetFellaState(fella)!.Value;
            Check(pbPain.Pain > 0.35, $"expected Pain > 0.35 under PainBox, got Pain={pbPain.Pain:F4}");

            var armPt = PartPose(s, fella, lowerArmL).Pos;
            var hit = s.Raycast(new BodyPoint(armPt.X + 0.5f, armPt.Y, armPt.Z), new BodyPoint(-1f, 0f, 0f));
            Check(hit is { PartIndex: var pi } && pi == lowerArmL, "raycast missed LowerArm.Left");
            Check(s.Wound(fella, lowerArmL, hit!.Value.Point, hit.Value.Normal, WoundTool.Knife), "knife cut failed");
            for (int t = 0; t < 30; t++) s.Step();
            var before = s.GetFellaState(fella)!.Value;
            Check(before.Pain > 0.35 && before.GoalId == ChamberBrain.PainThrashId,
                $"expected high Pain & PainThrashId after wound before Painkiller, got Pain={before.Pain:F4}, Goal={before.GoalId}");

            Check(s.InjectPainkiller(fella), "InjectPainkiller failed in Play");
            for (int t = 0; t < 30; t++) s.Step();
            var medicated = s.GetFellaState(fella)!.Value;
            Console.WriteLine($"  p9 painkiller active: Pain={medicated.Pain:F4}, Analgesia={medicated.Analgesia:F4}, Goal={medicated.GoalId}");
            Check(medicated.Analgesia > 0.9 && medicated.Pain < 0.02,
                $"Painkiller did not suppress Pain (Pain={medicated.Pain:F4}, Analgesia={medicated.Analgesia:F4})");
            Check(medicated.GoalId != ChamberBrain.PainThrashId,
                $"Painkiller did not stop Chamber thrash (Goal={medicated.GoalId})");

            // Frozen living Fella still accepts Painkiller
            s.SetEntityFrozen(fella, true);
            Check(s.InjectPainkiller(fella), "InjectPainkiller refused Frozen living Fella");
            s.SetEntityFrozen(fella, false);

            // Analgesia decays back and Pain returns under active PainBox
            for (int t = 0; t < 120 * 30; t++) s.Step();
            var wornOff = s.GetFellaState(fella)!.Value;
            Console.WriteLine($"  p9 painkiller worn off: Pain={wornOff.Pain:F4}, Analgesia={wornOff.Analgesia:F4}, Goal={wornOff.GoalId}");
            Check(wornOff.Analgesia == 0.0 && wornOff.Pain > 0.35,
                $"Painkiller did not wear off cleanly (Analgesia={wornOff.Analgesia:F4}, Pain={wornOff.Pain:F4})");

            // Dead Fella refuses Painkiller
            int head = SeatedPuppet.Plan.PartIndex("Head");
            for (int c = 0; c < 4; c++)
            {
                var hp = PartPose(s, fella, head).Pos;
                var hh = s.Raycast(new BodyPoint(hp.X, hp.Y, hp.Z + 0.5f), new BodyPoint(0f, 0f, -1f));
                if (hh is { PartIndex: var hpi } && hpi == head)
                    s.Wound(fella, head, hh.Value.Point, hh.Value.Normal, WoundTool.Knife);
            }
            for (int t = 0; t < 120 * 180 && !s.GetFellaState(fella)!.Value.Dead; t++) s.Step();
            Check(s.GetFellaState(fella)!.Value.Dead, "Fella did not die");
            Check(!s.InjectPainkiller(fella), "InjectPainkiller should be refused when Dead");
        }),

        ("sandbox p9: Horny syringe bumps +0.65 capped 1.0 even when Frozen, refuses Edit/Pause/Dead, decays linearly, and leaves Arousal == 0", () =>
        {
            using var s = new SandboxSession();
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
            Check(!s.InjectHorny(fella), "InjectHorny should be refused in Edit mode");

            s.Play();
            s.SetEntityFrozen(fella, true);
            Check(s.InjectHorny(fella), "InjectHorny refused Frozen living Fella");
            s.Step();
            var st1 = s.GetFellaState(fella)!.Value;
            Check(Math.Abs(st1.Horny - 0.65) < 0.01 && st1.Arousal == 0.0,
                $"expected Horny ~0.65 and Arousal == 0, got Horny={st1.Horny:F4}, Arousal={st1.Arousal:F4}");

            Check(s.InjectHorny(fella), "second InjectHorny failed");
            s.Step();
            var st2 = s.GetFellaState(fella)!.Value;
            Check(Math.Abs(st2.Horny - 1.0) < 0.01 && st2.Arousal == 0.0,
                $"expected Horny capped at 1.0 and Arousal == 0, got Horny={st2.Horny:F4}, Arousal={st2.Arousal:F4}");

            s.Pause();
            Check(!s.InjectHorny(fella), "InjectHorny should be refused in Pause mode");
            s.Play();

            // Linear decay at 0.04/s -> reaches exact 0.0 within 26s
            for (int t = 0; t < 120 * 27; t++) s.Step();
            var stDecay = s.GetFellaState(fella)!.Value;
            Check(stDecay.Horny == 0.0 && stDecay.Arousal == 0.0,
                $"expected Horny == 0.0 after 27s linear decay, got Horny={stDecay.Horny}");
        }),

        ("sandbox p9: particle-chain Rope holds 70 kg Fella with both tethers, drapes when slack, roundtrips .cc, allows self-rope, breaks on BreakForce, and reclaims slots on Reset", () =>
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"bds-p9-rope-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string storePath = Path.Combine(tempDir, "ropes.cc");
            try
            {
                // 1. Two-end tether holds 70 kg Fella without >0.05 m sag beyond rest length
                using (var s = new SandboxSession())
                {
                    var fella = s.SpawnFella((0f, 1.5f, 0f), FellaBrainKind.Passive, restrained: false);
                    int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");
                    var p0 = PartPose(s, fella, pelvis).Pos;
                    var anchorWorld = (p0.X, p0.Y + 1.0f, p0.Z);
                    string ropeId = s.CreateJoint(
                        SandboxJointKind.Rope,
                        fella,
                        pelvis,
                        null,
                        null,
                        (p0.X, p0.Y, p0.Z),
                        anchorB: anchorWorld);

                    Span<BodyPoint> pts = stackalloc BodyPoint[SandboxSession.RopeParticles];
                    Check(s.TryGetRopePoints(ropeId, pts, out int ptCount) && ptCount == SandboxSession.RopeParticles,
                        "TryGetRopePoints failed immediately after CreateJoint");

                    s.Play();
                    for (int t = 0; t < 240; t++) s.Step();
                    var pEnd = PartPose(s, fella, pelvis).Pos;
                    float stretch = MathF.Sqrt(
                        (pEnd.X - anchorWorld.Item1) * (pEnd.X - anchorWorld.Item1) +
                        (pEnd.Y - anchorWorld.Item2) * (pEnd.Y - anchorWorld.Item2) +
                        (pEnd.Z - anchorWorld.Item3) * (pEnd.Z - anchorWorld.Item3));
                    Console.WriteLine($"  p9 suspended 70kg Fella: pelvisY={pEnd.Y:F3}, dist={stretch:F3} (rest=1.000)");
                    Check(pEnd.Y > 1.0f && stretch <= 1.05f,
                        $"70 kg Fella sagged past 1.05 m (pelvisY={pEnd.Y:F3}, dist={stretch:F3})");
                }

                // 2. Slack rope drapes below straight chord between two frozen bodies
                using (var s = new SandboxSession())
                {
                    var postA = s.SpawnProp(SandboxPropShape.Box, (-0.5f, 1.5f, 0f), (0.1f, 0.1f, 0.1f), frozen: true);
                    var postB = s.SpawnProp(SandboxPropShape.Box, (0.5f, 1.5f, 0f), (0.1f, 0.1f, 0.1f), frozen: true);
                    string ropeId = s.CreateJoint(
                        SandboxJointKind.Rope,
                        postA,
                        -1,
                        postB,
                        -1,
                        (-0.5f, 1.5f, 0f),
                        anchorB: (0.5f, 1.5f, 0f),
                        restLength: 1.5f);
                    s.Play();
                    for (int t = 0; t < 180; t++) s.Step();
                    var mid = s.JointOrigin(ropeId);
                    Check(mid is { Y: < 1.35f }, $"slack rope did not drape below chord Y=1.5 (mid={mid})");
                }

                // 3. .cc save/load roundtrip preserves AnchorBX/Y/Z and RestLength + self-rope rules
                var store = new SandboxSceneStore(storePath);
                using (var s = new SandboxSession(store))
                {
                    var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                    int palmL = SeatedPuppet.Plan.PartIndex("Palm", Lodur.Side.Left);
                    int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");
                    var aPos = PartPose(s, fella, palmL).Pos;
                    var bPos = PartPose(s, fella, pelvis).Pos;
                    string selfRope = s.CreateJoint(
                        SandboxJointKind.Rope,
                        fella,
                        palmL,
                        fella,
                        pelvis,
                        (aPos.X, aPos.Y, aPos.Z),
                        anchorB: (bPos.X, bPos.Y, bPos.Z),
                        restLength: 0.9f);
                    Check(!string.IsNullOrEmpty(selfRope), "self-rope between distinct Fella parts failed");

                    bool samePartThrew = false;
                    try { s.CreateJoint(SandboxJointKind.Rope, fella, pelvis, fella, pelvis, (bPos.X, bPos.Y, bPos.Z)); }
                    catch (ArgumentException) { samePartThrew = true; }
                    Check(samePartThrew, "same-part self-rope did not throw");

                    var prop = s.SpawnProp(SandboxPropShape.Box, (1.2f, 0.5f, 0f), (0.2f, 0.2f, 0.2f));
                    bool samePropThrew = false;
                    try { s.CreateJoint(SandboxJointKind.Rope, prop, -1, prop, -1, (1.2f, 0.5f, 0f)); }
                    catch (ArgumentException) { samePropThrew = true; }
                    Check(samePropThrew, "same-prop self-rope did not throw");

                    s.SaveScene("rope-rt", "Rope Roundtrip");
                }
                using (var s2 = new SandboxSession(new SandboxSceneStore(storePath)))
                {
                    Check(s2.LoadSavedScene("rope-rt"), "LoadSavedScene('rope-rt') failed");
                    Check(s2.Joints.Count == 1 && s2.Joints[0].Kind == SandboxJointKind.Rope, "Rope missing after .cc load");
                    var j = s2.Joints[0];
                    Check(MathF.Abs(j.RestLength - 0.9f) < 1e-4f && j.AnchorBY != 0f,
                        $"Rope fields lost in .cc roundtrip: RestLength={j.RestLength}, AnchorB=({j.AnchorBX},{j.AnchorBY},{j.AnchorBZ})");
                }

                // 4. RemoveEntity & ResetToSetup reclaim slots cleanly across repeated MaxRopes saturation
                using (var s = new SandboxSession())
                {
                    var prop = s.SpawnProp(SandboxPropShape.Box, (0f, 1.0f, 0f), (0.2f, 0.2f, 0.2f), frozen: true);
                    for (int pass = 0; pass < 3; pass++)
                    {
                        s.Play();
                        for (int r = 0; r < SandboxSession.MaxRopes; r++)
                            s.CreateJoint(SandboxJointKind.Rope, prop, -1, null, null, (0f, 1.0f, 0f), anchorB: (0f, 2.0f, 0f));
                        s.ResetToSetup();
                    }
                    string extra = s.CreateJoint(SandboxJointKind.Rope, prop, -1, null, null, (0f, 1.0f, 0f), anchorB: (0f, 2.0f, 0f));
                    Check(!string.IsNullOrEmpty(extra), "Rope creation after ResetToSetup failed");
                    Check(s.RemoveEntity(prop), "RemoveEntity with connected rope failed");
                    Check(s.Joints.Count == 0, "RemoveEntity left rope in Joints");
                }

                // 5. Finite BreakForce snaps loaded rope and emits SandboxEvent
                using (var s = new SandboxSession())
                {
                    var heavy = s.SpawnProp(SandboxPropShape.Box, (0f, 1.5f, 0f), (0.3f, 0.3f, 0.3f), density: 2000f);
                    string ropeId = s.CreateJoint(
                        SandboxJointKind.Rope,
                        heavy,
                        -1,
                        null,
                        null,
                        (0f, 1.5f, 0f),
                        anchorB: (0f, 2.2f, 0f),
                        breakForce: 50f);
                    s.Play();
                    bool snapped = false;
                    var evBuf = new SandboxEvent[16];
                    for (int t = 0; t < 180 && !snapped; t++)
                    {
                        s.Step();
                        int n = s.DrainEvents(evBuf);
                        for (int i = 0; i < n; i++)
                        {
                            if (evBuf[i].BrokenJointId == ropeId) snapped = true;
                        }
                    }
                    Check(snapped && s.Joints.Count == 0,
                        $"loaded rope with BreakForce=50 did not snap (snapped={snapped}, joints={s.Joints.Count})");
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }),

        ("sandbox p9: Edit-mode delete+replace and SetPropSize at MaxRopes keep all 32 ropes live without tombstone exhaustion", () =>
        {
            using var s = new SandboxSession();
            var prop = s.SpawnProp(SandboxPropShape.Box, (0f, 1.0f, 0f), (0.2f, 0.2f, 0.2f), frozen: true);
            var ropeIds = new List<string>(SandboxSession.MaxRopes);
            for (int r = 0; r < SandboxSession.MaxRopes; r++)
                ropeIds.Add(s.CreateJoint(SandboxJointKind.Rope, prop, -1, null, null, (0f, 1.0f, 0f), anchorB: (0f, 2.0f, 0f)));

            bool capThrew = false;
            try { s.CreateJoint(SandboxJointKind.Rope, prop, -1, null, null, (0f, 1.0f, 0f), anchorB: (0f, 2.0f, 0f)); }
            catch (InvalidOperationException) { capThrew = true; }
            Check(capThrew, "33rd live rope did not throw InvalidOperationException");

            // Delete 1 of 32 in Edit mode and add a replacement on the same step_count
            Check(s.RemoveJoint(ropeIds[0]), "RemoveJoint failed in Edit mode");
            string replacement = s.CreateJoint(SandboxJointKind.Rope, prop, -1, null, null, (0f, 1.0f, 0f), anchorB: (0f, 2.0f, 0f));
            Check(!string.IsNullOrEmpty(replacement) && s.Joints.Count == SandboxSession.MaxRopes,
                $"Edit-mode replacement failed (joints={s.Joints.Count})");

            // SetPropSize on prop attached to 32 ropes reattaches all 32 cleanly across repeated Edit resizes and in Pause
            for (int resize = 0; resize < 5; resize++)
            {
                float sz = 0.25f + 0.05f * resize;
                s.SetPropSize(prop, (sz, sz, sz));
                Check(s.Joints.Count == SandboxSession.MaxRopes && s.ExportScene().Joints.Count == SandboxSession.MaxRopes,
                    $"SetPropSize resize {resize} lost ropes (live={s.Joints.Count}, setup={s.ExportScene().Joints.Count})");
            }
            s.Play();
            s.Step();
            s.Pause();
            s.SetPropSize(prop, (0.4f, 0.4f, 0.4f));
            Check(s.Joints.Count == SandboxSession.MaxRopes && s.ExportScene().Joints.Count == SandboxSession.MaxRopes,
                $"SetPropSize in Pause lost ropes (live={s.Joints.Count}, setup={s.ExportScene().Joints.Count})");

            Span<BodyPoint> pts = stackalloc BodyPoint[SandboxSession.RopeParticles];
            foreach (var j in s.Joints)
                Check(s.TryGetRopePoints(j.Id, pts, out int ptCount) && ptCount == SandboxSession.RopeParticles,
                    $"TryGetRopePoints failed after SetPropSize for '{j.Id}'");
        }),

        ("sandbox p9: hanging Fella rope BreakForce=2000 survives tick-1 XPBD settle spike while BreakForce=500 snaps after grace window", () =>
        {
            // 1. BreakForce=2000 N survives initial settle and holds 70 kg Fella past tick 60 (Pelvis and Palm)
            foreach (string partName in new[] { "Pelvis", "Palm" })
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 1.5f, 0f), FellaBrainKind.Passive, restrained: false);
                int partIdx = partName == "Pelvis"
                    ? SeatedPuppet.Plan.PartIndex("Pelvis")
                    : SeatedPuppet.Plan.PartIndex(partName, Lodur.Side.Left);
                var p0 = PartPose(s, fella, partIdx).Pos;
                var anchorWorld = (p0.X, p0.Y + 1.0f, p0.Z);
                s.CreateJoint(
                    SandboxJointKind.Rope,
                    fella,
                    partIdx,
                    null,
                    null,
                    (p0.X, p0.Y, p0.Z),
                    anchorB: anchorWorld,
                    breakForce: 2000f);

                s.Play();
                int snappedAt2k = -1;
                var ev2k = new SandboxEvent[16];
                for (int t = 1; t <= 120; t++)
                {
                    s.Step();
                    int n = s.DrainEvents(ev2k);
                    for (int i = 0; i < n; i++)
                        if (ev2k[i].BrokenJointId is not null && snappedAt2k < 0) snappedAt2k = t;
                }
                var pEnd = PartPose(s, fella, partIdx).Pos;
                Check(s.Joints.Count == 1 && pEnd.Y > 1.0f,
                    $"BreakForce=2000 ({partName}) rope broke or dropped (snappedAt={snappedAt2k}, joints={s.Joints.Count}, y={pEnd.Y:F3})");
            }

            // 2. BreakForce=500 N holds during 4-tick settle window and snaps under sustained ~750-850 N load after grace
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 1.5f, 0f), FellaBrainKind.Passive, restrained: false);
                int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");
                var p0 = PartPose(s, fella, pelvis).Pos;
                var anchorWorld = (p0.X, p0.Y + 1.0f, p0.Z);
                string ropeId = s.CreateJoint(
                    SandboxJointKind.Rope,
                    fella,
                    pelvis,
                    null,
                    null,
                    (p0.X, p0.Y, p0.Z),
                    anchorB: anchorWorld,
                    breakForce: 500f);

                s.Play();
                int snappedAt = -1;
                var evBuf = new SandboxEvent[16];
                for (int t = 1; t <= 120 && snappedAt < 0; t++)
                {
                    s.Step();
                    int n = s.DrainEvents(evBuf);
                    for (int i = 0; i < n; i++)
                    {
                        if (evBuf[i].BrokenJointId == ropeId) snappedAt = t;
                    }
                }
                Check(snappedAt > 4 && s.Joints.Count == 0,
                    $"BreakForce=500 rope expected to snap after 4-tick settle window (snappedAt={snappedAt}, joints={s.Joints.Count})");
            }
        }),

        ("sandbox p10: Passive and Chamber overwhelmed cower holds hunched arm-shield pose even at Will==0 and recovers", () =>
        {
            foreach (var brain in new[] { FellaBrainKind.Passive, FellaBrainKind.Chamber })
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), brain, restrained: false);
                var emA = s.SpawnEmitter(Lodur.Channel.Audio, (0f, 1.6f, 0.5f), radius: 10f, intensity: 4.5);
                var emV = s.SpawnEmitter(Lodur.Channel.Visual, (0f, 1.6f, 0.5f), radius: 10f, intensity: 4.5);
                s.Play();

                for (int t = 0; t < 60; t++) s.Step();
                var baseSt = s.GetFellaState(fella)!.Value;
                float baseHeadY = baseSt.Head.Y;

                bool enteredCower = false;
                bool heldAtZeroWill = false;
                bool hunchedWhileStanding = false;
                float minHeadYWhileCower = float.MaxValue;
                float minHandToHeadWhileCower = float.MaxValue;
                for (int t = 0; t < 120 * 25; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    if (st.GoalId == ChamberBrain.CowerId)
                    {
                        enteredCower = true;
                        if (st.Will > 0.10 && st.Head.Y < baseHeadY - 0.03f) hunchedWhileStanding = true;
                        if (st.Will <= 0.05) heldAtZeroWill = true;
                        if (st.Head.Y < minHeadYWhileCower) minHeadYWhileCower = st.Head.Y;
                        float dL = MathF.Sqrt(MathF.Pow(st.HandL.X - st.Head.X, 2) + MathF.Pow(st.HandL.Y - st.Head.Y, 2) + MathF.Pow(st.HandL.Z - st.Head.Z, 2));
                        float dR = MathF.Sqrt(MathF.Pow(st.HandR.X - st.Head.X, 2) + MathF.Pow(st.HandR.Y - st.Head.Y, 2) + MathF.Pow(st.HandR.Z - st.Head.Z, 2));
                        float handDist = MathF.Max(dL, dR);
                        if (handDist < minHandToHeadWhileCower) minHandToHeadWhileCower = handDist;
                    }
                    if (enteredCower && heldAtZeroWill) break;
                }
                var cowerSt = s.GetFellaState(fella)!.Value;
                Console.WriteLine($"  p10 cower {brain}: entered={enteredCower}, hunchedStanding={hunchedWhileStanding}, heldZeroWill={heldAtZeroWill}, goal={cowerSt.GoalId}, arousal={cowerSt.Arousal:F3}, will={cowerSt.Will:F3}, baseHY={baseHeadY:F3}, cowerMinHY={minHeadYWhileCower:F3}, handToHead={minHandToHeadWhileCower:F3}");
                Check(enteredCower && cowerSt.GoalId == ChamberBrain.CowerId, $"{brain}: did not enter cower (goal={cowerSt.GoalId}, arousal={cowerSt.Arousal:F3})");
                Check(cowerSt.Arousal >= 0.75, $"{brain}: arousal expected >= 0.75 in cower, got {cowerSt.Arousal:F3}");
                Check(hunchedWhileStanding, $"{brain}: did not hunch forward while standing during cower");
                Check(heldAtZeroWill, $"{brain}: did not stay in cower once Will <= 0.05 (will={cowerSt.Will:F3}, goal={cowerSt.GoalId})");
                Check(minHeadYWhileCower < baseHeadY - 0.05f, $"{brain}: head did not tuck/drop during cower ({baseHeadY:F3} -> {minHeadYWhileCower:F3})");
                Check(minHandToHeadWhileCower < 0.35f, $"{brain}: hands did not shield head during cower (maxHandToHead={minHandToHeadWhileCower:F3})");

                // Silence emitters and allow Arousal & dwell to clear -> leaves cower
                s.SetEmitterIntensity(emA, 0.0);
                s.SetEmitterIntensity(emV, 0.0);
                bool leftCower = false;
                for (int t = 0; t < 120 * 25; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    if (st.Arousal < 0.75 && st.GoalId != ChamberBrain.CowerId)
                    {
                        leftCower = true;
                        break;
                    }
                }
                Check(leftCower, $"{brain}: did not recover out of cower after emitters silenced (goal={s.GetFellaState(fella)!.Value.GoalId}, arousal={s.GetFellaState(fella)!.Value.Arousal:F3})");
            }
        }),

        ("sandbox p10: upper-Torso neck column cuts re-attribute to Head and sever Neck while mid-Torso severs Spine", () =>
        {
            int torso = SeatedPuppet.Plan.PartIndex("Torso");
            int head = SeatedPuppet.Plan.PartIndex("Head");
            int neckJoint = SeatedPuppet.Plan.JointIndex("Neck");
            int spineJoint = SeatedPuppet.Plan.JointIndex("Spine");

            // 1. Upper-Torso neck column (Torso-local y=0.16 >= 0.13, |x|=0 <= 0.08) -> ResolveWoundPart returns Head, severs Neck (not Spine)
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                s.Play();
                var (tPos, tRot) = PartPose(s, fella, torso);
                tRot.Rotate(0f, 0.16f, 0.09f, out float wx, out float wy, out float wz);
                var neckPt = new BodyPoint(tPos.X + wx, tPos.Y + wy, tPos.Z + wz);
                Check(s.ResolveWoundPart(fella, torso, neckPt) == head,
                    $"ResolveWoundPart did not map upper-Torso neck column to Head");
                for (int c = 0; c < 6; c++)
                    Check(s.Wound(fella, torso, neckPt, new BodyPoint(0f, 0f, 1f), WoundTool.Knife), $"neck-column cut {c} refused");
                s.Step();
                uint mask = s.SeveredJointMask(fella);
                Check((mask & (1u << neckJoint)) != 0u, $"upper-Torso neck cuts did not sever Neck (mask=0x{mask:X})");
                Check((mask & (1u << spineJoint)) == 0u, $"upper-Torso neck cuts erroneously severed Spine (mask=0x{mask:X})");

                // Once Neck is severed, ResolveWoundPart returns Torso so Torso stump can still be cut normally
                Check(s.ResolveWoundPart(fella, torso, neckPt) == torso,
                    "ResolveWoundPart did not return Torso after Neck already severed");
            }

            // 2. Mid-Torso cut (Torso-local y=0) -> stays Torso and severs Spine
            using (var sMid = new SandboxSession())
            {
                var fella = sMid.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                sMid.Play();
                var (tPos, tRot) = PartPose(sMid, fella, torso);
                tRot.Rotate(0f, 0f, 0.09f, out float wx, out float wy, out float wz);
                var midPt = new BodyPoint(tPos.X + wx, tPos.Y + wy, tPos.Z + wz);
                Check(sMid.ResolveWoundPart(fella, torso, midPt) == torso,
                    "ResolveWoundPart erroneously re-attributed mid-Torso");
                for (int c = 0; c < 6; c++)
                    Check(sMid.Wound(fella, torso, midPt, new BodyPoint(0f, 0f, 1f), WoundTool.Knife), $"mid-Torso cut {c} refused");
                sMid.Step();
                uint mask = sMid.SeveredJointMask(fella);
                Check((mask & (1u << spineJoint)) != 0u, $"mid-Torso cuts did not sever Spine (mask=0x{mask:X})");
            }
        }),

        ("sandbox p10: 5x hard head slam (floor & steel block) and >=16 m/s smash kill with DeathCause.VitalTissue", () =>
        {
            int head = SeatedPuppet.Plan.PartIndex("Head");

            // 1. 5x hard floor slams (spaced past 0.35 s ImpactCooldownSeconds)
            using (var sFloor = new SandboxSession())
            {
                var fella = sFloor.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                var h0 = SeatedPuppet.Plan.Parts[head].Position;
                sFloor.BeginGrab(fella, head, new BodyPoint(h0.X, h0.Y, h0.Z), stiffness: 80f, maxForce: 20000f);
                sFloor.Play();
                for (int slam = 0; slam < 6; slam++)
                {
                    for (int t = 0; t < 45; t++)
                    {
                        sFloor.MoveGrab(new BodyPoint(0f, 2.2f, 0.3f));
                        sFloor.Step();
                    }
                    for (int t = 0; t < 25; t++)
                    {
                        sFloor.MoveGrab(new BodyPoint(0f, -0.4f, 0.3f));
                        sFloor.Step();
                    }
                    if (sFloor.GetFellaState(fella)!.Value.Dead) break;
                }
                sFloor.EndGrab();
                var st = sFloor.GetFellaState(fella)!.Value;
                Console.WriteLine($"  p10 5x floor slam: dead={st.Dead}, cause={st.DeathCause}");
                Check(st.Dead && st.DeathCause == Lodur.DeathCause.VitalTissue,
                    $"5x hard floor head slam did not kill with VitalTissue (dead={st.Dead}, cause={st.DeathCause})");
            }

            // 2. Repeated steel-block slams on Head (5 downward slams onto grounded Fella spaced past cooldown)
            using (var sSteel = new SandboxSession())
            {
                var fella = sSteel.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                float rot90 = MathF.PI / 2f;
                sSteel.SetEntityTransform(fella, (0f, 0.25f, 0f), (MathF.Sin(rot90 / 2f), 0f, 0f, MathF.Cos(rot90 / 2f)));
                var steel = sSteel.SpawnProp(SandboxPropShape.Box, (0f, 5.0f, 0f), (0.25f, 0.25f, 0.25f), density: 7800f, name: "Steel Block");
                float steelMass = sSteel.BodyMass(steel, -1);
                sSteel.Play();
                for (int t = 0; t < 40; t++) sSteel.Step(); // settle onto floor
                var impBuf = new SandboxImpactEvent[16];
                for (int hitIdx = 0; hitIdx < 5; hitIdx++)
                {
                    var curHead = PartPose(sSteel, fella, head).Pos;
                    sSteel.SetEntityTransform(steel, (curHead.X, curHead.Y + 0.45f, curHead.Z + 0.14f));
                    sSteel.Poke(steel, -1, new BodyPoint(curHead.X, curHead.Y + 0.45f, curHead.Z + 0.14f), new BodyPoint(0f, -13.0f * steelMass, 0f));
                    float maxSpd = 0f, maxImp = 0f;
                    for (int t = 0; t < 48; t++)
                    {
                        sSteel.Step();
                        int nImp = sSteel.DrainImpacts(impBuf);
                        for (int k = 0; k < nImp; k++)
                        {
                            if (impBuf[k].ApproachSpeed > maxSpd) maxSpd = impBuf[k].ApproachSpeed;
                            if (impBuf[k].Impulse > maxImp) maxImp = impBuf[k].Impulse;
                        }
                    }
                    Console.WriteLine($"    steel hit {hitIdx}: maxSpd={maxSpd:F2}, maxImp={maxImp:F1}, headY={curHead.Y:F2}, dead={sSteel.GetFellaState(fella)!.Value.Dead}");
                    if (sSteel.GetFellaState(fella)!.Value.Dead) break;
                }
                var st = sSteel.GetFellaState(fella)!.Value;
                Console.WriteLine($"  p10 steel block slam: dead={st.Dead}, cause={st.DeathCause}");
                Check(st.Dead && st.DeathCause == Lodur.DeathCause.VitalTissue,
                    $"repeated Steel Block head slam did not kill with VitalTissue (dead={st.Dead}, cause={st.DeathCause})");
            }

            // 3. Single >= 16 m/s smash kills immediately with VitalTissue
            using (var sFast = new SandboxSession())
            {
                var fella = sFast.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                var hp = PartPose(sFast, fella, head).Pos;
                var steel = sFast.SpawnProp(SandboxPropShape.Box, (hp.X, hp.Y, hp.Z + 0.50f), (0.25f, 0.25f, 0.25f), density: 7800f);
                float steelMass = sFast.BodyMass(steel, -1);
                sFast.Play();
                sFast.Poke(steel, -1, new BodyPoint(hp.X, hp.Y, hp.Z + 0.50f), new BodyPoint(0f, 0f, -20f * steelMass));
                for (int t = 0; t < 20; t++) sFast.Step();
                var st = sFast.GetFellaState(fella)!.Value;
                Console.WriteLine($"  p10 >=16 m/s smash: dead={st.Dead}, cause={st.DeathCause}");
                Check(st.Dead && st.DeathCause == Lodur.DeathCause.VitalTissue,
                    $"single >=16 m/s head smash did not kill with VitalTissue (dead={st.Dead}, cause={st.DeathCause})");
            }
        }),

        ("p11 balance: 15 N*s Palm.Left poke, 60 & 107 N*s Torso pokes, and brief hand-nudge release stay upright with 0 pain", () =>
        {
            int palmL = SeatedPuppet.Plan.PartIndex("Palm", Lodur.Side.Left);
            int torso = SeatedPuppet.Plan.PartIndex("Torso");

            static BodyPoint BiasImpulse(float x, float z, float mag)
            {
                float len = MathF.Sqrt(x * x + 0.12f * 0.12f + z * z);
                return new BodyPoint((x / len) * mag, (0.12f / len) * mag, (z / len) * mag);
            }

            static void AssertUprightZeroPain(string label, SandboxSession s, string fella, int settleTicks)
            {
                double maxPain = 0.0;
                for (int t = 0; t < settleTicks; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    if (st.Pain > maxPain) maxPain = st.Pain;
                }
                var endSt = s.GetFellaState(fella)!.Value;
                var (pTilt, tTilt, legLean) = MeasureTilts(s, fella);
                Console.WriteLine($"  p11 {label}: Pelvis.Y={endSt.Pelvis.Y:F2}, pTilt={pTilt:F2}, tTilt={tTilt:F2}, legLean={legLean:F2}, maxPain={maxPain:0.000}");
                Check(endSt.Pelvis.Y > 0.90f && pTilt < 10f && tTilt < 10f && legLean < 10f,
                    $"{label} did not stay upright (Pelvis.Y={endSt.Pelvis.Y:F2}, pTilt={pTilt:F2}, tTilt={tTilt:F2}, legLean={legLean:F2})");
                Check(maxPain == 0.0, $"{label} caused pain ({maxPain:0.000})");
            }

            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.Play();
                for (int t = 0; t < 120; t++) s.Step();
                s.Poke(fella, palmL, PartPose(s, fella, palmL).Pos, BiasImpulse(0f, 1f, 15f));
                AssertUprightZeroPain("Palm.Left poke 15 N*s", s, fella, 480);
            }

            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.Play();
                for (int t = 0; t < 120; t++) s.Step();
                s.Poke(fella, torso, PartPose(s, fella, torso).Pos, BiasImpulse(0f, 1f, 60f));
                AssertUprightZeroPain("Torso poke 60 N*s", s, fella, 600);
            }

            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.Play();
                for (int t = 0; t < 120; t++) s.Step();
                s.Poke(fella, torso, PartPose(s, fella, torso).Pos, BiasImpulse(0f, 1f, 107f));
                AssertUprightZeroPain("Torso poke 107 N*s", s, fella, 720);
            }

            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.Play();
                for (int t = 0; t < 120; t++) s.Step();
                var p0 = PartPose(s, fella, palmL).Pos;
                s.BeginGrab(fella, palmL, p0);
                double grabMaxPain = 0.0;
                for (int t = 0; t < 18; t++)
                {
                    float frac = (t + 1) / 18f;
                    s.MoveGrab(new BodyPoint(p0.X + 0.14f * frac, p0.Y + 0.04f * frac, p0.Z + 0.18f * frac));
                    s.Step();
                    double pain = s.GetFellaState(fella)!.Value.Pain;
                    if (pain > grabMaxPain) grabMaxPain = pain;
                }
                s.EndGrab();
                Check(grabMaxPain == 0.0, $"brief hand nudge caused pain during grab ({grabMaxPain:0.000})");
                AssertUprightZeroPain("brief hand-nudge release", s, fella, 480);
            }
        }),

        ("p11 standup: prone, supine, side-lying, and post-KO Y=4m tilted drop self-right smoothly without ballistic launch", () =>
        {
            static void AssertStandUp(string label, (float X, float Y, float Z, float W) rot, float startY)
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.SetEntityTransform(fella, (0f, startY, 0f), rot);
                s.Play();

                int pelvisPart = SeatedPuppet.Plan.PartIndex("Pelvis");
                int pLane = PartLane(s, fella, pelvisPart);
                double maxPain = 0.0;
                float maxPelvisY = 0f;
                float maxVy = 0f;
                int stoodTick = -1;
                for (int t = 0; t < 960; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    float vy = s.View.VelocityY[pLane];
                    if (st.Pelvis.Y > maxPelvisY) maxPelvisY = st.Pelvis.Y;
                    if (vy > maxVy) maxVy = vy;
                    if (st.Pain > maxPain) maxPain = st.Pain;
                    var (pTilt, _, _) = MeasureTilts(s, fella);
                    if (stoodTick < 0 && st.Pelvis.Y >= 0.90f && pTilt < 15f)
                        stoodTick = t;
                }
                var endSt = s.GetFellaState(fella)!.Value;
                var (endPTilt, endTTilt, _) = MeasureTilts(s, fella);
                Console.WriteLine($"  p11 {label}: stoodTick={stoodTick}, maxY={maxPelvisY:F3}, maxVy={maxVy:F3}, Pelvis.Y={endSt.Pelvis.Y:F2}, pTilt={endPTilt:F2}, tTilt={endTTilt:F2}, maxPain={maxPain:0.000}");
                Check(stoodTick >= 0, $"{label} did not stand up within 960 ticks (end Pelvis.Y={endSt.Pelvis.Y:F2}, pTilt={endPTilt:F2})");
                Check(maxPelvisY <= 1.18f, $"{label} launched ballistically during stand-up (maxPelvisY={maxPelvisY:F3} > 1.18)");
                Check(maxVy <= 2.0f, $"{label} exceeded stand-up vertical velocity cap (maxVy={maxVy:F3} > 2.0)");
                Check(endSt.Pelvis.Y >= 0.90f && endPTilt < 15f,
                    $"{label} did not stay upright after stand-up (Pelvis.Y={endSt.Pelvis.Y:F2}, pTilt={endPTilt:F2})");
                Check(maxPain == 0.0, $"{label} hurt Fella during stand-up/landing (maxPain={maxPain:0.000})");
            }

            float sin45 = MathF.Sin(MathF.PI / 4f);
            float cos45 = MathF.Cos(MathF.PI / 4f);
            var yawQ = Quat.FromAxisAngle(0f, 1f, 0f, 0.9f) * new Quat(sin45, 0f, 0f, cos45);
            AssertStandUp("prone (+90 deg X, Y=0.20)", (sin45, 0f, 0f, cos45), 0.20f);
            AssertStandUp("prone (+90 deg X, Y=0.25)", (sin45, 0f, 0f, cos45), 0.25f);
            AssertStandUp("prone+yaw (Y=0.25)", (yawQ.X, yawQ.Y, yawQ.Z, yawQ.W), 0.25f);
            AssertStandUp("supine (-90 deg X)", (-sin45, 0f, 0f, cos45), 0.20f);
            AssertStandUp("side-lying (+90 deg Z)", (0f, 0f, sin45, cos45), 0.20f);
            AssertStandUp("side-lying (-90 deg Z)", (0f, 0f, -sin45, cos45), 0.20f);

            // Post-KO Y=4m tilted drop
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 4.0f, 0f), FellaBrainKind.Passive, restrained: false);
                float rad = 45f * MathF.PI / 180f;
                s.SetEntityTransform(fella, (0f, 4.0f, 0f), (MathF.Sin(rad / 2f), 0f, 0f, MathF.Cos(rad / 2f)));
                s.Play();

                bool koSeen = false;
                bool riseStarted = false;
                double prevRisePain = 0.0;
                double risePainBump = 0.0;
                int stoodTick = -1;
                for (int t = 0; t < 3600; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    if (st.Consciousness <= 0.25)
                    {
                        koSeen = true;
                        Check(st.Pelvis.Y < 0.65f || t < 180, $"unconscious Fella stood up at t={t} (Pelvis.Y={st.Pelvis.Y:F2})");
                    }
                    else if (koSeen && st.GoalId != OfficeBrain.ThrashId)
                    {
                        if (!riseStarted)
                        {
                            riseStarted = true;
                            prevRisePain = st.Pain;
                        }
                        else
                        {
                            double delta = st.Pain - prevRisePain;
                            if (delta > risePainBump) risePainBump = delta;
                            prevRisePain = st.Pain;
                        }
                    }
                    if (koSeen && st.Consciousness > 0.50 && stoodTick < 0)
                    {
                        var (pTilt, _, _) = MeasureTilts(s, fella);
                        if (st.Pelvis.Y >= 0.90f && pTilt < 15f)
                            stoodTick = t;
                    }
                }
                var endSt = s.GetFellaState(fella)!.Value;
                var (endPTilt, _, _) = MeasureTilts(s, fella);
                Console.WriteLine($"  p11 post-KO Y=4m: koSeen={koSeen}, stoodTick={stoodTick}, Pelvis.Y={endSt.Pelvis.Y:F2}, pTilt={endPTilt:F2}, risePainBump={risePainBump:0.000}");
                Check(koSeen, "Y=4m tilted drop did not reach KO");
                Check(stoodTick >= 0 && endSt.Pelvis.Y >= 0.90f && endPTilt < 15f,
                    $"post-KO Fella did not stand up cleanly (stoodTick={stoodTick}, Pelvis.Y={endSt.Pelvis.Y:F2}, pTilt={endPTilt:F2})");
                Check(risePainBump < 0.001, $"post-KO stand-up caused pain during rise (risePainBump={risePainBump:F4})");
            }
        }),

        ("p11 standup: stay-down and immediate mid-getup abort invariants", () =>
        {
            float sin45 = MathF.Sin(MathF.PI / 4f);
            float cos45 = MathF.Cos(MathF.PI / 4f);
            int torso = SeatedPuppet.Plan.PartIndex("Torso");
            int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");
            int footL = SeatedPuppet.Plan.PartIndex("Foot", Lodur.Side.Left);
            int shinL = SeatedPuppet.Plan.PartIndex("Shin", Lodur.Side.Left);
            int lowerArmL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);

            // 1. Mid-getup Grab aborts immediately with zero hip-pin
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.SetEntityTransform(fella, (0f, 0.20f, 0f), (sin45, 0f, 0f, cos45));
                s.Play();
                // Wait past SettleWait (90 ticks) into RollTuck/PushUp
                for (int t = 0; t < 160; t++) s.Step();
                var tp = PartPose(s, fella, torso).Pos;
                s.BeginGrab(fella, torso, tp);
                for (int t = 0; t < 90; t++)
                {
                    s.MoveGrab(new BodyPoint(tp.X + 1.2f * MathF.Min(1f, t / 45f), 1.6f, tp.Z));
                    s.Step();
                }
                var st = s.GetFellaState(fella)!.Value;
                Check(st.Pelvis.X > 0.60f, $"mid-getup Grab hit hip-pin resistance (Pelvis.X={st.Pelvis.X:F2})");
            }

            // 2. LiveRestrained stays down
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                s.SetEntityTransform(fella, (0f, 0.20f, 0f), (sin45, 0f, 0f, cos45));
                s.Play();
                for (int t = 0; t < 720; t++) s.Step();
                var st = s.GetFellaState(fella)!.Value;
                Check(st.Pelvis.Y < 0.60f, $"restrained prone Fella stood up (Pelvis.Y={st.Pelvis.Y:F2})");
            }

            // 3. Dead stays down
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.SetEntityTransform(fella, (0f, 0.20f, 0f), (sin45, 0f, 0f, cos45));
                s.Play();
                var neckPos = PartPose(s, fella, SeatedPuppet.Plan.PartIndex("Head")).Pos;
                for (int k = 0; k < 20 && !s.GetFellaState(fella)!.Value.Dead; k++)
                {
                    s.Poke(fella, SeatedPuppet.Plan.PartIndex("Head"), neckPos, new BodyPoint(0f, -60f, 0f));
                    s.Step();
                }
                Check(s.GetFellaState(fella)!.Value.Dead, "failed to kill Fella for dead stay-down check");
                for (int t = 0; t < 720; t++) s.Step();
                Check(s.GetFellaState(fella)!.Value.Pelvis.Y < 0.60f, "dead Fella stood up");
            }

            // 4. Broken Will (<= 0.05) stays down
            using (var s = new SandboxSession())
            {
                s.LoadScene(SandboxPresets.PainBoxChamber());
                s.Play();
                for (int t = 0; t < 2400 && (t < 1800 || s.GetFellaState("fella-1")!.Value.Will > 0.05); t++) s.Step();
                Check(s.GetFellaState("fella-1")!.Value.Will <= 0.05, "Chamber did not break will <= 0.05");
                s.ReleaseFellaRestraints("fella-1");
                for (int t = 0; t < 720; t++) s.Step();
                Check(s.GetFellaState("fella-1")!.Value.Pelvis.Y < 0.60f, "broken-will Fella stood back up");
            }

            // 5. Ankle.Left sever stays down
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false, slowScale: 200.0);
                s.SetEntityTransform(fella, (0f, 0.20f, 0f), (sin45, 0f, 0f, cos45));
                s.Play();
                for (int t = 0; t < 30; t++) s.Step();
                var fp = PartPose(s, fella, footL).Pos;
                for (int k = 0; k < 5 && s.SeveredJointMask(fella) == 0u; k++)
                {
                    s.Wound(fella, footL, new BodyPoint(fp.X + 0.05f, fp.Y, fp.Z), new BodyPoint(1f, 0f, 0f), WoundTool.Knife);
                    s.Step();
                }
                Check(s.SeveredJointMask(fella) != 0u, "Ankle.Left did not sever");
                for (int t = 0; t < 720; t++) s.Step();
                Check(s.GetFellaState(fella)!.Value.Pelvis.Y < 0.60f, "Ankle-severed prone Fella stood up");
            }

            // 6. Weak leg MotorCeiling stays down
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false, slowScale: 1.0);
                s.SetEntityTransform(fella, (0f, 0.20f, 0f), (sin45, 0f, 0f, cos45));
                s.Play();
                for (int t = 0; t < 30; t++) s.Step();
                var spL = PartPose(s, fella, shinL).Pos;
                s.Wound(fella, shinL, new BodyPoint(spL.X, spL.Y + 0.055f, spL.Z), new BodyPoint(0f, 1f, 0f), new WoundTool(0.015, 24.0));
                for (int t = 0; t < 720; t++) s.Step();
                var st = s.GetFellaState(fella)!.Value;
                Check(st.Consciousness > 0.25 && st.Pelvis.Y < 0.60f,
                    $"weak-leg prone Fella stood up (Consc={st.Consciousness:F2}, Pelvis.Y={st.Pelvis.Y:F2})");
            }

            // 7. PainThrash goal mid-getup aborts get-up immediately
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false, slowScale: 1.0);
                s.SetEntityTransform(fella, (0f, 0.20f, 0f), (sin45, 0f, 0f, cos45));
                s.Play();
                for (int t = 0; t < 160; t++) s.Step();
                // Trigger thrash goal on Passive brain via deep arm cuts without killing/KO
                var armPos = PartPose(s, fella, lowerArmL).Pos;
                for (int k = 0; k < 4; k++)
                {
                    s.Wound(fella, lowerArmL, new BodyPoint(armPos.X, armPos.Y + 0.04f, armPos.Z), new BodyPoint(0f, 1f, 0f), new WoundTool(0.01, 10.0));
                }
                bool sawThrash = false;
                for (int t = 0; t < 240; t++)
                {
                    s.Step();
                    if (s.GetFellaState(fella)!.Value.GoalId == OfficeBrain.ThrashId) sawThrash = true;
                }
                var st = s.GetFellaState(fella)!.Value;
                Console.WriteLine($"  p11 mid-getup thrash: sawThrash={sawThrash}, goal={st.GoalId}, Pelvis.Y={st.Pelvis.Y:F2}");
                Check(sawThrash, "failed to enter thrash goal mid-getup");
                Check(st.Pelvis.Y < 0.65f, $"thrashing Fella stood up instead of aborting get-up (Pelvis.Y={st.Pelvis.Y:F2})");
            }

            // 8. Upward airborne launch mid-getup aborts get-up immediately
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.SetEntityTransform(fella, (0f, 0.20f, 0f), (sin45, 0f, 0f, cos45));
                s.Play();
                for (int t = 0; t < 170; t++) s.Step();
                int pLane = PartLane(s, fella, pelvis);
                s.Poke(fella, pelvis, PartPose(s, fella, pelvis).Pos, new BodyPoint(0f, 220f, 0f));
                s.Step();
                float vy0 = s.View.VelocityY[pLane];
                for (int t = 0; t < 12; t++) s.Step();
                float vy1 = s.View.VelocityY[pLane];
                Console.WriteLine($"  p11 mid-getup upward launch: vy0={vy0:F2} -> vy1={vy1:F2}, Pelvis.Y={s.GetFellaState(fella)!.Value.Pelvis.Y:F2}");
                Check(vy0 > 2.2f, $"upward launch test impulse too small (vy0={vy0:F2})");
                Check(vy1 < vy0 - 0.8f, $"airborne launch mid-getup did not fall under free gravity (vy0={vy0:F2}, vy1={vy1:F2})");
            }

            // 9. Static-world weld and frozen-prop pin stay down without looping RollTuck
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.SetEntityTransform(fella, (0f, 0.20f, 0f), (sin45, 0f, 0f, cos45));
                var tp = PartPose(s, fella, torso).Pos;
                s.CreateJoint(SandboxJointKind.Weld, fella, torso, null, null, (tp.X, tp.Y, tp.Z));
                s.Play();
                int pLane = PartLane(s, fella, pelvis);
                float maxPy = 0f, maxAbsVy = 0f;
                for (int t = 0; t < 720; t++)
                {
                    s.Step();
                    if (t > 60)
                    {
                        float py = s.View.PositionY[pLane];
                        float avy = MathF.Abs(s.View.VelocityY[pLane]);
                        if (py > maxPy) maxPy = py;
                        if (avy > maxAbsVy) maxAbsVy = avy;
                    }
                }
                Console.WriteLine($"  p11 welded-to-floor prone: maxPy={maxPy:F3}, max|Vy|={maxAbsVy:F3}");
                Check(maxPy < 0.35f && maxAbsVy < 0.40f,
                    $"welded-to-floor prone Fella surged/looped get-up (maxPy={maxPy:F3}, max|Vy|={maxAbsVy:F3})");
            }

            using (var s = new SandboxSession())
            {
                var box = s.SpawnProp(SandboxPropShape.Box, (0f, 0.25f, 1.0f), (0.25f, 0.25f, 0.25f), frozen: true);
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.SetEntityTransform(fella, (0f, 0.20f, 0f), (sin45, 0f, 0f, cos45));
                var tp = PartPose(s, fella, torso).Pos;
                s.CreateJoint(SandboxJointKind.Pin, fella, torso, box, -1, (tp.X, tp.Y, tp.Z));
                s.Play();
                int pLane = PartLane(s, fella, pelvis);
                float maxPy = 0f;
                for (int t = 0; t < 480; t++)
                {
                    s.Step();
                    if (t > 60 && s.View.PositionY[pLane] > maxPy) maxPy = s.View.PositionY[pLane];
                }
                Check(maxPy < 0.35f, $"pinned-to-frozen-prop prone Fella surged/stood up (maxPy={maxPy:F3})");
            }
        }),

        ("p11 balance: box-removal freefall drops cleanly without hysteresis air-force leak", () =>
        {
            using var s = new SandboxSession();
            var box = s.SpawnProp(SandboxPropShape.Box, (0f, 1.5f, 0f), (1f, 0.5f, 1f), frozen: true);
            var fella = s.SpawnFella((0f, 2.01f, 0f), FellaBrainKind.Passive, restrained: false);
            int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");
            int pLane = PartLane(s, fella, pelvis);
            s.Play();
            for (int t = 0; t < 120; t++) s.Step();
            s.RemoveEntity(box);
            for (int t = 0; t < 24; t++) s.Step();
            float vy = s.View.VelocityY[pLane];
            float expected = -9.81f * 24f / 120f;
            Console.WriteLine($"  p11 box-removal freefall t=24: vy={vy:F3} (expected={expected:F3})");
            Check(vy <= expected + 0.10f, $"standing hysteresis slowed box-removal freefall (vy={vy:F3}, expected={expected:F3})");
        }),

        ("p11 balance: upright Office Fella entering PainThrash guards when lucid and collapses when mindless", () =>
        {
            int armL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);

            // Lucid: enters PainThrash, feels own movement/self-hit pain, latches PainGuarding and stops thrashing.
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Office, restrained: false);
                s.Play();
                for (int t = 0; t < 120; t++) s.Step();
                var armPos = PartPose(s, fella, armL).Pos;
                for (int k = 0; k < 4; k++)
                {
                    s.Wound(fella, armL, new BodyPoint(armPos.X, armPos.Y + 0.04f, armPos.Z), new BodyPoint(0f, 1f, 0f), new WoundTool(0.01, 10.0));
                }
                bool sawPainThrash = false;
                bool sawGuard = false;
                for (int t = 0; t < 480; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    if (st.GoalId == OfficeBrain.PainThrashId) sawPainThrash = true;
                    if (st.PainGuarding) sawGuard = true;
                }
                var endSt = s.GetFellaState(fella)!.Value;
                Console.WriteLine($"  p11 standing PainThrash (lucid): sawPainThrash={sawPainThrash}, sawGuard={sawGuard}, endGoal={endSt.GoalId}, endY={endSt.Pelvis.Y:F3}");
                Check(sawPainThrash, "Office Fella did not enter PainThrash");
                Check(sawGuard && endSt.GoalId != OfficeBrain.PainThrashId, $"lucid Office Fella did not guard out of self-hurting PainThrash (sawGuard={sawGuard}, endGoal={endSt.GoalId})");
            }

            // Mindless (Will <= GuardMinWill via brain bruise): stays unguarded through movement pain and collapses instead of balancing upright.
            using (var s = new SandboxSession())
            {
                var fellasField = typeof(SandboxSession).GetField("_fellas", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var physPlan = Lodur.PhysiologyPlans.Humanoid();
                int bruiseIdx = physPlan.AfflictionIndex("Bruise");
                int headPart = SeatedPuppet.Plan.PartIndex("Head");
                int brainLayer = physPlan.Parts[physPlan.Resolve(SeatedPuppet.Plan)[headPart]].Tissues.ToList().FindIndex(t => t.Label == "Brain");

                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Office, restrained: false);
                s.Play();
                for (int t = 0; t < 120; t++) s.Step();
                var fellasObj = fellasField.GetValue(s)!;
                var args = new object?[] { fella, null };
                fellasObj.GetType().GetMethod("TryGetValue")!.Invoke(fellasObj, args);
                var phys = (Lodur.Physiology)args[1]!.GetType().GetField("Physiology")!.GetValue(args[1]!)!;
                phys.Afflict(bruiseIdx, headPart, brainLayer, 7.1); // Consciousness -> 0.29 <= GuardMinWill (0.30), above 0.25 KO

                var armPos = PartPose(s, fella, armL).Pos;
                for (int k = 0; k < 4; k++)
                {
                    s.Wound(fella, armL, new BodyPoint(armPos.X, armPos.Y + 0.04f, armPos.Z), new BodyPoint(0f, 1f, 0f), new WoundTool(0.01, 10.0));
                }
                bool sawPainThrash = false;
                bool sawGuard = false;
                float minPelvisY = float.MaxValue;
                for (int t = 0; t < 480; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    if (st.GoalId == OfficeBrain.PainThrashId) sawPainThrash = true;
                    if (st.PainGuarding) sawGuard = true;
                    if (st.Pelvis.Y < minPelvisY) minPelvisY = st.Pelvis.Y;
                }
                Console.WriteLine($"  p11 standing PainThrash (mindless): sawPainThrash={sawPainThrash}, sawGuard={sawGuard}, minPelvisY={minPelvisY:F3}");
                Check(sawPainThrash, "mindless Office Fella did not enter PainThrash");
                Check(!sawGuard, "mindless Office Fella unexpectedly latched PainGuarding");
                Check(minPelvisY < 0.50f, $"mindless standing PainThrash Fella stayed upright instead of collapsing (minPelvisY={minPelvisY:F3})");
            }
        }),

        ("p11 balance: 1000 stand + bump + knockdown + standup ticks allocate 0 bytes", () =>
        {
            using var s = new SandboxSession();
            int torso = SeatedPuppet.Plan.PartIndex("Torso");
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
            s.Play();
            for (int t = 0; t < 180; t++) s.Step();
            // Warm up standing bump + knockdown + standup (and BodyTouch stimulus buffer) once before measuring
            s.Poke(fella, torso, PartPose(s, fella, torso).Pos, new BodyPoint(0f, 0f, 60f));
            for (int t = 0; t < 120; t++) s.Step();
            s.Poke(fella, torso, PartPose(s, fella, torso).Pos, new BodyPoint(0f, 0f, 400f));
            for (int t = 0; t < 960; t++) s.Step();

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int t = 0; t < 1000; t++)
            {
                if (t == 60)
                {
                    s.Poke(fella, torso, PartPose(s, fella, torso).Pos, new BodyPoint(0f, 0f, 60f));
                }
                else if (t == 200)
                {
                    s.Poke(fella, torso, PartPose(s, fella, torso).Pos, new BodyPoint(0f, 0f, 260f));
                }
                s.Step();
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine($"  p11 stand+bump+knockdown+standup 1000 ticks allocated: {allocated} bytes");
            Check(allocated == 0, $"p11 stand+bump+knockdown+standup allocated {allocated} bytes over 1000 ticks");
        }),

        ("p14 standup: dragged Torso->back/side, LowerArm.L drag, and Foot.L lift-drop stand cleanly without looping", () =>
        {
            int torso = SeatedPuppet.Plan.PartIndex("Torso");
            int lowerArmL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
            int footL = SeatedPuppet.Plan.PartIndex("Foot", Lodur.Side.Left);
            int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");

            static void VerifyRecoveryAfterRelease(string label, SandboxSession s, string fella, int pelvisPart)
            {
                int pLane = PartLane(s, fella, pelvisPart);
                int stoodTick = -1;
                int awakeTick = -1;
                float maxY = 0f, maxVy = 0f;
                float minYAfterStood = float.MaxValue;
                var relSt = s.GetFellaState(fella)!.Value;
                Console.WriteLine($"  p14 {label} at release: Y={relSt.Pelvis.Y:F2}, consc={relSt.Consciousness:F2}, will={relSt.Will:F2}, pain={relSt.Pain:F3}, goal={relSt.GoalId}");
                for (int t = 0; t < 1800; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    if (awakeTick < 0 && st.Consciousness > 0.30 && st.GoalId != OfficeBrain.ThrashId && st.GoalId != OfficeBrain.PainThrashId)
                        awakeTick = t;
                    float vy = s.View.VelocityY[pLane];
                    if (st.Pelvis.Y > maxY) maxY = st.Pelvis.Y;
                    if (vy > maxVy) maxVy = vy;
                    var (pTilt, _, _) = MeasureTilts(s, fella);
                    if (stoodTick < 0 && st.Pelvis.Y >= 0.90f && pTilt < 25f)
                        stoodTick = t;
                    else if (stoodTick >= 0 && st.Pelvis.Y < minYAfterStood)
                        minYAfterStood = st.Pelvis.Y;
                    if (stoodTick >= 0 && t >= stoodTick + 600)
                        break;
                }
                var endSt = s.GetFellaState(fella)!.Value;
                var (endPTilt, endTTilt, _) = MeasureTilts(s, fella);
                int awakeRise = stoodTick >= 0 && awakeTick >= 0 ? stoodTick - awakeTick : -1;
                Console.WriteLine($"  p14 {label}: stoodTick={stoodTick} (awakeRise={awakeRise}), maxY={maxY:F3}, maxVy={maxVy:F3}, minAfter={minYAfterStood:F3}, endY={endSt.Pelvis.Y:F2}, pTilt={endPTilt:F2}, tTilt={endTTilt:F2}, pain={endSt.Pain:F3}, goal={endSt.GoalId}");
                Check(stoodTick >= 0 && awakeRise >= 0 && awakeRise < 630, $"{label} did not stand before PushUp timeout window (stoodTick={stoodTick}, awakeRise={awakeRise}, endY={endSt.Pelvis.Y:F2}, pTilt={endPTilt:F2}, goal={endSt.GoalId})");
                Check(maxY <= 1.18f && maxVy <= 2.0f, $"{label} launched ballistically (maxY={maxY:F3}, maxVy={maxVy:F3})");
                Check(minYAfterStood >= 0.85f, $"{label} dropped after standing (minYAfterStood={minYAfterStood:F3})");
                Check(endSt.Pelvis.Y >= 0.90f && endPTilt < 15f, $"{label} did not stay upright (endY={endSt.Pelvis.Y:F2}, pTilt={endPTilt:F2})");
            }

            // 1. Torso grab -> drag onto back (-Z) and onto side (+X), release
            foreach (var (label, dx, dz, dragTicks) in new[] { ("Torso->back", 0f, -0.9f, 90), ("Torso->side", 0.7f, -0.25f, 150) })
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.Play();
                for (int t = 0; t < 120; t++) s.Step();
                var tp = PartPose(s, fella, torso).Pos;
                s.BeginGrab(fella, torso, tp);
                for (int t = 0; t < dragTicks; t++)
                {
                    float u = MathF.Min(1f, (t + 1) / (float)(dragTicks - 30));
                    s.MoveGrab(new BodyPoint(tp.X + dx * u, tp.Y * (1f - u) + 0.24f * u, tp.Z + dz * u));
                    s.Step();
                }
                s.EndGrab();
                Check(s.GetFellaState(fella)!.Value.Pelvis.Y < 0.72f, $"{label} did not reach floor before release");
                VerifyRecoveryAfterRelease(label, s, fella, pelvis);
            }

            // 2. LowerArm.L drag and Foot.L lift-drop across Passive, Chamber, and Office
            foreach (var brain in new[] { FellaBrainKind.Passive, FellaBrainKind.Chamber, FellaBrainKind.Office })
            {
                // LowerArm.L drag down & sideways gently (avoiding >0.35 grab-pain thrash)
                using (var s = new SandboxSession())
                {
                    var fella = s.SpawnFella((0f, 0f, 0f), brain, restrained: false);
                    s.Play();
                    for (int t = 0; t < 120; t++) s.Step();
                    var ap = PartPose(s, fella, lowerArmL).Pos;
                    s.BeginGrab(fella, lowerArmL, ap);
                    for (int t = 0; t < 180; t++)
                    {
                        float u = MathF.Min(1f, (t + 1) / 140f);
                        s.MoveGrab(new BodyPoint(ap.X + 0.65f * u, ap.Y * (1f - u) + 0.16f * u, ap.Z - 0.45f * u));
                        s.Step();
                    }
                    s.EndGrab();
                    VerifyRecoveryAfterRelease($"{brain} LowerArm.L drag", s, fella, pelvis);
                }

                // Foot.L lift & drop across Passive, Chamber, and Office
                {
                    using var s = new SandboxSession();
                    var fella = s.SpawnFella((0f, 0f, 0f), brain, restrained: false);
                    s.Play();
                    for (int t = 0; t < 120; t++) s.Step();
                    var fp = PartPose(s, fella, footL).Pos;
                    s.BeginGrab(fella, footL, fp);
                    for (int t = 0; t < 90; t++)
                    {
                        float u = MathF.Min(1f, (t + 1) / 60f);
                        s.MoveGrab(new BodyPoint(fp.X, fp.Y + 0.95f * u, fp.Z + 0.55f * u));
                        s.Step();
                    }
                    s.EndGrab();
                    for (int t = 0; t < 60; t++) s.Step();
                    VerifyRecoveryAfterRelease($"{brain} Foot.L lift-drop", s, fella, pelvis);
                }
            }
        }),

        ("p14 standup: Poke 120/200 Ns, weakened consc/will (~0.60) supine, cowering will>0.05, and non-timeout PushUp handoff", () =>
        {
            int torso = SeatedPuppet.Plan.PartIndex("Torso");
            int head = SeatedPuppet.Plan.PartIndex("Head");
            int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");
            float sin45 = MathF.Sin(MathF.PI / 4f);
            float cos45 = MathF.Cos(MathF.PI / 4f);

            // 1. Poke Torso 120 and 200 N*s recover in < 5 s (600 ticks) after knockdown without looping
            foreach (var (imp, dirX, dirZ, mustKnockDown) in new[] { (120f, 1f, 0f, false), (200f, 0f, 1f, true) })
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.Play();
                for (int t = 0; t < 120; t++) s.Step();
                s.Poke(fella, torso, PartPose(s, fella, torso).Pos, new BodyPoint(dirX * imp, 0f, dirZ * imp));
                bool fellDown = false;
                int fellTick = -1;
                int stoodTick = -1;
                float maxY = 0f, maxVy = 0f;
                int pLane = PartLane(s, fella, pelvis);
                for (int t = 0; t < 960; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    float vy = s.View.VelocityY[pLane];
                    if (st.Pelvis.Y > maxY) maxY = st.Pelvis.Y;
                    if (vy > maxVy) maxVy = vy;
                    if (!fellDown && st.Pelvis.Y < 0.70f)
                    {
                        fellDown = true;
                        fellTick = t;
                    }
                    else if (fellDown && stoodTick < 0)
                    {
                        var (pTilt, _, _) = MeasureTilts(s, fella);
                        if (st.Pelvis.Y >= 0.90f && pTilt < 15f)
                            stoodTick = t;
                    }
                }
                var endSt = s.GetFellaState(fella)!.Value;
                var (endPTilt, _, _) = MeasureTilts(s, fella);
                int riseTicks = fellDown ? stoodTick - fellTick : 0;
                Console.WriteLine($"  p14 Torso poke {imp:0} Ns: fellDown={fellDown}, fellTick={fellTick}, stoodTick={stoodTick}, riseTicks={riseTicks}, maxY={maxY:F3}, maxVy={maxVy:F3}, endY={endSt.Pelvis.Y:F2}, pTilt={endPTilt:F2}");
                if (mustKnockDown)
                    Check(fellDown, $"Torso poke {imp} Ns did not knock Fella down");
                if (fellDown)
                    Check(stoodTick >= 0 && riseTicks < 600, $"Torso poke {imp} Ns did not rise in < 5 s (riseTicks={riseTicks})");
                Check(maxY <= 1.18f && maxVy <= 2.0f, $"Torso poke {imp} Ns launched ballistically (maxY={maxY:F3}, maxVy={maxVy:F3})");
                Check(endSt.Pelvis.Y >= 0.90f && endPTilt < 15f, $"Torso poke {imp} Ns did not stay upright");
            }

            // 2. Weakened Consciousness & Will (~0.60) supine rise
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 4.0f, 0f), FellaBrainKind.Chamber, restrained: false);
                float rad = 45f * MathF.PI / 180f;
                s.SetEntityTransform(fella, (0f, 4.0f, 0f), (-MathF.Sin(rad / 2f), 0f, 0f, MathF.Cos(rad / 2f)));
                var emA = s.SpawnEmitter(Lodur.Channel.Audio, (0f, 0.5f, 0.5f), radius: 10f, intensity: 4.5);
                var emV = s.SpawnEmitter(Lodur.Channel.Visual, (0f, 0.5f, 0.5f), radius: 10f, intensity: 4.5);
                s.Play();
                bool koSeen = false;
                bool pinnedOnFloor = false;
                for (int t = 0; t < 1800; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    if (st.Will <= 0.65)
                    {
                        s.SetEmitterIntensity(emA, 0.0);
                        s.SetEmitterIntensity(emV, 0.0);
                    }
                    if (st.Consciousness <= 0.25) koSeen = true;
                    if (koSeen && !pinnedOnFloor && st.Pelvis.Y < 0.35f)
                    {
                        pinnedOnFloor = true;
                        s.BeginGrab(fella, torso, PartPose(s, fella, torso).Pos);
                    }
                    if (pinnedOnFloor && st.Consciousness >= 0.56 && st.GoalId != ChamberBrain.CowerId)
                        break;
                }
                if (pinnedOnFloor) s.EndGrab();
                s.RemoveEntity(emA);
                s.RemoveEntity(emV);
                var weakSt = s.GetFellaState(fella)!.Value;
                int stoodTick = -1;
                float minAfter = float.MaxValue;
                for (int t = 0; t < 960; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    var (pTilt, _, _) = MeasureTilts(s, fella);
                    if (stoodTick < 0 && st.Pelvis.Y >= 0.90f && pTilt < 25f)
                        stoodTick = t;
                    else if (stoodTick >= 0 && st.Pelvis.Y < minAfter)
                        minAfter = st.Pelvis.Y;
                }
                var endSt = s.GetFellaState(fella)!.Value;
                var (endPTilt, _, _) = MeasureTilts(s, fella);
                Console.WriteLine($"  p14 weakened supine: koSeen={koSeen}, startY={weakSt.Pelvis.Y:F2}, startConsc={weakSt.Consciousness:F2}, startWill={weakSt.Will:F2}, goal={weakSt.GoalId}, stoodTick={stoodTick}, minAfter={minAfter:F3}, endY={endSt.Pelvis.Y:F2}, pTilt={endPTilt:F2}");
                Check(koSeen && weakSt.Pelvis.Y < 0.45f && weakSt.Consciousness >= 0.50 && weakSt.Consciousness <= 0.70 && weakSt.Will <= 0.75 && weakSt.Will >= 0.40,
                    $"test did not hit weakened ~0.60 supine window (koSeen={koSeen}, startY={weakSt.Pelvis.Y:F2}, Consc={weakSt.Consciousness:F2}, Will={weakSt.Will:F2})");
                Check(stoodTick >= 0 && stoodTick < 630, $"weakened supine Fella did not stand cleanly (stoodTick={stoodTick}, endY={endSt.Pelvis.Y:F2}, pTilt={endPTilt:F2})");
                Check(minAfter >= 0.85f && endSt.Pelvis.Y >= 0.90f && endPTilt < 15f, $"weakened supine Fella dropped or stayed tilted (minAfter={minAfter:F3}, endY={endSt.Pelvis.Y:F2}, pTilt={endPTilt:F2})");
            }

            // 3. Cowering stand-up while Will > 0.05
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                var emA = s.SpawnEmitter(Lodur.Channel.Audio, (0f, 1.6f, 0.5f), radius: 10f, intensity: 4.5);
                var emV = s.SpawnEmitter(Lodur.Channel.Visual, (0f, 1.6f, 0.5f), radius: 10f, intensity: 4.5);
                s.Play();
                for (int t = 0; t < 240 && s.GetFellaState(fella)!.Value.GoalId != ChamberBrain.CowerId; t++) s.Step();
                // Lower emitters so Arousal stays >= 0.75 in Cower while Will > 0.05, then drag onto back
                s.SetEmitterIntensity(emA, 1.6);
                s.SetEmitterIntensity(emV, 1.6);
                var tpCower = PartPose(s, fella, torso).Pos;
                s.BeginGrab(fella, torso, tpCower);
                for (int t = 0; t < 90; t++)
                {
                    float u = MathF.Min(1f, (t + 1) / 60f);
                    s.MoveGrab(new BodyPoint(tpCower.X, tpCower.Y * (1f - u) + 0.20f * u, tpCower.Z - 0.9f * u));
                    s.Step();
                }
                s.EndGrab();
                int stoodTick = -1;
                for (int t = 0; t < 720; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    var (pTilt, _, _) = MeasureTilts(s, fella);
                    if (stoodTick < 0 && st.Pelvis.Y >= 0.90f && pTilt < 25f)
                        stoodTick = t;
                }
                var endSt = s.GetFellaState(fella)!.Value;
                var (endPTilt, _, _) = MeasureTilts(s, fella);
                Console.WriteLine($"  p14 cowering supine: goal={endSt.GoalId}, will={endSt.Will:F2}, arousal={endSt.Arousal:F2}, stoodTick={stoodTick}, endY={endSt.Pelvis.Y:F2}, pTilt={endPTilt:F2}");
                Check(endSt.GoalId == ChamberBrain.CowerId && endSt.Will > 0.05, $"expected cowering with Will>0.05 (goal={endSt.GoalId}, will={endSt.Will:F2})");
                Check(stoodTick >= 0 && endSt.Pelvis.Y >= 0.90f && endPTilt < 25f, $"cowering Fella did not stand up (stoodTick={stoodTick}, endY={endSt.Pelvis.Y:F2}, pTilt={endPTilt:F2})");
            }

            // 4. Supine PushUp finishes cleanly via handoff well before MaxPushUpTicks (480) without dropping
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.SetEntityTransform(fella, (0f, 0.20f, 0f), (-sin45, 0f, 0f, cos45));
                s.Play();
                int stoodTick = -1;
                float minAfter = float.MaxValue;
                for (int t = 0; t < 720; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    var (pTilt, _, _) = MeasureTilts(s, fella);
                    if (stoodTick < 0 && st.Pelvis.Y >= 0.90f && pTilt < 25f)
                        stoodTick = t;
                    else if (stoodTick >= 0 && st.Pelvis.Y < minAfter)
                        minAfter = st.Pelvis.Y;
                }
                Console.WriteLine($"  p14 supine handoff: stoodTick={stoodTick}, minAfter={minAfter:F3}");
                Check(stoodTick >= 0 && stoodTick < 400, $"supine PushUp took too long or timed out (stoodTick={stoodTick})");
                Check(minAfter >= 0.85f, $"supine PushUp dropped after handoff (minAfter={minAfter:F3})");
            }
        }),

        ("p14 standup: held weakened/weak-leg states hold standing without collapse loops and near-unconscious/broken-will states stay down cleanly", () =>
        {
            var fellasField = typeof(SandboxSession).GetField("_fellas", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var setAttention = typeof(Lodur.Actor).GetMethod("SetAttention", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var physPlan = Lodur.PhysiologyPlans.Humanoid();
            int bruiseIdx = physPlan.AfflictionIndex("Bruise");
            int headPart = SeatedPuppet.Plan.PartIndex("Head");
            int brainLayer = physPlan.Parts[physPlan.Resolve(SeatedPuppet.Plan)[headPart]].Tissues.ToList().FindIndex(t => t.Label == "Brain");
            int shinL = SeatedPuppet.Plan.PartIndex("Shin", Lodur.Side.Left);
            int shinR = SeatedPuppet.Plan.PartIndex("Shin", Lodur.Side.Right);
            int shinMuscleLayer = physPlan.Parts[physPlan.Resolve(SeatedPuppet.Plan)[shinL]].Tissues.ToList().FindIndex(t => t.Label == "Muscle");
            int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");
            float sin45 = MathF.Sin(MathF.PI / 4f);
            float cos45 = MathF.Cos(MathF.PI / 4f);

            void RunHeldSupine(
                string label, double targetConsc, double targetWill, double targetLeg, bool bothLegs, bool expectStand, int ticks = 1500)
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.SetEntityTransform(fella, (0f, 0.20f, 0f), (-sin45, 0f, 0f, cos45));
                s.Play();

                var fellasObj = fellasField.GetValue(s)!;
                var args = new object?[] { fella, null };
                fellasObj.GetType().GetMethod("TryGetValue")!.Invoke(fellasObj, args);
                var fellaObj = args[1]!;
                var phys = (Lodur.Physiology)fellaObj.GetType().GetField("Physiology")!.GetValue(fellaObj)!;
                var actor = (Lodur.Actor)fellaObj.GetType().GetField("Actor")!.GetValue(fellaObj)!;

                if (targetConsc < 1.0) phys.Afflict(bruiseIdx, headPart, brainLayer, 10.0 * (1.0 - targetConsc));
                if (targetLeg < 1.0)
                {
                    phys.Afflict(bruiseIdx, shinL, shinMuscleLayer, 25.0 * (1.0 - targetLeg));
                    if (bothLegs) phys.Afflict(bruiseIdx, shinR, shinMuscleLayer, 25.0 * (1.0 - targetLeg));
                }
                setAttention.Invoke(actor, new object[] { targetWill });
                s.InjectPainkiller(fella);

                int pLane = PartLane(s, fella, pelvis);
                float maxY = 0f, maxAbsVy = 0f, minAfterStood = float.MaxValue;
                double maxPain = 0.0;
                int upCount = 0, fallCount = 0;
                bool isUp = false;
                for (int t = 0; t < ticks; t++)
                {
                    if (t % 60 == 0) s.InjectPainkiller(fella);
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    var (pTilt, _, _) = MeasureTilts(s, fella);
                    float avy = MathF.Abs(s.View.VelocityY[pLane]);
                    if (st.Pelvis.Y > maxY) maxY = st.Pelvis.Y;
                    if (t >= 10 && avy > maxAbsVy) maxAbsVy = avy;
                    if (st.Pain > maxPain) maxPain = st.Pain;
                    if (!isUp && st.Pelvis.Y >= 0.90f && pTilt < 25f)
                    {
                        isUp = true;
                        upCount++;
                    }
                    else if (isUp && st.Pelvis.Y < 0.65f)
                    {
                        isUp = false;
                        fallCount++;
                    }
                    if (upCount > 0 && st.Pelvis.Y < minAfterStood) minAfterStood = st.Pelvis.Y;
                }

                var endSt = s.GetFellaState(fella)!.Value;
                var (endTilt, _, _) = MeasureTilts(s, fella);
                Console.WriteLine($"  p14 held {label}: consc={endSt.Consciousness:F2}, will={endSt.Will:F2}, up={upCount}, fall={fallCount}, maxY={maxY:F3}, minAfter={(upCount > 0 ? minAfterStood : 0f):F3}, endY={endSt.Pelvis.Y:F2}, tilt={endTilt:F1}, max|Vy|={maxAbsVy:F3}, pain={maxPain:F4}");

                Check(fallCount == 0, $"{label}: stand-collapse loop detected (up={upCount}, fall={fallCount}, endY={endSt.Pelvis.Y:F2})");
                Check(maxAbsVy <= 2.0f, $"{label}: velocity exceeded non-ballistic cap (max|Vy|={maxAbsVy:F3})");
                Check(maxPain <= 0.001, $"{label}: self-inflicted landing pain occurred (pain={maxPain:F4})");

                if (expectStand)
                {
                    Check(upCount == 1 && minAfterStood >= 0.85f && endSt.Pelvis.Y >= 0.90f && endTilt < 15f,
                        $"{label}: expected stable stand over 1500 ticks (up={upCount}, minAfter={minAfterStood:F3}, endY={endSt.Pelvis.Y:F2}, tilt={endTilt:F1})");
                }
                else
                {
                    Check(upCount == 0 && maxY < 0.60f && endSt.Pelvis.Y < 0.60f,
                        $"{label}: expected clean stay-down without hoisting (up={upCount}, maxY={maxY:F3}, endY={endSt.Pelvis.Y:F2})");
                }
            }

            // 1. Held consc=0.56, will=0.56 (no recovery) and boundary band 0.548..0.555 (rawScale 0.300..0.308): stand cleanly with zero collapse loops
            RunHeldSupine("consc=0.56,will=0.56", 0.56, 0.56, 1.00, false, expectStand: true);
            foreach (double tc in new[] { 0.548, 0.550, 0.552, 0.555 })
                RunHeldSupine($"consc={tc:F3},will={tc:F3}", tc, tc, 1.00, false, expectStand: true, ticks: 2400);

            // 2. Held rawLegFactor=0.50 (single-leg and bilateral): stands cleanly with zero stand-collapse loop
            RunHeldSupine("rawLegFactor=0.50 (single)", 1.00, 1.00, 0.50, false, expectStand: true);
            RunHeldSupine("rawLegFactor=0.50 (both)", 1.00, 1.00, 0.50, true, expectStand: true);

            // 3. Held near-unconscious / low-will boundary states stay down cleanly with zero hoist-and-drop
            RunHeldSupine("consc=0.35", 0.35, 0.35, 1.00, false, expectStand: false);
            RunHeldSupine("will=0.15", 1.00, 0.15, 1.00, false, expectStand: false);
            RunHeldSupine("will=0.06", 1.00, 0.06, 1.00, false, expectStand: false);
            RunHeldSupine("will=0.20", 1.00, 0.20, 1.00, false, expectStand: false);

            // 4. Blocked RollTuck timeout exits smoothly via Untuck without 1-tick knee-snap uncoil
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.SetEntityTransform(fella, (0f, 0.20f, 0f), (-sin45, 0f, 0f, cos45));
                s.SpawnProp(SandboxPropShape.Box, (0f, 0.33f, -0.35f), (0.8f, 0.10f, 0.8f), frozen: true);
                s.Play();
                int pLane = PartLane(s, fella, pelvis);
                float maxAbsVy = 0f;
                double maxPain = 0.0;
                int untuckTicks = 0;
                var fellasObj = fellasField.GetValue(s)!;
                var args = new object?[] { fella, null };
                fellasObj.GetType().GetMethod("TryGetValue")!.Invoke(fellasObj, args);
                var bal = (FellaBalanceState)args[1]!.GetType().GetField("Balance")!.GetValue(args[1]!)!;
                for (int t = 0; t < 720; t++)
                {
                    s.Step();
                    if (bal.Mode == BalanceMode.Untuck) untuckTicks++;
                    var st = s.GetFellaState(fella)!.Value;
                    float avy = MathF.Abs(s.View.VelocityY[pLane]);
                    if (t >= 30 && avy > maxAbsVy) maxAbsVy = avy;
                    if (st.Pain > maxPain) maxPain = st.Pain;
                }
                Console.WriteLine($"  p14 blocked RollTuck timeout: untuckTicks={untuckTicks}, max|Vy|={maxAbsVy:F3}, pain={maxPain:F4}");
                Check(untuckTicks > 0, "blocked RollTuck test did not enter Untuck on timeout");
                Check(maxAbsVy <= 2.0f && maxPain <= 0.001, $"blocked RollTuck timeout spiked or caused pain (max|Vy|={maxAbsVy:F3}, pain={maxPain:F4})");
            }
        }),

        ("p14 standup: mid-PushUp rawScale drop, mid-RollTuck Ankle.Left severance, and authority boundary sweep", () =>
        {
            var fellasField = typeof(SandboxSession).GetField("_fellas", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var setAttention = typeof(Lodur.Actor).GetMethod("SetAttention", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            int shinL = SeatedPuppet.Plan.PartIndex("Shin", Lodur.Side.Left);
            int footL = SeatedPuppet.Plan.PartIndex("Foot", Lodur.Side.Left);
            int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");
            float sin45 = MathF.Sin(MathF.PI / 4f);
            float cos45 = MathF.Cos(MathF.PI / 4f);

            // 1. Mid-PushUp natural WoundTool(0.015, 6.0) on Shin.Left (will=0.35, Y >= 0.78) routes through Untuck without uncoil spike
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.SetEntityTransform(fella, (0f, 0.20f, 0f), (-sin45, 0f, 0f, cos45));
                s.Play();
                var fellasObj = fellasField.GetValue(s)!;
                var args = new object?[] { fella, null };
                fellasObj.GetType().GetMethod("TryGetValue")!.Invoke(fellasObj, args);
                var fellaObj = args[1]!;
                var actor = (Lodur.Actor)fellaObj.GetType().GetField("Actor")!.GetValue(fellaObj)!;
                var bal = (FellaBalanceState)fellaObj.GetType().GetField("Balance")!.GetValue(fellaObj)!;
                setAttention.Invoke(actor, new object[] { 0.35 });

                int pLane = PartLane(s, fella, pelvis);
                bool wounded = false;
                int untuckTicks = 0;
                float maxVy = float.MinValue, minVy = float.MaxValue;
                for (int t = 0; t < 720; t++)
                {
                    if (!wounded) setAttention.Invoke(actor, new object[] { 0.35 });
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    if (!wounded && bal.Mode == BalanceMode.PushUp && st.Pelvis.Y >= 0.78f)
                    {
                        var sp = PartPose(s, fella, shinL).Pos;
                        bool hit = s.Wound(fella, shinL, new BodyPoint(sp.X, sp.Y + 0.055f, sp.Z), new BodyPoint(0f, 1f, 0f), new WoundTool(0.015, 6.0));
                        Check(hit, "mid-PushUp Shin.Left wound was refused");
                        wounded = true;
                    }
                    if (wounded)
                    {
                        if (bal.Mode == BalanceMode.Untuck) untuckTicks++;
                        float vy = s.View.VelocityY[pLane];
                        if (vy > maxVy) maxVy = vy;
                        if (vy < minVy) minVy = vy;
                    }
                }
                var endSt = s.GetFellaState(fella)!.Value;
                Console.WriteLine($"  p14 mid-PushUp Shin.L wound: wounded={wounded}, untuckTicks={untuckTicks}, maxVy={maxVy:F3}, minVy={minVy:F3}, endY={endSt.Pelvis.Y:F3}");
                Check(wounded && untuckTicks > 0, $"mid-PushUp Shin.L wound did not route through Untuck (wounded={wounded}, untuckTicks={untuckTicks})");
                Check(maxVy <= 2.0f, $"mid-PushUp Shin.L wound spiked upward (maxVy={maxVy:F3})");
                Check(endSt.Pelvis.Y < 0.50f, $"mid-PushUp Shin.L wound did not collapse cleanly (endY={endSt.Pelvis.Y:F3})");
            }

            // 2. Mid-PushUp will drop 0.45 -> 0.29 at Y ~ 0.75 m and Y ~ 0.85 m routes through Untuck without uncoil spike
            foreach (float triggerY in new[] { 0.75f, 0.85f })
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.SetEntityTransform(fella, (0f, 0.20f, 0f), (-sin45, 0f, 0f, cos45));
                s.Play();
                var fellasObj = fellasField.GetValue(s)!;
                var args = new object?[] { fella, null };
                fellasObj.GetType().GetMethod("TryGetValue")!.Invoke(fellasObj, args);
                var fellaObj = args[1]!;
                var actor = (Lodur.Actor)fellaObj.GetType().GetField("Actor")!.GetValue(fellaObj)!;
                var bal = (FellaBalanceState)fellaObj.GetType().GetField("Balance")!.GetValue(fellaObj)!;
                setAttention.Invoke(actor, new object[] { 0.45 });
                s.InjectPainkiller(fella);

                int pLane = PartLane(s, fella, pelvis);
                bool dropped = false;
                int untuckTicks = 0;
                float maxVy = float.MinValue, minVy = float.MaxValue;
                double maxPain = 0.0;
                for (int t = 0; t < 720; t++)
                {
                    if (t % 60 == 0) s.InjectPainkiller(fella);
                    setAttention.Invoke(actor, new object[] { dropped ? 0.29 : 0.45 });
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    if (!dropped && bal.Mode == BalanceMode.PushUp && st.Pelvis.Y >= triggerY)
                    {
                        dropped = true;
                        setAttention.Invoke(actor, new object[] { 0.29 });
                    }
                    if (dropped)
                    {
                        if (bal.Mode == BalanceMode.Untuck) untuckTicks++;
                        float vy = s.View.VelocityY[pLane];
                        if (vy > maxVy) maxVy = vy;
                        if (vy < minVy) minVy = vy;
                        if (st.Pain > maxPain) maxPain = st.Pain;
                    }
                }
                var endSt = s.GetFellaState(fella)!.Value;
                Console.WriteLine($"  p14 mid-PushUp will 0.45->0.29 (Y>={triggerY:F2}): dropped={dropped}, untuckTicks={untuckTicks}, maxVy={maxVy:F3}, minVy={minVy:F3}, maxPain={maxPain:F4}, endY={endSt.Pelvis.Y:F3}");
                Check(dropped && untuckTicks > 0, $"mid-PushUp will drop at Y>={triggerY:F2} did not route through Untuck (dropped={dropped}, untuckTicks={untuckTicks})");
                Check(maxVy <= 2.0f, $"mid-PushUp will drop at Y>={triggerY:F2} spiked upward (maxVy={maxVy:F3})");
                Check(maxPain <= 0.001, $"mid-PushUp will drop at Y>={triggerY:F2} caused landing pain (maxPain={maxPain:F4})");
                Check(endSt.Pelvis.Y < 0.50f, $"mid-PushUp will drop at Y>={triggerY:F2} did not collapse cleanly (endY={endSt.Pelvis.Y:F3})");
            }

            // 3. Mid-RollTuck Ankle.Left severance (WoundTool.Knife) routes through Untuck without driving severed joint or spiking
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false, slowScale: 200.0);
                s.SetEntityTransform(fella, (0f, 0.20f, 0f), (-sin45, 0f, 0f, cos45));
                s.Play();
                var fellasObj = fellasField.GetValue(s)!;
                var args = new object?[] { fella, null };
                fellasObj.GetType().GetMethod("TryGetValue")!.Invoke(fellasObj, args);
                var fellaObj = args[1]!;
                var bal = (FellaBalanceState)fellaObj.GetType().GetField("Balance")!.GetValue(fellaObj)!;

                int pLane = PartLane(s, fella, pelvis);
                bool severed = false;
                int untuckTicks = 0;
                float maxVy = float.MinValue, minVy = float.MaxValue;
                for (int t = 0; t < 720; t++)
                {
                    s.Step();
                    if (!severed && bal.Mode == BalanceMode.RollTuck && bal.TuckScale >= 0.75f)
                    {
                        for (int k = 0; k < 5 && s.SeveredJointMask(fella) == 0u; k++)
                        {
                            var fp = PartPose(s, fella, footL).Pos;
                            s.Wound(fella, footL, new BodyPoint(fp.X + 0.05f, fp.Y, fp.Z), new BodyPoint(1f, 0f, 0f), WoundTool.Knife);
                            s.Step();
                            if (bal.Mode == BalanceMode.Untuck) untuckTicks++;
                            float kv = s.View.VelocityY[pLane];
                            if (kv > maxVy) maxVy = kv;
                            if (kv < minVy) minVy = kv;
                        }
                        Check(s.SeveredJointMask(fella) != 0u, "Ankle.Left did not sever mid-RollTuck");
                        severed = true;
                    }
                    else if (severed)
                    {
                        if (bal.Mode == BalanceMode.Untuck) untuckTicks++;
                        float vy = s.View.VelocityY[pLane];
                        if (vy > maxVy) maxVy = vy;
                        if (vy < minVy) minVy = vy;
                    }
                }
                var endSt = s.GetFellaState(fella)!.Value;
                Console.WriteLine($"  p14 mid-RollTuck Ankle.L sever: severed={severed}, mask=0x{s.SeveredJointMask(fella):X}, untuckTicks={untuckTicks}, maxVy={maxVy:F3}, minVy={minVy:F3}, endY={endSt.Pelvis.Y:F3}");
                Check(severed && untuckTicks > 0, $"mid-RollTuck Ankle.L severance did not enter Untuck (severed={severed}, untuckTicks={untuckTicks})");
                Check(maxVy <= 2.0f, $"mid-RollTuck Ankle.L severance spiked upward (maxVy={maxVy:F3})");
                Check(endSt.Pelvis.Y < 0.50f, $"mid-RollTuck Ankle.L severance did not collapse cleanly (endY={endSt.Pelvis.Y:F3})");
            }

            // 4. ComputeBalanceAuthority is continuous and monotonic across [0, 1] and reaches MinAuthorityFloor at MinGetUpScale
            {
                var gbType = typeof(SandboxSession).Assembly.GetType("BadDay.Ymir.GroundedBalance")!;
                var computeAuth = gbType.GetMethod("ComputeBalanceAuthority", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
                float minGetUp = (float)gbType.GetField("MinGetUpScale", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetRawConstantValue()!;
                float minAuthorityFloor = (float)gbType.GetField("MinAuthorityFloor", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetRawConstantValue()!;
                float prev = (float)computeAuth.Invoke(null, new object[] { 0.0 })!;
                float maxStep = 0f;
                for (int i = 1; i <= 1000; i++)
                {
                    double x = i / 1000.0;
                    float cur = (float)computeAuth.Invoke(null, new object[] { x })!;
                    float delta = cur - prev;
                    Check(delta >= -1e-6f, $"ComputeBalanceAuthority not monotonic at {x:F3}: {prev:F4} -> {cur:F4}");
                    if (delta > maxStep) maxStep = delta;
                    prev = cur;
                }
                float at25 = (float)computeAuth.Invoke(null, new object[] { 0.25 })!;
                float atMinGetUp = (float)computeAuth.Invoke(null, new object[] { (double)minGetUp })!;
                float at3136 = (float)computeAuth.Invoke(null, new object[] { 0.3136 })!;
                Console.WriteLine($"  p14 ComputeBalanceAuthority: maxStep(0.001)={maxStep:F4}, a(0.25)={at25:F4}, a({minGetUp:F2})={atMinGetUp:F4}, a(0.3136)={at3136:F4}");
                Check(maxStep <= 0.02f, $"ComputeBalanceAuthority has discontinuity (maxStep={maxStep:F4})");
                Check(atMinGetUp >= minAuthorityFloor, $"ComputeBalanceAuthority(MinGetUpScale={minGetUp:F2})={atMinGetUp:F4} < MinAuthorityFloor={minAuthorityFloor:F2}");
                Check(at3136 >= 0.69f, $"ComputeBalanceAuthority too low at rawScale=0.3136 ({at3136:F4})");
            }
        }),

        ("sandbox p12: full-body Pain Box reacts on all unsevered parts with mass scaling and stays silent on severed limbs", () =>
        {
            // 1. Individual unsevered parts across Foot.Left, Shin.Right, Thigh.Left, Torso, UpperArm.Left, Pelvis, Head all raise Pain
            var testParts = new (string Label, Lodur.Side Side)[]
            {
                ("Foot", Lodur.Side.Left),
                ("Shin", Lodur.Side.Right),
                ("Thigh", Lodur.Side.Left),
                ("Torso", Lodur.Side.Center),
                ("UpperArm", Lodur.Side.Left),
                ("Pelvis", Lodur.Side.Center),
                ("Head", Lodur.Side.Center),
            };
            double singleFootPain = 0.0;
            foreach (var (label, side) in testParts)
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                int partIdx = SeatedPuppet.Plan.PartIndex(label, side);
                var pos = PartPose(s, fella, partIdx).Pos;
                s.SpawnPainBox((pos.X, pos.Y, pos.Z), (0.04f, 0.04f, 0.04f), intensity: 0.7, rampSeconds: 0.0);
                s.Play();
                for (int t = 0; t < 180; t++) s.Step();
                var st = s.GetFellaState(fella)!.Value;
                Check(st.Pain > 0.20, $"Pain Box on {label}.{side} did not raise Pain (Pain={st.Pain:F4})");
                if (label == "Foot") singleFootPain = st.Pain;
            }

            // 2. Multi-part overlap scales higher than single-part overlap at the same intensity
            using (var sMulti = new SandboxSession())
            {
                var fella = sMulti.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                sMulti.SpawnPainBox((0f, 1.0f, 0f), (1.0f, 1.2f, 1.0f), intensity: 0.7, rampSeconds: 0.0);
                sMulti.Play();
                for (int t = 0; t < 180; t++) sMulti.Step();
                var stMulti = sMulti.GetFellaState(fella)!.Value;
                Console.WriteLine($"  p12 PainBox singleFoot={singleFootPain:F4}, multi={stMulti.Pain:F4}");
                Check(stMulti.Pain > singleFootPain + 0.05,
                    $"Multi-part Pain Box ({stMulti.Pain:F4}) did not exceed single-part ({singleFootPain:F4})");
            }

            // 3. Severed Palm.Left and Foot.Left inside a Pain Box yield 0 PainBox stimulus (no Pain jump above baseline)
            foreach (var (label, side, boxHalf) in new[]
            {
                ("Palm", Lodur.Side.Left, 0.03f),
                ("Foot", Lodur.Side.Left, 0.05f),
            })
            {
                static (double BasePain, double WithBoxPain) RunSeveredCase(string partLabel, Lodur.Side sSide, float half, bool withBox)
                {
                    using var s = new SandboxSession();
                    var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                    int partIdx = SeatedPuppet.Plan.PartIndex(partLabel, sSide);
                    var pt = PartPose(s, fella, partIdx).Pos;
                    s.Play();
                    for (int t = 0; t < 5; t++) s.Step();
                    // Sever part cleanly, move detached part clear of parent stump, and wait for wound TouchStimulus to decay
                    s.Wound(fella, partIdx, pt, new BodyPoint(1f, 0f, 0f), new WoundTool(0.01, 140.0));
                    s.Step();
                    s.Poke(fella, partIdx, PartPose(s, fella, partIdx).Pos, new BodyPoint(partLabel == "Palm" ? 8f : 15f, 0f, 0f));
                    for (int t = 0; t < 600; t++) s.Step();
                    Check((s.SeveredJointMask(fella) & (1u << SeatedPuppet.Plan.JointIndex(partLabel == "Palm" ? "Wrist" : "Ankle", sSide))) != 0u,
                        $"{partLabel}.{sSide} did not sever");
                    double beforePain = s.GetFellaState(fella)!.Value.Pain;
                    if (withBox)
                    {
                        var sevPt = PartPose(s, fella, partIdx).Pos;
                        s.SpawnPainBox((sevPt.X, sevPt.Y, sevPt.Z), (half, half, half), intensity: 4.0, rampSeconds: 0.0);
                    }
                    for (int t = 0; t < 240; t++) s.Step();
                    double afterPain = s.GetFellaState(fella)!.Value.Pain;
                    return (beforePain, afterPain);
                }

                var noBox = RunSeveredCase(label, side, boxHalf, withBox: false);
                var withBox = RunSeveredCase(label, side, boxHalf, withBox: true);
                Console.WriteLine($"  p12 severed {label}.{side}: noBox={noBox.WithBoxPain:F4}, withBox={withBox.WithBoxPain:F4}");
                Check(Math.Abs(withBox.WithBoxPain - noBox.WithBoxPain) < 1e-6,
                    $"Severed {label}.{side} leaked PainBox stimulus (noBox={noBox.WithBoxPain:F6}, withBox={withBox.WithBoxPain:F6})");
            }
        }),

        ("sandbox p12: neck rope strangulation drives AirHunger->Clutch->Thrash->hypoxia KO/death while slack and crown ropes stay calm", () =>
        {
            // 1. Slack neck rope (~7 N) stays AirHunger == 0 and calm
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                int head = SeatedPuppet.Plan.PartIndex("Head");
                var headPos = PartPose(s, fella, head).Pos;
                // Attach to lower neck of head (localY = -0.05) with plenty of slack (restLength = 2.0)
                s.CreateJoint(
                    SandboxJointKind.Rope,
                    fella,
                    head,
                    null,
                    null,
                    (headPos.X, headPos.Y - 0.05f, headPos.Z),
                    anchorB: (headPos.X, headPos.Y + 0.5f, headPos.Z),
                    restLength: 2.0f);
                s.Play();
                for (int t = 0; t < 600; t++) s.Step();
                var st = s.GetFellaState(fella)!.Value;
                Check(st.AirHunger == 0.0 && st.Occlusion == 0.0 && st.GoalId == "passive",
                    $"Slack neck rope caused air hunger or occlusion (AirHunger={st.AirHunger:F4}, Occ={st.Occlusion:F4}, Goal={st.GoalId})");
            }

            // 2. Crown-of-head rope (localY = +0.09) pulled > 250 N stays Occlusion == 0 and AirHunger == 0
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 1.5f, 0f), FellaBrainKind.Passive, restrained: false);
                int head = SeatedPuppet.Plan.PartIndex("Head");
                var headPos = PartPose(s, fella, head).Pos;
                s.CreateJoint(
                    SandboxJointKind.Rope,
                    fella,
                    head,
                    null,
                    null,
                    (headPos.X, headPos.Y + 0.09f, headPos.Z),
                    anchorB: (headPos.X, headPos.Y + 1.09f, headPos.Z));
                s.Play();
                double maxOcc = 0.0, maxAir = 0.0;
                for (int t = 0; t < 360; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    if (st.Occlusion > maxOcc) maxOcc = st.Occlusion;
                    if (st.AirHunger > maxAir) maxAir = st.AirHunger;
                }
                Console.WriteLine($"  p12 crown rope hang: maxOcc={maxOcc:F4}, maxAir={maxAir:F4}");
                Check(maxOcc == 0.0 && maxAir == 0.0,
                    $"Crown-of-head rope triggered strangulation (maxOcc={maxOcc:F4}, maxAir={maxAir:F4})");
            }

            // 3. Neck rope pull (>250 N) on Passive and Chamber drives Occlusion->1, AirHunger>=0.6, Clutch, Thrash, hypoxia KO and death
            foreach (var kind in new[] { FellaBrainKind.Passive, FellaBrainKind.Chamber })
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 1.5f, 0f), kind, restrained: false);
                int torso = SeatedPuppet.Plan.PartIndex("Torso");
                var torsoPos = PartPose(s, fella, torso).Pos;
                // Torso neck zone: localY = +0.16, localX = 0 -> IsNeckRegion == true
                s.CreateJoint(
                    SandboxJointKind.Rope,
                    fella,
                    torso,
                    null,
                    null,
                    (torsoPos.X, torsoPos.Y + 0.16f, torsoPos.Z),
                    anchorB: (torsoPos.X, torsoPos.Y + 1.16f, torsoPos.Z));
                s.Play();

                bool sawOccFull = false, sawAirHunger = false, sawClutch = false, sawThrash = false, sawKo = false;
                string expectedThrash = kind == FellaBrainKind.Passive ? "air-thrash" : OfficeBrain.ThrashId;
                for (int t = 0; t < 120 * 240 && !s.GetFellaState(fella)!.Value.Dead; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    if (st.Occlusion >= 0.99) sawOccFull = true;
                    if (st.AirHunger >= 0.6) sawAirHunger = true;
                    if (st.GoalId == OfficeBrain.ClutchId) sawClutch = true;
                    if (st.GoalId == expectedThrash) sawThrash = true;
                    if (st.Consciousness <= 0.25) sawKo = true;
                }
                var finalSt = s.GetFellaState(fella)!.Value;
                Console.WriteLine($"  p12 neck strangle ({kind}): occ={sawOccFull}, air={sawAirHunger}, clutch={sawClutch}, thrash={sawThrash}, ko={sawKo}, dead={finalSt.Dead}, cause={finalSt.DeathCause}");
                Check(sawOccFull && sawAirHunger && sawClutch && sawThrash && sawKo && finalSt.Dead && finalSt.DeathCause == Lodur.DeathCause.Consciousness,
                    $"Neck strangle ({kind}) incomplete: occ={sawOccFull}, air={sawAirHunger}, clutch={sawClutch}, thrash={sawThrash}, ko={sawKo}, dead={finalSt.Dead}, cause={finalSt.DeathCause}");
            }
        }),

        ("sandbox p12: InjectClotting halts surface, vessel/airway, and stump bleed for >60s while preserving wounds/pain and refusing Edit/Pause/Dead", () =>
        {
            using var s = new SandboxSession();
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
            Check(!s.InjectClotting(fella), "InjectClotting must be refused in Edit mode");

            s.Play();
            s.Pause();
            Check(!s.InjectClotting(fella), "InjectClotting must be refused in Pause mode");
            s.Play();

            int torso = SeatedPuppet.Plan.PartIndex("Torso");
            int head = SeatedPuppet.Plan.PartIndex("Head");
            int palmL = SeatedPuppet.Plan.PartIndex("Palm", Lodur.Side.Left);

            // Surface torso cut and severed WristLeft stump first; add throat/larynx airway cut 0.25s before clotting so AirwayBleed is live without pre-drowning the airway.
            var torsoPt = PartPose(s, fella, torso).Pos;
            s.Wound(fella, torso, new BodyPoint(torsoPt.X, torsoPt.Y, torsoPt.Z + 0.08f), new BodyPoint(0f, 0f, 1f), WoundTool.Knife);
            var palmPt = PartPose(s, fella, palmL).Pos;
            s.Wound(fella, palmL, palmPt, new BodyPoint(1f, 0f, 0f), new WoundTool(0.01, 140.0));

            for (int t = 0; t < 210; t++) s.Step();
            var headPt = PartPose(s, fella, head).Pos;
            s.Wound(fella, head, new BodyPoint(headPt.X, headPt.Y - 0.075f, headPt.Z + 0.06f), new BodyPoint(0f, 0f, 1f), WoundTool.Knife);
            for (int t = 0; t < 30; t++) s.Step();
            var preClot = s.GetFellaState(fella)!.Value;
            Check(preClot.BloodLoss > 0.01 && preClot.AirwayBleed > 0.0 && preClot.Wounds >= 3 && preClot.Pain > 0.3,
                $"Expected active surface/airway/stump bleed before clotting (BloodLoss={preClot.BloodLoss:F4}, AirwayBleed={preClot.AirwayBleed:E2}, Wounds={preClot.Wounds}, Pain={preClot.Pain:F3})");

            // Frozen living Fella still accepts Clotting
            s.SetEntityFrozen(fella, true);
            Check(s.InjectClotting(fella), "InjectClotting refused Frozen living Fella");
            s.SetEntityFrozen(fella, false);
            s.Step();

            var clotted = s.GetFellaState(fella)!.Value;
            double lossAtClot = clotted.BloodLoss;
            Check(clotted.Clotting > 0.99 && clotted.AirwayBleed == 0.0 && clotted.Wounds >= 3 && clotted.Pain > 0.3,
                $"Clotting did not stop airway bleed or erased wounds/pain (Clot={clotted.Clotting:F3}, AirwayBleed={clotted.AirwayBleed:E2}, Wounds={clotted.Wounds}, Pain={clotted.Pain:F3})");

            // BloodLoss stays completely flat for 65 seconds
            for (int t = 0; t < 120 * 65; t++) s.Step();
            var after65 = s.GetFellaState(fella)!.Value;
            Console.WriteLine($"  p12 clotting 65s: Clot={after65.Clotting:F3}, BloodLoss {lossAtClot:F5} -> {after65.BloodLoss:F5}, AirwayBleed={after65.AirwayBleed:E2}");
            Check(!after65.Dead && after65.BloodLoss <= lossAtClot + 1e-9 && after65.AirwayBleed == 0.0 && after65.Clotting > 0.99,
                $"Bleeding leaked during 65s clotting window ({lossAtClot:F6} -> {after65.BloodLoss:F6}, AirwayBleed={after65.AirwayBleed:E2}, Clot={after65.Clotting:F3})");

            // Dead Fella refuses Clotting and reports Clotting == 0
            var headNow = PartPose(s, fella, head).Pos;
            s.Wound(fella, head, new BodyPoint(headNow.X, headNow.Y + 0.02f, headNow.Z + 0.09f), new BodyPoint(0f, 0f, 1f), new WoundTool(0.09, 60.0));
            s.Step();
            Check(s.GetFellaState(fella)!.Value.Dead && s.GetFellaState(fella)!.Value.Clotting == 0.0, "Fella did not die or Clotting != 0 when dead");
            Check(!s.InjectClotting(fella), "InjectClotting must be refused when Dead");
        }),

        ("sandbox p12: 1000 ticks with PainBox, neck Rope, and Clotting allocate 0 bytes", () =>
        {
            using var s = new SandboxSession();
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
            int torso = SeatedPuppet.Plan.PartIndex("Torso");
            var tp = PartPose(s, fella, torso).Pos;
            s.SpawnPainBox((tp.X, tp.Y, tp.Z), (0.25f, 0.25f, 0.25f), intensity: 0.4, rampSeconds: 0.0);
            s.CreateJoint(SandboxJointKind.Rope, fella, torso, null, null, (tp.X, tp.Y + 0.16f, tp.Z), anchorB: (tp.X, tp.Y + 0.8f, tp.Z), restLength: 1.5f);
            s.Play();
            s.Wound(fella, torso, new BodyPoint(tp.X, tp.Y, tp.Z + 0.08f), new BodyPoint(0f, 0f, 1f), WoundTool.Knife);
            Check(s.InjectClotting(fella, out bool p12Stroke) && !p12Stroke, "p12 bleeding Fella must accept Clotting without triggering Stroke");
            var evBuf = new SandboxEvent[16];
            for (int t = 0; t < 180; t++)
            {
                s.Step();
                s.DrainEvents(evBuf);
            }

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int t = 0; t < 1000; t++)
            {
                s.Step();
                s.DrainEvents(evBuf);
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine($"  p12 PainBox+Rope+Clotting 1000 ticks allocated: {allocated} bytes");
            Check(allocated == 0, $"p12 tick loop allocated {allocated} bytes over 1000 ticks");
        }),

        ("hamr ready/schema handshake and visionless telemetry", () =>
        {
            string sessionDir = Path.Combine(Path.GetTempPath(), "bds-hamr-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                var stdout = new StringWriter();
                var stderr = new StringWriter();
                Task<int> hostTask = Task.Run(() => HamrCommand.Run(
                    new[] { "--preset", "pain-box-chamber", "--seed", "1", "--session-dir", sessionDir },
                    stdout,
                    stderr));

                string readyPath = Path.Combine(sessionDir, "ready.json");
                string schemaPath = Path.Combine(sessionDir, "schema.json");
                string state0Path = Path.Combine(sessionDir, "state_0000.json");
                WaitForFile(readyPath);
                WaitForFile(schemaPath);
                WaitForFile(state0Path);

                using (var readyDoc = JsonDocument.Parse(File.ReadAllText(readyPath)))
                {
                    var root = readyDoc.RootElement;
                    Check(root.GetProperty("default_capture_mode").GetString() == "none", "expected default_capture_mode=none");
                    Check(root.GetProperty("frame_path").ValueKind == JsonValueKind.Null, "expected null frame_path");
                    var affs = root.GetProperty("registered_affordances").EnumerateArray().Select(x => x.GetString()).ToList();
                    Check(affs.Contains("inject_painkiller") && affs.Contains("wound_fella") && affs.Contains("poke_fella") && affs.Contains("sit"), "missing expected affordances");
                }

                using (var schemaDoc = JsonDocument.Parse(File.ReadAllText(schemaPath)))
                {
                    var archs = schemaDoc.RootElement.GetProperty("ontology_archetypes").EnumerateArray().ToList();
                    Check(archs.Count >= 4, $"expected >= 4 archetypes, got {archs.Count}");
                }

                using (var state0Doc = JsonDocument.Parse(File.ReadAllText(state0Path)))
                {
                    var root = state0Doc.RootElement;
                    Check(root.GetProperty("last_frame_path").ValueKind == JsonValueKind.Null, "expected null last_frame_path");
                    Check(root.GetProperty("clip_path").ValueKind == JsonValueKind.Null, "expected null clip_path");
                    using var bds = ExtractBdsState(root);
                    var br = bds.RootElement;
                    Check(br.GetProperty("mode").GetString() == "play", "expected mode=play");
                    Check(br.GetProperty("tick_index").GetInt64() == 0, "expected tick_index=0");
                    Check(br.GetProperty("entities").GetArrayLength() == 2, "expected 2 entities in pain-box-chamber");
                    var fella = br.GetProperty("fellas")[0];
                    Check(fella.GetProperty("parts").GetArrayLength() == 19, "expected 19 parts in bds_state");
                    Check(fella.GetProperty("severed_joint_mask").GetUInt32() == 0u, "expected 0 severed mask");
                    Check(fella.GetProperty("severed_joints").GetArrayLength() == 0, "expected empty severed_joints");
                    Check(br.GetProperty("blood").TryGetProperty("static_pool_count", out _), "missing blood.static_pool_count");
                }

                WriteCmd(sessionDir, 1, new { duration_s = 0.1 });
                string state1Path = Path.Combine(sessionDir, "state_0001.json");
                WaitForFile(state1Path);
                using (var state1Doc = JsonDocument.Parse(File.ReadAllText(state1Path)))
                {
                    var root = state1Doc.RootElement;
                    Check(root.GetProperty("last_frame_path").ValueKind == JsonValueKind.Null, "expected null last_frame_path on step 1");
                    Check(root.GetProperty("clip_path").ValueKind == JsonValueKind.Null, "expected null clip_path on step 1");
                    Check(root.GetProperty("window_digest").GetProperty("ticks").GetInt32() == 12, "expected 12 ticks in 0.1s");
                    using var bds = ExtractBdsState(root);
                    Check(bds.RootElement.GetProperty("tick_index").GetInt64() == 12, "expected tick_index=12");
                }

                WriteCmd(sessionDir, 2, new { quit = true, duration_s = 0.0 });
                string state2Path = Path.Combine(sessionDir, "state_0002.json");
                WaitForFile(state2Path);
                Check(hostTask.Wait(TimeSpan.FromSeconds(10)), "hamr host did not exit");
                Check(hostTask.Result == 0, $"expected exit 0, got {hostTask.Result}: {stderr}");
            }
            finally
            {
                if (Directory.Exists(sessionDir)) Directory.Delete(sessionDir, recursive: true);
            }
        }),

        ("hamr harness pause does not clobber SandboxMode.Play", () =>
        {
            string sessionDir = Path.Combine(Path.GetTempPath(), "bds-hamr-pause-" + Guid.NewGuid().ToString("N"));
            try
            {
                var stdout = new StringWriter();
                var stderr = new StringWriter();
                Task<int> hostTask = Task.Run(() => HamrCommand.Run(
                    new[] { "--preset", "pain-box-chamber", "--seed", "1", "--start-mode", "play", "--session-dir", sessionDir },
                    stdout,
                    stderr));

                WaitForFile(Path.Combine(sessionDir, "ready.json"));

                // duration_s=0 while harness is paused: SandboxMode.Play must remain intact so inject_painkiller succeeds.
                WriteCmd(sessionDir, 1, new
                {
                    duration_s = 0.0,
                    dev_ops = new[]
                    {
                        new { custom_op = "inject_painkiller", custom_payload = "{\"id\":\"fella-1\"}" }
                    }
                });
                string s1Path = Path.Combine(sessionDir, "state_0001.json");
                WaitForFile(s1Path);
                using (var s1 = JsonDocument.Parse(File.ReadAllText(s1Path)))
                using (var bds = ExtractBdsState(s1.RootElement))
                {
                    var br = bds.RootElement;
                    Check(br.GetProperty("mode").GetString() == "play", "harness pause clobbered SandboxMode.Play");
                    Check(br.GetProperty("last_action_result").GetProperty("ok").GetBoolean(), "inject_painkiller failed while harness-paused");
                }

                // Explicit pause verb transitions SandboxSession to Pause; stepping 0.1s does not advance TickIndex and emits sandbox:mode_not_play.
                WriteCmd(sessionDir, 2, new
                {
                    duration_s = 0.0,
                    dev_ops = new[] { new { custom_op = "pause" } }
                });
                WaitForFile(Path.Combine(sessionDir, "state_0002.json"));

                WriteCmd(sessionDir, 3, new { duration_s = 0.1 });
                string s3Path = Path.Combine(sessionDir, "state_0003.json");
                WaitForFile(s3Path);
                using (var s3 = JsonDocument.Parse(File.ReadAllText(s3Path)))
                {
                    var evs = s3.RootElement.GetProperty("events").EnumerateArray().Select(x => x.GetString()).ToList();
                    Check(evs.Contains("sandbox:mode_not_play"), "expected sandbox:mode_not_play event when stepping in Pause mode");
                    using var bds = ExtractBdsState(s3.RootElement);
                    Check(bds.RootElement.GetProperty("tick_index").GetInt64() == 0, "TickIndex advanced while SandboxMode.Pause");
                    Check(bds.RootElement.GetProperty("mode").GetString() == "pause", "expected mode=pause");
                }

                // Explicit play + step_once advances exactly 1 tick and Physiology ticks analgesia > 0.
                WriteCmd(sessionDir, 4, new
                {
                    duration_s = 0.0,
                    dev_ops = new[]
                    {
                        new { custom_op = "play" },
                        new { custom_op = "step_once" },
                    }
                });
                string s4Path = Path.Combine(sessionDir, "state_0004.json");
                WaitForFile(s4Path);
                using (var s4 = JsonDocument.Parse(File.ReadAllText(s4Path)))
                using (var bds = ExtractBdsState(s4.RootElement))
                {
                    var br = bds.RootElement;
                    Check(br.GetProperty("tick_index").GetInt64() == 1, "step_once did not advance tick to 1");
                    Check(br.GetProperty("fellas")[0].GetProperty("analgesia").GetDouble() > 0.0, "analgesia did not rise after tick");
                }

                WriteCmd(sessionDir, 5, new { quit = true, duration_s = 0.0 });
                WaitForFile(Path.Combine(sessionDir, "state_0005.json"));
                Check(hostTask.Wait(TimeSpan.FromSeconds(10)), "hamr host did not exit");
                Check(hostTask.Result == 0, $"expected exit 0, got {hostTask.Result}");
            }
            finally
            {
                if (Directory.Exists(sessionDir)) Directory.Delete(sessionDir, recursive: true);
            }
        }),

        ("hamr preset, spawn, transform, brain, release, joint, rope, grab, poke, wound, syringe roundtrip", () =>
        {
            string storePath = Path.Combine(Path.GetTempPath(), $"bds-hamr-store-{Guid.NewGuid():N}.cc");
            try
            {
                using var store = new SandboxSceneStore(storePath);
                using var session = new SandboxSession(store: store);
                using var host = new BadDayHamrHost(session, seed: 42, sceneName: "Empty Floor", ownsSession: false);

                host.ApplyDevOp(new HamrDevOp { CustomOp = "list_presets" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "list_parts" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "load_preset", CustomPayload = "{\"preset\":\"empty-floor\",\"play\":false}" });

                // Spawn all 4 entity kinds + prop operations in Edit mode.
                host.ApplyDevOp(new HamrDevOp { CustomOp = "spawn_fella", CustomPayload = "{\"id\":\"f1\",\"brain\":\"office\",\"restrained\":true}" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "spawn_prop", CustomPayload = "{\"id\":\"p1\",\"shape\":\"box\",\"position\":[1.0,0.5,0.0],\"size\":[0.2,0.2,0.2]}" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "spawn_pain_box", CustomPayload = "{\"id\":\"pb1\",\"intensity\":0.5}" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "spawn_emitter", CustomPayload = "{\"id\":\"em1\",\"channel\":\"audio\",\"intensity\":0.4}" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "duplicate_entity", CustomPayload = "{\"id\":\"p1\",\"new_id\":\"p2\",\"offset\":[0.5,0.0,0.0]}" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "rename_entity", CustomPayload = "{\"id\":\"p2\",\"name\":\"Crate Two\"}" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "set_transform", CustomPayload = "{\"id\":\"p2\",\"position\":[2.0,0.5,0.0]}" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "set_prop_size", CustomPayload = "{\"id\":\"p2\",\"size\":[0.3,0.3,0.3]}" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "set_frozen", CustomPayload = "{\"id\":\"p2\",\"frozen\":true}" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "set_pain_box", CustomPayload = "{\"id\":\"pb1\",\"intensity\":0.7}" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "set_emitter", CustomPayload = "{\"id\":\"em1\",\"intensity\":0.6,\"radius\":12.0}" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "remove_entity", CustomPayload = "{\"id\":\"p2\"}" });

                // Joints: weld + rope, save/list/load scene roundtrip.
                host.ApplyDevOp(new HamrDevOp { CustomOp = "create_joint", CustomPayload = "{\"id\":\"j_weld\",\"kind\":\"weld\",\"entity_a\":\"p1\",\"anchor\":[1.0,0.5,0.0]}" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "create_joint", CustomPayload = "{\"id\":\"j_rope\",\"kind\":\"rope\",\"entity_a\":\"f1\",\"part_a\":\"Palm.Left\",\"entity_b\":\"p1\",\"rest_length\":1.2}" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "save_scene", CustomPayload = "{\"key\":\"saved-1\",\"name\":\"Saved Scene\"}" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "list_saved_scenes" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "remove_joint", CustomPayload = "{\"id\":\"j_weld\"}" });

                // Enter Play mode.
                host.ApplyDevOp(new HamrDevOp { CustomOp = "play" });
                var obs = host.Observe();
                ulong f1Handle = 0;
                ulong p1Handle = 0;
                foreach (var c in obs.Contacts)
                {
                    if (c.Kind == EinheriContactKind.AlliedCombatant) f1Handle = c.HandleId;
                    if (c.Kind == EinheriContactKind.Obstacle) p1Handle = c.HandleId;
                }
                Check(f1Handle != 0 && p1Handle != 0, "expected f1 and p1 contact handles");

                // Grab prop and drive MoveTo via IEinheri.Execute.
                host.ApplyDevOp(new HamrDevOp { CustomOp = "begin_grab", CustomPayload = "{\"id\":\"p1\"}" });
                float p1BeforeX = session.Entities.First(e => e.Id == "p1").X;
                for (int i = 0; i < 20; i++)
                {
                    var fb = host.Execute(TacticalIntent.MoveTo(new System.Numerics.Vector3(2.2f, 1.0f, 0.0f), targetHandle: p1Handle));
                    Check(fb.Status == EinheriIntentStatus.Completed, "MoveTo while grabbing should complete");
                }
                float p1AfterX = session.Entities.First(e => e.Id == "p1").X;
                Check(p1AfterX > p1BeforeX + 0.05f, $"grabbed prop did not move toward target ({p1BeforeX} -> {p1AfterX})");
                host.ApplyDevOp(new HamrDevOp { CustomOp = "end_grab" });

                // InteractObjective affordance routing through the same single dispatcher.
                Check(host.Ontology!.TryResolveAffordanceWireName("poke_fella", out AffordanceHandle pokeAff), "missing poke_fella affordance");
                var pokeFb = host.Execute(TacticalIntent.InteractObjective(f1Handle, System.Numerics.Vector3.Zero, affordance: pokeAff));
                Check(pokeFb.Status == EinheriIntentStatus.Completed, "InteractObjective poke_fella failed");

                // Switch brain first (SetFellaBrain resets Physiology/WoundCount), then release, wound, and inject syringes.
                host.ApplyDevOp(new HamrDevOp { CustomOp = "set_fella_brain", CustomPayload = "{\"id\":\"f1\",\"brain\":\"chamber\"}" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "release_restraints", CustomPayload = "{\"id\":\"f1\"}" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "wound", CustomPayload = "{\"id\":\"f1\",\"part\":\"LowerArm.Left\"}" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "inject_painkiller", CustomPayload = "{\"id\":\"f1\"}" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "inject_horny", CustomPayload = "{\"id\":\"f1\"}" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "inject_clotting", CustomPayload = "{\"id\":\"f1\"}" });

                host.Execute(TacticalIntent.Hold());

                var fs = session.GetFellaState("f1")!.Value;
                Check(fs.Wounds >= 1, "expected wound count >= 1");
                Check(fs.Analgesia > 0.0, "expected analgesia > 0");
                Check(fs.Horny > 0.0, "expected horny > 0");
                Check(fs.Clotting > 0.0, "expected clotting > 0");
                Check(!fs.Restrained, "expected restrained=false after release_restraints");
                Check(fs.Brain == FellaBrainKind.Chamber, "expected brain=Chamber");

                var structured = new List<HamrDigestEventDto>();
                host.DrainStructuredEvents(structured);
                Check(structured.Any(e => e.Kind == "poke") && structured.Any(e => e.Kind == "wound"), "expected poke and wound in structured events");

                // Check bds_state includes rope_points and live_origin.
                host.SyncPauseState(true);
                var events = new List<string>();
                host.DrainEvents(events);
                string? bdsLine = events.FirstOrDefault(x => x.StartsWith("bds_state:", StringComparison.Ordinal));
                Check(bdsLine is not null, "missing bds_state");
                using (var bdsDoc = JsonDocument.Parse(bdsLine!["bds_state:".Length..]))
                {
                    var joints = bdsDoc.RootElement.GetProperty("joints");
                    Check(joints.GetArrayLength() == 1, $"expected 1 live joint (j_rope), got {joints.GetArrayLength()} (session.Joints={session.Joints.Count}; errors={string.Join(" | ", events.Where(e => e.Contains("error") || e.Contains("refused")))})");
                    var rope = joints[0];
                    Check(rope.GetProperty("rope_points").GetArrayLength() == SandboxSession.RopeParticles, "expected 12 rope_points");
                    Check(rope.GetProperty("live_origin").GetArrayLength() == 3, "expected live_origin");
                }

                // Load saved scene + delete + reset_to_setup.
                host.ApplyDevOp(new HamrDevOp { CustomOp = "load_saved_scene", CustomPayload = "{\"key\":\"saved-1\",\"play\":true}" });
                Check(session.Joints.Count == 2, "expected 2 joints after load_saved_scene");
                host.ApplyDevOp(new HamrDevOp { CustomOp = "delete_saved_scene", CustomPayload = "{\"key\":\"saved-1\"}" });
                host.ApplyDevOp(new HamrDevOp { CustomOp = "reset_to_setup" });
                Check(session.TickIndex == 0 && session.Mode == SandboxMode.Edit, "reset_to_setup did not reset tick and Edit mode");
            }
            finally
            {
                if (File.Exists(storePath)) File.Delete(storePath);
            }
        }),

        ("hamr dead fella fail-closed and severed joint telemetry", () =>
        {
            using var session = new SandboxSession();
            session.LoadScene(SandboxPresets.PainBoxChamber());
            using var host = new BadDayHamrHost(session, seed: 1, sceneName: "Pain Box Chamber", ownsSession: false);

            var obsEdit = host.Observe();
            ulong fellaHandle = obsEdit.Contacts[0].HandleId;
            Check(host.Ontology!.TryResolveAffordanceWireName("inject_painkiller", out AffordanceHandle injAff), "missing inject_painkiller");
            var editIntent = TacticalIntent.InteractObjective(fellaHandle, System.Numerics.Vector3.Zero, affordance: injAff);
            var estEdit = host.EstimateAffordance(in editIntent);
            Check(!estEdit.IsExecutable && estEdit.Reason == EinheriFailureReason.PreconditionNotMet, "expected PreconditionNotMet in Edit mode");
            var fbEdit = host.Execute(in editIntent);
            Check(fbEdit.Status == EinheriIntentStatus.Blocked && fbEdit.FailureReason == EinheriFailureReason.PreconditionNotMet, "Execute should fail closed in Edit mode");

            host.ApplyDevOp(new HamrDevOp { CustomOp = "play" });
            // Deep severe cut on Head (>= 180 SeverThreshold, SeverKills=true) severs Neck and kills Fella.
            host.ApplyDevOp(new HamrDevOp { CustomOp = "wound", CustomPayload = "{\"id\":\"fella-1\",\"part\":\"Head\",\"depth\":0.03,\"severity\":220.0}" });
            host.Execute(TacticalIntent.Hold());

            var fs = session.GetFellaState("fella-1")!.Value;
            Check(fs.Dead, "expected Fella dead after decapitating cut");
            Check(session.SeveredJointMask("fella-1") != 0u, "expected non-zero SeveredJointMask");

            // Syringe injection on dead Fella must fail closed on both InteractObjective and CustomOp.
            var obsDead = host.Observe();
            var estDead = host.EstimateAffordance(in editIntent);
            Check(!estDead.IsExecutable && estDead.Reason == EinheriFailureReason.PreconditionNotMet, "expected PreconditionNotMet on dead Fella");
            var fbDead = host.Execute(in editIntent);
            Check(fbDead.Status == EinheriIntentStatus.Blocked && fbDead.FailureReason == EinheriFailureReason.PreconditionNotMet, "Execute must fail closed on dead Fella");

            host.ApplyDevOp(new HamrDevOp { CustomOp = "inject_horny", CustomPayload = "{\"id\":\"fella-1\"}" });
            host.SyncPauseState(true);
            var events = new List<string>();
            host.DrainEvents(events);
            Check(events.Any(e => e.Contains("refused", StringComparison.OrdinalIgnoreCase)), "expected explicit refusal event for dead Fella syringe");

            var structured = new List<HamrDigestEventDto>();
            host.DrainStructuredEvents(structured);
            Check(structured.Any(e => e.Kind == "joint_severed"), "expected joint_severed in structured events");
            Check(structured.Any(e => e.Kind == "syringe_refused" || e.Kind == "affordance_refused"), "expected refusal in structured events");

            string bdsLine = events.First(x => x.StartsWith("bds_state:", StringComparison.Ordinal));
            using var bdsDoc = JsonDocument.Parse(bdsLine["bds_state:".Length..]);
            var fellaJson = bdsDoc.RootElement.GetProperty("fellas")[0];
            var severedList = fellaJson.GetProperty("severed_joints").EnumerateArray().Select(x => x.GetString()).ToList();
            Check(severedList.Contains("Neck"), $"expected 'Neck' in severed_joints, got [{string.Join(", ", severedList)}]");
        }),

        ("hamr fog-of-war DescribeContact and DescribeSelf", () =>
        {
            using var session = new SandboxSession();
            session.LoadScene(SandboxPresets.PainBoxChamber());
            using var host = new BadDayHamrHost(session, seed: 1, sceneName: "Pain Box Chamber", ownsSession: false);

            var selfDesc = HamrContactDescriptor.Sanitize(host.DescribeSelf());
            Check(selfDesc is not null && selfDesc.Category == "operator" && selfDesc.Stats!.Count <= HamrContactDescriptor.MaxStats, "invalid DescribeSelf");

            var obs = host.Observe();
            ulong fellaHandle = obs.Contacts[0].HandleId;
            var contactDesc = HamrContactDescriptor.Sanitize(host.DescribeContact(fellaHandle));
            Check(contactDesc is not null && contactDesc.Category == "fella" && contactDesc.Stats!.Count == HamrContactDescriptor.MaxStats, "invalid DescribeContact for fella");
            Check(host.DescribeContact(999999UL) is null, "fog-of-war violation: unknown handle must return null");
        }),

        ("hamr invalid CLI and malformed custom_op fail closed", () =>
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();

            Check(HamrCommand.Run(Array.Empty<string>(), stdout, stderr) == 2, "missing --session-dir should return 2");
            string tmpDir = Path.Combine(Path.GetTempPath(), "bds-hamr-bad-" + Guid.NewGuid().ToString("N"));
            Check(HamrCommand.Run(new[] { "--session-dir", tmpDir, "--preset", "empty-floor", "--scene", "x", "--store", "s.cc" }, stdout, stderr) == 2, "exclusive --preset+--scene should return 2");
            Check(HamrCommand.Run(new[] { "--session-dir", tmpDir, "--scene", "x" }, stdout, stderr) == 2, "--scene without --store should return 2");
            Check(HamrCommand.Run(new[] { "--session-dir", tmpDir, "--preset", "nonexistent" }, stdout, stderr) == 2, "unknown preset should return 2");
            Check(HamrCommand.Run(new[] { "--session-dir", tmpDir, "--start-mode", "bogus" }, stdout, stderr) == 2, "bad start-mode should return 2");

            using var session = new SandboxSession();
            session.LoadScene(SandboxPresets.EmptyFloor());
            using var host = new BadDayHamrHost(session, seed: 1, sceneName: "Empty Floor", ownsSession: false);
            host.ApplyDevOp(new HamrDevOp { CustomOp = "spawn_prop", CustomPayload = "{not-valid-json" });
            host.ApplyDevOp(new HamrDevOp { CustomOp = "unknown_verb_xyz", CustomPayload = "{}" });
            Check(session.Entities.Count == 0, "malformed custom_op mutated scene");

            var events = new List<string>();
            host.DrainEvents(events);
            Check(events.Any(e => e.StartsWith("custom_op_error:", StringComparison.Ordinal)), "expected custom_op_error event");
            Check(events.Any(e => e.StartsWith("action_error:", StringComparison.Ordinal)), "expected action_error event");
        }),

        ("hamr existing BadDay.Cli subcommands unchanged", () =>
        {
            var sw = new StringWriter();
            int rc = BadDay.Cli.Program.Execute(new[] { "plan" }, sw);
            Check(rc == 0, $"plan exited {rc}");
            using var doc = JsonDocument.Parse(sw.ToString());
            Check(doc.RootElement.GetProperty("parts").GetArrayLength() == SeatedPuppet.Plan.Parts.Count, "plan parts mismatch");
            Check(doc.RootElement.GetProperty("joints").GetArrayLength() == SeatedPuppet.Plan.Joints.Count, "plan joints mismatch");
        }),

        ("hamr non-finite float overflow and MoveTo target fail closed without crashing", () =>
        {
            using var session = new SandboxSession();
            session.LoadScene(SandboxPresets.PainBoxChamber());
            session.Play();
            using var host = new BadDayHamrHost(session, seed: 1, sceneName: "Pain Box Chamber", ownsSession: false);

            host.ApplyDevOp(new HamrDevOp { CustomOp = "spawn_prop", CustomPayload = "{\"id\":\"p1\",\"position\":[1e40,0,0]}" });
            Check(session.Entities.All(e => e.Id != "p1"), "spawn_prop with 1e40 position must fail closed");

            host.ApplyDevOp(new HamrDevOp { CustomOp = "spawn_prop", CustomPayload = "{\"id\":\"p1\",\"position\":[1.5,1.0,0.0]}" });
            Check(session.Entities.Any(e => e.Id == "p1"), "valid spawn_prop should succeed");

            host.ApplyDevOp(new HamrDevOp { CustomOp = "set_transform", CustomPayload = "{\"id\":\"p1\",\"position\":[1e40,0,0]}" });
            host.ApplyDevOp(new HamrDevOp { CustomOp = "set_transform", CustomPayload = "{\"id\":\"p1\",\"position\":[1.5,1.0,0.0],\"rotation\":[0,0,0,1e40]}" });
            host.ApplyDevOp(new HamrDevOp { CustomOp = "poke", CustomPayload = "{\"id\":\"p1\",\"impulse\":[1e40,0,0]}" });
            host.ApplyDevOp(new HamrDevOp { CustomOp = "spawn_emitter", CustomPayload = "{\"id\":\"em_bad\",\"radius\":1e40}" });
            Check(session.Entities.All(e => e.Id != "em_bad"), "spawn_emitter with 1e40 radius must fail closed");

            host.ApplyDevOp(new HamrDevOp { CustomOp = "begin_grab", CustomPayload = "{\"id\":\"fella-1\"}" });
            host.ApplyDevOp(new HamrDevOp { CustomOp = "move_grab", CustomPayload = "{\"point\":[1e40,0,0]}" });

            var events = new List<string>();
            host.DrainEvents(events);
            Check(events.Count(e => e.StartsWith("custom_op_error:", StringComparison.Ordinal)) == 6,
                $"expected 6 custom_op_error events, got: {string.Join(" | ", events)}");
            Check(events.All(e => e.Contains("finite", StringComparison.OrdinalIgnoreCase)),
                $"expected finite-number errors, got: {string.Join(" | ", events)}");

            var infFb = host.Execute(TacticalIntent.MoveTo(new System.Numerics.Vector3(float.PositiveInfinity, 0f, 0f)));
            Check(infFb.Status == EinheriIntentStatus.Blocked && infFb.FailureReason == EinheriFailureReason.InvalidTarget,
                "MoveTo with PositiveInfinity must fail closed as Blocked/InvalidTarget");
            var nanFb = host.Execute(TacticalIntent.MoveTo(new System.Numerics.Vector3(float.NaN, 0f, 0f)));
            Check(nanFb.Status == EinheriIntentStatus.Blocked && nanFb.FailureReason == EinheriFailureReason.InvalidTarget,
                "MoveTo with NaN must fail closed as Blocked/InvalidTarget");

            // Subsequent ticks must step Box3DSoa cleanly without crashing.
            long tickBefore = session.TickIndex;
            var holdFb = host.Execute(TacticalIntent.Hold());
            Check(holdFb.Status == EinheriIntentStatus.Completed, "Hold after rejected non-finite ops should complete");
            Check(session.TickIndex == tickBefore + 1, "TickIndex should advance cleanly after rejected non-finite ops");
        }),

        ("hamr wound on non-Fella prop fails closed cleanly without OOB", () =>
        {
            using var session = new SandboxSession();
            session.LoadScene(SandboxPresets.EmptyFloor());
            session.Play();
            using var host = new BadDayHamrHost(session, seed: 1, sceneName: "Empty Floor", ownsSession: false);

            host.ApplyDevOp(new HamrDevOp { CustomOp = "spawn_prop", CustomPayload = "{\"id\":\"p1\",\"position\":[0,1,0]}" });
            host.ApplyDevOp(new HamrDevOp { CustomOp = "wound", CustomPayload = "{\"id\":\"p1\"}" });

            host.SyncPauseState(true);
            var events = new List<string>();
            host.DrainEvents(events);
            Check(events.Any(e => e.Contains("wound requires a Fella entity", StringComparison.Ordinal)),
                $"expected clean non-Fella refusal, got: {string.Join(" | ", events)}");
            Check(events.All(e => !e.Contains("Index was out of range", StringComparison.Ordinal)),
                $"unexpected OOB exception in events: {string.Join(" | ", events)}");

            string bdsLine = events.First(x => x.StartsWith("bds_state:", StringComparison.Ordinal));
            using var bdsDoc = JsonDocument.Parse(bdsLine["bds_state:".Length..]);
            var lastRes = bdsDoc.RootElement.GetProperty("last_action_result");
            Check(!lastRes.GetProperty("ok").GetBoolean(), "expected last_action_result.ok=false");
            Check(lastRes.GetProperty("message").GetString()!.Contains("wound requires a Fella entity", StringComparison.Ordinal),
                "expected clean message in last_action_result");

            host.ApplyDevOp(new HamrDevOp { CustomOp = "wound", CustomPayload = "{\"id\":\"p1\",\"point\":[0,1,0]}" });
            events.Clear();
            host.DrainEvents(events);
            Check(events.Any(e => e.Contains("wound requires a Fella entity", StringComparison.Ordinal)),
                "expected clean non-Fella refusal even with explicit point");
        }),

        ("p16 pain guarding: 1.5 m drop on Passive and Office recovers without floor-thrash loop", () =>
        {
            float sin45 = MathF.Sin(MathF.PI / 4f);
            float cos45 = MathF.Cos(MathF.PI / 4f);
            foreach (var brain in new[] { FellaBrainKind.Passive, FellaBrainKind.Office })
            {
                foreach (var (poseLabel, tilted) in new[] { ("upright", false), ("tilted", true) })
                {
                    using var s = new SandboxSession();
                    var fella = s.SpawnFella((0f, 1.5f, 0f), brain, restrained: false);
                    if (tilted) s.SetEntityTransform(fella, (0f, 1.5f, 0f), (sin45, 0f, 0f, cos45));
                    s.Play();
                    int stoodTick = -1;
                    float minAfterStood = float.MaxValue;
                    for (int t = 0; t < 2600; t++)
                    {
                        s.Step();
                        var st = s.GetFellaState(fella)!.Value;
                        var (pTilt, _, _) = MeasureTilts(s, fella);
                        if (stoodTick < 0 && t > 60 && st.Pelvis.Y >= 0.90f && pTilt < 25f)
                            stoodTick = t;
                        else if (stoodTick >= 0 && st.Pelvis.Y < minAfterStood)
                            minAfterStood = st.Pelvis.Y;
                        if (stoodTick >= 0 && t >= stoodTick + 240)
                            break;
                    }
                    var endSt = s.GetFellaState(fella)!.Value;
                    var (endPTilt, _, _) = MeasureTilts(s, fella);
                    Console.WriteLine($"  p16 1.5m drop ({brain}, {poseLabel}): stoodTick={stoodTick}, minAfter={minAfterStood:F3}, endY={endSt.Pelvis.Y:F2}, pTilt={endPTilt:F1}, goal={endSt.GoalId}");
                    Check(stoodTick >= 0, $"{brain} {poseLabel} 1.5 m drop remained trapped instead of standing");
                    Check(minAfterStood >= 0.85f && endSt.Pelvis.Y >= 0.90f && endPTilt < 25f,
                        $"{brain} {poseLabel} 1.5 m drop did not stay upright (minAfter={minAfterStood:F3}, endY={endSt.Pelvis.Y:F2}, pTilt={endPTilt:F1})");
                }
            }
        }),

        ("p16 pain guarding: unwounded PainBox lucid exit stands up cleanly; stay-in until WillBroken or low Consciousness resumes thrashing", () =>
        {
            var fellasField = typeof(SandboxSession).GetField("_fellas", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var physPlan = Lodur.PhysiologyPlans.Humanoid();
            int bruiseIdx = physPlan.AfflictionIndex("Bruise");
            int headPart = SeatedPuppet.Plan.PartIndex("Head");
            int brainLayer = physPlan.Parts[physPlan.Resolve(SeatedPuppet.Plan)[headPart]].Tissues.ToList().FindIndex(t => t.Label == "Brain");

            // 1. Lucid exit from unwounded PainBox: guards out of floor-slap thrash and stands upright cleanly.
            foreach (var brain in new[] { FellaBrainKind.Passive, FellaBrainKind.Office })
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), brain, restrained: false);
                var pb = s.SpawnPainBox((0f, 1.0f, 0f), (1.2f, 2.2f, 1.2f), intensity: 0.45, rampSeconds: 0.0);
                s.Play();
                bool sawThrash = false, sawGuard = false;
                for (int t = 0; t < 480; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    if (st.GoalId == "thrash" || st.GoalId == OfficeBrain.PainThrashId) sawThrash = true;
                    if (st.PainGuarding) { sawGuard = true; break; }
                }
                s.RemoveEntity(pb);
                int stoodTick = -1;
                float minAfter = float.MaxValue;
                for (int t = 0; t < 1800; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    if (st.PainGuarding) sawGuard = true;
                    var (pTilt, _, _) = MeasureTilts(s, fella);
                    if (stoodTick < 0 && st.Pelvis.Y >= 0.90f && pTilt < 25f)
                        stoodTick = t;
                    else if (stoodTick >= 0 && st.Pelvis.Y < minAfter)
                        minAfter = st.Pelvis.Y;
                    if (stoodTick >= 0 && t >= stoodTick + 240)
                        break;
                }
                var endSt = s.GetFellaState(fella)!.Value;
                var (endPTilt, _, _) = MeasureTilts(s, fella);
                Console.WriteLine($"  p16 PainBox lucid exit ({brain}): thrash={sawThrash}, guard={sawGuard}, stoodTick={stoodTick}, minAfter={minAfter:F3}, endY={endSt.Pelvis.Y:F2}, endPain={endSt.Pain:F3}, endGuard={endSt.PainGuarding}");
                Check(sawThrash && sawGuard, $"{brain} unwounded PainBox lucid exit did not enter thrash and latch PainGuarding (thrash={sawThrash}, guard={sawGuard})");
                Check(stoodTick >= 0 && minAfter >= 0.85f && endSt.Pelvis.Y >= 0.90f && endPTilt < 25f,
                    $"{brain} unwounded PainBox lucid exit did not stand upright cleanly (stoodTick={stoodTick}, endY={endSt.Pelvis.Y:F2}, pTilt={endPTilt:F1})");
            }

            // 2. Stay inside unwounded PainBox until WillBroken / Will <= GuardMinWill: clears PainGuarding and resumes thrashing.
            foreach (var brain in new[] { FellaBrainKind.Passive, FellaBrainKind.Office })
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), brain, restrained: false);
                s.SpawnPainBox((0f, 1.0f, 0f), (1.4f, 2.2f, 1.4f), intensity: 1.5, rampSeconds: 0.0);
                s.Play();
                bool sawMindless = false;
                bool thrashingWhileMindless = false;
                for (int t = 0; t < 1800; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    if (st.WillBroken || st.Will <= 0.30)
                    {
                        sawMindless = true;
                        Check(!st.PainGuarding, $"{brain} PainGuarding stayed true in mindless state (WillBroken={st.WillBroken}, Will={st.Will:F3})");
                        if (st.GoalId == "thrash" || st.GoalId == OfficeBrain.PainThrashId)
                            thrashingWhileMindless = true;
                    }
                }
                Console.WriteLine($"  p16 PainBox mindless stay-in ({brain}): sawMindless={sawMindless}, thrashingWhileMindless={thrashingWhileMindless}");
                Check(sawMindless && thrashingWhileMindless, $"{brain} did not keep/resume thrashing when mindless inside PainBox");
            }

            // 3. Low-Consciousness (<= 0.30 GuardMinWill, > 0.25 KO) bypasses PainGuarding through floor hits.
            foreach (var brain in new[] { FellaBrainKind.Passive, FellaBrainKind.Office })
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), brain, restrained: false);
                s.Play();
                for (int t = 0; t < 60; t++) s.Step();
                var fellasObj = fellasField.GetValue(s)!;
                var args = new object?[] { fella, null };
                fellasObj.GetType().GetMethod("TryGetValue")!.Invoke(fellasObj, args);
                var phys = (Lodur.Physiology)args[1]!.GetType().GetField("Physiology")!.GetValue(args[1]!)!;
                phys.Afflict(bruiseIdx, headPart, brainLayer, 7.1); // Consciousness -> 0.29 <= 0.30
                s.SpawnPainBox((0f, 1.0f, 0f), (1.4f, 2.2f, 1.4f), intensity: 0.55, rampSeconds: 0.0);
                bool sawThrash = false;
                for (int t = 0; t < 360; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    Check(!st.PainGuarding, $"{brain} low-Consciousness Fella latched PainGuarding (Consc={st.Consciousness:F3}, Will={st.Will:F3})");
                    if (st.GoalId == "thrash" || st.GoalId == OfficeBrain.PainThrashId) sawThrash = true;
                }
                Console.WriteLine($"  p16 low-Consciousness bypass ({brain}): sawThrash={sawThrash}");
                Check(sawThrash, $"{brain} low-Consciousness Fella did not enter thrash");
            }
        }),

        ("p17 get-up matrix: 1.5m drops, crate-edge, tilted platform, crate knockback, head+foot poke, and Office/Chamber recovery", () =>
        {
            var fellasField = typeof(SandboxSession).GetField("_fellas", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");
            int head = SeatedPuppet.Plan.PartIndex("Head");
            int footL = SeatedPuppet.Plan.PartIndex("Foot", Lodur.Side.Left);

            static void VerifyRecovery(string label, SandboxSession s, string fella, int pelvisPart, int maxTicksAfterStart = 720, bool allowUntuck = false)
            {
                int pLane = PartLane(s, fella, pelvisPart);
                var fellasObj = typeof(SandboxSession).GetField("_fellas", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(s)!;
                var args = new object?[] { fella, null };
                fellasObj.GetType().GetMethod("TryGetValue")!.Invoke(fellasObj, args);
                var bal = (FellaBalanceState)args[1]!.GetType().GetField("Balance")!.GetValue(args[1]!)!;

                int stoodTick = -1;
                int awakeTick = -1;
                float maxVy = 0f;
                int rollTuckAborts = 0;
                int untuckTicks = 0;
                int nonThrashUntucks = 0;
                var prevMode = bal.Mode;

                for (int t = 0; t < maxTicksAfterStart + 600; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    if (bal.Mode == BalanceMode.Untuck)
                    {
                        untuckTicks++;
                        if (prevMode != BalanceMode.Untuck &&
                            st.GoalId != OfficeBrain.ThrashId && st.GoalId != OfficeBrain.PainThrashId && st.GoalId != "air-thrash")
                            nonThrashUntucks++;
                        if (prevMode == BalanceMode.RollTuck) rollTuckAborts++;
                    }
                    prevMode = bal.Mode;

                    if (awakeTick < 0 && st.Consciousness > 0.30 &&
                        st.GoalId != OfficeBrain.ThrashId && st.GoalId != OfficeBrain.PainThrashId && st.GoalId != "thrash")
                        awakeTick = t;

                    float vy = s.View.VelocityY[pLane];
                    if (vy > maxVy) maxVy = vy;

                    var (pTilt, _, _) = MeasureTilts(s, fella);
                    if (stoodTick < 0 && st.Pelvis.Y >= 0.90f && pTilt < 25f)
                        stoodTick = t;
                    else if (stoodTick >= 0 && st.Pelvis.Y < 0.70f)
                        stoodTick = -1; // reset if slipped off crate edge and re-recovering
                    if (stoodTick >= 0 && t >= stoodTick + 180)
                        break;
                }

                var endSt = s.GetFellaState(fella)!.Value;
                var (endPTilt, _, _) = MeasureTilts(s, fella);
                int postWake = stoodTick >= 0 && awakeTick >= 0 ? Math.Max(0, stoodTick - awakeTick) : -1;
                Console.WriteLine($"  p17 {label}: stoodTick={stoodTick}, postWake={postWake}, maxVy={maxVy:F3}, rollTuckAborts={rollTuckAborts}, untuckTicks={untuckTicks}, nonThrashUntucks={nonThrashUntucks}, endY={endSt.Pelvis.Y:F2}, pTilt={endPTilt:F1}, pain={endSt.Pain:F3}");
                Check(stoodTick >= 0 && postWake >= 0 && postWake < maxTicksAfterStart,
                    $"{label}: failed to stand in < {maxTicksAfterStart} ticks post-wake (stoodTick={stoodTick}, postWake={postWake}, endY={endSt.Pelvis.Y:F2}, pTilt={endPTilt:F1}, goal={endSt.GoalId})");
                Check(maxVy <= 2.0f, $"{label}: exceeded MaxGroundedPelvisVy (maxVy={maxVy:F3})");
                if (!allowUntuck)
                    Check(rollTuckAborts == 0 && untuckTicks == 0, $"{label}: self-aborted via Untuck (rollTuckAborts={rollTuckAborts}, untuckTicks={untuckTicks})");
                else
                    Check(nonThrashUntucks == 0, $"{label}: non-thrash self-aborted via Untuck (nonThrashUntucks={nonThrashUntucks}, untuckTicks={untuckTicks})");
                Check(endSt.Pelvis.Y >= 0.90f && endPTilt < 25f, $"{label}: did not remain upright (endY={endSt.Pelvis.Y:F2}, pTilt={endPTilt:F1})");
            }

            // 1. 1.5m drops: prone, supine, side, upside-down
            float s45 = MathF.Sin(MathF.PI / 4f), c45 = MathF.Cos(MathF.PI / 4f);
            foreach (var (label, rot) in new (string, (float, float, float, float))[]
            {
                ("drop-prone-1.5m", (s45, 0f, 0f, c45)),
                ("drop-supine-1.5m", (-s45, 0f, 0f, c45)),
                ("drop-side-1.5m", (0f, 0f, s45, c45)),
                ("drop-upside-down-1.5m", (1f, 0f, 0f, 0f)),
            })
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 1.5f, 0f), FellaBrainKind.Office, restrained: false);
                s.SetEntityTransform(fella, (0f, 1.5f, 0f), rot);
                s.Play();
                // Wait until landed before measuring post-wake standup
                for (int t = 0; t < 180; t++) s.Step();
                VerifyRecovery(label, s, fella, pelvis, maxTicksAfterStart: 720, allowUntuck: label == "drop-upside-down-1.5m");
            }

            // 2. Crate-edge + tilted static platform (OBB DetectSupport)
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0.45f, 0f), FellaBrainKind.Office, restrained: false);
                s.SetEntityTransform(fella, (0f, 0.45f, 0f), (s45, 0f, 0f, c45));
                s.SpawnProp(SandboxPropShape.Box, (0f, 0.25f, 0.35f), (0.35f, 0.25f, 0.35f), density: 400f, frozen: false);
                s.Play();
                for (int t = 0; t < 90; t++) s.Step();
                VerifyRecovery("crate-edge", s, fella, pelvis, maxTicksAfterStart: 960, allowUntuck: false);
            }
            {
                using var s = new SandboxSession();
                float tiltRad = 18f * MathF.PI / 180f;
                var platRot = (0f, 0f, MathF.Sin(tiltRad * 0.5f), MathF.Cos(tiltRad * 0.5f));
                var plat = s.SpawnProp(SandboxPropShape.Box, (0f, 0.45f, 0f), (1.20f, 0.12f, 1.20f), density: 1000f, frozen: true);
                s.SetEntityTransform(plat, (0f, 0.45f, 0f), platRot);
                var fella = s.SpawnFella((0f, 0.85f, 0f), FellaBrainKind.Passive, restrained: false);
                s.SetEntityTransform(fella, (0f, 0.85f, 0f), (-s45, 0f, 0f, c45));
                s.Play();
                for (int t = 0; t < 90; t++) s.Step();
                VerifyRecovery("tilted-platform-18deg", s, fella, pelvis, maxTicksAfterStart: 960, allowUntuck: false);
            }
            {
                using var s = new SandboxSession();
                float t14 = 14f * MathF.PI / 180f;
                float st = MathF.Sin(t14 * 0.5f), ct = MathF.Cos(t14 * 0.5f);
                // 2-axis 14deg X + 14deg Z platform -> slides/rolls off edge to floor and recovers
                var platRot = (st * ct, -st * st, ct * st, ct * ct);
                var plat = s.SpawnProp(SandboxPropShape.Box, (0f, 0.45f, 0f), (0.65f, 0.12f, 0.65f), density: 1000f, frozen: true);
                s.SetEntityTransform(plat, (0f, 0.45f, 0f), platRot);
                var fella = s.SpawnFella((-0.52f, 0.85f, 0.52f), FellaBrainKind.Passive, restrained: false);
                s.SetEntityTransform(fella, (-0.52f, 0.85f, 0.52f), (-s45, 0f, 0f, c45));
                s.Play();
                var fellasObj = fellasField.GetValue(s)!;
                var args = new object?[] { fella, null };
                fellasObj.GetType().GetMethod("TryGetValue")!.Invoke(fellasObj, args);
                var fbal = (FellaBalanceState)args[1]!.GetType().GetField("Balance")!.GetValue(args[1]!)!;
                // Wait until Fella has fallen onto the floor and settled out of any airborne Untuck before measuring floor recovery
                for (int t = 0; t < 360; t++)
                {
                    s.Step();
                    if (t >= 180 && s.GetFellaState(fella)!.Value.Pelvis.Y < 0.30f && fbal.Mode != BalanceMode.Untuck) break;
                }
                VerifyRecovery("tilted-platform-2axis-14deg", s, fella, pelvis, maxTicksAfterStart: 1200, allowUntuck: false);
            }

            // 3. Crate knockback across Office & Passive (verifies PainDecay=0.25 prevents 16-20s thrash lock)
            foreach (var brain in new[] { FellaBrainKind.Office, FellaBrainKind.Passive })
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), brain, restrained: false);
                var crate = s.SpawnProp(SandboxPropShape.Box, (0f, 1.15f, -1.3f), (0.25f, 0.25f, 0.25f), density: 400f, frozen: false);
                s.Play();
                for (int t = 0; t < 90; t++) s.Step();
                var cPos = s.Entities.First(e => e.Id == crate);
                s.BeginGrab(crate, -1, new BodyPoint(cPos.X, cPos.Y, cPos.Z), stiffness: 24f, damping: 0.9f, maxForce: 4000f);
                for (int t = 0; t < 36; t++)
                {
                    s.MoveGrab(new BodyPoint(0f, 1.15f, 0.1f));
                    s.Step();
                }
                s.EndGrab();
                for (int t = 0; t < 120; t++) s.Step();
                VerifyRecovery($"crate-knockback-{brain}", s, fella, pelvis, maxTicksAfterStart: 960, allowUntuck: false);
            }

            // 4. Head + Foot poke knockdown
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Office, restrained: false);
                s.Play();
                for (int t = 0; t < 120; t++) s.Step();
                s.Poke(fella, head, PartPose(s, fella, head).Pos, new BodyPoint(0f, 0f, -140f));
                s.Poke(fella, footL, PartPose(s, fella, footL).Pos, new BodyPoint(0f, 40f, 160f));
                for (int t = 0; t < 120; t++) s.Step();
                Check(s.GetFellaState(fella)!.Value.Pelvis.Y < 0.75f, "head+foot poke did not knock Fella down");
                VerifyRecovery("head+foot-poke", s, fella, pelvis, maxTicksAfterStart: 720, allowUntuck: false);
            }

            // 5. PainBoxChamber release@0 & release@600 and Office release@0 & release@600
            foreach (var brain in new[] { FellaBrainKind.Chamber, FellaBrainKind.Office })
            {
                foreach (int releaseTick in new[] { 0, 600 })
                {
                    using var s = new SandboxSession();
                    var fella = s.SpawnFella((0f, 0f, 0f), brain, restrained: true);
                    s.SpawnPainBox((0f, 1.0f, 0f), (1.4f, 2.2f, 1.4f), intensity: 1.0, rampSeconds: 0.0);
                    s.Play();
                    for (int t = 0; t < releaseTick; t++) s.Step();
                    s.ReleaseFellaRestraints(fella);
                    // Step out of PainBox if moving or deactivate box after release so Fella can recover
                    for (int t = 0; t < 180; t++) s.Step();
                    foreach (var ent in s.Entities)
                    {
                        if (ent.Kind == SandboxEntityKind.PainBox)
                            s.SetPainBoxIntensity(ent.Id, 0.0);
                    }
                    VerifyRecovery($"{brain}-release@{releaseTick}", s, fella, pelvis, maxTicksAfterStart: 960, allowUntuck: false);
                }
            }
        }),

        ("p17 pull-sever matrix: Frozen(Pelvis) limb/head/1-leg-lost pulls and hard free yank sever via Physiology while gentle pickup stays safe", () =>
        {
            int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");
            int palmL = SeatedPuppet.Plan.PartIndex("Palm", Lodur.Side.Left);
            int upperArmL = SeatedPuppet.Plan.PartIndex("UpperArm", Lodur.Side.Left);
            int lowerArmL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
            int footL = SeatedPuppet.Plan.PartIndex("Foot", Lodur.Side.Left);
            int thighL = SeatedPuppet.Plan.PartIndex("Thigh", Lodur.Side.Left);
            int head = SeatedPuppet.Plan.PartIndex("Head");

            int wristL = SeatedPuppet.Plan.JointIndex("Wrist", Lodur.Side.Left);
            int shoulderL = SeatedPuppet.Plan.JointIndex("Shoulder", Lodur.Side.Left);
            int elbowL = SeatedPuppet.Plan.JointIndex("Elbow", Lodur.Side.Left);
            int ankleL = SeatedPuppet.Plan.JointIndex("Ankle", Lodur.Side.Left);
            int hipL = SeatedPuppet.Plan.JointIndex("Hip", Lodur.Side.Left);
            int neckJ = SeatedPuppet.Plan.JointIndex("Neck");
            int spineJ = SeatedPuppet.Plan.JointIndex("Spine");

            static double MaxBloodSpeed(SandboxSession s)
            {
                double maxSpd = 0.0;
                var v = s.View;
                for (int i = 0; i < v.ParticleCount; i++)
                {
                    if (v.ParticleLive[i] == 0u) continue;
                    double spd = Math.Sqrt(v.ParticleVx[i] * v.ParticleVx[i] + v.ParticleVy[i] * v.ParticleVy[i] + v.ParticleVz[i] * v.ParticleVz[i]);
                    if (spd > maxSpd) maxSpd = spd;
                }
                return maxSpd;
            }

            static string? CheckPullSever(string label, int part, uint expectedMask, float pullDist, bool freezePelvis, bool preSeverLeg = false, bool checkSpineIntact = false, float dy = 0.35f)
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                if (freezePelvis) s.SetEntityFrozen(fella, true);
                s.Play();
                for (int t = 0; t < 30; t++) s.Step();
                if (preSeverLeg)
                {
                    int thigh = SeatedPuppet.Plan.PartIndex("Thigh", Lodur.Side.Left);
                    var tp = PartPose(s, fella, thigh).Pos;
                    s.Wound(fella, thigh, tp, new BodyPoint(1f, 0f, 0f), new WoundTool(0.05, 220.0));
                    for (int t = 0; t < 15; t++) s.Step();
                }

                var start = PartPose(s, fella, part).Pos;
                s.BeginGrab(fella, part, start);
                double maxDropSpd = 0.0;
                double maxJForce = 0.0;
                uint mask = 0u;
                for (int t = 0; t < 240; t++)
                {
                    float u = MathF.Min(1f, (t + 1) / 45f);
                    s.MoveGrab(new BodyPoint(start.X + pullDist * u, start.Y + dy * u, start.Z));
                    s.Step();
                    var vv = s.View;
                    for (int ji = 0; ji < SeatedPuppet.Plan.Joints.Count; ji++)
                    {
                        float jfx = vv.JointConstraintForceX[ji];
                        float jfy = vv.JointConstraintForceY[ji];
                        float jfz = vv.JointConstraintForceZ[ji];
                        double jf = Math.Sqrt(jfx * jfx + jfy * jfy + jfz * jfz);
                        if (jf > maxJForce) maxJForce = jf;
                    }
                    maxDropSpd = Math.Max(maxDropSpd, MaxBloodSpeed(s));
                    mask = s.SeveredJointMask(fella);
                    if ((mask & expectedMask) != 0u) break;
                }
                s.EndGrab();
                for (int t = 0; t < 60; t++)
                {
                    s.Step();
                    maxDropSpd = Math.Max(maxDropSpd, MaxBloodSpeed(s));
                }
                mask = s.SeveredJointMask(fella);
                Console.WriteLine($"  p17 pull-sever {label}: mask=0x{mask:X}, maxJForce={maxJForce:F1} N, maxDropSpd={maxDropSpd:F2} m/s");
                if ((mask & expectedMask) == 0u)
                    return $"{label}: expected joint mask 0x{expectedMask:X} to sever (got 0x{mask:X}, maxJForce={maxJForce:F1} N)";
                if (checkSpineIntact)
                {
                    int spJ = SeatedPuppet.Plan.JointIndex("Spine");
                    if ((mask & (1u << spJ)) != 0u) return $"{label}: erroneously snapped Spine (mask=0x{mask:X})";
                }
                if (maxDropSpd > 12.0) return $"{label}: blood drop exceeded 12.0 m/s ({maxDropSpd:F2} m/s)";
                return null;
            }

            var failures = new List<string>();
            void TryPull(string label, int part, uint expectedMask, float pullDist, bool freezePelvis, bool preSeverLeg = false, bool checkSpineIntact = false, float dy = 0.35f)
            {
                if (CheckPullSever(label, part, expectedMask, pullDist, freezePelvis, preSeverLeg, checkSpineIntact, dy) is { } err)
                    failures.Add(err);
            }

            // Frozen(Pelvis) matrix
            TryPull("Frozen Palm.L 1.2m", palmL, (1u << wristL) | (1u << elbowL) | (1u << shoulderL), 1.2f, freezePelvis: true);
            TryPull("Frozen Palm.L 1.5m", palmL, (1u << wristL) | (1u << elbowL) | (1u << shoulderL), 1.5f, freezePelvis: true);
            TryPull("Frozen UpperArm.L", upperArmL, 1u << shoulderL, 1.5f, freezePelvis: true, checkSpineIntact: true);
            TryPull("Frozen LowerArm.L", lowerArmL, (1u << elbowL) | (1u << shoulderL), 1.5f, freezePelvis: true);
            TryPull("Frozen Foot.L", footL, (1u << ankleL) | (1u << SeatedPuppet.Plan.JointIndex("Knee", Lodur.Side.Left)) | (1u << hipL), 1.5f, freezePelvis: true);
            TryPull("Frozen Head", head, (1u << neckJ) | (1u << spineJ), 1.5f, freezePelvis: true);

            // 1-leg-lost Head & UpperArm.L
            TryPull("1-leg-lost Head", head, (1u << neckJ) | (1u << spineJ), 1.8f, freezePelvis: true, preSeverLeg: true);
            TryPull("1-leg-lost UpperArm.L", upperArmL, 1u << shoulderL, 1.8f, freezePelvis: true, preSeverLeg: true, checkSpineIntact: true);

            // Hard free limb yank (unfrozen)
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.Play();
                for (int t = 0; t < 30; t++) s.Step();
                var start = PartPose(s, fella, upperArmL).Pos;
                s.BeginGrab(fella, upperArmL, start);
                uint mask = 0u;
                for (int t = 0; t < 180; t++)
                {
                    // Rapid violent whip yank
                    float x = start.X + 4.0f * MathF.Min(1f, (t + 1) / 20f);
                    s.MoveGrab(new BodyPoint(x, start.Y + 0.8f, start.Z));
                    s.Step();
                    mask = s.SeveredJointMask(fella);
                    if ((mask & (1u << shoulderL)) != 0u) break;
                }
                s.EndGrab();
                Console.WriteLine($"  p17 hard free UpperArm.L yank: mask=0x{mask:X}");
                if ((mask & (1u << shoulderL)) == 0u)
                    failures.Add($"hard free UpperArm.L yank did not sever Shoulder.L (mask=0x{mask:X})");
            }
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.Play();
                for (int t = 0; t < 30; t++) s.Step();
                var start = PartPose(s, fella, palmL).Pos;
                s.BeginGrab(fella, palmL, start);
                uint mask = 0u;
                for (int t = 0; t < 180; t++)
                {
                    float x = start.X + 4.0f * MathF.Min(1f, (t + 1) / 20f);
                    s.MoveGrab(new BodyPoint(x, start.Y + 0.8f, start.Z));
                    s.Step();
                    mask = s.SeveredJointMask(fella);
                    if ((mask & ((1u << wristL) | (1u << elbowL) | (1u << shoulderL))) != 0u) break;
                }
                s.EndGrab();
                Console.WriteLine($"  p17 hard free Palm.L yank: mask=0x{mask:X}");
                if ((mask & ((1u << wristL) | (1u << elbowL) | (1u << shoulderL))) == 0u)
                    failures.Add($"hard free Palm.L yank did not sever arm joint (mask=0x{mask:X})");
            }
            Check(failures.Count == 0, string.Join(" | ", failures));

            // Gentle Palm.L pickup: zero pull pain and intact joints
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.Play();
                for (int t = 0; t < 60; t++) s.Step();
                var start = PartPose(s, fella, palmL).Pos;
                s.BeginGrab(fella, palmL, start);
                double maxPain = 0.0;
                for (int t = 0; t < 90; t++)
                {
                    float u = (t + 1) / 90f;
                    s.MoveGrab(new BodyPoint(start.X, start.Y + 0.45f * u, start.Z));
                    s.Step();
                    maxPain = Math.Max(maxPain, s.GetFellaState(fella)!.Value.Pain);
                }
                s.EndGrab();
                Console.WriteLine($"  p17 gentle Palm.L lift: maxPain={maxPain:F4}, mask=0x{s.SeveredJointMask(fella):X}");
                Check(maxPain < 0.15, $"gentle Palm.L pickup caused excessive pain ({maxPain:F4})");
                Check(s.SeveredJointMask(fella) == 0u, "gentle Palm.L pickup severed a joint");
            }
        }),

        ("p17 clotting-stroke: unwounded Clotting -> Stroke (~8.5s), un-stepped bleed -> Clotting no stroke, 2nd overdose -> Stroke, 0-alloc", () =>
        {
            // 1. Unwounded Clotting -> Stroke -> DeathCause.Stroke at ~8.5s
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Office, restrained: false);
                s.Play();
                for (int t = 0; t < 30; t++) s.Step();
                Check(s.InjectClotting(fella, out bool causedStroke) && causedStroke, "unwounded InjectClotting must trigger Stroke");
                var st0 = s.GetFellaState(fella)!.Value;
                Check(st0.Stroking && st0.Clotting == 0.0, $"expected Stroking=true and Clotting=0 (Stroking={st0.Stroking}, Clot={st0.Clotting})");

                // 0-alloc steady state while Stroking (before death)
                var evBuf = new SandboxEvent[16];
                for (int t = 0; t < 60; t++)
                {
                    s.Step();
                    s.DrainEvents(evBuf);
                }
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int t = 0; t < 300; t++)
                {
                    s.Step();
                    s.DrainEvents(evBuf);
                }
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Console.WriteLine($"  p17 Stroke 300 ticks allocated: {allocated} bytes");
                Check(allocated == 0, $"Stroke tick loop allocated {allocated} bytes");

                int diedTick = -1;
                for (int t = 390; t < 1200; t++)
                {
                    s.Step();
                    if (s.GetFellaState(fella)!.Value.Dead)
                    {
                        diedTick = t;
                        break;
                    }
                }
                var deadSt = s.GetFellaState(fella)!.Value;
                Console.WriteLine($"  p17 unwounded Stroke died at post-inject ~{diedTick / 120.0:F2}s: Dead={deadSt.Dead}, Cause={deadSt.DeathCause}, Stroking={deadSt.Stroking}");
                Check(deadSt.Dead && deadSt.DeathCause == Lodur.DeathCause.Stroke && !deadSt.Stroking,
                    $"expected DeathCause.Stroke and Stroking=false when dead (dead={deadSt.Dead}, cause={deadSt.DeathCause}, stroking={deadSt.Stroking})");
            }

            // 2. Un-stepped same-tick Wound -> Clotting stops bleed without Stroke; 2nd Clotting after bleed stopped -> Stroke
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                s.Play();
                int torso = SeatedPuppet.Plan.PartIndex("Torso");
                var tp = PartPose(s, fella, torso).Pos;
                s.Wound(fella, torso, new BodyPoint(tp.X, tp.Y, tp.Z + 0.08f), new BodyPoint(0f, 0f, 1f), WoundTool.Knife);
                Check(s.InjectClotting(fella, out bool stroke1) && !stroke1, "same-tick un-stepped Wound -> Clotting must NOT trigger Stroke");
                s.Step();
                var after1 = s.GetFellaState(fella)!.Value;
                Check(!after1.Stroking && after1.Clotting > 0.99, $"expected Clotting active and Stroking=false (Clot={after1.Clotting:F3}, Stroking={after1.Stroking})");

                // 2nd Clotting overdose after bleed is stopped -> triggers Stroke
                Check(s.InjectClotting(fella, out bool stroke2) && stroke2, "2nd Clotting after bleeding stopped must trigger Stroke");
                var after2 = s.GetFellaState(fella)!.Value;
                Check(after2.Stroking, "expected Stroking=true after 2nd Clotting overdose");
            }
        }),

        ("p17 get-up box-removal: removing support under RollTuck and PushUp drops cleanly with zero air-force leak", () =>
        {
            var fellasField = typeof(SandboxSession).GetField("_fellas", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var worldField = typeof(SandboxSession).GetField("_world", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");
            float s45 = MathF.Sin(MathF.PI / 4f), c45 = MathF.Cos(MathF.PI / 4f);

            static float MeasureComVy(SandboxSession s, string fella)
            {
                var v = s.View;
                float totalMass = 0f;
                float weightedVy = 0f;
                for (int i = 0; i < v.Count; i++)
                {
                    if (s.PartOf(v.StableId[i]) is { } info && info.EntityId == fella)
                    {
                        float m = v.Mass[i];
                        totalMass += m;
                        weightedVy += m * v.VelocityY[i];
                    }
                }
                return weightedVy / totalMass;
            }

            foreach (var (label, targetMode, targetPhaseTicks) in new (string, BalanceMode, int)[]
            {
                ("RollTuck@15", BalanceMode.RollTuck, 15),
                ("PushUp@15", BalanceMode.PushUp, 15),
                ("PushUp@45", BalanceMode.PushUp, 45),
            })
            {
                using var s = new SandboxSession();
                var box = s.SpawnProp(SandboxPropShape.Box, (0f, 5.0f, 0f), (1.2f, 0.5f, 1.2f), frozen: true);
                var fella = s.SpawnFella((0f, 5.95f, 0f), FellaBrainKind.Passive, restrained: false);
                s.SetEntityTransform(fella, (0f, 5.95f, 0f), (s45, 0f, 0f, c45));
                int pLane = PartLane(s, fella, pelvis);
                s.Play();

                var world = worldField.GetValue(s)!;
                float gravY = (((float X, float Y, float Z))world.GetType().GetProperty("Gravity")!.GetValue(world)!).Y;
                var fellasObj = fellasField.GetValue(s)!;
                var args = new object?[] { fella, null };
                fellasObj.GetType().GetMethod("TryGetValue")!.Invoke(fellasObj, args);
                var bal = (FellaBalanceState)args[1]!.GetType().GetField("Balance")!.GetValue(args[1]!)!;

                bool reached = false;
                for (int t = 0; t < 600; t++)
                {
                    s.Step();
                    if (bal.Mode == targetMode && bal.PhaseTicks >= targetPhaseTicks)
                    {
                        reached = true;
                        break;
                    }
                }
                Check(reached, $"{label}: did not reach {targetMode} phase {targetPhaseTicks} (mode={bal.Mode}, phase={bal.PhaseTicks})");

                float comVy0 = MeasureComVy(s, fella);
                s.RemoveEntity(box);

                for (int dt = 1; dt <= 36; dt++)
                {
                    s.Step();
                    if (dt == 12 || dt == 24 || dt == 35 || dt == 36)
                    {
                        float comVy = MeasureComVy(s, fella);
                        float expected = comVy0 + gravY * dt / 120f;
                        float pelvisVy = s.View.VelocityY[pLane];
                        Console.WriteLine($"  p17 box-removal {label} dt={dt}: comVy={comVy:F4} (expected={expected:F4}), pelvisVy={pelvisVy:F4}, mode={bal.Mode}");
                        Check(MathF.Abs(comVy - expected) <= 0.005f,
                            $"{label} dt={dt}: air-force leak detected (comVy={comVy:F4}, expected={expected:F4})");
                        if (dt == 36)
                            Check(bal.Mode != BalanceMode.RollTuck && bal.Mode != BalanceMode.PushUp,
                                $"{label} dt=36: did not abort out of {targetMode} after grace timer (mode={bal.Mode})");
                    }
                }
            }
        }),

        ("p18 airway timing: neck rope occlusion drives AirHunger>=0.99 <=15s, KO 10-20s, death 25-45s, release recovers, slack/non-neck stay 0", () =>
        {
            // 1. High-tension neck tether timing on Passive and Chamber
            foreach (var kind in new[] { FellaBrainKind.Passive, FellaBrainKind.Chamber })
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 1.5f, 0f), kind, restrained: false);
                int torso = SeatedPuppet.Plan.PartIndex("Torso");
                var torsoPos = PartPose(s, fella, torso).Pos;
                s.CreateJoint(
                    SandboxJointKind.Rope,
                    fella,
                    torso,
                    null,
                    null,
                    (torsoPos.X, torsoPos.Y + 0.16f, torsoPos.Z),
                    anchorB: (torsoPos.X, torsoPos.Y + 1.16f, torsoPos.Z));
                s.Play();

                double fullOccS = -1.0, airHunger99S = -1.0, koS = -1.0;
                double maxAir = 0.0;
                for (int t = 1; t <= 120 * 60 && !s.GetFellaState(fella)!.Value.Dead; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    double sec = t / (double)Hz;
                    if (st.AirHunger > maxAir) maxAir = st.AirHunger;
                    if (fullOccS < 0.0 && st.Occlusion >= 0.99) fullOccS = sec;
                    if (airHunger99S < 0.0 && st.AirHunger >= 0.99) airHunger99S = sec;
                    if (koS < 0.0 && st.Consciousness <= 0.25) koS = sec;
                }
                var finalSt = s.GetFellaState(fella)!.Value;
                double deathS = s.TickIndex / (double)Hz;
                Console.WriteLine($"  p18 neck occlusion ({kind}): occ1={fullOccS:F2}s, air99={airHunger99S:F2}s (maxAir={maxAir:F4}), ko={koS:F2}s, dead={finalSt.Dead} at {deathS:F2}s ({finalSt.DeathCause})");

                Check(fullOccS >= 0.0 && fullOccS <= 2.0, $"p18 ({kind}): full occlusion took {fullOccS:F2}s");
                Check(airHunger99S >= 0.0 && airHunger99S <= 15.0, $"p18 ({kind}): AirHunger>=0.99 took {airHunger99S:F2}s (expected <=15s)");
                Check(koS >= 10.0 && koS <= 20.0, $"p18 ({kind}): KO (Consciousness<=0.25) at {koS:F2}s (expected 10-20s)");
                Check(finalSt.Dead && finalSt.DeathCause == Lodur.DeathCause.Consciousness && deathS >= 25.0 && deathS <= 45.0,
                    $"p18 ({kind}): death={finalSt.Dead} ({finalSt.DeathCause}) at {deathS:F2}s (expected Consciousness in 25-45s)");
            }

            // 2. Releasing tether after KO but before death clears ExternalOcclusion immediately and recovers AirHunger & Consciousness
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 1.5f, 0f), FellaBrainKind.Passive, restrained: false);
                int torso = SeatedPuppet.Plan.PartIndex("Torso");
                var torsoPos = PartPose(s, fella, torso).Pos;
                string ropeId = s.CreateJoint(
                    SandboxJointKind.Rope,
                    fella,
                    torso,
                    null,
                    null,
                    (torsoPos.X, torsoPos.Y + 0.16f, torsoPos.Z),
                    anchorB: (torsoPos.X, torsoPos.Y + 1.16f, torsoPos.Z));
                s.Play();

                double koAtS = -1.0;
                for (int t = 1; t <= 120 * 25; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    if (st.Consciousness <= 0.25)
                    {
                        koAtS = t / (double)Hz;
                        break;
                    }
                }
                Check(koAtS >= 10.0 && koAtS <= 20.0, $"p18 recovery setup: KO at {koAtS:F2}s");
                var atKo = s.GetFellaState(fella)!.Value;
                Check(!atKo.Dead && atKo.Occlusion >= 0.99 && atKo.AirHunger >= 0.95,
                    $"p18 recovery pre-release: dead={atKo.Dead}, occ={atKo.Occlusion:F3}, air={atKo.AirHunger:F3}");

                Check(s.RemoveJoint(ropeId), "p18 recovery: RemoveJoint failed");
                s.Step();
                var rightAfter = s.GetFellaState(fella)!.Value;
                Check(rightAfter.Occlusion == 0.0, $"p18 recovery: Occlusion not cleared immediately after release ({rightAfter.Occlusion:F4})");

                for (int t = 0; t < 120 * 20; t++) s.Step();
                var recovered = s.GetFellaState(fella)!.Value;
                Console.WriteLine($"  p18 recovery (released at {koAtS:F2}s): post20s dead={recovered.Dead}, occ={recovered.Occlusion:F4}, air={recovered.AirHunger:F4}, consc={recovered.Consciousness:F4}");
                Check(!recovered.Dead && recovered.AirHunger < 0.01 && recovered.Consciousness > 0.95,
                    $"p18 recovery failed: dead={recovered.Dead}, air={recovered.AirHunger:F4}, consc={recovered.Consciousness:F4}");
            }

            // 3. Slack neck tether and non-neck tether produce 0.0 occlusion and 0.0 AirHunger
            {
                using var sSlack = new SandboxSession();
                var fSlack = sSlack.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                int head = SeatedPuppet.Plan.PartIndex("Head");
                var headPos = PartPose(sSlack, fSlack, head).Pos;
                sSlack.CreateJoint(
                    SandboxJointKind.Rope,
                    fSlack,
                    head,
                    null,
                    null,
                    (headPos.X, headPos.Y - 0.05f, headPos.Z),
                    anchorB: (headPos.X, headPos.Y + 0.5f, headPos.Z),
                    restLength: 2.0f);
                sSlack.Play();
                for (int t = 0; t < 120 * 10; t++) sSlack.Step();
                var stSlack = sSlack.GetFellaState(fSlack)!.Value;
                Check(stSlack.Occlusion == 0.0 && stSlack.AirHunger == 0.0,
                    $"p18 slack tether: occ={stSlack.Occlusion:F4}, air={stSlack.AirHunger:F4}");

                using var sNonNeck = new SandboxSession();
                var fNonNeck = sNonNeck.SpawnFella((0f, 1.5f, 0f), FellaBrainKind.Passive, restrained: false);
                int palmL = SeatedPuppet.Plan.PartIndex("Palm", Lodur.Side.Left);
                var palmPos = PartPose(sNonNeck, fNonNeck, palmL).Pos;
                sNonNeck.CreateJoint(
                    SandboxJointKind.Rope,
                    fNonNeck,
                    palmL,
                    null,
                    null,
                    (palmPos.X, palmPos.Y, palmPos.Z),
                    anchorB: (palmPos.X, palmPos.Y + 1.0f, palmPos.Z));
                sNonNeck.Play();
                double maxOcc = 0.0, maxAir = 0.0;
                for (int t = 0; t < 120 * 10; t++)
                {
                    sNonNeck.Step();
                    var st = sNonNeck.GetFellaState(fNonNeck)!.Value;
                    if (st.Occlusion > maxOcc) maxOcc = st.Occlusion;
                    if (st.AirHunger > maxAir) maxAir = st.AirHunger;
                }
                Check(maxOcc == 0.0 && maxAir == 0.0,
                    $"p18 non-neck tether: maxOcc={maxOcc:F4}, maxAir={maxAir:F4}");
            }
        }),

        ("p18 hand-grab balance: holding Palm.L/R at hand height keeps Fella upright; Torso/Pelvis grab yields balance", () =>
        {
            var fellasField = typeof(SandboxSession).GetField("_fellas", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");
            int torso = SeatedPuppet.Plan.PartIndex("Torso");

            static FellaBalanceState GetBalance(SandboxSession s, string fella, System.Reflection.FieldInfo fellasField)
            {
                var fellasObj = fellasField.GetValue(s)!;
                var args = new object?[] { fella, null };
                fellasObj.GetType().GetMethod("TryGetValue")!.Invoke(fellasObj, args);
                return (FellaBalanceState)args[1]!.GetType().GetField("Balance")!.GetValue(args[1]!)!;
            }

            foreach (var side in new[] { Lodur.Side.Left, Lodur.Side.Right })
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.Play();
                for (int t = 0; t < 60; t++) s.Step();

                int palm = SeatedPuppet.Plan.PartIndex("Palm", side);
                var p0 = PartPose(s, fella, palm).Pos;
                s.BeginGrab(fella, palm, p0);

                var bal = GetBalance(s, fella, fellasField);
                float minPelvisY = float.MaxValue;
                float maxTilt = 0f;
                int falls = 0;
                for (int t = 0; t < 360; t++)
                {
                    s.Step();
                    var st = s.GetFellaState(fella)!.Value;
                    var (pTilt, _, _) = MeasureTilts(s, fella);
                    if (st.Pelvis.Y < minPelvisY) minPelvisY = st.Pelvis.Y;
                    if (pTilt > maxTilt) maxTilt = pTilt;
                    if (st.Pelvis.Y < 0.70f) falls++;
                    Check(bal.Mode == BalanceMode.Standing && bal.GroundedTicksRemaining > 0,
                        $"p18 Palm.{side} grab dropped balance (mode={bal.Mode}, grounded={bal.GroundedTicksRemaining}) at tick {t}");
                }
                var evBuf = new SandboxEvent[16];
                s.DrainEvents(evBuf);
                long allocStart = GC.GetAllocatedBytesForCurrentThread();
                for (int t = 0; t < 300; t++)
                {
                    s.Step();
                    s.DrainEvents(evBuf);
                }
                long allocated = GC.GetAllocatedBytesForCurrentThread() - allocStart;
                Console.WriteLine($"  p18 Palm.{side} hold (360t): minY={minPelvisY:F3}, maxTilt={maxTilt:F1} deg, falls={falls}, alloc300t={allocated} B");
                Check(allocated == 0, $"p18 Palm.{side} steady-state grab allocated {allocated} bytes");
                Check(minPelvisY >= 0.95f && maxTilt < 20f && falls == 0,
                    $"p18 Palm.{side} grab did not stay upright (minY={minPelvisY:F3}, maxTilt={maxTilt:F1}, falls={falls})");
                s.EndGrab();
            }

            foreach (var (label, part) in new[] { ("Torso", torso), ("Pelvis", pelvis) })
            {
                using var s = new SandboxSession();
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                s.Play();
                for (int t = 0; t < 60; t++) s.Step();

                var bal = GetBalance(s, fella, fellasField);
                Check(bal.Mode == BalanceMode.Standing && bal.GroundedTicksRemaining > 0,
                    $"p18 {label} pre-grab not standing (mode={bal.Mode}, grounded={bal.GroundedTicksRemaining})");

                var pos = PartPose(s, fella, part).Pos;
                s.BeginGrab(fella, part, pos);
                s.Step();
                Check(bal.GroundedTicksRemaining == 0 && bal.PhaseTicks == 0,
                    $"p18 {label} grab did not yield balance (grounded={bal.GroundedTicksRemaining}, phase={bal.PhaseTicks})");
            }
        }),

        ("p19 blood: tilted plank downhill flow (<16.7 deg) and edge drip onto crate and ground below", () =>
        {
            using var s = new SandboxSession();
            float tiltRad = 15f * MathF.PI / 180f; // shallower than Ymir atan(0.30)=16.7 deg friction freeze
            var plank = s.SpawnProp(
                SandboxPropShape.Box,
                (0f, 0.55f, 0.05f),
                (0.55f, 0.025f, 0.30f),
                frozen: true,
                rotation: (0f, 0f, MathF.Sin(-tiltRad * 0.5f), MathF.Cos(-tiltRad * 0.5f)),
                name: "TiltedPlank");
            var crate = s.SpawnProp(SandboxPropShape.Box, (0.72f, 0.15f, 0.05f), (0.30f, 0.15f, 0.35f), frozen: true, name: "CatchCrate");
            var fella = s.SpawnFella((-0.46f, 0.20f, -0.35f), FellaBrainKind.Passive, restrained: true);
            int armL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
            var ap = PartPose(s, fella, armL).Pos;
            Check(s.Wound(fella, armL, new BodyPoint(ap.X, ap.Y, ap.Z + 0.038f), new BodyPoint(0f, 0f, 1f), WoundTool.Knife),
                "Knife refused on LowerArm.Left");

            ulong plankId = 0, crateId = 0;
            var v0 = s.View;
            for (int b = 0; b < v0.Count; b++)
            {
                var owner = s.PartOf(v0.StableId[b]);
                if (owner is { EntityId: var eid })
                {
                    if (eid == plank) plankId = v0.StableId[b];
                    else if (eid == crate) crateId = v0.StableId[b];
                }
            }
            Check(plankId != 0 && crateId != 0, "Missing plank or crate stableId");

            s.Play();
            bool sawDownhillFlow = false;
            bool sawDrip = false;
            bool sawLowerStain = false;
            float maxPlankX = float.MinValue;
            for (int t = 0; t < 960; t++)
            {
                s.Step();
                foreach (var f in s.BloodFilms)
                {
                    if (f.SupportStableId == plankId)
                    {
                        if (f.Vx > 0.05f) sawDownhillFlow = true;
                        if (f.Lx > maxPlankX) maxPlankX = f.Lx;
                    }
                }
                if (s.BloodDrips.Length > 0) sawDrip = true;
                foreach (var st in s.SurfaceBloodStains)
                {
                    if (st.SupportStableId == crateId || st.SupportStableId == 1)
                        sawLowerStain = true;
                }
            }
            Console.WriteLine($"  p19 tilted plank: maxPlankX={maxPlankX:F3}, flow={sawDownhillFlow}, drip={sawDrip}, lowerStain={sawLowerStain}");
            Check(sawDownhillFlow && maxPlankX > 0.10f, $"blood did not flow downhill on 15 deg plank (flow={sawDownhillFlow}, maxX={maxPlankX:F3})");
            Check(sawDrip, "no BloodDrip detached off tilted plank edge");
            Check(sawLowerStain, "no stain reached Crate or Ground below tilted plank");
        }),

        ("p19 blood: prop-local stains move and rotate with prop, pour when tilted, and clear on RemoveEntity", () =>
        {
            using var s = new SandboxSession();
            var plank = s.SpawnProp(SandboxPropShape.Box, (0f, 0.55f, 0.05f), (0.55f, 0.025f, 0.30f), frozen: true, name: "MovablePlank");
            var fella = s.SpawnFella((-0.21f, 0.20f, -0.35f), FellaBrainKind.Passive, restrained: true);
            int armL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
            var ap = PartPose(s, fella, armL).Pos;
            Check(s.Wound(fella, armL, new BodyPoint(ap.X, ap.Y, ap.Z + 0.038f), new BodyPoint(0f, 0f, 1f), WoundTool.Knife),
                "Knife refused on LowerArm.Left");

            ulong plankId = 0;
            var v0 = s.View;
            for (int b = 0; b < v0.Count; b++)
            {
                if (s.PartOf(v0.StableId[b]) is { EntityId: var eid } && eid == plank) { plankId = v0.StableId[b]; break; }
            }
            Check(plankId != 0, "Missing plank stableId");

            s.Play();
            for (int t = 0; t < 360; t++) s.Step();
            s.RemoveEntity(fella);

            int stainsBefore = 0, filmsBefore = 0;
            float meanLxBefore = 0f;
            foreach (var st in s.SurfaceBloodStains)
                if (st.SupportStableId == plankId) stainsBefore++;
            foreach (var fm in s.BloodFilms)
                if (fm.SupportStableId == plankId) { filmsBefore++; meanLxBefore += fm.Lx; }
            Check(stainsBefore > 0 && filmsBefore > 0, $"plank not stained before move (stains={stainsBefore}, films={filmsBefore})");
            meanLxBefore /= filmsBefore;

            // Translate and tilt 15 deg around Z in Play mode: local stains stay attached and tilt redirects gT downhill (+X)
            float tilt = 15f * MathF.PI / 180f;
            s.SetEntityTransform(plank, (2.0f, 0.85f, -0.5f), (0f, 0f, MathF.Sin(-tilt * 0.5f), MathF.Cos(-tilt * 0.5f)));
            int stainsAfterMove = 0;
            foreach (var st in s.SurfaceBloodStains)
                if (st.SupportStableId == plankId) stainsAfterMove++;
            Check(stainsAfterMove == stainsBefore, $"stains changed across SetEntityTransform ({stainsBefore} -> {stainsAfterMove})");

            bool poured = false;
            float meanLxAfter = meanLxBefore;
            for (int t = 0; t < 240; t++)
            {
                s.Step();
                foreach (var fm in s.BloodFilms)
                    if (fm.SupportStableId == plankId && fm.Vx > 0.05f) poured = true;
            }
            int filmsAfter = 0;
            float sumLx = 0f;
            foreach (var fm in s.BloodFilms)
                if (fm.SupportStableId == plankId) { filmsAfter++; sumLx += fm.Lx; }
            if (filmsAfter > 0) meanLxAfter = sumLx / filmsAfter;
            Check(poured && (filmsAfter == 0 || meanLxAfter > meanLxBefore + 0.05f),
                $"tilted moved plank did not pour pooled blood downhill (poured={poured}, lx {meanLxBefore:F3}->{meanLxAfter:F3}, films={filmsAfter})");

            s.RemoveEntity(plank);
            foreach (var st in s.SurfaceBloodStains)
                Check(st.SupportStableId != plankId, "RemoveEntity left SurfaceBloodStain for removed plank");
            foreach (var fm in s.BloodFilms)
                Check(fm.SupportStableId != plankId, "RemoveEntity left BloodFilmNode for removed plank");
        }),

        ("p19 blood: flat floor organic spread, vertical face streak, sphere underside drip, and Fella >256 mark merge", () =>
        {
            // 1. Flat floor spread
            using (var s = new SandboxSession())
            {
                var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: false);
                int armL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
                var ap = PartPose(s, fella, armL).Pos;
                Check(s.Wound(fella, armL, new BodyPoint(ap.X, ap.Y, ap.Z + 0.04f), new BodyPoint(0f, 0f, 1f), WoundTool.Knife),
                    "Knife refused on LowerArm.Left");
                s.Play();
                for (int t = 0; t < 600; t++) s.Step();
                float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
                int floorNodes = 0;
                foreach (var fm in s.BloodFilms)
                {
                    if (fm.SupportStableId != 1) continue;
                    floorNodes++;
                    minX = MathF.Min(minX, fm.Lx); maxX = MathF.Max(maxX, fm.Lx);
                    minZ = MathF.Min(minZ, fm.Lz); maxZ = MathF.Max(maxZ, fm.Lz);
                }
                Check(floorNodes >= 3 && (maxX - minX > 0.04f || maxZ - minZ > 0.04f),
                    $"flat floor spread too small (nodes={floorNodes}, dx={maxX - minX:F3}, dz={maxZ - minZ:F3})");
            }

            // 2. Vertical box face streak
            using (var s = new SandboxSession())
            {
                var wall = s.SpawnProp(SandboxPropShape.Box, (0.55f, 0.70f, 0f), (0.12f, 0.65f, 0.45f), frozen: true, name: "Wall");
                var fella = s.SpawnFella((0f, 0.30f, 0f), FellaBrainKind.Passive, restrained: true);
                int armL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
                var ap = PartPose(s, fella, armL).Pos;
                Check(s.Wound(fella, armL, new BodyPoint(ap.X + 0.035f, ap.Y, ap.Z), new BodyPoint(1f, 0f, 0f), WoundTool.Knife),
                    "Knife refused on LowerArm.Left toward Wall");
                ulong wallId = 0;
                var v0 = s.View;
                for (int b = 0; b < v0.Count; b++)
                    if (s.PartOf(v0.StableId[b]) is { EntityId: var eid } && eid == wall) { wallId = v0.StableId[b]; break; }
                s.Play();
                float minWallY = float.MaxValue, maxWallY = float.MinValue;
                int wallSideStains = 0;
                for (int t = 0; t < 480; t++) s.Step();
                foreach (var st in s.SurfaceBloodStains)
                {
                    if (st.SupportStableId == wallId && MathF.Abs(st.Nx) > 0.7f)
                    {
                        wallSideStains++;
                        minWallY = MathF.Min(minWallY, st.Ly);
                        maxWallY = MathF.Max(maxWallY, st.Ly);
                    }
                }
                Check(wallSideStains > 0 && maxWallY - minWallY > 0.02f,
                    $"vertical wall side did not streak downward (stains={wallSideStains}, spanY={maxWallY - minWallY:F3})");
            }

            // 3. Sphere curvature wrap and underside drip
            using (var s = new SandboxSession())
            {
                var sphere = s.SpawnProp(SandboxPropShape.Sphere, (0.21f, 0.55f, 0.22f), (0.25f, 0.25f, 0.25f), frozen: true, name: "Heavy Sphere");
                var fella = s.SpawnFella((0f, 0.20f, 0f), FellaBrainKind.Passive, restrained: true);
                int armL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
                var ap = PartPose(s, fella, armL).Pos;
                Check(s.Wound(fella, armL, new BodyPoint(ap.X, ap.Y, ap.Z + 0.038f), new BodyPoint(0f, 0f, 1f), WoundTool.Knife),
                    "Knife refused on LowerArm.Left above Sphere");
                ulong sphereId = 0;
                var v0 = s.View;
                for (int b = 0; b < v0.Count; b++)
                    if (s.PartOf(v0.StableId[b]) is { EntityId: var eid } && eid == sphere) { sphereId = v0.StableId[b]; break; }
                s.Play();
                bool sawSphereStain = false, sawFloorUnderSphere = false;
                for (int t = 0; t < 600; t++) s.Step();
                foreach (var st in s.SurfaceBloodStains)
                {
                    if (st.SupportStableId == sphereId) sawSphereStain = true;
                    if (st.SupportStableId == 1) sawFloorUnderSphere = true;
                }
                Check(sawSphereStain && sawFloorUnderSphere,
                    $"sphere wrap/drip incomplete (sphereStain={sawSphereStain}, floorStain={sawFloorUnderSphere})");
            }

            // 4. Fella >256 mark merge instead of silent drop
            using (var body = new SeatedBody())
            {
                int shinL = SeatedPuppet.Plan.PartIndex("Shin", Lodur.Side.Left);
                int torso = SeatedPuppet.Plan.PartIndex("Torso");
                var bloodField = typeof(SeatedBody).GetField("_blood", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var ragdollField = typeof(SeatedBody).GetField("_ragdoll", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var bloodObj = (Blood)bloodField.GetValue(body)!;
                var ragdollObj = (Lodur.Body.Ymir.Ragdoll)ragdollField.GetValue(body)!;
                var entry = ((System.Collections.IList)typeof(Blood).GetField("_ragdolls", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(bloodObj)!)[0]!;
                var recordStain = typeof(Blood).GetMethod("RecordStain", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

                int parts = SeatedPuppet.Plan.Parts.Count;
                for (int k = 0; k < 270; k++)
                {
                    int p = k % parts;
                    int slot = k / parts;
                    float y = (slot - 7) * 0.06f; // > StainMergeRadius (0.04 m)
                    recordStain.Invoke(bloodObj, new object[] { entry, p, 0f, y, 0.04f, 0.05f, 0.2f });
                }
                Check(body.TryGetStains(out _, out int vBefore, out var marksBefore) && marksBefore.Length == 256,
                    $"expected 256 saturated marks, got {marksBefore.Length}");

                // Add another stain on Shin.Left outside merge radius (distance > 0.04 m from existing Shin.Left marks): must merge into nearest Shin.Left mark rather than drop
                recordStain.Invoke(bloodObj, new object[] { entry, shinL, 0f, 10.0f, 0.04f, 0.06f, 0.4f });
                Check(body.TryGetStains(out _, out int vAfter, out var marksAfter) && vAfter > vBefore && marksAfter.Length == 256,
                    $"257th stain on Shin.Left was silently dropped (v {vBefore}->{vAfter}, len={marksAfter.Length})");
                bool shinGrew = false;
                for (int i = 0; i < marksAfter.Length; i++)
                {
                    if (marksAfter[i].Part == shinL && marksAfter[i].Radius > 0.05f) { shinGrew = true; break; }
                }
                Check(shinGrew, "257th stain on Shin.Left did not merge into nearest same-part mark");
                _ = ragdollObj; _ = torso;
            }
        }),

        ("p19 blood: replay determinism and <1 ms/tick CPU budget", () =>
        {
            static (BloodFilmNode[] Films, SurfaceBloodStain[] Stains, BloodDrip[] Drips) RunSeeded(ulong seed)
            {
                using var s = new SandboxSession();
                s.LoadScene(new SandboxSceneDef { Seed = seed });
                float tilt = 15f * MathF.PI / 180f;
                s.SpawnProp(SandboxPropShape.Box, (0f, 0.55f, 0.05f), (0.55f, 0.025f, 0.30f), frozen: true,
                    rotation: (0f, 0f, MathF.Sin(-tilt * 0.5f), MathF.Cos(-tilt * 0.5f)));
                var f = s.SpawnFella((-0.46f, 0.20f, -0.35f), FellaBrainKind.Passive, restrained: true);
                int armL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
                var ap = PartPose(s, f, armL).Pos;
                s.Wound(f, armL, new BodyPoint(ap.X, ap.Y, ap.Z + 0.038f), new BodyPoint(0f, 0f, 1f), WoundTool.Knife);
                s.Play();
                for (int t = 0; t < 480; t++) s.Step();
                return (s.BloodFilms.ToArray(), s.SurfaceBloodStains.ToArray(), s.BloodDrips.ToArray());
            }

            var a = RunSeeded(424242UL);
            var b = RunSeeded(424242UL);
            Check(a.Films.AsSpan().SequenceEqual(b.Films), "BloodFilms differ across identical seeded runs");
            Check(a.Stains.AsSpan().SequenceEqual(b.Stains), "SurfaceBloodStains differ across identical seeded runs");
            Check(a.Drips.AsSpan().SequenceEqual(b.Drips), "BloodDrips differ across identical seeded runs");

            // Full-load CPU tick budget benchmark for Blood.AfterStep (StepFilmAndDrips)
            var bp = new BloodParameters();
            using var body = new SeatedBody(bp);
            int torsoIdx = SeatedPuppet.Plan.PartIndex("Torso");
            var tPos = SeatedPuppet.Plan.Parts[torsoIdx].Position;
            var bleeds = new double[SeatedPuppet.Plan.Parts.Count];
            body.OpenWound(torsoIdx, new BodyPoint(tPos.X, tPos.Y, tPos.Z + 0.07f), new BodyPoint(0f, 0f, 1f));
            bleeds[torsoIdx] = 6.0 * bp.DropVolume * Hz / bp.Gain;
            for (int t = 0; t < 600; t++) body.DriveAndStep(1.0 / Hz, bleeds);

            var bloodField = typeof(SeatedBody).GetField("_blood", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var bloodObj = (Blood)bloodField.GetValue(body)!;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            const int benchTicks = 360;
            for (int t = 0; t < benchTicks; t++) bloodObj.AfterStep(1.0 / Hz);
            sw.Stop();
            double msPerTick = sw.Elapsed.TotalMilliseconds / benchTicks;
            Console.WriteLine($"  p19 full-load Blood.AfterStep (StepFilmAndDrips)={msPerTick:F3} ms/tick (films={body.BloodFilms.Length}, stains={body.SurfaceBloodStains.Length})");
            Check(msPerTick < 1.0, $"full-load StepFilmAndDrips tick budget exceeded: {msPerTick:F3} ms/tick");
        }),

        ("p20 dead-body sight reaction: FOV, LOS, Drive coupling, Cower, and 0 B steady-state alloc", () =>
        {
            static void KillByNeckCut(SandboxSession s, string id)
            {
                int head = SeatedPuppet.Plan.PartIndex("Head");
                int neckJoint = SeatedPuppet.Plan.JointIndex("Neck");
                for (int k = 0; k < 12 && (s.SeveredJointMask(id) & (1u << neckJoint)) == 0u; k++)
                {
                    var hp = PartPose(s, id, head).Pos;
                    var hit = s.Raycast(new BodyPoint(hp.X, hp.Y - 0.04f, hp.Z + 0.5f), new BodyPoint(0f, 0f, -1f));
                    if (hit is { PartIndex: var pi } && pi == head)
                        s.Wound(id, head, hit.Value.Point, hit.Value.Normal, WoundTool.Knife);
                    s.Step();
                }
                for (int t = 0; t < 240 && !s.GetFellaState(id)!.Value.Dead; t++) s.Step();
                Check(s.GetFellaState(id)!.Value.Dead, $"Fella '{id}' did not die from neck cut");
            }

            // 1. Facing pair -> SeesDeadBody==true, Strain/Arousal rise, Resolve drops, Passive enters Cower, 0 B steady-state alloc
            using (var s = new SandboxSession())
            {
                var observer = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                var target = s.SpawnFella((0f, 0f, 2.5f), FellaBrainKind.Passive, restrained: false);
                s.Play();
                for (int t = 0; t < 20; t++) s.Step();
                Check(!s.GetFellaState(observer)!.Value.SeesDeadBody, "Living target should not trigger SeesDeadBody");

                KillByNeckCut(s, target);
                s.Step();
                var initialObs = s.GetFellaState(observer)!.Value;
                Check(initialObs.SeesDeadBody, "Facing observer did not see dead Fella");

                // Warm up (let corpse settle) and verify 0 B steady-state allocation across 300 ticks while seeing dead body.
                var evBuf = new SandboxEvent[16];
                var impBuf = new SandboxImpactEvent[16];
                for (int t = 0; t < 240; t++)
                {
                    s.Step();
                    s.DrainEvents(evBuf);
                    s.DrainImpacts(impBuf);
                }
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int t = 0; t < 300; t++)
                {
                    s.Step();
                    s.DrainEvents(evBuf);
                    s.DrainImpacts(impBuf);
                }
                long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
                Console.WriteLine($"  p20 SeesDeadBody 300 ticks allocated: {allocDelta} B");
                Check(allocDelta == 0L, $"Steady-state Step() with SeesDeadBody allocated {allocDelta} B over 300 ticks");

                bool reachedCower = false;
                for (int t = 0; t < 700; t++)
                {
                    s.Step();
                    if (s.GetFellaState(observer)!.Value.GoalId == ChamberBrain.CowerId)
                    {
                        reachedCower = true;
                        break;
                    }
                }
                var obsSt = s.GetFellaState(observer)!.Value;
                Check(obsSt.SeesDeadBody, "Observer lost SeesDeadBody unexpectedly");
                Check(obsSt.Strain > 0.50, $"Expected Strain > 0.50, got {obsSt.Strain:F3}");
                Check(obsSt.Arousal >= 0.75, $"Expected Arousal >= 0.75, got {obsSt.Arousal:F3}");
                Check(obsSt.Resolve < 0.70, $"Expected Resolve < 0.70, got {obsSt.Resolve:F3}");
                Check(reachedCower, $"Passive observer did not enter Cower (goal={obsSt.GoalId}, arousal={obsSt.Arousal:F3})");
            }

            // 2. Facing away (-Z) => SeesDeadBody==false
            using (var s = new SandboxSession())
            {
                var observer = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                s.SetEntityTransform(observer, (0f, 0f, 0f), (0f, 1f, 0f, 0f));
                var target = s.SpawnFella((0f, 0f, 2.5f), FellaBrainKind.Passive, restrained: false);
                s.Play();
                KillByNeckCut(s, target);
                for (int t = 0; t < 120; t++) s.Step();
                var st = s.GetFellaState(observer)!.Value;
                Check(!st.SeesDeadBody, "Observer facing away (-Z) must not see dead body");
                Check(st.Strain == 0.0 && st.Arousal == 0.0, $"Observer facing away gained Strain={st.Strain:F3}/Arousal={st.Arousal:F3}");
            }

            // 3. Behind Box wall/crate => SeesDeadBody==false
            using (var s = new SandboxSession())
            {
                var observer = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                var target = s.SpawnFella((0f, 0f, 3.0f), FellaBrainKind.Passive, restrained: false);
                s.SpawnProp(SandboxPropShape.Box, (0f, 1.0f, 1.5f), (2.0f, 2.0f, 0.2f), frozen: true);
                s.Play();
                KillByNeckCut(s, target);
                for (int t = 0; t < 60; t++) s.Step();
                Check(!s.GetFellaState(observer)!.Value.SeesDeadBody, "Box wall between observer and corpse must block SeesDeadBody");
            }

            // 4. Out of 10 m range => SeesDeadBody==false
            using (var s = new SandboxSession())
            {
                var observer = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                var target = s.SpawnFella((0f, 0f, 12.0f), FellaBrainKind.Passive, restrained: false);
                s.Play();
                KillByNeckCut(s, target);
                for (int t = 0; t < 60; t++) s.Step();
                Check(!s.GetFellaState(observer)!.Value.SeesDeadBody, "Corpse beyond 10 m must not trigger SeesDeadBody");
            }

            // 5. Living bystander between observer and corpse does NOT block LOS => SeesDeadBody==true
            using (var s = new SandboxSession())
            {
                var observer = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
                s.SpawnFella((0f, 0f, 1.5f), FellaBrainKind.Passive, restrained: true);
                var target = s.SpawnFella((0f, 0f, 3.5f), FellaBrainKind.Passive, restrained: false);
                s.Play();
                KillByNeckCut(s, target);
                for (int t = 0; t < 10; t++) s.Step();
                Check(s.GetFellaState(observer)!.Value.SeesDeadBody, "Living bystander between observer and corpse must not block LOS");
            }

            // 6. Unconscious and dead observers => SeesDeadBody==false
            using (var s = new SandboxSession())
            {
                var observer = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Chamber, restrained: true);
                var target = s.SpawnFella((0f, 0f, 2.5f), FellaBrainKind.Passive, restrained: false);
                var pb = s.SpawnPainBox((0f, 1.0f, 0f), (0.8f, 1.5f, 0.8f), intensity: 0.0, rampSeconds: 0.0);
                s.Play();
                KillByNeckCut(s, target);
                for (int t = 0; t < 10; t++) s.Step();
                Check(s.GetFellaState(observer)!.Value.SeesDeadBody, "Conscious Chamber observer should see corpse before KO");

                s.SetPainBoxIntensity(pb, 6.0);
                for (int t = 0; t < 1200 && s.GetFellaState(observer)!.Value.Consciousness > 0.25; t++) s.Step();
                var koSt = s.GetFellaState(observer)!.Value;
                Check(!koSt.Dead && koSt.Consciousness <= 0.25, $"Observer did not go non-lethally unconscious (dead={koSt.Dead}, consc={koSt.Consciousness:F3})");
                Check(!koSt.SeesDeadBody, "Unconscious observer must have SeesDeadBody==false");

                s.SetPainBoxIntensity(pb, 0.0);
                KillByNeckCut(s, observer);
                Check(!s.GetFellaState(observer)!.Value.SeesDeadBody, "Dead observer must have SeesDeadBody==false");
            }
        }),

        ("p20 sandbox WoundedPartMask and SeveredJointMask: set on Wound, cleared on SetFellaBrain/ResetToSetup, 0 B alloc", () =>
        {
            using var s = new SandboxSession();
            var fella = s.SpawnFella((0f, 0f, 0f), FellaBrainKind.Passive, restrained: true);
            int lowerArmL = SeatedPuppet.Plan.PartIndex("LowerArm", Lodur.Side.Left);
            int thighR = SeatedPuppet.Plan.PartIndex("Thigh", Lodur.Side.Right);

            var initSt = s.GetFellaState(fella)!.Value;
            Check(initSt.WoundedPartMask == 0UL && initSt.SeveredJointMask == 0u,
                $"Fresh Fella must start with zero masks (wounded=0x{initSt.WoundedPartMask:X}, severed=0x{initSt.SeveredJointMask:X})");

            s.Play();
            for (int t = 0; t < 10; t++) s.Step();

            var armPos = PartPose(s, fella, lowerArmL).Pos;
            var armHit = s.Raycast(new BodyPoint(armPos.X + 0.5f, armPos.Y, armPos.Z), new BodyPoint(-1f, 0f, 0f));
            Check(armHit is { PartIndex: var pArm } && pArm == lowerArmL, "Raycast missed LowerArm.Left");
            Check(s.Wound(fella, lowerArmL, armHit!.Value.Point, armHit.Value.Normal, WoundTool.Knife),
                "Wound on LowerArm.Left failed");

            var st1 = s.GetFellaState(fella)!.Value;
            Check(st1.WoundedPartMask == (1UL << lowerArmL),
                $"Expected WoundedPartMask=0x{1UL << lowerArmL:X}, got 0x{st1.WoundedPartMask:X}");

            var thighPos = PartPose(s, fella, thighR).Pos;
            var thighHit = s.Raycast(new BodyPoint(thighPos.X - 0.5f, thighPos.Y, thighPos.Z), new BodyPoint(1f, 0f, 0f));
            Check(thighHit is { PartIndex: var pThigh } && pThigh == thighR, "Raycast missed Thigh.Right");
            Check(s.Wound(fella, thighR, thighHit!.Value.Point, thighHit.Value.Normal, WoundTool.Knife),
                "Wound on Thigh.Right failed");

            ulong expectedTwo = (1UL << lowerArmL) | (1UL << thighR);
            var st2 = s.GetFellaState(fella)!.Value;
            Check(st2.WoundedPartMask == expectedTwo,
                $"Expected combined WoundedPartMask=0x{expectedTwo:X}, got 0x{st2.WoundedPartMask:X}");

            // Steady-state Step + DrainEvents/Impacts + GetFellaState with WoundedPartMask != 0 allocates 0 B
            var evBuf = new SandboxEvent[16];
            var impBuf = new SandboxImpactEvent[16];
            for (int t = 0; t < 240; t++)
            {
                s.Step();
                s.DrainEvents(evBuf);
                s.DrainImpacts(impBuf);
                _ = s.GetFellaState(fella);
            }
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int t = 0; t < 300; t++)
            {
                s.Step();
                s.DrainEvents(evBuf);
                s.DrainImpacts(impBuf);
                _ = s.GetFellaState(fella);
            }
            long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            Console.WriteLine($"  p20 WoundedPartMask 300 ticks + GetFellaState allocated: {allocDelta} B");
            Check(allocDelta == 0L, $"Steady-state Step+GetFellaState with WoundedPartMask allocated {allocDelta} B");

            // SetFellaBrain clears WoundedPartMask in-place
            s.SetFellaBrain(fella, FellaBrainKind.Chamber);
            var stBrain = s.GetFellaState(fella)!.Value;
            Check(stBrain.Wounds == 0 && stBrain.WoundedPartMask == 0UL,
                $"SetFellaBrain did not clear WoundedPartMask (wounds={stBrain.Wounds}, mask=0x{stBrain.WoundedPartMask:X})");

            // Re-wound then ResetToSetup clears WoundedPartMask
            armPos = PartPose(s, fella, lowerArmL).Pos;
            armHit = s.Raycast(new BodyPoint(armPos.X + 0.5f, armPos.Y, armPos.Z), new BodyPoint(-1f, 0f, 0f));
            Check(armHit.HasValue && s.Wound(fella, lowerArmL, armHit.Value.Point, armHit.Value.Normal, WoundTool.Knife),
                "Re-wound on LowerArm.Left failed");
            Check(s.GetFellaState(fella)!.Value.WoundedPartMask == (1UL << lowerArmL), "Re-wound did not set WoundedPartMask");

            s.ResetToSetup();
            var stReset = s.GetFellaState(fella)!.Value;
            Check(stReset.Wounds == 0 && stReset.WoundedPartMask == 0UL && stReset.SeveredJointMask == 0u,
                $"ResetToSetup did not clear masks (wounds={stReset.Wounds}, wounded=0x{stReset.WoundedPartMask:X}, severed=0x{stReset.SeveredJointMask:X})");
        }),

        ("sandbox: SitFellaOn seats Fella over office chair and keeps him restrained until released", () =>
        {
            using var s = new SandboxSession();
            s.LoadScene(SandboxPresets.Office());
            s.ReleaseFellaRestraints("fella-1");
            s.Play();
            for (int t = 0; t < 15; t++) s.Step();

            s.SitFellaOn("fella-1", "office-chair-seat");
            var seated = s.GetFellaState("fella-1")!.Value;
            var chair = s.Entities.Single(e => e.Id == "office-chair-seat");
            float expectedY = chair.Y + chair.SizeY + 0.14f;
            Check(MathF.Abs(seated.Pelvis.X - chair.X) < 0.01f && MathF.Abs(seated.Pelvis.Z - chair.Z) < 0.01f,
                $"pelvis XZ not centered on chair ({seated.Pelvis.X:0.00}, {seated.Pelvis.Z:0.00} vs {chair.X:0.00}, {chair.Z:0.00})");
            Check(MathF.Abs(seated.Pelvis.Y - expectedY) < 0.01f,
                $"pelvis Y not seated on chair ({seated.Pelvis.Y:0.00} vs {expectedY:0.00})");
            int footL = SeatedPuppet.Plan.PartIndex("Foot", Lodur.Side.Left);
            float footY = PartPose(s, "fella-1", footL).Pos.Y;
            Check(footY >= 0.02f, $"seated Foot.Left clipped into floor (footY={footY:0.000})");

            for (int t = 0; t < 60; t++) s.Step();
            var held = s.GetFellaState("fella-1")!.Value;
            Check(MathF.Abs(held.Pelvis.Z - chair.Z) < 0.08f && MathF.Abs(held.Pelvis.Y - expectedY) < 0.08f,
                $"pelvis drifted off chair while seated ({held.Pelvis.Y:0.00}, {held.Pelvis.Z:0.00})");
            Check(held.Pain < 0.05, $"sitting on office chair caused pain ({held.Pain:0.000})");

            s.ReleaseFellaRestraints("fella-1");
            Check(!s.Entities.Single(e => e.Id == "fella-1").Restrained, "ReleaseFellaRestraints did not clear Restrained flag");

            // Dynamic seat prop carries Fella with it instead of leaving Fella welded to a static box,
            // and removing the seat prop releases Fella cleanly without a dangling joint.
            s.SetEntityFrozen("office-chair-seat", false);
            s.SitFellaOn("fella-1", "office-chair-seat");
            s.Poke("office-chair-seat", 0, new BodyPoint(chair.X, chair.Y, chair.Z), new BodyPoint(400f, 0f, 0f));
            for (int t = 0; t < 45; t++) s.Step();
            var movedChair = s.Entities.Single(e => e.Id == "office-chair-seat");
            var movedFella = s.GetFellaState("fella-1")!.Value;
            Check(movedChair.X > chair.X + 0.05f,
                $"dynamic seat prop did not move enough after impulse (chairX={movedChair.X:0.00} vs {chair.X:0.00})");
            Check(MathF.Abs(movedFella.Pelvis.X - movedChair.X) < 0.25f,
                $"pelvis did not follow dynamic seat prop (pelvisX={movedFella.Pelvis.X:0.00}, chairX={movedChair.X:0.00})");

            Check(s.RemoveEntity("office-chair-seat"), "RemoveEntity(office-chair-seat) returned false");
            Check(!s.Entities.Single(e => e.Id == "fella-1").Restrained, "removing seat prop did not clear Restrained flag");
            for (int t = 0; t < 15; t++) s.Step();
        }),

        ("sandbox: edit-mode SitFellaOn survives ResetToSetup and Play with seated leg pose and low pain", () =>
        {
            using var s = new SandboxSession();
            s.LoadScene(SandboxPresets.Office());
            s.SitFellaOn("fella-1", "office-chair-seat");
            var chair = s.Entities.Single(e => e.Id == "office-chair-seat");
            float expectedY = chair.Y + chair.SizeY + 0.14f;

            s.ResetToSetup();
            var resetSt = s.GetFellaState("fella-1")!.Value;
            Check(resetSt.Restrained, "ResetToSetup dropped Restrained after edit-mode SitFellaOn");
            Check(MathF.Abs(resetSt.Pelvis.Y - expectedY) < 0.01f,
                $"ResetToSetup lost seated pelvis Y ({resetSt.Pelvis.Y:0.00} vs {expectedY:0.00})");
            int footL = SeatedPuppet.Plan.PartIndex("Foot", Lodur.Side.Left);
            float footY = PartPose(s, "fella-1", footL).Pos.Y;
            Check(footY >= 0.02f, $"ResetToSetup spawned seated Foot.Left underground (footY={footY:0.000})");

            s.Play();
            for (int t = 0; t < 60; t++) s.Step();
            var playedSt = s.GetFellaState("fella-1")!.Value;
            Check(playedSt.Pain < 0.05, $"Play after ResetToSetup caused pain ({playedSt.Pain:0.000})");
            Check(MathF.Abs(playedSt.Pelvis.Y - expectedY) < 0.08f,
                $"pelvis drifted after ResetToSetup + Play ({playedSt.Pelvis.Y:0.00} vs {expectedY:0.00})");
        }),

        ("sandbox: SitFellaOn rejects a dead Fella", () =>
        {
            using var s = new SandboxSession();
            s.LoadScene(SandboxPresets.Office());
            s.Play();
            int head = SeatedPuppet.Plan.PartIndex("Head");
            int neckJoint = SeatedPuppet.Plan.JointIndex("Neck");
            for (int k = 0; k < 12 && (s.SeveredJointMask("fella-1") & (1u << neckJoint)) == 0u; k++)
            {
                var hp = PartPose(s, "fella-1", head).Pos;
                var hit = s.Raycast(new BodyPoint(hp.X, hp.Y - 0.04f, hp.Z + 0.5f), new BodyPoint(0f, 0f, -1f));
                if (hit is { PartIndex: var pi } && pi == head)
                    s.Wound("fella-1", head, hit.Value.Point, hit.Value.Normal, WoundTool.Knife);
                s.Step();
            }
            for (int t = 0; t < 240 && !s.GetFellaState("fella-1")!.Value.Dead; t++) s.Step();
            Check(s.GetFellaState("fella-1")!.Value.Dead, "test Fella did not die");

            bool threw = false;
            try { s.SitFellaOn("fella-1", "office-chair-seat"); }
            catch (InvalidOperationException) { threw = true; }
            Check(threw, "SitFellaOn did not throw InvalidOperationException for a dead Fella");
        }),

        ("sandbox: DuplicateEntity on a prop-seated Fella clears SeatEntityId and Restrained", () =>
        {
            using var s = new SandboxSession();
            s.LoadScene(SandboxPresets.Office());
            s.SitFellaOn("fella-1", "office-chair-seat");
            string dupId = s.DuplicateEntity("fella-1", (1.2f, 0f, 0f));

            var dupDef = s.ExportScene().Entities.Single(e => e.Id == dupId);
            Check(dupDef.SeatEntityId is null, $"duplicated Fella retained SeatEntityId={dupDef.SeatEntityId}");
            Check(!dupDef.Restrained, "duplicated Fella retained Restrained=true from prop seat");

            var dupSt = s.GetFellaState(dupId)!.Value;
            Check(!dupSt.Restrained, "live duplicated Fella spawned restrained on invisible stool");

            s.ResetToSetup();
            var resetOrig = s.GetFellaState("fella-1")!.Value;
            var resetDup = s.GetFellaState(dupId)!.Value;
            Check(resetOrig.Restrained, "original Fella lost seat restraint on ResetToSetup");
            Check(!resetDup.Restrained, "duplicated Fella became restrained on ResetToSetup");
            Check(MathF.Abs(resetDup.Pelvis.X - resetOrig.Pelvis.X) > 0.5f,
                $"duplicated Fella snapped onto original chair ({resetDup.Pelvis.X:0.00} vs {resetOrig.Pelvis.X:0.00})");
        }),

        ("sandbox: Entities snapshot keeps SeatEntityId in sync with SitFellaOn, ReleaseFellaRestraints, and seat removal", () =>
        {
            using var s = new SandboxSession();
            s.LoadScene(SandboxPresets.Office());

            Check(s.Entities.Single(e => e.Id == "fella-1").SeatEntityId is null, "initial Office fella-1 should not have SeatEntityId");

            s.SitFellaOn("fella-1", "office-chair-seat");
            Check(s.Entities.Single(e => e.Id == "fella-1").SeatEntityId == "office-chair-seat",
                "Entities snapshot missing SeatEntityId after SitFellaOn in Edit mode");

            s.ReleaseFellaRestraints("fella-1");
            Check(s.Entities.Single(e => e.Id == "fella-1").SeatEntityId is null,
                "Entities snapshot kept stale SeatEntityId after ReleaseFellaRestraints");

            s.Play();
            s.SitFellaOn("fella-1", "office-chair-seat");
            Check(s.Entities.Single(e => e.Id == "fella-1").SeatEntityId == "office-chair-seat",
                "Entities snapshot missing SeatEntityId after SitFellaOn in Play mode");

            Check(s.RemoveEntity("office-chair-seat"), "expected office-chair-seat removal to succeed");
            Check(s.Entities.Single(e => e.Id == "fella-1").SeatEntityId is null,
                "Entities snapshot kept stale SeatEntityId after seat removal in Play mode");
        }),

        ("sandbox: SetFellaBrain on a severed prop-seated Fella re-seats on the prop instead of spawning a built-in stool", () =>
        {
            using var s = new SandboxSession();
            s.LoadScene(SandboxPresets.Office());
            s.SitFellaOn("fella-1", "office-chair-seat");
            var before = s.GetFellaState("fella-1")!.Value;

            int footL = SeatedPuppet.Plan.PartIndex("Foot", Lodur.Side.Left);
            int ankleL = SeatedPuppet.Plan.JointIndex("Ankle", Lodur.Side.Left);
            s.Play();
            for (int t = 0; t < 15; t++) s.Step();

            var fp = PartPose(s, "fella-1", footL).Pos;
            var hit = s.Raycast(new BodyPoint(fp.X + 0.4f, fp.Y, fp.Z), new BodyPoint(-1f, 0f, 0f));
            Check(hit is { PartIndex: var hpi } && hpi == footL, "raycast missed Foot.Left");
            for (int k = 0; k < 5 && (s.SeveredJointMask("fella-1") & (1u << ankleL)) == 0u; k++)
            {
                s.Wound("fella-1", footL, hit!.Value.Point, hit.Value.Normal, WoundTool.Knife);
                s.Step();
            }
            Check((s.SeveredJointMask("fella-1") & (1u << ankleL)) != 0u, "Ankle.Left did not sever");

            s.SetFellaBrain("fella-1", FellaBrainKind.Passive);
            var after = s.GetFellaState("fella-1")!.Value;
            Check(after.SeveredJointMask == 0u, "SetFellaBrain did not clear SeveredJointMask");
            Check(after.Restrained, "SetFellaBrain lost restraint on prop-seated Fella");
            Check(MathF.Abs(after.Pelvis.X - before.Pelvis.X) < 0.15f && MathF.Abs(after.Pelvis.Z - before.Pelvis.Z) < 0.15f,
                $"SetFellaBrain moved prop-seated Fella to phantom stool ({after.Pelvis.X:0.00},{after.Pelvis.Z:0.00} vs {before.Pelvis.X:0.00},{before.Pelvis.Z:0.00})");

            // Removing the chair prop must now release the Fella (proving it is welded to the prop, not a hidden built-in stool).
            Check(s.RemoveEntity("office-chair-seat"), "expected office-chair-seat removal to succeed");
            Check(!s.GetFellaState("fella-1")!.Value.Restrained,
                "Fella remained restrained after chair removal (welded to built-in phantom stool)");
        }),

        ("sandbox: SetEntityTransform on a seat prop moves seated Fellas with the seat in Edit and Play modes", () =>
        {
            using var s = new SandboxSession();
            s.LoadScene(SandboxPresets.Office());
            s.SitFellaOn("fella-1", "office-chair-seat");

            var seatBefore = s.Entities.Single(e => e.Id == "office-chair-seat");
            var targetEdit = (seatBefore.X + 1.5f, seatBefore.Y, seatBefore.Z - 0.8f);
            s.SetEntityTransform("office-chair-seat", targetEdit);
            var pelvisEdit = s.GetFellaState("fella-1")!.Value.Pelvis;
            Check(MathF.Abs(pelvisEdit.X - targetEdit.Item1) < 0.05f && MathF.Abs(pelvisEdit.Z - targetEdit.Item3) < 0.05f,
                $"seated Fella stayed behind when seat moved in Edit mode ({pelvisEdit.X:0.00},{pelvisEdit.Z:0.00} vs {targetEdit.Item1:0.00},{targetEdit.Item3:0.00})");
            Check(s.Entities.Single(e => e.Id == "fella-1").SeatEntityId == "office-chair-seat",
                "SeatEntityId lost after moving seat in Edit mode");

            s.Play();
            for (int t = 0; t < 5; t++) s.Step();
            var targetPlay = (targetEdit.Item1 - 1.0f, targetEdit.Item2, targetEdit.Item3 + 1.2f);
            s.SetEntityTransform("office-chair-seat", targetPlay);
            var pelvisPlay = s.GetFellaState("fella-1")!.Value.Pelvis;
            Check(MathF.Abs(pelvisPlay.X - targetPlay.Item1) < 0.05f && MathF.Abs(pelvisPlay.Z - targetPlay.Item3) < 0.05f,
                $"seated Fella stayed behind when seat moved in Play mode ({pelvisPlay.X:0.00},{pelvisPlay.Z:0.00} vs {targetPlay.Item1:0.00},{targetPlay.Item3:0.00})");
            for (int t = 0; t < 30; t++) s.Step();
            var settled = s.GetFellaState("fella-1")!.Value;
            Check(settled.SeveredJointMask == 0u,
                $"moving seat prop in Play mode severed joints (mask={settled.SeveredJointMask})");
            Check(MathF.Abs(settled.Pelvis.X - targetPlay.Item1) < 0.15f && MathF.Abs(settled.Pelvis.Z - targetPlay.Item3) < 0.15f,
                $"seated Fella drifted after seat move ({settled.Pelvis.X:0.00},{settled.Pelvis.Z:0.00} vs {targetPlay.Item1:0.00},{targetPlay.Item3:0.00})");

            s.ResetToSetup();
            var resetPelvis = s.GetFellaState("fella-1")!.Value.Pelvis;
            Check(MathF.Abs(resetPelvis.X - targetEdit.Item1) < 0.05f && MathF.Abs(resetPelvis.Z - targetEdit.Item3) < 0.05f,
                $"ResetToSetup did not keep Edit-mode seat move ({resetPelvis.X:0.00},{resetPelvis.Z:0.00} vs {targetEdit.Item1:0.00},{targetEdit.Item3:0.00})");
        }),

        ("sandbox: SetEntityTransform on a prop-seated Fella in Edit mode clears SeatEntityId and moves the Fella", () =>
        {
            using var s = new SandboxSession();
            s.LoadScene(SandboxPresets.Office());
            s.SitFellaOn("fella-1", "office-chair-seat");

            var target = (2.5f, 0f, -1.5f);
            s.SetEntityTransform("fella-1", target);

            var live = s.Entities.Single(e => e.Id == "fella-1");
            Check(live.SeatEntityId is null, $"SeatEntityId persisted after moving seated Fella in Edit mode ({live.SeatEntityId})");
            Check(!live.Restrained, "Restrained persisted after moving seated Fella in Edit mode");
            var pelvis = s.GetFellaState("fella-1")!.Value.Pelvis;
            Check(MathF.Abs(pelvis.X - target.Item1) < 0.05f && MathF.Abs(pelvis.Z - target.Item3) < 0.05f,
                $"seated Fella snapped back to chair after SetEntityTransform ({pelvis.X:0.00},{pelvis.Z:0.00} vs {target.Item1:0.00},{target.Item3:0.00})");

            s.ResetToSetup();
            var reset = s.Entities.Single(e => e.Id == "fella-1");
            Check(reset.SeatEntityId is null && !reset.Restrained, "SeatEntityId/Restrained returned on ResetToSetup");
        }),

        ("sandbox: SetPropSize on a seat prop cleanly reattaches seated Fellas at the new seat height", () =>
        {
            using var s = new SandboxSession();
            s.LoadScene(SandboxPresets.Office());
            s.SitFellaOn("fella-1", "office-chair-seat");
            var before = s.GetFellaState("fella-1")!.Value;
            var seatBefore = s.Entities.Single(e => e.Id == "office-chair-seat");

            // Make the seat taller by 0.25 half-extent (+0.25 m top height).
            var taller = (seatBefore.SizeX, seatBefore.SizeY + 0.25f, seatBefore.SizeZ);
            s.SetPropSize("office-chair-seat", taller);
            var after = s.GetFellaState("fella-1")!.Value;
            Check(after.Restrained, "SetPropSize dropped restraint on seated Fella");
            Check(s.Entities.Single(e => e.Id == "fella-1").SeatEntityId == "office-chair-seat",
                "SetPropSize lost SeatEntityId on seated Fella");
            Check(MathF.Abs(after.Pelvis.Y - (before.Pelvis.Y + 0.25f)) < 0.05f,
                $"seated Fella did not rise with resized seat ({after.Pelvis.Y:0.00} vs {before.Pelvis.Y + 0.25f:0.00})");

            // Verify weld joint is actually live on the rebuilt prop body (does not fall off in Play mode).
            s.Play();
            for (int t = 0; t < 45; t++) s.Step();
            var settled = s.GetFellaState("fella-1")!.Value;
            Check(MathF.Abs(settled.Pelvis.Y - after.Pelvis.Y) < 0.12f,
                $"resized seat weld was lost; Fella fell ({settled.Pelvis.Y:0.00} vs {after.Pelvis.Y:0.00})");
        }),

        ("sandbox: SandboxSceneDef.Validate checks Fella SeatEntityId references and ordering", () =>
        {
            static void ExpectArgEx(Action act, string label)
            {
                bool threw = false;
                try { act(); } catch (ArgumentException) { threw = true; }
                Check(threw, $"{label} should throw ArgumentException");
            }

            // Valid even when Fella appears before its seat Prop in Entities.
            var valid = new SandboxSceneDef
            {
                Name = "SeatOrder",
                Entities = new List<SandboxEntityDef>
                {
                    new() { Id = "fella-1", Name = "Fella", Kind = SandboxEntityKind.Fella, SeatEntityId = "chair-1" },
                    new() { Id = "chair-1", Name = "Chair", Kind = SandboxEntityKind.Prop },
                },
            };
            valid.Validate();

            // Empty / whitespace SeatEntityId rejected.
            var blank = valid.Clone();
            blank.Entities[0].SeatEntityId = "   ";
            ExpectArgEx(blank.Validate, "whitespace SeatEntityId");

            // Unknown SeatEntityId rejected.
            var unknown = valid.Clone();
            unknown.Entities[0].SeatEntityId = "missing-chair";
            ExpectArgEx(unknown.Validate, "unknown SeatEntityId");

            // Non-Prop SeatEntityId (self or Emitter) rejected.
            var self = valid.Clone();
            self.Entities[0].SeatEntityId = "fella-1";
            ExpectArgEx(self.Validate, "self SeatEntityId");

            var nonProp = valid.Clone();
            nonProp.Entities.Add(new SandboxEntityDef { Id = "em-1", Name = "Emitter", Kind = SandboxEntityKind.Emitter });
            nonProp.Entities[0].SeatEntityId = "em-1";
            ExpectArgEx(nonProp.Validate, "Emitter SeatEntityId");
        }),
        ("BadDay.Cli: invalid numeric flags throw ArgumentException and sweep --body names office", () =>
        {
            foreach (var bad in new[]
            {
                new[] { "run", "--seed", "nope" },
                new[] { "run", "--seed", "1", "--max", "nope" },
                new[] { "run", "--seed", "1", "--max", "NaN" },
                new[] { "run", "--seed", "1", "--max", "Infinity" },
                new[] { "run", "--seed", "1", "--unknown", "1" },
                new[] { "sweep", "--seed", "1", "--count", "1e20" },
                new[] { "sweep", "--seed", "1", "--count", "0" },
                new[] { "sweep", "--seed", "1", "--count", "-1" },
                new[] { "office", "--seed", "1", "--silence", "printer@nope" },
                new[] { "office", "--seed", "1", "--silence", "printer@Infinity" },
                new[] { "office", "--seed", "1", "--unknown", "1" },
                new[] { "office-sweep", "--seed", "1", "--count", "1e20" },
            })
            {
                bool threw = false;
                try { BadDay.Cli.Program.Execute(bad, new StringWriter()); }
                catch (ArgumentException) { threw = true; }
                Check(threw, $"expected ArgumentException for: {string.Join(' ', bad)}");
            }

            string? bodyMsg = null;
            try { BadDay.Cli.Program.Execute(new[] { "sweep", "--seed", "1", "--body" }, new StringWriter()); }
            catch (ArgumentException ex) { bodyMsg = ex.Message; }
            Check(bodyMsg is not null && bodyMsg.Contains("office", StringComparison.Ordinal),
                $"expected '--body' message to mention office, got: {bodyMsg}");
        }),
        ("BadDayHamrHost: mixed-case freeze/unfreeze verbs work and inject_clotting reports stroke", () =>
        {
            using var session = new SandboxSession();
            string fellaId = session.SpawnFella(id: "f1", restrained: false);
            session.Play();
            using var host = new BadDayHamrHost(session, seed: 1, sceneName: "CLI Fixes", ownsSession: false);

            host.ApplyDevOp(new HamrDevOp { CustomOp = "FREEZE_FELLA", CustomPayload = "{\"id\":\"f1\"}" });
            Check(session.GetFellaState(fellaId)!.Value.Frozen, "expected FREEZE_FELLA to freeze fella");

            host.ApplyDevOp(new HamrDevOp { CustomOp = "Unfreeze_Fella", CustomPayload = "{\"id\":\"f1\"}" });
            Check(!session.GetFellaState(fellaId)!.Value.Frozen, "expected Unfreeze_Fella to unfreeze fella");

            host.ApplyDevOp(new HamrDevOp { CustomOp = "inject_clotting", CustomPayload = "{\"id\":\"f1\"}" });
            var structured = new List<HamrDigestEventDto>();
            host.DrainStructuredEvents(structured);
            Check(structured.Any(e => e.Kind == "inject_clotting" && e.Detail == "f1:stroke"),
                "expected inject_clotting without active bleed to emit f1:stroke detail");

            host.SyncPauseState(true);
            var events = new List<string>();
            host.DrainEvents(events);
            string? bdsLine = events.FirstOrDefault(x => x.StartsWith("bds_state:", StringComparison.Ordinal));
            Check(bdsLine is not null, "missing bds_state");
            using var doc = JsonDocument.Parse(bdsLine!["bds_state:".Length..]);
            string? msg = doc.RootElement.GetProperty("last_action_result").GetProperty("message").GetString();
            Check(msg is not null && msg.Contains("caused stroke", StringComparison.Ordinal),
                $"expected last_action_result message to mention caused stroke, got: {msg}");
        }),
        ("minor-audit: Blood.IntersectCapsule clips endcaps to outer hemisphere and Stressor rejects NaN/bad tickSeconds", () =>
        {
            // Ray starting inside the barrel heading diagonally toward the +hh endcap interior hemisphere must miss.
            // Capsule: r=1, hh=1, endcap sphere at (0, 1, 0). Ray from (0, 0.2, 0) along (0.4, 0.5, 0) exits near (0.4, 0.7, 0)
            // which is on the interior hemisphere (y < hh) of the +hh sphere.
            bool interiorHit = Blood.IntersectCapsule(0f, 0.2f, 0f, 0.4f, 0.5f, 0f, 1f, 1f, out _);
            Check(!interiorHit, "expected ray inside barrel heading toward interior hemisphere of +hh cap to miss");

            // Ray from above the +hh outer hemisphere heading straight down must hit at y = hh + r = 2.0 (t = 0.5).
            bool outerHit = Blood.IntersectCapsule(0f, 3f, 0f, 0f, -2f, 0f, 1f, 1f, out float tOuter);
            Check(outerHit && MathF.Abs(tOuter - 0.5f) < 1e-4f, $"expected outer cap hit at t=0.5, got hit={outerHit}, t={tOuter}");

            // Stressor.Value guards NaN seconds and non-positive/non-finite tickSeconds.
            var nanOnset = new Stressor("s", "e", double.NaN, 0.0, null, 1.0, 1.0, 0.0);
            bool threwNan = false;
            try { _ = nanOnset.Value(0, 0.01, 0.0); }
            catch (ArgumentOutOfRangeException) { threwNan = true; }
            Check(threwNan, "expected NaN OnsetSeconds to throw ArgumentOutOfRangeException");

            var validStressor = new Stressor("s", "e", 0.0, 0.0, null, 1.0, 1.0, 0.0);
            bool threwTick = false;
            try { _ = validStressor.Value(0, 0.0, 0.0); }
            catch (ArgumentOutOfRangeException) { threwTick = true; }
            Check(threwTick, "expected tickSeconds=0 to throw ArgumentOutOfRangeException");
        }),
    };

    private static int PartLane(SandboxSession s, string fellaId, int partIndex)
    {
        var v = s.View;
        for (int i = 0; i < v.Count; i++)
        {
            if (s.PartOf(v.StableId[i]) == (fellaId, partIndex)) return i;
        }
        throw new InvalidOperationException($"Missing lane for {fellaId} part {partIndex}");
    }

    private static (BodyPoint Pos, Quat Rot) PartPose(SandboxSession s, string fellaId, int partIndex)
    {
        int lane = PartLane(s, fellaId, partIndex);
        var v = s.View;
        return (new BodyPoint(v.PositionX[lane], v.PositionY[lane], v.PositionZ[lane]),
                new Quat(v.RotationX[lane], v.RotationY[lane], v.RotationZ[lane], v.RotationW[lane]));
    }

    private static BodyPoint PelvisWorldPoint(SandboxSession s, string fellaId, int pelvisPart, float lx, float ly, float lz)
    {
        var (pos, rot) = PartPose(s, fellaId, pelvisPart);
        rot.Rotate(lx, ly, lz, out float wx, out float wy, out float wz);
        return new BodyPoint(pos.X + wx, pos.Y + wy, pos.Z + wz);
    }

    private static (float PelvisTiltDeg, float TorsoTiltDeg, float LegLeanDeg) MeasureTilts(SandboxSession s, string fellaId)
    {
        int pelvis = SeatedPuppet.Plan.PartIndex("Pelvis");
        int torso = SeatedPuppet.Plan.PartIndex("Torso");
        int footL = SeatedPuppet.Plan.PartIndex("Foot", Lodur.Side.Left);
        int footR = SeatedPuppet.Plan.PartIndex("Foot", Lodur.Side.Right);
        int thighL = SeatedPuppet.Plan.PartIndex("Thigh", Lodur.Side.Left);
        int thighR = SeatedPuppet.Plan.PartIndex("Thigh", Lodur.Side.Right);
        int shinL = SeatedPuppet.Plan.PartIndex("Shin", Lodur.Side.Left);
        int shinR = SeatedPuppet.Plan.PartIndex("Shin", Lodur.Side.Right);

        static float UpTiltDeg(Quat q)
        {
            q.Rotate(0f, 1f, 0f, out _, out float uy, out _);
            return MathF.Acos(Math.Clamp(uy, -1f, 1f)) * (180f / MathF.PI);
        }

        var (pPos, pRot) = PartPose(s, fellaId, pelvis);
        var (_, tRot) = PartPose(s, fellaId, torso);
        var (flPos, _) = PartPose(s, fellaId, footL);
        var (frPos, _) = PartPose(s, fellaId, footR);
        float footMidX = 0.5f * (flPos.X + frPos.X);
        float footMidY = 0.5f * (flPos.Y + frPos.Y);
        float footMidZ = 0.5f * (flPos.Z + frPos.Z);
        float dx = pPos.X - footMidX, dy = pPos.Y - footMidY, dz = pPos.Z - footMidZ;
        float len = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
        float stanceLean = len > 1e-4f ? MathF.Acos(Math.Clamp(dy / len, -1f, 1f)) * (180f / MathF.PI) : 90f;

        float limbLean = MathF.Max(
            MathF.Max(UpTiltDeg(PartPose(s, fellaId, thighL).Rot), UpTiltDeg(PartPose(s, fellaId, thighR).Rot)),
            MathF.Max(UpTiltDeg(PartPose(s, fellaId, shinL).Rot), UpTiltDeg(PartPose(s, fellaId, shinR).Rot)));

        return (UpTiltDeg(pRot), UpTiltDeg(tRot), MathF.Max(stanceLean, limbLean));
    }

    private static readonly float[] Point = new float[1], Strengths = new float[1];
    private static readonly Quat[] Targets = new Quat[1];

    /// <summary>An office session with six Knife cuts at tick 0: both lower arms, both thighs, both shins.</summary>
    private static OfficeBodySession SixCuts(StressParameters p)
    {
        var plan = SeatedPuppet.Plan;
        var s = new OfficeBodySession(p, 1);
        try
        {
            foreach (var label in new[] { "LowerArm", "Thigh", "Shin" })
            {
                foreach (var side in new[] { Lodur.Side.Left, Lodur.Side.Right })
                {
                    Check(s.Wound(Hit(s, plan.PartIndex(label, side)), WoundTool.Knife), $"the knife was refused on {label} {side}");
                }
            }
            return s;
        }
        catch
        {
            s.Dispose();
            throw;
        }
    }

    /// <summary>
    /// A hit on <paramref name="part"/>: rays from 1 m outside the part's rest centre along -X, +X, -Y, +Y, -Z, +Z toward it, the first that meets that part first.
    /// Taken at the start of a run, while the body is where the plan puts it.
    /// </summary>
    private static PartHit Hit(OfficeBodySession s, int part)
    {
        var c = SeatedPuppet.Plan.Parts[part].Position;
        foreach (var (dx, dy, dz) in new[] { (1f, 0f, 0f), (-1f, 0f, 0f), (0f, 1f, 0f), (0f, -1f, 0f), (0f, 0f, 1f), (0f, 0f, -1f) })
        {
            var hit = s.Pick(new BodyPoint(c.X - dx, c.Y - dy, c.Z - dz), new BodyPoint(dx, dy, dz));
            if (hit is { } h && h.Part == part) return h;
        }
        throw new InvalidOperationException($"no ray from outside meets part {part} first");
    }

    /// <summary>
    /// A hit on <paramref name="part"/> at <paramref name="local"/> (the part's frame) as it now stands: a ray from 0.5 m outside that point, in along the
    /// outward direction (or along +z from behind when <paramref name="alongZ"/>), on through it; the ray must meet the part first.
    /// </summary>
    /// <summary>A hit on a part at a point of its frame, with no ray: the world point and the outward normal. For a side the camera does not see (the side of the neck, the inner thigh).</summary>
    private static PartHit HitAtPoint(OfficeBodySession s, int part, (float X, float Y, float Z) local)
    {
        var v = s.View;
        ulong id = SeatedPuppet.FirstStableId + (ulong)part;
        int lane = -1;
        for (int i = 0; i < v.StableId.Length; i++) if (v.StableId[i] == id) { lane = i; break; }
        Check(lane >= 0, $"part {part} has no lane");
        var q = new Quat(v.RotationX[lane], v.RotationY[lane], v.RotationZ[lane], v.RotationW[lane]);
        q.Rotate(local.X, local.Y, local.Z, out var ox, out var oy, out var oz);
        float len = MathF.Sqrt(ox * ox + oy * oy + oz * oz);
        return new PartHit(part, new BodyPoint(v.PositionX[lane] + ox, v.PositionY[lane] + oy, v.PositionZ[lane] + oz), new BodyPoint(ox / len, oy / len, oz / len));
    }

    private static PartHit HitAt(OfficeBodySession s, int part, (float X, float Y, float Z) local, bool alongZ = false)
    {
        var v = s.View;
        ulong id = SeatedPuppet.FirstStableId + (ulong)part;
        int lane = -1;
        for (int i = 0; i < v.StableId.Length; i++) if (v.StableId[i] == id) { lane = i; break; }
        Check(lane >= 0, $"part {part} has no lane");
        var q = new Quat(v.RotationX[lane], v.RotationY[lane], v.RotationZ[lane], v.RotationW[lane]);
        q.Rotate(local.X, local.Y, local.Z, out var ox, out var oy, out var oz);
        float wx = v.PositionX[lane] + ox, wy = v.PositionY[lane] + oy, wz = v.PositionZ[lane] + oz;
        float dx = 0f, dy = 0f, dz = 1f;
        if (!alongZ)
        {
            float len = MathF.Sqrt(ox * ox + oy * oy + oz * oz);
            dx = -ox / len; dy = -oy / len; dz = -oz / len; // travelling inward
        }
        var hit = s.Pick(new BodyPoint(wx - 0.5f * dx, wy - 0.5f * dy, wz - 0.5f * dz), new BodyPoint(dx, dy, dz));
        Check(hit is { } h && h.Part == part, $"a ray at part {part} met something else first");
        return hit!.Value;
    }

    /// <summary>A hit on the head at the plan's Mouth opening: a ray from 1 m in front of it, straight back and on through it.</summary>
    /// <summary>The volume of liquid in the world: the live fluid particles' (2 r)^3 and the live wet patches', m^3.</summary>
    /// <summary>How far a residual is over the conservation bound's constant 1e-9 m^3, as a fraction of the world's liquid: the bound is this times w plus 1e-9. Read only once the world holds 100 mL, where the relative term is the larger (below it the constant decides).</summary>
    private static double Over(double residual, double w) => w < 1e-4 ? 0.0 : Math.Max(0.0, Math.Abs(residual) - 1e-9) / w;

    private static double WorldLiquid(OfficeBodySession s)
    {
        var v = s.View;
        double w = 0.0;
        for (int i = 0; i < v.ParticleCount; i++) if (v.ParticleLive[i] != 0u) w += Math.Pow(2.0 * v.ParticleRadius[i], 3.0);
        for (int i = 0; i < v.WetCount; i++) if (v.WetLive[i] != 0u) w += v.WetPatchVolume[i];
        return w;
    }

    private static PartHit MouthHit(OfficeBodySession s)
    {
        var plan = SeatedPuppet.Plan;
        var mouth = plan.AirwayOpenings.First(a => a.Label == "Mouth");
        var c = plan.Parts[mouth.Part].Position;
        var at = new BodyPoint(c.X + mouth.Offset.X, c.Y + mouth.Offset.Y, c.Z + mouth.Offset.Z);
        var ray = s.Pick(new BodyPoint(at.X, at.Y, at.Z + 1f), new BodyPoint(0f, 0f, -1.5f));
        Check(ray is { } h && h.Part == mouth.Part, "a ray at the mouth did not meet the head first");
        return ray!.Value;
    }

    /// <summary>The office has no end (ruling bds-office-is-a-sandbox-preset): the tests' horizon, seconds, where a run is read.</summary>
    private const double OfficeSeconds = 180.0;
    private const int Sandbox = (int)(OfficeSeconds * Hz);

    /// <summary>The body run to the horizon, cut where the old run ended: the calm switch and the 8 s the seated body needs to settle after it (the prefix of a longer run is the shorter run).</summary>
    private static OfficeBodyResult BodyArc(StressParameters p, ulong seed)
    {
        var a = OfficeBody.Run(p, seed, OfficeSeconds);
        int calm = (int)Math.Round(a.Run.Timeline.Single(e => e.Kind == StressEntryKind.GoalChanged && e.Goal == OfficeGoal.Calm).TimeMs * Hz / 1000.0);
        int n = calm + 8 * Hz + 1;
        return new OfficeBodyResult(a.Run, a.HandL.Take(n).ToList(), a.HandR.Take(n).ToList(), a.Pelvis.Take(n).ToList());
    }

    private static StressSession NewOffice(StressParameters p, ulong seed) => new(p, seed, 1, OfficePoses.Identity);

    private static void Step(StressSession s) => s.Tick(Point, Point, Point, Strengths, Targets);

    private static StressResult Office(StressParameters p, ulong seed, params SilenceCommand[] silences) =>
        StressSimulation.Run(p, seed, OfficeSeconds, silences);

    /// <summary>The median break time over <paramref name="count"/> seeds; a run that endured counts as never.</summary>
    private static long MedianBreak(StressParameters p, ulong first, int count, params SilenceCommand[] silences)
    {
        var times = new List<long>();
        for (int i = 0; i < count; i++) times.Add(Office(p, first + (ulong)i, silences).TimeToBreakMs ?? long.MaxValue);
        times.Sort();
        return times[times.Count / 2];
    }

    private static int Tick(long ms) => (int)Math.Round(ms * Hz / 1000.0);

    private static float Dist(HandSample h)
    {
        var c = BodyPainBox.HoldPoint;
        return MathF.Sqrt((h.X - c.X) * (h.X - c.X) + (h.Y - c.Y) * (h.Y - c.Y) + (h.Z - c.Z) * (h.Z - c.Z));
    }

    private static double SpeedRms(BodyPainBoxResult r, int from, int to)
    {
        double sum = 0;
        for (int i = from + 1; i < to; i++)
        {
            double dx = r.Hand[i].X - r.Hand[i - 1].X, dy = r.Hand[i].Y - r.Hand[i - 1].Y, dz = r.Hand[i].Z - r.Hand[i - 1].Z;
            sum += (dx * dx + dy * dy + dz * dz) * Hz * Hz;
        }
        return Math.Sqrt(sum / (to - from - 1));
    }

    /// <summary>Steps a body session to its end, calling <paramref name="beforeStep"/> before every step, and records the hand per tick as <see cref="BodyPainBox.Run"/> does.</summary>
    private static BodyPainBoxResult RunLive(PainBoxParameters p, ulong seed, Action<BodyPainBoxSession> beforeStep)
    {
        using var s = new BodyPainBoxSession(p, seed);
        var hand = new List<HandSample>();
        while (!s.Finished)
        {
            beforeStep(s);
            long before = s.TickIndex;
            s.Step();
            if (s.TickIndex != before || hand.Count == 0) hand.Add(s.Hand);
        }
        return new BodyPainBoxResult(s.Result(), s.Excursions, hand);
    }

    private static void SameRun(BodyPainBoxResult a, BodyPainBoxResult b, string who)
    {
        Check(a.Run.Render() == b.Run.Render() && a.Run.Summary() == b.Run.Summary() && a.Excursions == b.Excursions, $"{who}: results differ: '{a.Run.Summary()}' against '{b.Run.Summary()}'");
        Check(a.Hand.Count == b.Hand.Count && a.Hand.Zip(b.Hand).All(h => h.First == h.Second), $"{who}: hand tracks differ ({a.Hand.Count} and {b.Hand.Count} samples)");
    }

    /// <summary>Runs every test; with an argument, only the tests whose name contains it (the body tests take minutes).</summary>
    public static int Main(string[] args)
    {
        int failed = 0;
        var tests = args.Length > 0 ? Tests.Where(t => t.Name.Contains(args[0])).ToArray() : Tests;
        foreach (var (name, body) in tests)
        {
            try { body(); Console.WriteLine($"PASS {name}"); }
            catch (Exception e) { failed++; Console.WriteLine($"FAIL {name}: {e.Message}"); }
        }
        Console.WriteLine($"{tests.Length - failed}/{tests.Length} passed");
        return failed == 0 ? 0 : 1;
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static void WaitForFile(string path, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path))
            {
                try
                {
                    using var _ = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    return;
                }
                catch (IOException)
                {
                }
            }
            System.Threading.Thread.Sleep(20);
        }
        throw new TimeoutException($"Timed out waiting for file '{path}'.");
    }

    private static void WriteCmd(string sessionDir, int step, object payload)
    {
        string path = Path.Combine(sessionDir, $"cmd_{step:D4}.json");
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(payload));
        File.Move(tmp, path, overwrite: true);
    }

    private static JsonDocument ExtractBdsState(JsonElement stepStateRoot)
    {
        foreach (var el in stepStateRoot.GetProperty("events").EnumerateArray())
        {
            string? s = el.GetString();
            if (s is not null && s.StartsWith("bds_state:", StringComparison.Ordinal))
            {
                return JsonDocument.Parse(s["bds_state:".Length..]);
            }
        }
        throw new InvalidOperationException("step state events did not contain bds_state");
    }
}
