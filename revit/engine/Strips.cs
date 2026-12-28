using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>
/// A straight run of concrete of one rectangular section: a wall footing, a beam, a low wall, or several of them one after another.
/// Millimetres: X along it from its start, Y to the left of its middle, Z is the height in the model.
/// </summary>
sealed class Strip
{
    /// <param name="Order">Its place in the request.</param>
    /// <param name="Notches">Where along the strip its shape is not that of the section.</param>
    public sealed record Part(Element Host, string At, int Order, double From, double To, List<double> Notches, Covers Covers);

    const double Same = 1;

    public Transform Axes { get; }
    public List<Part> Parts { get; }
    public double Width { get; }
    public double Bottom { get; }
    public double Top { get; }
    public double Length { get; }
    public int Order => Parts.Min(p => p.Order);

    Strip(Transform axes, List<Part> parts, double width, double bottom, double top) => (Axes, Parts, Width, Bottom, Top, Length) = (axes, parts, width, bottom, top, parts.Max(p => p.To));

    public XYZ At(double x, double y, double z) => Axes.OfPoint(new(x.Ft(), y.Ft(), z.Ft()));
    public double X(XYZ p) => (p - Axes.Origin).DotProduct(Axes.BasisX).Mm();
    public double Y(XYZ p) => (p - Axes.Origin).DotProduct(Axes.BasisY).Mm();

    /// <summary>The element a bar at this place belongs to. Past the ends of the strip it is the last one.</summary>
    public Element Host(double x) => Parts.MinBy(p => x < p.From ? p.From - x : Math.Max(0, x - p.To))!.Host;

    /// <summary>What bars keep from the faces that look this way.</summary>
    public double Cover(XYZ way)
    {
        var along = way.DotProduct(Axes.BasisX);
        return Math.Abs(along) > 0.99 ? Last(along).Covers.Over(way) : Parts.Max(p => p.Covers.Over(way));
    }

    /// <summary>The same at an end: one pressed to other concrete asks for nothing.</summary>
    public double End(XYZ way) => Last(way.DotProduct(Axes.BasisX)).Covers.Shows(way) ? Cover(way) : 0;

    /// <summary>The part at the end that looks the way of the strip, or the other way when this is less than zero.</summary>
    Part Last(double way) => way > 0 ? Parts.MaxBy(p => p.To)! : Parts.MinBy(p => p.From)!;

    static Strip Of(Work work, Args asked, Element host, string at, int order)
    {
        Refusal Odd(string why) => new("bad_args", $"'{work.Words(host)}' — {why}", at);
        (XYZ, XYZ) Along(Wall? wall) => wall?.Location is LocationCurve { Curve: Line line } ? (line.GetEndPoint(0), line.Direction)
            : throw Odd("the strip does not run straight: an arc one is reinforced with rebar bars");
        var (from, way) = host switch
        {
            WallFoundation f => Along(host.Document.GetElement(f.WallId) as Wall),
            Wall w when w.WallType.GetCompoundStructure() is { LayerCount: > 1 } => throw Odd("a wall of several layers, but a strip is of one concrete"),
            Wall w => Along(w),
            FamilyInstance { Location: LocationCurve { Curve: Line } } f when f.Category?.BuiltInCategory == BuiltInCategory.OST_StructuralFraming =>
                Math.Abs(f.GetTransform().BasisZ.Z) > 0.9999 ? (f.GetTransform().Origin, f.GetTransform().BasisX) : throw Odd("the beam is tilted or rotated about its axis, but a strip lies level"),
            Floor => throw Odd("a slab: job.rebar_slab reinforces it"),
            _ when host.Category?.BuiltInCategory == BuiltInCategory.OST_StructuralFoundation => throw Odd("an isolated foundation: job.rebar_footing reinforces it"),
            _ => throw Odd("not a strip. A strip is a wall foundation, a straight beam or a bearing wall"),
        };
        if (Math.Abs(way.Z) > 1e-6) throw Odd("runs on a slope, but a strip lies level");
        way = new XYZ(way.X, way.Y, 0).Normalize();
        var axes = new Transform(Transform.Identity) { Origin = new(from.X, from.Y, 0), BasisX = way, BasisY = XYZ.BasisZ.CrossProduct(way), BasisZ = XYZ.BasisZ };
        List<XYZ> Corners(IEnumerable<Solid> solids) => Block.Points(solids).Select(p => axes.Inverse.OfPoint(p) * 304.8).ToList();
        var real = Corners(Plan.Bodies(host));
        if (real.Count == 0) throw Odd("it has no solid to lay bars out by");
        // What is joined to a beam cuts it, but its bars go by the whole section.
        var whole = host is FamilyInstance beam ? Block.Whole(beam) : [];
        var section = whole.Count > 0 ? Corners(whole) : real;
        double left = section.Max(p => p.Y), right = section.Min(p => p.Y), top = section.Max(p => p.Z), bottom = section.Min(p => p.Z);
        bool InCorner(XYZ p) => Math.Min(left - p.Y, p.Y - right) < Same && Math.Min(top - p.Z, p.Z - bottom) < Same;
        if (whole.Count > 0 && !section.All(InCorner)) throw Odd("the section is not rectangular: such a strip is reinforced with rebar bars");
        axes.Origin += axes.BasisY * ((left + right) / 2).Ft();
        var notches = whole.Count > 0 ? [] : real.Where(p => !InCorner(p)).Select(p => p.X).ToList();
        return new(axes, [new(host, at, order, real.Min(p => p.X), real.Max(p => p.X), notches, Covers.Of(asked, host, at))], left - right, bottom, top);
    }

    /// <summary>Where its line is crossed by that of another one at a right angle.</summary>
    double Crossed(Strip other) => X(other.At(0, 0, 0));
    bool IsAcross(Strip other) => Math.Abs(Axes.BasisX.DotProduct(other.Axes.BasisX)) < 1e-4;
    bool IsAlong(Strip other) => Math.Abs(Axes.BasisX.DotProduct(other.Axes.BasisX)) > 1 - 1e-6;
    /// <summary>It comes as far as a band this wide at this place.</summary>
    bool Reaches(double x, double width) => x + width / 2 > Parts.Min(p => p.From) - Same && x - width / 2 < Length + Same;
    /// <summary>It goes on past that band on both sides. What sticks out by less than half of its width is no more than the end of the strip.</summary>
    bool Passes(double x, double width) => x - Parts.Min(p => p.From) >= width && Length - x >= width;

    /// <summary>The other one goes on where this one ends, or behind a strip that crosses both.</summary>
    bool Continues(Strip other, List<Strip> all)
    {
        if (!IsAlong(other) || Math.Abs(Y(other.At(0, 0, 0))) > Same) return false;
        if (Math.Abs(Width - other.Width) > Same || Math.Abs(Bottom - other.Bottom) > Same || Math.Abs(Top - other.Top) > Same) return false;
        double[] ends = [X(other.At(other.Parts.Min(p => p.From), 0, 0)), X(other.At(other.Length, 0, 0))];
        var (from, to) = (Math.Min(Length, ends.Max()), Math.Max(Parts.Min(p => p.From), ends.Min()));
        return to - from < Same || all.Any(c => IsAcross(c) && c.Reaches(c.Crossed(this), Width) && Crossed(c) is var x && x - c.Width / 2 < from + Same && x + c.Width / 2 > to - Same);
    }

    /// <summary>The other one begins right where this one ends, but it is wider, or higher, or a little aside: bars of one do not go on in the other.</summary>
    public bool Steps(Strip other)
    {
        if (!IsAlong(other) || Math.Abs(Y(other.At(0, 0, 0))) >= (Width + other.Width) / 2 || Math.Min(Top, other.Top) - Math.Max(Bottom, other.Bottom) < Same) return false;
        double[] ends = [X(other.At(0, 0, 0)), X(other.At(other.Length, 0, 0))];
        return Math.Abs(ends.Min() - Length) < Same || Math.Abs(ends.Max()) < Same;
    }

    /// <summary>One line of both, and its start is where the first of them starts.</summary>
    Strip With(Strip? other)
    {
        var parts = Parts.Concat(other?.Parts.Select(p => (Part: p, A: X(other.At(p.From, 0, 0)), B: X(other.At(p.To, 0, 0)))).Select(p => p.Part with
            { From = Math.Min(p.A, p.B), To = Math.Max(p.A, p.B), Notches = p.Part.Notches.Select(n => X(other.At(n, 0, 0))).ToList() }) ?? []).ToList();
        var start = parts.Min(p => p.From);
        return new(new Transform(Axes) { Origin = At(start, 0, 0) }, parts.Select(p => p with { From = p.From - start, To = p.To - start, Notches = p.Notches.Select(n => n - start).ToList() })
            .OrderBy(p => p.From).ToList(), Width, Bottom, Top);
    }

    /// <summary>All the strips of a request and the knots they make with one another.</summary>
    public static (List<Strip> Strips, List<Knot> Knots) Net(Work work, Args asked, List<(Element Host, string At)> hosts)
    {
        var all = hosts.DistinctBy(h => h.Host.Id).Select((h, i) => Of(work, asked, h.Host, h.At, i)).ToList();
        while (all.SelectMany((a, i) => all.Skip(i + 1).Where(b => a.Continues(b, all)).Select(b => (a, b))).FirstOrDefault() is (not null, not null) pair)
        {
            all[all.IndexOf(pair.a)] = pair.a.With(pair.b);
            all.Remove(pair.b);
        }
        all = all.Select(s => s.With(null)).ToList();
        var knots = new List<Knot>();
        for (int i = 0; i < all.Count; i++)
            for (int j = i + 1; j < all.Count; j++)
            {
                var (a, b) = (all[i], all[j]);
                if (Math.Min(a.Top, b.Top) - Math.Max(a.Bottom, b.Bottom) < Same) continue;
                if (!a.IsAcross(b))
                {
                    if (!a.IsAlong(b) && Spot.Between(a.At(0, 0, 0), a.At(a.Length, 0, 0), b.At(0, 0, 0), b.At(b.Length, 0, 0)).Mm() < Math.Max(a.Width, b.Width) / 2)
                        throw new Refusal("not_supported", $"Strips '{a.Words(work)}' and '{b.Words(work)}' meet at an angle of {Math.Acos(Math.Abs(a.Axes.BasisX.DotProduct(b.Axes.BasisX))) * 180 / Math.PI:0.###}°, not at a right angle: such a node is tied with rebar bars", b.Parts[0].At);
                    continue;
                }
                var (x, y) = (a.Crossed(b), b.Crossed(a));
                if (!a.Reaches(x, b.Width) || !b.Reaches(y, a.Width)) continue;
                var (passA, passB) = (a.Passes(x, b.Width), b.Passes(y, a.Width));
                var sort = passA && passB ? Knot.Sort.Cross : passA || passB ? Knot.Sort.Tee : Knot.Sort.Corner;
                knots.Add((passA == passB ? a.Order < b.Order : passA) ? new(sort, a, x, b, y) : new(sort, b, y, a, x));
            }
        foreach (var strip in all) strip.Check(work, knots);
        foreach (var knot in knots) knot.Check(work);
        return (all, knots);
    }

    public string Words(Work work) => string.Join(", ", Parts.Select(p => work.NameOf(p.Host)));

    void Check(Work work, List<Knot> knots)
    {
        foreach (var p in Parts)
            if (p.Notches.Any(n => !knots.Any(k => k.Around(this) is { } band && n > band.From - Same && n < band.To + Same)))
                throw new Refusal("not_supported", $"'{work.Words(p.Host)}' is not an even rectangular prism: it has an opening, a cut or a chamfer. job.rebar_wall reinforces a wall with openings", p.At);
        for (int i = 1; i < Parts.Count; i++)
            if (Parts[i].From - Parts[i - 1].To < Same) Knot.Joined(work, Parts[i], [Parts[i - 1]]);
    }

    /// <summary>The elements that take part in what is at this place.</summary>
    public IEnumerable<Part> Near(double from, double to) => Parts.Where(p => p.From < to + Same && p.To > from - Same);
}

/// <summary>Where two strips meet: the bars of one go on through it, the other one is cut by it.</summary>
/// <param name="AtThrough">Where along the first of them the axis of the other one crosses it.</param>
sealed record Knot(Knot.Sort Kind, Strip Through, double AtThrough, Strip Cut, double AtCut)
{
    public enum Sort { Corner, Tee, Cross }

    public string Words(Work work) => $"{Cut.Words(work)} and {Through.Words(work)}";

    /// <summary>The part of this strip that is in the knot.</summary>
    public (double From, double To)? Around(Strip s) =>
        s == Through ? (AtThrough - Cut.Width / 2, AtThrough + Cut.Width / 2) : s == Cut ? (AtCut - Through.Width / 2, AtCut + Through.Width / 2) : null;

    /// <summary>Bars go from one strip into the other only where there is concrete all the way, and Revit knows them for one.</summary>
    public void Check(Work work)
    {
        var (a, b) = (Around(Through)!.Value, Around(Cut)!.Value);
        var (through, cut) = (Through.Near(a.From, a.To).ToList(), Cut.Near(b.From, b.To).ToList());
        var solids = through.Concat(cut).SelectMany(p => Plan.Bodies(p.Host)).ToList();
        var (low, high) = (Math.Max(Through.Bottom, Cut.Bottom), Math.Min(Through.Top, Cut.Top));
        using var inside = new SolidCurveIntersectionOptions { ResultType = SolidCurveIntersectionMode.CurveSegmentsInside };
        foreach (var (x, y) in new[] { (-1, -1), (-1, 1), (1, -1), (1, 1), (0, 0) })
        {
            // Not at the very edge: the faces there belong to nobody.
            var (at, off) = (AtThrough + x * (Cut.Width / 2 - 5), y * (Through.Width / 2 - 5));
            using var up = Line.CreateBound(Through.At(at, off, (low + high) / 2 - 2), Through.At(at, off, (low + high) / 2 + 2));
            if (!solids.Any(s => { using var met = s.IntersectWithCurve(up, inside); return met.SegmentCount > 0; })) throw new Refusal("bad_args",
                $"The node of strips {Words(work)} is not filled with concrete: extend one of them to the outer face of the other", cut.Concat(through).First().At);
        }
        foreach (var p in cut) Joined(work, p, through);
    }

    public static void Joined(Work work, Strip.Part p, List<Strip.Part> others)
    {
        var around = RebarHostData.GetRebarHostDirectNeighbors(p.Host);
        if (!others.Any(o => o.Host.Id == p.Host.Id || around.Contains(o.Host.Id))) throw new Refusal("bad_args",
            $"'{work.Words(p.Host)}' and '{work.Words(others[0].Host)}' are different solids to Revit, bars cannot pass from one into the other: first element.join", p.At);
    }
}
