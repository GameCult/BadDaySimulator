using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using GameCult.Caching;
using GameCult.Thing.Contract;
using GameCult.Thing.Contract.Authoring;
using Godot;
using MessagePack;
using static BadDay.Client.ThingV2Native;

namespace BadDay.Client.Tests;

[CultDocument("bds.thing_v2_smoke.state", "bds.thing_v2_smoke.state")]
[MessagePackObject]
public sealed class ThingV2SmokeState
{
    [Key(0)] public string Status { get; set; } = "Ready";
    [Key(1)] public bool Enabled { get; set; } = true;
    [Key(2)] public double Intensity { get; set; } = 0.5;
    [Key(3)] public string Mode { get; set; } = "a";
    [Key(4)] public string Note { get; set; } = "hello";
}

/// <summary>
/// Headless + windowed verification for <see cref="ThingV2Native"/>, <see cref="ThingV2Session"/>,
/// and <see cref="ThingV2Canvas"/> (ABI v2 + hb-gpu Vulkan host).
/// Supports <c>-- --capture=&lt;png&gt;</c> in windowed forward_plus mode.
/// </summary>
public partial class ThingV2Smoke : Godot.Node
{
    private const int Width = 1280;
    private const int Height = 720;
    private const double WatchdogSeconds = 90;

    private sealed class SmokeContext
    {
        public ThingV2Session Session = null!;
        public StateHandle<ThingV2SmokeState> StateHandle = null!;
        public ThingV2SmokeState State = new();
        public int ButtonClicks;
        public string? PrimarySurfaceKey;
        public string? DeferredTargetKey;
        public bool SwitchWasDeferredWhilePending;
        public bool SwitchStayedPrimaryInHandler;
    }

    private readonly List<string> _failures = new();
    private string? _capturePath;
    private bool _done;
    private ThingV2Canvas _canvas = null!;

    public override void _Ready()
    {
        foreach (string arg in OS.GetCmdlineUserArgs())
        {
            if (arg.StartsWith("--capture=", StringComparison.Ordinal))
                _capturePath = arg["--capture=".Length..];
        }

        _ = RunAsync();
    }

    public override void _Process(double delta)
    {
        if (!_done && Time.GetTicksMsec() > WatchdogSeconds * 1000)
        {
            Check(false, $"watchdog timed out after {WatchdogSeconds}s");
            Finish();
        }
    }

    private async Task RunAsync()
    {
        try
        {
            if (RenderingServer.GetRenderingDevice() is not null)
                DisplayServer.WindowSetSize(new Vector2I(Width, Height));

            var backdrop = new ColorRect
            {
                Name = "Backdrop",
                Color = new Color(0.08f, 0.09f, 0.11f, 1f),
                AnchorRight = 1f,
                AnchorBottom = 1f,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            var bgLayer = new CanvasLayer { Layer = -1 };
            bgLayer.AddChild(backdrop);
            AddChild(bgLayer);

            CheckNativeAbiAndShaders();
            await RunCanvasScenarioAsync();
            await CheckCustomAtlasCanvasAndExitTreeAsync();
            CheckDispatchOutboundExceptionRecovery();
            CheckStrokedPathErrorAndMonotonicFrameId();
            CheckEmptyChunksFullResetGuard();
        }
        catch (Exception e)
        {
            Check(false, $"Unhandled exception: {e}");
        }

        Finish();
    }

    private void CheckNativeAbiAndShaders()
    {
        uint abi = thing_ffi_abi_version();
        Check(abi == 2, $"expected thing_ffi_abi_version() == 2, got {abi}");
        VerifyAbiLayout();

        string hbVer = GetHarfbuzzVersion();
        Check(!string.IsNullOrWhiteSpace(hbVer), "HarfBuzz version must be non-empty");

        string vsShared = GetShaderSource(THING_SHADER_STAGE_VERTEX, THING_SHADER_KIND_SHARED, THING_SHADER_LANG_GLSL);
        string vsDraw = GetShaderSource(THING_SHADER_STAGE_VERTEX, THING_SHADER_KIND_DRAW, THING_SHADER_LANG_GLSL);
        string vsPaint = GetShaderSource(THING_SHADER_STAGE_VERTEX, THING_SHADER_KIND_PAINT, THING_SHADER_LANG_GLSL);
        string fsShared = GetShaderSource(THING_SHADER_STAGE_FRAGMENT, THING_SHADER_KIND_SHARED, THING_SHADER_LANG_GLSL);
        string fsDraw = GetShaderSource(THING_SHADER_STAGE_FRAGMENT, THING_SHADER_KIND_DRAW, THING_SHADER_LANG_GLSL);
        string fsPaint = GetShaderSource(THING_SHADER_STAGE_FRAGMENT, THING_SHADER_KIND_PAINT, THING_SHADER_LANG_GLSL);

        Check(!string.IsNullOrWhiteSpace(vsShared), "GLSL vertex shared shader must be non-empty");
        Check(vsDraw.Length == 0, $"GLSL vertex draw shader must be empty, got {vsDraw.Length}");
        Check(vsPaint.Length == 0, $"GLSL vertex paint shader must be empty, got {vsPaint.Length}");
        Check(!string.IsNullOrWhiteSpace(fsShared), "GLSL fragment shared shader must be non-empty");
        Check(!string.IsNullOrWhiteSpace(fsDraw), "GLSL fragment draw shader must be non-empty");
        Check(!string.IsNullOrWhiteSpace(fsPaint), "GLSL fragment paint shader must be non-empty");

        string builtFrag = ThingV2Canvas.BuildFragmentShaderSource();
        Check(builtFrag.StartsWith("#version 450", StringComparison.Ordinal), "fragment shader must emit #version 450 first");
        int vIdx = builtFrag.IndexOf("#version 450", StringComparison.Ordinal);
        int mIdx = builtFrag.IndexOf("#define HB_GPU_NO_MSAA", StringComparison.Ordinal);
        int aIdx = builtFrag.IndexOf("#define HB_GPU_ATLAS_2D", StringComparison.Ordinal);
        Check(vIdx >= 0 && mIdx > vIdx && aIdx > vIdx, "#version 450 must precede HB_GPU_NO_MSAA and HB_GPU_ATLAS_2D");
        Check(!Regex.IsMatch(builtFrag, @"hb_gpu_atlas_width\s*;\s*$", RegexOptions.Multiline), "raw uniform int hb_gpu_atlas_width must be patched out");

        string customFrag = ThingV2Canvas.BuildFragmentShaderSource(256);
        Check(customFrag.Contains("const int hb_gpu_atlas_width = 256;", StringComparison.Ordinal),
            "BuildFragmentShaderSource(256) must emit const int hb_gpu_atlas_width = 256;");
        int fillIdx = customFrag.IndexOf("vec4 fill_rgba =", StringComparison.Ordinal);
        int stemIdx = customFrag.IndexOf("hb_gpu_stem_darken(", StringComparison.Ordinal);
        int ppemIdx = customFrag.IndexOf("hb_gpu_ppem(", StringComparison.Ordinal);
        int nonShadowGuardIdx = customFrag.IndexOf("if ((flags & 1u) == 0u)", StringComparison.Ordinal);
        Check(fillIdx > 0 && stemIdx > fillIdx, "fill_rgba must be evaluated before hb_gpu_stem_darken");
        Check(nonShadowGuardIdx > 0 && ppemIdx > nonShadowGuardIdx, "hb_gpu_ppem must be guarded against shadow instances");

        string builtVert = ThingV2Canvas.BuildVertexShaderSource();
        Check(builtVert.StartsWith("#version 450", StringComparison.Ordinal), "vertex shader must emit #version 450 first");
    }

    private async Task RunCanvasScenarioAsync()
    {
        _canvas = new ThingV2Canvas { Name = "ThingV2Canvas", CaptureReadback = true };
        AddChild(_canvas);

        Check(_canvas.Layer == 1, $"ThingV2Canvas.Layer must be 1, got {_canvas.Layer}");
        Check(_canvas.GetNode<TextureRect>("ThingV2Composite").MouseFilter == Control.MouseFilterEnum.Ignore,
            "TextureRect MouseFilter must be Ignore");

        var ctx = new SmokeContext { Session = _canvas.Session };
        var wire = ThingWire.ForTypes(typeof(ThingV2SmokeState));

        const string providerId = "bds.smoke";
        var primarySurface = ProviderSurface<SmokeContext>.Define(
            providerId,
            "main",
            1,
            "ThingV2 Smoke",
            ui =>
            {
                var st = ui.State<ThingV2SmokeState>("smoke-state", providerId);
                ctx.StateHandle = st;

                ui.Row(root =>
                {
                    root.Column(card =>
                    {
                        card.Row(header =>
                        {
                            header.Path(
                                36,
                                36,
                                new PathOp[]
                                {
                                    new PathCircle(18, 18, 14, null),
                                    new PathRoundedRect(8, 8, 20, 20, CornerRadii.Uniform(4), null),
                                },
                                cacheKey: 101,
                                fill: new SolidFill(ColorToken.FromRgba(96, 196, 255, 255)),
                                stroke: null,
                                shadow: new GameCult.Thing.Contract.DropShadow(1, 2, 3, ColorToken.FromRgba(0, 0, 0, 140)),
                                id: "smoke-path");

                            header.Text("Thing 2.1 hb-gpu", TextToken.Title, wrap: false, id: "smoke-title");
                        }, new LayoutStyle { Gap = 12, AlignItems = new ItemAlignCenter() }, id: "hdr-row");

                        card.Text(st.Bind(s => s.Status), TextToken.Body, wrap: false, id: "smoke-status");

                        card.TextInput(
                            "hello",
                            (c, _, val) =>
                            {
                                c.State.Note = val;
                                c.Session.AdmitState(c.StateHandle, c.State);
                                return Reply.Complete();
                            },
                            placeholder: "Type here",
                            id: "smoke-input");

                        card.Toggle(
                            st.Bind(s => s.Enabled),
                            (c, _, v) =>
                            {
                                c.State.Enabled = v;
                                c.Session.AdmitState(c.StateHandle, c.State);
                                return Reply.Complete();
                            },
                            id: "smoke-toggle");

                        card.Slider(
                            st.Bind(s => s.Intensity),
                            0.0,
                            1.0,
                            (c, _, v) =>
                            {
                                c.State.Intensity = v;
                                c.Session.AdmitState(c.StateHandle, c.State);
                                return Reply.Complete();
                            },
                            step: 0.05,
                            id: "smoke-slider");

                        card.Select(
                            st.Bind(s => s.Mode),
                            new[]
                            {
                                new SelectOption("a", "Alpha"),
                                new SelectOption("b", "Beta"),
                            },
                            (c, _, v) =>
                            {
                                c.State.Mode = v;
                                c.Session.AdmitState(c.StateHandle, c.State);
                                return Reply.Complete();
                            },
                            id: "smoke-select");

                        card.Row(btns =>
                        {
                            btns.Button("Run Command", (c, _) =>
                            {
                                c.ButtonClicks++;
                                c.State.Status = $"Clicked {c.ButtonClicks}";
                                c.Session.AdmitState(c.StateHandle, c.State);
                                return Reply.Complete();
                            }, id: "smoke-btn");

                            btns.Button("Switch Deferred", (c, _) =>
                            {
                                c.SwitchWasDeferredWhilePending = c.Session.HasPendingResultsToDrain;
                                c.Session.ShowSurface(providerId, c.DeferredTargetKey!);
                                c.SwitchStayedPrimaryInHandler =
                                    string.Equals(c.Session.ActiveSurfaceKey, c.PrimarySurfaceKey, StringComparison.Ordinal)
                                    && c.Session.HasDeferredSurfaceSwitch;
                                return Reply.Complete();
                            }, id: "smoke-switch-btn");
                        }, new LayoutStyle { Gap = 8 }, id: "btn-row");
                    }, new LayoutStyle
                    {
                        Width = Dim.Px(420),
                        Padding = Pad.All(16),
                        Gap = 10,
                        Background = new SolidFill(ColorToken.FromRgba(26, 28, 38, 240)),
                        Border = new Border(new SolidFill(ColorToken.FromRgba(90, 102, 132, 255)), 1.5),
                        Radii = CornerRadii.Uniform(10),
                        Shadow = new GameCult.Thing.Contract.DropShadow(0, 4, 8, ColorToken.FromRgba(0, 0, 0, 170)),
                    }, id: "smoke-card");
                }, new LayoutStyle
                {
                    Padding = Pad.All(24),
                    Width = Dim.Px(Width),
                    Height = Dim.Px(Height),
                }, id: "smoke-root");
            },
            wire);

        var secondarySurface = ProviderSurface<SmokeContext>.Define(
            providerId,
            "alt",
            1,
            "Secondary Surface",
            ui =>
            {
                ui.Column(col =>
                {
                    col.Text("Secondary Surface Active", TextToken.Title, id: "alt-title");
                }, new LayoutStyle
                {
                    Padding = Pad.All(16),
                    Background = new SolidFill(ColorToken.FromRgba(30, 40, 50, 240)),
                    Radii = CornerRadii.Uniform(8),
                }, id: "alt-card");
            },
            wire);

        ctx.PrimarySurfaceKey = primarySurface.Document.RecordKey;
        ctx.DeferredTargetKey = secondarySurface.Document.RecordKey;

        _canvas.Session.RegisterSurface(primarySurface, ctx, show: true);
        _canvas.Session.RegisterSurface(secondarySurface, ctx, show: false);
        _canvas.Session.AdmitState(ctx.StateHandle, ctx.State);

        await Frames(4);

        Check(_canvas.LastCompileError is null, $"unexpected compile error: {_canvas.LastCompileError}");
        Check(_canvas.CompletedFrameId >= 1, $"expected CompletedFrameId >= 1, got {_canvas.CompletedFrameId}");

        // Verify transparent hole vs dock pointer routing.
        var holeMove = new InputEventMouseMotion { Position = new Vector2(960, 360), GlobalPosition = new Vector2(960, 360) };
        _canvas.HandleInputEvent(holeMove);
        Check(!_canvas.WantsPointer, "WantsPointer must be false over transparent hole (960,360)");

        var dockMove = new InputEventMouseMotion { Position = new Vector2(120, 120), GlobalPosition = new Vector2(120, 120) };
        _canvas.HandleInputEvent(dockMove);
        Check(_canvas.WantsPointer, "WantsPointer must be true over dock card (120,120)");

        // Windowed RD verification BEFORE input clicks mutate or switch surfaces!
        if (_canvas.HasRenderingDevice)
        {
            await Frames(3);
            bool hasRb = _canvas.TryReadbackRgba8(out byte[] rgba, out int rw, out int rh, out ulong rbFrame);
            Check(hasRb, "TryReadbackRgba8 must succeed in windowed forward_plus mode");
            if (hasRb)
            {
                Check(rbFrame >= 1, $"readback frameId expected >= 1, got {rbFrame}");
                // Card starts at (24, 24) with padding 16 -> PathNode sits around (40..76, 40..76), Title text around (88..320, 40..76).
                // Hole at (900..1000, 300..400) must be transparent (RGBA == 0,0,0,0).
                int pathNonZero = CountBrightPixels(rgba, rw, rh, 40, 40, 76, 76, minBlue: 120);
                int textNonZero = CountBrightPixels(rgba, rw, rh, 88, 36, 360, 82, minBlue: 150);
                int holeNonZero = CountAnyNonZeroPixels(rgba, rw, rh, 900, 300, 1000, 400);

                Check(pathNonZero > 20, $"expected > 20 PathNode icon pixels in (40..76, 40..76), got {pathNonZero}");
                Check(textNonZero > 20, $"expected > 20 TextNode glyph pixels in (88..360, 36..82), got {textNonZero}");
                Check(holeNonZero == 0, $"expected 0 non-zero pixels in transparent hole (900..1000,300..400), got {holeNonZero}");
            }

            if (!string.IsNullOrEmpty(_capturePath))
            {
                string? dir = Path.GetDirectoryName(_capturePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                await Frames(2);
                Image img = GetViewport().GetTexture().GetImage();
                Error saveErr = img.SavePng(_capturePath);
                Check(saveErr == Error.Ok, $"SavePng('{_capturePath}') failed: {saveErr}");
            }
        }

        // Locate TextInput and Buttons dynamically from compiled GPU instances by y-order / bounds.
        // Push window focus true first so windowed runs launched unfocused keep focus.window == true for IME.
        _canvas.PushFocus(true);
        Vector2? inputPos = FindControlPointByCursor(40, 360, 80, 420, THING_CURSOR_TEXT);
        Check(inputPos.HasValue, "could not locate TextInput control via cursor probe");
        if (inputPos.HasValue)
        {
            ClickAt(inputPos.Value);
            Check(_canvas.WantsKeyboard, "WantsKeyboard must be true when TextInput is focused");
            Check(_canvas.ImeActive, "ImeActive must be true when TextInput is focused");

            // Type "!" into TextInput
            var endKey = new InputEventKey { Keycode = Key.End, Pressed = true };
            var bangKey = new InputEventKey { Keycode = Key.Exclam, Unicode = '!', Pressed = true };
            Check(_canvas.HandleInputEvent(endKey), "End key must be handled when WantsKeyboard is true");
            Check(_canvas.HandleInputEvent(bangKey), "'!' key must be handled when WantsKeyboard is true");
            Check(_canvas.CurrentIme.Text.Contains('!'), $"expected IME text to contain '!', got '{_canvas.CurrentIme.Text}'");

            // Pin Ctrl+A/C/X/Z/Y shortcuts when Godot clears Unicode (< 0x20).
            Check(_canvas.HandleInputEvent(new InputEventKey { Keycode = Key.Z, CtrlPressed = true, Unicode = 0, Pressed = true }),
                "Ctrl+Z must be handled");
            Check(_canvas.CurrentIme.Text == "hello", $"Ctrl+Z expected 'hello', got '{_canvas.CurrentIme.Text}'");

            Check(_canvas.HandleInputEvent(new InputEventKey { Keycode = Key.Y, CtrlPressed = true, Unicode = 25, Pressed = true }),
                "Ctrl+Y must be handled");
            Check(_canvas.CurrentIme.Text == "hello!", $"Ctrl+Y expected 'hello!', got '{_canvas.CurrentIme.Text}'");

            Check(_canvas.HandleInputEvent(new InputEventKey { Keycode = Key.A, CtrlPressed = true, Unicode = 0, Pressed = true }),
                "Ctrl+A must be handled");
            Check(_canvas.CurrentIme.SelectionStart == 0 && _canvas.CurrentIme.SelectionEnd == (uint)_canvas.CurrentIme.Text.Length,
                $"Ctrl+A expected full selection [0..{_canvas.CurrentIme.Text.Length}], got [{_canvas.CurrentIme.SelectionStart}..{_canvas.CurrentIme.SelectionEnd}]");

            Check(_canvas.HandleInputEvent(new InputEventKey { Keycode = Key.C, CtrlPressed = true, Unicode = 3, Pressed = true }),
                "Ctrl+C must be handled");
            Check(_canvas.LastStepResult?.Clipboard == "hello!",
                $"Ctrl+C expected clipboard 'hello!', got '{_canvas.LastStepResult?.Clipboard}'");

            Check(_canvas.HandleInputEvent(new InputEventKey { Keycode = Key.X, CtrlPressed = true, Unicode = 24, Pressed = true }),
                "Ctrl+X must be handled");
            Check(_canvas.LastStepResult?.Clipboard == "hello!",
                $"Ctrl+X expected clipboard 'hello!', got '{_canvas.LastStepResult?.Clipboard}'");
            Check(_canvas.CurrentIme.Text.Length == 0,
                $"Ctrl+X expected empty text after cut, got '{_canvas.CurrentIme.Text}'");

            Check(_canvas.HandleInputEvent(new InputEventKey { Keycode = Key.Z, CtrlPressed = true, Unicode = 26, Pressed = true }),
                "Ctrl+Z restore after cut must be handled");
            Check(_canvas.CurrentIme.Text == "hello!",
                $"Ctrl+Z after cut expected 'hello!', got '{_canvas.CurrentIme.Text}'");

            // Click in transparent hole: must return false (passthrough) AND blur TextInput!
            var holeDown = new InputEventMouseButton
            {
                ButtonIndex = MouseButton.Left,
                Pressed = true,
                Position = new Vector2(960, 360),
                GlobalPosition = new Vector2(960, 360),
                ButtonMask = MouseButtonMask.Left,
            };
            bool holeHandled = _canvas.HandleInputEvent(holeDown);
            Check(!holeHandled, "PointerDown in transparent hole must return false (not consumed)");
            Check(!_canvas.WantsPointer, "WantsPointer must be false in transparent hole");
            Check(!_canvas.WantsKeyboard, "WantsKeyboard must become false after hole click blurs TextInput");
            Check(!_canvas.ImeActive, "ImeActive must become false after hole click blurs TextInput");

            var holeUp = new InputEventMouseButton
            {
                ButtonIndex = MouseButton.Left,
                Pressed = false,
                Position = new Vector2(960, 360),
                GlobalPosition = new Vector2(960, 360),
            };
            _canvas.HandleInputEvent(holeUp);
        }

        // Locate "Run Command" button (first pointer-cursor hit in the bottom row).
        Vector2? btnPos = FindControlPointByCursor(40, 260, 120, 440, THING_CURSOR_POINTER, scanBottomUp: true, firstX: 60);
        Check(btnPos.HasValue, "could not locate Run Command button via cursor probe");
        if (btnPos.HasValue)
        {
            int beforeClicks = ctx.ButtonClicks;
            ClickAt(btnPos.Value);
            Check(ctx.ButtonClicks == beforeClicks + 1, $"expected CommandInvocation handler to fire (before={beforeClicks}, after={ctx.ButtonClicks})");

            // Probe "Switch Deferred" button to the right of Run Command button (deferred until CommandResult drains).
            Vector2? switchPos = FindControlPointByCursor((int)btnPos.Value.X + 90, 420, (int)btnPos.Value.Y - 6, (int)btnPos.Value.Y + 6, THING_CURSOR_POINTER);
            Check(switchPos.HasValue, "could not locate Switch Deferred button via cursor probe");
            if (switchPos.HasValue)
            {
                ClickAt(switchPos.Value);
                await Frames(2);
                Check(ctx.SwitchWasDeferredWhilePending, "ShowSurface must observe _pendingResultsToDrain > 0 inside CommandHandler");
                Check(ctx.SwitchStayedPrimaryInHandler, "ShowSurface must defer switch while CommandResult drains");
                Check(!_canvas.Session.HasPendingResultsToDrain, "pending CommandResult count must drain to 0");
                Check(!_canvas.Session.HasDeferredSurfaceSwitch, "deferred surface switch must flush after CommandResult drains");
                Check(_canvas.Session.ActiveSurfaceKey == ctx.DeferredTargetKey,
                    $"expected secondarySurface '{ctx.DeferredTargetKey}' active after drain, got '{_canvas.Session.ActiveSurfaceKey}'");
                Check(_canvas.LastCompileError is null, "deferred surface switch must step and compile cleanly");
            }
        }
    }

    private Vector2? FindControlPointByCursor(int x0, int x1, int y0, int y1, uint wantCursor, bool scanBottomUp = false, int? firstX = null)
    {
        int xStart = firstX ?? x0;
        if (scanBottomUp)
        {
            for (int y = y1; y >= y0; y -= 6)
            {
                for (int x = xStart; x <= x1; x += 12)
                {
                    _canvas.HandleInputEvent(new InputEventMouseMotion { Position = new Vector2(x, y), GlobalPosition = new Vector2(x, y) });
                    if (_canvas.CursorShape == wantCursor)
                        return new Vector2(x, y);
                }
            }
        }
        else
        {
            for (int y = y0; y <= y1; y += 6)
            {
                for (int x = xStart; x <= x1; x += 12)
                {
                    _canvas.HandleInputEvent(new InputEventMouseMotion { Position = new Vector2(x, y), GlobalPosition = new Vector2(x, y) });
                    if (_canvas.CursorShape == wantCursor)
                        return new Vector2(x, y);
                }
            }
        }
        return null;
    }

    private void ClickAt(Vector2 pos)
    {
        _canvas.HandleInputEvent(new InputEventMouseButton
        {
            ButtonIndex = MouseButton.Left,
            Pressed = true,
            Position = pos,
            GlobalPosition = pos,
            ButtonMask = MouseButtonMask.Left,
        });
        _canvas.HandleInputEvent(new InputEventMouseButton
        {
            ButtonIndex = MouseButton.Left,
            Pressed = false,
            Position = pos,
            GlobalPosition = pos,
        });
    }

    private async Task CheckCustomAtlasCanvasAndExitTreeAsync()
    {
        using var customSession = new ThingV2Session(16_384, 12_288, 10_240, 256, "renderer.custom_atlas", 5000);
        var gradSurface = ProviderSurface.Define("bds.custom", "grad", 1, "Gradient", ui =>
        {
            ui.Path(
                48,
                48,
                new PathOp[] { new PathCircle(24, 24, 20, null) },
                cacheKey: 202,
                fill: new GameCult.Thing.Contract.Gradient(
                    new LinearGradient(0, 0, 48, 48),
                    new[]
                    {
                        new GradientStop(0.0, ColorToken.FromRgba(240, 90, 60, 255)),
                        new GradientStop(1.0, ColorToken.FromRgba(60, 140, 255, 255)),
                    }),
                stroke: null,
                id: "custom-grad-path");
        });
        customSession.RegisterSurface(gradSurface, show: true);

        var tempCanvas = new ThingV2Canvas { Name = "ThingV2CustomTemp" };
        tempCanvas.AttachSession(customSession, takeOwnership: false);
        AddChild(tempCanvas);
        await Frames(3);

        Check(tempCanvas.LastCompileError is null, $"custom atlas canvas compile error: {tempCanvas.LastCompileError}");
        Check(tempCanvas.CompletedFrameId >= 1, $"custom atlas canvas CompletedFrameId expected >= 1, got {tempCanvas.CompletedFrameId}");

        // Queue a render frame right before removing from SceneTree to exercise _ExitTree guard & render-thread teardown.
        tempCanvas.MarkDirty();
        tempCanvas.StepAndCompileNow();
        RemoveChild(tempCanvas);
        tempCanvas.QueueFree();
        await Frames(3);
    }

    private void CheckDispatchOutboundExceptionRecovery()
    {
        using var session = new ThingV2Session("renderer.dispatch_recovery");
        var surfA = ProviderSurface.Define("bds.err", "a", 1, "A", ui =>
        {
            ui.Column(col =>
            {
                col.Button("Throw", _ => throw new NotSupportedException("intentional handler failure"), id: "err-btn");
            }, new LayoutStyle { Padding = Pad.All(8) }, id: "err-col");
        });
        var surfB = ProviderSurface.Define("bds.err", "b", 1, "B", ui => ui.Text("Recovered", TextToken.Body, id: "ok-txt"));

        session.RegisterSurface(surfA, show: true);
        session.RegisterSurface(surfB, show: false);
        session.StepAndCompileGpu(10, 320, 240, 1f, 0, out _, out _);

        session.PushInput(new ThingInput { kind = THING_INPUT_POINTER_DOWN, x = 24f, y = 20f, button = THING_BUTTON_PRIMARY });
        session.Step(20, 320, 240, 1f);
        session.PushInput(new ThingInput { kind = THING_INPUT_POINTER_UP, x = 24f, y = 20f, button = THING_BUTTON_PRIMARY });
        ThingStepResult step = session.Step(30, 320, 240, 1f);
        Check(step.OutboundInvocations.Length == 1, $"expected 1 outbound invocation from Throw button, got {step.OutboundInvocations.Length}");

        bool threw = false;
        try
        {
            session.DispatchOutbound(step);
        }
        catch (NotSupportedException ex) when (ex.Message == "intentional handler failure")
        {
            threw = true;
        }
        Check(threw, "DispatchOutbound must propagate handler exception");
        Check(!session.HasPendingResultsToDrain, "DispatchOutbound exception must not leak _pendingResultsToDrain > 0");

        session.ShowSurface(surfB.Document.ProviderId, surfB.Document.RecordKey);
        Check(session.ActiveSurfaceKey == surfB.Document.RecordKey && !session.HasDeferredSurfaceSwitch,
            $"ShowSurface after failed DispatchOutbound must switch immediately to '{surfB.Document.RecordKey}', got '{session.ActiveSurfaceKey}' (deferred={session.HasDeferredSurfaceSwitch})");

        session.StepAndCompileGpu(40, 320, 240, 1f, 1, out var snapB, out var errB);
        Check(snapB is not null && errB is null, $"recovered surface B failed to compile: {errB}");
    }

    private void CheckStrokedPathErrorAndMonotonicFrameId()
    {
        using var session = new ThingV2Session("renderer.stroked_probe");
        var validSurf = ProviderSurface.Define("bds.probe", "valid", 1, "Valid", ui =>
        {
            ui.Path(24, 24, new PathOp[] { new PathCircle(12, 12, 8, null) },
                fill: new SolidFill(ColorToken.FromRgba(255, 255, 255, 255)),
                stroke: null);
        });
        var strokedSurf = ProviderSurface.Define("bds.probe", "stroked", 1, "Stroked", ui =>
        {
            ui.Path(24, 24, new PathOp[] { new PathCircle(12, 12, 8, null) },
                fill: new SolidFill(ColorToken.FromRgba(255, 255, 255, 255)),
                stroke: new StrokeStyle(2.0, new StrokeCapRound(), new StrokeJoinRound(), 4.0));
        });

        session.RegisterSurface(validSurf, show: true);
        session.RegisterSurface(strokedSurf, show: false);

        session.StepAndCompileGpu(10, 320, 240, 1f, 0, out var snap1, out var err1);
        Check(snap1 is not null && err1 is null && snap1.FrameId == 1, "valid PathNode (stroke: null) must compile with frame_id=1 and zero compile errors");

        session.ShowSurface(strokedSurf.Document.ProviderId, strokedSurf.Document.RecordKey);
        session.StepAndCompileGpu(20, 320, 240, 1f, 1, out var snap2, out var err2);
        Check(snap2 is null && err2 is { Kind: THING_COMPILE_ERR_UNSUPPORTED_STROKED },
            $"PathNode with stroke != null must fail with THING_COMPILE_ERR_UNSUPPORTED_STROKED, got {err2}");

        // Switch back to valid surface; frame_id must have advanced monotonically past the failed frame 2 to frame 3.
        session.ShowSurface(validSurf.Document.ProviderId, validSurf.Document.RecordKey);
        session.StepAndCompileGpu(30, 320, 240, 1f, 1, out var snap3, out var err3);
        Check(snap3 is not null && err3 is null && snap3.FrameId == 3,
            $"after THING_ERR_COMPILE, subsequent compile must advance frame_id monotonically to 3, got {snap3?.FrameId}");
    }

    private void CheckEmptyChunksFullResetGuard()
    {
        // Exercise chunks_len == 0 && full_reset == 1 (staging_bytes_ptr == NULL) directly through ThingV2Session.StepAndCompileGpu.
        using var tight = new ThingV2Session(2048, 1024, 900, 64, "renderer.reset_guard", 5000);
        var small = ProviderSurface.Define("bds.tight", "small", 1, "Small", ui => ui.Text("Hi", TextToken.Body));
        var big = ProviderSurface.Define("bds.tight", "big", 1, "Big", ui =>
            ui.Text("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789abcdefghijklmnopqrstuvwxyz", TextToken.Body));

        tight.RegisterSurface(small, show: true);
        tight.RegisterSurface(big, show: false);

        tight.StepAndCompileGpu(10, 320, 200, 1f, 0, out var snap1, out var err1);
        Check(snap1 is not null && err1 is null, $"tight compile 1 failed: {err1}");

        tight.ShowSurface(big.Document.ProviderId, big.Document.RecordKey);
        tight.StepAndCompileGpu(20, 320, 200, 1f, 0, out var snap2, out var err2);
        Check(snap2 is null && err2 is { Kind: THING_COMPILE_ERR_PERSISTENT_FULL },
            $"expected PersistentAtlasFull on big surface, got {err2}");

        // Clear surface (zero glyph allocations) and compile with completed_frame_id=1 -> full_reset==true and chunks_len==0!
        tight.ClearSurface(purgeDrafts: true);
        tight.StepAndCompileGpu(30, 320, 200, 1f, 1, out var snap3, out var err3);
        Check(snap3 is not null && err3 is null, $"tight compile 3 after reset failed: {err3}");
        if (snap3 is not null)
        {
            Check(snap3.AtlasDelta.FullReset, "expected AtlasDelta.FullReset == true");
            Check(snap3.AtlasDelta.Chunks.Length == 0 && snap3.AtlasDelta.StagingBytes.Length == 0,
                $"expected chunks_len==0 && staging_bytes_len==0, got chunks={snap3.AtlasDelta.Chunks.Length}, bytes={snap3.AtlasDelta.StagingBytes.Length}");
        }
    }

    private static int CountBrightPixels(byte[] rgba, int w, int h, int x0, int y0, int x1, int y1, byte minBlue)
    {
        int count = 0;
        int cx0 = Math.Clamp(x0, 0, w - 1);
        int cx1 = Math.Clamp(x1, 0, w);
        int cy0 = Math.Clamp(y0, 0, h - 1);
        int cy1 = Math.Clamp(y1, 0, h);
        for (int y = cy0; y < cy1; y++)
        {
            int row = y * w * 4;
            for (int x = cx0; x < cx1; x++)
            {
                int idx = row + x * 4;
                if (rgba[idx + 3] > 20 && rgba[idx + 2] >= minBlue)
                    count++;
            }
        }
        return count;
    }

    private static int CountAnyNonZeroPixels(byte[] rgba, int w, int h, int x0, int y0, int x1, int y1)
    {
        int count = 0;
        int cx0 = Math.Clamp(x0, 0, w - 1);
        int cx1 = Math.Clamp(x1, 0, w);
        int cy0 = Math.Clamp(y0, 0, h - 1);
        int cy1 = Math.Clamp(y1, 0, h);
        for (int y = cy0; y < cy1; y++)
        {
            int row = y * w * 4;
            for (int x = cx0; x < cx1; x++)
            {
                int idx = row + x * 4;
                if (rgba[idx] != 0 || rgba[idx + 1] != 0 || rgba[idx + 2] != 0 || rgba[idx + 3] != 0)
                    count++;
            }
        }
        return count;
    }

    private async Task Frames(int n)
    {
        for (int i = 0; i < n; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }

    private void Check(bool ok, string failure)
    {
        if (!ok) _failures.Add(failure);
    }

    private void Finish()
    {
        if (_done) return;
        _done = true;
        foreach (string f in _failures)
            GD.PrintErr("THING V2 SMOKE FAIL: " + f);
        GD.Print(_failures.Count == 0 ? "THING V2 SMOKE PASS" : $"THING V2 SMOKE FAILED ({_failures.Count})");
        GetTree().Quit(_failures.Count == 0 ? 0 : 1);
    }
}
