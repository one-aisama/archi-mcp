using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.AdvanceSteel.Arrangement;
using Autodesk.AdvanceSteel.Connection;
using Autodesk.AdvanceSteel.Modeler;
using CA = Autodesk.AdvanceSteel.CADAccess;
using CB = Autodesk.AdvanceSteel.ConstructionHelper;
using CT = Autodesk.AdvanceSteel.ConstructionTypes;
using G = Autodesk.AdvanceSteel.Geometry;
using M = Autodesk.AdvanceSteel.Modelling;

namespace Archi.Revit.Engine;

/// <summary>
/// Cuts in steel beams and plates. For Revit a cut is no element but a part of what it is made in, so it gets no number of
/// the project and is called by the id that the steel library gives it.
/// </summary>
static class SteelCuts
{
    static readonly string[] Ends = ["middle", "start", "end"], Sides = ["", "top", "bottom"], Corners = ["round", "concave", "straight"]; // in the order of the library

    public static readonly Field[] Shapes =
    [
        new("plane", Kind.Group, "Cut by a plane. The beam end is brought to it: the excess is cut off, what is short grows; on a plate the edge is cut off, straight across its thickness")
        {
            Optional = true, Item = [Field.Numbers("at_mm", 3, "Point on the plane [x, y, z], mm"),
                Field.Numbers("toward_mm", 3, "Point on the side being removed, directly opposite at_mm: the plane is perpendicular to the direction from at_mm to it")],
        },
        new("contour", Kind.Group, "Cut by contour: an opening in a beam web, a slot or a hole in a plate")
        {
            Optional = true, Item = [PlaneFigure.Field("corners_mm", "Contour of the cut"),
                Field.Mm("depth_mm", "Beam only: cut this far to each side of the contour plane, for example one flange only. Not named: through", 0.1, 5000) with { Optional = true }],
        },
        new("cope", Kind.Group, "Flange cope at a beam end so that it fits against another beam")
        {
            Optional = true, Item = [new("end", Kind.Choice, "Beam end. For a column start is the bottom") { Options = Ends[1..] },
                new("side", Kind.Choice, "Flange: steel.member tells which of them is top") { Options = Sides[1..] },
                Field.Mm("length_mm", "Length of the cope along the beam from where it ends now", 1, 10000), Field.Mm("depth_mm", "Depth from the flange edge", 1, 5000),
                Field.Mm("radius_mm", "Radius of the inner corner", 0, 500) with { Optional = true, Otherwise = 0 }],
        },
        new("corner", Kind.Group, "Chamfered or rounded plate corner")
        {
            Optional = true, Item = [Field.Numbers("at_mm", 3, "Plate corner [x, y, z], mm"), Field.Mm("size_mm", "How much to cut off along each side, or the radius for an arc", 0.5, 5000),
                new("shape", Kind.Choice, "straight: chamfer, round: rounding, concave: an arc cut inward") { Options = ["straight", "round", "concave"] }],
        },
        new("holes", Kind.Group, "Round holes in rows, without bolts: through a plate, or on a beam through the flange or web that holds the centers") { Optional = true,
            Item = [.. SteelGrid.Fields("holes", "holes"), new("diameter_mm", Kind.Number, "Hole diameter, mm") { Min = 1, Max = 1000 }] },
    ];

    /// <summary>Values that <see cref="Tell"/> has read, to be made again by.</summary>
    public static Args Args(string shape, JsonObject values, string at) => Engine.Args.Of(Shapes.First(s => s.Name == shape).Item, values, at);

    /// <summary>Makes what is asked and gives it to the part.</summary>
    /// <param name="member">The section of a beam or a column: its holes and copes are counted by it.</param>
    public static CT.FeatureObject Make(CT.AtomicElement part, string shape, Args a, Args whole, SteelSection? member = null)
    {
        (CT.FeatureObject made, Action? then) = (shape, part) switch
        {
            ("plane", M.Beam b) => Shorten(b, a),
            ("plane", M.PlateBase p) => (Beyond(p, a), null),
            ("contour", M.Beam b) => Notch(b, a),
            ("contour", M.PlateBase p) => (Window(p, a), null),
            ("cope", M.Beam b) => Cope(b, member!, a),
            ("corner", M.Plate p) => (Corner(p, a), null),
            ("holes", M.Plate or M.Beam) => (Holes(part, a, member), null),
            ("holes", _) => throw new Refusal("not_supported", "Holes in rows cannot be made in such a part", whole.Where(shape)),
            _ => throw new Refusal("bad_args", shape == "cope" ? "A flange cope is only for a beam" : "A corner is cut only on a plate", whole.Where(shape)),
        };
        if (part.AddFeature(made) == 0) throw new Refusal("revit_refused", "The steel library did not accept this cut", whole.Where(shape));
        // Not before: a cut that belongs to nothing yet brings Revit down when it is moved or shaped.
        then?.Invoke();
        return made;
    }

    static (XYZ At, XYZ Way) Facing(Args a)
    {
        XYZ at = a.Point3("at_mm"), toward = a.Point3("toward_mm");
        return at.DistanceTo(toward).Mm() < 1 ? throw new Refusal("bad_args", "The two points coincide: they do not show how the plane goes", a.Where("toward_mm")) : (at, (toward - at).Normalize());
    }

    static M.PlateContourNotch Window(M.PlateBase p, Args a)
    {
        var f = PlaneFigure.Asked(a, "corners_mm");
        if (Math.Abs(f.Normal.DotProduct(Steel.Way(p.PlateNormal))) < 1 - 1e-6) throw new Refusal("bad_args", "The cut contour does not lie along the plate, and a cut goes straight through it", a.Where("corners_mm"));
        return Window(p, f);
    }
    static M.PlateContourNotch Window(M.PlateBase p, PlaneFigure f) => new(p, 0, Steel.Line(f), Steel.Way(f.Normal), Steel.Way(f.Plane.BasisX));

    /// <summary>
    /// All of the plate that lies beyond the plane, cut off by an outline. The library has a cut by a plane for plates too, but
    /// Revit draws what such a cut takes away instead of what it leaves.
    /// </summary>
    static M.PlateContourNotch Beyond(M.PlateBase p, Args a)
    {
        var (at, way) = Facing(a);
        var normal = Steel.Way(p.PlateNormal);
        if (Math.Abs(way.DotProduct(normal)) > 1e-4) throw new Refusal("not_supported", "The plane goes obliquely through the plate thickness, and an edge can only be cut straight", a.Where("toward_mm"));
        way = (way - normal * way.DotProduct(normal)).Normalize();
        var along = normal.CrossProduct(way);
        var all = Sharp(p).Select(c => c - at).Select(v => (Along: v.DotProduct(along), Out: v.DotProduct(way))).ToList();
        double from = all.Min(c => c.Along), to = all.Max(c => c.Along), near = all.Min(c => c.Out), far = all.Max(c => c.Out), size = Math.Max(to - from, far - near);
        if (far.Mm() < Sheet.LengthTolerance) throw new Refusal("bad_args", "The plane does not cut the plate: there is nothing beyond it", a.Where("at_mm"));
        if (near.Mm() > -Sheet.LengthTolerance) throw new Refusal("bad_args", "The plane does not cut the plate: all of it is on the side being removed", a.Where("at_mm"));
        // Its other sides run well past the plate, also when it is made somewhat wider later.
        XYZ At(double x, double y) => at + along * x + way * y;
        XYZ[] c = [At(from - size, 0), At(to + size, 0), At(to + size, far + size), At(from - size, far + size)];
        return Window(p, PlaneFigure.Of(c.Select((q, i) => Line.CreateBound(q, c[(i + 1) % 4])))!);
    }

    /// <summary>The corners of a plate as if none of them were round or cut off.</summary>
    static List<XYZ> Sharp(M.PlateBase p)
    {
        p.GetBaseContourPolygon(0, out G.Point3d[] corners);
        return corners.Select(Steel.Ft).ToList();
    }

    /// <summary>
    /// The plane by which an outline cuts the edge of a plate off: only one side of it goes through the plate, and that is
    /// straight. Null when it cuts otherwise.
    /// </summary>
    static (XYZ At, XYZ Way)? Edge(M.PlateBase p, PlaneFigure hole)
    {
        var plate = Figure.Of(Sharp(p).Select(hole.Plane.Inverse.OfPoint).ToList());
        var through = hole.Figure.Sides.Select(side => (Side: side, Inside: Figure.Cut(side, plate.Sides).Select(c => c.Evaluate(0.5, true)).FirstOrDefault(m => plate.Holds(m.X, m.Y))))
            .Where(s => s.Inside is not null).ToList();
        return through is [(Line line, { } middle)] ? (hole.Plane.OfPoint(middle), hole.Plane.OfVector(XYZ.BasisZ.CrossProduct(line.Direction))) : null;
    }

    static (CT.FeatureObject, Action?) Shorten(M.Beam b, Args a)
    {
        var (at, way) = Facing(a);
        // The end that stands further where the plane looks.
        var last = (Steel.Ft(b.GetPointAtEnd()) - Steel.Ft(b.GetPointAtStart())).DotProduct(way);
        if (Math.Abs(last) < 1e-6) throw new Refusal("bad_args", "The plane runs along the beam, but it is the beam end that is cut", a.Where("toward_mm"));
        var end = last > 0 ? M.Beam.eEnd.kEnd : M.Beam.eEnd.kStart;
        var made = new M.BeamShortening(end, 1);
        return (made, () => made.Set(Steel.Mm(at), Steel.Way(way)));
    }

    static (CT.FeatureObject, Action?) Notch(M.Beam b, Args a)
    {
        var f = PlaneFigure.Asked(a, "corners_mm");
        XYZ start = Steel.Ft(b.GetPointAtStart()), end = Steel.Ft(b.GetPointAtEnd());
        var near = f.Middle.DistanceTo(start) < f.Middle.DistanceTo(end) ? M.Beam.eEnd.kStart : M.Beam.eEnd.kEnd;
        var made = new M.BeamMultiContourNotch(b, near, Steel.Line(f), Steel.Way(f.Normal), Steel.Way(f.Plane.BasisX));
        // Both are places along the normal of the contour, so the one on its other side is below zero.
        return (made, !a.Has("depth_mm") ? null : () => { made.AddUpperClip(a.Number("depth_mm")); made.AddLowerClip(-a.Number("depth_mm")); });
    }

    /// <summary>
    /// How the library holds a member. A column runs from its top down there. The depth of a cope is counted not from the edge of
    /// the section but from the line that the member was drawn by, and its length from where that line ends, whatever a plane
    /// has cut off since.
    /// </summary>
    sealed class Hold
    {
        readonly M.Beam beam;
        readonly SteelSection section;
        readonly bool turned, upside;
        /// <summary>The edges of the section over the line, millimetres.</summary>
        readonly double top, low;

        public Hold(M.Beam b, SteelSection s)
        {
            (beam, section) = (b, s);
            b.PhysCSStart.GetCoordSystem(out var middle, out _, out _, out var up);
            var (first, way) = (Steel.Ft(b.GetPointAtStart()), Steel.Way(up));
            var centre = (Steel.Ft(middle) - first).DotProduct(way).Mm();
            var half = b.GetProfType().GetGeometricalData(Autodesk.AdvanceSteel.Profiles.ProfileType.eCommonData.kProfHeight) / 2;
            (turned, upside, top, low) = (first.DistanceTo(s.End) < first.DistanceTo(s.Start), way.DotProduct(s.Up) < 0, centre + half, centre - half);
        }

        static T Other<T>(T one, T first, T second) => Equals(one, first) ? second : first;
        public M.Beam.eEnd End(M.Beam.eEnd e) => turned ? Other(e, M.Beam.eEnd.kStart, M.Beam.eEnd.kEnd) : e;
        public M.Beam.eSide Side(M.Beam.eSide s) => upside ? Other(s, M.Beam.eSide.kUpper, M.Beam.eSide.kLower) : s;
        /// <summary>From the depth of a cope to the height of its plane over the line and back.</summary>
        public double Level(M.Beam.eSide side, double deep) => side == M.Beam.eSide.kUpper ? top - deep : low + deep;
        public double Deep(M.Beam.eSide side, double level) => side == M.Beam.eSide.kUpper ? top - level : level - low;

        /// <summary>How far the member goes now beyond the end of its line, a minus when it is cut off before: the furthest point of that end. Millimetres.</summary>
        public double Past(M.Beam.eEnd end)
        {
            var (tip, last) = end == M.Beam.eEnd.kEnd ? (beam.GetPointAtEnd(), !turned) : (beam.GetPointAtStart(), turned);
            var (h, w, way, planes) = (section.Up * (section.Height / 2), section.Side * (section.Width / 2), last ? section.Along : -section.Along, Planes(beam));
            var middle = section.Middle(Steel.Ft(tip));
            return new[] { h + w, h - w, -h - w, -h + w }.Max(c => (SteelSection.Stop(middle + c, way, planes) - middle - c).DotProduct(way)).Mm();
        }
    }

    static (XYZ At, XYZ Way) Face(M.BeamShortening s)
    {
        s.GetEcs(0).GetCoordSystem(out var at, out _, out _, out var way);
        return (Steel.Ft(at), Steel.Way(way));
    }
    /// <summary>All planes that end a member, those of ready joints too.</summary>
    static List<(XYZ At, XYZ Way)> Planes(M.Beam b) => All(b).OfType<M.BeamShortening>().Select(Face).ToList();

    /// <summary>The line of a member in the steel model and the planes that end it there. Null for one that has nothing of steel yet.</summary>
    public static (XYZ Start, XYZ End, List<(XYZ At, XYZ Way)> Planes)? Reach(Element e)
    {
        if (!Steel.Entered(e)) return null;
        return Steel.Look(e.Document, () => Steel.Of<M.Beam>(e) is not { } b ? ((XYZ, XYZ, List<(XYZ, XYZ)>)?)null : (Steel.Ft(b.GetPointAtStart()), Steel.Ft(b.GetPointAtEnd()), Planes(b)));
    }

    /// <summary>
    /// Revit hands the extension of a free end over as a plane there and does not let the value be changed any more. That is no
    /// cut that somebody has asked for: without it the beam would not be as long as its own values say. Tells which value it is.
    /// </summary>
    public static string? Extends(Element e, CT.FeatureObject c)
    {
        if (c is not M.BeamShortening s || Math.Abs(s.AngleOnY) > 1e-6 || Math.Abs(s.AngleOnZ) > 1e-6) return null;
        var (field, which) = s.End == M.Beam.eEnd.kStart ? ("start_extension_mm", BuiltInParameter.START_EXTENSION) : ("end_extension_mm", BuiltInParameter.END_EXTENSION);
        return e.get_Parameter(which)?.AsDouble().Mm() is { } more && Math.Abs(more) > Sheet.LengthTolerance && Math.Abs(s.InsLength + more) < Sheet.LengthTolerance ? field : null;
    }

    static (CT.FeatureObject, Action?) Cope(M.Beam b, SteelSection member, Args a)
    {
        var hold = new Hold(b, member);
        var (end, side) = (hold.End((M.Beam.eEnd)Array.IndexOf(Ends, a.Text("end"))), hold.Side((M.Beam.eSide)Array.IndexOf(Sides, a.Text("side"))));
        // Down from the line for the upper flange and up from it for the lower one.
        var level = hold.Level(side, a.Number("depth_mm"));
        var made = new M.BeamNotch2Ortho(end, side, a.Number("length_mm") - hold.Past(end), side == M.Beam.eSide.kUpper ? -level : level);
        return (made, a.Number("radius_mm") > 0 ? () => made.SetCorner(M.BeamNotch.eBeamNotchCornerType.kRound, a.Number("radius_mm")) : null);
    }

    static M.PlateFeatVertFillet Corner(M.Plate p, Args a)
    {
        var (at, all) = (a.Point3("at_mm"), Sharp(p));
        var near = Enumerable.Range(0, all.Count).MinBy(i => Aside(all[i] - at, Steel.Way(p.PlateNormal)));
        var off = Aside(all[near] - at, Steel.Way(p.PlateNormal));
        if (off.Mm() > 1) throw new Refusal("bad_args", $"This is not a plate corner: the nearest one {Facts.Mm(all[near]).Text()} is still {Math.Round(off.Mm(), 1)} mm away", a.Where("at_mm"));
        if (p.GetFeatures(false).Select(CA.DatabaseManager.Open).OfType<M.PlateFeatVertFillet>().Any(f => f.VertexIndex == near))
            throw new Refusal("bad_args", "This corner is already cut, or it is an arc of the contour. steel.uncut removes the earlier cut", a.Where("at_mm"));
        return new(0, (short)near, a.Number("size_mm"), (CA.FilerObject.eFilletTypes)Array.IndexOf(Corners, a.Text("shape")));
    }
    static double Aside(XYZ v, XYZ normal) => (v - normal * v.DotProduct(normal)).GetLength();

    public static Arranger Rows(SteelGrid g) => new RectangularArranger(G.Matrix2d.kIdentity, g.InRow > 1 ? g.StepX.Mm() : 1, g.InColumn > 1 ? g.StepY.Mm() : 1, g.InRow, g.InColumn);

    /// <summary>
    /// The library drills from the plane of the centres against its normal and stops after the depth. So the plane is put on the
    /// face that the normal looks out of, wherever in the thickness the centres were asked for.
    /// </summary>
    static ConnectionHoleFeature Holes(CT.AtomicElement part, Args a, SteelSection? member)
    {
        var (grid, depth) = part is M.PlateBase flat ? InPlate(flat, a) : InMember(member!, a);
        var place = new G.Matrix3d();
        place.SetCoordSystem(Steel.Mm(grid.Middle), Steel.Way(grid.X), Steel.Way(grid.Y), Steel.Way(grid.Normal));
        ConnectionHoleFeature made = part is M.Plate plate ? new M.ConnectionHolePlate(plate, place) : new M.ConnectionHoleBeam((M.Beam)part, place, M.Beam.eEnd.kStart);
        made.Arranger = Rows(grid);
        made.Hole = new Autodesk.AdvanceSteel.Contours.Hole(a.Number("diameter_mm"));
        made.Depth = depth;
        return made;
    }

    static (SteelGrid Grid, double Depth) InPlate(M.PlateBase p, Args a)
    {
        var normal = Steel.Way(p.PlateNormal);
        var grid = SteelGrid.Asked(a, normal);
        var side = grid.Normal.DotProduct(normal);
        if (Math.Abs(side) < 1 - 1e-6) throw new Refusal("bad_args", "The hole rows do not lie along the plate", a.Where("column_end_mm"));
        var all = Sharp(p);
        var level = (grid.First - all[0]).DotProduct(normal).Mm();
        if (level < p.LowerZPos - 1 || level > p.UpperZPos + 1) throw new Refusal("bad_args", "A hole center is not in the plate but above or below it", a.Where("first_mm"));
        var flat = PlaneFigure.Of(all.Select((c, i) => Line.CreateBound(c, all[(i + 1) % all.Count])))!;
        if (grid.Centres.FirstOrDefault(c => flat.Plane.Inverse.OfPoint(c) is var q && !flat.Figure.Holds(q.X, q.Y)) is { } off)
            throw new Refusal("bad_args", $"Hole {Facts.Mm(off).Text()} misses the plate", a.Where("first_mm"));
        return (grid with { First = grid.First + normal * ((side > 0 ? p.UpperZPos : p.LowerZPos) - level).Ft() }, p.Thickness);
    }

    /// <summary>The same holes told by their places in the middle of the plate.</summary>
    public static JsonObject Within(M.PlateBase p, JsonObject holes)
    {
        var normal = Steel.Way(p.PlateNormal);
        var up = normal * (((p.UpperZPos + p.LowerZPos) / 2).Ft() - (Point(holes["first_mm"]!.AsArray()) - Sharp(p)[0]).DotProduct(normal));
        foreach (var name in SteelGrid.Names[..3]) if (holes[name] is JsonArray at) holes[name] = Facts.Mm(Point(at) + up);
        return holes;
    }

    static (SteelGrid Grid, double Depth) InMember(SteelSection s, Args a)
    {
        var grid = SteelGrid.Asked(a, s.Facing(a.Point3("first_mm")));
        var flange = Math.Abs(grid.Normal.DotProduct(s.Up)) > 1 - 1e-6;
        if (!flange && Math.Abs(grid.Normal.DotProduct(s.Side)) < 1 - 1e-6) throw new Refusal("bad_args", "The hole rows lie neither along a flange nor along the web", a.Where("column_end_mm"));
        // From outside: there a flange is flat, its inner face may slope.
        if ((grid.First - s.Start).DotProduct(grid.Normal) < 0) grid = grid with { First = grid.ColumnEnd, Y = -grid.Y };
        var walls = grid.Centres.Select(c => s.Wall(c, grid.Normal) ?? throw new Refusal("bad_args", $"Hole {Facts.Mm(c).Text()} misses the flanges and the web", a.Where("first_mm"))).ToList();
        var (thick, due) = (walls.Max(w => w.Thick), flange ? s.Flange : s.Web);
        if (due > 0 && thick > due * 3) throw new Refusal("bad_args", flange ? "A flange hole is over the web and would run along it" : "A web hole is against a flange and would run along it", a.Where("first_mm"));
        return (grid with { First = grid.First + grid.Normal * walls.Max(w => w.Face) }, 2 * thick.Mm());
    }

    static IEnumerable<CT.FeatureObject> All(CT.AtomicElement part) => part.GetFeatures(false).Select(CA.DatabaseManager.Open).OfType<CT.FeatureObject>();
    /// <summary>The cuts that belong to the part itself, without what ready joints have cut and the arcs of its outline.</summary>
    public static List<CT.FeatureObject> Of(Element e) => Steel.Of<CT.AtomicElement>(e) is not { } part ? []
        : All(part).Where(c => !c.HasDrivingPassiveConstructionObject && !SteelPlateKind.Draws(e, c)).ToList();

    /// <summary>The cut in the words it is asked in. Null for one these commands do not make.</summary>
    /// <param name="asked">Rows of holes may be told from any of their corners: this names the wanted one.</param>
    /// <param name="member">The section of a beam or a column: without it copes are not told.</param>
    public static (string Shape, JsonObject Values)? Tell(CT.AtomicElement part, CT.FeatureObject cut, SteelSection? member = null, JsonObject? asked = null) =>
        Told(part, cut, member, asked) is var (shape, values) ? (shape, JsonNode.Parse(values.Text())!.AsObject()) : null;

    static XYZ Point(JsonArray p) => new(p[0]!.GetValue<double>().Ft(), p[1]!.GetValue<double>().Ft(), p[2]!.GetValue<double>().Ft());

    static (string Shape, JsonObject Values)? Told(CT.AtomicElement part, CT.FeatureObject cut, SteelSection? member, JsonObject? asked)
    {
        static JsonObject Plane(XYZ at, XYZ way) => new() { ["at_mm"] = Facts.Mm(at), ["toward_mm"] = Facts.Mm(at + way * 100.0.Ft()) };
        switch (cut)
        {
            case M.BeamShortening s:
                return ("plane", Plane(Face(s).At, Face(s).Way));
            case M.BeamNotch n when part is M.Beam b && member is not null:
                var hold = new Hold(b, member);
                n.getPlanes(out _, out var floor);
                return ("cope", new() { ["end"] = Ends[(int)hold.End(n.End)], ["side"] = Sides[(int)hold.Side(n.Side)], ["length_mm"] = Wire.Tidy(n.ReferenceLength + hold.Past(n.End)),
                    ["depth_mm"] = Wire.Tidy(hold.Deep(n.Side, floor.Origin.z)), ["radius_mm"] = n.CornerType == M.BeamNotch.eBeamNotchCornerType.kStraight ? 0 : Wire.Tidy(n.CornerRadius) });
            case M.PlateFeatVertFillet f when part is M.PlateBase p:
                var corners = Sharp(p);
                return ("corner", new() { ["at_mm"] = f.VertexIndex < corners.Count ? Facts.Mm(corners[f.VertexIndex]) : null,
                    ["size_mm"] = Wire.Tidy(f.Radius > 0 ? f.Radius : f.Length1), ["shape"] = Corners[(int)f.FilletType] });
            case M.PlateContourNotch n when part is M.PlateBase p:
                if (Steel.Figure(n.GetPolygon()) is not { } hole) return null;
                if (asked?["corners_mm"] is null && Edge(p, hole) is var (at, way)) return ("plane", Plane(at, way));
                // The library keeps it in the middle of the thickness, on whatever plane along the plate it was asked for.
                var level = asked?["corners_mm"]?[0] is JsonArray first ? Point(first) : Sharp(p)[0];
                return ("contour", new() { ["corners_mm"] = PlaneFigure.Of(hole.Figure.On(Transform.CreateTranslation(hole.Normal * hole.From(level)) * hole.Plane))!.Json() });
            case M.BeamMultiContourNotch n:
                if (Steel.Figure(n.GetPolygon()) is not { } flat) return null;
                var window = new JsonObject { ["corners_mm"] = flat.Json() };
                if (n.ClipType == CB.eZClip.kNone) return ("contour", window);
                // A person may have made it reach further on one side.
                if (n.ClipType != CB.eZClip.kBoth || Math.Abs(n.GetUpperClip() + n.GetLowerClip()) > Sheet.LengthTolerance) return null;
                window["depth_mm"] = Wire.Tidy(n.GetUpperClip());
                return ("contour", window);
            case ConnectionHoleFeature h:
                h.GetElementOrigins(out G.Point3d[] centres);
                h.CSExact.GetCoordSystem(out _, out var x, out var y, out var up);
                // The same place in the other flange is another hole.
                if (asked?["first_mm"] is JsonArray one && (Steel.Ft(centres[0]) - Point(one)).DotProduct(Steel.Way(up)).Mm() is var into && (into < -1 || into > h.Depth + 1)) asked = null;
                var values = new JsonObject { ["diameter_mm"] = Wire.Tidy(h.Hole.Diameter) };
                SteelGrid.Told(centres.Select(Steel.Ft).ToList(), Steel.Way(x), Steel.Way(y), asked).Tell(values);
                return ("holes", values);
            default: return null;
        }
    }

    /// <summary>The volume of the body with its cuts, cubic millimetres.</summary>
    /// <param name="holes">Without its holes and the round corners of its section, as the library counts it, or with them.</param>
    public static double Volume(CT.AtomicElement part, bool holes = false)
    {
        if (!holes) return part switch { M.PlateBase p => p.Volume, M.Beam b => b.Volume, _ => 0 };
        using var body = part.GetModeler(BodyContext.eBodyContext.kMaxDetailed);
        return body.Volume;
    }
}

sealed class SteelCut : EditCommand
{
    public override string Name => "steel.cut";
    public override string Group => "steel";
    public override string Title => "Cut or cope in a steel beam, column, brace or plate. Name exactly one shape";
    public override string Synonyms => "cut into beam, cut in beam web, trim beam, cope beam flange, chamfer plate corner, miter beam end, "
        + "hole in steel beam web, cope, notch, cut a steel beam, contour cut";
    public override Field[] Fields => [One, .. SteelCuts.Shapes, OverHand];

    protected override void Apply(Edit edit)
    {
        var (work, a) = (edit.Work, edit.Args);
        var e = Editable(edit, a);
        if (!Steel.IsPart(e)) throw new Refusal("bad_args", $"'{work.Words(e)}' is not a steel plate and not a beam, column or brace", a.Where("element"));
        var named = SteelCuts.Shapes.Where(s => a.Has(s.Name)).ToList();
        if (named.Count != 1) throw new Refusal("bad_args", $"Name exactly one shape: {string.Join(", ", SteelCuts.Shapes.Select(s => s.Name))}", a.At);
        var (field, asked) = (named[0], a.Group(named[0].Name)!);
        if (field.Name == "contour") Steel.Meant(asked);

        var member = field.Name is "holes" or "cope" && Steel.IsMember(e) ? new SteelSection(work, e, a.Where("element")) : null;
        if (Steel.Look(edit.Doc, () => Same(work, e, field, asked, member)) is { } there)
        {
            edit.Row(new() { ["element"] = work.NameOf(e), ["cut"] = there.ToString(), ["already"] = true });
            return;
        }
        var (id, before, holes) = (Guid.Empty, 0.0, field.Name == "holes");
        edit.Do(Title, () =>
        {
            Steel.Enter(work, [e], a.Where("element"));
            Steel.Do(work, a.At, () =>
            {
                var part = Steel.Of<CT.AtomicElement>(e)!;
                before = SteelCuts.Volume(part, holes);
                id = SteelCuts.Make(part, field.Name, asked, a, member).GetUniqueId();
            });
            if (field.Name == "corner") SteelPlateKind.Remember(e, Steel.Look(edit.Doc, () => SteelCuts.Of(e).OfType<M.PlateFeatVertFillet>().Select(c => c.GetUniqueId()).Append(id).ToList()));
        });
        var row = new JsonObject { ["element"] = work.NameOf(e), ["cut"] = id.ToString() };
        edit.Row(row);
        edit.Prove(e.Id, "cut " + id, now =>
        {
            if (now is null) return;
            var (told, after) = Steel.Look(edit.Doc, () => Steel.Of<CT.FeatureObject>(id) is { } cut && Steel.Of<CT.AtomicElement>(now) is { } part
                ? (SteelCuts.Tell(part, cut, member, asked.Json) ?? (field.Name, []), SteelCuts.Volume(part, holes)) : (("", []), 0));
            if (told.Item1 != field.Name) throw Mismatch("Cut", a.Where(field.Name), true, false);
            if (told.Item2.Count > 0 && Differs(work, field, asked, told.Item2) is { } wrong) throw Mismatch("Cut", a.Where(field.Name), wrong.Asked, wrong.Got);
            // A plane may make a beam longer.
            if (Math.Abs(before - after) < 1) throw new Refusal("bad_args", "The cut did not touch the body of the part", a.Where(field.Name));
            if (after < 1) throw new Refusal("bad_args", "The cut removed the whole part", a.Where(field.Name));
            row[field.Name] = told.Item2.Count > 0 ? told.Item2 : asked.Json.DeepClone();
            (row["volume_before_cm3"], row["volume_after_cm3"]) = (Math.Round(before / 1000, 3), Math.Round(after / 1000, 3));
        });
    }

    static Guid? Same(Work work, Element e, Field field, Args asked, SteelSection? member) => SteelCuts.Of(e)
        .FirstOrDefault(c => SteelCuts.Tell(Steel.Of<CT.AtomicElement>(e)!, c, member, asked.Json) is { } told && told.Shape == field.Name && Differs(work, field, asked, told.Values) is null)?.GetUniqueId();

    /// <summary>What is asked against what stands there. A plane goes through any of its points.</summary>
    static (JsonNode? Asked, JsonNode? Got)? Differs(Work work, Field field, Args asked, JsonObject got)
    {
        if (field.Name == "plane")
        {
            XYZ P(JsonNode? n) => new(n![0]!.GetValue<double>(), n[1]!.GetValue<double>(), n[2]!.GetValue<double>());
            var (at, way) = (P(got["at_mm"]), (P(got["toward_mm"]) - P(got["at_mm"])).Normalize());
            var (its, its2) = (P(asked.Json["at_mm"]), (P(asked.Json["toward_mm"]) - P(asked.Json["at_mm"])).Normalize());
            return Math.Abs((its - at).DotProduct(way)) <= Sheet.LengthTolerance && way.AngleTo(its2) < 1e-4 ? null : (asked.Json.DeepClone(), got.DeepClone());
        }
        var sheet = Sheet.Compare(work, field.Item, asked.Json, got);
        return sheet.Ok ? null : (asked.Json.DeepClone(), got.DeepClone());
    }
}

sealed class SteelUncut : EditCommand
{
    public override string Name => "steel.uncut";
    public override string Group => "steel";
    public override string Title => "Remove a cut or cope from a steel part. Bolt holes go away with the bolts, not here";
    public override string Synonyms => "restore beam to whole, delete beam cut, remove cope, remove steel cut";
    public override Field[] Fields => [One, new("cut", Kind.Text, "Id of the cut from the reply of steel.cut or steel.cuts. Not named: all cuts of the part") { Optional = true }, OverHand];

    protected override void Apply(Edit edit)
    {
        var (work, a) = (edit.Work, edit.Args);
        var e = Editable(edit, a);
        var asked = a.TextOr("cut");
        var all = Steel.IsPart(e) ? Steel.Look(edit.Doc, () => SteelCuts.Of(e).Select(c => (Id: c.GetUniqueId(), Extends: SteelCuts.Extends(e, c))).ToList()) : [];
        var gone = all.Where(c => asked is null ? c.Extends is null : string.Equals(c.Id.ToString(), asked, StringComparison.OrdinalIgnoreCase)).Select(c => c.Id).ToList();
        if (asked is not null && gone.Count == 0) throw new Refusal("not_found", $"'{work.Words(e)}' has no cut '{asked}'. Available: {(all.Count > 0 ? string.Join(", ", all.Select(c => c.Id)) : "none")}",
            a.Where("cut"));
        if (asked is null) foreach (var (id, extends) in all) if (extends is not null) work.Say($"Plane {id} stays: it is not a cut but an end setback of '{work.Words(e)}' ({extends}). To remove it too: by its id");
        if (gone.Count == 0) return;
        edit.Do(Title, () => Steel.Do(work, a.At, () =>
        {
            var part = Steel.Of<CT.AtomicElement>(e)!;
            foreach (var id in gone) part.DelFeature(Steel.Of<CT.FeatureObject>(id)!);
        }));
        foreach (var id in gone)
        {
            edit.Row(new() { ["element"] = work.NameOf(e), ["cut"] = id.ToString(), ["removed"] = true });
            edit.Prove(e.Id, "without cut " + id, now =>
            {
                if (now is not null && Steel.Look(edit.Doc, () => Steel.Of<CT.FeatureObject>(id) is not null)) throw Mismatch("Cut", a.Where("cut"), false, true);
            });
        }
    }
}

sealed class SteelCutsCheck : CheckCommand
{
    public override string Name => "steel.cuts";
    public override string Group => "steel";
    public override string Title => "All cuts and copes of a steel part with their ids and sizes";
    public override string Synonyms => "what cuts are in the beam, list of cuts, where the beam is trimmed, list steel cuts";
    public override Field[] Fields => [new("element", Kind.Text, "Id in the project, uid or Revit element id")];

    protected override JsonObject Tell(Work work, Args a)
    {
        var e = work.Find(a.Text("element"), typeof(Element), at: a.Where("element")) ?? work.ByNumber(a.Text("element")) ?? throw new Refusal("not_found", $"Element '{a.Text("element")}' is not in the model", a.Where("element"));
        if (!Steel.IsPart(e)) throw new Refusal("bad_args", $"'{work.Words(e)}' is not a steel plate and not a beam, column or brace", a.Where("element"));
        var member = Steel.IsMember(e) && Steel.Look(work.Doc, () => SteelCuts.Of(e).Any(c => c is M.BeamNotch)) ? new SteelSection(work, e, a.Where("element")) : null;
        return Steel.Look(work.Doc, () => Steel.Of<CT.AtomicElement>(e) is not { } part ? new JsonObject { ["cuts"] = new JsonArray() } : new JsonObject
        {
            ["cuts"] = new JsonArray(SteelCuts.Of(e).Select(c =>
            {
                var row = new JsonObject { ["cut"] = c.GetUniqueId().ToString() };
                if (SteelCuts.Tell(part, c, member) is { } told) row[told.Shape] = told.Values; else row["shape"] = $"another kind: {c.GetType().Name}";
                if (SteelCuts.Extends(e, c) is { } field) row["is"] = $"end setback of the beam itself, {field}";
                return (JsonNode)row;
            }).ToArray()),
            ["volume_cm3"] = Math.Round(SteelCuts.Volume(part) / 1000, 3),
        });
    }
}
