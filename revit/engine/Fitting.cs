using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// What a straight wall has to look like from the side to end exactly under a roof or to stand on a relief, worked out
/// from their real bodies. Revit attaches walls only by hand, so the outline is drawn instead, and drawn again when the
/// roof has changed. Along the thickness of the wall the roof may slope too: then the wall is drawn up to the highest
/// place there and joined, and the roof cuts off the rest, as far as the roof is thick: out of its upper side the wall may
/// not come. Glass is not cut by a roof, so it goes up to the lowest place.
/// </summary>
sealed class Fitting
{
    /// <summary>In what depth the bodies are cut, parts of the thickness of the wall.</summary>
    static readonly double[] Depths = [0, 0.25, 0.5, 0.75, 1];

    public readonly Figure Outline;
    /// <summary>The ones that have to cut the wall, or it would stick into them.</summary>
    public readonly HashSet<Element> Cutters = [];
    /// <summary>Why the wall can only touch what it goes under, in words.</summary>
    public readonly string? Rough;

    /// <summary>A part of a line on a section, going one way along the wall. Feet: along the wall from its start, and absolute heights.</summary>
    sealed class Edge(Curve line, double from, double to, bool overBody, Element? of)
    {
        public double From => from;
        public double To => to;
        /// <summary>The body is under it.</summary>
        public bool OverBody => overBody;
        public Element? Of => of;
        public bool Straight => line is Line;
        public Edge Lower(double by) => new(line.CreateTransformed(Transform.CreateTranslation(XYZ.BasisY * -by)), from, to, overBody, of);

        public double At(double x)
        {
            if (line is Arc arc)
            {
                double rise = Math.Sqrt(Math.Max(0, arc.Radius * arc.Radius - (x - arc.Center.X) * (x - arc.Center.X)));
                return arc.Center.Y + (Middle(arc).Y > arc.Center.Y ? rise : -rise);
            }
            XYZ a = line.GetEndPoint(0), way = line.GetEndPoint(1) - a;
            return a.Y + (x - a.X) * way.Y / way.X;
        }

        XYZ Middle(Arc arc) => new[] { 1.0, -1 }.Select(side => new XYZ((from + to) / 2, arc.Center.Y + side * Math.Sqrt(Math.Max(0, arc.Radius * arc.Radius - Math.Pow((from + to) / 2 - arc.Center.X, 2))), 0)).MinBy(arc.Distance)!;
        public Curve Part(XYZ a, XYZ b) => line is Arc && (a.X + b.X) / 2 is var x ? Arc.Create(a, b, new(x, At(x), 0)) : Line.CreateBound(a, b);
    }

    /// <summary>A wall as this has to know it.</summary>
    /// <param name="Outline">From the side, feet along the wall from its start and absolute heights.</param>
    /// <param name="Side">An upright plane in the wall, so many millimetres deep.</param>
    sealed record Upstand(double LengthMm, double ThicknessMm, Figure Outline, Func<double, Transform> Side, bool Glass)
    {
        public static Upstand Of(Wall wall)
        {
            if (wall.WallType.Kind == WallKind.Curtain) return OfGlass(wall);
            var shape = new WallShape(wall);
            if (shape.RadiusMm != 0) throw Round();
            if (shape.LeanDeg != 0) throw new Refusal("not_supported", "Archi does not fit a slanted wall to a roof: its top can only be level");
            if (shape.Odd is { } odd) throw new Refusal("not_supported", $"The profile of this wall cannot be read: {odd}");
            return new(shape.LengthMm, shape.ThicknessMm, shape.Outline ?? Figure.Box(0, shape.BottomMm.Ft(), shape.LengthMm.Ft(), shape.TopMm.Ft()), shape.Side, false);
        }

        /// <summary>As deep as its mullions and panels are: of each type one is measured.</summary>
        static Upstand OfGlass(Wall wall)
        {
            var shape = new CurtainShape(wall);
            if (shape.Axis is not Line line) throw Round();
            var (from, across) = (line.GetEndPoint(0), line.Direction.CrossProduct(XYZ.BasisZ));
            var off = CurtainShape.PartsOf(wall).Select(wall.Document.GetElement).OfType<Element>().DistinctBy(e => e.GetTypeId()).SelectMany(Plan.Bodies).SelectMany(b => b.Edges.Cast<Autodesk.Revit.DB.Edge>())
                .Select(e => (e.Evaluate(0) - from).DotProduct(across)).Append(0).ToList();
            return new(shape.LengthMm, Math.Max(1, (off.Max() - off.Min()).Mm()), shape.Outline ?? Figure.Box(0, shape.BottomMm.Ft(), shape.LengthMm.Ft(), (shape.BottomMm + shape.HeightMm).Ft()),
                deep => WallShape.Upright(Plan.Down(from) + across * (off.Min() + deep.Ft()), line.Direction), true);
        }

        static Refusal Round() => new("not_supported", "Revit does not allow drawing a profile on an arc wall, its top can only be level");
    }

    public Fitting(Wall wall, IReadOnlyList<Element> over, IReadOnlyList<Element> under)
    {
        var shape = Upstand.Of(wall);
        double length = shape.LengthMm.Ft();
        var now = Edges(shape.Outline, null).ToList();
        var (above, below) = (Bodies(over), Bodies(under));
        var cuts = Depths.Select(d => Math.Clamp(d * shape.ThicknessMm, Sheet.LengthTolerance, shape.ThicknessMm - Sheet.LengthTolerance)).Select(shape.Side)
            .Select(side => (Over: Sections(above, side), Under: Sections(below, side))).ToList();
        var places = Places(length, [.. now, .. cuts.SelectMany(c => c.Over.Concat(c.Under))]);

        // On every piece between two places the same edges are the nearest ones.
        Edge Kept(double x, bool top) => now.Where(e => e.OverBody == top && Spans(e, x)).ToList() is [var only] ? only
            : throw new Refusal("not_supported", $"The wall profile at {x.Mm()} mm from the start does not consist of one bottom and one top. Name them yourself with the wall.change command, field contour_mm");
        List<Edge> Next(Func<(List<Edge> Over, List<Edge> Under), List<Edge>> of, double x, bool top) =>
            cuts.Select(c => of(c).Where(e => e.OverBody != top && Spans(e, x))).Select(found => top ? found.MinBy(e => e.At(x)) : found.MaxBy(e => e.At(x))).OfType<Edge>().ToList();
        Edge? Above(Edge edge, double x) => cuts.Where(c => c.Over.Contains(edge)).SelectMany(c => c.Over).Where(e => e.OverBody && e.Of == edge.Of && Spans(e, x) && e.At(x) > edge.At(x)).MinBy(e => e.At(x));

        var pieces = places.Zip(places.Skip(1)).Select(p => (From: p.First, To: p.Second, Middle: (p.First + p.Second) / 2)).ToList();
        var tops = pieces.Select(p => over.Count == 0 ? [Kept(p.Middle, true)] : Next(c => c.Over, p.Middle, true)).ToList();
        var bottoms = pieces.Select(p => under.Count == 0 ? [Kept(p.Middle, false)] : Next(c => c.Under, p.Middle, false)).ToList();
        foreach (var (found, where) in new[] { (tops, "Above the wall"), (bottoms, "Below the wall") })
            if (found.FindIndex(f => f.Count == 0) is var bare and >= 0)
                throw new Refusal("bad_args", $"{where}, from {pieces[bare].From.Mm()} to {pieces[Enumerable.Range(bare, pieces.Count - bare).TakeWhile(i => found[i].Count == 0).Last()].To.Mm()} mm along it, there is none of the named elements. Name everything it reaches, or make it shorter");
        // Only what hangs over all the thickness of the wall can cut it.
        bool whole = over.Count == 0 || tops.All(t => t.Count == cuts.Count), cut = over.Count > 0 && whole && !shape.Glass;
        // Higher than this the wall would come out of the roof: the lowest place of its upper side across the wall, and a hair less.
        var outs = pieces.Zip(tops).Select(p => cut ? p.Second.Select(e => Above(e, p.First.Middle)).OfType<Edge>().MinBy(e => e.At(p.First.Middle)) : null).ToList();
        var capped = outs.OfType<Edge>().Distinct().ToDictionary(e => e, e => e.Lower(2.0.Ft()));
        double gap = 0;
        var chosen = pieces.Zip(tops, outs).Select(p =>
        {
            var (piece, edges, x) = (p.First, p.Second, p.First.Middle);
            if (!cut) return edges.MinBy(e => e.At(x))!;
            var high = edges.MaxBy(e => e.At(x))!;
            if (p.Third is not { } most || capped[most] is var cap && high.At(x) <= cap.At(x)) return high;
            gap = Math.Max(gap, Math.Max(high.At(piece.From) - cap.At(piece.From), high.At(piece.To) - cap.At(piece.To)).Mm());
            return cap;
        }).ToList();
        if (cut) foreach (var backwards in new[] { false, true }) Straighten(backwards);

        // In a corner under a hip the slope of the neighbour comes down over the end of the wall. The roof cuts that off as well, so there the
        // wall is drawn as it goes on before: Revit does not keep walls joined when both ends in a corner are drawn aslant and cut by a roof.
        void Straighten(bool backwards)
        {
            var way = Enumerable.Range(0, pieces.Count).Select(i => backwards ? pieces.Count - 1 - i : i).ToList();
            var ends = way.TakeWhile(i => (backwards ? length - pieces[i].From : pieces[i].To).Mm() <= 1.5 * shape.ThicknessMm).ToList();
            // A step of a flat slab is no slope: the wall goes round it.
            if (ends.Count == pieces.Count || ends.All(i => Math.Abs(chosen[i].At(pieces[i].From) - chosen[i].At(pieces[i].To)).Mm() < 1) || chosen[way[ends.Count]] is not { Straight: true } next) return;
            bool Fits(int i, double x) => next.At(x) >= chosen[i].At(x) - 0.01.Ft() && (outs[i] is not { } most || next.At(x) <= capped[most].At(x) + 0.01.Ft());
            if (!ends.All(i => Fits(i, pieces[i].From) && Fits(i, pieces[i].To))) return;
            foreach (var i in ends)
            {
                chosen[i] = next;
                Cutters.UnionWith(tops[i].Select(e => e.Of!));
            }
        }

        double rise = 0;
        var sides = new List<Curve>();
        void Add(XYZ a, XYZ b, Edge? along = null) { if (a.DistanceTo(b).Mm() > 1e-3) sides.Add(along?.Part(a, b) ?? Line.CreateBound(a, b)); }
        List<(XYZ From, XYZ To, Edge Edge)> Chain(IEnumerable<Edge> chosen)
        {
            var chain = new List<(XYZ From, XYZ To, Edge Edge)>();
            foreach (var (p, edge) in pieces.Zip(chosen))
            {
                XYZ a = new(p.From, edge.At(p.From), 0), b = new(p.To, edge.At(p.To), 0);
                if (chain.Count > 0 && ReferenceEquals(chain[^1].Edge, edge)) chain[^1] = (chain[^1].From, b, edge);
                // Two edges that nearly meet do meet: a step lower than a millimetre is nobody's intention.
                else chain.Add((chain.Count > 0 && chain[^1].To.DistanceTo(a).Mm() < 1 ? chain[^1].To : a, b, edge));
            }
            return chain;
        }
        var top = Chain(chosen);
        var low = Chain(pieces.Zip(bottoms).Select(p => p.Second.MinBy(e => e.At(p.First.Middle))!));
        foreach (var x in pieces.Select(p => p.Middle))
            if (top.First(t => t.To.X >= x).Edge.At(x) - low.First(t => t.To.X >= x).Edge.At(x) < 1.0.Ft())
                throw new Refusal("bad_args", $"At {x.Mm()} mm from the start of the wall the top would be below its bottom");
        foreach (var (edges, i) in tops.Select((t, i) => (t, i)))
        {
            double x = pieces[i].Middle, apart = (edges.Max(e => e.At(x)) - edges.Min(e => e.At(x))).Mm();
            if (apart <= Sheet.LengthTolerance) continue;
            if (cut) Cutters.UnionWith(edges.Select(e => e.Of!));
            rise = Math.Max(rise, apart);
        }
        Rough = !whole ? "The wall is not covered over its full thickness. Its top is set at the lowest place under what was named"
            : shape.Glass && rise > 0 ? $"Across the curtain wall, what it goes under rises by {Wire.Tidy(rise)} mm, and a roof does not trim the glass. The top of the curtain wall is set at the lowest place"
            : gap > 3 ? $"Across the wall, what it goes under rises by {Wire.Tidy(rise)} mm, which is more than its thickness: any higher the wall would come out of it. On one side a gap of up to {Math.Round(gap)} mm remains" : null;
        XYZ? before = null;
        foreach (var (from, to, edge) in low.Concat(top.AsEnumerable().Reverse().Select(t => (t.To, t.From, t.Edge))))
        {
            if (before is not null) Add(before, from);
            Add(from, to, edge);
            before = to;
        }
        Add(before!, low[0].From);
        Outline = Figure.Drawn(sides, Transform.Identity).Single();
    }

    /// <summary>The wall looks so already.</summary>
    public bool Stands(Wall wall) => Outline.Is(Upstand.Of(wall).Outline);

    /// <summary>Measures on upright lines through a wall whether its top touches what it goes under. Tells the first place where it does not.</summary>
    public static string? Off(Wall wall, IReadOnlyList<Element> over, IReadOnlyList<Element> under)
    {
        // Glass has no body of its own, and its outline is told by its cells.
        if (wall.WallType.Kind == WallKind.Curtain) return new Fitting(wall, over, under).Stands(wall) ? null : "the curtain wall ends in the wrong place";
        var shape = new WallShape(wall);
        // Next to a corner the wall ends at the other one. Corners are looked at when all of their walls stand.
        var margins = new[] { 0, 1 }.Select(end => WallShape.Meets(wall, end) ? 3 * shape.ThicknessMm : 1).ToList();
        var (itself, covers) = (Plan.Bodies(wall).ToList(), over.SelectMany(Plan.Bodies).ToList());
        foreach (var left in new[] { 0.07, 0.23, 0.41, 0.59, 0.77, 0.93 }.Select(p => p * shape.LengthMm).Where(l => l > margins[0] && l < shape.LengthMm - margins[1]))
            foreach (var deep in new[] { 0.2, 0.5, 0.8 })
            {
                var at = shape.Side(deep * shape.ThicknessMm).OfPoint(new(left.Ft(), 0, 0));
                var (tops, near) = (Plan.Heights(itself, at).ToList(), Plan.Heights(covers, at).ToList());
                if (tops.Count == 0 || near.Count == 0) continue;
                double top = tops.Max(), nearest = near.MinBy(z => Math.Abs(z - top));
                if (Math.Abs(top - nearest).Mm() > 2 * Sheet.LengthTolerance) return $"at {Wire.Tidy(left)} mm from the start the wall ends {top.Mm()} mm above project zero, but it must end at {nearest.Mm()} mm";
            }
        return null;
    }

    /// <summary>
    /// The same at an end where other walls are met. Every place of a corner is filled by one of them, so they are measured together there: up to what this wall
    /// goes under nothing may be missing, and this wall may not stand in it. Tells the worst place, millimetres that are missing or with a minus too many; null when all is well.
    /// </summary>
    public static (double Mm, XYZ At, Wall Other)? Corner(Wall wall, int end, IReadOnlyList<Element> over)
    {
        if (over.Count == 0 || wall.WallType.Kind == WallKind.Curtain || WallShape.Met(wall, end) is not { Count: > 0 } others) return null;
        static double? Top(List<Solid> bodies, XYZ at) => Plan.Heights(bodies, at).Select(z => (double?)z).Max();
        var shape = new WallShape(wall);
        var (itself, covers) = (Plan.Bodies(wall).ToList(), over.SelectMany(Plan.Bodies).ToList());
        // A wall that goes on past this one has a top of its own there, one that ends here too shares the corner.
        var rest = others.Select(w => (Wall: w, Bodies: Plan.Bodies(w).ToList(), Shares: w.WallType.Kind != WallKind.Curtain && WallShape.EndsAt(w, wall))).OrderByDescending(r => r.Shares).ToList();
        double wide = Math.Max(shape.ThicknessMm, others.Max(w => w.Width.Mm()));
        (double Mm, XYZ At, Wall Other)? worst = null;
        // From the far face of the other wall to where Off begins.
        for (int step = -6; step <= 19; step++)
            foreach (var deep in new[] { 0.06, 0.35, 0.65, 0.94 })
            {
                double left = (step + 0.13) / 6.3 * wide;
                var at = shape.Side(deep * shape.ThicknessMm).OfPoint(new((end == 0 ? left : shape.LengthMm - left).Ft(), 0, 0));
                double? own = Top(itself, at);
                var there = rest.Where(r => own is not null || r.Shares).Select(r => (r.Wall, Top: Top(r.Bodies, at))).Where(r => r.Top is not null).ToList();
                if (own is null && there.Count == 0 || Plan.Heights(covers, at, shape.BottomMm.Ft()).ToList() is not { Count: > 0 } near) continue;
                double need = near.Min(), high = there.Select(t => t.Top!.Value).Append(own ?? double.MinValue).Max();
                double off = high < need ? (need - high).Mm() : own > need ? (need - own.Value).Mm() : 0;
                if (Math.Abs(off) > Math.Abs(worst?.Mm ?? 1)) worst = (off, at, there.Count > 0 ? there.MaxBy(t => t.Top).Wall : rest[0].Wall);
            }
        return worst;
    }

    static bool Spans(Edge e, double x) => e.From <= x && x <= e.To;

    /// <summary>Where along the wall something begins, ends or crosses, not closer than a millimetre.</summary>
    static List<double> Places(double length, List<Edge> edges)
    {
        var all = edges.SelectMany(e => new[] { e.From, e.To }).ToList();
        for (int i = 0; i < edges.Count; i++)
            for (int j = i + 1; j < edges.Count; j++)
            {
                var (a, b) = (edges[i], edges[j]);
                double from = Math.Max(a.From, b.From), to = Math.Min(a.To, b.To);
                if (from >= to || Math.Sign(a.At(from) - b.At(from)) * Math.Sign(a.At(to) - b.At(to)) >= 0) continue;
                for (int step = 0; step < 60; step++)
                {
                    double x = (from + to) / 2;
                    if (Math.Sign(a.At(x) - b.At(x)) == Math.Sign(a.At(from) - b.At(from))) from = x; else to = x;
                }
                all.Add(from);
            }
        var kept = new List<double> { 0 };
        foreach (var x in all.Where(x => x.Mm() > 1 && (length - x).Mm() > 1).Order()) if ((x - kept[^1]).Mm() > 1) kept.Add(x);
        return [.. kept, length];
    }

    static List<Edge> Sections(IEnumerable<(Element Element, List<Solid> Bodies)> elements, Transform side) => elements.SelectMany(e => e.Bodies.SelectMany(b => Section(b, side)).SelectMany(f => Edges(f, e.Element))).ToList();

    static List<(Element, List<Solid>)> Bodies(IEnumerable<Element> elements) => elements.Select(e => (e, Plan.Bodies(e).Where(b => b.Volume > 0).ToList() is { Count: > 0 } bodies ? bodies
        : throw new Refusal("not_supported", $"'{e.Name}' ({e.Category?.Name}) has no volume along which a wall can be run"))).ToList();

    /// <summary>What the body looks like on an upright plane that cuts it.</summary>
    static IEnumerable<Figure> Section(Solid body, Transform side)
    {
        // Of a slice as thin as a hair Revit keeps nothing, so the greater part is looked at.
        List<Figure> Seen(XYZ kept, double least)
        {
            using var plane = Plane.CreateByNormalAndOrigin(kept, side.Origin);
            using var half = BooleanOperationsUtils.CutWithHalfSpace(body, plane);
            if (half is null || half.Volume < least) return [];
            var cut = half.Faces.OfType<PlanarFace>().Where(f => f.FaceNormal.DotProduct(kept) < -1 + 1e-9 && Math.Abs((f.Origin - side.Origin).DotProduct(kept)).Mm() < 0.01);
            return cut.SelectMany(f => Figure.Drawn(f.GetEdgesAsCurveLoops().SelectMany(l => l), side.Inverse)).ToList();
        }
        return Seen(side.BasisZ, body.Volume / 2) is { Count: > 0 } near ? near : Seen(-side.BasisZ, 0);
    }

    /// <summary>The sides of a figure that go along the wall. A round one is parted where it turns back.</summary>
    static IEnumerable<Edge> Edges(Figure figure, Element? of)
    {
        foreach (var line in figure.Sides)
        {
            var ends = new List<XYZ> { line.GetEndPoint(0), line.GetEndPoint(1) };
            if (line is Arc arc) ends.InsertRange(1, new[] { -1, 1 }.Select(s => arc.Center + XYZ.BasisX * arc.Radius * s).Where(p => arc.Distance(p).Mm() < 0.01).OrderBy(p => arc.Project(p).Parameter));
            foreach (var (a, b) in ends.Zip(ends.Skip(1)))
                // The figure is on the left of its sides: under those that go back.
                if (Math.Abs(b.X - a.X).Mm() > 0.01) yield return new Edge(line, Math.Min(a.X, b.X), Math.Max(a.X, b.X), b.X < a.X, of);
        }
    }
}
