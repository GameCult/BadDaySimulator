using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using Godot;
using static BadDay.Client.ThingV2Native;

namespace BadDay.Client;

/// <summary>
/// Godot 4.7 Forward+ (<c>RenderingDevice</c>) host layer for Thing 2.1 ABI v2 + <c>hb-gpu</c>.
/// Runs at <see cref="CanvasLayer.Layer"/> = 1 above <c>Look.CreatePost()</c> (Layer = -1),
/// pumps <see cref="ThingV2Session"/>, routes pointer/wheel/keyboard events, drains a FIFO
/// <see cref="ThingGpuFrameSnapshot"/> queue on the render thread, and composites an offscreen
/// <c>R8G8B8A8Unorm</c> target via <c>PremultAlpha</c> <see cref="TextureRect"/> (no-op when RD is null).
/// </summary>
public partial class ThingV2Canvas : CanvasLayer
{
    private const int MinSsboWords = 64;

    private ThingV2Session? _session;
    private bool _ownsSession;
    private TextureRect _rect = null!;
    private Texture2Drd? _texture2Drd;
    private RenderingDevice? _rd;

    private readonly record struct QueuedGpuFrame(
        ThingGpuFrameSnapshot Snapshot,
        Vector2 LogicalSize,
        Vector2I PhysSize);

    private readonly object _syncLock = new();
    private readonly Queue<QueuedGpuFrame> _frameQueue = new();
    private long _completedFrameId;
    private int _exited;

    private byte[] _atlasMirror = Array.Empty<byte>();
    private bool _atlasMirrorInitialized;
    private uint _atlasTexW;
    private uint _atlasTexH;

    private bool _dirty = true;
    private bool _needsGpuCompile;
    private bool _pointerCapturedByThing;
    private long? _nextWakeMs;
    private Vector2I _lastViewportPhys = Vector2I.Zero;
    private Vector2 _lastViewportLogical = Vector2.Zero;
    private uint _lastCursorShape = THING_CURSOR_DEFAULT;

    // Render-thread GPU resources (only touched on render thread or when RD is valid during cleanup)
    private Rid _shaderRid;
    private Rid _pipelineRid;
    private Rid _samplerRid;
    private Rid _atlasTexRid;
    private Rid _colorTexRid;
    private Rid _framebufferRid;
    private Rid _uniformSetRid;
    private Rid _instSsboRid;
    private Rid _clipSsboRid;
    private Rid _stopSsboRid;
    private long _framebufferFormat = RenderingDevice.InvalidFormatId;
    private int _colorTexW;
    private int _colorTexH;
    private int _instSsboWords;
    private int _clipSsboWords;
    private int _stopSsboWords;
    private bool _gpuInitFailed;

    private readonly object _readbackLock = new();
    private byte[]? _readbackRgba;
    private int _readbackW;
    private int _readbackH;
    private ulong _readbackFrameId;

    public bool WantsPointer { get; private set; }
    public bool WantsKeyboard { get; private set; }
    public bool ImeActive { get; private set; }
    public uint CursorShape { get; private set; }
    public bool CaptureReadback { get; set; }
    public Func<bool>? IsExternalDragActive { get; set; }

    internal ThingImeState CurrentIme { get; private set; }
    internal ThingStepResult? LastStepResult { get; private set; }
    internal ThingCompileFailure? LastCompileError { get; private set; }
    internal ulong CompletedFrameId => (ulong)Interlocked.Read(ref _completedFrameId);
    internal bool HasRenderingDevice => _rd is not null;

    internal ThingV2Session Session => EnsureSession();

    public ThingV2Canvas()
    {
        Layer = 1;
    }

    internal ThingV2Session EnsureSession()
    {
        if (_session is null)
        {
            _session = new ThingV2Session();
            _ownsSession = true;
        }
        return _session;
    }

    internal void AttachSession(ThingV2Session session, bool takeOwnership = true)
    {
        if (session is null) throw new ArgumentNullException(nameof(session));
        if (_ownsSession && _session is not null && !ReferenceEquals(_session, session))
            _session.Dispose();
        _session = session;
        _ownsSession = takeOwnership;
        MarkDirty();
    }

    public void MarkDirty() => _dirty = true;

    public override void _Ready()
    {
        EnsureSession();

        _rect = new TextureRect
        {
            Name = "ThingV2Composite",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            AnchorLeft = 0f,
            AnchorTop = 0f,
            AnchorRight = 1f,
            AnchorBottom = 1f,
            OffsetLeft = 0f,
            OffsetTop = 0f,
            OffsetRight = 0f,
            OffsetBottom = 0f,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.Scale,
            Material = new CanvasItemMaterial
            {
                BlendMode = CanvasItemMaterial.BlendModeEnum.PremultAlpha,
            },
        };
        AddChild(_rect);

        _rd = RenderingServer.GetRenderingDevice();
        if (_rd is not null)
        {
            _texture2Drd = new Texture2Drd();
            _rect.Texture = _texture2Drd;
        }

        _dirty = true;
    }

    public override void _Process(double delta)
    {
        if (Volatile.Read(ref _exited) != 0 || _session is null) return;

        var (logicalSize, physSize, scale) = ReadViewportMetrics();
        if (logicalSize != _lastViewportLogical || physSize != _lastViewportPhys)
        {
            _lastViewportLogical = logicalSize;
            _lastViewportPhys = physSize;
            _dirty = true;
        }

        long nowMs = (long)Time.GetTicksMsec();
        if (_dirty || (_nextWakeMs.HasValue && nowMs >= _nextWakeMs.Value))
            StepInternal(nowMs, logicalSize, scale);

        if (_needsGpuCompile)
            CompileAndDispatchInternal(physSize, logicalSize);
    }

    public override void _Notification(int what)
    {
        if (Volatile.Read(ref _exited) != 0 || _session is null) return;

        if (what == NotificationApplicationFocusIn || what == NotificationWMWindowFocusIn)
        {
            PushFocus(true);
        }
        else if (what == NotificationApplicationFocusOut || what == NotificationWMWindowFocusOut)
        {
            PushFocus(false);
        }
    }

    internal void PushFocus(bool focused)
    {
        if (Volatile.Read(ref _exited) != 0 || _session is null) return;
        _session.PushInput(new ThingInput
        {
            kind = THING_INPUT_FOCUS,
            focused = focused ? 1u : 0u,
        });
        StepNow();
    }

    public override void _Input(InputEvent e)
    {
        if (HandleInputEvent(e))
            GetViewport()?.SetInputAsHandled();
    }

    /// <summary>
    /// Forwards a Godot <see cref="InputEvent"/> to the Thing host and returns whether the host
    /// claimed it. Transparent holes (<c>WantsPointer == false</c>) return <c>false</c> and blur
    /// any focused <c>TextInput</c> via Thing Core's pointer-down hit-test.
    /// </summary>
    internal virtual bool HandleInputEvent(InputEvent e)
    {
        if (Volatile.Read(ref _exited) != 0 || _session is null || e is null) return false;

        switch (e)
        {
            case InputEventMouseButton mb:
            {
                Vector2 pos = ToLogicalUi(mb.Position);
                uint mods = ToThingModifiers(mb);

                if (mb.ButtonIndex is MouseButton.WheelUp or MouseButton.WheelDown or MouseButton.WheelLeft or MouseButton.WheelRight)
                {
                    if (!mb.Pressed) return false;
                    if (IsExternalDragActive?.Invoke() == true && !_pointerCapturedByThing) return false;
                    float factor = mb.Factor > 0f ? mb.Factor : 1f;
                    float dx = 0f, dy = 0f;
                    if (mb.ButtonIndex == MouseButton.WheelDown) dy = factor;
                    else if (mb.ButtonIndex == MouseButton.WheelUp) dy = -factor;
                    else if (mb.ButtonIndex == MouseButton.WheelRight) dx = factor;
                    else if (mb.ButtonIndex == MouseButton.WheelLeft) dx = -factor;

                    _session.PushInput(new ThingInput
                    {
                        kind = THING_INPUT_WHEEL,
                        x = pos.X,
                        y = pos.Y,
                        dx = dx,
                        dy = dy,
                        wheel_unit = THING_WHEEL_LINES,
                        modifiers = mods,
                    });
                    StepNow();
                    return WantsPointer;
                }

                uint? btn = mb.ButtonIndex switch
                {
                    MouseButton.Left => THING_BUTTON_PRIMARY,
                    MouseButton.Right => THING_BUTTON_SECONDARY,
                    MouseButton.Middle => THING_BUTTON_MIDDLE,
                    _ => null,
                };
                if (btn is null) return false;
                if (IsExternalDragActive?.Invoke() == true && !_pointerCapturedByThing) return false;

                _session.PushInput(new ThingInput
                {
                    kind = mb.Pressed ? THING_INPUT_POINTER_DOWN : THING_INPUT_POINTER_UP,
                    x = pos.X,
                    y = pos.Y,
                    button = btn.Value,
                    modifiers = mods,
                });
                StepNow();

                if (mb.Pressed)
                {
                    _pointerCapturedByThing = WantsPointer;
                    return WantsPointer;
                }

                bool wasCaptured = _pointerCapturedByThing;
                _pointerCapturedByThing = false;
                return wasCaptured;
            }

            case InputEventMouseMotion mm:
            {
                if (IsExternalDragActive?.Invoke() == true && !_pointerCapturedByThing) return false;
                Vector2 pos = ToLogicalUi(mm.Position);
                _session.PushInput(new ThingInput
                {
                    kind = THING_INPUT_POINTER_MOVE,
                    x = pos.X,
                    y = pos.Y,
                    modifiers = ToThingModifiers(mm),
                });
                StepNow();
                return _pointerCapturedByThing;
            }

            case InputEventKey key:
            {
                if (!WantsKeyboard) return false;
                if (!key.Pressed) return true;

                uint mods = ToThingModifiers(key);
                uint unicode = (uint)key.Unicode;
                if (TryMapGodotKey(key.Keycode, unicode, key.CtrlPressed, out uint keyKind, out uint keyCode))
                {
                    _session.PushInput(new ThingInput
                    {
                        kind = THING_INPUT_KEY,
                        key_kind = keyKind,
                        key_code = keyCode,
                        modifiers = mods,
                        repeat = key.Echo ? 1u : 0u,
                    });
                }

                if (unicode >= 0x20u && unicode != 0x7Fu && !key.CtrlPressed && !key.AltPressed && !key.MetaPressed)
                {
                    string text = char.ConvertFromUtf32((int)unicode);
                    _session.PushTextInput(THING_INPUT_TEXT, text);
                }

                StepNow();
                return true;
            }

            default:
                return false;
        }
    }

    internal ThingStepResult StepNow()
    {
        var (logicalSize, _, scale) = ReadViewportMetrics();
        long nowMs = (long)Time.GetTicksMsec();
        return StepInternal(nowMs, logicalSize, scale);
    }

    internal bool StepAndCompileNow()
    {
        var (logicalSize, physSize, scale) = ReadViewportMetrics();
        long nowMs = (long)Time.GetTicksMsec();
        StepInternal(nowMs, logicalSize, scale);
        return CompileAndDispatchInternal(physSize, logicalSize);
    }

    private ThingStepResult StepInternal(long nowMs, Vector2 logicalSize, float scale)
    {
        var session = EnsureSession();
        ThingStepResult step = session.Step(nowMs, logicalSize.X, logicalSize.Y, scale);
        if (session.DispatchOutbound(step) > 0)
            step = session.Step(nowMs, logicalSize.X, logicalSize.Y, scale);

        ApplyStepResult(step);
        _dirty = false;
        _needsGpuCompile = true;
        return step;
    }

    private void ApplyStepResult(ThingStepResult step)
    {
        LastStepResult = step;
        WantsPointer = step.WantsPointer;
        WantsKeyboard = step.WantsKeyboard;
        ImeActive = step.Ime.Active;
        CursorShape = step.CursorShape;
        CurrentIme = step.Ime;
        _nextWakeMs = step.NextWakeMs;

        if (step.Clipboard is not null && DisplayServer.GetName() != "headless")
            DisplayServer.ClipboardSet(step.Clipboard);

        if (step.CursorShape != _lastCursorShape)
        {
            _lastCursorShape = step.CursorShape;
            if (DisplayServer.GetName() != "headless")
            {
                Input.SetDefaultCursorShape(step.CursorShape switch
                {
                    THING_CURSOR_POINTER => Input.CursorShape.PointingHand,
                    THING_CURSOR_TEXT => Input.CursorShape.Ibeam,
                    THING_CURSOR_EW_RESIZE => Input.CursorShape.Hsize,
                    THING_CURSOR_NS_RESIZE => Input.CursorShape.Vsize,
                    _ => Input.CursorShape.Arrow,
                });
            }
        }
    }

    private bool CompileAndDispatchInternal(Vector2I physSize, Vector2 logicalSize)
    {
        if (Volatile.Read(ref _exited) != 0) return false;

        var session = EnsureSession();
        ulong completed = CompletedFrameId;
        if (!session.TryCompileGpu(completed, out ThingGpuFrameSnapshot? snapshot, out ThingCompileFailure? err))
        {
            LastCompileError = err;
            _needsGpuCompile = false;
            return false;
        }

        LastCompileError = null;
        _needsGpuCompile = false;
        if (snapshot is null) return false;

        if (_rd is null)
        {
            // Headless null-RD fallback: apply delta to CPU mirror and advance completed_frame_id monotonically.
            ApplyAtlasDeltaToMirror(snapshot.AtlasDelta, checked((int)((long)snapshot.AtlasTotalTexels * 8L)));
            RetireCompletedFrameId(snapshot.FrameId);
            return true;
        }

        lock (_syncLock)
        {
            if (Volatile.Read(ref _exited) != 0) return false;
            _frameQueue.Enqueue(new QueuedGpuFrame(snapshot, logicalSize, physSize));
        }

        RenderingServer.CallOnRenderThread(Callable.From(RenderOnRenderThread));
        return true;
    }

    private (Vector2 LogicalSize, Vector2I PhysSize, float Scale) ReadViewportMetrics()
    {
        Viewport? vp = GetViewport();
        Vector2 logical = vp?.GetVisibleRect().Size ?? new Vector2(1280f, 720f);
        if (logical.X < 1f || logical.Y < 1f)
            logical = new Vector2(1280f, 720f);

        Vector2I phys = Vector2I.Zero;
        if (_rd is not null)
        {
            Window? win = GetWindow();
            if (win is not null && win.Size.X > 0 && win.Size.Y > 0)
                phys = win.Size;
        }
        if (phys.X <= 0 || phys.Y <= 0)
            phys = new Vector2I(Mathf.Max(1, Mathf.RoundToInt(logical.X)), Mathf.Max(1, Mathf.RoundToInt(logical.Y)));

        float scale = logical.X > 0f ? phys.X / logical.X : 1f;
        if (!float.IsFinite(scale) || scale <= 0f) scale = 1f;
        return (logical, phys, scale);
    }

    private Vector2 ToLogicalUi(Vector2 pos)
    {
        Viewport? vp = GetViewport();
        if (vp is null) return pos;
        Vector2 visibleSize = vp.GetVisibleRect().Size;
        if (visibleSize.X <= 0f || visibleSize.Y <= 0f) return pos;
        return vp.GetCanvasTransform().AffineInverse() * pos;
    }

    private void RenderOnRenderThread()
    {
        if (Volatile.Read(ref _exited) != 0 || _rd is null || _gpuInitFailed) return;

        List<QueuedGpuFrame> batch;
        lock (_syncLock)
        {
            if (Volatile.Read(ref _exited) != 0 || _frameQueue.Count == 0) return;
            batch = new List<QueuedGpuFrame>(_frameQueue.Count);
            while (_frameQueue.Count > 0)
                batch.Add(_frameQueue.Dequeue());
        }

        QueuedGpuFrame latestFrame = batch[^1];
        ThingGpuFrameSnapshot latest = latestFrame.Snapshot;
        Vector2 logicalSize = latestFrame.LogicalSize;
        Vector2I physSize = latestFrame.PhysSize;

        if (!EnsureGpuPipelineAndTargets(physSize.X, physSize.Y, latest.AtlasTex2DWidth, latest.AtlasTex2DHeight))
            return;

        // Apply EVERY queued AtlasDelta in ascending frame_id order so no chunk/reset is lost.
        bool atlasDirty = false;
        foreach (QueuedGpuFrame queued in batch)
        {
            ThingGpuFrameSnapshot snap = queued.Snapshot;
            if (ApplyAtlasDeltaToMirror(snap.AtlasDelta, checked((int)((long)snap.AtlasTotalTexels * 8L))))
                atlasDirty = true;
        }

        if (atlasDirty)
        {
            Error err = _rd.TextureUpdate(_atlasTexRid, 0, _atlasMirror);
            if (err != Error.Ok)
                GD.PushError($"ThingV2Canvas: atlas TextureUpdate failed: {err}");
        }
        EnsureSsboCapacities(latest);

        if (latest.InstanceWords.Length > 0)
        {
            byte[] instBytes = MemoryMarshal.AsBytes(latest.InstanceWords.AsSpan()).ToArray();
            _rd.BufferUpdate(_instSsboRid, 0, (uint)instBytes.Length, instBytes);
        }
        if (latest.ClipWords.Length > 0)
        {
            byte[] clipBytes = MemoryMarshal.AsBytes(latest.ClipWords.AsSpan()).ToArray();
            _rd.BufferUpdate(_clipSsboRid, 0, (uint)clipBytes.Length, clipBytes);
        }
        if (latest.StopWords.Length > 0)
        {
            byte[] stopBytes = MemoryMarshal.AsBytes(latest.StopWords.AsSpan()).ToArray();
            _rd.BufferUpdate(_stopSsboRid, 0, (uint)stopBytes.Length, stopBytes);
        }

        EnsureUniformSet();

        Span<Color> clearColors = stackalloc Color[1];
        clearColors[0] = new Color(0f, 0f, 0f, 0f);
        long drawList = _rd.DrawListBegin(
            _framebufferRid,
            RenderingDevice.DrawFlags.ClearColorAll,
            clearColors,
            1f,
            0u,
            null,
            0u);

        _rd.DrawListBindRenderPipeline(drawList, _pipelineRid);
        _rd.DrawListBindUniformSet(drawList, _uniformSetRid, 0u);

        float physW = _colorTexW;
        float physH = _colorTexH;
        float logW = MathF.Max(1f, logicalSize.X);
        float logH = MathF.Max(1f, logicalSize.Y);
        float sx = physW / logW;
        float sy = physH / logH;

        Span<byte> pushBuf = stackalloc byte[96];
        WritePushHeader(pushBuf, logW, logH, physW, physH);

        foreach (ThingGpuBatch b in latest.Batches)
        {
            if (b.count == 0) continue;
            if (b.kind == THING_BATCH_IMAGE || b.kind == THING_BATCH_EMBED) continue;

            if (b.has_scissor != 0)
            {
                float x0 = Math.Clamp(b.scissor.x * sx, 0f, physW);
                float y0 = Math.Clamp(b.scissor.y * sy, 0f, physH);
                float x1 = Math.Clamp((b.scissor.x + b.scissor.w) * sx, 0f, physW);
                float y1 = Math.Clamp((b.scissor.y + b.scissor.h) * sy, 0f, physH);
                float sw = MathF.Max(0f, x1 - x0);
                float sh = MathF.Max(0f, y1 - y0);
                if (sw <= 0f || sh <= 0f) continue;
                _rd.DrawListEnableScissor(drawList, new Rect2(x0, y0, sw, sh));
            }
            else
            {
                _rd.DrawListDisableScissor(drawList);
            }

            WritePushBatch(pushBuf, b.start, b.kind, b.has_clip, b.clip_id);
            _rd.DrawListSetPushConstant(drawList, pushBuf, 96u);
            _rd.DrawListDraw(drawList, useIndices: false, instances: b.count, proceduralVertexCount: 6u);
        }

        _rd.DrawListEnd();

        if (CaptureReadback && _colorTexRid.IsValid)
        {
            byte[] data = _rd.TextureGetData(_colorTexRid, 0u);
            lock (_readbackLock)
            {
                _readbackRgba = data;
                _readbackW = _colorTexW;
                _readbackH = _colorTexH;
                _readbackFrameId = latest.FrameId;
            }
        }

        RetireCompletedFrameId(latest.FrameId);
    }

    private bool ApplyAtlasDeltaToMirror(ThingAtlasDeltaSnapshot delta, int atlasByteSize)
    {
        bool changed = false;
        if (_atlasMirror.Length != atlasByteSize)
        {
            _atlasMirror = new byte[atlasByteSize];
            _atlasMirrorInitialized = false;
        }

        if (!_atlasMirrorInitialized || delta.FullReset)
        {
            Array.Clear(_atlasMirror);
            _atlasMirrorInitialized = true;
            changed = true;
        }

        if (delta.Chunks.Length > 0 && delta.StagingBytes.Length > 0)
        {
            foreach (ThingAtlasChunk c in delta.Chunks)
            {
                int dstOffset = checked((int)((long)c.dst_texel_offset * 8L));
                int srcOffset = checked((int)c.byte_offset);
                int byteLen = checked((int)c.byte_len);
                if (byteLen == 0) continue;
                Buffer.BlockCopy(delta.StagingBytes, srcOffset, _atlasMirror, dstOffset, byteLen);
                changed = true;
            }
        }

        return changed;
    }

    private void RetireCompletedFrameId(ulong frameId)
    {
        long target = unchecked((long)frameId);
        while (true)
        {
            long current = Interlocked.Read(ref _completedFrameId);
            if (target <= current) return;
            if (Interlocked.CompareExchange(ref _completedFrameId, target, current) == current) return;
        }
    }

    internal bool TryReadbackRgba8(out byte[] rgba, out int width, out int height, out ulong frameId)
    {
        lock (_readbackLock)
        {
            if (_readbackRgba is not null && _readbackW > 0 && _readbackH > 0)
            {
                rgba = _readbackRgba;
                width = _readbackW;
                height = _readbackH;
                frameId = _readbackFrameId;
                return true;
            }
        }

        rgba = Array.Empty<byte>();
        width = 0;
        height = 0;
        frameId = 0;
        return false;
    }

    private bool EnsureGpuPipelineAndTargets(int physW, int physH, uint atlasW, uint atlasH)
    {
        if (_rd is null) return false;

        if (_atlasTexRid.IsValid && (_atlasTexW != atlasW || _atlasTexH != atlasH))
        {
            if (_uniformSetRid.IsValid) { _rd.FreeRid(_uniformSetRid); _uniformSetRid = default; }
            if (_pipelineRid.IsValid) { _rd.FreeRid(_pipelineRid); _pipelineRid = default; }
            if (_shaderRid.IsValid) { _rd.FreeRid(_shaderRid); _shaderRid = default; }
            _rd.FreeRid(_atlasTexRid);
            _atlasTexRid = default;
            _atlasMirrorInitialized = false;
        }

        if (!_atlasTexRid.IsValid)
        {
            int expectedBytes = checked((int)((long)atlasW * atlasH * 8L));
            if (_atlasMirror.Length != expectedBytes)
            {
                _atlasMirror = new byte[expectedBytes];
                _atlasMirrorInitialized = false;
            }

            var atlasFmt = new RDTextureFormat
            {
                Format = RenderingDevice.DataFormat.R16G16B16A16Sint,
                Width = atlasW,
                Height = atlasH,
                Depth = 1u,
                ArrayLayers = 1u,
                Mipmaps = 1u,
                TextureType = RenderingDevice.TextureType.Type2D,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = RenderingDevice.TextureUsageBits.SamplingBit
                    | RenderingDevice.TextureUsageBits.CanUpdateBit
                    | RenderingDevice.TextureUsageBits.CanCopyToBit,
            };
            _atlasTexRid = _rd.TextureCreate(atlasFmt, new RDTextureView());
            if (!_atlasTexRid.IsValid)
            {
                _gpuInitFailed = true;
                GD.PushError("ThingV2Canvas: failed to create R16G16B16A16Sint atlas texture.");
                return false;
            }
            _atlasTexW = atlasW;
            _atlasTexH = atlasH;
            _rd.TextureUpdate(_atlasTexRid, 0, _atlasMirror);
        }

        if (!_samplerRid.IsValid)
        {
            var samplerState = new RDSamplerState
            {
                MinFilter = RenderingDevice.SamplerFilter.Nearest,
                MagFilter = RenderingDevice.SamplerFilter.Nearest,
                MipFilter = RenderingDevice.SamplerFilter.Nearest,
                RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
                RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
                RepeatW = RenderingDevice.SamplerRepeatMode.ClampToEdge,
            };
            _samplerRid = _rd.SamplerCreate(samplerState);
        }

        if (!_colorTexRid.IsValid || _colorTexW != physW || _colorTexH != physH)
        {
            if (_uniformSetRid.IsValid) { _rd.FreeRid(_uniformSetRid); _uniformSetRid = default; }
            if (_framebufferRid.IsValid) { _rd.FreeRid(_framebufferRid); _framebufferRid = default; }
            if (_colorTexRid.IsValid) { _rd.FreeRid(_colorTexRid); _colorTexRid = default; }

            var colorFmt = new RDTextureFormat
            {
                Format = RenderingDevice.DataFormat.R8G8B8A8Unorm,
                Width = (uint)physW,
                Height = (uint)physH,
                Depth = 1u,
                ArrayLayers = 1u,
                Mipmaps = 1u,
                TextureType = RenderingDevice.TextureType.Type2D,
                Samples = RenderingDevice.TextureSamples.Samples1,
                UsageBits = RenderingDevice.TextureUsageBits.SamplingBit
                    | RenderingDevice.TextureUsageBits.ColorAttachmentBit
                    | RenderingDevice.TextureUsageBits.CanCopyFromBit,
            };
            _colorTexRid = _rd.TextureCreate(colorFmt, new RDTextureView());
            if (!_colorTexRid.IsValid)
            {
                _gpuInitFailed = true;
                GD.PushError("ThingV2Canvas: failed to create offscreen RGBA8 target.");
                return false;
            }
            _colorTexW = physW;
            _colorTexH = physH;

            _framebufferRid = _rd.FramebufferCreate(new Godot.Collections.Array<Rid> { _colorTexRid });
            _framebufferFormat = _rd.FramebufferGetFormat(_framebufferRid);

            if (_texture2Drd is not null)
                _texture2Drd.TextureRdRid = _colorTexRid;
        }

        if (!_shaderRid.IsValid)
        {
            var src = new RDShaderSource
            {
                Language = RenderingDevice.ShaderLanguage.Glsl,
                SourceVertex = BuildVertexShaderSource(),
                SourceFragment = BuildFragmentShaderSource(atlasW),
            };
            RDShaderSpirV spirv = _rd.ShaderCompileSpirVFromSource(src, allowCache: true);
            if (!string.IsNullOrEmpty(spirv.CompileErrorVertex) || !string.IsNullOrEmpty(spirv.CompileErrorFragment))
            {
                _gpuInitFailed = true;
                GD.PushError($"ThingV2Canvas GLSL compile error: vert='{spirv.CompileErrorVertex}' frag='{spirv.CompileErrorFragment}'");
                return false;
            }

            _shaderRid = _rd.ShaderCreateFromSpirV(spirv, "ThingV2HostShader");
            if (!_shaderRid.IsValid)
            {
                _gpuInitFailed = true;
                GD.PushError("ThingV2Canvas: ShaderCreateFromSpirV returned invalid Rid.");
                return false;
            }
        }

        if (!_pipelineRid.IsValid)
        {
            var raster = new RDPipelineRasterizationState
            {
                CullMode = RenderingDevice.PolygonCullMode.Disabled,
            };
            var blendAttachment = new RDPipelineColorBlendStateAttachment
            {
                EnableBlend = true,
                SrcColorBlendFactor = RenderingDevice.BlendFactor.One,
                DstColorBlendFactor = RenderingDevice.BlendFactor.OneMinusSrcAlpha,
                ColorBlendOp = RenderingDevice.BlendOperation.Add,
                SrcAlphaBlendFactor = RenderingDevice.BlendFactor.One,
                DstAlphaBlendFactor = RenderingDevice.BlendFactor.OneMinusSrcAlpha,
                AlphaBlendOp = RenderingDevice.BlendOperation.Add,
                WriteR = true,
                WriteG = true,
                WriteB = true,
                WriteA = true,
            };
            var blend = new RDPipelineColorBlendState();
            blend.Attachments.Add(blendAttachment);

            _pipelineRid = _rd.RenderPipelineCreate(
                _shaderRid,
                _framebufferFormat,
                RenderingDevice.InvalidFormatId,
                RenderingDevice.RenderPrimitive.Triangles,
                raster,
                new RDPipelineMultisampleState(),
                new RDPipelineDepthStencilState(),
                blend);

            if (!_pipelineRid.IsValid)
            {
                _gpuInitFailed = true;
                GD.PushError("ThingV2Canvas: RenderPipelineCreate returned invalid Rid.");
                return false;
            }
        }

        return true;
    }

    private void EnsureSsboCapacities(ThingGpuFrameSnapshot snap)
    {
        if (_rd is null) return;

        int needInst = Math.Max(MinSsboWords, snap.InstanceWords.Length);
        int needClip = Math.Max(MinSsboWords, snap.ClipWords.Length);
        int needStop = Math.Max(MinSsboWords, snap.StopWords.Length);

        if (!_instSsboRid.IsValid || needInst > _instSsboWords)
        {
            if (_uniformSetRid.IsValid) { _rd.FreeRid(_uniformSetRid); _uniformSetRid = default; }
            if (_instSsboRid.IsValid) _rd.FreeRid(_instSsboRid);
            _instSsboWords = NextPow2(needInst);
            _instSsboRid = _rd.StorageBufferCreate((uint)(_instSsboWords * 4));
        }

        if (!_clipSsboRid.IsValid || needClip > _clipSsboWords)
        {
            if (_uniformSetRid.IsValid) { _rd.FreeRid(_uniformSetRid); _uniformSetRid = default; }
            if (_clipSsboRid.IsValid) _rd.FreeRid(_clipSsboRid);
            _clipSsboWords = NextPow2(needClip);
            _clipSsboRid = _rd.StorageBufferCreate((uint)(_clipSsboWords * 4));
        }

        if (!_stopSsboRid.IsValid || needStop > _stopSsboWords)
        {
            if (_uniformSetRid.IsValid) { _rd.FreeRid(_uniformSetRid); _uniformSetRid = default; }
            if (_stopSsboRid.IsValid) _rd.FreeRid(_stopSsboRid);
            _stopSsboWords = NextPow2(needStop);
            _stopSsboRid = _rd.StorageBufferCreate((uint)(_stopSsboWords * 4));
        }
    }

    private void EnsureUniformSet()
    {
        if (_rd is null || _uniformSetRid.IsValid) return;

        var uAtlas = new RDUniform
        {
            UniformType = RenderingDevice.UniformType.SamplerWithTexture,
            Binding = 0,
        };
        uAtlas.AddId(_samplerRid);
        uAtlas.AddId(_atlasTexRid);

        var uInst = new RDUniform
        {
            UniformType = RenderingDevice.UniformType.StorageBuffer,
            Binding = 1,
        };
        uInst.AddId(_instSsboRid);

        var uClip = new RDUniform
        {
            UniformType = RenderingDevice.UniformType.StorageBuffer,
            Binding = 2,
        };
        uClip.AddId(_clipSsboRid);

        var uStop = new RDUniform
        {
            UniformType = RenderingDevice.UniformType.StorageBuffer,
            Binding = 3,
        };
        uStop.AddId(_stopSsboRid);

        _uniformSetRid = _rd.UniformSetCreate(
            new Godot.Collections.Array<RDUniform> { uAtlas, uInst, uClip, uStop },
            _shaderRid,
            0u);
    }

    private static int NextPow2(int v)
    {
        int p = MinSsboWords;
        while (p < v) p <<= 1;
        return p;
    }

    private static void WritePushHeader(Span<byte> buf, float logW, float logH, float physW, float physH)
    {
        Span<float> f = MemoryMarshal.Cast<byte, float>(buf);
        // Column-major mat4 u_mvp: logical [0,W]x[0,H] -> Vulkan NDC [-1,1]x[-1,1]
        f[0] = 2f / logW; f[1] = 0f;         f[2] = 0f; f[3] = 0f;
        f[4] = 0f;        f[5] = 2f / logH;  f[6] = 0f; f[7] = 0f;
        f[8] = 0f;        f[9] = 0f;         f[10] = 1f; f[11] = 0f;
        f[12] = -1f;      f[13] = -1f;       f[14] = 0f; f[15] = 1f;

        // vec2 u_viewport (offset 64)
        f[16] = physW;
        f[17] = physH;
        // vec2 u_logicalSize (offset 72)
        f[18] = logW;
        f[19] = logH;
    }

    private static void WritePushBatch(Span<byte> buf, uint start, uint kind, uint hasClip, uint clipId)
    {
        Span<uint> u = MemoryMarshal.Cast<byte, uint>(buf);
        u[20] = start;
        u[21] = kind;
        u[22] = hasClip;
        u[23] = clipId;
    }

    internal static string BuildVertexShaderSource()
    {
        string vertShared = GetShaderSource(THING_SHADER_STAGE_VERTEX, THING_SHADER_KIND_SHARED, THING_SHADER_LANG_GLSL);
        return $$"""
            #version 450

            layout(set = 0, binding = 1, std430) readonly buffer Instances {
                uint words[];
            } b_inst;

            layout(push_constant) uniform Push {
                mat4 u_mvp;
                vec2 u_viewport;
                vec2 u_logicalSize;
                uint batch_start;
                uint batch_kind;
                uint has_clip;
                uint clip_id;
            } pc;

            {{vertShared}}

            layout(location = 0) out vec2 v_texcoord;
            layout(location = 1) out vec2 v_screen_pos;
            layout(location = 2) flat out uint v_inst_idx;

            void main() {
                uint inst_idx = pc.batch_start + uint(gl_InstanceIndex);
                uint b = inst_idx * 29u;

                vec4 bounds = vec4(
                    uintBitsToFloat(b_inst.words[b + 0u]),
                    uintBitsToFloat(b_inst.words[b + 1u]),
                    uintBitsToFloat(b_inst.words[b + 2u]),
                    uintBitsToFloat(b_inst.words[b + 3u])
                );

                float ta = uintBitsToFloat(b_inst.words[b + 8u]);
                float tb = uintBitsToFloat(b_inst.words[b + 9u]);
                float tc = uintBitsToFloat(b_inst.words[b + 10u]);
                float td = uintBitsToFloat(b_inst.words[b + 11u]);
                float ttx = uintBitsToFloat(b_inst.words[b + 12u]);
                float tty = uintBitsToFloat(b_inst.words[b + 13u]);

                float shadow_blur_px = uintBitsToFloat(b_inst.words[b + 24u]);
                uint flags = b_inst.words[b + 26u];

                mat4 inst_mat = mat4(
                    vec4(ta, tb, 0.0, 0.0),
                    vec4(tc, td, 0.0, 0.0),
                    vec4(0.0, 0.0, 1.0, 0.0),
                    vec4(ttx, tty, 0.0, 1.0)
                );

                const vec2 corners[6] = vec2[6](
                    vec2(0.0, 0.0),
                    vec2(1.0, 0.0),
                    vec2(0.0, 1.0),
                    vec2(0.0, 1.0),
                    vec2(1.0, 0.0),
                    vec2(1.0, 1.0)
                );
                vec2 corner = corners[gl_VertexIndex % 6];
                vec2 normal = mix(vec2(-1.0), vec2(1.0), corner);

                if (pc.batch_kind == 2u || pc.batch_kind == 3u) {
                    // HbGpuDraw / HbGpuPaint: expand em-space quad via inv(transform_2x2) when blurred shadow.
                    if ((flags & 1u) != 0u && shadow_blur_px > 0.0) {
                        mat2 T = mat2(vec2(ta, tb), vec2(tc, td));
                        mat2 invT = inverse(T);
                        vec2 pad_em = vec2(
                            abs(invT[0][0]) + abs(invT[1][0]),
                            abs(invT[0][1]) + abs(invT[1][1])
                        ) * shadow_blur_px;
                        bounds += vec4(-pad_em, pad_em);
                    }

                    vec2 pos = mix(bounds.xy, bounds.zw, corner);
                    vec2 tex = pos;
                    mat4 m = pc.u_mvp * inst_mat;
                    hb_gpu_dilate(pos, tex, normal, vec4(1.0, 0.0, 0.0, 1.0), m, pc.u_viewport);
                    gl_Position = m * vec4(pos, 0.0, 1.0);
                    v_texcoord = tex;
                    v_screen_pos = (inst_mat * vec4(pos, 0.0, 1.0)).xy;
                } else {
                    // SolidRect / GradientRect: pad by 1 logical px so crisp AA border fringes stay inside quad.
                    vec4 padded = bounds + vec4(-1.0, -1.0, 1.0, 1.0);
                    vec2 local = mix(padded.xy, padded.zw, corner);
                    vec2 screen = (inst_mat * vec4(local, 0.0, 1.0)).xy;
                    gl_Position = pc.u_mvp * vec4(screen, 0.0, 1.0);
                    v_texcoord = local;
                    v_screen_pos = screen;
                }

                v_inst_idx = inst_idx;
            }
            """;
    }

    internal static string BuildFragmentShaderSource(uint atlasWidth = ThingV2Session.AtlasTex2DWidth)
    {
        if (atlasWidth == 0)
            throw new ArgumentOutOfRangeException(nameof(atlasWidth), "Atlas width must be positive.");

        string fragShared = GetShaderSource(THING_SHADER_STAGE_FRAGMENT, THING_SHADER_KIND_SHARED, THING_SHADER_LANG_GLSL);
        string fragDraw = GetShaderSource(THING_SHADER_STAGE_FRAGMENT, THING_SHADER_KIND_DRAW, THING_SHADER_LANG_GLSL);
        string fragPaint = GetShaderSource(THING_SHADER_STAGE_FRAGMENT, THING_SHADER_KIND_PAINT, THING_SHADER_LANG_GLSL);

        string patchedShared = fragShared
            .Replace("uniform highp isampler2D hb_gpu_atlas;", "layout(set = 0, binding = 0) uniform highp isampler2D hb_gpu_atlas;", StringComparison.Ordinal)
            .Replace("uniform int hb_gpu_atlas_width;", $"const int hb_gpu_atlas_width = {atlasWidth};", StringComparison.Ordinal);

        if (!patchedShared.Contains("layout(set = 0, binding = 0) uniform highp isampler2D hb_gpu_atlas;", StringComparison.Ordinal)
            || !patchedShared.Contains($"const int hb_gpu_atlas_width = {atlasWidth};", StringComparison.Ordinal)
            || Regex.IsMatch(patchedShared, @"hb_gpu_atlas_width\s*;\s*$", RegexOptions.Multiline))
        {
            throw new InvalidOperationException("Failed to patch HarfBuzz shared fragment shader uniforms for Vulkan GLSL.");
        }

        return $$"""
            #version 450
            #define HB_GPU_NO_MSAA
            #define HB_GPU_ATLAS_2D

            layout(set = 0, binding = 1, std430) readonly buffer Instances {
                uint words[];
            } b_inst;

            layout(set = 0, binding = 2, std430) readonly buffer Clips {
                uint words[];
            } b_clip;

            layout(set = 0, binding = 3, std430) readonly buffer Stops {
                uint words[];
            } b_stop;

            layout(push_constant) uniform Push {
                mat4 u_mvp;
                vec2 u_viewport;
                vec2 u_logicalSize;
                uint batch_start;
                uint batch_kind;
                uint has_clip;
                uint clip_id;
            } pc;

            {{patchedShared}}
            {{fragDraw}}
            {{fragPaint}}

            layout(location = 0) in vec2 v_texcoord;
            layout(location = 1) in vec2 v_screen_pos;
            layout(location = 2) flat in uint v_inst_idx;

            layout(location = 0) out vec4 o_color;

            vec4 _thing_clamp_css_radii(float w, float h, vec4 r) {
                float f = 1.0;
                float s01 = r.x + r.y; if (s01 > w && s01 > 0.0) f = min(f, w / s01);
                float s32 = r.w + r.z; if (s32 > w && s32 > 0.0) f = min(f, w / s32);
                float s03 = r.x + r.w; if (s03 > h && s03 > 0.0) f = min(f, h / s03);
                float s12 = r.y + r.z; if (s12 > h && s12 > 0.0) f = min(f, h / s12);
                return f < 1.0 ? r * f : r;
            }

            float _thing_sd_rounded_box(vec2 p, vec2 half_size, vec4 r) {
                vec2 rx = (p.x >= 0.0) ? vec2(r.y, r.z) : vec2(r.x, r.w);
                float rad = (p.y < 0.0) ? rx.x : rx.y;
                vec2 q = abs(p) - half_size + rad;
                return min(max(q.x, q.y), 0.0) + length(max(q, 0.0)) - rad;
            }

            float _thing_eval_clip(vec2 screen_pos) {
                if (pc.has_clip == 0u) return 1.0;
                float cov = 1.0;
                uint cid = pc.clip_id;
                for (int depth = 0; depth < 32; depth++) {
                    uint cb = cid * 16u;
                    float rx = uintBitsToFloat(b_clip.words[cb + 0u]);
                    float ry = uintBitsToFloat(b_clip.words[cb + 1u]);
                    float rw = uintBitsToFloat(b_clip.words[cb + 2u]);
                    float rh = uintBitsToFloat(b_clip.words[cb + 3u]);
                    vec4 cr = vec4(
                        uintBitsToFloat(b_clip.words[cb + 4u]),
                        uintBitsToFloat(b_clip.words[cb + 5u]),
                        uintBitsToFloat(b_clip.words[cb + 6u]),
                        uintBitsToFloat(b_clip.words[cb + 7u])
                    );
                    float ia = uintBitsToFloat(b_clip.words[cb + 8u]);
                    float ib = uintBitsToFloat(b_clip.words[cb + 9u]);
                    float ic = uintBitsToFloat(b_clip.words[cb + 10u]);
                    float id_ = uintBitsToFloat(b_clip.words[cb + 11u]);
                    float itx = uintBitsToFloat(b_clip.words[cb + 12u]);
                    float ity = uintBitsToFloat(b_clip.words[cb + 13u]);
                    uint has_parent = b_clip.words[cb + 14u];
                    uint parent = b_clip.words[cb + 15u];

                    vec2 cp = vec2(
                        ia * screen_pos.x + ic * screen_pos.y + itx,
                        ib * screen_pos.x + id_ * screen_pos.y + ity
                    );
                    vec2 half_sz = vec2(rw, rh) * 0.5;
                    vec2 center = vec2(rx, ry) + half_sz;
                    vec4 clamped = _thing_clamp_css_radii(rw, rh, cr);
                    float sd = _thing_sd_rounded_box(cp - center, half_sz, clamped);
                    float aa = max(fwidth(sd), 1e-4);
                    cov *= clamp(0.5 - sd / aa, 0.0, 1.0);

                    if (has_parent == 0u) break;
                    cid = parent;
                }
                return cov;
            }

            vec4 _thing_eval_gradient(uint flags, uint data_offset, uint data_len, vec4 grad, vec2 p) {
                float t = 0.0;
                if ((flags & 2u) != 0u) {
                    float rad = max(grad.z, 1e-6);
                    t = clamp(length(p - grad.xy) / rad, 0.0, 1.0);
                } else {
                    vec2 d = grad.zw - grad.xy;
                    float denom = dot(d, d);
                    t = denom > 1e-6 ? clamp(dot(p - grad.xy, d) / denom, 0.0, 1.0) : 0.0;
                }

                float off0 = uintBitsToFloat(b_stop.words[data_offset * 2u]);
                vec4 col0 = unpackUnorm4x8(b_stop.words[data_offset * 2u + 1u]);
                if (t <= off0 || data_len == 1u) return col0;

                for (uint i = 1u; i < data_len; i++) {
                    uint idx = data_offset + i;
                    float off1 = uintBitsToFloat(b_stop.words[idx * 2u]);
                    vec4 col1 = unpackUnorm4x8(b_stop.words[idx * 2u + 1u]);
                    if (t <= off1) {
                        float span = off1 - off0;
                        float f = span > 1e-6 ? (t - off0) / span : 0.0;
                        vec4 p0 = vec4(col0.rgb * col0.a, col0.a);
                        vec4 p1 = vec4(col1.rgb * col1.a, col1.a);
                        vec4 pm = mix(p0, p1, f);
                        return pm.a > 1e-6 ? vec4(pm.rgb / pm.a, pm.a) : vec4(0.0);
                    }
                    off0 = off1;
                    col0 = col1;
                }
                return col0;
            }

            void main() {
                uint b = v_inst_idx * 29u;

                vec4 bounds = vec4(
                    uintBitsToFloat(b_inst.words[b + 0u]),
                    uintBitsToFloat(b_inst.words[b + 1u]),
                    uintBitsToFloat(b_inst.words[b + 2u]),
                    uintBitsToFloat(b_inst.words[b + 3u])
                );
                vec4 radii = vec4(
                    uintBitsToFloat(b_inst.words[b + 4u]),
                    uintBitsToFloat(b_inst.words[b + 5u]),
                    uintBitsToFloat(b_inst.words[b + 6u]),
                    uintBitsToFloat(b_inst.words[b + 7u])
                );
                vec4 inst_color = vec4(
                    uintBitsToFloat(b_inst.words[b + 14u]),
                    uintBitsToFloat(b_inst.words[b + 15u]),
                    uintBitsToFloat(b_inst.words[b + 16u]),
                    uintBitsToFloat(b_inst.words[b + 17u])
                );
                vec4 gradient = vec4(
                    uintBitsToFloat(b_inst.words[b + 18u]),
                    uintBitsToFloat(b_inst.words[b + 19u]),
                    uintBitsToFloat(b_inst.words[b + 20u]),
                    uintBitsToFloat(b_inst.words[b + 21u])
                );
                float inst_opacity = uintBitsToFloat(b_inst.words[b + 22u]);
                float stroke_width = uintBitsToFloat(b_inst.words[b + 23u]);
                float shadow_blur_px = uintBitsToFloat(b_inst.words[b + 24u]);
                uint atlas_offset = b_inst.words[b + 25u];
                uint flags = b_inst.words[b + 26u];
                uint data_offset = b_inst.words[b + 27u];
                uint data_len = b_inst.words[b + 28u];

                float clip_cov = _thing_eval_clip(v_screen_pos);
                vec2 pixelsPerEm = 1.0 / max(fwidth(v_texcoord), vec2(1e-6));

                if (pc.batch_kind == 0u || pc.batch_kind == 1u) {
                    vec2 sz = bounds.zw - bounds.xy;
                    vec2 center = 0.5 * (bounds.xy + bounds.zw);
                    vec4 clamped = _thing_clamp_css_radii(sz.x, sz.y, radii);
                    float sd_dilated = _thing_sd_rounded_box(v_texcoord - center, 0.5 * sz, clamped);
                    float aa = max(fwidth(sd_dilated), 1e-4);

                    // CPU dilated shadow bounds & radii by shadow_blur_px; recover original sd without double-dilation.
                    float sd_orig = sd_dilated + shadow_blur_px;
                    float sd_shape = (stroke_width > 0.0)
                        ? (abs(sd_orig + 0.5 * stroke_width) - 0.5 * stroke_width)
                        : sd_orig;

                    float cov = ((flags & 1u) != 0u && shadow_blur_px > 0.0)
                        ? (1.0 - smoothstep(-shadow_blur_px, shadow_blur_px, sd_shape))
                        : clamp(0.5 - sd_shape / aa, 0.0, 1.0);

                    vec4 fill_rgba = (data_len > 0u)
                        ? _thing_eval_gradient(flags, data_offset, data_len, gradient, v_texcoord)
                        : inst_color;
                    o_color = vec4(fill_rgba.rgb * fill_rgba.a, fill_rgba.a) * (inst_opacity * cov * clip_cov);
                } else if (pc.batch_kind == 2u) {
                    float cov = ((flags & 1u) != 0u && shadow_blur_px > 0.0)
                        ? _hb_gpu_slug(v_texcoord, pixelsPerEm / (1.0 + shadow_blur_px), atlas_offset)
                        : hb_gpu_draw(v_texcoord, atlas_offset);

                    vec4 fill_rgba = (data_len > 0u)
                        ? _thing_eval_gradient(flags, data_offset, data_len, gradient, v_texcoord)
                        : inst_color;

                    if ((flags & 1u) == 0u) {
                        float ppem = hb_gpu_ppem(v_texcoord, atlas_offset);
                        if (cov > 0.0 && cov < 1.0) {
                            float brightness = dot(fill_rgba.rgb, vec3(0.299, 0.587, 0.114));
                            cov = hb_gpu_stem_darken(cov, brightness, ppem);
                        }
                    }

                    o_color = vec4(fill_rgba.rgb * fill_rgba.a, fill_rgba.a) * (inst_opacity * cov * clip_cov);
                } else if (pc.batch_kind == 3u) {
                    float paint_cov = 0.0;
                    vec4 acc = hb_gpu_paint(v_texcoord, atlas_offset, inst_color, paint_cov);
                    o_color = acc * (inst_opacity * clip_cov);
                } else {
                    o_color = vec4(0.0);
                }
            }
            """;
    }

    private static uint ToThingModifiers(InputEventWithModifiers m)
    {
        uint bits = 0u;
        if (m.ShiftPressed) bits |= THING_MOD_SHIFT;
        if (m.CtrlPressed) bits |= THING_MOD_CTRL;
        if (m.AltPressed) bits |= THING_MOD_ALT;
        if (m.MetaPressed) bits |= THING_MOD_META;
        return bits;
    }

    private static bool TryMapGodotKey(Key keycode, uint unicode, bool ctrlPressed, out uint keyKind, out uint keyCode)
    {
        keyCode = 0u;
        switch (keycode)
        {
            case Key.Enter:
            case Key.KpEnter:
                keyKind = THING_KEY_ENTER;
                return true;
            case Key.Tab:
                keyKind = THING_KEY_TAB;
                return true;
            case Key.Backspace:
                keyKind = THING_KEY_BACKSPACE;
                return true;
            case Key.Delete:
                keyKind = THING_KEY_DELETE;
                return true;
            case Key.Escape:
                keyKind = THING_KEY_ESCAPE;
                return true;
            case Key.Left:
                keyKind = THING_KEY_LEFT;
                return true;
            case Key.Right:
                keyKind = THING_KEY_RIGHT;
                return true;
            case Key.Up:
                keyKind = THING_KEY_UP;
                return true;
            case Key.Down:
                keyKind = THING_KEY_DOWN;
                return true;
            case Key.Home:
                keyKind = THING_KEY_HOME;
                return true;
            case Key.End:
                keyKind = THING_KEY_END;
                return true;
            case Key.Pageup:
                keyKind = THING_KEY_PAGE_UP;
                return true;
            case Key.Pagedown:
                keyKind = THING_KEY_PAGE_DOWN;
                return true;
            case Key.Insert:
                keyKind = THING_KEY_INSERT;
                return true;
            default:
                if (keycode >= Key.F1 && keycode <= Key.F35)
                {
                    keyKind = THING_KEY_F;
                    keyCode = (uint)(keycode - Key.F1 + 1);
                    return true;
                }
                if (ctrlPressed && unicode < 0x20u && keycode >= Key.A && keycode <= Key.Z)
                {
                    keyKind = THING_KEY_CHAR;
                    keyCode = (uint)('a' + (keycode - Key.A));
                    return true;
                }
                if (unicode >= 0x20u && unicode != 0x7Fu)
                {
                    keyKind = THING_KEY_CHAR;
                    keyCode = unicode;
                    return true;
                }
                keyKind = 0u;
                return false;
        }
    }

    public override void _ExitTree()
    {
        Interlocked.Exchange(ref _exited, 1);
        lock (_syncLock)
        {
            _frameQueue.Clear();
        }

        if (_texture2Drd is not null)
            _texture2Drd.TextureRdRid = default;

        if (_rd is not null)
            RenderingServer.CallOnRenderThread(Callable.From(CleanupGpuResources));

        if (_ownsSession)
        {
            _session?.Dispose();
            _session = null;
        }
    }

    private void CleanupGpuResources()
    {
        if (_rd is null) return;

        if (_uniformSetRid.IsValid) { _rd.FreeRid(_uniformSetRid); _uniformSetRid = default; }
        if (_pipelineRid.IsValid) { _rd.FreeRid(_pipelineRid); _pipelineRid = default; }
        if (_shaderRid.IsValid) { _rd.FreeRid(_shaderRid); _shaderRid = default; }
        if (_framebufferRid.IsValid) { _rd.FreeRid(_framebufferRid); _framebufferRid = default; }
        if (_colorTexRid.IsValid) { _rd.FreeRid(_colorTexRid); _colorTexRid = default; }
        if (_atlasTexRid.IsValid) { _rd.FreeRid(_atlasTexRid); _atlasTexRid = default; }
        if (_samplerRid.IsValid) { _rd.FreeRid(_samplerRid); _samplerRid = default; }
        if (_instSsboRid.IsValid) { _rd.FreeRid(_instSsboRid); _instSsboRid = default; }
        if (_clipSsboRid.IsValid) { _rd.FreeRid(_clipSsboRid); _clipSsboRid = default; }
        if (_stopSsboRid.IsValid) { _rd.FreeRid(_stopSsboRid); _stopSsboRid = default; }
    }
}
