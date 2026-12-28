using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>
/// A room on the plan as its finish leaves it, and how much of what stands there belongs to it: one slab may lie under
/// several rooms, and one thin wall may go along several.
/// </summary>
sealed class Ground
{
    /// <summary>How far beside a thin wall one looks for the room: past a finish that stands out more, and not through a partition behind.</summary>
    static readonly double Beside = 30.0.Ft();
    /// <summary>In a corner two walls cover this much of each other, so what is not seen there goes with the rest.</summary>
    static readonly double Corner = 150.0.Ft();

    readonly List<List<XYZ>> rims;
    /// <summary>The outline and the holes as lines of points, arcs in short pieces.</summary>
    public IReadOnlyList<List<XYZ>> Rims => rims;
    readonly Solid column;
    /// <summary>On the zero height.</summary>
    public readonly XYZ Min, Max;
    /// <summary>The outline and the holes in it, or null when a side is neither straight nor an arc.</summary>
    public readonly List<Figure>? Outline;
    /// <summary>Square feet.</summary>
    public readonly double Area;

    public Ground(Room room)
    {
        using var options = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish };
        var loops = room.GetBoundarySegments(options).Select(loop => loop.Select(s => s.GetCurve()).ToList()).ToList();
        rims = loops.Select(loop => loop.SelectMany(c => c.Tessellate().SkipLast(1)).Select(Plan.Down).ToList()).ToList();
        var all = rims.SelectMany(r => r).ToList();
        (Min, Max) = (new(all.Min(p => p.X), all.Min(p => p.Y), 0), new(all.Max(p => p.X), all.Max(p => p.Y), 0));
        try { Outline = Figure.Drawn(loops.SelectMany(l => l).Select(c => Plan.Flat(c)), Transform.Identity).OrderByDescending(f => f.Area).ToList(); }
        catch (Refusal) { }
        const double High = 200;
        var down = Transform.CreateTranslation(XYZ.BasisZ * (room.Level.ProjectElevation - High / 2));
        var outline = Outline?.Select(f => f.Loop()) ?? rims.Select(r => Plan.Loop(Plan.Turns(r).ToArray()));
        column = GeometryCreationUtilities.CreateExtrusionGeometry(outline.Select(l => CurveLoop.CreateViaTransform(l, down)).ToList(), XYZ.BasisZ, High);
        Area = column.Volume / High;
    }

    /// <summary>What comes near it on the plan, between two heights.</summary>
    public ElementFilter Near(double low, double high) => new BoundingBoxIntersectsFilter(new Outline(new(Min.X - 1, Min.Y - 1, low), new(Max.X + 1, Max.Y + 1, high)));

    /// <summary>A hole in the room is the room no more.</summary>
    public bool Holds(XYZ p) => rims.Count(r => Plan.Holds(r, p)) % 2 == 1;

    public bool Meets(Wall wall) => Sees(wall) is not null;

    /// <summary>The area within the room, square feet: of a wall the side that looks into it, without the holes; of a floor the upper side, of a ceiling the lower one. Null when Revit cannot divide it.</summary>
    public double? Of(Element e)
    {
        try { return e is Wall wall ? Of(wall) : Of((HostObject)e); }
        catch (Exception x) when (x is Refusal or Autodesk.Revit.Exceptions.ApplicationException) { return null; }
    }

    /// <summary>The stretches of a straight way that lie within the room, as distances from its start.</summary>
    List<(double From, double To)> Within(XYZ from, XYZ to)
    {
        var (way, length) = ((to - from).Normalize(), from.DistanceTo(to));
        double Aside(XYZ p) => way.X * (p.Y - from.Y) - way.Y * (p.X - from.X);
        var cuts = new List<double> { 0, length };
        foreach (var rim in rims)
            for (int i = 0; i < rim.Count; i++)
            {
                XYZ a = rim[i], b = rim[(i + 1) % rim.Count];
                if (Aside(a) > 0 == Aside(b) > 0) continue;
                var at = (a + (b - a) * (Aside(a) / (Aside(a) - Aside(b))) - from).DotProduct(way);
                if (at > 0 && at < length) cuts.Add(at);
            }
        cuts.Sort();
        var found = new List<(double From, double To)>();
        foreach (var (a, b) in cuts.Zip(cuts.Skip(1)))
        {
            if (b - a < 1e-6 || !Holds(from + way * ((a + b) / 2))) continue;
            if (found.Count > 0 && a - found[^1].To < 1e-6) found[^1] = (found[^1].From, b);
            else found.Add((a, b));
        }
        return found;
    }

    /// <summary>The side of a wall that looks into the room, and where along the wall it does; of an arc only which share of it. Null when none does.</summary>
    (ShellLayerType Side, List<(double From, double To)> Along, double Share)? Sees(Wall wall)
    {
        if (wall.Location is not LocationCurve { Curve: { IsBound: true } axis }) return null;
        static XYZ Left(XYZ way) => XYZ.BasisZ.CrossProduct(way.Normalize());
        var (from, to, left) = (axis.GetEndPoint(0), axis.GetEndPoint(1), Left(axis.ComputeDerivatives(0, true).BasisX));
        const int Steps = 24;
        var seen = new[] { 1, -1 }.Select(side =>
        {
            var off = side * (wall.Width / 2 + Beside);
            if (axis is Line && Within(Plan.Down(from + left * off), Plan.Down(to + left * off)) is var along) return (Side: side, Along: along, Share: along.Sum(x => x.To - x.From) / axis.Length);
            var share = Enumerable.Range(0, Steps).Select(i => axis.ComputeDerivatives((i + 0.5) / Steps, true)).Count(at => Holds(Plan.Down(at.Origin + Left(at.BasisX) * off))) / (double)Steps;
            return (Side: side, Along: [], Share: share > 0.9 ? 1 : share);
        }).MaxBy(x => x.Share);
        if (seen.Share < Math.Min(0.3, Corner / axis.Length)) return null;
        return (seen.Side > 0 == wall.Orientation.DotProduct(left) > 0 ? ShellLayerType.Exterior : ShellLayerType.Interior, seen.Along, seen.Share);
    }

    double Of(Wall wall)
    {
        if (Sees(wall) is not var (which, along, share)) return 0;
        var faces = HostObjectUtils.GetSideFaces(wall, which).Select(f => wall.GetGeometryObjectFromReference(f)).OfType<Face>().ToList();
        if (((LocationCurve)wall.Location).Curve is not Line axis) return share * faces.Sum(f => f.Area);
        // Null for an end of the wall itself.
        XYZ? At(double along) => along < Corner || axis.Length - along < Corner ? null : axis.GetEndPoint(0) + axis.Direction * along;
        var parts = along.Select(x => (From: At(x.From), To: At(x.To))).ToList();
        return faces.Sum(f => parts is [(null, null)] ? f.Area : f is PlanarFace flat ? parts.Sum(x => Between(flat, x.From, x.To, axis.Direction)) : share * f.Area);
    }

    /// <summary>The area of a flat face between two upright planes.</summary>
    static double Between(PlanarFace face, XYZ? from, XYZ? to, XYZ way)
    {
        Solid? body = GeometryCreationUtilities.CreateExtrusionGeometry(face.GetEdgesAsCurveLoops(), face.FaceNormal, 1);
        if (from is not null) body = BooleanOperationsUtils.CutWithHalfSpace(body, Plane.CreateByNormalAndOrigin(way, from));
        if (to is not null && body is not null) body = BooleanOperationsUtils.CutWithHalfSpace(body, Plane.CreateByNormalAndOrigin(-way, to));
        return body?.Volume ?? 0;
    }

    double Of(HostObject slab)
    {
        if (slab.get_BoundingBox(null) is not { } box || box.Min.X > Max.X || box.Min.Y > Max.Y || box.Max.X < Min.X || box.Max.Y < Min.Y) return 0;
        var shape = new Slab(slab);
        // Raised straight up, so that the walls of the room cut the body as they cut the face.
        double Part(PlanarFace f) => Bodies.Common(GeometryCreationUtilities.CreateExtrusionGeometry(f.GetEdgesAsCurveLoops(), XYZ.BasisZ, 1), column)?.Volume / Math.Abs(f.FaceNormal.Z) ?? 0;
        return (slab is Ceiling ? shape.Lower : shape.Upper).Sum(Part);
    }
}

/// <summary>Where the finish of a wall ends when nobody has said it: under what hangs over the room beside that wall, or with the wall itself.</summary>
sealed class Above
{
    /// <summary>What is lower than this over the floor is a step or a table and not what covers the room.</summary>
    static readonly double Least = 1000.0.Ft();
    /// <summary>No room is higher than this, and in a tower there are many slabs above.</summary>
    static readonly double Most = 20_000.0.Ft();

    readonly double floor;
    readonly List<(Element Of, List<Solid> Bodies)> there;
    /// <summary>The end of the storey, for walls that go through several with nothing between them. Null when it cannot be told.</summary>
    readonly (double Height, string To)? storey;
    /// <summary>The top of the room itself: Revit gives it some height that means nothing until somebody sets it.</summary>
    readonly double usual;

    public Above(Work work, Room room, Ground ground)
    {
        floor = room.Level.ProjectElevation + room.BaseOffset;
        there = new FilteredElementCollector(work.Doc).WherePasses(new ElementMulticategoryFilter([BuiltInCategory.OST_Ceilings, BuiltInCategory.OST_Floors, BuiltInCategory.OST_Roofs])).WhereElementIsNotElementType()
            .WherePasses(ground.Near(floor + Least, floor + Most)).Where(work.Stage.Has).Select(e => (e, Plan.Bodies(e).ToList())).ToList();
        usual = floor + room.UnboundedHeight;
        // Landings of stairs have levels too, but those are lower than a room can be.
        var next = new FilteredElementCollector(work.Doc).OfClass(typeof(Level)).Cast<Level>().Where(l => l.ProjectElevation > floor + 2200.0.Ft()).MinBy(l => l.ProjectElevation);
        storey = room.UpperLimit is { } up && up.Id != room.LevelId ? (up.ProjectElevation + room.LimitOffset, "the top of the room") : next is not null ? (next.ProjectElevation, $"level '{next.Name}'") : null;
    }

    /// <summary>The top of a finish along this edge of the room, mm from its floor, and up to what that is.</summary>
    /// <param name="wall">The height that the walls behind come to, feet.</param>
    public (double High, string To) Over(Curve edge, double thick, double wall)
    {
        var seen = new[] { 0.1, 0.5, 0.9 }.Select(share => edge.ComputeDerivatives(share, true)).Select(at => at.Origin + XYZ.BasisZ.CrossProduct(at.BasisX.Normalize()) * (thick + 50.0.Ft()))
            .Select(p => there.SelectMany(t => Plan.Heights(t.Bodies, p, floor + Least, floor + Most).Select(z => (Height: z, t.Of))).OrderBy(x => x.Height).FirstOrDefault()).Where(x => x.Of is not null).ToList();
        double height;
        string to;
        if (seen.Count > 0)
        {
            (height, var of) = seen.MinBy(x => x.Height);
            to = of switch { Ceiling => "the ceiling", RoofBase => "the underside of the roof", _ => "the underside of the floor" };
            if ((seen.Max(x => x.Height) - height).Mm() > 50) to += " at its lowest point, not finished above it";
        }
        else (height, to) = storey ?? (usual, "the top of the room");
        // The end of the wall is told only when it can be seen: that of a link which is not loaded cannot.
        if (wall < height || wall < double.MaxValue && seen.Count == 0 && storey is null) (height, to) = (wall, "the top of the wall");
        return (Math.Round((height - floor).Mm(), 1), to);
    }
}
