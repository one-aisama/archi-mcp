using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>One profile along the edges of a floor or a roof. It holds on to the edges, so it goes with them.</summary>
abstract class EdgeKind : ElementKind
{
    /// <summary>What has the edges.</summary>
    protected abstract Field Host { get; }
    protected abstract BuiltInCategory[] Hosts { get; }
    protected abstract Field Type { get; }
    protected abstract string Usual { get; }
    /// <summary>Revit answers with nothing when it cannot make one.</summary>
    protected abstract HostedSweep? Make(Document doc, ElementType type, ReferenceArray edges);
    /// <summary>The sides it goes along when none are named.</summary>
    protected virtual IEnumerable<(XYZ From, XYZ To)> Unnamed(HostObject host, ElementType type) => Outline(host)[0] is var p ? p.Select((a, i) => (a, p[(i + 1) % p.Count])) : [];

    public override Field[] Fields =>
    [
        Host with { Moves = true }, Type,
        new("sides", Kind.List, $"Sides of the contour along which the profile runs, in plan; a side of a hole also works. null or not named: {Usual}")
        {
            Optional = true, None = true, Filled = true, Item = [new("from_mm", Kind.Point, "One end of the side [x, y], mm"), new("to_mm", Kind.Point, "The other end [x, y], mm")],
        },
        new("edge", Kind.Choice, "Which edge of the side the profile follows: top or bottom") { Optional = true, Options = ["top", "bottom"], Otherwise = "top" },
        Field.Mm("up_mm", "How far the profile is shifted up from the edge; negative is down (default 0)") with { Optional = true },
        Field.Mm("out_mm", "How far the profile is shifted outward from the edge; negative is inward (default 0)") with { Optional = true },
        new("angle_deg", Kind.Number, "Profile rotation around the edge, degrees (default 0)") { Optional = true, Min = -180, Max = 180 },
        new("flip_out", Kind.Bool, "Profile flipped across the edge: what went inward goes outward") { Optional = true },
        new("flip_up", Kind.Bool, "Profile flipped in height: what went down goes up") { Optional = true },
    ];

    public override BuiltInParameter[] Covers => [.. TypeOf, BuiltInParameter.SWEEP_BASE_VERT_OFFSET, BuiltInParameter.SWEEP_BASE_OFFSET, BuiltInParameter.PROFILE_ANGLE];

    public override JsonObject Read(Work work, Element e)
    {
        var sweep = (HostedSweep)e;
        var host = HostOf(sweep) ?? throw new Refusal("not_supported", $"It is not attached to what this command describes, needed: {Host.Title}");
        var (held, type) = (Held(sweep, host), (ElementType)work.Doc.GetElement(e.GetTypeId()));
        var upper = new Slab(host).Upper;
        var tops = held.Select(h => h.Line.Evaluate(0.5, true)).Select(p => upper.Any(f => Math.Abs(Slab.Height(f, p) - p.Z).Mm() <= Sheet.LengthTolerance)).Distinct().ToList();
        return new()
        {
            [Host.Name] = host.UniqueId, ["type"] = type.UniqueId, ["sides"] = Sides(sweep, host, type, held), ["edge"] = tops is [var top] ? top ? "top" : "bottom" : "differs between sides",
            ["up_mm"] = (sweep.VerticalOffset * Up(sweep)).Mm(), ["out_mm"] = (sweep.HorizontalOffset * Out(sweep)).Mm(), ["angle_deg"] = Wire.Tidy(sweep.Angle * 180 / Math.PI), ["flip_out"] = sweep.HorizontalFlipped, ["flip_up"] = sweep.VerticalFlipped,
        };
    }

    JsonNode? Sides(HostedSweep sweep, HostObject host, ElementType type, List<(Reference Edge, Curve Line)> held)
    {
        if (Math.Abs(held.Sum(h => h.Line.Length) - sweep.Length).Mm() > Sheet.LengthTolerance) return "not along whole sides or not only along this element";
        if (held.Any(h => h.Line is not Line)) return "has arc sides";
        var there = Joined(held.Select(h => (h.Line.GetEndPoint(0), h.Line.GetEndPoint(1))));
        var asked = (Note.Read(sweep)?["sides"]?.AsArray() ?? []).Select(s => (From: Plan.Points(new JsonArray(s!["from_mm"]!.DeepClone()))[0], To: Plan.Points(new JsonArray(s["to_mm"]!.DeepClone()))[0])).ToList();
        static bool Same((XYZ, XYZ) a, (XYZ, XYZ) b) => Plan.Same([a.Item1, a.Item2], [b.Item1, b.Item2]);
        if (asked.Count == 0 && Unnamed(host, type).ToList() is var all && all.Count == there.Count && all.All(s => there.Any(t => Same(s, t)))) return null;
        return new JsonArray(there.Select(t => (Side: t, Place: asked.FindIndex(s => Same(s, t)))).OrderBy(t => t.Place < 0 ? int.MaxValue : t.Place).ThenBy(t => t.Side.From.X).ThenBy(t => t.Side.From.Y)
            .Select(t => t.Place < 0 ? t.Side : asked[t.Place]).Select(s => (JsonNode)new JsonObject { ["from_mm"] = Plan.Point(s.From), ["to_mm"] = Plan.Point(s.To) }).ToArray());
    }

    /// <summary>Edges that go on from one another along one straight line, seen from above, are one side.</summary>
    static List<(XYZ From, XYZ To)> Joined(IEnumerable<(XYZ From, XYZ To)> edges)
    {
        var sides = new List<(XYZ From, XYZ To)>();
        foreach (var edge in edges)
        {
            var one = edge;
            for (int i = 0; i < sides.Count; i++)
            {
                var other = sides[i];
                var longer = new[] { (A: one.From, B: one.To), (A: one.To, B: one.From) }.SelectMany(a => new[] { (A: other.From, B: other.To), (A: other.To, B: other.From) }, (a, b) => (a, b))
                    .Where(x => Plan.Near(x.a.A, x.b.A) && !Plan.Near(x.a.B, x.b.B) && Plan.On(x.a.A, x.a.B, x.b.B)).Select(x => (x.a.B, x.b.B)).ToList();
                if (longer.Count == 0) continue;
                one = longer[0];
                sides.RemoveAt(i);
                i = -1;
            }
            sides.Add(one);
        }
        return sides;
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        var sweep = (HostedSweep)e;
        var host = HostOf(sweep)!;
        values["length_mm"] = sweep.Length.Mm();
        if (Reach(sweep, host) is var (outwards, upwards)) (values["reaches_out_mm"], values["reaches_up_mm"]) = (outwards, upwards);
    }

    /// <summary>How far its body goes from the edge at the middle of the longest side, outwards and up: the least and the greatest, mm.</summary>
    static (JsonArray Out, JsonArray Up)? Reach(HostedSweep sweep, HostObject host)
    {
        var lines = Held(sweep, host).Select(h => h.Line).ToList();
        if (lines.OfType<Line>().MaxBy(l => l.Length) is not { } line) return null;
        XYZ middle = line.Evaluate(0.5, true), along = line.Direction, aside = XYZ.BasisZ.CrossProduct(along).Normalize();
        var outline = Outline(host);
        if (Plan.Covers(outline[0], outline.Skip(1), middle + aside * 1.0.Ft())) aside = -aside;
        XYZ up = aside.CrossProduct(along) is var across && across.Z < 0 ? -across : across;
        // The edges of its body along the side: seen along it, they are the corners of the profile. Those across the slab belong to the side there.
        var corners = Plan.Bodies(sweep).SelectMany(b => b.Edges.Cast<Edge>()).Select(e => (A: e.Evaluate(0) - middle, B: e.Evaluate(1) - middle))
            .Where(e => (e.B - e.A).Normalize().CrossProduct(along).GetLength() < 1e-6 && e.A.DotProduct(along) * e.B.DotProduct(along) < 0).Select(e => e.A - along * e.A.DotProduct(along))
            .Where(c => lines.All(other => other.Distance(middle + c) > line.Distance(middle + c) - 1e-9)).ToList();
        JsonArray Span(XYZ way) => new(corners.Min(c => c.DotProduct(way)).Mm(), corners.Max(c => c.DotProduct(way)).Mm());
        return corners.Count == 0 ? null : (Span(aside), Span(up));
    }

    HostObject? HostOf(HostedSweep sweep)
    {
        // Revit does not filter by the classes of slab edges, fascias and gutters themselves.
        var (doc, sort) = (sweep.Document, new ElementClassFilter(typeof(HostedSweep)));
        if (sweep.get_BoundingBox(null) is not { } box) return null;
        return new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter(Hosts)).WhereElementIsNotElementType().WherePasses(new BoundingBoxIntersectsFilter(new(box.Min, box.Max)))
            .OfType<HostObject>().FirstOrDefault(h => h.GetDependentElements(sort).Contains(sweep.Id));
    }

    /// <summary>The outline of the host and its holes.</summary>
    protected static List<List<XYZ>> Outline(HostObject host) => Cut.Drawn(host)?.Select(f => f.Straight).ToList() ?? Plan.Rims(new Slab(host).Upper);

    static string Key(HostObject host, int number) => $"{host.UniqueId}:{number}:LINEAR";
    static int Number(string key) => key.Split(':') is [_, var number, ..] && int.TryParse(number, out var n) ? n : 0;

    /// <summary>
    /// The edges it goes along. A slab that is joined with it no longer shows those of its edges that it has taken, but their
    /// numbers stay good, so when some are missing all the numbers are tried.
    /// </summary>
    static List<(Reference Edge, Curve Line)> Held(HostedSweep sweep, HostObject host)
    {
        var doc = host.Document;
        var (held, tried) = (new List<(Reference Edge, Curve Line)>(), new HashSet<string>());
        // Revit gives a straight edge as a curve of a general sort.
        static Curve Plain(Curve c) => c.IsBound && Math.Abs(c.GetEndPoint(0).DistanceTo(c.GetEndPoint(1)) - c.Length) < 1e-9 ? Line.CreateBound(c.GetEndPoint(0), c.GetEndPoint(1)) : c;
        void Try(string key)
        {
            if (!tried.Add(key)) return;
            try
            {
                var edge = Reference.ParseFromStableRepresentation(doc, key);
                if (sweep.get_ReferenceCurve(edge) is { } line) held.Add((edge, Plain(line)));
            }
            // There is no such edge.
            catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        }
        var bodies = Plan.Solids(host, true).ToList();
        foreach (var edge in bodies.SelectMany(b => b.Edges.Cast<Edge>()).Where(e => e.Reference is not null)) Try(edge.Reference.ConvertToStableRepresentation(doc));
        int last = tried.Concat(bodies.SelectMany(b => b.Faces.Cast<Face>()).Where(f => f.Reference is not null).Select(f => f.Reference.ConvertToStableRepresentation(doc))).Max(Number);
        for (int i = 1; i <= last && sweep.Length - held.Sum(h => h.Line.Length) > Sheet.LengthTolerance.Ft(); i++) Try(Key(host, i));
        return held;
    }

    /// <summary>The edges of the host that make up the asked sides.</summary>
    List<(Edge Edge, XYZ A, XYZ B)> Edges(HostObject host, ElementType type, Args a)
    {
        bool top = a.TextOr("edge") != "bottom";
        var slab = a.Seen(Host.Name, () => new Slab(host, true));
        // Between two faces of one side there is a fold or a ridge and not an edge of the slab.
        var edges = Slab.Edges(top ? slab.Upper : slab.Lower).GroupBy(x => x.Edge.Reference.ConvertToStableRepresentation(host.Document)).Where(g => g.Count() == 1).Select(g => g.First()).ToList();
        static double Apart(XYZ a, XYZ b) => new XYZ(a.X - b.X, a.Y - b.Y, 0).GetLength();
        var found = new List<(Edge, XYZ, XYZ)>();
        var asked = a.Has("sides") ? a.List("sides").Select(s => (From: Plan.At(s.Point("from_mm")), To: Plan.At(s.Point("to_mm")), s.At)).ToList() : a.Seen(Host.Name, () => Unnamed(host, type).Select(s => (s.From, s.To, At: a.Where("sides"))).ToList());
        foreach (var (from, to, at) in asked)
        {
            if (Plan.Near(from, to)) throw new Refusal("bad_args", "The ends of the side coincide", at);
            var here = edges.Where(x => Plan.On(x.A, from, to) && Plan.On(x.B, from, to)).ToList();
            if (Math.Abs(here.Sum(x => Apart(x.A, x.B)) - Apart(from, to)).Mm() > Sheet.LengthTolerance)
                throw new Refusal("bad_args", $"There is no whole side with a {(top ? "top" : "bottom")} edge here. Existing: {string.Join("; ", Joined(edges.Select(x => (x.A, x.B))).Take(12).Select(s => $"{Plan.Point(s.From).ToJsonString()} – {Plan.Point(s.To).ToJsonString()}"))}", at);
            found.AddRange(here.Select(x => (x.Edge, x.A, x.B)));
        }
        return found;
    }

    public override Element Create(Work work, Args a)
    {
        var (host, type, edges) = (work.Get<HostObject>(a, Host.Name), work.Get<ElementType>(a, "type"), new ReferenceArray());
        foreach (var x in Edges(host, type, a)) edges.Append(x.Edge.Reference);
        HostedSweep? made;
        try { made = Make(work.Doc, type, edges); }
        // Revit names no reason. By trials these are the edges it does not take.
        catch (Autodesk.Revit.Exceptions.ArgumentOutOfRangeException) { made = null; }
        if (made is null) throw new Refusal("revit_refused", "Revit does not run a profile along these edges. A slab edge and a gutter go only along level edges, a fascia also along sloped ones", a.Where(a.Has("sides") ? "sides" : Host.Name));
        Put(work, work.Stage.Put(made), a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var (sweep, type) = ((HostedSweep)e, work.Get<ElementType>(a, "type"));
        if (a.New(Host.Name) || !e.IsValidType(type.Id)) return false;
        if (a.AnyNew("sides", "edge"))
        {
            var host = HostOf(sweep)!;
            var (held, asked) = (Held(sweep, host), Edges(host, type, a));
            // By their places: an edge that is taken has another number than the one that is seen there.
            static bool Same(Curve line, XYZ a, XYZ b) => line.GetEndPoint(0) is var from && line.GetEndPoint(1) is var to && Math.Min(from.DistanceTo(a) + to.DistanceTo(b), from.DistanceTo(b) + to.DistanceTo(a)) < 1e-5;
            var (more, less) = (asked.Where(x => !held.Any(h => Same(h.Line, x.A, x.B))).ToList(), held.Where(h => !asked.Any(x => Same(h.Line, x.A, x.B))).ToList());
            // The last edge does not leave it: it would have nothing to be.
            if (less.Count == held.Count) return false;
            foreach (var x in more) sweep.AddSegment(x.Edge.Reference);
            foreach (var h in less) sweep.RemoveSegment(h.Edge);
        }
        if (a.New("type")) e.ChangeTypeId(type.Id);
        Put(work, sweep, a);
        return true;
    }

    /// <summary>Revit counts the offsets of a profile in its own directions, inwards and up, and they turn over together with it.</summary>
    static int Out(HostedSweep sweep) => sweep.HorizontalFlipped ? 1 : -1;
    static int Up(HostedSweep sweep) => sweep.VerticalFlipped ? -1 : 1;

    static void Put(Work work, HostedSweep sweep, Args a)
    {
        if (a.New("flip_out") && a.Flag("flip_out") != sweep.HorizontalFlipped) sweep.HorizontalFlip();
        if (a.New("flip_up") && a.Flag("flip_up") != sweep.VerticalFlipped) sweep.VerticalFlip();
        if (a.AnyNew("up_mm", "flip_up") && a.Has("up_mm")) sweep.VerticalOffset = a.Number("up_mm").Ft() * Up(sweep);
        if (a.AnyNew("out_mm", "flip_out") && a.Has("out_mm")) sweep.HorizontalOffset = a.Number("out_mm").Ft() * Out(sweep);
        if (a.New("angle_deg")) sweep.Angle = a.Number("angle_deg") * Math.PI / 180;
        // Named sides are told back in their order; those that are not named go round the outline, whatever it becomes.
        if (a.ForNew || a.Named("sides")) Note.Write(sweep, new() { ["sides"] = a.Json["sides"]?.DeepClone() });
    }

    protected override bool Cuts(Work work, Element e) => Plan.Bodies(e).Any();

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var told = new JsonObject();
        Tell(work, e, told);
        foreach (var (name, value) in told) s.Add(name, null, value?.DeepClone(), true);
        bool stands = Works(work, e);
        s.Add("has_body", true, stands, stands);
    }
}

sealed class SlabEdgeKind : EdgeKind
{
    public override string Name => "slab_edge";
    public override string Group => "floors";
    public override string Title => "slab edge: a profile along floor edges: thickening, drip edge, curb";
    public override string Synonyms => "edge of slab, slab end, edge thickening, slab edge profile, thickened edge";
    public override bool Is(Element e) => e is SlabEdge;
    protected override Field Host => Field.Ref<Floor>("floor", "Floor");
    protected override BuiltInCategory[] Hosts => [BuiltInCategory.OST_Floors, BuiltInCategory.OST_StructuralFoundation];
    protected override Field Type => Field.Ref<SlabEdgeType>("type", "Slab edge type: it sets the profile and material");
    protected override string Usual => "the whole outer contour";
    protected override HostedSweep? Make(Document doc, ElementType type, ReferenceArray edges) => doc.Create.NewSlabEdge((SlabEdgeType)type, edges);
}

sealed class RoofEdgeKind : EdgeKind
{
    public override string Name => "roof_edge";
    public override string Group => "roofs";
    public override string Title => "fascia or gutter along roof edges: the type decides which";
    public override string Synonyms => "downpipe, drainage system, gutter, drip flashing, fascia, bargeboard, roof drip edge, gutter along the eaves, "
        + "eaves board, downspout, drainage gutter";
    public override bool Is(Element e) => e is Fascia or Gutter;
    protected override Field Host => Field.Ref<RoofBase>("roof", "Roof");
    protected override BuiltInCategory[] Hosts => [BuiltInCategory.OST_Roofs];
    protected override Field Type => Field.Ref<HostedSweepType>("type", "Fascia or gutter type: it sets the profile and material", t => t is FasciaType or GutterType);
    protected override string Usual => "for a fascia the whole outer contour, for a gutter the eaves, where the roof comes down";
    protected override HostedSweep? Make(Document doc, ElementType type, ReferenceArray edges) => type is GutterType gutter ? doc.Create.NewGutter(gutter, edges) : doc.Create.NewFascia((FasciaType)type, edges);

    protected override IEnumerable<(XYZ From, XYZ To)> Unnamed(HostObject host, ElementType type) => type is GutterType ? RoofKind.Eaves(new Slab(host), Outline(host)[0]) : base.Unnamed(host, type);
}
