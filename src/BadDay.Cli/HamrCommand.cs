using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using BadDay.Core;
using BadDay.Ymir;
using GameCult.Hamr;

namespace BadDay.Cli;

internal static class HamrCommand
{
    private const string Usage =
        "usage: baddaysim hamr --session-dir DIR [--seed N] [--preset NAME | --store PATH --scene KEY] " +
        "[--start-mode play|edit] [--idle-timeout-s S] [--capture-mode none|frame_only|video_and_frame]";

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (!TryParseArgs(args, out ParsedArgs parsed, out string? argError))
        {
            stderr.WriteLine(argError);
            stderr.WriteLine(Usage);
            return 2;
        }

        try
        {
            using SandboxSceneStore? store = parsed.StorePath is not null
                ? new SandboxSceneStore(parsed.StorePath)
                : null;
            using var session = new SandboxSession(store: store);

            string sceneName;
            if (parsed.SceneKey is not null)
            {
                if (!session.LoadSavedScene(parsed.SceneKey))
                {
                    stderr.WriteLine($"Saved scene '{parsed.SceneKey}' was not found in store '{parsed.StorePath}'.");
                    return 1;
                }
                sceneName = session.ExportScene().Name;
            }
            else
            {
                SandboxSceneDef scene = BadDayHamrHost.ResolvePreset(parsed.PresetName ?? "empty-floor");
                scene.Seed = parsed.Seed;
                session.LoadScene(scene);
                sceneName = scene.Name;
            }

            if (parsed.StartPlay)
            {
                session.Play();
            }

            using var host = new BadDayHamrHost(session, parsed.Seed, sceneName, ownsSession: false);
            var hamrOptions = new HamrSessionOptions(parsed.SessionDir)
            {
                MaxObservationContacts = 64,
                LeftHandedCoordinates = false,
                EnableVideoEncoding = false,
                DefaultCaptureMode = parsed.CaptureMode,
                IdleTimeoutSec = parsed.IdleTimeoutS,
                InitialSettleFrames = 0,
                WindowEndSettleFrames = 0,
            };

            var hamr = new HamrSession(host, hamrOptions);
            hamr.BeginSession();

            stdout.WriteLine($"baddaysim hamr ready: session_dir={hamr.SessionDir} scene={sceneName} mode={session.Mode} seed={parsed.Seed}");
            stdout.Flush();

            var sw = Stopwatch.StartNew();
            long prevTicks = sw.ElapsedTicks;

            while (!host.QuitRequested && hamr.Phase != HamrSessionPhase.Done)
            {
                long nowTicks = sw.ElapsedTicks;
                double realDt = (nowTicks - prevTicks) / (double)Stopwatch.Frequency;
                prevTicks = nowTicks;

                hamr.StepProcessFrame(realDt);
                if (host.QuitRequested || hamr.Phase == HamrSessionPhase.Done)
                {
                    break;
                }

                if (hamr.Phase == HamrSessionPhase.RunningWindow)
                {
                    hamr.StepSimulationTick(SandboxSession.TickSeconds);
                    continue;
                }

                if (hamr.Phase == HamrSessionPhase.SettlingInitial ||
                    hamr.Phase == HamrSessionPhase.SettlingWindowEnd)
                {
                    continue;
                }

                Thread.Sleep(20);
            }

            return host.QuitExitCode;
        }
        catch (ArgumentException ex)
        {
            stderr.WriteLine(ex.Message);
            return 2;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"baddaysim hamr failed: {ex.Message}");
            return 1;
        }
    }

    private static bool TryParseArgs(string[] args, out ParsedArgs parsed, out string? error)
    {
        parsed = new ParsedArgs();
        error = null;

        bool hasPreset = false;
        bool hasScene = false;

        for (int i = 0; i < args.Length;)
        {
            string flag = args[i];
            if (!flag.StartsWith("--", StringComparison.Ordinal))
            {
                error = $"Unexpected argument '{flag}'.";
                return false;
            }
            if (i + 1 >= args.Length)
            {
                error = $"Missing value for option '{flag}'.";
                return false;
            }

            string value = args[i + 1];
            i += 2;

            switch (flag)
            {
                case "--seed":
                    if (!ulong.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed.Seed))
                    {
                        error = $"Invalid --seed '{value}'.";
                        return false;
                    }
                    break;

                case "--session-dir":
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        error = "--session-dir cannot be empty.";
                        return false;
                    }
                    parsed.SessionDir = value;
                    break;

                case "--preset":
                    hasPreset = true;
                    parsed.PresetName = value;
                    break;

                case "--store":
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        error = "--store cannot be empty.";
                        return false;
                    }
                    parsed.StorePath = value;
                    break;

                case "--scene":
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        error = "--scene cannot be empty.";
                        return false;
                    }
                    hasScene = true;
                    parsed.SceneKey = value;
                    break;

                case "--start-mode":
                    if (string.Equals(value, "play", StringComparison.OrdinalIgnoreCase))
                    {
                        parsed.StartPlay = true;
                    }
                    else if (string.Equals(value, "edit", StringComparison.OrdinalIgnoreCase))
                    {
                        parsed.StartPlay = false;
                    }
                    else
                    {
                        error = $"Invalid --start-mode '{value}' (expected play|edit).";
                        return false;
                    }
                    break;

                case "--idle-timeout-s":
                    if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double idleTimeout) ||
                        !double.IsFinite(idleTimeout) || idleTimeout < 0.0)
                    {
                        error = $"Invalid --idle-timeout-s '{value}'.";
                        return false;
                    }
                    parsed.IdleTimeoutS = idleTimeout;
                    break;

                case "--capture-mode":
                    if (!TryParseCaptureMode(value, out HamrCaptureMode captureMode))
                    {
                        error = $"Invalid --capture-mode '{value}' (expected none|frame_only|video_and_frame).";
                        return false;
                    }
                    parsed.CaptureMode = captureMode;
                    break;

                default:
                    error = $"Unknown option '{flag}'.";
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(parsed.SessionDir))
        {
            error = "--session-dir is required.";
            return false;
        }
        if (hasPreset && hasScene)
        {
            error = "--preset and --scene are mutually exclusive.";
            return false;
        }
        if (hasScene && string.IsNullOrWhiteSpace(parsed.StorePath))
        {
            error = "--scene requires --store.";
            return false;
        }
        if (hasPreset)
        {
            try
            {
                _ = BadDayHamrHost.ResolvePreset(parsed.PresetName!);
            }
            catch (ArgumentException ex)
            {
                error = ex.Message;
                return false;
            }
        }

        return true;
    }

    private static bool TryParseCaptureMode(string raw, out HamrCaptureMode mode)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "none":
                mode = HamrCaptureMode.None;
                return true;
            case "frame_only":
                mode = HamrCaptureMode.FrameOnly;
                return true;
            case "video_and_frame":
                mode = HamrCaptureMode.VideoAndFrame;
                return true;
            default:
                mode = HamrCaptureMode.None;
                return false;
        }
    }

    private sealed class ParsedArgs
    {
        public ulong Seed = 1;
        public string SessionDir = string.Empty;
        public string? PresetName;
        public string? StorePath;
        public string? SceneKey;
        public bool StartPlay = true;
        public double IdleTimeoutS = 600.0;
        public HamrCaptureMode CaptureMode = HamrCaptureMode.None;
    }
}
