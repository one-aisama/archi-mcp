using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// Where in a room a floor has something to lie on: over a slab, and not over the well of a stair, a shaft or another hole
/// in it. It is worked out from the bodies that stand there, in this file and in linked ones, so it does not matter who has
/// made the hole and how. A ceiling hangs under a slab in the same way, but it hides the holes there and goes round those
/// only that a stair comes through. Where no slab is near nothing is known, and the whole room will do.
/// </summary>
sealed class Bearing
{
    /// <summary>A gap up to twice as wide is a joint between slabs, and the finish lies over it.</summary>
    static readonly double Joint = 15.0.Ft();
    /// <summary>What is narrower is no hole to go round, and no floor to lay.</summary>
    static readonly double Narrow = 50.0.Ft();
    /// <summary>So far from a raised floor or a hung ceiling its slab may be. The next storey is farther.</summary>
    static readonly double Far = 1200.0.Ft();
    /// <summary>Slabs of one storey lie no more than so much higher or lower than each other.</summary>
    static readonly double Step = 200.0.Ft();
    /// <summary>No step of a stair is higher.</summary>
    static readonly double Riser = 300.0.Ft();
    /// <summary>What may stand in a gap of a slab level with it, so that there is no hole.</summary>
    static readonly BuiltInCategory[] Fillings =
        [BuiltInCategory.OST_StructuralFraming, BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_Columns, BuiltInCategory.OST_Walls, BuiltInCategory.OST_StairsLandings];

    readonly Work work;
    readonly Ground ground;
    /// <summary>1 for a floor: it lies on what looks up. -1 for a ceiling.</summary>
    readonly int up;
    readonly ElementId type;
    readonly List<Figure> outline;
    /// <summary>The room from the zero height a foot up.</summary>
    readonly Solid room;

    /// <summary>What the finish may cover: outlines apart from each other, each with its holes. None when it has nothing to lie on.</summary>
    public readonly List<List<Figure>> Parts;
    /// <summary>What it goes round, the greatest first. A shaft that cuts it by itself is there too, but not in the outlines.</summary>
    public readonly List<Figure> Gaps = [];
    /// <summary>What it covers when all is done, square feet.</summary>
    public readonly double Area;
    /// <summary>Of the room, square feet, what no slab lies under where too little of one is there to tell a hole by. It is covered.</summary>
    public readonly double Doubt;

    /// <param name="outline">Of the room, with the holes in it.</param>
    /// <param name="type">Of the finish itself: what lies there already is no slab for it.</param>
    /// <param name="low">Its lower and its upper side, feet.</param>
    public Bearing(Work work, Ground ground, List<Figure> outline, ElementId type, double low, double high, bool ceiling)
    {
        (this.work, this.ground, this.type, this.outline, up) = (work, ground, type, outline, ceiling ? -1 : 1);
        (Parts, room, Area) = ([outline], Prism(outline, 0, 1), ground.Area);
        var (face, from, to) = ceiling ? (high, low - 100.0.Ft(), high + Far) : (low, low - Far, high + 100.0.Ft());
        double In(List<Figure> piece) => Worked(room, Prism(piece), BooleanOperationsType.Intersect)?.Volume ?? 0;
        var slabs = Near([BuiltInCategory.OST_Floors, BuiltInCategory.OST_StructuralFoundation], from, to, null, sides =>
        {
            var there = sides.Where(s => s.Height > from && s.Height < to).ToList();
            var pieces = Seen(there.Select(s => s.Face).ToList()).Where(p => Close(p[0])).Select(p => (List<Figure>)[p[0], .. p.Skip(1).Where(Close)]).ToList();
            return (Height: there.Count > 0 ? there.MaxBy(s => s.Face.Area).Height : 0, Pieces: pieces, Within: pieces.Sum(In), Around: pieces.Sum(p => In([p[0]])));
        }).ToList();
        // It lies on the nearest one that is more than an edge here, or has a hole here.
        if (slabs.Where(s => s.Around > 0.02 * room.Volume).Select(s => (double?)s.Height).MinBy(h => Math.Abs(h!.Value - face)) is not { } level) return;
        slabs.RemoveAll(s => Math.Abs(s.Height - level) > Step);
        var covers = slabs.Where(s => s.Within > 0).SelectMany(s => s.Pieces).ToList();

        List<List<Figure>> gaps;
        try { gaps = Open(covers, level, Joint); }
        // An outline with steps smaller than a joint is not led aside.
        catch (Refusal) { gaps = Open(covers, level, 0); }
        if (ceiling && gaps.Count > 0)
        {
            // It comes through where it has an edge in the gap as high as the ceiling, but for a riser. Middles count too: a flight may be just as wide as its well.
            var edges = Found([BuiltInCategory.OST_Stairs], low, high).SelectMany(b => b).SelectMany(b => b.Edges.Cast<Edge>()).SelectMany(e => new[] { e.Evaluate(0), e.Evaluate(0.5), e.Evaluate(1) })
                .Where(p => p.Z > low - Riser).ToList();
            gaps = gaps.Where(g => edges.Any(p => g[0].Holds(p.X, p.Y) && !g.Skip(1).Any(h => h.Holds(p.X, p.Y)))).ToList();
        }
        // In a model without slabs something small may still lie in the room, a podium or the edge of a porch, and the rest is no hole then.
        else if (1 - gaps.Sum(In) / room.Volume is var held && (held < 0.1 || held < 0.5 && !covers.Any(p => p[0].Left < ground.Min.X - Narrow || p[0].Right > ground.Max.X + Narrow || p[0].Low < ground.Min.Y - Narrow || p[0].High > ground.Max.Y + Narrow)))
        {
            var holes = slabs.SelectMany(s => s.Pieces).SelectMany(p => p.Skip(1)).Select(h => Prism([h])).ToList();
            var sure = gaps.Where(g => holes.Sum(h => Worked(Prism(g, 0, 1), h, BooleanOperationsType.Intersect)?.Volume ?? 0) > 0.9 * Size(g)).ToList();
            Doubt = held > 0.02 ? gaps.Except(sure).Sum(In) : 0;
            gaps = sure;
        }
        if (gaps.Count == 0) return;

        var shafts = Shafts(low, high);
        var around = new List<List<Figure>>();
        double cut = 0;
        foreach (var gap in gaps)
        {
            if (Worked(room, Prism(gap), BooleanOperationsType.Intersect) is not { } inside) continue;
            Gaps.AddRange(Outlines(inside).Select(p => p[0]));
            // Revit cuts a shaft through whatever is laid across it, and goes on doing so when the shaft is moved.
            if (shafts.Any(s => Worked(inside, s, BooleanOperationsType.Difference) is not { } rest || rest.Volume < 0.01 * inside.Volume)) cut += inside.Volume;
            else around.Add(gap);
        }
        Gaps.Sort((a, b) => b.Area.CompareTo(a.Area));
        // Not on a column that stands in the hole.
        if (around.Count > 0) Parts = Without(around).Where(p => covers.Any(c => Worked(Prism(p, 0, 1), Prism(c), BooleanOperationsType.Intersect) is not null)).OrderByDescending(Size).ToList();
        Area = Math.Max(0, Parts.Sum(Size) - cut);
        if (Area < 0.01 * ground.Area) (Parts, Area) = ([], 0);
    }

    /// <summary>The room without these, and without the strips beside them that are too narrow to lay anything on.</summary>
    List<List<Figure>> Without(List<List<Figure>> gaps)
    {
        // Everything is led so far that such strips close, and what is left is led back.
        foreach (var by in new[] { Narrow / 2, 0 })
            try
            {
                var left = Led(outline, -by, 0, 1);
                foreach (var gap in gaps) if (left is not null) left = Worked(left, Led(gap, by)!, BooleanOperationsType.Difference);
                return left is null ? [] : Outlines(left).Select(p => Grown(p, by)).Where(p => Width(p) > Narrow / 2).ToList();
            }
            // A niche of the room that is as narrow is not led.
            catch (Refusal) when (by > 0) { }
        return [];
    }

    /// <summary>What of the room no slab and nothing level with it lies under.</summary>
    /// <param name="joint">How far everything is drawn wider before it is looked at, so that joints close; the gaps get their real edges back.</param>
    List<List<Figure>> Open(List<List<Figure>> covers, double level, double joint)
    {
        Solid? left = room;
        foreach (var piece in covers) if (left is not null) left = Worked(left, Led(piece, joint)!, BooleanOperationsType.Difference);
        if (left is null) return [];
        var fillings = Near(Fillings, level - 30.0.Ft(), level + 30.0.Ft(), level - up * 20.0.Ft(), sides => sides.Where(s => Math.Abs(s.Height - level) < 30.0.Ft()).SelectMany(s => Seen([s.Face])).ToList());
        foreach (var piece in fillings.SelectMany(f => f)) if (left is not null) left = Worked(left, Led(piece, joint)!, BooleanOperationsType.Difference);
        return left is null ? [] : Outlines(left).Where(p => Width(p) + 2 * joint > Narrow).Select(p => Grown(p, joint)).ToList();
    }

    /// <summary>Everything near the room, element by element, as bodies; what is linked, where it stands here.</summary>
    IEnumerable<List<Solid>> Found(BuiltInCategory[] categories, double low, double high)
    {
        var links = new FilteredElementCollector(work.Doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>().Select(l => (Doc: l.GetLinkDocument(), Place: (Transform?)l.GetTotalTransform())).Where(l => l.Doc is not null);
        foreach (var (doc, place) in links.Prepend((Doc: work.Doc, Place: null)))
        {
            var (from, to) = (new XYZ(ground.Min.X, ground.Min.Y, low), new XYZ(ground.Max.X, ground.Max.Y, high));
            if (place is not null) (from, to) = Query.Around(place.Inverse, from, to);
            foreach (var e in new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter(categories)).WhereElementIsNotElementType().WherePasses(new BoundingBoxIntersectsFilter(new Outline(from, to))))
            {
                // Footings are of the same category as slabs on the ground, and what lies between them is no hole.
                if (place is null && (!work.Stage.Has(e) || e.GetTypeId() == type) || e.Category?.BuiltInCategory == BuiltInCategory.OST_StructuralFoundation && e is not Floor) continue;
                yield return Bodies.Of(e).Select(b => place is null ? b : SolidUtils.CreateTransformed(b, place)).ToList();
            }
        }
    }

    /// <summary>Looks at all that: at its sides that look the way of the slab, with their heights.</summary>
    /// <param name="cut">Also at what is seen where a level plane goes through it at this height: a column does not end at the slab.</param>
    IEnumerable<T> Near<T>(BuiltInCategory[] categories, double low, double high, double? cut, Func<List<(PlanarFace Face, double Height)>, T> look)
    {
        foreach (var bodies in Found(categories, low, high))
        {
            var sides = bodies.SelectMany(b => b.Faces.OfType<PlanarFace>()).Where(f => f.FaceNormal.Z * up > 0.5).Select(f => (f, f.Evaluate((f.GetBoundingBox().Min + f.GetBoundingBox().Max) / 2).Z)).ToList();
            if (cut is { } at)
            {
                using var plane = Plane.CreateByNormalAndOrigin(-XYZ.BasisZ, XYZ.BasisZ * at);
                var halves = bodies.Select(b => BooleanOperationsUtils.CutWithHalfSpace(b, plane)).Where(b => b is not null).ToList();
                sides.AddRange(halves.SelectMany(b => b.Faces.OfType<PlanarFace>()).Where(f => f.FaceNormal.Z > 1 - 1e-9 && Math.Abs(f.Origin.Z - at) < 1e-4).Select(f => (f, at)));
                bodies.AddRange(halves);
            }
            var seen = look(sides);
            GC.KeepAlive(bodies);
            yield return seen;
        }
    }

    /// <summary>Shafts that go through all the thickness of the finish.</summary>
    List<Solid> Shafts(double low, double high) => new FilteredElementCollector(work.Doc).OfCategory(BuiltInCategory.OST_ShaftOpening).OfClass(typeof(Opening)).WherePasses(ground.Near(low, high)).Cast<Opening>().Where(work.Stage.Has)
        .Where(s => s.get_BoundingBox(null) is var box && box.Min.Z < low + 1.0.Ft() && box.Max.Z > high - 1.0.Ft()).Select(s => Cut.Shape(s)).OfType<Figure>().Select(f => Prism([f])).ToList();

    /// <summary>
    /// Faces seen from above: outlines with their holes. An edge that is neither straight nor an arc is followed by short straight ones. Faces at different heights
    /// have edges one over the other, and an outline put together of them may run back along itself: its area is right, but no body stands on it. Then they stay apart.
    /// </summary>
    static List<List<Figure>> Seen(List<PlanarFace> faces)
    {
        double area = faces.Sum(f => f.Area * Math.Abs(f.FaceNormal.Z));
        try { if (Plan.Pieces(faces) is var whole && Math.Abs(whole.Sum(Size) - area) < 0.001 * area + 0.001 && whole.All(p => Prism(p).Volume > 0)) return whole; }
        catch (Refusal) { }
        return faces is [var one] ? [one.GetEdgesAsCurveLoops().Select(l => Figure.Of(Plan.Turns(l.SelectMany(c => c.Tessellate().SkipLast(1)).Select(Plan.Down)))).OrderByDescending(o => o.Area).ToList()] : faces.SelectMany(f => Seen([f])).ToList();
    }

    /// <summary>An upright body over an outline with its holes. What is taken from the room is longer than the room, both ways.</summary>
    static Solid Prism(List<Figure> piece, double from = -1, double to = 2)
    {
        var loops = piece.Select(f => CurveLoop.CreateViaTransform(f.Loop(), Transform.CreateTranslation(XYZ.BasisZ * from))).ToList();
        try { return GeometryCreationUtilities.CreateExtrusionGeometry(loops, XYZ.BasisZ, to - from); }
        catch (Autodesk.Revit.Exceptions.ArgumentException) { throw Lost(); }
    }

    static Refusal Lost() => new("not_supported", "Revit could not compute where the floor of the room ends");

    /// <summary>What such bodies stand on. Crumbs left where edges nearly meet are nothing.</summary>
    static List<List<Figure>> Outlines(Solid prisms)
    {
        var bodies = SolidUtils.SplitVolumes(prisms).Where(b => b.Volume > 0.02).ToList();
        var found = bodies.SelectMany(b => Plan.Pieces(b.Faces.OfType<PlanarFace>().Where(f => f.FaceNormal.Z < -0.5))).ToList();
        GC.KeepAlive(bodies);
        return found;
    }

    bool Close(Figure f) => f.Left < ground.Max.X && f.Right > ground.Min.X && f.Low < ground.Max.Y && f.High > ground.Min.Y;
    static double Size(List<Figure> piece) => piece[0].Area - piece.Skip(1).Sum(h => h.Area);
    /// <summary>Of a long strip it is its width, of a square half of its side.</summary>
    static double Width(List<Figure> piece) => 2 * Size(piece) / piece.SelectMany(f => f.Sides).Sum(c => c.Length);

    /// <summary>The outline led outwards and its holes made smaller by as much: those that vanish were joints.</summary>
    static List<Figure> Grown(List<Figure> piece, double by) => by == 0 ? piece : [piece[0].Led(-by), .. piece.Skip(1).Where(h => Width([h]) > 2.2 * by).Select(h => h.Led(by))];

    /// <summary>The same as a body, with a minus the outline led inwards: then its holes may run together.</summary>
    static Solid? Led(List<Figure> piece, double by, double from = -1, double to = 2)
    {
        if (by >= 0) return Prism(Grown(piece, by), from, to);
        Solid? body = Prism([piece[0].Led(-by)], from, to);
        foreach (var hole in piece.Skip(1)) if (body is not null) body = Worked(body, Prism([hole.Led(by)], from - 1, to + 1), BooleanOperationsType.Difference);
        return body;
    }

    /// <summary>What two bodies share, or the first without the second; null when nothing is left. Where their sides nearly lie on each other Revit may fail: then the second one is taken a hair aside.</summary>
    static Solid? Worked(Solid first, Solid second, BooleanOperationsType how)
    {
        foreach (var aside in new[] { 0, 0.05, -0.08 })
            try
            {
                var there = aside == 0 ? second : SolidUtils.CreateTransformed(second, Transform.CreateTranslation(new XYZ(aside.Ft(), 0.7 * aside.Ft(), 0)));
                return BooleanOperationsUtils.ExecuteBooleanOperation(first, there, how) is { Volume: > 1e-4 } left ? left : null;
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException) { }
        throw Lost();
    }
}
