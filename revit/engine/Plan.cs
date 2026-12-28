using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Shapes on the plan: what was asked, and what stands in the model. Coordinates are millimetres.</summary>
static class Plan
{
    public static JsonArray Point(XYZ p) => new(p.X.Mm(), p.Y.Mm());
    public static XYZ Down(XYZ p) => new(p.X, p.Y, 0);
    public static JsonArray Contour(IEnumerable<XYZ> corners) => new(corners.Select(p => (JsonNode)Point(p)).ToArray());
    public static XYZ At((double X, double Y) p, double z = 0) => new(p.X.Ft(), p.Y.Ft(), z);
    public static XYZ[] Points(JsonNode? contour) => contour!.AsArray().Select(p => At((p![0]!.GetValue<double>(), p[1]!.GetValue<double>()))).ToArray();

    public static bool Near(XYZ a, XYZ b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2)).Mm() <= Sheet.LengthTolerance;

    /// <summary>The point between these two that is nearest to the third one.</summary>
    public static XYZ Nearest(XYZ from, XYZ to, XYZ p) => (to - from) is var way && way.GetLength() is var length && length < 1e-9 ? from : from + way / length * Math.Clamp((p - from).DotProduct(way / length), 0, length);

    /// <summary>The asked corners, refused when they do not make a simple outline with a real turn at every corner.</summary>
    public static XYZ[] Outline(Args args, double z = 0, string name = "contour_mm")
    {
        var (p, at) = (args.Corners(name, z), args.Where(name));
        int n = p.Length;
        for (int i = 0; i < n; i++)
        {
            XYZ a = p[i], b = p[(i + 1) % n], c = p[(i + 2) % n];
            if (a.DistanceTo(b).Mm() < 1) throw new Refusal("bad_args", $"Contour corners {i + 1} and {(i + 1) % n + 1} coincide (the closing corner need not be repeated)", at);
            if (Straight(a, b, c)) throw new Refusal("bad_args", $"Contour corner {(i + 1) % n + 1} lies on the straight line between its neighbors, remove it", at);
            for (int j = i + 2; j < n; j++)
                if ((j + 1) % n != i && Line.CreateBound(a, b).Intersect(Line.CreateBound(p[j], p[(j + 1) % n])) == SetComparisonResult.Overlap)
                    throw new Refusal("bad_args", "The contour sides intersect", at);
        }
        return p;
    }

    /// <summary>The second lies on the way from the first to the third, seen from above.</summary>
    public static bool Straight(XYZ a, XYZ b, XYZ c)
    {
        XYZ u = new(c.X - a.X, c.Y - a.Y, 0), v = new(b.X - a.X, b.Y - a.Y, 0);
        double length = u.GetLength();
        return length > 0 && (Math.Abs(u.X * v.Y - u.Y * v.X) / length).Mm() <= Sheet.LengthTolerance && u.DotProduct(v) > 0 && u.DotProduct(v) < length * length;
    }

    public static CurveLoop Loop(XYZ[] p) => CurveLoop.Create(Sides(p).ToList());

    public static CurveArray Array(XYZ[] p) => Array(Sides(p));
    public static CurveArray Array(IEnumerable<Curve> sides)
    {
        var curves = new CurveArray();
        foreach (var side in sides) curves.Append(side);
        return curves;
    }

    static IEnumerable<Curve> Sides(XYZ[] p) => p.Select((a, i) => (Curve)Line.CreateBound(a, p[(i + 1) % p.Length]));

    /// <summary>Curves that lie in any order, put one after another into closed loops.</summary>
    public static List<List<Curve>> Chains(IEnumerable<Curve> curves)
    {
        var (rest, loops) = (curves.ToList(), new List<List<Curve>>());
        while (rest.Count > 0)
        {
            var loop = new List<Curve> { rest[0] };
            rest.RemoveAt(0);
            // A whole circle has no ends.
            while (loop[0].IsBound && loop[^1].GetEndPoint(1) is var at && !Near(at, loop[0].GetEndPoint(0)))
            {
                int next = rest.FindIndex(c => c.IsBound && (Near(c.GetEndPoint(0), at) || Near(c.GetEndPoint(1), at)));
                if (next < 0) throw new Refusal("not_supported", "The contour is not closed");
                loop.Add(Near(rest[next].GetEndPoint(0), at) ? rest[next] : rest[next].CreateReversed());
                rest.RemoveAt(next);
            }
            loops.Add(loop);
        }
        return loops;
    }

    /// <summary>Corners of a closed chain of straight edges, split sides put together again.</summary>
    public static List<XYZ> Corners(IEnumerable<Curve> loop) => Turns(loop.Select(c => c is Line ? c.GetEndPoint(0) : throw Curved()));

    public static Refusal Curved() => new("not_supported", "The contour is not made of straight segments");

    /// <summary>The points of an outline without those where it does not turn.</summary>
    public static List<XYZ> Turns(IEnumerable<XYZ> outline)
    {
        var p = outline.ToList();
        // Without one of them another may be in line, so this goes on until a whole round changes nothing.
        for (int i = 0, kept = 0; p.Count > 3 && kept < p.Count; i++, kept++)
        {
            i %= p.Count;
            XYZ before = p[(i + p.Count - 1) % p.Count];
            if (!Near(before, p[i]) && !Straight(before, p[i], p[(i + 1) % p.Count])) continue;
            p.RemoveAt(i);
            (i, kept) = (i - 1, -1);
        }
        return p;
    }

    /// <summary>The loops of a flat face, the outer one first.</summary>
    public static List<List<XYZ>> Loops(PlanarFace face) => face.GetEdgesAsCurveLoops().Select(l => Corners(l)).OrderByDescending(Area).ToList();

    /// <summary>The outline around faces lying side by side, then the holes, with the heights of the corners.</summary>
    public static List<List<XYZ>> Rims(IReadOnlyList<PlanarFace> faces)
    {
        if (faces.Count == 1) return Loops(faces[0]);
        var loops = Chains(Rim(faces)).Select(Corners).OrderByDescending(Area).ToList();
        return loops.Skip(1).All(l => Holds(loops[0], l[0])) ? loops : throw Scattered();
    }

    /// <summary>The same with arcs too, on the plane of the plan.</summary>
    public static List<Figure> Shapes(IEnumerable<PlanarFace> faces) => Pieces(faces) is [var one] ? one : throw Scattered();

    /// <summary>The same where there may be several apart from each other: every outline with its holes, the greatest first.</summary>
    public static List<List<Figure>> Pieces(IEnumerable<PlanarFace> faces)
    {
        var all = Figure.Drawn(Rim(faces).Select(c => Flat(c)), Transform.Identity).OrderByDescending(f => f.Area).ToList();
        int Around(Figure f) => all.Count(o => o != f && o.Holds(f));
        return all.Where(f => Around(f) % 2 == 0).Select(f => (List<Figure>)[f, .. all.Where(h => f.Holds(h) && Around(h) == Around(f) + 1)]).ToList();
    }

    /// <summary>The two have an edge in common.</summary>
    public static bool Adjoin(PlanarFace a, PlanarFace b) => Rim([a, b]).Count() < Rim([a]).Count() + Rim([b]).Count();

    static Refusal Scattered() => new("not_supported", "The slab consists of several separate pieces");

    /// <summary>The edges that only one of the faces has. The others lie between two of them.</summary>
    static IEnumerable<Curve> Rim(IEnumerable<PlanarFace> faces)
    {
        static (double, double, double) Spot(XYZ p) => (Math.Round(p.X, 5), Math.Round(p.Y, 5), Math.Round(p.Z, 5));
        static object Place(Edge e)
        {
            var (a, b) = (Spot(e.Evaluate(0)), Spot(e.Evaluate(1)));
            return (Spot(e.Evaluate(0.5)), a.CompareTo(b) < 0 ? (a, b) : (b, a));
        }
        return faces.SelectMany(f => f.EdgeLoops.Cast<EdgeArray>()).SelectMany(l => l.Cast<Edge>()).GroupBy(Place).Where(g => g.Count() == 1).Select(g => g.First().AsCurve());
    }

    /// <summary>A side of an outline as it is seen from above. On a slope an arc is no arc in space, but on the plan it is.</summary>
    /// <param name="way">Where every point of it goes first.</param>
    public static Curve Flat(Curve c, Func<XYZ, XYZ>? way = null)
    {
        // A whole circle has no ends, and it lies level.
        if (c is Arc { IsBound: false } round) return c.CreateTransformed(Transform.CreateTranslation(-XYZ.BasisZ * round.Center.Z));
        if (c.IsBound)
        {
            XYZ At(double t) => c.Evaluate(t, true) is var p ? Down(way is null ? p : way(p)) : p;
            var (from, middle, to) = (At(0), At(0.5), At(1));
            var flat = c is Line || Straight(from, middle, to) ? (Curve)Line.CreateBound(from, to) : Arc.Create(from, to, middle);
            if (new[] { 0.25, 0.75 }.All(t => flat.Distance(At(t)).Mm() <= Sheet.LengthTolerance)) return flat;
        }
        throw new Refusal("not_supported", "The contour has a line that is neither straight nor a circular arc");
    }

    /// <summary>Two sides of outlines lie on each other, seen from above, whichever way they go.</summary>
    public static bool Same(Curve a, Curve b) => a.IsBound && b.IsBound && Same([a.GetEndPoint(0), a.GetEndPoint(1)], [b.GetEndPoint(0), b.GetEndPoint(1)]) && Near(a.Evaluate(0.5, true), b.Evaluate(0.5, true));

    public static double Area(List<XYZ> p) => Math.Abs(p.Select((a, i) => a.X * p[(i + 1) % p.Count].Y - p[(i + 1) % p.Count].X * a.Y).Sum()) / 2;

    public static bool Same(IReadOnlyList<XYZ> a, IReadOnlyList<XYZ> b) => a.Count == b.Count && a.All(p => b.Any(q => Near(p, q)));

    /// <summary>True when the point lies on the segment, seen from above.</summary>
    public static bool On(XYZ p, XYZ a, XYZ b)
    {
        XYZ u = new(b.X - a.X, b.Y - a.Y, 0), v = new(p.X - a.X, p.Y - a.Y, 0);
        double t = Math.Max(0, Math.Min(1, u.DotProduct(v) / u.DotProduct(u)));
        return (v - u * t).GetLength().Mm() <= Sheet.LengthTolerance;
    }

    public static bool Holds(IReadOnlyList<XYZ> outline, XYZ p)
    {
        bool inside = false;
        for (int i = 0, j = outline.Count - 1; i < outline.Count; j = i++)
        {
            XYZ a = outline[i], b = outline[j];
            if (On(p, a, b)) return false;
            if (a.Y > p.Y != b.Y > p.Y && p.X < a.X + (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y)) inside = !inside;
        }
        return inside;
    }

    /// <summary>The place is on a slab with this outline and these holes, or on its edge.</summary>
    public static bool Covers(IReadOnlyList<XYZ> outline, IEnumerable<IReadOnlyList<XYZ>> holes, XYZ p) =>
        (Holds(outline, p) || Enumerable.Range(0, outline.Count).Any(i => On(p, outline[i], outline[(i + 1) % outline.Count]))) && !holes.Any(h => Holds(h, p));

    /// <summary>Two lines cross between their ends, seen from above.</summary>
    public static bool Cross(XYZ a, XYZ b, XYZ c, XYZ d)
    {
        static double Side(XYZ p, XYZ q, XYZ r) => (q.X - p.X) * (r.Y - p.Y) - (q.Y - p.Y) * (r.X - p.X);
        return Side(a, b, c) * Side(a, b, d) < 0 && Side(c, d, a) * Side(c, d, b) < 0;
    }

    static bool Crossing(IReadOnlyList<XYZ> a, IReadOnlyList<XYZ> b) => Enumerable.Range(0, a.Count).Any(i => Enumerable.Range(0, b.Count).Any(j =>
        Flat(a[i], a[(i + 1) % a.Count]).Intersect(Flat(b[j], b[(j + 1) % b.Count])) != SetComparisonResult.Disjoint));
    static Line Flat(XYZ a, XYZ b) => Line.CreateBound(new XYZ(a.X, a.Y, 0), new XYZ(b.X, b.Y, 0));

    /// <summary>The first outline lies strictly inside the second one.</summary>
    public static bool Within(IReadOnlyList<XYZ> inner, IReadOnlyList<XYZ> outer) => inner.All(p => Holds(outer, p)) && !Crossing(inner, outer);
    /// <summary>Two outlines neither touch nor cover each other.</summary>
    public static bool Apart(IReadOnlyList<XYZ> a, IReadOnlyList<XYZ> b) => !Crossing(a, b) && !Holds(b, a[0]) && !Holds(a, b[0]);

    /// <param name="named">With references, by which something else can be tied to its faces and edges.</param>
    public static IEnumerable<Solid> Solids(Element e, bool named = false) => e.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine, ComputeReferences = named })?.OfType<Solid>().Where(s => s.Faces.Size > 0) ?? [];
    public static IEnumerable<Face> Faces(Element e, bool named = false) => Solids(e, named).SelectMany(s => s.Faces.Cast<Face>());

    /// <summary>The heights of the faces of an element on the vertical line through the point, in feet, between the two given.</summary>
    public static IEnumerable<double> Heights(Element e, XYZ p, double low = -1e4, double high = 1e4) => Heights(Bodies(e), p, low, high);
    public static IEnumerable<double> Heights(IEnumerable<Solid> bodies, XYZ p, double low = -1e4, double high = 1e4)
    {
        var line = Line.CreateBound(new(p.X, p.Y, low), new(p.X, p.Y, high));
        foreach (var face in bodies.SelectMany(s => s.Faces.Cast<Face>()))
            if (face.Intersect(line, out var hits) == SetComparisonResult.Overlap)
                foreach (IntersectionResult hit in hits) yield return hit.XYZPoint.Z;
    }

    /// <summary>All solids, those inside of instances too: an assembled stair and a family are put together of them.</summary>
    public static IEnumerable<Solid> Bodies(Element e) => Bodies(e, false);
    public static IEnumerable<Solid> Bodies(Element e, bool named)
    {
        static IEnumerable<Solid> Walk(GeometryElement? g) => g is null ? [] : g.SelectMany(x => x switch { Solid s => [s], GeometryInstance i => Walk(i.GetInstanceGeometry()), _ => Enumerable.Empty<Solid>() });
        return Walk(e.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine, ComputeReferences = named })).Where(s => s.Faces.Size > 0);
    }
}
