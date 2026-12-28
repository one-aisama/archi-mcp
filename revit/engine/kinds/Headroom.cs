using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>
/// The free height over a stair, plumb from the line over the edges of its steps and from its landings. The space over every
/// run and landing is a solid of its own, and what of the building gets into it is the obstacle.
/// </summary>
/// <param name="Mm">The least height; null when it cannot be measured there.</param>
/// <param name="Under">What is above that place.</param>
/// <param name="Across">The part of the stair whose way it bars, in words. It does not hang over the steps then but stands on them.</param>
sealed record Headroom(double? Mm, Element Under, string? Across = null)
{
    /// <summary>Higher than this nobody asks. Beside the edge a wall or the next run may lean over the steps a little.</summary>
    const double Most = 3000, Edge = 50;
    /// <summary>Lower than this over its steps is a run itself, and not its upper turn.</summary>
    const double Itself = 1000;
    /// <summary>A wall that comes lower stands on the steps or beside them and does not hang over them. At this height it is looked whether it bars the way.</summary>
    const double Stands = 100;
    static readonly BuiltInCategory[] Bars = [BuiltInCategory.OST_Walls, BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns];
    static readonly BuiltInCategory[] Above =
    [
        BuiltInCategory.OST_Floors, BuiltInCategory.OST_Walls, BuiltInCategory.OST_Ceilings, BuiltInCategory.OST_Roofs, BuiltInCategory.OST_StructuralFraming, BuiltInCategory.OST_Ramps,
        BuiltInCategory.OST_StairsRuns, BuiltInCategory.OST_StairsLandings, BuiltInCategory.OST_StairsStringerCarriage,
    ];

    /// <summary>Everything there is up to three metres over it, the tightest place first: what bars the way, what cannot be measured, then by the height.</summary>
    public static List<Headroom> Of(StairShape shape)
    {
        var found = shape.Runs.SelectMany(r => Spaces(r, shape.Low).SelectMany(s => Into(r.Run, r.Run.GetAllSupports(), s.Space, s.Floor, r.Overlaps)))
            .Concat(shape.Landings.SelectMany(l => Over(l, shape.Low) is var (space, floor) ? Into(l, l.GetAllSupports(), space, floor, false) : [])).ToList();
        return [.. Barred(shape), .. found.Where(h => h.Mm is null), .. found.Where(h => h.Mm < Most).OrderBy(h => h.Mm)];
    }

    /// <summary>
    /// Walls and columns that stand right in the way: on the line people climb by, in the middle of the runs and the landings.
    /// One that only takes something of the width beside that line is not told, landings often reach into the walls they lie on.
    /// </summary>
    static IEnumerable<Headroom> Barred(StairShape shape)
    {
        var ways = shape.Runs.Select((run, i) => ($"run {i + 1}", Way: run.Edges().Select((edge, k) => Up((edge.Left + edge.Right) / 2, run.Run.BaseElevation + (Math.Min(k + 1, run.Risers) * run.Riser).Ft())).ToList()))
            .Concat(shape.Landings.Select(l => ("landing", Way: l.GetStairsPath().SelectMany(c => c.Tessellate()).Select(p => Up(p, l.BaseElevation)).ToList())));
        XYZ Up(XYZ p, double height) => new(p.X, p.Y, shape.Low + height + Stands.Ft());
        var doc = shape.Runs[0].Run.Document;
        foreach (var (part, way) in ways.Where(w => w.Way.Count > 1))
        {
            var pieces = way.Zip(way.Skip(1)).Where(p => p.First.DistanceTo(p.Second).Mm() > 1).Select(p => Line.CreateBound(p.First, p.Second)).ToList();
            foreach (var e in Near(doc, Bars, way))
                if (Plan.Bodies(e).Sum(body => pieces.Sum(piece => Within(body, piece))).Mm() > Edge) yield return new(0, e, part);
        }
    }

    /// <summary>How much of a line lies inside of a body, in feet.</summary>
    static double Within(Solid body, Line line)
    {
        try
        {
            var inside = body.IntersectWithCurve(line, null);
            return Enumerable.Range(0, inside.SegmentCount).Sum(i => inside.GetCurveSegment(i).Length);
        }
        // Not a closed body. The space over the steps is not measured under it either, and that is told.
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return 0; }
    }

    static FilteredElementCollector Near(Document doc, BuiltInCategory[] sorts, IReadOnlyCollection<XYZ> points)
    {
        // A line along an axis has a box without a thickness, and Revit takes such one for empty.
        var little = new XYZ(1, 1, 1) * 1.0.Ft();
        var around = new Outline(new XYZ(points.Min(p => p.X), points.Min(p => p.Y), points.Min(p => p.Z)) - little, new XYZ(points.Max(p => p.X), points.Max(p => p.Y), points.Max(p => p.Z)) + little);
        return new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter(sorts)).WhereElementIsNotElementType().WherePasses(new BoundingBoxIntersectsFilter(around));
    }

    /// <summary>One for a straight run, one over every step of a curved one.</summary>
    static IEnumerable<(Solid Space, Func<XYZ, double> Floor)> Spaces(Flight run, double low)
    {
        double first = low + run.Run.BaseElevation + run.Riser.Ft();
        if (run.Bend is null && run.Wound is null)
        {
            double climb = (run.Risers - 1) * run.Tread, width = run.Width - 2 * Edge;
            yield return Space(run.Start, climb, width, first, (run.Risers - 1) * run.Riser);
            if (run.Length - climb > 1) yield return Space(run.On(climb), run.Length - climb, width, first + ((run.Risers - 1) * run.Riser).Ft(), 0);
        }
        else
        {
            var edges = run.Edges(Edge);
            for (int k = 0; k < run.Treads; k++)
            {
                var (from, to, under, rise) = (edges[k], edges[k + 1], first + (k * run.Riser).Ft(), k < run.Risers - 1 ? run.Riser.Ft() : 0);
                var loop = Plan.Loop((run.Wound?.Treads[k] ?? [from.Left, from.Right, to.Right, to.Left]).Select(p => new XYZ(p.X, p.Y, under)).ToArray());
                yield return (GeometryCreationUtilities.CreateExtrusionGeometry([loop], XYZ.BasisZ, Most.Ft() + rise), p => under + Winding.Share(from, to, p) * rise);
            }
        }
    }

    static (Solid, Func<XYZ, double>) Space(Way from, double length, double width, double low, double rise)
    {
        XYZ P(double ahead, double up) => from.Off(ahead, -width / 2) + XYZ.BasisZ * (low + up.Ft());
        var side = Plan.Loop([P(0, 0), P(length, rise), P(length, rise + Most), P(0, Most)]);
        return (GeometryCreationUtilities.CreateExtrusionGeometry([side], from.Left, width.Ft()), p => low + (rise * from.To(p).Ahead / length).Ft());
    }

    static (Solid, Func<XYZ, double>)? Over(StairsLanding landing, double low)
    {
        if (StairShape.Outline(landing) is not { } corners) return null;
        double floor = low + landing.BaseElevation;
        var loop = Plan.Loop(corners.Select(p => new XYZ(p.X, p.Y, floor)).ToArray());
        var inner = CurveLoop.CreateViaOffset(loop, loop.IsCounterclockwise(XYZ.BasisZ) ? -Edge.Ft() : Edge.Ft(), XYZ.BasisZ);
        return (GeometryCreationUtilities.CreateExtrusionGeometry([inner], XYZ.BasisZ, Most.Ft()), _ => floor);
    }

    /// <summary>What gets into the space over a part of a stair. The part itself and its stringers count only when it goes over its own beginning.</summary>
    static IEnumerable<Headroom> Into(Element part, ICollection<ElementId> own, Solid space, Func<XYZ, double> floor, bool overlaps)
    {
        foreach (var e in Near(part.Document, Above, space.Edges.Cast<Edge>().Select(e => e.Evaluate(0)).ToList()))
        {
            bool itself = e.Id == part.Id || own.Contains(e.Id);
            if (itself && !overlaps) continue;
            var free = itself ? SolidUtils.CreateTransformed(space, Transform.CreateTranslation(XYZ.BasisZ * Itself.Ft())) : space;
            foreach (var body in Plan.Bodies(e))
            {
                Solid? common;
                try { common = BooleanOperationsUtils.ExecuteBooleanOperation(free, body, BooleanOperationsType.Intersect); }
                catch (Autodesk.Revit.Exceptions.InvalidOperationException) { common = null; }
                double? least = common is null || common.Volume.Mm() <= 1 ? null : Math.Max(0, common.Faces.Cast<Face>().SelectMany(f => f.Triangulate().Vertices).Min(p => p.Z - floor(p)).Mm());
                if (common is null || least >= (e is Wall ? Stands : 0)) yield return new(least, e);
            }
        }
    }
}
