using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// A wall, straight or along an arc, as it really stands in the model, measured from its faces, not from what was asked.
/// The axis is the reference plane of the wall; places are told by the distance along it, as if an arc were straightened.
/// Where walls are joined, Revit trims them to each other's middle, so a joined end is taken where the two axes meet:
/// that is the corner drawn on the plan. The axis of a leaning wall is where its reference plane passes the level.
/// </summary>
sealed class WallShape
{
    public static readonly Dictionary<string, WallLocationLine> Planes = new()
    {
        ["outside"] = WallLocationLine.FinishFaceExterior, ["core_outside"] = WallLocationLine.CoreExterior, ["core_center"] = WallLocationLine.CoreCenterline,
        ["center"] = WallLocationLine.WallCenterline, ["core_inside"] = WallLocationLine.CoreInterior, ["inside"] = WallLocationLine.FinishFaceInterior,
    };

    readonly Axis axis;
    /// <summary>For walls one above another: up to which height each goes, and how deep its street face lies behind that of the one that leads, feet.</summary>
    readonly List<(double High, double Deep)> parts = [];
    /// <summary>Where the wall begins on its axis, feet.</summary>
    readonly double start;
    readonly List<(double Left, double Height)> corners;
    public readonly string Line;
    public readonly double LengthMm, ThicknessMm, BottomMm, TopMm;
    /// <summary>How far it leans from upright: a plus takes the top to the left of the way from the start to the end.</summary>
    public readonly double LeanDeg;
    /// <summary>What is drawn for a wall that is not a plain rectangle: its outline and the holes in it, feet along the wall from its start and absolute heights.</summary>
    public readonly Figure? Outline;
    public readonly IReadOnlyList<Figure> Cuts = [];
    /// <summary>Why the outline of such a wall cannot be told, in words.</summary>
    public readonly string? Odd;

    public WallShape(Wall wall) : this(new Stack(wall, [wall], wall, 0)) { }

    /// <summary>Walls one above another as one. Places along them are told by the one that leads.</summary>
    public WallShape(Stack stack)
    {
        var wall = stack.Lead;
        axis = new Axis(wall);
        Line = PlaneOf(wall);
        var sketch = wall.Document.GetElement(wall.SketchId) as Sketch;
        var drawn = Drawn(sketch);
        (start, double end) = (Edge(wall, 0, drawn), Edge(wall, 1, drawn));
        LengthMm = (end - start).Mm();
        ThicknessMm = (axis.Thickness * axis.Upright).Mm();
        LeanDeg = Wire.Tidy(Math.Atan(axis.Rise) * 180 / Math.PI) * (Outside == "left" ? 1 : -1);
        var all = stack.Walls.Select(w => w.Id == wall.Id ? axis : new Axis(w)).ToList();
        Outer = all.SelectMany(p => p.Outer).ToList();
        corners = Lines(Outer).SelectMany(c => new[] { c.GetEndPoint(0), c.GetEndPoint(1) }).Select(Along).ToList();
        if (corners.Count == 0) throw No(wall, "is entirely cut away by others: its faces are not visible");
        // A slab may cut off a part of one face only, and the top may be an arch.
        (_, _, BottomMm, TopMm) = Around(Lines(all.SelectMany(p => p.Outer.Concat(p.Inner))).ToList());
        if (all.Count > 1)
        {
            parts = all.Select(p => Lines(p.Outer).ToList()).Select(l => (l.Max(c => Furthest(c, p => p.Z)), DeepMm(l[0].GetEndPoint(0)).Ft())).ToList();
            return;
        }
        if (Attached(wall)) Odd = "the top or bottom is attached to another element, which gives its shape";
        if (sketch is null) return;
        if (axis.Rise != 0) { Odd = "the wall is slanted, its profile is drawn in a slanted plane"; return; }
        try
        {
            var figures = Figure.Drawn(drawn, Flat(sketch, axis.Point(start), axis.Way(0)).Inverse);
            var around = figures.MaxBy(f => f.Right - f.Left)!;
            if (figures.Any(f => f != around && !around.Holds(f))) throw new Refusal("not_supported", "the wall consists of several separate pieces");
            // At a corner a wall is drawn up to the end of its own line, short of the place where the two walls meet or past it.
            Outline = around.Between(0, LengthMm.Ft());
            Cuts = figures.Where(f => f != around).ToList();
            (BottomMm, TopMm) = (Outline.Low.Mm(), Outline.High.Mm());
        }
        catch (Refusal r) { Odd = r.Message; }
    }

    public static List<Curve> Drawn(Sketch? sketch)
    {
        if (sketch is null) return [];
        using var lines = sketch.Profile;
        return lines.Cast<CurveArray>().SelectMany(l => l.Cast<Curve>()).ToList();
    }

    /// <summary>Where the wall begins or ends on its axis. A person may have drawn it shorter than the line it stands on.</summary>
    double Edge(Wall wall, int which, List<Curve> drawn)
    {
        double sign = which == 0 ? -1 : 1, line = axis.At(((LocationCurve)wall.Location).Curve.GetEndPoint(which)), edge = drawn.Count == 0 ? line : sign * drawn.Max(c => Furthest(c, p => sign * axis.At(p)));
        return Math.Abs(edge - line).Mm() <= Sheet.LengthTolerance ? End(wall, which) : edge;
    }

    static bool Attached(Wall wall) => new[] { BuiltInParameter.WALL_TOP_IS_ATTACHED, BuiltInParameter.WALL_BOTTOM_IS_ATTACHED }.Any(p => wall.get_Parameter(p)?.AsInteger() == 1);

    /// <summary>From figures to the plane that a wall is drawn on: X goes along the wall from its start, Y up from the zero height.</summary>
    public static Transform Flat(Sketch sketch, XYZ from, XYZ along)
    {
        using var plane = sketch.SketchPlane.GetPlane();
        var (on, across) = (new XYZ(from.X, from.Y, 0), along.CrossProduct(XYZ.BasisZ));
        return Upright(on + across * (plane.Origin - on).DotProduct(across), along);
    }

    /// <summary>The same for any upright plane, from the point under the zero of the figures.</summary>
    public static Transform Upright(XYZ origin, XYZ along)
    {
        var flat = Transform.Identity;
        (flat.Origin, flat.BasisX, flat.BasisY, flat.BasisZ) = (origin, along, XYZ.BasisZ, along.CrossProduct(XYZ.BasisZ));
        return flat;
    }

    /// <summary>The same for a plane inside a straight wall, so deep from its street face.</summary>
    public Transform Side(double deepMm) => Upright(Within(0, deepMm.Ft()), axis.Way(0));

    /// <summary>The lowest and the highest point of the wall at a place along it, mm.</summary>
    public (double Bottom, double Top) At(double leftMm) => Outline?.Heights(leftMm.Ft()) is { Count: > 1 } there ? (there[0].Mm(), there[^1].Mm()) : (BottomMm, TopMm);

    public static string PlaneOf(Element wall) => Planes.First(p => (int)p.Value == wall.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM).AsInteger()).Key;

    /// <summary>The faces on the street side: flat ones, or parts of one cylinder.</summary>
    public readonly IReadOnlyList<Face> Outer;
    static IEnumerable<Curve> Lines(IEnumerable<Face> faces) => faces.SelectMany(f => f.GetEdgesAsCurveLoops()).SelectMany(l => l);

    /// <summary>The rectangle around lines on a face of the wall: distances from the start and absolute heights, mm.</summary>
    public (double Left, double Right, double Bottom, double Top) Around(IReadOnlyCollection<Curve> lines)
    {
        double Most(Func<XYZ, double> of) => lines.Max(c => Furthest(c, of));
        return ((-Most(p => -axis.At(p)) - start).Mm(), (Most(axis.At) - start).Mm(), (-Most(p => -p.Z)).Mm(), Most(p => p.Z).Mm());
    }

    /// <summary>The most of something along a line. An arch has its highest point between its ends.</summary>
    public static double Furthest(Curve curve, Func<XYZ, double> of)
    {
        double from = curve.GetEndParameter(0), to = curve.GetEndParameter(1), step = (to - from) / 32;
        double At(double t) => of(curve.Evaluate(Math.Clamp(t, from, to), false));
        if (curve is Autodesk.Revit.DB.Line) return Math.Max(At(from), At(to));
        var best = Enumerable.Range(0, 33).Select(i => from + i * step).MaxBy(At);
        for (int i = 0; i < 30; i++, step /= 2) best = new[] { best, best - step, best + step }.MaxBy(At);
        return At(best);
    }

    /// <summary>Both faces of a straight wall seen from above, each from one end to the other: first that on the street side.</summary>
    public (XYZ From, XYZ To)[] Sides()
    {
        if (axis.Radius != 0 || axis.Rise != 0) throw new Refusal("not_supported", $"Wall {(axis.Rise == 0 ? "on an arc" : "slanted")}: straight vertical walls are needed here");
        return new[] { (Faces: axis.Outer, Off: axis.Depth), (Faces: axis.Inner, Off: axis.Depth - axis.Thickness) }.Select(side =>
        {
            var along = Lines(side.Faces).SelectMany(c => new[] { axis.At(c.GetEndPoint(0)), axis.At(c.GetEndPoint(1)) }).ToList();
            return (axis.Point(along.Min()) + axis.Out(0) * side.Off, axis.Point(along.Max()) + axis.Out(0) * side.Off);
        }).ToArray();
    }

    public string Outside => XYZ.BasisZ.CrossProduct(axis.Way(0)).DotProduct(axis.Out(0)) > 0 ? "left" : "right";
    public (double X, double Y) Start => Seen(0);
    public (double X, double Y) Finish => Seen(LengthMm);
    (double X, double Y) Seen(double leftMm) => axis.Point(start + leftMm.Ft()) is var p ? (p.X.Mm(), p.Y.Mm()) : default;
    public double RadiusMm => axis.Radius.Mm();
    /// <summary>How far the middle of the wall is from the straight line between its ends, to the left of the way from the start to the end. 0 for a straight one.</summary>
    public double BulgeMm => axis.Radius == 0 ? 0 : (axis.Radius * (1 - Math.Cos(LengthMm.Ft() / axis.Radius / 2))).Mm() * axis.Bends;

    /// <summary>A point on the street face: distance from the start and absolute height.</summary>
    public XYZ OnFace(double leftMm, double heightMm) => Within(leftMm, parts.Count == 0 ? 0 : parts.Where(p => p.High >= heightMm.Ft()).Append(parts[^1]).First().Deep) + XYZ.BasisZ * heightMm.Ft() + axis.Out(0) * axis.Rise * (heightMm.Ft() - axis.Level);
    /// <summary>A point on the zero height: distance from the start and how deep from the street face.</summary>
    public XYZ Aside(double leftMm, double deepMm) => Within(leftMm, deepMm.Ft());
    /// <summary>The same in feet.</summary>
    XYZ Within(double leftMm, double deep) => start + leftMm.Ft() is var at ? axis.Point(at) + axis.Out(at) * (axis.Depth - deep) : XYZ.Zero;
    /// <summary>The way an insert has to be moved. Revit keeps its place on the middle of the wall, moves that and takes the nearest one.</summary>
    public XYZ Step(double fromMm, double toMm) => Within(toMm, axis.Thickness / 2) - Within(fromMm, axis.Thickness / 2);

    public (double Left, double Height) Along(XYZ p) => ((axis.At(p) - start).Mm(), p.Z.Mm());
    /// <summary>How deep in the wall a point is, from its street face; a minus is out in the street.</summary>
    public double DeepMm(XYZ p) => axis.At(p) is var at ? ((axis.Depth + axis.Rise * (p.Z - axis.Level) - (p - axis.Point(at)).DotProduct(axis.Out(at))) * axis.Upright).Mm() : 0;

    /// <summary>
    /// A family cuts a wall straight through, so in a curved one the edges of its hole stand apart otherwise on every
    /// depth. Such a hole is as wide as it is by itself, and its middle is where it crosses the axis.
    /// </summary>
    /// <param name="heightMm">Where its edges were measured: walls one above another have their faces at different depths.</param>
    public Hole Flat(Hole onFace, double heightMm, XYZ through)
    {
        if (axis.Radius == 0) return onFace;
        var (at, width) = axis.Pierced(OnFace(onFace.Left, heightMm), OnFace(onFace.Right, heightMm), through);
        return onFace with { Left = Wire.Tidy((at - start).Mm() - width.Mm() / 2), Width = width.Mm() };
    }

    /// <summary>True when the street face really has corners at all four corners of the rectangle.</summary>
    public bool IsCut(double left, double bottom, double width, double height) =>
        new[] { (left, bottom), (left + width, bottom), (left, bottom + height), (left + width, bottom + height) }
            .All(c => corners.Any(q => Math.Abs(q.Left - c.Item1) <= Sheet.LengthTolerance + Spread(width) && Math.Abs(q.Height - c.Item2) <= Sheet.LengthTolerance));

    /// <summary>One straight cut through arcs one above another comes out a little aside on each of them, up to so many millimetres.</summary>
    public double Spread(double widthMm) => axis.Radius == 0 || parts.Count == 0 ? 0 : widthMm * (parts.Max(p => p.Deep) - parts.Min(p => p.Deep)) / axis.Radius;

    /// <summary>Depth of the named plane from the street face, mm.</summary>
    public static double DepthMm(WallType type, string line)
    {
        var s = type.GetCompoundStructure() ?? throw new Refusal("not_supported", type.Kind == WallKind.Curtain ? $"'{type.Name}' is a curtain wall type, the curtain_wall.create command builds it"
            : $"The type '{type.Name}' has no layers. A wall of such a type is built as an ordinary one and its type is changed with the element.retype command");
        int first = s.GetFirstCoreLayerIndex(), last = s.GetLastCoreLayerIndex();
        double before = Enumerable.Range(0, first).Sum(s.GetLayerWidth), core = Enumerable.Range(first, last - first + 1).Sum(s.GetLayerWidth), all = s.GetWidth();
        return 304.8 * line switch { "outside" => 0, "core_outside" => before, "core_center" => before + core / 2, "center" => all / 2, "core_inside" => before + core, _ => all };
    }

    double End(Wall wall, int which)
    {
        double free = axis.At(((LocationCurve)wall.Location).Curve.GetEndPoint(which));
        return ((LocationCurve)wall.Location).get_ElementsAtJoin(which).Cast<Element>().OfType<Wall>()
            .Where(w => w.Id != wall.Id && w.WallType.GetCompoundStructure() is not null)
            .Select(w => (At: Axis.Of(w) is { } other ? axis.Meet(other, free) : null, w.WallType.Width, Ends: EndsAt(w, wall))).Where(n => n.At is not null)
            // At a corner of three walls the one that also ends here decides, then the thicker one.
            .OrderByDescending(n => n.Ends).ThenByDescending(n => n.Width).Select(n => n.At).FirstOrDefault() ?? free;
    }

    /// <summary>Another wall comes to this end. What Revit tells of it is right only after a regeneration.</summary>
    public static bool Meets(Wall wall, int end) => ((LocationCurve)wall.Location).get_ElementsAtJoin(end).Cast<Element>().Any(e => e.Id != wall.Id);
    public static List<Wall> Met(Wall wall, int end) => ((LocationCurve)wall.Location).get_ElementsAtJoin(end).Cast<Element>().OfType<Wall>().Where(w => w.Id != wall.Id).ToList();

    public static bool EndsAt(Wall wall, Wall other) => Enumerable.Range(0, 2).Any(i => ((LocationCurve)wall.Location).get_ElementsAtJoin(i).Cast<Element>().Any(e => e.Id == other.Id));

    static Refusal No(Wall wall, string why) => new("not_supported", $"The wall of type '{wall.WallType.Name}' {why}. A place in a wall is measured only on walls made of layers of one thickness, straight or arc");

    /// <summary>The reference plane of a wall seen from above, found from its faces: a line or a circle, without ends. Places on it are feet from the middle of the wall.</summary>
    sealed class Axis
    {
        public readonly List<Face> Outer, Inner;
        /// <summary>From the street face to the axis, and to the other face, on the level.</summary>
        public readonly double Depth, Thickness;
        /// <summary>How far the faces go out to the street with every foot of height: 0 for an upright wall.</summary>
        public readonly double Rise;
        /// <summary>The height at which the axis is told, and the part of the distance on the level that is the distance across the wall.</summary>
        public readonly double Level, Upright = 1;
        /// <summary>0 for a line.</summary>
        public readonly double Radius;
        /// <summary>The place 0 of a line, the centre of a circle.</summary>
        readonly XYZ zero;
        /// <summary>At the place 0: along the wall and across it, to the street for a line and from the centre for a circle.</summary>
        readonly XYZ along, across;
        /// <summary>1 when the street is outside of the circle, -1 when it is inside.</summary>
        readonly int side = 1;

        public Axis(Wall wall)
        {
            if (wall.WallType.Kind == WallKind.Stacked) throw No(wall, "is stacked: made of several walls on top of each other. Name the one of them that is needed");
            if (wall.WallType.Kind == WallKind.Curtain) throw No(wall, "— a curtain wall");
            if ((wall.Location as LocationCurve)?.Curve is not { IsBound: true } line || line is not (Autodesk.Revit.DB.Line or Arc)) throw No(wall, "is neither straight nor an arc");
            using var middle = line.ComputeDerivatives(0.5, true);
            (along, zero) = (middle.BasisX.Normalize(), new(middle.Origin.X, middle.Origin.Y, 0));
            var (outer, inner) = (Faces(wall, ShellLayerType.Exterior, line), Faces(wall, ShellLayerType.Interior, line));
            (Outer, Inner) = (outer.Select(f => f.Face).ToList(), inner.Select(f => f.Face).ToList());
            Thickness = Math.Abs(outer[0].Off - inner[0].Off);
            Rise = outer[0].Rise;
            if (Math.Abs(Rise - inner[0].Rise) > 1e-6) throw No(wall, "gets narrower toward the top");
            (Level, Upright) = (Zero(wall), 1 / Math.Sqrt(1 + Rise * Rise));
            Depth = DepthMm(wall.WallType, PlaneOf(wall)).Ft() / Upright;
            if (line is Arc arc)
            {
                (var on, zero) = (zero, new(arc.Center.X, arc.Center.Y, 0));
                across = (on - zero).Normalize();
                side = outer[0].Off > inner[0].Off ? 1 : -1;
                Radius = outer[0].Off - Depth * side;
            }
            else
            {
                var left = XYZ.BasisZ.CrossProduct(along);
                across = outer[0].Off > inner[0].Off ? left : -left;
                Rise *= across.DotProduct(left);
                zero += left * (outer[0].Off - zero.DotProduct(left)) - across * Depth;
            }
        }

        static double Zero(Wall wall) => wall.Document.GetElement(wall.LevelId) is Level level ? level.ProjectElevation : 0;

        /// <summary>
        /// Faces of one side, all of them in one plane or on one cylinder, with the distance to the left of the line on the
        /// level, or from the centre, that tells one side from the other, and how fast it grows with the height.
        /// </summary>
        static List<(Face Face, double Off, double Rise)> Faces(Wall wall, ShellLayerType which, Curve line)
        {
            var (across, level) = (XYZ.BasisZ.CrossProduct(line is Arc ? XYZ.BasisX : ((Autodesk.Revit.DB.Line)line).Direction), Zero(wall));
            (Face Face, double Off, double Rise)? Seen(GeometryObject side)
            {
                if (side is CylindricalFace c && line is Arc && Math.Abs(c.Axis.Z) > 1 - 1e-9) return (c, c.get_Radius(0).GetLength(), 0);
                if (side is not PlanarFace p || line is Arc || Math.Abs(p.FaceNormal.Z) > 0.999) return null;
                double rise = -p.FaceNormal.Z / p.FaceNormal.DotProduct(across), off = p.Origin.DotProduct(across);
                return Math.Abs(rise) < 1e-9 ? (p, off, 0) : (p, off + rise * (level - p.Origin.Z), rise);
            }
            var faces = HostObjectUtils.GetSideFaces(wall, which).Select(r => Seen(wall.GetGeometryObjectFromReference(r))).OfType<(Face Face, double Off, double Rise)>().ToList();
            if (faces.Count == 0) throw No(wall, line is Arc ? "is on an arc and slanted, or has no face on this side" : "has no flat face on this side");
            if (faces.Any(f => Math.Abs(f.Off - faces[0].Off) > Sheet.LengthTolerance.Ft() || Math.Abs(f.Rise - faces[0].Rise) > 1e-6)) throw No(wall, "has a face that is not in one plane");
            return faces;
        }

        /// <summary>The same of a neighbour, or null when it has none: this does not stop this wall from being measured.</summary>
        public static Axis? Of(Wall wall)
        {
            try { return new Axis(wall); }
            catch (Refusal) { return null; }
        }

        /// <summary>The way from the centre to a place on the circle.</summary>
        XYZ Spoke(double at) => across * Math.Cos(at / Radius) + along * Math.Sin(at / Radius);
        /// <summary>The place nearest to the point.</summary>
        public double At(XYZ p) => p - zero is var v && Radius == 0 ? v.DotProduct(along) : Radius * Math.Atan2(v.DotProduct(along), v.DotProduct(across));
        /// <summary>Where it is, on the zero height.</summary>
        public XYZ Point(double at) => Radius == 0 ? zero + along * at : zero + Spoke(at) * Radius;
        /// <summary>To the street there.</summary>
        public XYZ Out(double at) => Radius == 0 ? across : Spoke(at) * side;
        /// <summary>Along the wall there, from its start to its end.</summary>
        public XYZ Way(double at) => Radius == 0 ? along : along * Math.Cos(at / Radius) - across * Math.Sin(at / Radius);
        /// <summary>1 when an arc is to the left of the straight line between its ends, -1 when it is to the right.</summary>
        public int Bends => Cross(along, across) > 0 ? 1 : -1;

        /// <summary>Where the two cross next to the place. Null when they go nearly the same way there or do not meet.</summary>
        public double? Meet(Axis other, double near)
        {
            var from = Point(near);
            return Radius == 0 && other.Radius == 0 && Math.Abs(Cross(along, other.along)) <= 0.01 ? null
                : Crossings(this, other).OrderBy(from.DistanceTo).Where(p => Math.Abs(Cross(Way(At(p)), other.Way(other.At(p)))) > 0.01).Select(p => (double?)At(p)).FirstOrDefault();
        }

        static XYZ[] Crossings(Axis a, Axis b)
        {
            if (a.Radius == 0 && b.Radius == 0) return [a.zero + a.along * (Cross(b.zero - a.zero, b.along) / Cross(a.along, b.along))];
            if (a.Radius == 0) return Crossings(b, a);
            var (on, way) = (b.zero, b.along);
            if (b.Radius != 0)
            {
                // Two circles cross on the line across the one between their centres.
                var apart = b.zero - a.zero;
                double far = apart.GetLength();
                if (far < 1e-9) return [];
                (on, way) = (a.zero + apart * ((a.Radius * a.Radius - b.Radius * b.Radius + far * far) / (2 * far * far)), XYZ.BasisZ.CrossProduct(apart / far));
            }
            var foot = on + way * (a.zero - on).DotProduct(way);
            double half = a.Radius * a.Radius - (foot - a.zero).DotProduct(foot - a.zero);
            return half < 0 ? [] : [foot + way * Math.Sqrt(half), foot - way * Math.Sqrt(half)];
        }

        /// <summary>For a straight cut through a circle, from its two edges on a face: the place where its middle crosses the axis, and how wide it is.</summary>
        public (double At, double Width) Pierced(XYZ a, XYZ b, XYZ through)
        {
            var aside = XYZ.BasisZ.CrossProduct(through);
            double x = (a - zero).DotProduct(aside), y = (b - zero).DotProduct(aside), middle = (x + y) / 2;
            return (At(zero + aside * middle + through * Math.Sqrt(Radius * Radius - middle * middle) * Math.Sign((a - zero).DotProduct(through))), Math.Abs(x - y));
        }

        static double Cross(XYZ a, XYZ b) => a.X * b.Y - a.Y * b.X;
    }
}
