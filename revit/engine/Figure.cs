using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// A closed line of straight sides and arcs on a flat thing: the outline of a wall with a gable, a hole of any shape in it.
/// It is kept in feet on the plane of X and Y; for a wall X goes along it and Y goes up. A corner is told as [x, y], or as
/// [x, y, bulge] when the side from it to the next corner is an arc: how far the middle of that side stands out of the
/// figure from the straight line between the corners, a minus means into it.
/// </summary>
sealed class Figure
{
    /// <summary>For the title of a field that takes such an outline.</summary>
    public const string Arcs = "A third number of a corner: the side to the next corner runs as an arc whose middle departs from the straight line by that many mm outward, minus means inward. A circle is four corners on its axes, each with 0.29289 of the radius";

    /// <summary>One after another, the figure on the left of each.</summary>
    public IReadOnlyList<Curve> Sides { get; }

    Figure(List<Curve> sides) => Sides = Turn(sides) > 0 ? sides : sides.AsEnumerable().Reverse().Select(c => c.CreateReversed()).ToList();

    public double Area => Turn(Sides);
    public List<XYZ> Corners => Sides.Select(c => c.GetEndPoint(0)).ToList();
    public bool HasArcs => Sides.Any(c => c is Arc);
    /// <summary>The corners, where only straight sides will do.</summary>
    public List<XYZ> Straight => HasArcs ? throw Plan.Curved() : Corners;
    public CurveLoop Loop() => CurveLoop.Create(Sides.ToList());

    public double Left => Edge(p => -p.X) * -1;
    public double Right => Edge(p => p.X);
    public double Low => Edge(p => -p.Y) * -1;
    public double High => Edge(p => p.Y);
    double Edge(Func<XYZ, double> of) => Sides.Max(c => WallShape.Furthest(c, of));

    /// <summary>What was asked, refused when it is no simple figure with a real turn at every corner.</summary>
    /// <param name="up">Added to every height, feet.</param>
    public static Figure Asked(Args a, double up, string name = "contour_mm") => Asked(a.Rows(name), up, a.Where(name));
    /// <param name="corners">[x, y] or [x, y, bulge] of each, millimetres.</param>
    public static Figure Asked(IReadOnlyList<double[]> corners, double up, string at)
    {
        Refusal No(string why) => new("bad_args", why, at);
        int n = corners.Count;
        var p = corners.Select(c => new XYZ(c[0].Ft(), c[1].Ft() + up, 0)).ToList();
        var bulge = corners.Select(c => c.Length > 2 && Math.Abs(c[2]) > Sheet.LengthTolerance ? c[2].Ft() : 0).ToList();
        for (int i = 0; i < n; i++)
        {
            int next = (i + 1) % n;
            if (p[i].DistanceTo(p[next]).Mm() < 1) throw No($"Contour corners {i + 1} and {next + 1} coincide (the closing corner need not be repeated)");
            if (bulge[i] == 0 && bulge[next] == 0 && Plan.Straight(p[i], p[next], p[(i + 2) % n])) throw No($"Contour corner {next + 1} lies on the straight line between its neighbors, remove it");
        }
        // The straight lines between the corners tell which side is out.
        double turn = Enumerable.Range(0, n).Sum(i => Cross(p[i], p[(i + 1) % n]));
        if (Math.Abs(turn) < 1e-9) throw No("The contour corners lie on one straight line");
        var sides = Enumerable.Range(0, n).Select(i => Side(p[i], p[(i + 1) % n], bulge[i] * Math.Sign(turn))).ToList();
        for (int i = 0; i < n; i++)
            for (int j = i + 1; j < n; j++)
                if (Meet(sides[i], sides[j]).Any(q => !(j == i + 1 && Same(q, p[j]) || i == 0 && j == n - 1 && Same(q, p[0])))) throw No($"Contour sides {i + 1} and {j + 1} intersect or touch");
        return new(sides);
    }

    /// <summary>What is drawn on a plane, given by the way from it to the plane of the figure. Split sides are put together again, so are a circle and half circles cut into quarters.</summary>
    public static List<Figure> Drawn(IEnumerable<Curve> lines, Transform flat)
    {
        if (lines.FirstOrDefault(c => c is not (Line or Arc)) is { } odd) throw new Refusal("not_supported", $"The contour has a line that is neither straight nor a circular arc ({odd.GetType().Name})");
        return Plan.Chains(lines.Select(c => c.CreateTransformed(flat))).Select(chain =>
        {
            var sides = chain.SelectMany(c => c.IsBound ? [c] : Parts((Arc)c, 0, 2 * Math.PI, 4)).ToList();
            for (int i = 0; i < sides.Count && sides.Count > 3; i++)
                if ((sides[i], sides[(i + 1) % sides.Count]) is (Line a, Line b) && Plan.Straight(a.GetEndPoint(0), b.GetEndPoint(0), b.GetEndPoint(1)))
                {
                    sides[i] = Line.CreateBound(a.GetEndPoint(0), b.GetEndPoint(1));
                    sides.RemoveAt((i + 1) % sides.Count);
                    i = -1;
                }
            if (sides.Count < 3) sides = sides.SelectMany(c => c is Arc arc ? Parts(arc, arc.GetEndParameter(0), arc.GetEndParameter(1), 2) : [c]).ToList();
            return new Figure(sides);
        }).ToList();
    }

    public static Figure Of(IReadOnlyList<XYZ> corners) => new(corners.Select((p, i) => (Curve)Line.CreateBound(Plan.Down(p), Plan.Down(corners[(i + 1) % corners.Count]))).ToList());

    /// <summary>The asked holes in it, refused when one comes out of it or meets another.</summary>
    public List<Figure> Holes(Args a, double up)
    {
        var holes = new List<Figure>();
        foreach (var hole in a.List("holes"))
        {
            var cut = Asked(hole, up);
            if (!Holds(cut)) throw new Refusal("bad_args", "The hole goes beyond the edge or touches it. A cut from the edge is drawn in contour_mm", hole.Where("contour_mm"));
            if (holes.Any(h => !h.Apart(cut))) throw new Refusal("bad_args", "The holes overlap or touch each other", hole.Where("contour_mm"));
            holes.Add(cut);
        }
        return holes;
    }

    static IEnumerable<Curve> Parts(Arc arc, double from, double to, int count)
    {
        double step = (to - from) / count;
        return Enumerable.Range(0, count).Select(i => (Curve)Arc.Create(arc.Evaluate(from + i * step, false), arc.Evaluate(from + (i + 1) * step, false), arc.Evaluate(from + (i + 0.5) * step, false)));
    }

    /// <summary>
    /// The same with its upright ends in other places, and the sides that come to them longer or shorter along their own
    /// way. An end that is a corner or comes to a side that does not reach so far stays.
    /// </summary>
    public Figure Between(double left, double right)
    {
        var p = Sides.Select(c => c.GetEndPoint(0)).ToList();
        int n = p.Count;
        foreach (var (now, to) in new[] { (Left, left), (Right, right) })
        {
            bool Upright(int side) => Sides[side] is Line && Math.Abs(p[side].X - now).Mm() <= Sheet.LengthTolerance && Math.Abs(p[(side + 1) % n].X - now).Mm() <= Sheet.LengthTolerance;
            var moved = p.ToList();
            for (int i = 0; i < n; i++)
            {
                if (Upright(i) == Upright((i + n - 1) % n)) continue;
                if (Reach(Sides[Upright(i) ? (i + n - 1) % n : i], p[i], to) is not { } there) return this;
                moved[i] = there;
            }
            p = moved;
        }
        return new(Sides.Select((c, i) => c is Arc ? Arc.Create(p[i], p[(i + 1) % n], c.Evaluate(0.5, true)) : (Curve)Line.CreateBound(p[i], p[(i + 1) % n])).ToList());
    }

    /// <summary>Where a side that goes on past its end comes to this distance.</summary>
    static XYZ? Reach(Curve side, XYZ end, double x)
    {
        if (side is Line line) return new(x, end.Y + (x - end.X) * line.Direction.Y / line.Direction.X, 0);
        var (centre, radius) = (((Arc)side).Center, ((Arc)side).Radius);
        double high = radius * radius - (x - centre.X) * (x - centre.X);
        return high < 0 ? null : new(x, centre.Y + Math.Sqrt(high) * (end.Y < centre.Y ? -1 : 1), 0);
    }

    public static Figure Box(double left, double low, double right, double high) => new([Line.CreateBound(new(left, low, 0), new(right, low, 0)), Line.CreateBound(new(right, low, 0), new(right, high, 0)), Line.CreateBound(new(right, high, 0), new(left, high, 0)), Line.CreateBound(new(left, high, 0), new(left, low, 0))]);

    /// <summary>Corners from the lowest one, the leftmost of those, and on with the figure to the left.</summary>
    /// <param name="up">Taken from every height, feet.</param>
    public JsonArray Json(double up)
    {
        int first = Enumerable.Range(0, Sides.Count).OrderBy(i => Sides[i].GetEndPoint(0).Y.Mm()).ThenBy(i => Sides[i].GetEndPoint(0).X.Mm()).First();
        return Json([.. Sides.Skip(first), .. Sides.Take(first)], up);
    }

    /// <summary>The corners as these sides go, which may be the other way round.</summary>
    public static JsonArray Json(IReadOnlyList<Curve> sides, double up)
    {
        int turn = Math.Sign(Turn(sides));
        return new(sides.Select(c =>
        {
            var (from, to) = (c.GetEndPoint(0), c.GetEndPoint(1));
            var corner = new JsonArray(from.X.Mm(), (from.Y - up).Mm());
            if (c is Arc) corner.Add((JsonNode)(turn * Out(from, to).DotProduct(c.Evaluate(0.5, true) - (from + to) / 2)).Mm());
            return (JsonNode)corner;
        }).ToArray());
    }

    /// <summary>The sides begun and directed as the asked corners, so that values given per side keep their places. As they are when the corners are others.</summary>
    public IReadOnlyList<Curve> As(IReadOnlyList<XYZ> asked)
    {
        int n = Sides.Count;
        foreach (var way in new[] { Sides, Sides.Reverse().Select(c => c.CreateReversed()).ToList() })
            for (int s = 0; s < n && asked.Count == n; s++)
                if (Enumerable.Range(0, n).All(i => Same(asked[i], way[(s + i) % n].GetEndPoint(0)))) return [.. way.Skip(s), .. way.Take(s)];
        return Sides;
    }

    /// <summary>The same outline led so many feet into the figure, or out of it with a minus.</summary>
    public Figure Led(double inwards)
    {
        var none = new Refusal("bad_args", "With this offset from the contour nothing remains");
        try
        {
            // Revit leads it to the right of the way, and the figure is on the left.
            var led = new Figure(CurveLoop.CreateViaOffset(Loop(), -inwards, XYZ.BasisZ).ToList());
            return (inwards > 0 ? Holds(led) : led.Holds(this)) ? led : throw none;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { throw none; }
    }

    /// <summary>A plain rectangle with upright sides.</summary>
    public bool IsBox => Is(Box(Left, Low, Right, High));
    /// <summary>The same corners and arcs, from whichever of them it begins.</summary>
    public bool Is(Figure other) => Sides.Count == other.Sides.Count && Enumerable.Range(0, Sides.Count).Any(s => Enumerable.Range(0, Sides.Count).All(i =>
        Sides[i] is var a && other.Sides[(s + i) % Sides.Count] is var b && Same(a.GetEndPoint(0), b.GetEndPoint(0)) && Same(a.Evaluate(0.5, true), b.Evaluate(0.5, true))));

    public IEnumerable<Curve> On(Transform plane) => Sides.Select(c => c.CreateTransformed(plane));

    /// <summary>A place beside the middle of every side, so many millimetres into the figure.</summary>
    public IEnumerable<XYZ> Beside(double inwards) => Sides.Select(c => c.Evaluate(0.5, true) + XYZ.BasisZ.CrossProduct(c.ComputeDerivatives(0.5, true).BasisX.Normalize()) * inwards.Ft());

    /// <summary>The heights at which the outline is crossed at this place along it, from the lowest.</summary>
    public List<double> Heights(double x)
    {
        var upright = Line.CreateBound(new(x, Low - 1, 0), new(x, High + 1, 0));
        return Sides.SelectMany(c => Meet(upright, c)).Select(p => p.Y).Order().Aggregate(new List<double>(), (all, y) => { if (all.Count == 0 || (y - all[^1]).Mm() > 1e-3) all.Add(y); return all; });
    }

    /// <summary>The place is inside, not on the line.</summary>
    public bool Holds(double x, double y)
    {
        double free = Sides.Min(c => c.Distance(new(x, y, 0)));
        if (free.Mm() < 1e-3) return false;
        // Straight up from a place a little aside: just above the asked one there may be a corner.
        var up = Line.CreateBound(new(x + free * 0.37, y, 0), new(x + free * 0.37, Math.Max(High, y) + 1, 0));
        return Sides.Sum(c => Meet(up, c).Count) % 2 == 1;
    }

    /// <summary>A line cut everywhere it meets the others.</summary>
    public static IEnumerable<Curve> Cut(Curve line, IEnumerable<Curve> by)
    {
        double from = line.GetEndParameter(0), to = line.GetEndParameter(1), least = 0.5.Ft() / line.Length * (to - from);
        var cuts = by.SelectMany(c => Meet(line, c)).Select(p => line.Project(p).Parameter).Where(t => t > from + least && t < to - least).Append(to).Order();
        foreach (var t in cuts)
        {
            if (t - from < least) continue;
            var part = line.Clone();
            part.MakeBound(from, t);
            from = t;
            yield return part;
        }
    }

    /// <summary>The other one lies wholly inside, and the two do not touch.</summary>
    public bool Holds(Figure other) => other.Sides[0].GetEndPoint(0) is var p && Holds(p.X, p.Y) && !Touches(other);
    /// <summary>The two neither touch nor cover each other.</summary>
    public bool Apart(Figure other) => !Touches(other) && !Holds(other) && !other.Holds(this);
    bool Touches(Figure other) => Sides.Any(a => other.Sides.Any(b => Meet(a, b).Count > 0));

    static Curve Side(XYZ from, XYZ to, double bulge) => bulge == 0 ? Line.CreateBound(from, to) : Arc.Create(from, to, (from + to) / 2 + Out(from, to) * bulge);
    /// <summary>To the right of the way: there the outside is.</summary>
    static XYZ Out(XYZ from, XYZ to) => (to - from).Normalize() is var way ? new XYZ(way.Y, -way.X, 0) : XYZ.Zero;
    static bool Same(XYZ a, XYZ b) => a.DistanceTo(b).Mm() <= Sheet.LengthTolerance;
    static double Cross(XYZ a, XYZ b) => a.X * b.Y - a.Y * b.X;
    /// <summary>The area between the sides, below zero when they go clockwise.</summary>
    static double Turn(IEnumerable<Curve> sides) => sides.Sum(c =>
    {
        var (from, to) = (c.GetEndPoint(0), c.GetEndPoint(1));
        if (c is not Arc arc) return Cross(from, to) / 2;
        double angle = arc.Length / arc.Radius;
        return Cross(from, to) / 2 + Math.Sign(Out(from, to).DotProduct(c.Evaluate(0.5, true) - (from + to) / 2)) * arc.Radius * arc.Radius / 2 * (angle - Math.Sin(angle));
    });

    /// <summary>Points where two lines meet. Of two that lie on each other, the ends of the common part.</summary>
    static List<XYZ> Meet(Curve a, Curve b)
    {
        var met = a.Intersect(b, out var hits);
        if (met == SetComparisonResult.Disjoint) return [];
        if (met == SetComparisonResult.Overlap && hits is not null) return hits.Cast<IntersectionResult>().Select(h => h.XYZPoint).ToList();
        return new[] { a.GetEndPoint(0), a.GetEndPoint(1) }.Where(p => b.Distance(p).Mm() <= Sheet.LengthTolerance).Concat(new[] { b.GetEndPoint(0), b.GetEndPoint(1) }.Where(p => a.Distance(p).Mm() <= Sheet.LengthTolerance)).ToList();
    }
}
