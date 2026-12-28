using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// A closed line of straight sides and arcs on any plane of the model: a steel plate, an analytical panel, the place of a load.
/// A corner is told as [x, y, z], or as [x, y, z, bulge] when the side from it to the next one is an arc, see <see cref="Figure"/>.
/// </summary>
sealed class PlaneFigure
{
    /// <summary>From the plane of the figure to the model. From where its Z looks, the corners go counterclockwise.</summary>
    public Transform Plane { get; }
    public Figure Figure { get; }
    public XYZ Normal => Plane.BasisZ;
    /// <summary>Exact also with arcs: between the corners, and what each arc adds to that or takes away.</summary>
    public double Area
    {
        get
        {
            double between = 0, bent = 0;
            foreach (var side in Figure.Sides)
            {
                XYZ a = side.GetEndPoint(0), b = side.GetEndPoint(1);
                between += (a.X * b.Y - a.Y * b.X) / 2;
                if (side is not Arc arc) continue;
                var turn = arc.Length / arc.Radius;
                var middle = arc.Evaluate(0.5, true) - (a + b) / 2;
                bent += arc.Radius * arc.Radius * (turn - Math.Sin(turn)) / 2 * Math.Sign((b.Y - a.Y) * middle.X - (b.X - a.X) * middle.Y);
            }
            return between + bent;
        }
    }
    public List<XYZ> Corners => Figure.Corners.Select(Plane.OfPoint).ToList();
    public XYZ Middle => Corners.Aggregate((a, b) => a + b) / Figure.Sides.Count;

    PlaneFigure(Transform plane, Figure figure) => (Plane, Figure) = (plane, figure);

    public static Field Field(string name, string title) => new(name, Kind.Contour,
        $"{title}: corners [x, y, z] in order, mm, all on one plane. A fourth number of a corner: the side to the next corner runs as an arc whose middle departs from the straight line by that many mm outward, minus means inward")
        { Dims = 3, Arcs = true, Moves = true };

    public static PlaneFigure Asked(Args a, string name)
    {
        var (at, rows) = (a.Where(name), a.Rows(name));
        var corners = rows.Select(r => new XYZ(r[0].Ft(), r[1].Ft(), r[2].Ft())).ToList();
        var plane = Through(corners) ?? throw new Refusal("bad_args", "The contour corners lie on one straight line", at);
        var flat = corners.Select(plane.Inverse.OfPoint).ToList();
        var worst = Enumerable.Range(0, flat.Count).MaxBy(i => Math.Abs(flat[i].Z));
        if (Math.Abs(flat[worst].Z).Mm() > Sheet.LengthTolerance)
            throw new Refusal("bad_args", $"The contour corners are not on one plane: corner {worst + 1} departs from it by {Math.Round(Math.Abs(flat[worst].Z).Mm(), 1)} mm", at);
        return new(plane, Figure.Asked(rows.Select((r, i) => r.Length > 3 ? new[] { flat[i].X.Mm(), flat[i].Y.Mm(), r[3] } : [flat[i].X.Mm(), flat[i].Y.Mm()]).ToList(), 0, at));
    }

    /// <summary>What the model has. Null when it is not flat.</summary>
    public static PlaneFigure? Of(IEnumerable<Curve> loop)
    {
        var lines = loop.ToList();
        var plane = Through(lines.SelectMany(c => c is not Line ? c.Tessellate().SkipLast(1) : [c.GetEndPoint(0)]).ToList());
        if (plane is null || lines.Any(c => c.Tessellate().Any(p => Math.Abs(plane.Inverse.OfPoint(p).Z).Mm() > Sheet.LengthTolerance))) return null;
        var drawn = Figure.Drawn(lines, plane.Inverse);
        return drawn.Count == 1 ? new(plane, drawn[0]) : null;
    }

    /// <summary>The plane of these points, X along the first side. Null when they lie on one line.</summary>
    static Transform? Through(IReadOnlyList<XYZ> p)
    {
        var across = Enumerable.Range(1, p.Count - 1).Aggregate(XYZ.Zero, (sum, i) => sum + (p[i] - p[0]).CrossProduct(p[(i + 1) % p.Count] - p[0]));
        var first = p.Select(q => q - p[0]).FirstOrDefault(v => v.GetLength().Mm() > 1);
        if (across.GetLength() < 1e-6 || first is null) return null;
        var t = Transform.CreateTranslation(p[0]);
        t.BasisZ = across.Normalize();
        t.BasisX = (first - t.BasisZ * first.DotProduct(t.BasisZ)).Normalize();
        t.BasisY = t.BasisZ.CrossProduct(t.BasisX);
        return t;
    }

    public CurveLoop Loop() => CurveLoop.Create(Figure.On(Plane).ToList());

    public JsonArray Json() => new(Figure.Json(Figure.Sides, 0).Select((c, i) =>
    {
        var corner = Facts.Mm(Plane.OfPoint(Figure.Sides[i].GetEndPoint(0)));
        foreach (var bulge in c!.AsArray().Skip(2).ToList()) corner.Add(bulge!.DeepClone());
        return (JsonNode)corner;
    }).ToArray());

    /// <summary>How far a point stands from the plane, plus where the normal looks.</summary>
    public double From(XYZ p) => (p - Plane.Origin).DotProduct(Normal);
    /// <summary>The other one lies on the same plane.</summary>
    public bool SharesPlane(PlaneFigure other) => other.Corners.All(p => Math.Abs(From(p)).Mm() <= Sheet.LengthTolerance);
    /// <summary>The other one as it is drawn on this plane.</summary>
    public Figure Seen(PlaneFigure other) => Figure.Drawn(other.Figure.On(other.Plane), Plane.Inverse)[0];
}
