using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>A point in feet. That of Revit is an object, and distances between bars take millions of them.</summary>
readonly record struct Spot(double X, double Y, double Z)
{
    public static implicit operator Spot(XYZ p) => new(p.X, p.Y, p.Z);
    public static Spot operator +(Spot a, Spot b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Spot operator -(Spot a, Spot b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Spot operator *(Spot a, double k) => new(a.X * k, a.Y * k, a.Z * k);
    public double Dot(Spot b) => X * b.X + Y * b.Y + Z * b.Z;
    public Spot Cross(Spot b) => new(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);
    public double Length => Math.Sqrt(Dot(this));
    public Spot Unit => Length is > 0 and var l ? this * (1 / l) : this;

    /// <summary>The shortest way between two straight stretches.</summary>
    public static double Between(Spot a, Spot b, Spot c, Spot d)
    {
        Spot u = b - a, v = d - c, r = a - c;
        double uu = u.Dot(u), vv = v.Dot(v), uv = u.Dot(v), ur = u.Dot(r), vr = v.Dot(r), s = 0, t = 0;
        const double tiny = 1e-14;
        static double In(double x) => Math.Clamp(x, 0, 1);
        if (uu > tiny && vv > tiny)
        {
            var across = uu * vv - uv * uv;
            s = across > 1e-12 * uu * vv ? In((uv * vr - ur * vv) / across) : 0;
            t = (uv * s + vr) / vv;
            if (t is < 0 or > 1) (s, t) = (In(((t < 0 ? 0 : uv) - ur) / uu), In(t));
        }
        else if (uu > tiny) s = In(-ur / uu);
        else if (vv > tiny) t = In(vr / vv);
        return (r + u * s - v * t).Length;
    }
}

/// <summary>One bar as it lies in the model: its axis with bends and hooks, as a chain of points no farther than this from the true line, and how thick it is.</summary>
sealed class Rod
{
    const double Sag = 0.05 / 304.8;

    public Element Of { get; }
    /// <summary>Its number in the row, from 1.</summary>
    public int Number { get; }
    public Spot[] Axis { get; }
    public double Radius { get; }
    public IList<Curve> Curves { get; }
    readonly Spot min, max;
    /// <summary>For every stretch of the axis: the inner radius of the bend it belongs to, and by how much of it the corner of the straight legs is farther out.</summary>
    readonly (double Inner, double Corner)[] bends;

    /// <param name="bend">For a tie: the inner radius of its bends.</param>
    public Rod(Element of, int number, IList<Curve> curves, double diameter, double bend = 0)
    {
        (Of, Number, Curves, Radius) = (of, number, curves, diameter / 2);
        var chain = curves.Select(c => (Points: Chain(c).ToList(), Bend: c is Arc a && a.Radius - Radius <= bend + 1e-6
            ? (a.Radius - Radius, 1 / Math.Cos(Math.Min(a.Length / a.Radius, Math.PI / 2) / 2) - 1) : (0.0, 0.0))).ToList();
        Axis = [curves[0].GetEndPoint(0), .. chain.SelectMany(c => c.Points)];
        bends = chain.SelectMany(c => c.Points.Select(_ => c.Bend)).ToArray();
        min = new(Axis.Min(p => p.X) - Radius, Axis.Min(p => p.Y) - Radius, Axis.Min(p => p.Z) - Radius);
        max = new(Axis.Max(p => p.X) + Radius, Axis.Max(p => p.Y) + Radius, Axis.Max(p => p.Z) + Radius);
    }

    static IEnumerable<Spot> Chain(Curve c)
    {
        var pieces = c switch { Line => 1, Arc a => Math.Max(2, (int)Math.Ceiling(a.Length / a.Radius / (2 * Math.Acos(1 - Math.Min(0.5, Sag / a.Radius))))), _ => 64 };
        return Enumerable.Range(1, pieces).Select(i => (Spot)c.Evaluate((double)i / pieces, true));
    }

    /// <summary>All bars of a row, of an area or path system, or of a sheet of fabric, where they really are.</summary>
    public static IEnumerable<Rod> In(Element e)
    {
        var type = e.Document.GetElement(e.GetTypeId());
        switch (e)
        {
            case Rebar r:
                var tie = (e.Document.GetElement(r.GetAllRebarShapeIds().FirstOrDefault() ?? ElementId.InvalidElementId) as RebarShape)?.RebarStyle == RebarStyle.StirrupTie;
                for (int i = 0; i < r.NumberOfBarPositions; i++)
                    if (r.DoesBarExistAtPosition(i))
                        yield return new(r, i + 1, r.GetTransformedCenterlineCurves(false, false, false, MultiplanarOption.IncludeAllMultiplanarCurves, i), ((RebarBarType)type).BarModelDiameter,
                            tie ? ((RebarBarType)type).StirrupTieBendDiameter / 2 : 0);
                break;
            case RebarInSystem s:
                for (int i = 0; i < s.NumberOfBarPositions; i++)
                    if (s.DoesBarExistAtPosition(i))
                        yield return new(s, i + 1, s.GetTransformedCenterlineCurves(false, false, false, i), ((RebarBarType)type).BarModelDiameter);
                break;
            case FabricSheet f:
                foreach (var way in new[] { WireDistributionDirection.Major, WireDistributionDirection.Minor })
                {
                    var wire = f.Document.GetElement(way == WireDistributionDirection.Major ? ((FabricSheetType)type).MajorDirectionWireType
                        : ((FabricSheetType)type).MinorDirectionWireType) as FabricWireType;
                    foreach (var (c, i) in f.GetWireCenterlines(way).Select((c, i) => (c, i)))
                        if (wire is not null) yield return new(f, i + 1, [c], wire.WireDiameter);
                }
                break;
        }
    }

    public bool Near(Rod other, double within) =>
        min.X - within <= other.max.X && other.min.X - within <= max.X && min.Y - within <= other.max.Y && other.min.Y - within <= max.Y && min.Z - within <= other.max.Z
            && other.min.Z - within <= max.Z;

    /// <summary>
    /// The clear distance between two bars. Below zero they take the same place. Drawings put a bar right into the corner of a tie, against
    /// both of its legs, though the bend of the tie is rounder than the bar: there they are said to touch.
    /// </summary>
    public double Clear(Rod other)
    {
        static double Corner((double Inner, double Corner) bend, double radius) => Math.Max(0, bend.Inner - radius) * bend.Corner;
        var least = double.MaxValue;
        for (int i = 1; i < Axis.Length; i++)
            for (int j = 1; j < other.Axis.Length; j++)
            {
                var way = Spot.Between(Axis[i - 1], Axis[i], other.Axis[j - 1], other.Axis[j]) - Radius - other.Radius;
                if (way < 0) way = Math.Min(0, way + Math.Max(Corner(bends[i - 1], other.Radius), Corner(other.bends[j - 1], Radius)));
                least = Math.Min(least, way);
            }
        return least;
    }

    public double Length => Curves.Sum(c => c.Length);
}

/// <summary>The faces of a concrete element that need concrete over the bars: one pressed to other concrete is not among them.</summary>
/// <param name="Place">From where the family has the face to where it is in the model.</param>
/// <param name="Cover">What it is given now, null when nothing.</param>
sealed record Skin(Reference At, Face Face, Transform Place, RebarCoverType? Cover)
{
    public static List<Skin> Of(Element e)
    {
        var (doc, skin) = (e.Document, new List<Skin>());
        if (RebarHostData.GetRebarHostData(e) is not { } data) return skin;
        foreach (var at in data.GetExposedFaces())
            // A family that nothing cuts keeps its faces where the family has them.
            if (e.GetGeometryObjectFromReference(at) is Face face)
                skin.Add(new(at, face, e is FamilyInstance f && at.ConvertToStableRepresentation(doc).Contains(":INSTANCE:") ? f.GetTransform() : Transform.Identity, data.GetCoverType(at)));
        return skin;
    }

    /// <summary>The same under the names a designer calls them by.</summary>
    public static List<(string Name, Skin Side)> Named(Element e)
    {
        var (doc, known) = (e.Document, new Dictionary<string, string>());
        if (e is not FamilyInstance) foreach (var (name, face) in Surfaces.Of(e)) if (face.Reference is { } at) known[at.ConvertToStableRepresentation(doc)] = name;
        return Of(e).Select(s => (known.GetValueOrDefault(s.At.ConvertToStableRepresentation(doc)) ?? (s.Up > 0.7 ? "top" : s.Up < -0.7 ? "bottom" : "sides"), s)).ToList();
    }

    double Up { get { using var box = Face.GetBoundingBox(); return Place.OfVector(Face.ComputeNormal((box.Min + box.Max) / 2)).Z; } }

    public bool Holds(XYZ point) => Face.Project(Place.Inverse.OfPoint(point)) is { } met && met.Distance.Mm() <= 1;
}

/// <summary>A straight stretch of a bar: a cylinder. It ends flat where the bar is cut, and as a ball where the bar goes on round a bend.</summary>
readonly record struct Stretch(Spot A, Spot B, double Radius, bool CutA, bool CutB)
{
    /// <summary>The point of the bar nearest to this one.</summary>
    public Spot Near(Spot p)
    {
        var (way, length, off) = ((B - A).Unit, (B - A).Length, p - A);
        var along = off.Dot(way);
        var (from, by) = along < 0 && !CutA ? (A, off) : along > length && !CutB ? (B, p - B) : (A + way * Math.Clamp(along, 0, length), off - way * along);
        return from + (by.Length > Radius ? by.Unit * Radius : by);
    }

    /// <summary>How far a straight line is from the bar.</summary>
    public double From(Spot a, Spot b)
    {
        var bar = this;
        return Lowest(t => a + (b - a) * t is var p ? (p - bar.Near(p)).Length : 0);
    }

    /// <summary>The least of something between 0 and 1 that has one lowest place there, as the distance to anything without hollows has along a straight line.</summary>
    static double Lowest(Func<double, double> what)
    {
        const double part = 0.6180339887498949;
        double from = 0, to = 1, a = 1 - part, b = part, atA = what(a), atB = what(b);
        for (int i = 0; i < 36; i++)
            if (atA < atB)
            {
                (to, b, atB) = (b, a, atA);
                atA = what(a = to - part * (to - from));
            }
            else
            {
                (from, a, atA) = (a, b, atB);
                atB = what(b = from + part * (to - from));
            }
        return Math.Min(Math.Min(atA, atB), Math.Min(what(0), what(1)));
    }
}

/// <summary>
/// The concrete around bars: the host with everything it goes on into. Only faces that Revit calls exposed need a cover over
/// the bars: a face pressed to other concrete needs none, and a bar may pass through it.
/// </summary>
sealed class Concrete
{
    /// <param name="Loops">Edges of a flat face, where the concrete behind it begins; a curved one is asked by Revit itself, in its own place.</param>
    /// <param name="Low">With High: a box that all of the face is in.</param>
    /// <param name="Deep">How far behind the face its concrete begins: a wall has plaster over it, a slab a screed.</param>
    sealed record Side(Face Face, Transform Place, Spot Normal, Spot[][] Loops, Spot Low, Spot High, double Deep, double Cover, string Words)
    {
        readonly Transform back = Place.Inverse;

        /// <summary>The nearest point of a curved face.</summary>
        public Spot? Foot(Spot p) => Face.Project(back.OfPoint(new(p.X, p.Y, p.Z))) is { } met ? Place.OfPoint(met.XYZPoint) : (Spot?)null;

        /// <summary>A stretch is not nearer to the face than this.</summary>
        public double Least(Spot a, Spot b)
        {
            static double Apart(double low, double high, double a, double b) => Math.Max(0, Math.Max(low - Math.Max(a, b), Math.Min(a, b) - high));
            return new Spot(Apart(Low.X, High.X, a.X, b.X), Apart(Low.Y, High.Y, a.Y, b.Y), Apart(Low.Z, High.Z, a.Z, b.Z)).Length - (Loops.Length == 0 ? Deep : 0);
        }
    }

    readonly List<Side> sides;
    readonly List<Solid> solids = [];
    readonly Element host;
    /// <summary>The bodies one by one, that of the host first.</summary>
    readonly List<(Element Of, List<Solid> Solids)> bodies = [];

    public Concrete(Element host)
    {
        this.host = host;
        var all = new List<Side>();
        foreach (var e in Joints.Around(host).Prepend(host))
        {
            // Nets go on into what cuts their element as if it were their own, whatever that one is made of.
            var core = e.Id == host.Id ? CoreLayer.Of(e) : null;
            bodies.Add((e, core?.Of(e, Plan.Bodies(e)) ?? Plan.Bodies(e).ToList()));
            solids.AddRange(bodies[^1].Solids);
            foreach (var (name, skin) in core is null ? Skin.Of(e).Select(s => ("", s)) : Skin.Named(e)) all.Add(Seen(e, skin, core?.Under(e, name) ?? 0));
        }
        // Flat ones are quick to ask, and after them most of the curved ones are known to be farther.
        sides = all.OrderBy(s => s.Loops.Length == 0).ToList();
    }

    Side Seen(Element e, Skin skin, double deep)
    {
        var (_, face, place, cover) = skin;
        var normal = face is PlanarFace flat ? place.OfVector(flat.FaceNormal) : (Spot?)null;
        var loops = normal is { } n ? face.GetEdgesAsCurveLoops().Select(l => Points(l, place).Select(p => p - n * deep).ToArray()).ToArray() : [];
        var all = normal is null ? face.Triangulate()?.Vertices.Select(p => (Spot)place.OfPoint(p)).ToList() : loops.SelectMany(l => l).ToList();
        // A curve goes a little farther out than the points that are taken of it.
        const double more = 0.05;
        var (low, high) = all is not { Count: > 0 } ? (new Spot(-1e6, -1e6, -1e6), new Spot(1e6, 1e6, 1e6))
            : (new Spot(all.Min(p => p.X) - more, all.Min(p => p.Y) - more, all.Min(p => p.Z) - more), new Spot(all.Max(p => p.X) + more, all.Max(p => p.Y) + more, all.Max(p => p.Z) + more));
        return new(face, place, normal ?? new(), loops, low, high, deep, cover?.CoverDistance ?? 0, Words(e, host, normal));
    }

    static IEnumerable<Spot> Points(CurveLoop loop, Transform place) => loop.SelectMany(c => c is Line ? new[] { c.GetEndPoint(0) } : c.Tessellate().SkipLast(1)).Select(p => (Spot)place.OfPoint(p));

    static string Words(Element e, Element host, Spot? normal) =>
        (normal is not { } n ? "curved face" : n.Z > 0.7 ? "top face" : n.Z < -0.7 ? "bottom face" : $"side face that looks toward [{n.X:0.##}, {n.Y:0.##}]") + (e.Id == host.Id ? ""
            : $" of the neighbor '{e.Name}'");

    /// <summary>How much concrete there is over a bar.</summary>
    /// <param name="Over">Over its side.</param>
    /// <param name="Lacks">How much less than the face is given, at the worst face; not above zero when all is well.</param>
    /// <param name="End">Past its ends, where they look at a face.</param>
    public readonly record struct Cover(double Over, double Lacks, string Face, double Asked, double End);

    /// <param name="beyond">The bar is meant to go out of the concrete: the faces it goes through are not counted.</param>
    public Cover Of(Rod rod, bool beyond = false)
    {
        var (over, lacks, face, asked, end) = (double.MaxValue, double.MinValue, "", 0.0, double.MaxValue);
        var (axis, final) = (rod.Axis, rod.Axis.Length - 1);
        Spot from = (axis[0] - axis[1]).Unit, to = (axis[^1] - axis[^2]).Unit;
        foreach (var side in sides)
        {
            if (beyond && Enumerable.Range(1, final).Any(i => Away(side, axis[i - 1], axis[i], 1e-6) < 1e-6)) continue;
            // An end cut square looks at the face with its flat, not with its side: the cover over the side is told apart.
            bool first = Math.Abs(side.Normal.Dot(from)) > 0.7, last = Math.Abs(side.Normal.Dot(to)) > 0.7;
            if (first) end = Math.Min(end, Away(side, axis[0], axis[0], end));
            if (last) end = Math.Min(end, Away(side, axis[^1], axis[^1], end));
            for (int i = 1; i <= final; i++)
            {
                if (first && i == 1 || last && i == final) continue;
                Spot a = axis[i - 1], b = axis[i];
                var here = Away(side, a, b, Math.Max(over, side.Cover - lacks) + rod.Radius) - rod.Radius;
                if (here >= over && side.Cover - here <= lacks) continue;
                // That was the distance to a bar with round ends, never more than the true one. Only at an end that looks nearest a flat one is worth the longer count.
                if ((i == 1 || i == final) && Square(side, new(a, b, rod.Radius, i == 1, i == final)) is > 0 and var flat) here = Math.Max(here, flat);
                if (side.Cover - here > 1e-6 && !IsOpen(side, a, b, side.Cover + rod.Radius)) continue;
                over = Math.Min(over, here);
                if (side.Cover - here > lacks) (lacks, face, asked) = (side.Cover - here, side.Words, side.Cover);
            }
        }
        return new(over, lacks, face, asked, end);
    }

    /// <summary>
    /// Whether the face is really open beside this stretch. Revit calls a face exposed as a whole, also when another element covers a
    /// part of it: a bar of a slab goes through a column close to its side, and is as deep in concrete there as anywhere.
    /// </summary>
    bool IsOpen(Side side, Spot a, Spot b, double within)
    {
        if (solids.Count < 2 || side.Loops.Length == 0) return true;
        var steps = Math.Clamp((int)((b - a).Length / 0.3), 1, 60);
        var inside = new SolidCurveIntersectionOptions { ResultType = SolidCurveIntersectionMode.CurveSegmentsInside };
        return Enumerable.Range(0, steps + 1).Select(i => a + (b - a) * ((double)i / steps)).Any(p =>
        {
            var foot = Foot(side, p);
            if ((p - foot).Length > within) return false;
            Spot near = foot + side.Normal * (side.Deep + 0.01), far = foot + side.Normal * (side.Deep + 0.03);
            var outwards = Line.CreateBound(new(near.X, near.Y, near.Z), new(far.X, far.Y, far.Z));
            return !solids.Any(s => { using var met = s.IntersectWithCurve(outwards, inside); return met.SegmentCount > 0; });
        });
    }

    /// <summary>The point of a flat face nearest to this one.</summary>
    static Spot Foot(Side side, Spot p)
    {
        if (Inside(side, p)) return p - side.Normal * (p - side.Loops[0][0]).Dot(side.Normal);
        return side.Loops.SelectMany(l => l.Select((q, i) => (Q: q, Way: l[(i + 1) % l.Length] - q))).Select(e =>
            e.Q + e.Way * Math.Clamp((p - e.Q).Dot(e.Way) / Math.Max(1e-12, e.Way.Dot(e.Way)), 0, 1)).MinBy(q => (p - q).Length);
    }

    /// <summary>From a face to the axis of a stretch.</summary>
    /// <param name="enough">Who asks needs no number that is greater than this.</param>
    static double Away(Side side, Spot a, Spot b, double enough)
    {
        if (side.Least(a, b) >= enough) return double.MaxValue;
        if (side.Loops.Length == 0) return Nearest(side, a, b).Away;
        double da = (a - side.Loops[0][0]).Dot(side.Normal), db = (b - side.Loops[0][0]).Dot(side.Normal), least = double.MaxValue;
        if (Inside(side, a)) least = Math.Min(least, Math.Abs(da));
        if (Inside(side, b)) least = Math.Min(least, Math.Abs(db));
        if (da * db < 0 && Inside(side, a + (b - a) * (da / (da - db)))) return 0;
        foreach (var loop in side.Loops)
            for (int i = 0; i < loop.Length; i++) least = Math.Min(least, Spot.Between(a, b, loop[i], loop[(i + 1) % loop.Length]));
        return least;
    }

    /// <summary>
    /// How far a curved face is from an axis, and from which of its points. Revit measures it from points only, so the axis is asked every few
    /// centimetres, and where it comes nearest to the middle of a round one: a bar goes past a small hole between two of those points.
    /// </summary>
    static (double Away, Spot At) Nearest(Side side, Spot a, Spot b)
    {
        var steps = Math.Max(1, (int)Math.Ceiling((b - a).Length / 0.25));
        var asked = Enumerable.Range(0, steps + 1).Select(i => (double)i / steps);
        if (side.Face is CylindricalFace round)
        {
            Spot way = side.Place.OfVector(round.Axis), from = a - side.Place.OfPoint(round.Origin), by = b - a;
            (from, by) = (from - way * from.Dot(way), by - way * by.Dot(way));
            if (by.Length > 1e-9) asked = asked.Append(Math.Clamp(-from.Dot(by) / by.Dot(by), 0, 1));
        }
        return asked.Select(t => a + (b - a) * t).Select(p => (Away: side.Foot(p) is { } foot ? (p - foot).Length - side.Deep : double.MaxValue, At: p)).MinBy(p => p.Away);
    }

    /// <summary>From a face to the end stretch of a bar as it is, cut square; not above zero where they meet.</summary>
    static double Square(Side side, Stretch bar)
    {
        var least = double.MaxValue;
        if (side.Loops.Length == 0)
        {
            // From the bar to the face and back again, till they come no nearer.
            foreach (var start in new[] { Nearest(side, bar.A, bar.B).At, bar.A, bar.B })
            {
                var (at, way) = (start, double.MaxValue);
                for (int i = 0; i < 40 && side.Foot(at) is { } foot; i++)
                {
                    at = bar.Near(foot);
                    var now = (foot - at).Length;
                    if (way - now < 1e-6) break;
                    way = now;
                }
                if (way < double.MaxValue) least = Math.Min(least, way - side.Deep);
            }
            return least;
        }
        var (n, along) = (side.Normal, (bar.B - bar.A).Unit);
        double da = (bar.A - side.Loops[0][0]).Dot(n), db = (bar.B - side.Loops[0][0]).Dot(n);
        if (da * db < 0 && Inside(side, bar.A + (bar.B - bar.A) * (da / (da - db)))) return 0;
        foreach (var (end, off, cut) in new[] { (bar.A, da, bar.CutA), (bar.B, db, bar.CutB) })
        {
            // Of a flat end its rim comes nearest, of a round one the point straight ahead.
            var rim = (cut ? n - along * n.Dot(along) : n).Unit * bar.Radius;
            if (Inside(side, off > 0 ? end - rim : end + rim)) least = Math.Min(least, Math.Abs(off) - rim.Dot(n));
        }
        foreach (var loop in side.Loops)
            for (int i = 0; i < loop.Length; i++) least = Math.Min(least, bar.From(loop[i], loop[(i + 1) % loop.Length]));
        return least;
    }

    /// <summary>Whether a point stands over the face, holes left out.</summary>
    static bool Inside(Side side, Spot p)
    {
        // The two axes in which the face is seen the widest.
        var n = side.Normal;
        var drop = Math.Abs(n.X) > Math.Abs(n.Y) && Math.Abs(n.X) > Math.Abs(n.Z) ? 0 : Math.Abs(n.Y) > Math.Abs(n.Z) ? 1 : 2;
        // Along the normal onto the face first: one that leans is seen askew.
        p -= n * (p - side.Loops[0][0]).Dot(n);
        (double U, double V) Flat(Spot s) => drop == 0 ? (s.Y, s.Z) : drop == 1 ? (s.X, s.Z) : (s.X, s.Y);
        var (u, v) = Flat(p);
        var within = false;
        foreach (var loop in side.Loops)
            for (int i = 0; i < loop.Length; i++)
            {
                var ((au, av), (bu, bv)) = (Flat(loop[i]), Flat(loop[(i + 1) % loop.Length]));
                if (av > v != bv > v && u < (bu - au) * (v - av) / (bv - av) + au) within = !within;
            }
        return within;
    }

    /// <summary>How much of the bar's axis is out of the concrete.</summary>
    public double Out(Rod rod) => Math.Max(0, rod.Length - Held(solids, rod.Curves));

    /// <summary>How much of these lines lies in these bodies.</summary>
    public static double Held(IEnumerable<Solid> solids, IEnumerable<Curve> lines)
    {
        var inside = new SolidCurveIntersectionOptions { ResultType = SolidCurveIntersectionMode.CurveSegmentsInside };
        double held = 0;
        foreach (var solid in solids)
            foreach (var curve in lines)
            {
                using var met = solid.IntersectWithCurve(curve, inside);
                held += Enumerable.Range(0, met.SegmentCount).Sum(i => met.GetCurveSegment(i).Length);
            }
        return held;
    }

    /// <summary>Where a row of bars lies when none of them has any part in the body of the element itself; null when one has.</summary>
    public Elsewhere? Away(IEnumerable<IEnumerable<Curve>> bars)
    {
        static bool In(IEnumerable<Solid> solids, IEnumerable<Curve> lines) => Held(solids, lines).Mm() > Sheet.LengthTolerance;
        var lines = new List<Curve>();
        foreach (var bar in bars.Select(b => b.ToList()))
        {
            if (In(bodies[0].Solids, bar)) return null;
            lines.AddRange(bar);
        }
        if (lines.Count == 0) return null;
        var there = bodies.Skip(1).Where(b => In(b.Solids, lines)).Select(b => b.Of).ToList();
        var cutters = there.Where(e => Joints.Cuts(e, host)).ToList();
        // A family tells what it was before it was cut; of a wall or a slab it is taken so.
        if (cutters.Count == 0 || host is FamilyInstance f && !In(Block.Whole(f), lines)) return new(host, there, false);
        // The ends of a beam lie in columns, and those stay whole.
        var lower = cutters.Where(e => Joints.Rank(e) < Joints.Rank(host)).ToList();
        return new(host, lower.Count > 0 ? lower : cutters, true);
    }

    /// <summary>Who has cut out of the element a place of this bar that nobody has now; null when the bar goes out for another reason.</summary>
    public Elsewhere? Gone(Rod rod)
    {
        if (host is not FamilyInstance f || (rod.Length - Held(Block.Whole(f), rod.Curves)).Mm() > Out(rod).Mm() - Sheet.LengthTolerance) return null;
        return Joints.Rings(host) is { Count: > 0 } by ? new(host, by, true) : null;
    }
}

/// <summary>How much bars weigh: by the nominal diameter and the density of the steel of their type. Where the type tells no density, nothing is made up.</summary>
static class Weight
{
    /// <summary>Kilogrammes in a cubic metre.</summary>
    public static double? Density(Document doc, ElementId? material)
    {
        if (material is null || doc.GetElement(material) is not Material m) return null;
        var told = (doc.GetElement(m.StructuralAssetId) as PropertySetElement)?.GetStructuralAsset().Density;
        return told is > 0 and var density ? UnitUtils.ConvertFromInternalUnits(density, UnitTypeId.KilogramsPerCubicMeter) : null;
    }

    public static double? PerMetre(RebarBarType type) =>
        Density(type.Document, type.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM)?.AsElementId()) is { } density
            ? Math.Round(density * Math.PI / 4 * Math.Pow(type.BarNominalDiameter.Mm() / 1000, 2), 4) : null;
}
