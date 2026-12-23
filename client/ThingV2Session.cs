using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using GameCult.Caching;
using GameCult.Thing.Contract;
using GameCult.Thing.Contract.Authoring;
using static BadDay.Client.ThingV2Native;

namespace BadDay.Client;

internal readonly record struct ThingImeState(
    bool Active,
    bool Multiline,
    float CaretX,
    float CaretY,
    float CaretW,
    float CaretH,
    string Node,
    string Text,
    uint WindowStart,
    uint SelectionStart,
    uint SelectionEnd,
    bool HasComposition,
    uint CompositionStart,
    uint CompositionEnd);

internal readonly record struct ThingEffectInfo(
    uint Kind,
    string Target,
    byte[] ResumeBytes);

internal readonly record struct ThingDiagnosticInfo(
    uint Code,
    string? Node,
    string Surface,
    string Detail);

internal readonly record struct ThingConfirmingInfo(
    bool Active,
    string Surface,
    string Node,
    string Command,
    string Text);

internal readonly record struct ThingTextStyleDef(
    string Name,
    ThingRgba Color,
    float Size,
    bool Bold = false,
    bool UseMono = false,
    float? Weight = null);

internal sealed class ThingStepResult
{
    public required byte[][] OutboundInvocations { get; init; }
    public required ThingEffectInfo[] Effects { get; init; }
    public required ThingDiagnosticInfo[] Diagnostics { get; init; }
    public long? NextWakeMs { get; init; }
    public string? Clipboard { get; init; }
    public bool WantsPointer { get; init; }
    public bool WantsKeyboard { get; init; }
    public uint CursorShape { get; init; }
    public bool IsConfirming { get; init; }
    public required ThingImeState Ime { get; init; }
}

internal readonly record struct ThingCompileFailure(
    uint Kind,
    string Message,
    ulong RetiringEpoch,
    ulong WaitForFrameId,
    ulong FrameId,
    ulong CompletedFrameId,
    ulong PrevId,
    ulong GotId,
    uint FontId,
    uint Needed,
    uint FreeTexels,
    uint Texels,
    uint Cap,
    uint Offset,
    uint TotalTexels);

internal sealed class ThingAtlasDeltaSnapshot
{
    public required ThingAtlasChunk[] Chunks { get; init; }
    public required byte[] StagingBytes { get; init; }
    public ulong Epoch { get; init; }
    public ulong FrameId { get; init; }
    public bool FullReset { get; init; }
    public uint TexelFormat { get; init; }
}

internal sealed class ThingGpuFrameSnapshot
{
    public required ulong FrameId { get; init; }
    public required ulong AtlasEpoch { get; init; }
    public required uint AtlasLayout { get; init; }
    public required uint AtlasTotalTexels { get; init; }
    public required uint AtlasTex2DWidth { get; init; }
    public required uint AtlasTex2DHeight { get; init; }
    public required ThingGpuBatch[] Batches { get; init; }
    public required uint[] InstanceWords { get; init; }
    public required uint[] ClipWords { get; init; }
    public required uint[] StopWords { get; init; }
    public required uint InstanceCount { get; init; }
    public required uint ClipCount { get; init; }
    public required uint StopCount { get; init; }
    public required ThingAtlasDeltaSnapshot AtlasDelta { get; init; }
}

/// <summary>
/// Pure managed owner of a native <c>ThingHost*</c> instance (zero RenderingDevice dependency).
/// Handles ABI verification, font/theme setup, CultCache schema/surface/state admission,
/// monotonic <c>frame_id &gt;= 1</c> progression, owned snapshot copying, and deferred surface switches.
/// </summary>
internal sealed unsafe class ThingV2Session : IDisposable
{
    internal const uint AtlasTotalTexels = 262_144;
    internal const uint AtlasPersistentTexels = 196_608;
    internal const uint AtlasResetWatermarkTexels = 163_840;
    internal const uint AtlasTex2DWidth = 1024;
    internal const uint AtlasTex2DHeight = AtlasTotalTexels / AtlasTex2DWidth;
    internal const int AtlasByteSize = (int)AtlasTotalTexels * 8; // RGBA16I = 8 bytes/texel = 2 MiB

    internal const int InstanceWordCount = 29; // 116 B
    internal const int ClipWordCount = 16;     // 64 B
    internal const int StopWordCount = 2;      // 8 B

    private static readonly string SurfaceContractSchema = GetContractSchema<SurfaceDocument>(useVersion: false);
    private static readonly string CompositionContractSchema = GetContractSchema<CompositionDocument>(useVersion: false);
    private static readonly string CommandResultContractSchema = GetContractSchema<CommandResult>(useVersion: true);
    private static readonly string AssetCatalogContractSchema = GetContractSchema<AssetCatalog>(useVersion: true);

    private sealed class RegisteredSurfaceEntry
    {
        public required string ProviderId { get; init; }
        public required string SurfaceKey { get; init; }
        public required ThingWire Wire { get; init; }
        public required Func<byte[], int, (string Key, byte[] Payload)> HandleInvocationWire { get; init; }
    }

    private ThingHost* _host;
    private ulong _nextFrameId = 1;
    private bool _disposed;

    private readonly Dictionary<string, RegisteredSurfaceEntry> _surfaces = new(StringComparer.Ordinal);
    private readonly HashSet<string> _registeredSchemas = new(StringComparer.Ordinal);
    private RegisteredSurfaceEntry? _activeSurface;
    private RegisteredSurfaceEntry? _defaultSurface;

    private int _pendingResultsToDrain;
    private (string ProviderId, string SurfaceKey)? _deferredSurfaceSwitch;
    private readonly Dictionary<string, int> _invocationSeqs = new(StringComparer.Ordinal);

    internal uint AtlasTotalTexelsCount { get; }
    internal uint AtlasWidth { get; }
    internal uint AtlasHeight { get; }
    internal int AtlasByteCount { get; }
    internal string? ActiveSurfaceKey => _activeSurface?.SurfaceKey;
    internal bool HasPendingResultsToDrain => _pendingResultsToDrain > 0;
    internal bool HasDeferredSurfaceSwitch => _deferredSurfaceSwitch.HasValue;

    internal uint UiFaceId { get; private set; }
    internal uint UiFontId { get; private set; }
    internal uint MonoFaceId { get; private set; }
    internal uint MonoFontId { get; private set; }
    internal string HarfbuzzVersion { get; }

    internal ThingV2Session(string clientName = "renderer.godot", uint commandTimeoutMs = 15_000)
        : this(AtlasTotalTexels, AtlasPersistentTexels, AtlasResetWatermarkTexels, AtlasTex2DWidth, clientName, commandTimeoutMs)
    {
    }

    internal ThingV2Session(
        uint totalTexels,
        uint persistentTexels,
        uint resetWatermarkTexels,
        uint tex2dWidth,
        string clientName = "renderer.godot",
        uint commandTimeoutMs = 15_000)
    {
        if (tex2dWidth == 0)
            throw new ArgumentOutOfRangeException(nameof(tex2dWidth), "Atlas width must be positive.");
        if (totalTexels < tex2dWidth || totalTexels % tex2dWidth != 0)
            throw new ArgumentOutOfRangeException(nameof(totalTexels), $"totalTexels ({totalTexels}) must be a positive multiple of tex2dWidth ({tex2dWidth}).");

        AtlasTotalTexelsCount = totalTexels;
        AtlasWidth = tex2dWidth;
        AtlasHeight = totalTexels / tex2dWidth;
        AtlasByteCount = checked((int)((long)totalTexels * 8L));

        VerifyAbiLayout();
        HarfbuzzVersion = GetHarfbuzzVersion();

        byte[] clientUtf8 = Encoding.UTF8.GetBytes(clientName);
        fixed (byte* clientPtr = clientUtf8)
        {
            var cfg = new ThingHostConfig
            {
                client_ptr = clientUtf8.Length == 0 ? null : clientPtr,
                client_len = (uint)clientUtf8.Length,
                timeout_ms = commandTimeoutMs,
                atlas = new ThingAtlasConfig
                {
                    total_texels = totalTexels,
                    persistent_texels = persistentTexels,
                    reset_watermark_texels = resetWatermarkTexels,
                    layout = THING_ATLAS_LAYOUT_TEX2D,
                    tex2d_width = tex2dWidth,
                    texel_format = THING_ATLAS_FORMAT_RGBA16I,
                },
            };

            ThingHost* host = null;
            int rc = thing_host_create(&cfg, &host);
            if (rc != THING_OK || host is null)
                throw new InvalidOperationException($"thing_host_create failed with {rc}.");
            _host = host;
        }

        try
        {
            RegisterBundledFonts();
            ApplyDefaultTheme();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void RegisterBundledFonts()
    {
        string fontsDir = Path.Combine(NativeLibraries.RuntimeDirectory(), "fonts");
        string uiFontPath = Path.Combine(fontsDir, "UbuntuSans[wdth,wght].ttf");
        string monoFontPath = Path.Combine(fontsDir, "UbuntuSansMono.ttf");

        if (!File.Exists(uiFontPath))
            throw new FileNotFoundException($"Bundled UI font not found at '{uiFontPath}'.", uiFontPath);
        if (!File.Exists(monoFontPath))
            throw new FileNotFoundException($"Bundled mono font not found at '{monoFontPath}'.", monoFontPath);

        byte[] uiBytes = File.ReadAllBytes(uiFontPath);
        byte[] monoBytes = File.ReadAllBytes(monoFontPath);

        fixed (byte* uiPtr = uiBytes)
        fixed (byte* monoPtr = monoBytes)
        {
            uint uiFace = 0, uiFont = 0;
            CheckHost(thing_host_register_face(_host, uiPtr, (uint)uiBytes.Length, 0, &uiFace, &uiFont), "register UbuntuSans");
            UiFaceId = uiFace;
            UiFontId = uiFont;

            uint monoFace = 0, monoFont = 0;
            CheckHost(thing_host_register_face(_host, monoPtr, (uint)monoBytes.Length, 0, &monoFace, &monoFont), "register UbuntuSansMono");
            MonoFaceId = monoFace;
            MonoFontId = monoFont;
        }

        var fallback = new ThingFallbackFont
        {
            axes_ptr = null,
            face_id = MonoFaceId,
            inherit_axes = 1,
            axes_len = 0,
            _pad = 0,
        };
        CheckHost(thing_host_set_font_fallback(_host, &fallback, 1), "set_font_fallback");
    }

    internal void ApplyDefaultTheme(
        IReadOnlyDictionary<string, ThingRgba>? colorOverrides = null,
        float scrollbarWidth = 6f,
        IReadOnlyList<ThingTextStyleDef>? textStyles = null)
    {
        EnsureNotDisposed();

        var colors = new List<(byte[] Name, ThingRgba Color)>();
        if (colorOverrides is not null)
        {
            foreach (var kv in colorOverrides)
                colors.Add((Encoding.UTF8.GetBytes(kv.Key), kv.Value));
        }

        var colorStructs = new ThingThemeColor[colors.Count];
        var colorPins = new GCHandle[colors.Count];

        uint wghtTag = PackTag("wght");
        IReadOnlyList<ThingTextStyleDef> defs = textStyles ?? new ThingTextStyleDef[]
        {
            new("title", new ThingRgba(255, 255, 255, 255), 22f, Bold: true, UseMono: false, Weight: 700f),
            new("body", new ThingRgba(238, 238, 244, 255), 15f, Bold: false, UseMono: false, Weight: 400f),
            new("thing.text", new ThingRgba(238, 238, 244, 255), 15f, Bold: false, UseMono: false, Weight: 400f),
            new("thing.text.placeholder", new ThingRgba(110, 110, 128, 255), 15f, Bold: false, UseMono: false, Weight: 400f),
        };

        var styleStructs = new ThingThemeStyle[defs.Count];
        var stylePins = new List<GCHandle>(defs.Count * 2);

        try
        {
            for (int i = 0; i < colors.Count; i++)
            {
                colorPins[i] = GCHandle.Alloc(colors[i].Name, GCHandleType.Pinned);
                colorStructs[i] = new ThingThemeColor
                {
                    name_ptr = (byte*)colorPins[i].AddrOfPinnedObject(),
                    name_len = (uint)colors[i].Name.Length,
                    color = colors[i].Color,
                };
            }

            for (int i = 0; i < defs.Count; i++)
            {
                ThingTextStyleDef def = defs[i];
                byte[] nameBytes = Encoding.UTF8.GetBytes(def.Name);
                var namePin = GCHandle.Alloc(nameBytes, GCHandleType.Pinned);
                stylePins.Add(namePin);

                ThingFontAxis* axesPtr = null;
                uint axesLen = 0;
                if (!def.UseMono)
                {
                    float weight = def.Weight ?? (def.Bold ? 700f : 400f);
                    var axes = new[] { new ThingFontAxis { tag = wghtTag, value = weight } };
                    var axesPin = GCHandle.Alloc(axes, GCHandleType.Pinned);
                    stylePins.Add(axesPin);
                    axesPtr = (ThingFontAxis*)axesPin.AddrOfPinnedObject();
                    axesLen = 1u;
                }

                styleStructs[i] = new ThingThemeStyle
                {
                    name_ptr = (byte*)namePin.AddrOfPinnedObject(),
                    axes_ptr = axesPtr,
                    features_ptr = null,
                    name_len = (uint)nameBytes.Length,
                    color = def.Color,
                    has_font = 1,
                    font_id = def.UseMono ? MonoFontId : UiFontId,
                    size = def.Size,
                    bold = def.Bold ? 1u : 0u,
                    italic = 0,
                    underline = 0,
                    axes_len = axesLen,
                    features_len = 0,
                    has_palette = 0,
                    palette = 0,
                    has_shadow = 0,
                    shadow = default,
                    _pad = 0,
                };
            }

            fixed (ThingThemeColor* colorsPtr = colorStructs)
            fixed (ThingThemeStyle* stylesPtr = styleStructs)
            {
                CheckHost(
                    thing_host_set_theme(
                        _host,
                        colorStructs.Length == 0 ? null : colorsPtr,
                        (uint)colorStructs.Length,
                        stylesPtr,
                        (uint)styleStructs.Length,
                        scrollbarWidth),
                    "set_theme");
            }
        }
        finally
        {
            foreach (var h in colorPins)
                if (h.IsAllocated) h.Free();
            foreach (var h in stylePins)
                if (h.IsAllocated) h.Free();
        }
    }

    internal void RegisterSurface<TContext>(ProviderSurface<TContext> surface, TContext context, bool show = false)
    {
        if (surface is null) throw new ArgumentNullException(nameof(surface));
        EnsureNotDisposed();

        RegisterWireSchemas(surface.Wire);

        var (surfaceKey, payload) = surface.EncodeSurface();
        string providerId = surface.Document.ProviderId;
        AdmitContract(providerId, SurfaceContractSchema, surfaceKey, payload);

        var entry = new RegisteredSurfaceEntry
        {
            ProviderId = providerId,
            SurfaceKey = surfaceKey,
            Wire = surface.Wire,
            HandleInvocationWire = (invBytes, seq) => surface.HandleInvocationWire(context, invBytes, seq),
        };
        _surfaces[surfaceKey] = entry;
        _defaultSurface ??= entry;

        if (show)
            ShowSurface(providerId, surfaceKey);
    }

    internal void RegisterSurface(ProviderSurface surface, bool show = false)
    {
        if (surface is null) throw new ArgumentNullException(nameof(surface));
        EnsureNotDisposed();

        RegisterWireSchemas(surface.Wire);

        var (surfaceKey, payload) = surface.EncodeSurface();
        string providerId = surface.Document.ProviderId;
        AdmitContract(providerId, SurfaceContractSchema, surfaceKey, payload);

        var entry = new RegisteredSurfaceEntry
        {
            ProviderId = providerId,
            SurfaceKey = surfaceKey,
            Wire = surface.Wire,
            HandleInvocationWire = (invBytes, seq) => surface.HandleInvocationWire(invBytes, seq),
        };
        _surfaces[surfaceKey] = entry;
        _defaultSurface ??= entry;

        if (show)
            ShowSurface(providerId, surfaceKey);
    }

    private void RegisterWireSchemas(ThingWire wire)
    {
        foreach (CultDocumentDescriptor desc in wire.Registry.AllDescriptors)
        {
            if (ThingVersionGate.IsContractKind(desc.SchemaName))
                continue;
            if (!_registeredSchemas.Add(desc.SchemaVersion))
                continue;

            var members = desc.DeclaredMembers;
            byte[] schemaBytes = Encoding.UTF8.GetBytes(desc.SchemaVersion);
            var memberStructs = new ThingStateMember[members.Count];
            var memberPins = new GCHandle[members.Count];

            try
            {
                for (int i = 0; i < members.Count; i++)
                {
                    byte[] nameBytes = Encoding.UTF8.GetBytes(members[i].MemberName);
                    memberPins[i] = GCHandle.Alloc(nameBytes, GCHandleType.Pinned);
                    memberStructs[i] = new ThingStateMember
                    {
                        name_ptr = (byte*)memberPins[i].AddrOfPinnedObject(),
                        name_len = (uint)nameBytes.Length,
                        slot = (uint)members[i].Slot,
                    };
                }

                fixed (byte* schemaPtr = schemaBytes)
                fixed (ThingStateMember* membersPtr = memberStructs)
                {
                    CheckHost(
                        thing_host_register_schema(
                            _host,
                            schemaPtr,
                            (uint)schemaBytes.Length,
                            memberStructs.Length == 0 ? null : membersPtr,
                            (uint)memberStructs.Length),
                        $"register_schema({desc.SchemaVersion})");
                }
            }
            finally
            {
                foreach (var h in memberPins)
                    if (h.IsAllocated) h.Free();
            }
        }
    }

    internal void AdmitState<T>(StateHandle<T> handle, T value) where T : class
    {
        if (handle is null) throw new ArgumentNullException(nameof(handle));
        if (value is null) throw new ArgumentNullException(nameof(value));
        var surface = _activeSurface ?? _defaultSurface
            ?? throw new InvalidOperationException("No ProviderSurface registered on ThingV2Session.");
        string providerId = handle.ProviderId ?? surface.ProviderId;
        AdmitState(providerId, surface.Wire, handle, value);
    }

    internal void AdmitState<T>(string providerId, ThingWire wire, StateHandle<T> handle, T value) where T : class
    {
        if (string.IsNullOrEmpty(providerId)) throw new ArgumentException("ProviderId must be non-empty.", nameof(providerId));
        if (wire is null) throw new ArgumentNullException(nameof(wire));
        if (handle is null) throw new ArgumentNullException(nameof(handle));
        if (value is null) throw new ArgumentNullException(nameof(value));
        EnsureNotDisposed();

        var (key, payload) = wire.EncodeState(handle.Key, value);
        AdmitStateRaw(providerId, handle.Schema, key, payload);
    }

    internal void AdmitStateRaw(string providerId, string schema, string key, byte[] payload)
    {
        EnsureNotDisposed();
        byte[] provBytes = Encoding.UTF8.GetBytes(providerId);
        byte[] schBytes = Encoding.UTF8.GetBytes(schema);
        byte[] keyBytes = Encoding.UTF8.GetBytes(key);

        fixed (byte* provPtr = provBytes)
        fixed (byte* schPtr = schBytes)
        fixed (byte* keyPtr = keyBytes)
        fixed (byte* payPtr = payload)
        {
            CheckHost(
                thing_host_admit_state(
                    _host,
                    provPtr, (uint)provBytes.Length,
                    schPtr, (uint)schBytes.Length,
                    keyPtr, (uint)keyBytes.Length,
                    payload.Length == 0 ? null : payPtr, (uint)payload.Length),
                $"admit_state({schema}, {key})");
        }
    }

    internal void AdmitContract(string providerId, string contractSchema, string key, byte[] payload, string? storedAt = null)
    {
        EnsureNotDisposed();
        storedAt ??= DateTimeOffset.UtcNow.ToString("O");

        byte[] provBytes = Encoding.UTF8.GetBytes(providerId);
        byte[] schBytes = Encoding.UTF8.GetBytes(contractSchema);
        byte[] keyBytes = Encoding.UTF8.GetBytes(key);
        byte[] tsBytes = Encoding.UTF8.GetBytes(storedAt);

        fixed (byte* provPtr = provBytes)
        fixed (byte* schPtr = schBytes)
        fixed (byte* keyPtr = keyBytes)
        fixed (byte* payPtr = payload)
        fixed (byte* tsPtr = tsBytes)
        {
            CheckHost(
                thing_host_admit_contract(
                    _host,
                    provPtr, (uint)provBytes.Length,
                    schPtr, (uint)schBytes.Length,
                    keyPtr, (uint)keyBytes.Length,
                    payload.Length == 0 ? null : payPtr, (uint)payload.Length,
                    tsPtr, (uint)tsBytes.Length),
                $"admit_contract({contractSchema}, {key})");
        }
    }

    internal void DeleteRecord(string providerId, string schema, string key)
    {
        EnsureNotDisposed();
        byte[] provBytes = Encoding.UTF8.GetBytes(providerId);
        byte[] schBytes = Encoding.UTF8.GetBytes(schema);
        byte[] keyBytes = Encoding.UTF8.GetBytes(key);
        fixed (byte* provPtr = provBytes)
        fixed (byte* schPtr = schBytes)
        fixed (byte* keyPtr = keyBytes)
        {
            CheckHost(
                thing_host_delete_record(_host, provPtr, (uint)provBytes.Length, schPtr, (uint)schBytes.Length, keyPtr, (uint)keyBytes.Length),
                "delete_record");
        }
    }

    internal void RefuseRecord(string providerId, string schema, string key, string detail)
    {
        EnsureNotDisposed();
        byte[] provBytes = Encoding.UTF8.GetBytes(providerId);
        byte[] schBytes = Encoding.UTF8.GetBytes(schema);
        byte[] keyBytes = Encoding.UTF8.GetBytes(key);
        byte[] detBytes = Encoding.UTF8.GetBytes(detail);
        fixed (byte* provPtr = provBytes)
        fixed (byte* schPtr = schBytes)
        fixed (byte* keyPtr = keyBytes)
        fixed (byte* detPtr = detBytes)
        {
            CheckHost(
                thing_host_refuse_record(
                    _host,
                    provPtr, (uint)provBytes.Length,
                    schPtr, (uint)schBytes.Length,
                    keyPtr, (uint)keyBytes.Length,
                    detBytes.Length == 0 ? null : detPtr, (uint)detBytes.Length),
                "refuse_record");
        }
    }

    internal void PurgeRecords(string providerId, string schema)
    {
        EnsureNotDisposed();
        byte[] provBytes = Encoding.UTF8.GetBytes(providerId);
        byte[] schBytes = Encoding.UTF8.GetBytes(schema);
        fixed (byte* provPtr = provBytes)
        fixed (byte* schPtr = schBytes)
        {
            CheckHost(
                thing_host_purge_records(_host, provPtr, (uint)provBytes.Length, schPtr, (uint)schBytes.Length),
                "purge_records");
        }
    }

    internal void ShowSurface(string providerId, string surfaceKey)
    {
        EnsureNotDisposed();
        if (_pendingResultsToDrain > 0)
        {
            _deferredSurfaceSwitch = (providerId, surfaceKey);
            return;
        }
        ApplyShowSurface(providerId, surfaceKey);
    }

    private void ApplyShowSurface(string providerId, string surfaceKey)
    {
        byte[] provBytes = Encoding.UTF8.GetBytes(providerId);
        byte[] keyBytes = Encoding.UTF8.GetBytes(surfaceKey);
        fixed (byte* provPtr = provBytes)
        fixed (byte* keyPtr = keyBytes)
        {
            CheckHost(
                thing_host_show_surface(_host, provPtr, (uint)provBytes.Length, keyPtr, (uint)keyBytes.Length),
                $"show_surface({surfaceKey})");
        }
        if (_surfaces.TryGetValue(surfaceKey, out var entry))
            _activeSurface = entry;
    }

    internal void ClearSurface(bool purgeDrafts = true)
    {
        EnsureNotDisposed();
        _deferredSurfaceSwitch = null;
        CheckHost(thing_host_clear_surface(_host, purgeDrafts ? 1u : 0u), "clear_surface");
    }

    internal void ClearFocus()
    {
        EnsureNotDisposed();
        CheckHost(thing_host_clear_focus(_host), "clear_focus");
    }

    internal void ResetDrafts(string? surfaceKey = null)
    {
        EnsureNotDisposed();
        if (surfaceKey is null)
        {
            CheckHost(thing_host_reset_drafts(_host, null, 0, 1), "reset_drafts(all)");
            return;
        }
        byte[] keyBytes = Encoding.UTF8.GetBytes(surfaceKey);
        fixed (byte* keyPtr = keyBytes)
        {
            CheckHost(thing_host_reset_drafts(_host, keyPtr, (uint)keyBytes.Length, 0), $"reset_drafts({surfaceKey})");
        }
    }

    internal void PushInput(in ThingInput input)
    {
        EnsureNotDisposed();
        ThingInput copy = input;
        CheckHost(thing_host_push_input(_host, &copy), "push_input");
    }

    internal void PushTextInput(uint kind, string text, bool hasCursor = false, uint cursorStart = 0, uint cursorEnd = 0)
    {
        EnsureNotDisposed();
        byte[] utf8 = string.IsNullOrEmpty(text) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(text);
        fixed (byte* ptr = utf8)
        {
            var input = new ThingInput
            {
                text_ptr = utf8.Length == 0 ? null : ptr,
                kind = kind,
                text_len = (uint)utf8.Length,
                has_cursor = hasCursor ? 1u : 0u,
                cursor_start = cursorStart,
                cursor_end = cursorEnd,
            };
            CheckHost(thing_host_push_input(_host, &input), "push_text_input");
        }
    }

    internal void Confirm(bool accept, long nowMs)
    {
        EnsureNotDisposed();
        CheckHost(thing_host_confirm(_host, accept ? 1u : 0u, nowMs), "confirm");
    }

    internal ThingConfirmingInfo GetConfirming()
    {
        EnsureNotDisposed();
        ThingConfirming raw = default;
        CheckHost(thing_host_confirming(_host, &raw), "confirming");
        return new ThingConfirmingInfo(
            raw.active != 0,
            DecodeUtf8(raw.surface_ptr, raw.surface_len),
            DecodeUtf8(raw.node_ptr, raw.node_len),
            DecodeUtf8(raw.command_ptr, raw.command_len),
            DecodeUtf8(raw.text_ptr, raw.text_len));
    }

    internal void Resume(byte[] resumeToken, long nowMs)
    {
        if (resumeToken is null) throw new ArgumentNullException(nameof(resumeToken));
        EnsureNotDisposed();
        fixed (byte* ptr = resumeToken)
        {
            CheckHost(
                thing_host_resume(_host, resumeToken.Length == 0 ? null : ptr, (uint)resumeToken.Length, nowMs),
                "resume");
        }
    }

    /// <summary>
    /// Steps Core::frame and decodes every borrowed <c>ThingFrameView</c> arena slice into owned managed objects
    /// BEFORE any command handler or state admission runs.
    /// </summary>
    internal ThingStepResult Step(long nowMs, float viewportW, float viewportH, float scale)
    {
        EnsureNotDisposed();
        ThingFrameView* fv = null;
        CheckHost(thing_host_step(_host, nowMs, viewportW, viewportH, scale, &fv), "step");
        if (fv is null)
            throw new InvalidOperationException("thing_host_step returned null ThingFrameView.");

        byte* arena = fv->bytes_ptr;
        uint arenaLen = fv->bytes_len;

        var outbound = fv->outbound_len > 0 && fv->outbound_ptr is not null
            ? new byte[fv->outbound_len][]
            : Array.Empty<byte[]>();
        for (int i = 0; i < outbound.Length; i++)
            outbound[i] = DecodeSpanBytes(arena, arenaLen, fv->outbound_ptr[i]);

        var effects = fv->effects_len > 0 && fv->effects_ptr is not null
            ? new ThingEffectInfo[fv->effects_len]
            : Array.Empty<ThingEffectInfo>();
        for (int i = 0; i < effects.Length; i++)
        {
            ThingEffect rawEff = fv->effects_ptr[i];
            effects[i] = new ThingEffectInfo(
                rawEff.kind,
                DecodeSpanString(arena, arenaLen, rawEff.target),
                DecodeSpanBytes(arena, arenaLen, rawEff.resume_bytes));
        }

        var diags = fv->diagnostics_len > 0 && fv->diagnostics_ptr is not null
            ? new ThingDiagnosticInfo[fv->diagnostics_len]
            : Array.Empty<ThingDiagnosticInfo>();
        for (int i = 0; i < diags.Length; i++)
        {
            ThingDiagnostic rawDiag = fv->diagnostics_ptr[i];
            diags[i] = new ThingDiagnosticInfo(
                rawDiag.code,
                rawDiag.has_node != 0 ? DecodeSpanString(arena, arenaLen, rawDiag.node) : null,
                DecodeSpanString(arena, arenaLen, rawDiag.surface),
                DecodeSpanString(arena, arenaLen, rawDiag.detail));
        }

        ThingIme rawIme = fv->ime;
        var ime = new ThingImeState(
            rawIme.active != 0,
            rawIme.multiline != 0,
            rawIme.caret_x,
            rawIme.caret_y,
            rawIme.caret_w,
            rawIme.caret_h,
            rawIme.active != 0 ? DecodeSpanString(arena, arenaLen, rawIme.node) : string.Empty,
            rawIme.active != 0 ? DecodeSpanString(arena, arenaLen, rawIme.text) : string.Empty,
            rawIme.window_start,
            rawIme.selection_start,
            rawIme.selection_end,
            rawIme.has_composition != 0,
            rawIme.composition_start,
            rawIme.composition_end);

        return new ThingStepResult
        {
            OutboundInvocations = outbound,
            Effects = effects,
            Diagnostics = diags,
            NextWakeMs = fv->has_next_wake != 0 ? fv->next_wake_ms : null,
            Clipboard = fv->has_clipboard != 0 ? DecodeSpanString(arena, arenaLen, fv->clipboard) : null,
            WantsPointer = fv->wants_pointer != 0,
            WantsKeyboard = fv->wants_keyboard != 0,
            CursorShape = fv->cursor_shape,
            IsConfirming = fv->is_confirming != 0,
            Ime = ime,
        };
    }

    /// <summary>
    /// Dispatches decoded outbound <see cref="CommandInvocation"/>s through matching registered surfaces,
    /// admits their <see cref="CommandResult"/>s, and flushes any deferred surface switch once drained.
    /// </summary>
    internal int DispatchOutbound(ThingStepResult stepResult)
    {
        if (stepResult is null) throw new ArgumentNullException(nameof(stepResult));
        EnsureNotDisposed();

        int dispatched = 0;
        if (stepResult.OutboundInvocations.Length > 0)
        {
            int remainingInBatch = stepResult.OutboundInvocations.Length;
            _pendingResultsToDrain += remainingInBatch;
            try
            {
                foreach (byte[] invBytes in stepResult.OutboundInvocations)
                {
                    try
                    {
                        RegisteredSurfaceEntry? target = ResolveSurfaceForInvocation(invBytes);
                        if (target is null)
                            continue;

                        CommandInvocation inv = target.Wire.DecodeInvocation(invBytes);
                        int seq = _invocationSeqs.TryGetValue(inv.InvocationId, out int prevSeq) ? prevSeq + 1 : 1;
                        _invocationSeqs[inv.InvocationId] = seq;

                        var (resKey, resPayload) = target.HandleInvocationWire(invBytes, seq);
                        AdmitContract(target.ProviderId, CommandResultContractSchema, resKey, resPayload);
                        dispatched++;
                    }
                    finally
                    {
                        remainingInBatch--;
                        _pendingResultsToDrain--;
                    }
                }
            }
            finally
            {
                if (remainingInBatch > 0)
                    _pendingResultsToDrain -= remainingInBatch;
                if (_pendingResultsToDrain <= 0)
                {
                    _pendingResultsToDrain = 0;
                    FlushDeferredSurfaceSwitch();
                }
            }
        }
        else if (_pendingResultsToDrain <= 0)
        {
            FlushDeferredSurfaceSwitch();
        }

        foreach (ThingEffectInfo eff in stepResult.Effects)
        {
            if (eff.Kind == THING_EFFECT_OPEN_SURFACE && _surfaces.TryGetValue(eff.Target, out var nextSurf))
                ShowSurface(nextSurf.ProviderId, nextSurf.SurfaceKey);
        }

        return dispatched;
    }

    private RegisteredSurfaceEntry? ResolveSurfaceForInvocation(byte[] invBytes)
    {
        var probeWire = (_activeSurface ?? _defaultSurface)?.Wire ?? ThingWire.Default;
        try
        {
            CommandInvocation inv = probeWire.DecodeInvocation(invBytes);
            if (_surfaces.TryGetValue(inv.SurfaceKey, out var exact))
                return exact;
        }
        catch
        {
            // Fall through and probe registered wires if a custom wire was used.
        }

        foreach (var entry in _surfaces.Values)
        {
            try
            {
                CommandInvocation inv = entry.Wire.DecodeInvocation(invBytes);
                if (string.Equals(inv.SurfaceKey, entry.SurfaceKey, StringComparison.Ordinal))
                    return entry;
            }
            catch
            {
                // Continue probing.
            }
        }

        return _activeSurface ?? _defaultSurface;
    }

    private void FlushDeferredSurfaceSwitch()
    {
        if (_deferredSurfaceSwitch is { } pending && _pendingResultsToDrain <= 0)
        {
            _deferredSurfaceSwitch = null;
            ApplyShowSurface(pending.ProviderId, pending.SurfaceKey);
        }
    }

    /// <summary>
    /// Compiles the last stepped <c>RenderIr</c> to GPU instances/batches and copies all data out into an
    /// owned <see cref="ThingGpuFrameSnapshot"/>. Advances monotonic <c>frame_id &gt;= 1</c> even on
    /// <c>THING_ERR_COMPILE</c>. Guards <c>Buffer.MemoryCopy</c> when <c>chunks_len == 0</c> while preserving
    /// <c>full_reset != 0</c>.
    /// </summary>
    internal bool TryCompileGpu(
        ulong completedFrameId,
        out ThingGpuFrameSnapshot? snapshot,
        out ThingCompileFailure? compileError)
    {
        EnsureNotDisposed();
        ulong frameId = _nextFrameId++;
        ThingGpuFrameView* view = null;
        ThingCompileError err = default;
        int rc = thing_host_compile_gpu(_host, frameId, completedFrameId, &view, &err);

        if (rc == THING_ERR_COMPILE)
        {
            snapshot = null;
            compileError = new ThingCompileFailure(
                err.kind,
                GetLastError(_host),
                err.retiring_epoch,
                err.wait_for_frame_id,
                err.frame_id,
                err.completed_frame_id,
                err.prev_id,
                err.got_id,
                err.font_id,
                err.needed,
                err.free_texels,
                err.texels,
                err.cap,
                err.offset,
                err.total_texels);
            return false;
        }

        CheckHost(rc, "compile_gpu");
        if (view is null)
            throw new InvalidOperationException("thing_host_compile_gpu returned null ThingGpuFrameView.");

        compileError = null;
        snapshot = CopyGpuFrameSnapshot(frameId, view, AtlasTotalTexelsCount, AtlasHeight);
        return true;
    }

    internal ThingStepResult StepAndCompileGpu(
        long nowMs,
        float viewportW,
        float viewportH,
        float scale,
        ulong completedFrameId,
        out ThingGpuFrameSnapshot? snapshot,
        out ThingCompileFailure? compileError)
    {
        ThingStepResult step = Step(nowMs, viewportW, viewportH, scale);
        if (DispatchOutbound(step) > 0)
            step = Step(nowMs, viewportW, viewportH, scale);
        TryCompileGpu(completedFrameId, out snapshot, out compileError);
        return step;
    }

    private static ThingGpuFrameSnapshot CopyGpuFrameSnapshot(
        ulong frameId,
        ThingGpuFrameView* view,
        uint atlasTotalTexels,
        uint atlasTex2DHeight)
    {
        var batches = view->batches_len > 0 && view->batches_ptr is not null
            ? new ThingGpuBatch[view->batches_len]
            : Array.Empty<ThingGpuBatch>();
        if (batches.Length > 0)
        {
            fixed (ThingGpuBatch* dst = batches)
            {
                long bytes = (long)batches.Length * sizeof(ThingGpuBatch);
                Buffer.MemoryCopy(view->batches_ptr, dst, bytes, bytes);
            }
        }

        uint instCount = view->instances_len;
        var instWords = instCount > 0 && view->instances_ptr is not null
            ? new uint[instCount * InstanceWordCount]
            : Array.Empty<uint>();
        if (instWords.Length > 0)
        {
            fixed (uint* dst = instWords)
            {
                long bytes = (long)instCount * sizeof(ThingGpuInstance);
                Buffer.MemoryCopy(view->instances_ptr, dst, bytes, bytes);
            }
        }

        uint clipCount = view->clips_len;
        var clipWords = clipCount > 0 && view->clips_ptr is not null
            ? new uint[clipCount * ClipWordCount]
            : Array.Empty<uint>();
        if (clipWords.Length > 0)
        {
            fixed (uint* dst = clipWords)
            {
                long bytes = (long)clipCount * sizeof(ThingGpuClipRect);
                Buffer.MemoryCopy(view->clips_ptr, dst, bytes, bytes);
            }
        }

        uint stopCount = view->stops_len;
        var stopWords = stopCount > 0 && view->stops_ptr is not null
            ? new uint[stopCount * StopWordCount]
            : Array.Empty<uint>();
        if (stopWords.Length > 0)
        {
            fixed (uint* dst = stopWords)
            {
                long bytes = (long)stopCount * sizeof(ThingGradientStop);
                Buffer.MemoryCopy(view->stops_ptr, dst, bytes, bytes);
            }
        }

        ThingAtlasDelta delta = view->atlas_delta;
        ThingAtlasChunk[] chunks = delta.chunks_len > 0 && delta.chunks_ptr is not null
            ? new ThingAtlasChunk[delta.chunks_len]
            : Array.Empty<ThingAtlasChunk>();
        if (chunks.Length > 0)
        {
            fixed (ThingAtlasChunk* dst = chunks)
            {
                long bytes = (long)chunks.Length * sizeof(ThingAtlasChunk);
                Buffer.MemoryCopy(delta.chunks_ptr, dst, bytes, bytes);
            }
        }

        // Guard Buffer.MemoryCopy when chunks_len == 0 / staging_bytes_len == 0 (staging_bytes_ptr may be NULL),
        // while preserving full_reset != 0 so zero+upload of the 2 MiB mirror still runs.
        byte[] stagingBytes = delta.chunks_len > 0 && delta.staging_bytes_len > 0 && delta.staging_bytes_ptr is not null
            ? new byte[delta.staging_bytes_len]
            : Array.Empty<byte>();
        if (stagingBytes.Length > 0)
        {
            fixed (byte* dst = stagingBytes)
            {
                Buffer.MemoryCopy(delta.staging_bytes_ptr, dst, stagingBytes.Length, stagingBytes.Length);
            }
        }

        return new ThingGpuFrameSnapshot
        {
            FrameId = frameId,
            AtlasEpoch = view->atlas_epoch,
            AtlasLayout = view->atlas_layout,
            AtlasTotalTexels = atlasTotalTexels,
            AtlasTex2DWidth = view->atlas_tex2d_width,
            AtlasTex2DHeight = atlasTex2DHeight,
            Batches = batches,
            InstanceWords = instWords,
            ClipWords = clipWords,
            StopWords = stopWords,
            InstanceCount = instCount,
            ClipCount = clipCount,
            StopCount = stopCount,
            AtlasDelta = new ThingAtlasDeltaSnapshot
            {
                Chunks = chunks,
                StagingBytes = stagingBytes,
                Epoch = delta.epoch,
                FrameId = delta.frame_id,
                FullReset = delta.full_reset != 0,
                TexelFormat = delta.texel_format,
            },
        };
    }

    private void CheckHost(int rc, string op)
    {
        if (rc == THING_OK) return;
        string msg = GetLastError(_host);
        throw new InvalidOperationException(string.IsNullOrEmpty(msg)
            ? $"thing_host_{op} failed with status {rc}."
            : $"thing_host_{op} failed ({rc}): {msg}");
    }

    private void EnsureNotDisposed()
    {
        if (_disposed || _host is null)
            throw new ObjectDisposedException(nameof(ThingV2Session));
    }

    private static string GetContractSchema<T>(bool useVersion)
    {
        var attr = typeof(T).GetCustomAttribute<CultDocumentAttribute>(inherit: false)
            ?? throw new InvalidOperationException($"Type '{typeof(T).Name}' is missing [CultDocument].");
        return useVersion ? attr.SchemaVersion : attr.SchemaName;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_host is not null)
        {
            thing_host_destroy(_host);
            _host = null;
        }
    }
}
