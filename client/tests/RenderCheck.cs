using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BadDay.Core;
using BadDay.Ymir;
using Godot;
using Ymir.Box3D;

namespace BadDay.Client.Tests;

/// <summary>
/// The windowed check of the PS1 look: it renders real frames (forward_plus, the client's renderer) and reads them back. Every reading is
/// deterministic (seed 1, ticks pinned, physics frozen before a capture, probes drawn with the client's own materials), so a bound
/// sits at the geometric midpoint of the shipped worst and the least claimed mutant and needs at least 1.2 between them
/// (lodur:ruling:deterministic-bound-margin; a zero reading, shipped or mutant, is counted as lodur:ruling:deterministic-bound-zero-reading says: half a unit shipped, one unit mutant, each bound's comment stating it); tests/render-mutants.sh breaks the shipped code once per claim and wants that claim's line to fail.
/// <c>godot --path client res://tests/RenderCheck.tscn [-- --frames=dir]</c>; exit code 0 passes, 1 fails. It needs a window.
/// </summary>
public partial class RenderCheck : Node
{
    private const int Width = 1280, Height = 720;
    private const double WatchdogSeconds = 120;
    // Bounds (shipped worst, least claimed mutant, separation) are in each check's comment.
    private const int OddLevelFloor = 1299, FigureMisses = 1, NativeNonUnitSteps = 13, LiveSnapPixels = 77, SnapBound = 4, DitherPixels = 480, LaneRadius = 3;
    private const double SymmetryMillimetres = 85, NeckBound = 1.12, FogLevels = 4.7, LightLevels = 10.5, MipPercent = 6.5, GlowLevels = 1.51;

    private readonly List<string> _failures = new();
    private Main _main = null!;
    private OrbitCamera _camera = null!;
    private string? _frames;
    private bool _done;

    private BodyPainBoxSession Session => _main.PainBox;

    public override void _Ready()
    {
        foreach (var arg in OS.GetCmdlineUserArgs())
            if (arg.StartsWith("--frames=")) _frames = arg["--frames=".Length..];
        _ = RunAsync();
    }

    public override void _Process(double delta)
    {
        if (!_done && Time.GetTicksMsec() > WatchdogSeconds * 1000)
        {
            Fail("watchdog", $"no result after {WatchdogSeconds} s");
            Finish();
        }
    }

    private async Task RunAsync()
    {
        try
        {
            DisplayServer.WindowSetSize(new Vector2I(Width, Height));
            _main = GD.Load<PackedScene>("res://Main.tscn").Instantiate<Main>();
            AddChild(_main);
            _camera = _main.GetNode<OrbitCamera>("Camera");
            _main.Hud.Visible = false; // the HUD draws above the post pass: it is not the 3D's
            Engine.PhysicsTicksPerSecond = 1200;
            if (_main.Failure is { } failure) Fail("start", failure);
            else await Scenario();
        }
        catch (Exception e)
        {
            Fail("exception", e.ToString());
        }
        Finish();
    }

    private async Task Scenario()
    {
        await Frames(3);
        var window = GetWindow().Size;
        if (window != new Vector2I(Width, Height)) { Fail("window", $"the window is {window}, not {Width}x{Height}"); return; }
        var rd = RenderingServer.GetRenderingDevice();
        var method = RenderingServer.GetCurrentRenderingMethod();
        var vp = GetViewport();
        bool hdr2d = vp.UseHdr2D || (bool)ProjectSettings.GetSetting("rendering/viewport/hdr_2d", false);
        bool debanding = vp.UseDebanding || (bool)ProjectSettings.GetSetting("rendering/anti_aliasing/quality/use_debanding", false);
        int msaa3d = Math.Max((int)vp.Msaa3D, (int)ProjectSettings.GetSetting("rendering/anti_aliasing/quality/msaa_3d", 0));
        int screenSpaceAa = Math.Max((int)vp.ScreenSpaceAA, (int)ProjectSettings.GetSetting("rendering/anti_aliasing/quality/screen_space_aa", 0));
        bool useTaa = vp.UseTaa || (bool)ProjectSettings.GetSetting("rendering/anti_aliasing/quality/use_taa", false);
        if (rd is null || method != "forward_plus" || hdr2d || debanding || msaa3d != 0 || screenSpaceAa != 0 || useTaa)
        {
            Fail("renderer", $"expected forward_plus with RenderingDevice non-null and hdr_2d/debanding/msaa_3d/screen_space_aa/use_taa off; got method={method}, rd={(rd is null ? "null" : "ok")}, hdr_2d={hdr2d}, debanding={debanding}, msaa_3d={msaa3d}, screen_space_aa={screenSpaceAa}, use_taa={useTaa}");
            return;
        }

        // The play view at tick 240 of seed 1.
        await UntilTick(240);
        _main.SetPhysicsProcess(false); // the run stops here; the carriers settle on its pose
        await Frames(3);
        var play = await Capture("play");

        CheckFifteenBit(play);

        _main.Chamber.Volume.Visible = false; // the translucent box tints the hand bodies inside it
        CheckFigureWhereLanesAre(await Capture("play-clear"));
        _main.Chamber.Volume.Visible = true;
        await CheckNeck();
        CheckSymmetry();

        var home = _camera.Transform;
        _camera.Distance = 0.9f;
        await Frames(2);
        await Capture("close");
        _camera.Transform = home;

        await CheckLiveSnap();
        await CheckNativeRes();
        await CheckSnapAndAffine();
        await CheckShading();
        await CheckGlow();
    }

    /// <summary>
    /// 15-bit colour: every channel of every pixel is a multiple of 8 (within one level of the 8-bit rounding), and the odd multiples of 8 (8, 24, 40 ...)
    /// appear, which 12-bit colour (multiples of 16) never draws. Off-grid channels: bound 0; shipped 0, post off 1728190. Channels within one level of an
    /// odd multiple: floor 1299 = sqrt(1 x 1686211); shipped reads 1686211 (the least non-12-bit mutant is dither-bayer2 at 1576990), 12-bit post 0 (counted as 1, lodur:ruling:deterministic-bound-zero-reading),
    /// separation 1686211.
    /// </summary>
    private void CheckFifteenBit(Frame f)
    {
        int bad = 0, odd = 0;
        for (int i = 0; i < f.Data.Length; i += 4)
            for (int c = 0; c < 3; c++)
            {
                if (f.Data[i + c] % 8 is not (0 or 1 or 7)) bad++;
                if (f.Data[i + c] % 16 is 7 or 8 or 9) odd++;
            }
        Report("15-bit", bad, 0);
        Check(bad == 0, "15-bit", $"{bad} channels are not a multiple of 8");
        Report("15-bit: channels at an odd multiple of 8", odd, OddLevelFloor);
        Check(odd >= OddLevelFloor, "15-bit", $"only {odd} channels are at an odd multiple of 8 (8, 24, 40 ...), under {OddLevelFloor}: the framebuffer is not 15-bit");
    }

    /// <summary>
    /// Each dynamic body's lane origin, projected through the camera, lands within <see cref="LaneRadius"/> px (3 px: one coarse 240-line vertex-snap
    /// cell at 720p, independent of framebuffer resolution) of a figure pixel (skin is red over blue; floor, background and chamber are blue over red).
    /// Bound 1 of 19 = sqrt(0.5 x 4) rounded down: shipped 0 (counted as half a body, lodur:ruling:deterministic-bound-zero-reading), the least claimed mutant
    /// skin-unposed 4, carriers left unposed 19, separation 8; all other claimed mutants read 0.
    /// </summary>
    private void CheckFigureWhereLanesAre(Frame play)
    {
        var view = Session.View;
        var camera = GetViewport().GetCamera3D();
        int missed = 0, checkedBodies = 0;
        for (int i = 0; i < view.Count; i++)
        {
            var kind = (Box3DSoaKind)view.Kind[i];
            if (kind is Box3DSoaKind.StaticBox or Box3DSoaKind.Anchor) continue;
            var p = camera.UnprojectPosition(new Vector3(view.PositionX[i], view.PositionY[i], view.PositionZ[i]));
            int x = (int)p.X, y = (int)p.Y;
            checkedBodies++;
            bool figure = false;
            for (int dy = -LaneRadius; dy <= LaneRadius && !figure; dy++)
                for (int dx = -LaneRadius; dx <= LaneRadius && !figure; dx++)
                {
                    int px = x + dx, py = y + dy;
                    if (px >= 0 && py >= 0 && px < Width && py < Height && (play.Rgb(px, py) >> 16 & 0xff) >= (play.Rgb(px, py) & 0xff) + 16) figure = true;
                }
            if (!figure) missed++;
        }
        Report("figure at lanes", missed, FigureMisses);
        Check(checkedBodies > 5 && missed <= FigureMisses, "figure at lanes", $"{missed} of {checkedBodies} dynamic bodies' origins are not within {LaneRadius} px of a figure pixel");
    }

    /// <summary>
    /// A real neck is drawn. The chamber is hidden and the camera put straight in front of the head, 1.2 m away; the reading is the figure pixels on the row
    /// 1 cm below the projected neck joint (the torso's pose times the joint's local anchor) over the figure pixels on the row through the projected head origin:
    /// how wide the figure is at the neck against how wide at the head. Bound 1.12 = sqrt(0.69 x 1.83): shipped 0.69 (60 px over 87), the least claimed mutant
    /// fella-primitives (the primitive box torso, 0.30 m wide, drawn again beside the skin) 1.83 (181 px over 99), separation 2.65; skin-unposed reads 0.68.
    /// </summary>
    private async Task CheckNeck()
    {
        var plan = SeatedPuppet.Plan;
        int head = plan.PartIndex("Head"), torso = plan.PartIndex("Torso");
        var headPose = _main.Bodies.PoseOf(SeatedPuppet.FirstStableId + (ulong)head)!.Value;
        var torsoPose = _main.Bodies.PoseOf(SeatedPuppet.FirstStableId + (ulong)torso)!.Value;
        var torsoDef = plan.Parts[torso];
        var torsoCreation = new Transform3D(new Basis(new Quaternion(torsoDef.Rotation.X, torsoDef.Rotation.Y, torsoDef.Rotation.Z, torsoDef.Rotation.W)), new Vector3(torsoDef.Position.X, torsoDef.Position.Y, torsoDef.Position.Z));
        var anchor = plan.Joints[plan.JointIndex("Neck")].Anchor;
        var neck = torsoPose * (torsoCreation.AffineInverse() * new Vector3(anchor.X, anchor.Y, anchor.Z));

        _main.Chamber.Visible = false;
        var home = _camera.Transform;
        _camera.GlobalTransform = new Transform3D(Basis.Identity, headPose.Origin + new Vector3(0, 0, 1.2f));
        await Frames(3);
        var frame = await Capture("neck");
        var camera = GetViewport().GetCamera3D();
        int neckRow = (int)camera.UnprojectPosition(neck + new Vector3(0, -0.01f, 0)).Y;
        int headRow = (int)camera.UnprojectPosition(headPose.Origin).Y;
        int FigureOn(int y)
        {
            int n = 0;
            for (int x = 0; x < Width; x++) if ((frame.Rgb(x, y) >> 16 & 0xff) >= (frame.Rgb(x, y) & 0xff) + 16) n++;
            return n;
        }
        int atNeck = FigureOn(neckRow), atHead = FigureOn(headRow);
        double ratio = atHead > 0 ? atNeck / (double)atHead : double.PositiveInfinity;
        Report($"neck: figure width at the neck over at the head ({atNeck} px over {atHead} px)", ratio, NeckBound);
        Check(atHead > 0 && ratio <= NeckBound, "neck", $"the figure is {atNeck} px wide a centimetre below the neck joint and {atHead} px wide at the head: the ratio {ratio:0.##} is over {NeckBound}");
        _camera.Transform = home;
        _main.Chamber.Visible = true;
    }

    /// <summary>
    /// The rest-pose mesh is left-right symmetric: no rendering, a count of the skin's own vertices (<see cref="FellaSkin.MirrorGap"/>, millimetres).
    /// Bound 85 mm = sqrt(55.9 x 128.9): shipped 55.9 mm, the least claimed mutant skin-lopsided (the left half's vertices stretched 1.5 times in x) 128.9 mm, separation 2.3.
    /// </summary>
    private void CheckSymmetry()
    {
        double gap = _main.Bodies.Skin.MirrorGap() * 1000.0;
        Report("symmetry: largest mirror distance of the rest mesh in mm", gap, SymmetryMillimetres);
        Check(gap <= SymmetryMillimetres, "symmetry", $"the rest mesh is {gap:0.#} mm from its mirror image at worst (bound {SymmetryMillimetres})");
    }

    /// <summary>
    /// Live 240-line vertex snap: renders probes under the live ps1_snap_res written by Main.SetSnapGrid without overwriting it.
    /// Ten vertical strips (2.4 px wide, 300 px tall) and ten horizontal strips (300 px wide, 2.4 px tall) are centred on 3-px grid
    /// lines (the 240-line virtual snap grid at 1280x720), alongside a 60 x 60 px reference quad aligned to 3-px grid lines.
    /// Under live (426.667, 240) snapping every 2.4-px strip collapses to zero area (0 white pixels); native (1280, 720) leaves 2-px strips.
    /// Bound 77 pixels = sqrt(0.5 x 12000): shipped 0 (counted as half a pixel, lodur:ruling:deterministic-bound-zero-reading), snap-res-native 12000, separation 24000.
    /// </summary>
    private async Task CheckLiveSnap()
    {
        _main.Bodies.Visible = false;
        _main.Chamber.Visible = false;
        var home = _camera.Transform;
        Look.Set("ps1_glow_energy", 0f);
        _camera.GlobalTransform = new Transform3D(Basis.Identity, new Vector3(0, 0, 3f));
        await Frames(1);

        var probes = new Node3D();
        _main.AddChild(probes);
        var backdrop = new MeshInstance3D { Mesh = new QuadMesh { Size = new Vector2(10, 10) }, MaterialOverride = Look.Ps1(null, Colors.Black, emissive: true), Position = new Vector3(0, 0, 1.45f) };
        probes.AddChild(backdrop);

        var verts = new List<Vector3>();
        void AddRect(float x0, float y0, float x1, float y1)
        {
            var tl = _camera.ProjectPosition(new Vector2(x0, y0), 1.5f);
            var tr = _camera.ProjectPosition(new Vector2(x1, y0), 1.5f);
            var br = _camera.ProjectPosition(new Vector2(x1, y1), 1.5f);
            var bl = _camera.ProjectPosition(new Vector2(x0, y1), 1.5f);
            verts.Add(tl); verts.Add(tr); verts.Add(br);
            verts.Add(tl); verts.Add(br); verts.Add(bl);
        }

        AddRect(610f, 330f, 670f, 390f);
        for (int i = 0; i < 10; i++)
        {
            float x0 = 190f + i * 30f;
            AddRect(x0 - 1.2f, 210f, x0 + 1.2f, 510f);
            float y0 = 225f + i * 30f;
            AddRect(760f, y0 - 1.2f, 1060f, y0 + 1.2f);
        }

        var strips = new MeshInstance3D
        {
            Mesh = TriangleMesh(verts.ToArray(), Enumerable.Repeat(Vector3.Back, verts.Count).ToArray(), new Vector2[verts.Count]),
            MaterialOverride = Look.Ps1(null, Colors.White, emissive: true),
        };
        probes.AddChild(strips);
        await Frames(3);
        var frame = await Capture("live-snap");

        int refWhite = 0, stripWhite = 0;
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                if (frame.Luma(x, y) <= 128) continue;
                if (x >= 600 && x < 680 && y >= 320 && y < 400) refWhite++;
                else stripWhite++;
            }

        Report($"live-snap: uncollapsed strip pixels (ref {refWhite} px)", stripWhite, LiveSnapPixels);
        Check(refWhite >= 3000 && stripWhite <= LiveSnapPixels, "live-snap", $"{stripWhite} strip pixels uncollapsed (ref {refWhite} px, bound {LiveSnapPixels}): live ps1_snap_res is not 240-line aspect-scaled");

        probes.QueueFree();
        _camera.Transform = home;
        Look.Set("ps1_glow_energy", Look.GlowLightEnergy * _main.Chamber.Glow);
        _main.Bodies.Visible = true;
        _main.Chamber.Visible = true;
    }

    /// <summary>
    /// Native-resolution framebuffer: a 45-degree emissive white right triangle at z = 1.50 over a pure-black emissive 10 x 10 quad at z = 1.45,
    /// camera at (0, 0, 3) (depth 1.50 m &lt; FogNear 4 m) and ps1_snap_res = (Width, Height). Pure black and pure white sit outside the 4x4 dither
    /// thresholds (0 and 248), so the diagonal edge steps cleanly by 1 pixel per row at native resolution; any 2x2 or 3x3 block quantization
    /// leaves runs of 0-step rows followed by multi-pixel jumps. Bound 13 steps = sqrt(0.5 x 345): shipped 0 over 347 rows (counted as half a step,
    /// lodur:ruling:deterministic-bound-zero-reading), block-3px 345 over 345 rows, block-2px 345 over 345 rows, separation 690.
    /// </summary>
    private async Task CheckNativeRes()
    {
        _main.Bodies.Visible = false;
        _main.Chamber.Visible = false;
        var home = _camera.Transform;
        var res = _main.SnapRes;
        Look.Set("ps1_glow_energy", 0f);
        Look.Set("ps1_snap_res", new Vector2(Width, Height));
        var probes = new Node3D();
        _main.AddChild(probes);
        _camera.GlobalTransform = new Transform3D(Basis.Identity, new Vector3(0, 0, 3f));

        var backdrop = new MeshInstance3D { Mesh = new QuadMesh { Size = new Vector2(10, 10) }, MaterialOverride = Look.Ps1(null, Colors.Black, emissive: true), Position = new Vector3(0, 0, 1.45f) };
        var tri = new MeshInstance3D
        {
            Mesh = TriangleMesh(new[] { new Vector3(-0.4f, -0.4f, 0), new Vector3(0.4f, 0.4f, 0), new Vector3(0.4f, -0.4f, 0) }, Enumerable.Repeat(Vector3.Back, 3).ToArray(), new Vector2[3]),
            MaterialOverride = Look.Ps1(null, Colors.White, emissive: true),
            Position = new Vector3(0, 0, 1.50f),
        };
        probes.AddChild(backdrop);
        probes.AddChild(tri);
        await Frames(3);
        var frame = await Capture("native-res");

        int yTop = -1, yBot = -1;
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
                if (frame.Luma(x, y) > 128)
                {
                    if (yTop < 0) yTop = y;
                    yBot = y;
                    break;
                }

        int nonUnitSteps = 0, checkedRows = 0;
        int? prevX = null;
        if (yTop >= 0 && yBot - yTop > 20)
            for (int y = yTop + 10; y <= yBot - 10; y++)
            {
                int transX = -1;
                for (int x = 0; x < Width; x++)
                    if (frame.Luma(x, y) > 128) { transX = x; break; }
                if (transX < 0) { nonUnitSteps++; checkedRows++; prevX = null; continue; }
                if (prevX is { } px)
                {
                    checkedRows++;
                    if (Math.Abs(transX - px) != 1) nonUnitSteps++;
                }
                prevX = transX;
            }

        Report($"native-res: non-unit edge steps over {checkedRows} rows", nonUnitSteps, NativeNonUnitSteps);
        Check(checkedRows >= 200 && nonUnitSteps <= NativeNonUnitSteps, "native-res", $"{nonUnitSteps} non-unit horizontal edge steps over {checkedRows} rows (bound {NativeNonUnitSteps})");

        probes.QueueFree();
        _camera.Transform = home;
        Look.Set("ps1_snap_res", res);
        Look.Set("ps1_glow_energy", Look.GlowLightEnergy * _main.Chamber.Glow);
        _main.Bodies.Visible = true;
        _main.Chamber.Visible = true;
    }

    /// <summary>
    /// The snap and the affine probes: the figure and floor are hidden and a probe is drawn with the client's own material under the client's camera.
    /// Snap: a box on a 30-line grid (24 px cells), its drawn cells against the cells the CPU-projected hull covers with its corners snapped to
    /// that grid and with them not snapped. Affine: one triangle with a checker texture seen from 60 degrees, one scanline, the widths of its texel runs.
    /// </summary>
    private async Task CheckSnapAndAffine()
    {
        _main.Bodies.Visible = false;
        _main.Chamber.Visible = false;
        var home = _camera.Transform;
        var res = _main.SnapRes;
        var probes = new Node3D();
        _main.AddChild(probes);

        // Snap. Cells of 24 px; the pose is chosen so that snapping moves enough of the silhouette to count.
        const int coarse = 24;
        Look.Set("ps1_snap_res", new Vector2(Width / (float)coarse, Height / (float)coarse));
        _camera.GlobalTransform = new Transform3D(Basis.Identity, new Vector3(0, 0, 3f));
        var box = new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(1.2f, 0.8f, 0.6f) }, MaterialOverride = Look.Ps1(null, Colors.White, emissive: true) };
        box.Transform = new Transform3D(new Basis(Vector3.Up, 0.5f) * new Basis(Vector3.Right, 0.35f), new Vector3(0.13f, -0.07f, 0f));
        probes.AddChild(box);
        await Frames(3);
        var snapFrame = await Capture("snap");
        var corners = new List<Vector2>();
        foreach (var sx in new[] { -0.6f, 0.6f }) foreach (var sy in new[] { -0.4f, 0.4f }) foreach (var sz in new[] { -0.3f, 0.3f })
            corners.Add(_camera.UnprojectPosition(box.GlobalTransform * new Vector3(sx, sy, sz)));
        var exact = Hull(corners);
        var snapped = Hull(corners.Select(p => new Vector2(Width / 2f + coarse * MathF.Floor((p.X - Width / 2f) / coarse + 0.5f), Height / 2f - coarse * MathF.Floor(-(p.Y - Height / 2f) / coarse + 0.5f))).ToList());
        int offSnapped = 0, offExact = 0;
        for (int by = CellOf(0, Height, coarse); by <= CellOf(Height - 1, Height, coarse); by++)
            for (int bx = CellOf(0, Width, coarse); bx <= CellOf(Width - 1, Width, coarse); bx++)
            {
                var centre = new Vector2(Width / 2f + (bx + 0.5f) * coarse, Height / 2f + (by + 0.5f) * coarse);
                bool drawn = snapFrame.Luma((int)centre.X, (int)centre.Y) > 128, wantSnapped = Inside(snapped, centre), wantExact = Inside(exact, centre);
                if (drawn != wantSnapped) offSnapped++;
                if (drawn != wantExact) offExact++;
            }
        // Bound 4 cells: shipped worst 2 (native-res rasterization of the snapped hull), snap off 9 (sqrt(2 x 9) = 4.24, separation 4.5).
        Report("snap: cells off the snapped hull", offSnapped, SnapBound);
        Report("snap: cells off the unsnapped hull", offExact, 0);
        Check(offSnapped <= SnapBound, "snap", $"{offSnapped} cells differ from the hull of the snapped corners (the unsnapped hull differs in {offExact})");
        Check(offExact >= 4, "snap", $"the pose does not tell snapping from not: the drawn cells differ from the unsnapped hull in {offExact}");
        box.QueueFree();

        // Affine. Full resolution, the camera at the triangle's base height so its base edge is the horizon row: a row 40 px above is a constant-height scanline.
        Look.Set("ps1_snap_res", new Vector2(Width, Height));
        _camera.GlobalTransform = new Transform3D(Basis.Identity, new Vector3(0, -0.6f, 3f));
        var checker = Image.CreateEmpty(2, 2, false, Image.Format.Rgb8);
        checker.SetPixel(0, 0, Colors.White); checker.SetPixel(1, 1, Colors.White); checker.SetPixel(1, 0, Colors.Black); checker.SetPixel(0, 1, Colors.Black);
        var mesh = TriangleMesh(new[] { new Vector3(-1.6f, -0.6f, 0), new Vector3(-1.6f, 1.8f, 0), new Vector3(1.6f, -0.6f, 0) }, new[] { Vector3.Back, Vector3.Back, Vector3.Back }, new[] { new Vector2(0, 0), new Vector2(0, 8), new Vector2(8, 0) });
        var triangle = new MeshInstance3D { Mesh = mesh, MaterialOverride = Look.Ps1(ImageTexture.CreateFromImage(checker), Colors.White, emissive: true) };
        triangle.Transform = new Transform3D(new Basis(Vector3.Up, Mathf.DegToRad(60)), Vector3.Zero);
        probes.AddChild(triangle);
        await Frames(3);
        var affineFrame = await Capture("affine");
        var runs = Runs(affineFrame, Height / 2 - 40);
        float spread = runs.Count > 3 ? runs.Skip(1).Take(runs.Count - 2).Max() - runs.Skip(1).Take(runs.Count - 2).Min() : float.PositiveInfinity;
        // Bound 8 px: shipped worst 1, perspective-correct UVs 67 (sqrt(1 x 67) = 8.2, separation 67).
        Report("affine: spread of texel run widths in px (" + string.Join(" ", runs) + ")", spread, 8);
        Check(runs.Count >= 6 && spread <= 8, "affine", $"texel runs along a scanline are {string.Join(" ", runs)} px wide (spread {spread}); an affine texture keeps them equal within 8");

        probes.QueueFree();
        _camera.Transform = home;
        Look.Set("ps1_snap_res", res);
        _main.Bodies.Visible = true;
        _main.Chamber.Visible = true;
    }

    /// <summary>
    /// The shading probes, each a surface drawn with the client's own material under the client's camera (the figure and chamber hidden, the chamber's
    /// glow off): ordered dither on a flat field, fog at 9 m, per-vertex light on a triangle whose vertex normals differ, and a minified texture that
    /// carries mipmaps. Every reading is a deterministic count or mean; each bound's comment gives shipped worst, least mutant and separation.
    /// </summary>
    private async Task CheckShading()
    {
        _main.Bodies.Visible = false;
        _main.Chamber.Visible = false;
        var home = _camera.Transform;
        var res = _main.SnapRes;
        Look.Set("ps1_glow_energy", 0f);
        var probes = new Node3D();
        _main.AddChild(probes);
        _camera.GlobalTransform = new Transform3D(Basis.Identity, new Vector3(0, 0, 3f));

        // Dither: three flat emissive fields whose channels sit on every threshold of ps1.js's 4x4 matrix. A channel of raw value v is at level
        // (v + d) / 8 * 8 at a native pixel whose matrix value is d, and the matrix holds the eight values -4 .. 3 (each twice); a channel of v mod 8 = 3, 2, 1, 0, 7, 6, 5
        // changes level between the matrix values -4|-3, -3|-2, -2|-1, -1|0, 0|1, 1|2, 2|3, and v mod 8 = 4 never does. The fields below hold these seven
        // thresholds (and three channels at 4), so a pixel's three channels in the three fields read the matrix value of its cell exactly: a 2x2 matrix, a
        // transposed one, a 3x3 block dither or one cell changed shows in some field. The level a channel must read is the one the matrix value gives, no level below accepted
        // (the 8-bit readback of v is exact: every n of 0..255 survives n / 255 x 255 in float32), within 1 of the 8-bit rounding.
        int[][] fields = { new[] { 99, 98, 97 }, new[] { 96, 103, 102 }, new[] { 101, 100, 100 } };
        int offDither = 0;
        for (int f = 0; f < fields.Length; f++)
        {
            int[] raw = fields[f];
            var field = new MeshInstance3D { Mesh = new QuadMesh { Size = new Vector2(30, 30) }, MaterialOverride = Look.Ps1(null, new Color(raw[0] / 255f, raw[1] / 255f, raw[2] / 255f), emissive: true) };
            probes.AddChild(field);
            await Frames(3);
            var flat = await Capture("dither" + f);
            for (int y = 0; y < Height; y++)
                for (int x = 0; x < Width; x++)
                {
                    int d = Bayer[x % 4][y % 4];
                    bool ok = true;
                    for (int c = 0; c < 3; c++) ok &= Math.Abs(flat.Data[4 * (y * Width + x) + c] - (raw[c] + d) / 8 * 8) <= 1;
                    if (!ok) offDither++;
                }
            field.QueueFree();
        }
        // Bound 480 pixel readings of 2764800 (three fields of 921600) = sqrt(0.5 x 460800): shipped 0 (counted as half a reading,
        // lodur:ruling:deterministic-bound-zero-reading), the 2x2 matrix 460800, the transposed one 691200, 3x3 block dither 1152180, dither off 1267200, round-to-nearest 1958400, no-srgb-to-linear 2764800, separation 921600.
        Report("dither: pixels off ps1.js's matrix, three fields", offDither, DitherPixels);
        Check(offDither <= DitherPixels, "dither", $"{offDither} pixel readings of three flat fields differ from the 4x4 ordered dither");

        // Fog: a white wall at 6, 9 and 12 m against the literals 4 and 14 m (Look's are not read: a changed FogNear or FogFar must show) and the literal
        // background (0.10, 0.10, 0.11), the smoothstep 0.104, 0.5 and 0.896 of them; linear fog would read 0.2, 0.5 and 0.8. The wall's colour is the
        // 8-bit mix toward the background, and the mean of a 300 px square (75 periods of the matrix per axis) is that colour's mean level after the
        // dither and the floor to 8, which round-to-nearest would lift by 4.
        var wall = new MeshInstance3D { Mesh = new QuadMesh { Size = new Vector2(30, 30) }, MaterialOverride = Look.Ps1(null, Colors.White, emissive: true) };
        probes.AddChild(wall);
        double worst = 0;
        float[] bg = { 0.10f, 0.10f, 0.11f };
        foreach (float depth in new[] { 6f, 9f, 12f })
        {
            wall.Position = new Vector3(0, 0, 3f - depth);
            await Frames(3);
            var fogFrame = await Capture("fog" + depth);
            float t = Math.Clamp((depth - 4f) / (14f - 4f), 0f, 1f), fogged = t * t * (3 - 2 * t);
            for (int c = 0; c < 3; c++)
            {
                double sum = 0; int n = 0;
                for (int y = Height / 2 - 150; y < Height / 2 + 150; y++)
                    for (int x = Width / 2 - 150; x < Width / 2 + 150; x++) { sum += fogFrame.Data[4 * (y * Width + x) + c]; n++; }
                int mixed = (int)Math.Round(255 * (1 - fogged * (1 - bg[c])));
                double want = Bayer.SelectMany(col => col).Average(d => Math.Clamp(mixed + d, 0, 255) / 8 * 8);
                worst = Math.Max(worst, Math.Abs(sum / n - want));
            }
        }
        // Bound 4.7 levels = sqrt(1 x 22): shipped worst 1, fog linear 22, fog centred wide (2 to 16 m) 22, FogNear 6 42, FogFar 18 67, fog off 203, separation 22.
        // (Round-to-nearest reads 4 and the 12-bit post 8 here; the first is the dither line's claim.)
        Report("fog: mean level off the fogged colour at 6, 9 and 12 m", worst, FogLevels);
        Check(worst <= FogLevels, "fog", $"a wall at 6, 9 or 12 m reads {worst:F1} levels from white fogged by the literal smoothstep of 4 to 14 m toward the background");
        wall.QueueFree();

        // Light: one grey triangle facing the camera, vertex normals at 0 and -+120 degrees from the key (dots 1, -0.5, -0.5). Light per vertex is the
        // clamped dot at the corners interpolated across the face; per pixel it would be the dot of the interpolated normal, clamped after. One row
        // near the base, the red channel against the barycentric blend of the corners' light.
        Look.Set("ps1_snap_res", new Vector2(Width, Height));
        var key = Look.KeyDirection;
        var u = key.Cross(Vector3.Right).Normalized();
        var normals = new[] { key, key * -0.5f + u * 0.8660254f, key * -0.5f - u * 0.8660254f };
        var corners = new[] { new Vector3(-1.2f, -0.8f, 0), new Vector3(0, 0.9f, 0), new Vector3(1.2f, -0.8f, 0) };
        var lit = new MeshInstance3D { Mesh = TriangleMesh(corners, normals, new Vector2[3]), MaterialOverride = Look.Ps1(null, new Color(0.5f, 0.5f, 0.5f)) };
        probes.AddChild(lit);
        await Frames(3);
        var litFrame = await Capture("light");
        var screen = corners.Select(c => _camera.UnprojectPosition(c)).ToArray();
        int row = (int)(screen[0].Y + (screen[1].Y - screen[0].Y) * 0.12f);
        double err = 0; int samples = 0;
        for (int x = 0; x < Width; x++)
        {
            var p = new Vector2(x + 0.5f, row + 0.5f);
            float den = (screen[1].Y - screen[2].Y) * (screen[0].X - screen[2].X) + (screen[2].X - screen[1].X) * (screen[0].Y - screen[2].Y);
            float w0 = ((screen[1].Y - screen[2].Y) * (p.X - screen[2].X) + (screen[2].X - screen[1].X) * (p.Y - screen[2].Y)) / den;
            float w1 = ((screen[2].Y - screen[0].Y) * (p.X - screen[2].X) + (screen[0].X - screen[2].X) * (p.Y - screen[2].Y)) / den;
            float w2 = 1 - w0 - w1;
            if (w0 < 0.04f || w1 < 0.04f || w2 < 0.04f) continue;
            float dots = w0 * Math.Max(normals[0].Dot(key), 0) + w1 * Math.Max(normals[1].Dot(key), 0) + w2 * Math.Max(normals[2].Dot(key), 0);
            err += Math.Abs(litFrame.Data[4 * (row * Width + x)] - Math.Min(1f, 0.5f * (Look.AmbientColor.R + Look.KeyColor.R * dots)) * 255);
            samples++;
        }
        double lightErr = samples > 100 ? err / samples : double.PositiveInfinity;
        // Bound 10.5 levels = sqrt(4.04 x 27.04): shipped worst 4.04, light per pixel 27.04, separation 6.7. (The 12-bit post reads 8.02.)
        Report($"light: mean red level off the Gouraud blend over {samples} px", lightErr, LightLevels);
        Check(lightErr <= LightLevels, "light", $"red along a row of a triangle is {lightErr:F1} levels from the blend of its corners' light ({samples} px): the light is not per vertex");
        lit.QueueFree();

        // Mips: a 2 x 2 checker that carries a generated mip chain, minified (about 1.7 texels a pixel). Nearest without mips draws only black and white;
        // a sampler that reads the mips or filters draws grey. The share of the central 400 x 300 px with luma between 60 and 190.
        var image = Image.CreateEmpty(2, 2, true, Image.Format.Rgb8);
        image.SetPixel(0, 0, Colors.White); image.SetPixel(1, 1, Colors.White); image.SetPixel(1, 0, Colors.Black); image.SetPixel(0, 1, Colors.Black);
        image.GenerateMipmaps();
        var sheet = new MeshInstance3D
        {
            Mesh = TriangleMesh(new[] { new Vector3(-3, 2, 0), new Vector3(3, 2, 0), new Vector3(3, -2, 0), new Vector3(-3, 2, 0), new Vector3(3, -2, 0), new Vector3(-3, -2, 0) },
                Enumerable.Repeat(Vector3.Back, 6).ToArray(),
                new[] { new Vector2(0, 0), new Vector2(2400, 0), new Vector2(2400, 1600), new Vector2(0, 0), new Vector2(2400, 1600), new Vector2(0, 1600) }),
            MaterialOverride = Look.Ps1(ImageTexture.CreateFromImage(image), Colors.White, emissive: true),
        };
        probes.AddChild(sheet);
        await Frames(3);
        var sheetFrame = await Capture("mips");
        int grey = 0, all = 0;
        for (int y = Height / 2 - 150; y < Height / 2 + 150; y++)
            for (int x = Width / 2 - 200; x < Width / 2 + 200; x++) { if (sheetFrame.Luma(x, y) is > 60 and < 190) grey++; all++; }
        double share = 100.0 * grey / all;
        // Bound 6.5 percent = sqrt(0.5 x 84.73): shipped 0 (counted as half a percent, lodur:ruling:deterministic-bound-zero-reading), linear filter 84.73, nearest with mipmaps 100, separation 169.
        Report("mips: percent of a minified checker that is neither black nor white", share, MipPercent);
        Check(share <= MipPercent, "mips", $"{share:F1}% of a minified checker is grey: the sampler reads mipmaps or filters");

        probes.QueueFree();
        _camera.Transform = home;
        Look.Set("ps1_snap_res", res);
        Look.Set("ps1_glow_energy", Look.GlowLightEnergy * _main.Chamber.Glow);
        _main.Bodies.Visible = true;
        _main.Chamber.Visible = true;
    }

    private static ArrayMesh TriangleMesh(Vector3[] vertices, Vector3[] normals, Vector2[] uv)
    {
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = vertices;
        arrays[(int)Mesh.ArrayType.Normal] = normals;
        arrays[(int)Mesh.ArrayType.TexUV] = uv;
        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    /// <summary>ps1.js's 4x4 ordered dither matrix, indexed [native pixel column mod 4][native pixel row mod 4] as ps1_post.gdshader indexes its mat4.</summary>
    private static readonly int[][] Bayer = { new[] { -4, 0, -3, 1 }, new[] { 2, -2, 3, -1 }, new[] { -3, 1, -4, 0 }, new[] { 3, -1, 2, -2 } };

    /// <summary>
    /// The chamber's light lights the figure: at tick 1 of seed 1 the chamber at full glow (box intensity 6) and dark (0), the bodies in the same
    /// pose, the chamber's own volume hidden so only the light differs; the mean luma of the 300 px square about the held hand is higher
    /// lit. Bound 1.51 levels = sqrt(1 x 2.28); a chamber whose light is not written reads 0.
    /// </summary>
    private async Task CheckGlow()
    {
        var means = new double[2];
        var poses = new List<Transform3D?[]>();
        for (int run = 0; run < 2; run++)
        {
            _main.SetPhysicsProcess(true);
            _main.SetIntensity(run == 0 ? 6 : 0);
            _main.Reset(1);
            await UntilTick(1);
            _main.SetPhysicsProcess(false);
            await Frames(3);
            _main.Chamber.Volume.Visible = false;
            var frame = await Capture(run == 0 ? "glow-full" : "glow-off");
            _main.Chamber.Volume.Visible = true;
            var hold = _camera.UnprojectPosition(new Vector3(BodyPainBox.HoldPoint.X, BodyPainBox.HoldPoint.Y, BodyPainBox.HoldPoint.Z));
            double sum = 0; int n = 0;
            for (int y = (int)hold.Y - 150; y < (int)hold.Y + 150; y++)
                for (int x = (int)hold.X - 150; x < (int)hold.X + 150; x++)
                {
                    if (x < 0 || y < 0 || x >= Width || y >= Height) continue;
                    sum += frame.Luma(x, y); n++;
                }
            means[run] = sum / n;
            poses.Add(Session.View.StableId.ToArray().Select(id => _main.Bodies.PoseOf(id)).ToArray());
        }
        bool samePose = poses[0].Zip(poses[1]).All(p => p.First is { } a && p.Second is { } b && a.Origin.DistanceTo(b.Origin) < 1e-4f);
        double lift = means[0] - means[1];
        // Bound 1.51 levels = sqrt(1 x 2.28): shipped 2.28, light not written 0 (counted as 1 level, lodur:ruling:deterministic-bound-zero-reading), separation 2.28.
        Report("glow: luma lift near the hand", lift, GlowLevels);
        Check(samePose, "glow", "the bodies are not in the same pose at tick 1 with the box lit and dark; the probe proves nothing");
        Check(lift >= GlowLevels, "glow", $"the figure is {lift:F2} levels brighter with the chamber at full glow than dark, under {GlowLevels}");
    }

    private readonly record struct Frame(int Width, int Height, byte[] Data)
    {
        public uint Rgb(int x, int y) { int i = 4 * (y * Width + x); return (uint)(Data[i] << 16 | Data[i + 1] << 8 | Data[i + 2]); }
        public double Luma(int x, int y) { int i = 4 * (y * Width + x); return 0.299 * Data[i] + 0.587 * Data[i + 1] + 0.114 * Data[i + 2]; }
    }

    private async Task<Frame> Capture(string name)
    {
        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        var image = GetViewport().GetTexture().GetImage();
        image.Convert(Image.Format.Rgba8);
        if (_frames is not null) image.SavePng($"{_frames}/{name}.png");
        return new Frame(image.GetWidth(), image.GetHeight(), image.GetData());
    }

    /// <summary>The widths in pixels of the white and black runs along row <paramref name="y"/> inside the lit triangle, edges included.</summary>
    private static List<int> Runs(Frame f, int y)
    {
        var runs = new List<int>();
        int start = 0; bool? last = null;
        for (int x = 0; x < f.Width; x++)
        {
            if (f.Luma(x, y) is var l && l is > 60 and < 190) { last = null; continue; } // a dithered or blended pixel: not a clean texel
            bool white = f.Luma(x, y) > 128;
            if (last is null) { start = x; last = white; }
            else if (last != white) { runs.Add(x - start); start = x; last = white; }
        }
        return runs;
    }

    /// <summary>The virtual snap-probe cell a pixel belongs to on a grid of <paramref name="s"/>-pixel cells anchored at the centre of an axis of <paramref name="length"/> pixels (not a framebuffer block).</summary>
    private static int CellOf(int pixel, int length, int s) => (int)Math.Floor((pixel - length / 2.0) / s);

    private static List<Vector2> Hull(List<Vector2> points)
    {
        var p = points.OrderBy(a => a.X).ThenBy(a => a.Y).ToList();
        var h = new List<Vector2>();
        foreach (var pass in new[] { p, Enumerable.Reverse(p).ToList() })
        {
            int floor = h.Count;
            foreach (var q in pass)
            {
                while (h.Count >= floor + 2 && Cross(h[^2], h[^1], q) <= 0) h.RemoveAt(h.Count - 1);
                h.Add(q);
            }
            h.RemoveAt(h.Count - 1);
        }
        return h;
    }

    private static float Cross(Vector2 o, Vector2 a, Vector2 b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

    private static bool Inside(List<Vector2> hull, Vector2 q)
    {
        for (int i = 0; i < hull.Count; i++) if (Cross(hull[i], hull[(i + 1) % hull.Count], q) < 0) return false;
        return true;
    }

    private async Task Frames(int n)
    {
        for (int i = 0; i < n; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }

    private async Task UntilTick(long tick)
    {
        while (Session.TickIndex < tick && !Session.Finished) await ToSignal(GetTree(), SceneTree.SignalName.PhysicsFrame);
        if (Session.TickIndex != tick) Fail("tick", $"the run stopped at tick {Session.TickIndex}, not {tick}");
        await Frames(1);
    }

    private void Report(string name, double reading, double bound) => GD.Print($"RENDER {name}: {reading:0.##} (bound {bound:0.##})");

    private void Check(bool ok, string name, string failure)
    {
        if (!ok) Fail(name, failure);
    }

    private void Fail(string name, string failure) => _failures.Add($"{name}: {failure}");

    private void Finish()
    {
        if (_done) return;
        _done = true;
        foreach (var f in _failures) GD.PrintErr("RENDER FAIL " + f);
        GD.Print(_failures.Count == 0 ? "RENDER PASS" : $"RENDER FAILED ({_failures.Count})");
        GetTree().Quit(_failures.Count == 0 ? 0 : 1);
    }
}
