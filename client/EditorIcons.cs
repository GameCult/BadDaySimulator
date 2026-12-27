using GameCult.Thing.Contract;

namespace BadDay.Client;

/// <summary>
/// Pre-expanded filled <see cref="PathOp"/> vector icons for Thing 2.1 <c>hb-gpu</c> (<c>stroke: null</c> only).
/// Every distinct <see cref="PathOp"/> shape owns a unique <c>CacheKey</c> in <c>1001..1026</c> per <c>gpu_frame.rs</c>.
/// </summary>
internal static class EditorIcons
{
    public const double Size = 14.0;

    public const long KeyPlay = 1001;
    public const long KeyPause = 1002;
    public const long KeyStep = 1003;
    public const long KeyReset = 1004;
    public const long KeySelect = 1005;
    public const long KeyGrab = 1006;
    public const long KeyPoke = 1007;
    public const long KeyKnife = 1008;
    public const long KeyWeld = 1009;
    public const long KeyFella = 1010;
    public const long KeyProp = 1011;
    public const long KeySphere = 1012;
    public const long KeyPlank = 1013;
    public const long KeyPillar = 1014;
    public const long KeyPlatform = 1015;
    public const long KeyPainBox = 1016;
    public const long KeyEmitter = 1017;
    public const long KeyJoint = 1018;
    public const long KeyDup = 1019;
    public const long KeyDel = 1020;
    public const long KeyFocus = 1021;
    public const long KeyChevron = 1022;
    public const long KeyRope = 1023;
    public const long KeyPainkiller = 1024;
    public const long KeyHorny = 1025;
    public const long KeyPin = 1026;
    public const long KeyClotting = 1027;

    public static readonly PathOp[] Play =
    {
        new PathMoveTo(3.0, 2.0),
        new PathLineTo(12.0, 7.0),
        new PathLineTo(3.0, 12.0),
        new PathOpClose(),
    };

    public static readonly PathOp[] Pause =
    {
        new PathRoundedRect(2.5, 2.0, 3.5, 10.0, CornerRadii.Uniform(0.8), null),
        new PathRoundedRect(8.0, 2.0, 3.5, 10.0, CornerRadii.Uniform(0.8), null),
    };

    public static readonly PathOp[] Step =
    {
        new PathMoveTo(2.0, 2.5),
        new PathLineTo(9.0, 7.0),
        new PathLineTo(2.0, 11.5),
        new PathOpClose(),
        new PathRoundedRect(10.0, 2.5, 2.4, 9.0, CornerRadii.Uniform(0.6), null),
    };

    public static readonly PathOp[] Reset =
    {
        new PathArc(7.0, 7.2, 4.6, 0.45, 5.25, 1.7),
        new PathMoveTo(2.2, 2.2),
        new PathLineTo(6.4, 2.4),
        new PathLineTo(3.2, 5.8),
        new PathOpClose(),
    };

    public static readonly PathOp[] Select =
    {
        new PathMoveTo(2.5, 1.5),
        new PathLineTo(11.2, 7.4),
        new PathLineTo(7.1, 8.1),
        new PathLineTo(9.1, 12.1),
        new PathLineTo(7.4, 12.9),
        new PathLineTo(5.4, 8.9),
        new PathLineTo(2.5, 11.0),
        new PathOpClose(),
    };

    public static readonly PathOp[] Grab =
    {
        new PathRoundedRect(3.6, 5.8, 6.8, 6.2, CornerRadii.Uniform(2.0), null),
        new PathRoundedRect(3.6, 2.2, 1.5, 4.2, CornerRadii.Uniform(0.7), null),
        new PathRoundedRect(6.2, 1.6, 1.6, 4.8, CornerRadii.Uniform(0.7), null),
        new PathRoundedRect(8.9, 2.2, 1.5, 4.2, CornerRadii.Uniform(0.7), null),
        new PathLine(2.2, 7.2, 1.5, 4.2, 9.0, 1.5, new StrokeCapSquare()),
    };

    public static readonly PathOp[] Poke =
    {
        new PathLine(1.5, 7.0, 1.8, 8.2, 7.0, 1.8, new StrokeCapButt()),
        new PathMoveTo(6.8, 3.6),
        new PathLineTo(11.4, 7.0),
        new PathLineTo(6.8, 10.4),
        new PathOpClose(),
        new PathArc(9.6, 7.0, 3.2, -0.95, 0.95, 1.3),
    };

    public static readonly PathOp[] Knife =
    {
        new PathMoveTo(1.8, 11.8),
        new PathLineTo(4.4, 9.2),
        new PathLineTo(5.4, 10.2),
        new PathLineTo(2.8, 12.6),
        new PathOpClose(),
        new PathMoveTo(4.8, 8.6),
        new PathLineTo(12.2, 1.4),
        new PathQuadTo(12.6, 4.2, 10.2, 6.6),
        new PathLineTo(6.4, 10.2),
        new PathOpClose(),
    };

    public static readonly PathOp[] Weld =
    {
        new PathArc(4.8, 9.2, 2.7, 0.75, 5.4, 1.5),
        new PathArc(9.2, 4.8, 2.7, -2.35, 2.35, 1.5),
        new PathLine(5.0, 9.0, 1.6, 9.0, 5.0, 1.6, new StrokeCapSquare()),
    };

    public static readonly PathOp[] Fella =
    {
        new PathCircle(7.0, 3.0, 2.1, null),
        new PathRoundedRect(4.5, 5.6, 5.0, 4.4, CornerRadii.Uniform(1.2), null),
        new PathLine(2.2, 6.7, 1.5, 11.8, 6.7, 1.5, new StrokeCapSquare()),
        new PathLine(5.6, 9.8, 1.6, 5.0, 13.0, 1.6, new StrokeCapButt()),
        new PathLine(8.4, 9.8, 1.6, 9.0, 13.0, 1.6, new StrokeCapButt()),
    };

    public static readonly PathOp[] Prop =
    {
        new PathRoundedRect(2.0, 2.0, 10.0, 10.0, CornerRadii.Uniform(1.4), 1.6),
        new PathLine(2.8, 2.8, 1.3, 11.2, 11.2, 1.3, new StrokeCapButt()),
    };

    public static readonly PathOp[] Sphere =
    {
        new PathCircle(7.0, 7.0, 5.2, 1.6),
        new PathArc(6.3, 6.3, 2.6, 3.2, 4.7, 1.3),
    };

    public static readonly PathOp[] Plank =
    {
        new PathRoundedRect(1.0, 5.0, 12.0, 4.0, CornerRadii.Uniform(0.9), null),
    };

    public static readonly PathOp[] Pillar =
    {
        new PathRect(3.8, 1.5, 6.4, 1.8, null),
        new PathRect(5.0, 3.3, 4.0, 7.4, null),
        new PathRect(3.4, 10.7, 7.2, 1.8, null),
    };

    public static readonly PathOp[] Platform =
    {
        new PathRoundedRect(1.0, 2.8, 12.0, 3.2, CornerRadii.Uniform(0.8), null),
        new PathRect(2.5, 6.0, 2.0, 5.6, null),
        new PathRect(9.5, 6.0, 2.0, 5.6, null),
    };

    public static readonly PathOp[] PainBox =
    {
        new PathRoundedRect(1.6, 1.6, 10.8, 10.8, CornerRadii.Uniform(1.4), 1.5),
        new PathMoveTo(7.8, 3.3),
        new PathLineTo(4.7, 7.4),
        new PathLineTo(7.0, 7.4),
        new PathLineTo(6.2, 10.7),
        new PathLineTo(9.3, 6.6),
        new PathLineTo(7.0, 6.6),
        new PathOpClose(),
    };

    public static readonly PathOp[] Emitter =
    {
        new PathCircle(4.0, 7.0, 2.0, null),
        new PathArc(4.0, 7.0, 4.6, -0.9, 0.9, 1.4),
        new PathArc(4.0, 7.0, 7.6, -0.9, 0.9, 1.4),
    };

    public static readonly PathOp[] Joint =
    {
        new PathCircle(3.6, 10.4, 2.1, 1.4),
        new PathCircle(10.4, 3.6, 2.1, 1.4),
        new PathLine(4.9, 9.1, 1.5, 9.1, 4.9, 1.5, new StrokeCapButt()),
    };

    public static readonly PathOp[] Dup =
    {
        new PathRoundedRect(4.5, 1.5, 8.0, 8.0, CornerRadii.Uniform(1.2), 1.4),
        new PathRoundedRect(1.5, 4.5, 8.0, 8.0, CornerRadii.Uniform(1.2), 1.4),
    };

    public static readonly PathOp[] Del =
    {
        new PathLine(2.8, 2.8, 1.8, 11.2, 11.2, 1.8, new StrokeCapSquare()),
        new PathLine(11.2, 2.8, 1.8, 2.8, 11.2, 1.8, new StrokeCapSquare()),
    };

    public static readonly PathOp[] Focus =
    {
        new PathCircle(7.0, 7.0, 4.1, 1.4),
        new PathCircle(7.0, 7.0, 1.3, null),
        new PathLine(7.0, 1.0, 1.4, 7.0, 3.2, 1.4, new StrokeCapButt()),
        new PathLine(7.0, 10.8, 1.4, 7.0, 13.0, 1.4, new StrokeCapButt()),
        new PathLine(1.0, 7.0, 1.4, 3.2, 7.0, 1.4, new StrokeCapButt()),
        new PathLine(10.8, 7.0, 1.4, 13.0, 7.0, 1.4, new StrokeCapButt()),
    };

    public static readonly PathOp[] Chevron =
    {
        new PathLine(3.0, 5.0, 1.6, 7.0, 9.0, 1.6, new StrokeCapSquare()),
        new PathLine(7.0, 9.0, 1.6, 11.0, 5.0, 1.6, new StrokeCapSquare()),
    };

    public static readonly PathOp[] Rope =
    {
        new PathCircle(3.0, 11.0, 1.7, null),
        new PathCircle(11.0, 3.0, 1.7, null),
        new PathLine(3.8, 10.2, 1.6, 6.2, 7.8, 1.6, new StrokeCapButt()),
        new PathArc(7.0, 7.0, 2.0, -2.4, 0.8, 1.6),
        new PathLine(7.8, 6.2, 1.6, 10.2, 3.8, 1.6, new StrokeCapButt()),
    };

    public static readonly PathOp[] Painkiller =
    {
        new PathLine(10.0, 1.8, 1.4, 12.2, 4.0, 1.4, new StrokeCapSquare()),
        new PathLine(9.5, 4.5, 1.2, 11.1, 2.9, 1.2, new StrokeCapButt()),
        new PathLine(7.4, 3.4, 1.4, 10.6, 6.6, 1.4, new StrokeCapButt()),
        new PathMoveTo(4.6, 7.6),
        new PathLineTo(8.0, 4.2),
        new PathLineTo(9.8, 6.0),
        new PathLineTo(6.4, 9.4),
        new PathOpClose(),
        new PathLine(5.5, 8.5, 1.1, 2.0, 12.0, 1.1, new StrokeCapButt()),
    };

    public static readonly PathOp[] Horny =
    {
        new PathCircle(4.8, 4.8, 2.6, null),
        new PathCircle(9.2, 4.8, 2.6, null),
        new PathMoveTo(2.4, 5.9),
        new PathLineTo(7.0, 12.2),
        new PathLineTo(11.6, 5.9),
        new PathOpClose(),
    };

    public static readonly PathOp[] Clotting =
    {
        new PathLine(10.0, 1.8, 1.4, 12.2, 4.0, 1.4, new StrokeCapSquare()),
        new PathLine(9.5, 4.5, 1.2, 11.1, 2.9, 1.2, new StrokeCapButt()),
        new PathLine(7.4, 3.4, 1.4, 10.6, 6.6, 1.4, new StrokeCapButt()),
        new PathMoveTo(4.8, 7.4),
        new PathLineTo(8.0, 4.2),
        new PathLineTo(9.8, 6.0),
        new PathLineTo(6.6, 9.2),
        new PathOpClose(),
        new PathLine(5.7, 8.3, 1.1, 2.8, 11.2, 1.1, new StrokeCapButt()),
        new PathCircle(2.2, 12.0, 1.5, null),
    };

    public static readonly PathOp[] Pin =
    {
        new PathRoundedRect(4.0, 1.8, 6.0, 2.0, CornerRadii.Uniform(0.7), null),
        new PathMoveTo(5.2, 3.6),
        new PathLineTo(8.8, 3.6),
        new PathLineTo(8.2, 6.6),
        new PathLineTo(10.2, 8.2),
        new PathLineTo(3.8, 8.2),
        new PathLineTo(5.8, 6.6),
        new PathOpClose(),
        new PathMoveTo(6.3, 8.2),
        new PathLineTo(7.7, 8.2),
        new PathLineTo(7.0, 12.6),
        new PathOpClose(),
    };
}
