using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace BadDay.Client;

/// <summary>
/// C99 ABI v2 P/Invoke bindings and sequential struct definitions matching
/// <c>crates/thing-ffi/include/thing_ffi.h</c> (64-bit LP64 / LLP64 only).
/// </summary>
internal static unsafe class ThingV2Native
{
    private const string Lib = "thing_ffi";

    internal const uint THING_FFI_ABI_VERSION = 2u;

    // Status codes
    internal const int THING_OK = 0;
    internal const int THING_ERR_NULL = -1;
    internal const int THING_ERR_INVALID_ARG = -2;
    internal const int THING_ERR_INVALID_UTF8 = -3;
    internal const int THING_ERR_INVALID_FONT = -4;
    internal const int THING_ERR_CODEC = -5;
    internal const int THING_ERR_PANIC = -6;
    internal const int THING_ERR_INTERNAL = -7;
    internal const int THING_ERR_COMPILE = -8;
    internal const int THING_ERR_NO_FRAME = -9;

    // HarfBuzz GPU shader discovery constants
    internal const uint THING_SHADER_STAGE_VERTEX = 0u;
    internal const uint THING_SHADER_STAGE_FRAGMENT = 1u;

    internal const uint THING_SHADER_KIND_SHARED = 0u;
    internal const uint THING_SHADER_KIND_DRAW = 1u;
    internal const uint THING_SHADER_KIND_PAINT = 2u;

    internal const uint THING_SHADER_LANG_GLSL = 0u;
    internal const uint THING_SHADER_LANG_HLSL = 1u;
    internal const uint THING_SHADER_LANG_MSL = 2u;

    // GPU atlas layout & texel format
    internal const uint THING_ATLAS_LAYOUT_LINEAR = 0u;
    internal const uint THING_ATLAS_LAYOUT_TEX2D = 1u;

    internal const uint THING_ATLAS_FORMAT_RGBA16I = 0u;
    internal const uint THING_ATLAS_FORMAT_RGBA32I = 1u;

    // GpuBatch draw kinds
    internal const uint THING_BATCH_SOLID_RECT = 0u;
    internal const uint THING_BATCH_GRADIENT_RECT = 1u;
    internal const uint THING_BATCH_HBGPU_DRAW = 2u;
    internal const uint THING_BATCH_HBGPU_PAINT = 3u;
    internal const uint THING_BATCH_IMAGE = 4u;
    internal const uint THING_BATCH_EMBED = 5u;

    // ThingGpuInstance flags
    internal const uint THING_GPU_INSTANCE_FLAG_SHADOW = 1u << 0;
    internal const uint THING_GPU_INSTANCE_FLAG_RADIAL_GRADIENT = 1u << 1;

    // Compile error kinds
    internal const uint THING_COMPILE_ERR_NONE = 0u;
    internal const uint THING_COMPILE_ERR_INVALID_IR = 1u;
    internal const uint THING_COMPILE_ERR_UNSUPPORTED_STROKED = 2u;
    internal const uint THING_COMPILE_ERR_UNSUPPORTED_CELLS = 3u;
    internal const uint THING_COMPILE_ERR_UNKNOWN_FONT = 4u;
    internal const uint THING_COMPILE_ERR_INVALID_GEOMETRY = 5u;
    internal const uint THING_COMPILE_ERR_FONT = 6u;
    internal const uint THING_COMPILE_ERR_ATLAS_CONFIG = 7u;
    internal const uint THING_COMPILE_ERR_FRAME_NOT_STARTED = 8u;
    internal const uint THING_COMPILE_ERR_COMPLETED_AHEAD = 9u;
    internal const uint THING_COMPILE_ERR_NON_MONOTONIC_FRAME = 10u;
    internal const uint THING_COMPILE_ERR_NON_MONOTONIC_DONE = 11u;
    internal const uint THING_COMPILE_ERR_RESET_PENDING = 12u;
    internal const uint THING_COMPILE_ERR_PERSISTENT_FULL = 13u;
    internal const uint THING_COMPILE_ERR_DYNAMIC_RING_FULL = 14u;
    internal const uint THING_COMPILE_ERR_BLOB_TOO_LARGE = 15u;
    internal const uint THING_COMPILE_ERR_OUT_OF_BOUNDS = 16u;
    internal const uint THING_COMPILE_ERR_ENCODE = 17u;

    // HostEffect kinds
    internal const uint THING_EFFECT_OPEN_SURFACE = 0u;
    internal const uint THING_EFFECT_OPEN_EXTERNAL = 1u;

    // Host cursor shapes
    internal const uint THING_CURSOR_DEFAULT = 0u;
    internal const uint THING_CURSOR_POINTER = 1u;
    internal const uint THING_CURSOR_TEXT = 2u;
    internal const uint THING_CURSOR_EW_RESIZE = 3u;
    internal const uint THING_CURSOR_NS_RESIZE = 4u;

    // Diagnostic codes (0..=26)
    internal const uint THING_DIAG_DECODE_REFUSED = 0u;
    internal const uint THING_DIAG_UNRESOLVED_USE = 1u;
    internal const uint THING_DIAG_COMPOSITION_CYCLE = 2u;
    internal const uint THING_DIAG_COMPOSITION_INVALID = 3u;
    internal const uint THING_DIAG_UNDECLARED_COMMAND = 4u;
    internal const uint THING_DIAG_DUPLICATE_NODE_ID = 5u;
    internal const uint THING_DIAG_UNBOUND_PARAM = 6u;
    internal const uint THING_DIAG_EXPANSION_LIMIT = 7u;
    internal const uint THING_DIAG_TOO_DEEP_TO_RESOLVE = 8u;
    internal const uint THING_DIAG_BIND_SCHEMA_MISMATCH = 9u;
    internal const uint THING_DIAG_ASSET_MISSING = 10u;
    internal const uint THING_DIAG_BIND_MEMBER_MISSING = 11u;
    internal const uint THING_DIAG_BIND_TYPE_MISMATCH = 12u;
    internal const uint THING_DIAG_REPEAT_KEY_DUPLICATE = 13u;
    internal const uint THING_DIAG_STALE_VERSION_IGNORED = 14u;
    internal const uint THING_DIAG_STYLE_VALUE_INVALID = 15u;
    internal const uint THING_DIAG_LAYOUT_OUT_OF_RANGE = 16u;
    internal const uint THING_DIAG_OVERLAY_ANCHOR_MISSING = 17u;
    internal const uint THING_DIAG_THEME_TOKEN_UNKNOWN = 18u;
    internal const uint THING_DIAG_MALFORMED_RESULT = 19u;
    internal const uint THING_DIAG_UNKNOWN_INVOCATION = 20u;
    internal const uint THING_DIAG_RESULT_AFTER_TERMINAL = 21u;
    internal const uint THING_DIAG_INVOCATION_TIMED_OUT = 22u;
    internal const uint THING_DIAG_CAPTURE_UNAVAILABLE = 23u;
    internal const uint THING_DIAG_CAPTURE_UNDECLARED = 24u;
    internal const uint THING_DIAG_ACTIVATION_REFUSED = 25u;
    internal const uint THING_DIAG_ACTIVATION_BLOCKED = 26u;

    // Input event kinds
    internal const uint THING_INPUT_KEY = 0u;
    internal const uint THING_INPUT_TEXT = 1u;
    internal const uint THING_INPUT_COMPOSE = 2u;
    internal const uint THING_INPUT_POINTER_DOWN = 3u;
    internal const uint THING_INPUT_POINTER_MOVE = 4u;
    internal const uint THING_INPUT_POINTER_UP = 5u;
    internal const uint THING_INPUT_POINTER_CANCEL = 6u;
    internal const uint THING_INPUT_WHEEL = 7u;
    internal const uint THING_INPUT_FOCUS = 8u;

    // Modifiers
    internal const uint THING_MOD_SHIFT = 1u;
    internal const uint THING_MOD_CTRL = 2u;
    internal const uint THING_MOD_ALT = 4u;
    internal const uint THING_MOD_META = 8u;

    // Pointer buttons
    internal const uint THING_BUTTON_PRIMARY = 0u;
    internal const uint THING_BUTTON_SECONDARY = 1u;
    internal const uint THING_BUTTON_MIDDLE = 2u;

    // Wheel units
    internal const uint THING_WHEEL_UNITS = 0u;
    internal const uint THING_WHEEL_LINES = 1u;

    // Key kinds
    internal const uint THING_KEY_CHAR = 0u;
    internal const uint THING_KEY_ENTER = 1u;
    internal const uint THING_KEY_TAB = 2u;
    internal const uint THING_KEY_BACKSPACE = 3u;
    internal const uint THING_KEY_DELETE = 4u;
    internal const uint THING_KEY_ESCAPE = 5u;
    internal const uint THING_KEY_LEFT = 6u;
    internal const uint THING_KEY_RIGHT = 7u;
    internal const uint THING_KEY_UP = 8u;
    internal const uint THING_KEY_DOWN = 9u;
    internal const uint THING_KEY_HOME = 10u;
    internal const uint THING_KEY_END = 11u;
    internal const uint THING_KEY_PAGE_UP = 12u;
    internal const uint THING_KEY_PAGE_DOWN = 13u;
    internal const uint THING_KEY_INSERT = 14u;
    internal const uint THING_KEY_F = 15u;

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingHost { }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingRgba
    {
        public byte r, g, b, a;
        public ThingRgba(byte r, byte g, byte b, byte a) { this.r = r; this.g = g; this.b = b; this.a = a; }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingSpan
    {
        public uint off;
        public uint len;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingIme
    {
        public uint active;
        public uint multiline;
        public float caret_x;
        public float caret_y;
        public float caret_w;
        public float caret_h;
        public ThingSpan node;
        public ThingSpan text;
        public uint window_start;
        public uint selection_start;
        public uint selection_end;
        public uint has_composition;
        public uint composition_start;
        public uint composition_end;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingEffect
    {
        public uint kind;
        public ThingSpan target;
        public ThingSpan resume_bytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingDiagnostic
    {
        public uint code;
        public uint has_node;
        public ThingSpan surface;
        public ThingSpan node;
        public ThingSpan detail;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingConfirming
    {
        public byte* surface_ptr;
        public byte* node_ptr;
        public byte* command_ptr;
        public byte* text_ptr;
        public uint active;
        public uint surface_len;
        public uint node_len;
        public uint command_len;
        public uint text_len;
        public uint _pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingInput
    {
        public byte* text_ptr;
        public uint kind;
        public uint text_len;
        public float x;
        public float y;
        public float dx;
        public float dy;
        public uint modifiers;
        public uint button;
        public uint wheel_unit;
        public uint key_kind;
        public uint key_code;
        public uint repeat;
        public uint focused;
        public uint has_cursor;
        public uint cursor_start;
        public uint cursor_end;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingThemeColor
    {
        public byte* name_ptr;
        public uint name_len;
        public ThingRgba color;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingFontAxis
    {
        public uint tag;
        public float value;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingFontFeature
    {
        public uint tag;
        public uint value;
        public uint start;
        public uint end;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingFallbackFont
    {
        public ThingFontAxis* axes_ptr;
        public uint face_id;
        public uint inherit_axes;
        public uint axes_len;
        public uint _pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingDropShadow
    {
        public float offset_x;
        public float offset_y;
        public float blur_px;
        public ThingRgba color;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingThemeStyle
    {
        public byte* name_ptr;
        public ThingFontAxis* axes_ptr;
        public ThingFontFeature* features_ptr;
        public uint name_len;
        public ThingRgba color;
        public uint has_font;
        public uint font_id;
        public float size;
        public uint bold;
        public uint italic;
        public uint underline;
        public uint axes_len;
        public uint features_len;
        public uint has_palette;
        public uint palette;
        public uint has_shadow;
        public ThingDropShadow shadow;
        public uint _pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingStateMember
    {
        public byte* name_ptr;
        public uint name_len;
        public uint slot;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingAtlasConfig
    {
        public uint total_texels;
        public uint persistent_texels;
        public uint reset_watermark_texels;
        public uint layout;
        public uint tex2d_width;
        public uint texel_format;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingHostConfig
    {
        public byte* client_ptr;
        public uint client_len;
        public uint timeout_ms;
        public ThingAtlasConfig atlas;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingRect
    {
        public float x, y, w, h;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingRadii
    {
        public float tl, tr, br, bl;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingAffine2D
    {
        public float a, b, c, d, tx, ty;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingGradientStop
    {
        public float offset;
        public ThingRgba color;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingGpuImage
    {
        public ThingSpan uri;
        public ThingSpan alt;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingGpuEmbed
    {
        public ThingSpan slot_kind;
        public ThingSpan slot_id;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingGpuClipRect
    {
        public ThingRect rect;
        public ThingRadii radii;
        public ThingAffine2D inv_transform;
        public uint has_parent;
        public uint parent;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingGpuBatch
    {
        public ulong atlas_epoch;
        public ThingRect scissor;
        public uint kind;
        public uint start;
        public uint count;
        public uint has_scissor;
        public uint has_clip;
        public uint clip_id;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingGpuInstance
    {
        public fixed float bounds[4];
        public fixed float radii[4];
        public ThingAffine2D transform;
        public fixed float color[4];
        public fixed float gradient[4];
        public float opacity;
        public float stroke_width;
        public float shadow_blur_px;
        public uint atlas_offset;
        public uint flags;
        public uint data_offset;
        public uint data_len;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingAtlasChunk
    {
        public uint dst_texel_offset;
        public uint texel_len;
        public uint byte_offset;
        public uint byte_len;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingAtlasDelta
    {
        public ThingAtlasChunk* chunks_ptr;
        public byte* staging_bytes_ptr;
        public ulong epoch;
        public ulong frame_id;
        public uint chunks_len;
        public uint staging_bytes_len;
        public uint full_reset;
        public uint texel_format;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingGpuFrameView
    {
        public ThingGpuBatch* batches_ptr;
        public ThingGpuInstance* instances_ptr;
        public ThingGpuClipRect* clips_ptr;
        public ThingGradientStop* stops_ptr;
        public byte* strings_ptr;
        public ThingGpuImage* images_ptr;
        public ThingGpuEmbed* embeds_ptr;
        public ulong atlas_epoch;
        public uint atlas_layout;
        public uint atlas_tex2d_width;
        public uint batches_len;
        public uint instances_len;
        public uint clips_len;
        public uint stops_len;
        public uint strings_len;
        public uint images_len;
        public uint embeds_len;
        public uint _pad;
        public ThingAtlasDelta atlas_delta;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingCompileError
    {
        public ulong retiring_epoch;
        public ulong wait_for_frame_id;
        public ulong frame_id;
        public ulong completed_frame_id;
        public ulong prev_id;
        public ulong got_id;
        public uint kind;
        public uint font_id;
        public uint needed;
        public uint free_texels;
        public uint texels;
        public uint cap;
        public uint offset;
        public uint total_texels;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThingFrameView
    {
        public byte* bytes_ptr;
        public ThingSpan* outbound_ptr;
        public ThingEffect* effects_ptr;
        public ThingDiagnostic* diagnostics_ptr;
        public long next_wake_ms;
        public uint bytes_len;
        public uint outbound_len;
        public uint effects_len;
        public uint diagnostics_len;
        public uint has_next_wake;
        public uint has_clipboard;
        public ThingSpan clipboard;
        public uint wants_pointer;
        public uint wants_keyboard;
        public uint cursor_shape;
        public uint is_confirming;
        public ThingIme ime;
    }

    // 25 exports from crates/thing-ffi/include/thing_ffi.h

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern uint thing_ffi_abi_version();

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_ffi_harfbuzz_version(byte** out_ptr, uint* out_len);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_ffi_shader_source(uint stage, uint kind, uint lang, byte** out_ptr, uint* out_len);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_host_create(ThingHostConfig* config, ThingHost** out_host);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void thing_host_destroy(ThingHost* host);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_host_last_error(ThingHost* host, byte** out_ptr, uint* out_len);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_host_register_face(
        ThingHost* host, byte* bytes_ptr, uint bytes_len, uint face_index, uint* out_face_id, uint* out_font_id);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_host_set_font_fallback(
        ThingHost* host, ThingFallbackFont* entries_ptr, uint entries_len);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_host_set_theme(
        ThingHost* host, ThingThemeColor* colors_ptr, uint colors_len, ThingThemeStyle* styles_ptr, uint styles_len, float scrollbar);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_host_register_schema(
        ThingHost* host, byte* schema_ptr, uint schema_len, ThingStateMember* members_ptr, uint members_len);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_host_admit_contract(
        ThingHost* host,
        byte* provider_ptr, uint provider_len,
        byte* schema_ptr, uint schema_len,
        byte* key_ptr, uint key_len,
        byte* payload_ptr, uint payload_len,
        byte* stored_at_ptr, uint stored_at_len);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_host_admit_state(
        ThingHost* host,
        byte* provider_ptr, uint provider_len,
        byte* schema_ptr, uint schema_len,
        byte* key_ptr, uint key_len,
        byte* payload_ptr, uint payload_len);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_host_delete_record(
        ThingHost* host,
        byte* provider_ptr, uint provider_len,
        byte* schema_ptr, uint schema_len,
        byte* key_ptr, uint key_len);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_host_refuse_record(
        ThingHost* host,
        byte* provider_ptr, uint provider_len,
        byte* schema_ptr, uint schema_len,
        byte* key_ptr, uint key_len,
        byte* detail_ptr, uint detail_len);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_host_purge_records(
        ThingHost* host,
        byte* provider_ptr, uint provider_len,
        byte* schema_ptr, uint schema_len);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_host_show_surface(
        ThingHost* host,
        byte* provider_ptr, uint provider_len,
        byte* key_ptr, uint key_len);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_host_clear_surface(ThingHost* host, uint purge_drafts);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_host_clear_focus(ThingHost* host);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_host_reset_drafts(
        ThingHost* host, byte* surface_ptr, uint surface_len, uint all_surfaces);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_host_push_input(ThingHost* host, ThingInput* input);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_host_confirm(ThingHost* host, uint accept, long now_ms);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_host_confirming(ThingHost* host, ThingConfirming* out_confirming);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_host_resume(
        ThingHost* host, byte* resume_ptr, uint resume_len, long now_ms);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_host_step(
        ThingHost* host, long now_ms, float viewport_w, float viewport_h, float scale, ThingFrameView** out_frame);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int thing_host_compile_gpu(
        ThingHost* host, ulong frame_id, ulong completed_frame_id, ThingGpuFrameView** out_gpu, ThingCompileError* out_err);

    internal static string DecodeUtf8(byte* ptr, uint len) =>
        ptr is null || len == 0 ? string.Empty : Encoding.UTF8.GetString(ptr, checked((int)len));

    internal static string DecodeSpanString(byte* arenaPtr, uint arenaLen, ThingSpan span)
    {
        if (span.len == 0) return string.Empty;
        if (arenaPtr is null || (ulong)span.off + span.len > arenaLen)
            throw new ArgumentOutOfRangeException(nameof(span), $"Span [{span.off}, +{span.len}) exceeds arena length {arenaLen}.");
        return Encoding.UTF8.GetString(arenaPtr + span.off, checked((int)span.len));
    }

    internal static byte[] DecodeSpanBytes(byte* arenaPtr, uint arenaLen, ThingSpan span)
    {
        if (span.len == 0) return Array.Empty<byte>();
        if (arenaPtr is null || (ulong)span.off + span.len > arenaLen)
            throw new ArgumentOutOfRangeException(nameof(span), $"Span [{span.off}, +{span.len}) exceeds arena length {arenaLen}.");
        var dst = new byte[span.len];
        Marshal.Copy((IntPtr)(arenaPtr + span.off), dst, 0, dst.Length);
        return dst;
    }

    internal static uint PackTag(string tag)
    {
        if (tag is null || tag.Length != 4)
            throw new ArgumentException($"OpenType tag must be 4 ASCII characters, got '{tag}'.", nameof(tag));
        return ((uint)(byte)tag[0] << 24)
            | ((uint)(byte)tag[1] << 16)
            | ((uint)(byte)tag[2] << 8)
            | (byte)tag[3];
    }

    internal static string GetHarfbuzzVersion()
    {
        byte* ptr = null;
        uint len = 0;
        int rc = thing_ffi_harfbuzz_version(&ptr, &len);
        if (rc != THING_OK)
            throw new InvalidOperationException($"thing_ffi_harfbuzz_version failed with {rc}.");
        return DecodeUtf8(ptr, len);
    }

    internal static string GetShaderSource(uint stage, uint kind, uint lang = THING_SHADER_LANG_GLSL)
    {
        byte* ptr = null;
        uint len = 0;
        int rc = thing_ffi_shader_source(stage, kind, lang, &ptr, &len);
        if (rc != THING_OK)
            throw new InvalidOperationException($"thing_ffi_shader_source({stage}, {kind}, {lang}) failed with {rc}.");
        return DecodeUtf8(ptr, len);
    }

    internal static string GetLastError(ThingHost* host)
    {
        if (host is null) return string.Empty;
        byte* ptr = null;
        uint len = 0;
        int rc = thing_host_last_error(host, &ptr, &len);
        return rc == THING_OK ? DecodeUtf8(ptr, len) : string.Empty;
    }

    internal static void VerifyAbiLayout()
    {
        if (IntPtr.Size != 8)
            throw new PlatformNotSupportedException($"thing-ffi ABI v2 requires 64-bit LP64/LLP64, got pointer size {IntPtr.Size}.");

        uint abi = thing_ffi_abi_version();
        if (abi != THING_FFI_ABI_VERSION)
            throw new InvalidOperationException($"thing_ffi_abi_version() returned {abi}, expected {THING_FFI_ABI_VERSION}.");

        AssertSize(sizeof(ThingRgba), 4, nameof(ThingRgba));
        AssertSize(sizeof(ThingSpan), 8, nameof(ThingSpan));
        AssertSize(sizeof(ThingIme), 64, nameof(ThingIme));
        AssertSize(sizeof(ThingEffect), 20, nameof(ThingEffect));
        AssertSize(sizeof(ThingDiagnostic), 32, nameof(ThingDiagnostic));
        AssertSize(sizeof(ThingConfirming), 56, nameof(ThingConfirming));
        AssertSize(sizeof(ThingInput), 72, nameof(ThingInput));
        AssertSize(sizeof(ThingThemeColor), 16, nameof(ThingThemeColor));
        AssertSize(sizeof(ThingFontAxis), 8, nameof(ThingFontAxis));
        AssertSize(sizeof(ThingFontFeature), 16, nameof(ThingFontFeature));
        AssertSize(sizeof(ThingFallbackFont), 24, nameof(ThingFallbackFont));
        AssertSize(sizeof(ThingDropShadow), 16, nameof(ThingDropShadow));
        AssertSize(sizeof(ThingThemeStyle), 96, nameof(ThingThemeStyle));
        AssertSize(sizeof(ThingStateMember), 16, nameof(ThingStateMember));
        AssertSize(sizeof(ThingAtlasConfig), 24, nameof(ThingAtlasConfig));
        AssertSize(sizeof(ThingHostConfig), 40, nameof(ThingHostConfig));
        AssertSize(sizeof(ThingRect), 16, nameof(ThingRect));
        AssertSize(sizeof(ThingRadii), 16, nameof(ThingRadii));
        AssertSize(sizeof(ThingAffine2D), 24, nameof(ThingAffine2D));
        AssertSize(sizeof(ThingGradientStop), 8, nameof(ThingGradientStop));
        AssertSize(sizeof(ThingGpuImage), 16, nameof(ThingGpuImage));
        AssertSize(sizeof(ThingGpuEmbed), 16, nameof(ThingGpuEmbed));
        AssertSize(sizeof(ThingGpuClipRect), 64, nameof(ThingGpuClipRect));
        AssertSize(sizeof(ThingGpuBatch), 48, nameof(ThingGpuBatch));
        AssertSize(sizeof(ThingGpuInstance), 116, nameof(ThingGpuInstance));
        AssertSize(sizeof(ThingAtlasChunk), 16, nameof(ThingAtlasChunk));
        AssertSize(sizeof(ThingAtlasDelta), 48, nameof(ThingAtlasDelta));
        AssertSize(sizeof(ThingGpuFrameView), 152, nameof(ThingGpuFrameView));
        AssertSize(sizeof(ThingCompileError), 80, nameof(ThingCompileError));
        AssertSize(sizeof(ThingFrameView), 152, nameof(ThingFrameView));

        // Key field offsets verified against crates/thing-ffi/tests/ffi.rs
        ThingGpuInstance inst = default;
        byte* instBase = (byte*)&inst;
        AssertOffset((int)((byte*)inst.bounds - instBase), 0, "ThingGpuInstance.bounds");
        AssertOffset((int)((byte*)inst.radii - instBase), 16, "ThingGpuInstance.radii");
        AssertOffset((int)((byte*)&inst.transform - instBase), 32, "ThingGpuInstance.transform");
        AssertOffset((int)((byte*)inst.color - instBase), 56, "ThingGpuInstance.color");
        AssertOffset((int)((byte*)inst.gradient - instBase), 72, "ThingGpuInstance.gradient");
        AssertOffset((int)((byte*)&inst.opacity - instBase), 88, "ThingGpuInstance.opacity");
        AssertOffset((int)((byte*)&inst.stroke_width - instBase), 92, "ThingGpuInstance.stroke_width");
        AssertOffset((int)((byte*)&inst.shadow_blur_px - instBase), 96, "ThingGpuInstance.shadow_blur_px");
        AssertOffset((int)((byte*)&inst.atlas_offset - instBase), 100, "ThingGpuInstance.atlas_offset");
        AssertOffset((int)((byte*)&inst.flags - instBase), 104, "ThingGpuInstance.flags");
        AssertOffset((int)((byte*)&inst.data_offset - instBase), 108, "ThingGpuInstance.data_offset");
        AssertOffset((int)((byte*)&inst.data_len - instBase), 112, "ThingGpuInstance.data_len");

        ThingGpuFrameView gpu = default;
        byte* gpuBase = (byte*)&gpu;
        AssertOffset((int)((byte*)&gpu.atlas_epoch - gpuBase), 56, "ThingGpuFrameView.atlas_epoch");
        AssertOffset((int)((byte*)&gpu.atlas_layout - gpuBase), 64, "ThingGpuFrameView.atlas_layout");
        AssertOffset((int)((byte*)&gpu.atlas_tex2d_width - gpuBase), 68, "ThingGpuFrameView.atlas_tex2d_width");
        AssertOffset((int)((byte*)&gpu.atlas_delta - gpuBase), 104, "ThingGpuFrameView.atlas_delta");

        ThingFrameView fv = default;
        byte* fvBase = (byte*)&fv;
        AssertOffset((int)((byte*)&fv.next_wake_ms - fvBase), 32, "ThingFrameView.next_wake_ms");
        AssertOffset((int)((byte*)&fv.clipboard - fvBase), 64, "ThingFrameView.clipboard");
        AssertOffset((int)((byte*)&fv.wants_pointer - fvBase), 72, "ThingFrameView.wants_pointer");
        AssertOffset((int)((byte*)&fv.ime - fvBase), 88, "ThingFrameView.ime");

        ThingAtlasDelta delta = default;
        byte* deltaBase = (byte*)&delta;
        AssertOffset((int)((byte*)&delta.epoch - deltaBase), 16, "ThingAtlasDelta.epoch");
        AssertOffset((int)((byte*)&delta.frame_id - deltaBase), 24, "ThingAtlasDelta.frame_id");
        AssertOffset((int)((byte*)&delta.full_reset - deltaBase), 40, "ThingAtlasDelta.full_reset");

        ThingCompileError cerr = default;
        byte* cerrBase = (byte*)&cerr;
        AssertOffset((int)((byte*)&cerr.kind - cerrBase), 48, "ThingCompileError.kind");
        AssertOffset((int)((byte*)&cerr.total_texels - cerrBase), 76, "ThingCompileError.total_texels");

        ThingInput inp = default;
        byte* inpBase = (byte*)&inp;
        AssertOffset((int)((byte*)&inp.x - inpBase), 16, "ThingInput.x");
        AssertOffset((int)((byte*)&inp.modifiers - inpBase), 32, "ThingInput.modifiers");
        AssertOffset((int)((byte*)&inp.key_kind - inpBase), 44, "ThingInput.key_kind");
        AssertOffset((int)((byte*)&inp.cursor_end - inpBase), 68, "ThingInput.cursor_end");

        ThingThemeStyle ts = default;
        byte* tsBase = (byte*)&ts;
        AssertOffset((int)((byte*)&ts.name_len - tsBase), 24, "ThingThemeStyle.name_len");
        AssertOffset((int)((byte*)&ts.shadow - tsBase), 76, "ThingThemeStyle.shadow");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AssertSize(int actual, int expected, string name)
    {
        if (actual != expected)
            throw new InvalidOperationException($"ABI mismatch: sizeof({name}) == {actual}, expected {expected}.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AssertOffset(int actual, int expected, string field)
    {
        if (actual != expected)
            throw new InvalidOperationException($"ABI mismatch: offsetof({field}) == {actual}, expected {expected}.");
    }
}
