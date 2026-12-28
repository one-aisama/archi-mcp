using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>
/// A slab seen from above or a wall seen from outside: its outline with holes, how thick it is and how much concrete its faces are
/// given. Millimetres: U along, V across to the left, and the depth from the near face, that is the top or the outer one.
/// </summary>
sealed class Board
{
    Transform axes = Transform.Identity;
    public Plate Plate { get; private init; } = null!;
    /// <summary>The same before anything joined to it has cut it. The nets of a slab go through what cuts it, so its own outline is this one; those of a wall stop there.</summary>
    public Plate Uncut => uncut.Value;
    Lazy<Plate> uncut = null!;
    public double Thick { get; private init; }
    /// <summary>The covers of the near face, of the far one, and of the edges with those of the holes.</summary>
    public double Near => near.Value;
    public double Far => far.Value;
    public double Edge => edge.Value;
    readonly Lazy<double> near, far, edge;
    /// <summary>The lower edge of a wall that stands on other concrete, or a slab without one, needs no cover there.</summary>
    public bool Stands { get; }

    Board(bool standing, Covers covers)
    {
        near = new(() => standing ? covers.Over("Exterior side", ["outside"], BuiltInParameter.CLEAR_COVER_EXTERIOR) : covers.Over("Top face", ["top"], BuiltInParameter.CLEAR_COVER_TOP));
        far = new(() => standing ? covers.Over("Interior side", ["inside"], BuiltInParameter.CLEAR_COVER_INTERIOR) : covers.Over("Bottom face", ["bottom"], BuiltInParameter.CLEAR_COVER_BOTTOM));
        edge = new(() => covers.Over("Every face at the edge", standing ? ["top", "bottom", "sides", "reveals"] : ["sides", "reveals"], BuiltInParameter.CLEAR_COVER_OTHER));
        Stands = standing && !covers.Shows("bottom");
    }

    public XYZ At(double u, double v, double depth) => axes.OfPoint(new(u.Ft(), v.Ft(), -depth.Ft()));
    public XYZ Way(double u, double v, double depth = 0) => axes.OfVector(new(u, v, -depth));
    /// <summary>The place of a point of the model on the face.</summary>
    public (double U, double V) On(XYZ p) { var here = axes.Inverse.OfPoint(p); return (here.X.Mm(), here.Y.Mm()); }
    public double Depth(XYZ p) => -axes.Inverse.OfPoint(p).Z.Mm();

    /// <param name="along">Where U goes; for a wall it is always along the wall.</param>
    public static Board Of(Element host, XYZ? along, Covers covers, string at)
    {
        var wall = host as Wall;
        List<PlanarFace> Side(IEnumerable<Reference> faces) => faces.Select(r => host.GetGeometryObjectFromReference(r)).Select(f => f as PlanarFace
            ?? throw new Refusal("not_supported", $"'{host.Name}' is not flat: such walls and slabs are reinforced as rows with rebar", at)).ToList();
        var near = Side(wall is null ? HostObjectUtils.GetTopFaces((HostObject)host) : HostObjectUtils.GetSideFaces(wall, ShellLayerType.Exterior));
        var far = Side(wall is null ? HostObjectUtils.GetBottomFaces((HostObject)host) : HostObjectUtils.GetSideFaces(wall, ShellLayerType.Interior));
        if (near.Count == 0 || far.Count == 0) throw new Refusal("not_supported", $"The two sides of '{host.Name}' cannot be found", at);
        var (normal, plane) = (near[0].FaceNormal, near[0].Origin);
        if (near.Any(f => f.FaceNormal.DotProduct(normal) < 1 - 1e-9 || Math.Abs((f.Origin - plane).DotProduct(normal)) > 1e-4)
            || far.Any(f => f.FaceNormal.DotProduct(normal) > -1 + 1e-9 || Math.Abs((f.Origin - far[0].Origin).DotProduct(normal)) > 1e-4))
            throw new Refusal("not_supported", $"'{host.Name}' has a break, a step or more than one thickness: such ones are reinforced as rows with rebar", at);
        var x = wall is null ? Across(along ?? XYZ.BasisX, normal) : XYZ.BasisZ.CrossProduct(normal);
        if (x.GetLength() < 1e-6) throw new Refusal("bad_args", "The bar direction cannot run across the slab", at);
        x = x.Normalize();
        var thick = -(far[0].Origin - plane).DotProduct(normal);
        // Of several layers the bars lie in the concrete one.
        var core = CoreLayer.Of(host, out var odd);
        if (odd is not null) throw new Refusal("not_supported", $"'{host.Name}': {odd}. Such ones are reinforced as rows with rebar", at);
        if (core is not null) (plane, thick) = (plane - normal * core.Near, thick - core.Near - core.Far);
        var axes = new Transform(Transform.Identity) { Origin = plane, BasisX = x, BasisY = normal.CrossProduct(x), BasisZ = normal };
        // Walls that meet a side of this one, or a column that comes through, break its faces but not the concrete behind them: the
        // outline is that of the body itself, cut halfway in.
        var middle = Plane.CreateByNormalAndOrigin(normal, plane - normal * thick / 2);
        List<(double U, double V)[]> Outlined(IEnumerable<Solid> bodies) => bodies.SelectMany(b => Section(b, middle)).ToList() is { Count: > 0 } section ? Rims(section, axes.Inverse) : [];
        var loops = Outlined(wall is null ? Whole(host) : Plan.Bodies(host));
        if (loops.Count == 0) loops = Rims(near, axes.Inverse);
        var others = Joints.Around(host).SelectMany(Plan.Bodies).ToList();
        // A hole full of the concrete of another element, of a column for one, does not stop the bars.
        var outline = new Plate(loops).Outline;
        loops.RemoveAll(l => !ReferenceEquals(l, outline) && Within(l, outline) && Filled(axes.OfPoint(new(l.Average(p => p.U).Ft(), l.Average(p => p.V).Ft(), -thick / 2)), normal, others));
        var plate = new Plate(loops);
        return new(wall is not null, covers) { axes = axes, Plate = plate, Thick = thick.Mm(), uncut = new(() => wall is not null && Outlined(Whole(host)) is { Count: > 0 } all ? new(all) : plate) };
    }

    /// <summary>The body as it was before the concrete that cuts it now: beams, columns and walls that a slab lies on, or a slab in the top of a wall.</summary>
    static List<Solid> Whole(Element host)
    {
        var doc = host.Document;
        var cutters = JoinGeometryUtils.GetJoinedElements(doc, host).Select(doc.GetElement).Where(e => RebarHostData.IsValidHost(e) && JoinGeometryUtils.IsCuttingElementInJoin(doc, e, host)).ToList();
        if (cutters.Count == 0) return Plan.Bodies(host).ToList();
        using var attempt = new Attempt(doc);
        foreach (var e in cutters) JoinGeometryUtils.UnjoinGeometry(doc, host, e);
        doc.Regenerate();
        return Plan.Bodies(host).Select(SolidUtils.Clone).ToList();
    }

    static XYZ Across(XYZ way, XYZ normal) => way - normal * way.DotProduct(normal);
    static bool Within((double U, double V)[] loop, (double U, double V)[] outer) => loop.Min(p => p.U) > outer.Min(p => p.U) && loop.Max(p => p.U) < outer.Max(p => p.U)
        && loop.Min(p => p.V) > outer.Min(p => p.V) && loop.Max(p => p.V) < outer.Max(p => p.V);

    static List<PlanarFace> Section(Solid body, Plane at)
    {
        try
        {
            // Not disposed here: its faces live as long as it does, and they are read later.
            var half = BooleanOperationsUtils.CutWithHalfSpace(body, at);
            return half?.Faces.OfType<PlanarFace>().Where(f => Math.Abs(f.FaceNormal.DotProduct(at.Normal)) > 1 - 1e-9 && Math.Abs((f.Origin - at.Origin).DotProduct(at.Normal)) < 1e-6).ToList() ?? [];
        }
        // Some bodies Revit cannot cut: then the faces are gone by.
        catch (Autodesk.Revit.Exceptions.InvalidOperationException) { return []; }
    }

    static bool Filled(XYZ point, XYZ normal, List<Solid> others)
    {
        var line = Line.CreateBound(point - normal * 0.01, point + normal * 0.01);
        return others.Any(s => { using var met = s.IntersectWithCurve(line,
            new SolidCurveIntersectionOptions { ResultType = SolidCurveIntersectionMode.CurveSegmentsInside }); return met.SegmentCount > 0; });
    }

    /// <summary>A straight piece of an outline.</summary>
    /// <param name="Round">The corner by which it goes round a curve that bends into the concrete, as round a hole does: a chord would lie inside of the hole.</param>
    readonly record struct Piece((double U, double V) P, (double U, double V) Q, (double U, double V)? Round);

    static List<List<Piece>> Lines(PlanarFace face, Transform back)
    {
        (double U, double V) Flat(XYZ p) { var q = back.OfPoint(p); return (q.X.Mm(), q.Y.Mm()); }
        // Where the lines that touch the curve at both ends of a chord meet.
        XYZ? Corner(Curve c, XYZ p, XYZ q)
        {
            var (middle, half) = ((p + q) / 2, p.DistanceTo(q) / 2);
            var rise = c.Project(middle).XYZPoint - middle;
            var bend = rise.GetLength() / half;
            // With concrete on the hollow side of the curve the chord itself is nearer to the bars.
            if (bend < 1e-4 || face.Project(middle - rise.Normalize() * Math.Max(rise.GetLength(), 2.0.Ft())) is not null) return null;
            // Exact for a circle; a curve of another kind bends more at one end than at the other.
            return middle + rise.Normalize() * (half * 2 * bend / (1 - bend * bend) * (c is Arc ? 1 : 1.05));
        }
        List<Piece> Pieces(Curve c)
        {
            if (c is Line) return [new(Flat(c.GetEndPoint(0)), Flat(c.GetEndPoint(1)), null)];
            var points = c.Tessellate();
            return points.Skip(1).Select((q, i) => new Piece(Flat(points[i]), Flat(q), Corner(c, points[i], q) is { } corner ? Flat(corner) : null)).ToList();
        }
        return face.GetEdgesAsCurveLoops().Select(l => l.SelectMany(Pieces).ToList()).ToList();
    }

    /// <summary>The lines around faces that lie side by side, without those that two of them share.</summary>
    static List<(double U, double V)[]> Rims(List<PlanarFace> faces, Transform back)
    {
        var loops = faces.SelectMany(f => Lines(f, back)).ToList();
        if (faces.Count == 1) return loops.Select(l => Turns(l.SelectMany(p => p.Round is { } round ? new[] { p.P, round } : [p.P]).ToList())).ToList();
        static bool Same((double U, double V) a, (double U, double V) b) => Math.Abs(a.U - b.U) < 0.1 && Math.Abs(a.V - b.V) < 0.1;
        var sides = loops.SelectMany(l => l).ToList();
        var rest = sides.Where((s, i) => !sides.Where((_, j) => j != i).Any(o => Same(o.P, s.Q) && Same(o.Q, s.P) || Same(o.P, s.P) && Same(o.Q, s.Q))).ToList();
        var rims = new List<(double U, double V)[]>();
        while (rest.Count > 0)
        {
            var (rim, at) = (new List<(double U, double V)>(), rest[0].P);
            do
            {
                var next = rest.FindIndex(s => Same(s.P, at) || Same(s.Q, at));
                if (next < 0) break;
                rim.Add(at);
                if (rest[next].Round is { } round) rim.Add(round);
                at = Same(rest[next].P, at) ? rest[next].Q : rest[next].P;
                rest.RemoveAt(next);
            }
            while (!Same(at, rim[0]));
            rims.Add(Turns(rim));
        }
        return rims;
    }

    /// <summary>Without the points where the line does not turn.</summary>
    static (double U, double V)[] Turns(List<(double U, double V)> p) => p.Where((q, i) =>
    {
        var (a, b) = (p[(i + p.Count - 1) % p.Count], p[(i + 1) % p.Count]);
        var (length, off) = (Math.Sqrt(Math.Pow(b.U - a.U, 2) + Math.Pow(b.V - a.V, 2)), Math.Abs((q.U - a.U) * (b.V - a.V) - (q.V - a.V) * (b.U - a.U)));
        return length < 1e-6 || off / length > 0.05;
    }).ToArray();
}
