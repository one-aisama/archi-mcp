using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>
/// The surface of a thing as triangles, of solids and of meshes alike, so that imported furniture counts too. What of it lies in a
/// given place is found without Revit: its own intersections of bodies are slow and sometimes fail.
/// </summary>
sealed class Surface
{
    /// <summary>Nine numbers of every triangle, in feet.</summary>
    readonly double[] points;
    public double[] Points => points;
    /// <summary>Made of solids only: then a place can be inside of it.</summary>
    readonly bool solid;
    public readonly XYZ Min, Max;
    public int Count => points.Length / 9;

    Surface(List<double> points, bool solid)
    {
        (this.points, this.solid) = ([.. points], solid);
        double[] low = [1e9, 1e9, 1e9], high = [-1e9, -1e9, -1e9];
        for (int i = 0; i < points.Count; i++) (low[i % 3], high[i % 3]) = (Math.Min(low[i % 3], points[i]), Math.Max(high[i % 3], points[i]));
        (Min, Max) = (new(low[0], low[1], low[2]), new(high[0], high[1], high[2]));
    }

    /// <summary>Null for what has no body: lines, rooms without a height, a curtain wall apart from its panels.</summary>
    public static Surface? Of(Element e, Transform? place = null) => Of(e.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine }), place, exact: e is StairsRun);

    /// <param name="lines">Take lines too, each as a triangle without a width.</param>
    /// <param name="exact">The underside of a spiral run is twisted: the triangles that Revit draws it with are some centimetres off.</param>
    /// <param name="but">What of it to leave out, by the material of a face and the style of its body.</param>
    public static Surface? Of(GeometryElement? all, Transform? place = null, bool lines = false, bool exact = false, Func<ElementId, ElementId, bool>? but = null)
    {
        List<double> points = [];
        var solid = true;
        void Take(Mesh? mesh, Transform? at)
        {
            if (mesh is null) return;
            var corners = mesh.Vertices.Select(p => at is null ? p : at.OfPoint(p)).ToList();
            // In a mirrored instance the corners go round the other way, and the side a triangle looks to is told by them.
            var back = at is { HasReflection: true };
            for (int i = 0; i < mesh.NumTriangles; i++)
                for (int k = 0; k < 3; k++)
                {
                    var p = corners[(int)mesh.get_Triangle(i).get_Index(back ? 2 - k : k)];
                    points.Add(p.X); points.Add(p.Y); points.Add(p.Z);
                }
        }
        void Draw(IList<XYZ> line, Transform? at)
        {
            solid = false;
            for (int i = 0; i + 1 < line.Count; i++)
                foreach (var p in new[] { line[i], line[i + 1], line[i + 1] }.Select(p => at is null ? p : at.OfPoint(p))) { points.Add(p.X); points.Add(p.Y); points.Add(p.Z); }
        }
        void Walk(GeometryElement? drawn, Transform? at)
        {
            foreach (var g in drawn ?? Enumerable.Empty<GeometryObject>())
                switch (g)
                {
                    case Solid s: foreach (Face face in s.Faces) if (but?.Invoke(face.MaterialElementId, s.GraphicsStyleId) != true) Take(exact ? face.Triangulate(1) : face.Triangulate(), at); break;
                    case Mesh m: solid = false; if (but?.Invoke(m.MaterialElementId, m.GraphicsStyleId) != true) Take(m, at); break;
                    case Curve { IsBound: true } c when lines: Draw(c.Tessellate(), at); break;
                    case PolyLine l when lines: Draw(l.GetCoordinates(), at); break;
                    // The geometry of a type is not copied for every instance.
                    case GeometryInstance i: Walk(i.GetSymbolGeometry(), at is null ? i.Transform : at.Multiply(i.Transform)); break;
                }
        }
        Walk(all, place is { IsIdentity: false } ? place : null);
        return points.Count == 0 ? null : new(points, solid);
    }

    /// <summary>The body of what has only a box.</summary>
    public static Surface Of(BoundingBoxXYZ box)
    {
        var p = Enumerable.Range(0, 8).Select(i => box.Transform.OfPoint(new((i & 1) == 0 ? box.Min.X : box.Max.X, (i & 2) == 0 ? box.Min.Y : box.Max.Y, (i & 4) == 0 ? box.Min.Z : box.Max.Z))).ToList();
        int[] corners = [0, 1, 3, 0, 3, 2, 4, 5, 7, 4, 7, 6, 0, 1, 5, 0, 5, 4, 2, 3, 7, 2, 7, 6, 0, 2, 6, 0, 6, 4, 1, 3, 7, 1, 7, 5];
        return new(corners.SelectMany(i => new[] { p[i].X, p[i].Y, p[i].Z }).ToList(), true);
    }

    /// <summary>The same in other coordinates.</summary>
    public Surface In(Transform place)
    {
        var moved = new List<double>(points.Length);
        for (int i = 0; i < points.Length; i += 3) { var p = place.OfPoint(new(points[i], points[i + 1], points[i + 2])); moved.Add(p.X); moved.Add(p.Y); moved.Add(p.Z); }
        return new(moved, solid);
    }

    /// <summary>How far the thing goes this way, as (least, greatest).</summary>
    public (double From, double To) Along(XYZ way)
    {
        var (from, to) = (double.MaxValue, double.MinValue);
        for (int i = 0; i < points.Length; i += 3)
            if (points[i] * way.X + points[i + 1] * way.Y + points[i + 2] * way.Z is var at) (from, to) = (Math.Min(from, at), Math.Max(to, at));
        return (from, to);
    }

    /// <summary>Which triangles may be over a cell of the plan: a truss has thousands of them, and is asked about thousands of places.</summary>
    List<int>[]? over;
    int cells;

    List<int> Over(double x, double y)
    {
        int At(double v, double from, double to) => to > from ? Math.Clamp((int)((v - from) / (to - from) * cells), 0, cells - 1) : 0;
        if (over is null)
        {
            cells = Math.Clamp((int)Math.Sqrt(Count) / 2, 1, 32);
            over = new List<int>[cells * cells];
            for (int i = 0; i < over.Length; i++) over[i] = [];
            for (int i = 0; i < points.Length; i += 9)
            {
                double Least(int k) => Math.Min(Math.Min(points[i + k], points[i + 3 + k]), points[i + 6 + k]);
                double Most(int k) => Math.Max(Math.Max(points[i + k], points[i + 3 + k]), points[i + 6 + k]);
                var (last, end) = (At(Most(0), Min.X, Max.X), At(Most(1), Min.Y, Max.Y));
                for (int a = At(Least(0), Min.X, Max.X); a <= last; a++)
                    for (int b = At(Least(1), Min.Y, Max.Y); b <= end; b++) over[a * cells + b].Add(i);
            }
        }
        return over[At(x, Min.X, Max.X) * cells + At(y, Min.Y, Max.Y)];
    }

    /// <summary>The heights at which the plumb line through the point goes through the surface.</summary>
    public IEnumerable<double> Heights(double x, double y)
    {
        if (x < Min.X || x > Max.X || y < Min.Y || y > Max.Y) yield break;
        foreach (var i in Over(x, y))
        {
            double ax = points[i] - x, ay = points[i + 1] - y, bx = points[i + 3] - x, by = points[i + 4] - y, cx = points[i + 6] - x, cy = points[i + 7] - y;
            double c = ax * by - ay * bx, a = bx * cy - by * cx, b = cx * ay - cy * ax, all = a + b + c;
            if (Math.Abs(all) < 1e-12 || a < 0 != b < 0 && a != 0 && b != 0 || b < 0 != c < 0 && b != 0 && c != 0 || a < 0 != c < 0 && a != 0 && c != 0) continue;
            yield return (a * points[i + 2] + b * points[i + 5] + c * points[i + 8]) / all;
        }
    }

    /// <summary>The point is inside of the body.</summary>
    public bool Holds(XYZ p) => solid && p.Z > Min.Z && p.Z < Max.Z && Heights(p.X, p.Y).Count(z => z > p.Z) % 2 == 1;

    /// <summary>The triangles that look up, or down, with the way out of each.</summary>
    public IEnumerable<(XYZ[] Corners, XYZ Out)> Facing(bool up)
    {
        for (int i = 0; i < points.Length; i += 9)
        {
            XYZ a = new(points[i], points[i + 1], points[i + 2]), b = new(points[i + 3], points[i + 4], points[i + 5]), c = new(points[i + 6], points[i + 7], points[i + 8]);
            var way = (b - a).CrossProduct(c - a);
            // Steeper than sixty degrees nobody walks or lies: it is a side.
            if (way.GetLength() > 1e-9 && way.Normalize() is var n && (up ? n.Z : -n.Z) > 0.5) yield return ([a, b, c], n);
        }
    }

    /// <summary>What of it lies between two heights, seen from above: the sides of every triangle there.</summary>
    public IEnumerable<(double X1, double Y1, double X2, double Y2)> Outline(double low, double high)
    {
        if (Min.Z >= high || Max.Z <= low) yield break;
        List<XYZ> part = [], rest = [];
        for (int i = 0; i < points.Length; i += 9)
        {
            part.Clear();
            for (int k = 0; k < 9; k += 3) part.Add(new(points[i + k], points[i + k + 1], points[i + k + 2]));
            foreach (var (level, up) in new[] { (low, 1), (high, -1) })
            {
                rest.Clear();
                for (int k = 0; k < part.Count; k++)
                {
                    var (p, q) = (part[k], part[(k + 1) % part.Count]);
                    double a = (p.Z - level) * up, b = (q.Z - level) * up;
                    if (a >= 0) rest.Add(p);
                    if (a > 0 && b < 0 || a < 0 && b > 0) rest.Add(p + (q - p) * (a / (a - b)));
                }
                (part, rest) = (rest, part);
            }
            for (int k = 0; k < part.Count; k++)
                if (part[(k + 1) % part.Count] is var q && (Math.Abs(q.X - part[k].X) > 1e-6 || Math.Abs(q.Y - part[k].Y) > 1e-6)) yield return (part[k].X, part[k].Y, q.X, q.Y);
        }
    }

    /// <summary>Corners of all that lies in the cell. The cell may also lie wholly inside of the body: then it is all of the cell.</summary>
    public List<XYZ> In(Cell cell)
    {
        var found = new List<XYZ>();
        if (Min.X >= cell.Max.X || Min.Y >= cell.Max.Y || Min.Z >= cell.Max.Z || Max.X <= cell.Min.X || Max.Y <= cell.Min.Y || Max.Z <= cell.Min.Z) return found;
        for (int i = 0; i < points.Length; i += 9) cell.Cut(points, i, found);
        if (found.Count == 0 && Holds(cell.Middle)) found.AddRange(cell.Corners);
        return found;
    }

    /// <summary>What of every triangle lies in the cell: its corners, one after another.</summary>
    public IEnumerable<List<XYZ>> Parts(Cell cell)
    {
        if (Min.X >= cell.Max.X || Min.Y >= cell.Max.Y || Min.Z >= cell.Max.Z || Max.X <= cell.Min.X || Max.Y <= cell.Min.Y || Max.Z <= cell.Min.Z) yield break;
        (double Low, double High)[] reach = [(cell.Min.X, cell.Max.X), (cell.Min.Y, cell.Max.Y), (cell.Min.Z, cell.Max.Z)];
        for (int i = 0; i < points.Length; i += 9)
        {
            // Most triangles of a long railing are far from one part of it.
            bool Far(int k) => Math.Min(points[i + k], Math.Min(points[i + k + 3], points[i + k + 6])) > reach[k].High || Math.Max(points[i + k], Math.Max(points[i + k + 3], points[i + k + 6])) < reach[k].Low;
            if (Far(0) || Far(1) || Far(2)) continue;
            var part = new List<XYZ>();
            cell.Cut(points, i, part);
            if (part.Count > 0) yield return part;
        }
    }
}

/// <summary>An upright piece of space: a convex outline on the plan, and two heights over a flat ground, which may slope.</summary>
sealed class Cell
{
    /// <summary>Inside of every side A x + B y + C z + D is not greater than zero.</summary>
    readonly (double A, double B, double C, double D)[] sides;
    readonly XYZ ground, up;
    readonly double[] first, second;
    public readonly List<XYZ> Corners;
    public readonly XYZ Min, Max, Middle;

    /// <param name="outline">Its corners on the plan, one after another.</param>
    /// <param name="ground">Any point of the ground.</param>
    /// <param name="up">The way out of the ground; not given for a level one.</param>
    public Cell(IReadOnlyList<XYZ> outline, XYZ ground, double from, double to, XYZ? up = null)
    {
        (this.ground, this.up) = (ground, up is null ? XYZ.BasisZ : up / up.Z);
        // Counted from outside, so that the inside is always on the left.
        if (outline.Select((p, i) => outline[(i + 1) % outline.Count] is var q ? p.X * q.Y - q.X * p.Y : 0).Sum() < 0) outline = outline.Reverse().ToList();
        double under = this.ground.DotProduct(this.up);
        sides =
        [
            .. outline.Select((p, i) => outline[(i + 1) % outline.Count] - p is var way ? (way.Y, -way.X, 0.0, p.Y * way.X - p.X * way.Y) : default).Where(s => Math.Abs(s.Item1) + Math.Abs(s.Item2) > 1e-9),
            (this.up.X, this.up.Y, 1, -under - to), (-this.up.X, -this.up.Y, -1, under + from),
        ];
        (first, second) = (new double[3 * (sides.Length + 4)], new double[3 * (sides.Length + 4)]);
        Corners = new[] { from, to }.SelectMany(h => outline.Select(p => new XYZ(p.X, p.Y, p.Z - Rise(p) + h))).ToList();
        (Min, Max) = (new(Corners.Min(p => p.X), Corners.Min(p => p.Y), Corners.Min(p => p.Z)), new(Corners.Max(p => p.X), Corners.Max(p => p.Y), Corners.Max(p => p.Z)));
        Middle = Corners.Aggregate(XYZ.Zero, (a, b) => a + b) / Corners.Count;
    }

    /// <summary>How high over the ground the point is.</summary>
    public double Rise(XYZ p) => (p - ground).DotProduct(up);

    /// <summary>Adds the corners of the part of a triangle that is inside.</summary>
    public void Cut(double[] all, int at, List<XYZ> into)
    {
        var (p, q, n) = (first, second, 3);
        Array.Copy(all, at, p, 0, 9);
        foreach (var (a, b, c, d) in sides)
        {
            double Off(int i) => a * p[3 * i] + b * p[3 * i + 1] + c * p[3 * i + 2] + d;
            var (left, before) = (0, Off(n - 1));
            for (int i = 0, j = n - 1; i < n; j = i++)
            {
                var now = Off(i);
                if (before <= 0 != now <= 0)
                {
                    for (int k = 0; k < 3; k++) q[3 * left + k] = p[3 * j + k] + (p[3 * i + k] - p[3 * j + k]) * before / (before - now);
                    left++;
                }
                if (now <= 0) Array.Copy(p, 3 * i, q, 3 * left++, 3);
                before = now;
            }
            if (left == 0) return;
            (p, q, n) = (q, p, left);
        }
        for (int i = 0; i < n; i++) into.Add(new(p[3 * i], p[3 * i + 1], p[3 * i + 2]));
    }
}
