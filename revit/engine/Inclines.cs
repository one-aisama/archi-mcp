using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A straight line in a vertical cut, Z = K·X + B, millimetres.</summary>
/// <param name="L">How the plane it belongs to rises across the cut.</param>
readonly record struct Slope(double K, double B, double L = 0)
{
    public double At(double x) => K * x + B;
    public double Cos => 1 / Math.Sqrt(1 + K * K);
    /// <summary>The parallel one this far above, measured across.</summary>
    public Slope Above(double off) => this with { B = B + off * Math.Sqrt(1 + K * K + L * L) };
    public double Meets(Slope other) => (other.B - B) / (K - other.K);
    public bool Goes(Slope other, double x) => Math.Abs(K - other.K) < 1e-4 && Math.Abs(At(x) - other.At(x)) < 0.5;
}

/// <summary>
/// A straight flight of a stair or a ramp, with what it goes on into at both ends, seen in vertical cuts along it. X goes the way it
/// rises, Y to its left, Z is the height in the model; millimetres.
/// </summary>
sealed class Incline
{
    /// <summary>Foot: where the flight stands with a flat end on what is below.</summary>
    public enum Sort { Flight, Landing, Foot, Support }

    /// <summary>A part of the cut with an even underside.</summary>
    /// <param name="High">Along the underside and below all that sticks up: for steps, the line through their inner corners.</param>
    /// <param name="Over">From where to where the top of a level part goes: as far as the risers, and not where the undersides meet.</param>
    /// <param name="Under">The face below. All the flights that come to one landing have the same.</param>
    public sealed record Plate(Sort Kind, double From, double To, Slope Low, Slope High, (double From, double To) Over, (int Body, int Face) Under)
    {
        /// <summary>How high the concrete is along it: a beam may go on a little behind the end of the landing on it.</summary>
        public List<(double From, double To, double Z)> Tops { get; init; } = [];
    }

    /// <param name="L">How Z changes with Y; K and B are as in a slope.</param>
    sealed record Side((int Body, int Face) Id, bool IsLow, double K, double L, double B, (double X, double Y)[][] Loops);
    /// <param name="Mine">The underside of the stair itself in it; null when there is only what holds the stair.</param>
    /// <param name="Rest">The top of what holds it there.</param>
    sealed record Piece(double From, double To, Slope Low, Slope High, (int Body, int Face) Under, Slope? Mine, Slope? Rest);

    /// <summary>What is steeper is a riser or an end, not a slab.</summary>
    const double Steep = 2, Flat = 0.005;

    readonly List<(Element Of, Solid Body)> bodies;
    readonly List<Side> sides = [];
    readonly Dictionary<double, (List<Plate>, List<(double, double, double)>)> seen = [];
    readonly double middle;

    public Transform Axes { get; }
    public double Half { get; }
    public Slope Low { get; }

    /// <summary>The flights of an element from the lowest up: slabs with a flat underside that rises.</summary>
    /// <param name="supports">What it rests on: flights go on into them as into landings.</param>
    public static List<Incline> Of(Element host, IEnumerable<Element> supports)
    {
        // Of a ramp with a screed or insulation only the concrete holds bars. What a flight rests on stays whole: it stands on the very top of it.
        var bodies = supports.Prepend(host).SelectMany(e => (e.Id == host.Id && CoreLayer.Of(e)?.Of(e, Plan.Bodies(e)) is { } core ? core : Plan.Bodies(e)).Select(b => (e, b))).ToList();
        var under = bodies.Where(b => b.e == host).SelectMany(b => b.b.Faces.OfType<PlanarFace>()).Where(f => f.FaceNormal.Z is < -0.44 and > -0.99995).ToList();
        var found = new List<Incline>();
        while (under.MaxBy(f => f.Area) is { } first)
        {
            var axes = AxesOf(first);
            // A landing goes on with a piece of the same plane.
            (double From, double To) Wide(PlanarFace f) => Points(f, axes).SelectMany(l => l).Select(p => p.Y).ToList() is var y ? (y.Min(), y.Max()) : default;
            var (right, left) = Wide(first);
            var same = under.Where(f => f.FaceNormal.DotProduct(first.FaceNormal) > 1 - 1e-8 && Math.Abs((f.Origin - first.Origin).DotProduct(first.FaceNormal)).Mm() < 1
                && Wide(f) is var w && Math.Min(w.To, left) - Math.Max(w.From, right) > 10).ToList();
            under.RemoveAll(same.Contains);
            if (UnitUtils.ConvertFromInternalUnits(first.Area, UnitTypeId.SquareMeters) > 0.1) found.Add(new(axes, bodies, first, (left + right) / 2, (left - right) / 2));
        }
        return found.OrderBy(i => i.Low.At(i.middle)).ToList();
    }

    static Transform AxesOf(PlanarFace f)
    {
        var x = new XYZ(f.FaceNormal.X, f.FaceNormal.Y, 0).Normalize();
        return new Transform(Transform.Identity) { Origin = new(f.Origin.X, f.Origin.Y, 0), BasisX = x, BasisY = XYZ.BasisZ.CrossProduct(x), BasisZ = XYZ.BasisZ };
    }

    static (double X, double Y)[][] Points(PlanarFace f, Transform axes)
    {
        var back = axes.Inverse;
        static IEnumerable<XYZ> Along(Curve c) => c is not Line ? c.Tessellate().SkipLast(1) : [c.GetEndPoint(0)];
        return f.GetEdgesAsCurveLoops().Select(l => l.SelectMany(Along).Select(back.OfPoint).Select(p => (p.X.Mm(), p.Y.Mm())).ToArray()).ToArray();
    }

    Incline(Transform axes, List<(Element, Solid)> bodies, PlanarFace first, double shift, double half)
    {
        axes.Origin += axes.BasisY * shift.Ft();
        (Axes, Half, this.bodies) = (axes, half, bodies);
        var back = axes.Inverse;
        for (int b = 0; b < bodies.Count; b++)
        {
            var n = 0;
            foreach (var f in this.bodies[b].Body.Faces.OfType<PlanarFace>())
            {
                var (way, at) = (back.OfVector(f.FaceNormal), back.OfPoint(f.Origin));
                if (Math.Abs(way.Z) > 1e-6) sides.Add(new((b, n), way.Z < 0, -way.X / way.Z, -way.Y / way.Z, (at.DotProduct(way) / way.Z).Mm(), Points(f, axes)));
                n++;
            }
        }
        var its = back.OfVector(first.FaceNormal);
        Low = new(-its.X / its.Z, (back.OfPoint(first.Origin).DotProduct(its) / its.Z).Mm());
        var x = Points(first, axes).SelectMany(l => l).Select(p => p.X).ToList();
        middle = (x.Min() + x.Max()) / 2;
    }

    public XYZ At(double x, double y, double z) => Axes.OfPoint(new(x.Ft(), y.Ft(), z.Ft()));
    public (double X, double Y) Seen(XYZ p) => Axes.Inverse.OfPoint(p) is var q ? (q.X.Mm(), q.Y.Mm()) : default;
    public Element Of(Plate p) => bodies[p.Under.Body].Of;
    public (double X, double Y)[] Outline((int Body, int Face) under) => sides.First(s => s.Id == under).Loops.MaxBy(l => l.Max(p => p.X) - l.Min(p => p.X))!;

    /// <summary>Whether a part of this cut is that flight: those that go straight on one from another are all in one cut.</summary>
    public bool Shows(Plate p, Incline flight)
    {
        if (p.Kind != Sort.Flight || flight.Axes.BasisX.DotProduct(Axes.BasisX) < 0.999 || Math.Abs(p.Low.K - flight.Low.K) > 1e-3) return false;
        var (x, (there, aside)) = ((p.From + p.To) / 2, flight.Seen(At((p.From + p.To) / 2, 0, 0)));
        return Math.Abs(aside) < flight.Half && Math.Abs(p.Low.At(x) - flight.Low.At(there)) < 1;
    }

    /// <summary>The parts of the cut this far to the left of the middle, one after another the way it rises.</summary>
    public List<Plate> Plates(double y) => Cut(y).Item1;

    /// <summary>The steps in that cut: from the foot of each riser to that of the next one, and how high they are.</summary>
    public List<(double From, double To, double Z)> Treads(double y) => Cut(y).Item2;

    (List<Plate>, List<(double, double, double)>) Cut(double y)
    {
        y = Math.Round(y, 1);
        if (seen.TryGetValue(y, out var known)) return known;
        var chain = Chain(y, []);
        // A beam under the edge of a landing does not part the stair that goes on over it.
        bool Held(Piece p) => bodies[p.Under.Body].Of != bodies[0].Of;
        var inner = chain.Where((p, i) => Held(p) && !chain.Take(i).All(Held) && !chain.Skip(i).All(Held)).Select(p => p.Under.Body).ToHashSet();
        if (inner.Count > 0 && Chain(y, inner) is { Count: > 0 } alone && alone[0].From < chain[0].From + 1 && alone[^1].To > chain[^1].To - 1) chain = alone;
        var tops = chain.Where(p => Math.Abs(p.High.K) < Flat && Math.Abs(p.Low.K) <= Steep).GroupBy(p => Math.Round(p.High.B))
            .Select(g => (From: g.Min(p => p.From), To: g.Max(p => p.To), Z: g.First().High.B)).ToList();
        // How long a step is, told by how high it is: a flight of two or three has more landings and slabs beside it than steps. A ramp has none.
        var rises = tops.OrderBy(t => t.From).Select(t => t.Z).ToList() is var z ? z.Zip(z.Skip(1), (a, b) => b - a).Where(r => r > 1).Order().ToList() : [];
        var tread = rises.Count == 0 || chain.Any(p => p.Low.K > Flat && Math.Abs(p.High.K - p.Low.K) < Flat) ? 0 : rises[(rises.Count - 1) / 2] / Low.K;
        // A thick landing begins under the last step of the flight below: its top is not there.
        bool Step(Slope high) => Math.Abs(high.K) < Flat && tops.Any(t => Math.Abs(t.Z - high.B) < 0.5 && t.To - t.From <= 1.5 * tread);
        Slope Lower(Slope a, Slope b) => Step(a) != Step(b) ? Step(a) ? b : a : a.B < b.B ? a : b;
        var plates = new List<Plate>();
        bool Own(Plate p) => p.Kind != Sort.Support;
        foreach (var p in chain.Where(p => Math.Abs(p.Low.K) <= Steep).Select(Level))
        {
            var kind = bodies[p.Under.Body].Of != bodies[0].Of ? Sort.Support : Math.Abs(p.Low.K) < Flat ? Sort.Landing : Sort.Flight;
            var high = new Slope(p.Low.K, Math.Min(p.High.At(p.From) - p.Low.K * p.From, p.High.At(p.To) - p.Low.K * p.To), p.High.L);
            // The first steps stand on what holds the stair and are not its top.
            if (kind == Sort.Support && !plates.Any(Own) && Step(high) && p.Rest is { } rest) high = rest;
            if (plates.Count > 0 && plates[^1] is var last && last.Kind == kind && last.Low.Goes(p.Low, p.From))
            {
                // A slab may go on behind the wall on it, far below the stair: what counts is the top beside the stair.
                var top = kind != Sort.Support ? Lower(last.High, high) : plates.Any(Own) ? last.High : high;
                plates[^1] = last with { To = p.To, High = top, Under = p.To - p.From > last.To - last.From ? p.Under : last.Under };
            }
            else plates.Add(new(kind, p.From, p.To, p.Low, high, default, p.Under));
        }
        // A beam under a landing does not part it.
        for (int i = plates.Count - 2; i > 0; i--)
            if (!Own(plates[i]) && Own(plates[i - 1]) && Own(plates[i + 1]) && plates[i - 1].Low.Goes(plates[i + 1].Low, plates[i].From))
            {
                plates[i - 1] = plates[i - 1] with { To = plates[i + 1].To, High = Lower(plates[i - 1].High, plates[i + 1].High) };
                plates.RemoveRange(i, 2);
                i--;
            }
        // Between two supports there may be no inner corner at all, and bars pass under the one before. A slab that lies lower than the steps, under the
        // finish of the floor, makes no such corner: bars turn down before the front of the first step.
        plates = plates.Select((p, i) => p.Kind != Sort.Flight ? p : p with { High = p.High with { B = tops.Where(t => t.To > p.From - 1.1 * tread && t.To < p.To + 1).Select(t => (t.Z, B: t.Z - p.Low.K * t.To))
            .Where(c => !(i > 0 && plates[i - 1] is { Kind: Sort.Support } on && Math.Abs(on.High.B - c.Z) < 1 && c.B < p.High.B - 1)).Select(c => c.B).Append(p.High.B).Min() } }).ToList();
        // A level end under a step is no landing, only the way the flight stands on what holds it.
        foreach (var (i, next, x) in plates.Count > 1 ? new[] { (0, 1, plates[0].From), (plates.Count - 1, plates.Count - 2, plates[^1].To) } : [])
            if (plates[i].Kind == Sort.Landing && plates[next].Kind == Sort.Flight && !tops.Any(t => t.From < x + 1 && t.To > x - 1 && t.To - t.From > 1.5 * tread))
                plates[i] = plates[i] with { Kind = Sort.Foot };
        plates = plates.Select(p => p with
        {
            Over = tops.Where(t => Math.Abs(p.High.K) < Flat && Math.Abs(t.Z - p.High.B) < 1).Select(t => (t.From, t.To)).FirstOrDefault((p.From, p.To)),
            Tops = chain.Where(c => c.From > p.From - 0.1 && c.To < p.To + 0.1).Select(c => (c.From, c.To, Math.Min(c.High.At(c.From), c.High.At(c.To)))).ToList(),
        }).ToList();
        var levels = plates.Where(p => p.Kind is Sort.Landing or Sort.Support).ToList();
        return seen[y] = (plates, tops.Where(t => !levels.Any(p => Math.Abs(p.High.B - t.Z) < 1)).OrderBy(t => t.From).ToList());
    }

    /// <summary>The underside of a flight that comes to a landing from aside goes on into it as a wedge. The bars there keep to the level of the others.</summary>
    Piece Level(Piece p)
    {
        if (Math.Abs(p.Low.K) >= Flat || Math.Abs(p.Low.L) < Flat) return p;
        var at = (p.From + p.To) / 2;
        var all = sides.Where(s => s.Id.Body == p.Under.Body && s.IsLow && Math.Abs(s.K) < Flat && Math.Abs(s.L) < Flat && s.B > p.Low.At(at) - 0.5 && s.B < p.High.At(at)).ToList();
        return all.MinBy(s => s.B) is { } main ? p with { Low = new(0, main.B), Under = main.Id } : p;
    }

    /// <summary>The concrete that hangs together with the flight, between verticals where its lower or upper side changes.</summary>
    /// <param name="without">Bodies left out of it.</param>
    List<Piece> Chain(double y, HashSet<int> without)
    {
        var cuts = new List<(Side Of, double From, double To, Slope Line)>();
        foreach (var s in sides.Where(s => !without.Contains(s.Id.Body)))
        {
            var met = s.Loops.SelectMany(l => l.Select((a, i) => (A: a, B: l[(i + 1) % l.Length]))).Where(e => (e.A.Y > y) != (e.B.Y > y))
                .Select(e => e.A.X + (e.B.X - e.A.X) * (y - e.A.Y) / (e.B.Y - e.A.Y)).Order().ToList();
            for (int i = 1; i < met.Count; i += 2) if (met[i] - met[i - 1] > 0.05) cuts.Add((s, met[i - 1], met[i], new(s.K, s.B + s.L * y, s.L)));
        }
        var crossed = from a in cuts from b in cuts where a.Of.Id.Body < b.Of.Id.Body && Math.Abs(a.Line.K - b.Line.K) > 1e-6
            let x = a.Line.Meets(b.Line) where x > Math.Max(a.From, b.From) && x < Math.Min(a.To, b.To) select x;
        var all = cuts.SelectMany(c => new[] { c.From, c.To }).Concat(crossed).Order().ToList();
        var ends = all.Where((x, i) => i == 0 || x - all[i - 1] > 0.05).ToList();
        List<Piece> Between(double from, double to)
        {
            var (at, here, whole) = ((from + to) / 2, new List<Piece>(), new List<Piece>());
            foreach (var body in cuts.Where(c => c.From < at && c.To > at).GroupBy(c => c.Of.Id.Body))
            {
                var (lines, own) = (body.OrderBy(c => c.Line.At(at)).ToList(), bodies[body.Key].Of == bodies[0].Of);
                for (int i = 1; i < lines.Count; i++)
                    if (lines[i - 1].Of.IsLow && !lines[i].Of.IsLow)
                        here.Add(new(from, to, lines[i - 1].Line, lines[i].Line, lines[i - 1].Of.Id, own ? lines[i - 1].Line : null, own ? null : lines[i].Line));
            }
            double Z(Slope? s) => s?.At(at) ?? double.MinValue;
            // Bodies that touch are one piece of concrete. They come from the lowest up.
            foreach (var next in here.OrderBy(p => p.Low.At(at)))
                if (whole.Count == 0 || next.Low.At(at) > whole[^1].High.At(at) + 1) whole.Add(next);
                else if (whole[^1] is var last) whole[^1] = last with
                {
                    High = Z(next.High) > Z(last.High) ? next.High : last.High,
                    Rest = Z(next.Rest) > Z(last.Rest) ? next.Rest : last.Rest,
                    Mine = last.Mine ?? next.Mine,
                };
            return whole;
        }
        var start = ends.FindLastIndex(x => x < middle);
        if (start < 0 || start + 1 >= ends.Count || Between(ends[start], ends[start + 1]).MinBy(p => Math.Abs(p.Low.At(middle) - Low.At(middle))) is not { } its) return [];
        var chain = new List<Piece> { its };
        foreach (var way in new[] { 1, -1 })
            for (int k = start + way; k >= 0 && k + 1 < ends.Count; k += way)
            {
                var (last, x) = way > 0 ? (chain[^1], ends[k]) : (chain[0], ends[k + 1]);
                // A flight rises away from the slab it stands on: the stair is where its own underside goes on. Over the foot of a riser its nosing hangs: that is not the slab.
                bool GoesOn(Piece p) => p.Mine is { } mine && Math.Abs(mine.K) <= Steep && last.Mine is { } before && Math.Abs(mine.At(x) - before.At(x)) < 1;
                if (Between(ends[k], ends[k + 1]).Where(p => Math.Min(p.High.At(x), last.High.At(x)) - Math.Max(p.Low.At(x), last.Low.At(x)) > 1)
                    .OrderByDescending(GoesOn).ThenBy(p => p.Low.At(x)).FirstOrDefault() is not { } next) break;
                chain.Insert(way > 0 ? chain.Count : 0, next);
            }
        return chain;
    }

    /// <summary>The stretches of its own concrete on a line through this place, in millimetres from it, and how squarely the line goes out of it: 1 is straight through a face.</summary>
    public List<(double From, double To, double LeanFrom, double LeanTo)> Through(XYZ at, XYZ way)
    {
        const double Far = 100;
        using var line = Line.CreateBound(at - way * Far, at + way * Far);
        using var inside = new SolidCurveIntersectionOptions { ResultType = SolidCurveIntersectionMode.CurveSegmentsInside };
        var found = new List<(double From, double To)>();
        foreach (var (_, body) in bodies.Where(b => b.Of == bodies[0].Of))
        {
            using var met = body.IntersectWithCurve(line, inside);
            found.AddRange(Enumerable.Range(0, met.SegmentCount).Select(met.GetCurveSegment).Select(c => ((c.GetEndPoint(0) - at).DotProduct(way).Mm(), (c.GetEndPoint(1) - at).DotProduct(way).Mm())));
        }
        var whole = new List<(double From, double To)>();
        foreach (var s in found.OrderBy(s => s.From))
            if (whole.Count > 0 && s.From < whole[^1].To + 1) whole[^1] = (whole[^1].From, Math.Max(whole[^1].To, s.To));
            else whole.Add(s);
        double Lean(double x)
        {
            var p = at + way * x.Ft();
            var met = bodies.Where(b => b.Of == bodies[0].Of).SelectMany(b => b.Body.Faces.OfType<PlanarFace>()).Where(f => f.Project(p) is { } q && q.Distance.Mm() < 0.5)
                .Select(f => Math.Abs(f.FaceNormal.DotProduct(way))).Where(v => v > 0.1).ToList();
            return met.Count == 0 ? 1 : met.Min();
        }
        return whole.Select(s => (s.From, s.To, Lean(s.From), Lean(s.To))).ToList();
    }
}
