using System;
using Godot;

namespace BadDay.Client;

/// <summary>
/// The scene's look: PlayStation-1-era 3D (lodur:ruling:bds-look-ps1-anatomy, lodur:ruling:bds-native-res-ps1-surface,
/// lodur:ruling:bds-native-res-keep-dither). Every number the look has is here. ps1.gdshader draws every surface (vertices snapped to the
/// coarse virtual grid, affine texture, unfiltered texels, Gouraud light and fog, all per vertex) and ps1_post.gdshader the native-resolution
/// framebuffer (15-bit colour and 4x4 ordered dither per native pixel). Surface arithmetic runs in raw sRGB values without colour management
/// (<c>no : source_color</c>); when <c>OUTPUT_IS_SRGB</c> is false (Forward+, <c>hdr_2d=false</c>), <c>ps1.gdshader</c> converts <c>ALBEDO</c>
/// via <c>srgb_to_linear</c> while <c>ps1_post.gdshader</c> stays in sRGB space (<c>TRANSLUCENT</c> <c>blend_mix</c> executes in linear space).
/// </summary>
public static class Look
{
    /// <summary>The virtual vertex-snap grid height in lines (lodur:ruling:bds-native-res-ps1-surface, lodur:ruling:bds-native-res-keep-dither): not framebuffer lines.</summary>
    public const int SnapLines = 240;

    public static readonly Color Background = new(0.10f, 0.10f, 0.11f);
    /// <summary>The floor's tile: noise on this colour, grouted with <see cref="Grout"/>.</summary>
    public static readonly Color Scenery = Color.Color8(0x1b, 0x26, 0x32);
    public static readonly Color Grout = Color.Color8(0x0d, 0x15, 0x1d);
    public static readonly Color Skin = Color.Color8(196, 146, 120);
    public static readonly Color Glow = new(0.85f, 0.95f, 1f);
    /// <summary>Blood: a saturated red, a placeholder tuned by eye later.</summary>
    public static readonly Color Blood = new(0.78f, 0.04f, 0.05f);
    public static readonly Color BloodStain = new(0.52f, 0.02f, 0.03f);

    /// <summary>The key light's direction (where it comes from, in the world), its colour and the ambient: ps1.js's.</summary>
    public static readonly Vector3 KeyDirection = new Vector3(-0.4f, 0.8f, 0.45f).Normalized();
    public static readonly Color KeyColor = new(0.95f, 0.90f, 0.82f);
    public static readonly Color AmbientColor = new(0.30f, 0.34f, 0.42f);

    /// <summary>Fog toward <see cref="Background"/>, by view depth in metres.</summary>
    public const float FogNear = 4f, FogFar = 14f;

    /// <summary>The chamber's light at full glow (it reaches 0.9 m): added per vertex to the key and the ambient.</summary>
    public const float GlowLightEnergy = 4f;

    private static ImageTexture? _skinTexture, _tileTexture, _propTexture, _stumpTexture, _stumpExtremityTexture, _bloodSplatTexture;

    /// <summary>The skin: 8 x 8 texels of <see cref="Skin"/> with a little noise.</summary>
    public static ImageTexture SkinTexture => _skinTexture ??= Noise(8, 8, Skin, 0.035f, 7);

    /// <summary>32 x 32 radial cross-section tissue strip for stump caps with subcutis fat (marrow -> bone -> periosteum -> striated muscle -> fat -> dermis -> skin).</summary>
    public static ImageTexture StumpTexture => _stumpTexture ??= RadialTissue(hasFat: true, 19);

    /// <summary>32 x 32 radial cross-section tissue strip for extremity stump caps without fat (Foot, Palm, Thumb, Fingers).</summary>
    public static ImageTexture StumpExtremityTexture => _stumpExtremityTexture ??= RadialTissue(hasFat: false, 23);

    /// <summary>The floor's tile: 32 x 32 texels of <see cref="Scenery"/> with noise and a texel of grout on two edges.</summary>
    public static ImageTexture TileTexture => _tileTexture ??= Noise(32, 32, Scenery, 0.02f, 11, (x, y) => x == 0 || y == 0, Grout);

    /// <summary>Warm-grey tiled surface for non-Fella dynamic props.</summary>
    public static ImageTexture PropTexture => _propTexture ??= Noise(16, 16, new Color(0.76f, 0.72f, 0.65f), 0.03f, 13, (x, y) => x == 0 || y == 0, new Color(0.52f, 0.49f, 0.44f));

    /// <summary>16 x 16 RGBA8 binary-alpha irregular multi-lobed PS1 blood blotch (unfiltered nearest-neighbor cutout).</summary>
    public static ImageTexture BloodSplatTexture => _bloodSplatTexture ??= BuildBloodSplatTexture();

    /// <summary>The scene's environment: a colour background, linear, no sky and no glow. Every surface is unshaded, so it lights nothing.</summary>
    public static WorldEnvironment World() => new()
    {
        Environment = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Color,
            BackgroundColor = Background,
            TonemapMode = Godot.Environment.ToneMapper.Linear,
        },
    };

    /// <summary>Sets the look's constant shader globals, once. Main sets ps1_snap_res, Chamber the glow.</summary>
    public static void Apply()
    {
        Set("ps1_key_dir", KeyDirection);
        Set("ps1_key_color", Rgb(KeyColor));
        Set("ps1_ambient", Rgb(AmbientColor));
        Set("ps1_fog_color", Rgb(Background));
        Set("ps1_fog_near", FogNear);
        Set("ps1_fog_far", FogFar);
        Set("ps1_spot_pos", Vector3.Zero);
        Set("ps1_spot_dir", Vector3.Down);
        Set("ps1_spot_color", new Vector3(0.4f, 0.9f, 1f));
        Set("ps1_spot_energy", 0f);
    }

    internal static Vector2 ComputeSnapRes(Vector2I size) =>
        new(size.Y > 0 ? size.X * (SnapLines / (float)size.Y) : SnapLines, SnapLines);

    /// <summary>The framebuffer pass: a full-screen rect under the HUD/Editor UI that applies per-native-pixel 15-bit colour and 4x4 ordered dither.</summary>
    internal static CanvasLayer CreatePost()
    {
        var layer = new CanvasLayer { Name = "Post", Layer = -1 };
        layer.AddChild(new ColorRect
        {
            Name = "Quantise",
            Material = new ShaderMaterial { Shader = GD.Load<Shader>("res://ps1_post.gdshader") },
            MouseFilter = Control.MouseFilterEnum.Ignore,
            AnchorRight = 1,
            AnchorBottom = 1,
        });
        return layer;
    }

    public static void Set(string name, Variant value) => RenderingServer.GlobalShaderParameterSet(name, value);

    public static Vector3 Rgb(Color c) => new(c.R, c.G, c.B);

    /// <summary>
    /// The PS1 material: <paramref name="texture"/> (white if null) times <paramref name="tint"/>, lit and fogged per vertex. Below alpha 1 it is
    /// the translucent variant of the same shader. <paramref name="tile"/> is the world's metres per texture repeat (0: the mesh's UV).
    /// </summary>
    public static ShaderMaterial Ps1(Texture2D? texture, Color tint, float alpha = 1f, bool emissive = false, float tile = 0f, bool tileLocal = false)
    {
        var source = GD.Load<Shader>("res://ps1.gdshader");
        var shader = alpha < 1f ? new Shader { Code = "#define TRANSLUCENT\n" + source.Code } : source;
        var material = new ShaderMaterial { Shader = shader };
        material.SetShaderParameter("albedo_tex", texture);
        material.SetShaderParameter("tint", Rgb(tint));
        material.SetShaderParameter("stain_color", Rgb(BloodStain));
        material.SetShaderParameter("alpha", alpha);
        material.SetShaderParameter("emissive", emissive);
        material.SetShaderParameter("tile", tile);
        material.SetShaderParameter("tile_local", tileLocal);
        return material;
    }

    /// <summary>
    /// The office's mouse cursor: a knife, tip at the top left corner (the hotspot), blade running down to the right into a handle, 32 x 32,
    /// drawn pixel by pixel here so the client carries no art file. The blade is steel with a dark edge; the handle is brown.
    /// </summary>
    public static Image KnifeCursor()
    {
        const int size = 32;
        var image = Image.CreateEmpty(size, size, false, Image.Format.Rgba8);
        image.Fill(new Color(0, 0, 0, 0));
        var steel = Color.Color8(0xc8, 0xd0, 0xd8);
        var edge = Color.Color8(0x20, 0x24, 0x2a);
        var grip = Color.Color8(0x5a, 0x34, 0x1c);
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                // Distance from the pixel to the knife's axis, the diagonal x = y, and the position along it.
                float along = (x + y) / 2f, across = Math.Abs(x - y) / 1.4142135f;
                if (along > 29f) continue;
                bool handle = along > 17f;
                float half = handle ? 3f : 4.2f * (1f - 0.2f * along / 17f) * Math.Min(1f, along / 3f + 0.15f);
                if (across > half) continue;
                image.SetPixel(x, y, handle ? grip : across > half - 1f || along < 1f ? edge : steel);
            }
        return image;
    }

    public static Image SyringeCursor(Color fluid)
    {
        const int size = 32;
        var image = Image.CreateEmpty(size, size, false, Image.Format.Rgba8);
        image.Fill(new Color(0, 0, 0, 0));
        var steel = Color.Color8(0xd0, 0xd8, 0xe0);
        var outline = Color.Color8(0x20, 0x24, 0x2a);
        var glass = Color.Color8(0xc4, 0xd4, 0xdc);
        var plunger = Color.Color8(0x88, 0x92, 0x9e);
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float along = (x + y) / 2f;
                float across = Math.Abs(x - y) / 1.4142135f;
                if (along > 29f) continue;

                if (along <= 8f)
                {
                    // Needle tip at (0, 0) hotspot
                    if (across <= 0.85f)
                        image.SetPixel(x, y, across > 0.45f ? outline : steel);
                }
                else if (along <= 21f)
                {
                    // Glass barrel filled with fluid
                    float half = along < 10f ? 2.2f : 3.4f;
                    if (across <= half)
                    {
                        bool border = across > half - 1.0f || along < 9f || along > 20f;
                        image.SetPixel(x, y, border ? outline : (along > 11f && along < 18.5f ? fluid : glass));
                    }
                }
                else
                {
                    // Plunger shaft and thumb cap
                    float half = along > 26.5f ? 3.8f : 1.5f;
                    if (across <= half)
                        image.SetPixel(x, y, across > half - 0.9f ? outline : plunger);
                }
            }
        return image;
    }

    private static ImageTexture RadialTissue(bool hasFat, ulong seed)
    {
        const int size = 32;
        var rng = new RandomNumberGenerator { Seed = seed };
        var image = Image.CreateEmpty(size, size, false, Image.Format.Rgb8);
        var marrow = new Color(0.28f, 0.05f, 0.06f);
        var bone = new Color(0.88f, 0.84f, 0.72f);
        var periosteum = new Color(0.20f, 0.03f, 0.04f);
        var muscle = new Color(0.48f, 0.07f, 0.08f);
        var fascia = new Color(0.62f, 0.22f, 0.20f);
        var fat = new Color(0.92f, 0.82f, 0.42f);
        var dermis = new Color(0.56f, 0.04f, 0.05f);
        int muscleEnd = hasFat ? 24 : 27;

        for (int y = 0; y < size; y++)
        {
            bool fascicle = (y & 3) == 0;
            for (int x = 0; x < size; x++)
            {
                Color c;
                float spread;
                if (x <= 2) { c = marrow; spread = 0.03f; }
                else if (x <= 7) { c = bone; spread = 0.025f; }
                else if (x <= 9) { c = periosteum; spread = 0.02f; }
                else if (x <= muscleEnd)
                {
                    c = fascicle ? fascia : muscle;
                    spread = 0.04f;
                }
                else if (hasFat && x <= 27) { c = fat; spread = 0.035f; }
                else if (x <= 29) { c = dermis; spread = 0.025f; }
                else { c = Skin; spread = 0.035f; }

                float k = rng.RandfRange(-spread, spread);
                image.SetPixel(x, y, new Color(Math.Clamp(c.R + k, 0, 1), Math.Clamp(c.G + k, 0, 1), Math.Clamp(c.B + k, 0, 1)));
            }
        }
        return ImageTexture.CreateFromImage(image);
    }

    private static ImageTexture BuildBloodSplatTexture()
    {
        const int size = 16;
        // 16x16 irregular multi-lobed blotch mask (1 = opaque white texel, 0 = transparent cutout; 1px transparent border).
        ReadOnlySpan<string> rows = new[]
        {
            "................",
            "......###.......",
            "....#######.....",
            "...#########..#.",
            "..###########...",
            ".#############..",
            ".##############.",
            "..#############.",
            "..#############.",
            ".##############.",
            ".#############..",
            "..###########...",
            "...#########....",
            "....####..##....",
            "..#.............",
            "................",
        };
        var image = Image.CreateEmpty(size, size, false, Image.Format.Rgba8);
        var clear = new Color(1f, 1f, 1f, 0f);
        var solid = new Color(1f, 1f, 1f, 1f);
        for (int y = 0; y < size; y++)
        {
            string row = rows[y];
            for (int x = 0; x < size; x++)
                image.SetPixel(x, y, row[x] == '#' ? solid : clear);
        }
        return ImageTexture.CreateFromImage(image);
    }

    private static ImageTexture Noise(int w, int h, Color baseColour, float spread, ulong seed, Func<int, int, bool>? grouted = null, Color? groutColour = null)
    {
        var rng = new RandomNumberGenerator { Seed = seed };
        var image = Image.CreateEmpty(w, h, false, Image.Format.Rgb8);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var c = grouted?.Invoke(x, y) == true ? groutColour ?? baseColour : baseColour;
                float k = rng.RandfRange(-spread, spread);
                image.SetPixel(x, y, new Color(Math.Clamp(c.R + k, 0, 1), Math.Clamp(c.G + k, 0, 1), Math.Clamp(c.B + k, 0, 1)));
            }
        return ImageTexture.CreateFromImage(image);
    }
}
