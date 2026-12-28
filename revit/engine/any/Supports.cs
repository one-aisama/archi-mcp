using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>
/// What bodies stand on. The bodies themselves tell it: what Revit has noted about levels, bases and joins may be right while there is a gap
/// between them. An underside is looked at by places spread over it, an end of a beam by rays along it, an edge of a slab by what is right behind it.
/// </summary>
sealed class SupportCheck : CheckCommand
{
    public override string Name => "check.supports";
    public override string Title => "Support: which columns, beams, floors, walls and stairs rest on nothing, hang with a gap, bear on a narrow edge, stand twice in the same place";
    public override string Synonyms => "what hangs in the air, column rests on nothing, beam without support, missing column, forgotten column under beams, beam lies on a partition, "
        + "check support, slab bearing on wall, how far the slab sits on the wall, bearing length, gap between column and slab, wall hangs, does not reach slab, "
        + "two columns in one place, duplicated element, check frame, does it hold, stair on screed, run not reaching slab, unsupported columns, floating beams, missing column, hanging elements, bearing length";

    static readonly BuiltInCategory[] Frame =
    [
        BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralFraming, BuiltInCategory.OST_Floors, BuiltInCategory.OST_Walls, BuiltInCategory.OST_Stairs,
    ];
    /// <summary>What holds others and is not asked about itself: the ground under it is seldom in the model.</summary>
    static readonly BuiltInCategory[] Bases =
    [
        BuiltInCategory.OST_StructuralFoundation, BuiltInCategory.OST_Roofs, BuiltInCategory.OST_Ramps, BuiltInCategory.OST_Toposolid, BuiltInCategory.OST_Topography,
        BuiltInCategory.OST_BuildingPad, BuiltInCategory.OST_GenericModel,
    ];

    public override Field[] Fields =>
    [
        .. Chosen.Fields,
        Field.Mm("touch_mm", "What is closer than this counts as touching", 0.1, 50) with { Optional = true, Otherwise = 2 },
        Field.Mm("look_mm", "Up to what gap to look for what is not reached. Farther means there is no support", 1, 5000) with { Optional = true, Otherwise = 300 },
        Field.Mm("bearing_mm", "Bearing depth of a floor edge and a beam end, no less than. Not named: not checked", 1, 2000) with { Optional = true },
        new("share_pct", Kind.Number, "What share of the base of a column and wall must stand on something, %") { Optional = true, Otherwise = 50, Min = 1, Max = 100 },
        Field.Mm("ground_mm", "Ground elevation: what stands no higher and has nothing under it in the model stands on the ground. Not named: 1 m above the lowest point in the model", -1e6, 1e7) with { Optional = true },
        new("twice", Kind.Bool, "Also look for what stands in the place of another one like it") { Optional = true, Otherwise = true },
        new("links", Kind.Bool, "Supports from loaded linked files too") { Optional = true, Otherwise = true },
        new("from", Kind.Number, "Which element, by count, to continue from: next_from of the previous reply") { Optional = true, Whole = true, Min = 0, Max = int.MaxValue },
        new("limit", Kind.Number, "How many findings to show, all are counted") { Optional = true, Otherwise = 100, Whole = true, Min = 1, Max = 1000 },
    ];

    /// <summary>One request must not hold Revit for long: what is left is told by next_from.</summary>
    const int Seconds = 40;

    protected override JsonObject Tell(Work work, Args a)
    {
        var (clock, reply) = (Stopwatch.StartNew(), new JsonObject());
        var resting = new Resting(work, a, new ElementMulticategoryFilter([.. Frame.Concat(Bases).Select(c => new ElementId(c))]), reply);
        // A stacked wall is told by the walls it is made of.
        var asked = Chosen.Fields.Any(f => a.Has(f.Name))
            ? Chosen.Of(work, a).SelectMany(e => e is Wall { IsStackedWall: true } w ? w.GetStackedWallMemberIds() : [e.Id]).ToHashSet() : null;
        // The bars of a truss hold each other, end to end too.
        var trussed = new FilteredElementCollector(work.Doc).OfClass(typeof(Truss)).Cast<Truss>().SelectMany(t => t.Members).ToHashSet();
        var chosen = resting.Own.Where(b => Frame.Contains(b.Element.Category.BuiltInCategory) && asked?.Contains(b.Element.Id) != false && !trussed.Contains(b.Element.Id))
            .OrderBy(b => b.Element.Id.Value).ToList();
        if (chosen.Count == 0) throw new Refusal("not_found", $"Nothing to check: there are no columns, beams, floors, walls or stairs {(asked is null ? "in the model" : "among those named")}");
        var (from, among) = (a.Whole("from", 0), chosen.ToHashSet());
        var at = from;
        for (; at < chosen.Count && clock.Elapsed.TotalSeconds < Seconds; at++) resting.Look(chosen[at], among);

        // A partition that stands on nothing is seldom a danger, and a wall may be told as bearing nothing by mistake: what surely hangs goes first.
        var found = resting.Flaws.OrderBy(f => Resting.Partition(f.Of) ? 2 : f.What == "on_partition" ? 1 : 0).ToList();
        reply["checked"] = at - from;
        reply["total"] = found.Count;
        static string Sort(Barrier b) => $"{b.Element.Category.Name} '{b.Element.Name}'";
        static string Sorts(List<Barrier> all) => $"{all.Count}: {Counted.Some(all.GroupBy(Sort).Select(g => $"{g.Key} – {g.Count()}").ToList(), 10)}";
        // The same mistake is often made with a whole storey: how many there are of a sort tells more than the rows.
        static string Same(Resting.Flaw f) => $"{f.Of.Element.Category.Name}{(Resting.Partition(f.Of) ? " non-bearing" : "")}: {f.Said}"
            + (f.What is "gap" or "top_gap" or "on_finish" or "bearing" && f.Much is { } much ? $", {Math.Round(much)} mm" : "");
        if (found.Count > 10)
            reply["summary"] = new JsonArray(found.GroupBy(Same).OrderByDescending(g => g.Count()).Take(30).Select(g => (JsonNode)$"{g.Key} – {g.Count()}").ToArray());
        reply["found"] = new JsonArray(found.Take(a.Whole("limit", 100)).Select(f =>
        {
            var row = new JsonObject { ["what"] = f.What, ["said"] = f.Said, ["element"] = Told(f.Of) };
            if (f.Much is { } much) row[f.What switch { "partly" => "share_pct", "twice" => "common_pct", _ => "mm" }] = Math.Round(much, 1);
            if (f.To is not null) row["to"] = Told(f.To);
            if (f.At is not null) row["at_mm"] = Facts.Mm(f.At);
            return (JsonNode)row;
        }).ToArray());
        if (resting.OnGround.Count > 0) reply["on_ground"] = $"There is nothing under them in the model, and they stand at the ground, no higher than {Math.Round(resting.Ground.Mm())} mm. {Sorts(resting.OnGround)}";
        if (resting.Bodiless.Count > 0) reply["without_body"] = $"No body, not checked. {Sorts(resting.Bodiless)}";
        var not = new List<string>();
        if (!a.Has("bearing_mm")) not.Add("bearing depth: bearing_mm is not named");
        if (resting.Bent.Count > 0) not.Add($"bearing depth of floors on curved and sloped walls and beams: {resting.Bent.Count}");
        if (trussed.Count > 0) not.Add($"truss members: {trussed.Count}");
        if (asked?.Count > chosen.Count && (a.Has("elements") || a.Has("categories")))
            not.Add($"of the named ones {asked.Count - chosen.Count}: not a column, beam, floor, wall or stair, or a curtain wall");
        if (not.Count > 0) reply["not_checked"] = string.Join("; ", not);
        if (at < chosen.Count) reply["next_from"] = at;
        reply["ms"] = clock.ElapsedMilliseconds;
        return reply;
    }

    static JsonObject Told(Barrier b)
    {
        var told = Thing.Told(b.Element, b.Link);
        if (Facts.LevelOf(b.Element) is { } level) told["level"] = level.Name;
        return told;
    }
}

/// <summary>Bodies that stand on each other, and what is wrong with it.</summary>
sealed class Resting
{
    /// <param name="Much">The gap or the depth of the bearing, mm; per cent for a part.</param>
    public sealed record Flaw(Barrier Of, string What, string Said, Barrier? To = null, double? Much = null, XYZ? At = null);

    /// <summary>A place on a surface and how much of it, square feet, it speaks for.</summary>
    readonly record struct Spot(XYZ At, double Area = 0);
    /// <summary>The nearest thing that a place does not reach.</summary>
    sealed record Gap(double Feet, Barrier To, XYZ At);

    /// <summary>From place to place on a surface.</summary>
    static readonly double Step = 100.0.Ft();
    /// <summary>The foot of a column goes so high over its lowest point; so high over the foot of a wall an underside is the head of an opening.</summary>
    static readonly double Foot = 150.0.Ft(), Lintel = 1000.0.Ft();
    /// <summary>What a foot stands on with less of it than this is a corner of a neighbour.</summary>
    const double Crumb = 0.05;
    /// <summary>So far from an edge the place next to it is; so near to each other the ends of beams meet in one node.</summary>
    static readonly double Rim = 5.0.Ft(), Node = 700.0.Ft();

    readonly List<Barrier> all = [];
    readonly double[] boxes;
    readonly Tree tree;
    readonly Dictionary<Barrier, int> places = [];
    readonly Dictionary<Barrier, List<Spot>> tops = [];
    readonly double touch, look, share;
    readonly double? bearing;
    /// <summary>There are foundations in the model: then a column or a wall with nothing under it has been left without one.</summary>
    readonly bool footed, twice;

    /// <summary>Nodes told already: four beams come to one.</summary>
    readonly List<XYZ> nodes = [];
    public readonly List<Flaw> Flaws = [];
    public readonly List<Barrier> OnGround = [], Bodiless = [];
    /// <summary>Round and sloping supports: across them the depth of a bearing is not measured.</summary>
    public readonly HashSet<Barrier> Bent = [];
    public readonly double Ground;
    public IEnumerable<Barrier> Own => all.Where(b => b.Link is null);

    public Resting(Work work, Args a, ElementFilter fits, JsonObject reply)
    {
        var sizes = new List<double>();
        foreach (var (thing, min, max) in Barriers.Things(work, fits, a.Flag("links", true), _ => null, reply))
        {
            // A glazed wall hangs on brackets that nobody draws.
            if (thing.Element is Wall w && (w.IsStackedWall || w.WallType.Kind == WallKind.Curtain)) continue;
            places[thing] = all.Count;
            all.Add(thing);
            sizes.AddRange([min.X, min.Y, min.Z, max.X, max.Y, max.Z]);
        }
        tree = new(boxes = [.. sizes]);
        (touch, look, share, twice) = (a.Number("touch_mm").Ft(), a.Number("look_mm").Ft(), a.Number("share_pct") / 100, a.Flag("twice", true));
        bearing = a.Has("bearing_mm") ? a.Number("bearing_mm").Ft() : null;
        footed = all.Any(b => Is(b, BuiltInCategory.OST_StructuralFoundation));
        Ground = a.Has("ground_mm") ? a.Number("ground_mm").Ft()
            : Enumerable.Range(0, all.Count).Where(i => !Soil(all[i])).Select(i => boxes[6 * i + 2]).DefaultIfEmpty(0).Min() + Lintel;
    }

    static bool Is(Barrier b, params BuiltInCategory[] sorts) => b.Element.Category is { } c && sorts.Contains(c.BuiltInCategory);
    static bool Slab(Barrier b) => Is(b, BuiltInCategory.OST_Floors, BuiltInCategory.OST_Roofs, BuiltInCategory.OST_Ramps, BuiltInCategory.OST_BuildingPad) || Soil(b);
    /// <summary>Revit has it that the wall bears nothing.</summary>
    public static bool Partition(Barrier b) => b.Element is Wall { StructuralUsage: StructuralWallUsage.NonBearing };
    /// <summary>It carries others: a column, a beam, a slab or a wall that Revit has as a structural one.</summary>
    static bool Bears(Barrier b) => b.Element switch
    {
        Floor f => f.get_Parameter(BuiltInParameter.FLOOR_PARAM_IS_STRUCTURAL)?.AsInteger() == 1,
        Wall => !Partition(b),
        _ => Is(b, BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_StructuralFraming),
    };
    static bool Cast(Barrier b) => b.Element.Document.GetElement(b.Element.GetTypeId()) is StairsType { ConstructionMethod: StairsConstructionMethod.CastInPlace or StairsConstructionMethod.Precast };
    static bool Soil(Barrier b) => Is(b, BuiltInCategory.OST_Toposolid, BuiltInCategory.OST_Topography);
    /// <summary>The line it goes by, in the coordinates of this file.</summary>
    static Curve? Axis(Barrier b) => (b.Element.Location as LocationCurve)?.Curve is { } line ? b.Place is { } place ? line.CreateTransformed(place) : line : null;

    /// <param name="among">All that is looked at: two of them in one place are told once.</param>
    public void Look(Barrier b, HashSet<Barrier> among)
    {
        if (b.Body is not { } body)
        {
            Bodiless.Add(b);
            return;
        }
        if (Is(b, BuiltInCategory.OST_Floors)) Lies(b, body);
        else if (Is(b, BuiltInCategory.OST_Stairs)) Climbs(b, body);
        else if (Beam(b) is { } its) Spans(b, its);
        else Stands(b, body);
        if (twice) Twice(b, among);
    }

    /// <summary>Those whose boxes come into the box of this one, made greater by so much.</summary>
    List<Barrier> Near(Barrier b, double aside, double down, double up)
    {
        var i = 6 * places[b];
        return tree.Near(new(boxes[i] - aside, boxes[i + 1] - aside, boxes[i + 2] - down), new(boxes[i + 3] + aside, boxes[i + 4] + aside, boxes[i + 5] + up), j => all[j] != b)
            .Select(j => all[j]).Where(o => o.Body is not null).ToList();
    }

    // ---- places on a surface

    /// <summary>Places spread evenly over a triangle, a little out of order: they should not come just onto the sides of the triangles of others.</summary>
    static IEnumerable<Spot> Spread(XYZ[] t, double step)
    {
        // Seen from the widest corner the sides are the two shorter ones, so a long strip gets its places along it.
        var k = Enumerable.Range(0, 3).MaxBy(i => t[(i + 1) % 3].DistanceTo(t[(i + 2) % 3]));
        XYZ one = t[(k + 1) % 3] - t[k], other = t[(k + 2) % 3] - t[k];
        int n = Math.Max((int)Math.Ceiling(one.GetLength() / step), 1), m = Math.Max((int)Math.Ceiling(other.GetLength() / step), 1);
        var found = (from i in Enumerable.Range(0, n) from j in Enumerable.Range(0, m)
                     let u = (i + 0.317) / n let v = (j + 0.341) / m where u + v < 1 select t[k] + one * u + other * v).ToList();
        return found.Select(p => new Spot(p, one.CrossProduct(other).GetLength() / 2 / found.Count));
    }

    /// <summary>Its underside, or its top: the places that nothing of itself is under, or over.</summary>
    static List<Spot> Outer(Surface body, bool top, double step) => body.Facing(top).SelectMany(f => Spread(f.Corners, step))
        .Where(s => !body.Heights(s.At.X, s.At.Y).Any(h => top ? h > s.At.Z + 0.003 : h < s.At.Z - 0.003)).ToList();

    List<Spot> Top(Barrier b) => tops.TryGetValue(b, out var known) ? known : tops[b] = Outer(b.Body!, true, Step);

    /// <summary>Places on its upright faces, with the way out of each.</summary>
    static IEnumerable<(XYZ At, XYZ Way)> Edges(Surface body)
    {
        var p = body.Points;
        for (int i = 0; i < p.Length; i += 9)
        {
            XYZ[] t = [new(p[i], p[i + 1], p[i + 2]), new(p[i + 3], p[i + 4], p[i + 5]), new(p[i + 6], p[i + 7], p[i + 8])];
            var way = (t[1] - t[0]).CrossProduct(t[2] - t[0]);
            if (way.GetLength() > 1e-9 && way.Normalize() is var n && Math.Abs(n.Z) < 0.1)
                foreach (var s in Spread(t, 2 * Step)) yield return (s.At, n);
        }
    }

    /// <summary>Places of its underside right at the edges, where a narrow support is.</summary>
    static IEnumerable<Spot> Brim(Surface body) =>
        from e in Edges(body)
        let p = e.At - e.Way * Rim
        let heights = body.Heights(p.X, p.Y).ToList()
        where heights.Count > 0
        select new Spot(new(p.X, p.Y, heights.Min()));

    /// <summary>How far under a place the thing is, or over it: nought when it touches or holds the place inside. Null when it is not there.</summary>
    double? Apart(Surface body, XYZ p, bool above = false)
    {
        if (p.X < body.Min.X || p.X > body.Max.X || p.Y < body.Min.Y || p.Y > body.Max.Y || (above ? body.Max.Z < p.Z : body.Min.Z > p.Z)) return null;
        var heights = body.Heights(p.X, p.Y).ToList();
        var side = above ? 1 : -1;
        // The body has to go on beyond the face: a slab whose underside is level with that of a beam does not carry it.
        if (heights.Count(h => h > p.Z + side * 1.01 * touch) % 2 == 1) return 0;
        var beyond = heights.Select(h => (h - p.Z) * side).Where(d => d > 1.01 * touch).ToList();
        return beyond.Count > 0 ? beyond.Min() : null;
    }

    /// <summary>All that holds it are walls that bear nothing: where a column has been forgotten, the wall in its place hides that.</summary>
    void Soft(Barrier b, Barrier wall, XYZ? at) => Flaws.Add(new(b, "on_partition", "rests only on a wall that the model marks as non-bearing", wall, At: at));

    static Gap? Nearer(Gap? a, Gap? b) => a is null || b is not null && b.Feet < a.Feet ? b : a;

    /// <summary>How much of these places is on something, and the nearest thing to the places that are not.</summary>
    /// <param name="skip">Beyond this height a place counts only when it is on something: the head of an opening is an underside too, but nothing has to stand there.</param>
    (double Held, double All, Gap? Next) Rest(IEnumerable<Spot> spots, List<Barrier> near, bool above, double? skip = null)
    {
        var (held, whole, next) = (0.0, 0.0, (Gap?)null);
        foreach (var s in spots)
        {
            Gap? mine = null;
            foreach (var o in near)
                if (Apart(o.Body!, s.At, above) is { } far && (mine is null || far < mine.Feet))
                {
                    mine = new(far, o, s.At);
                    if (far == 0) break;
                }
            if (mine is { Feet: 0 }) held += s.Area;
            else if (skip is { } edge && (above ? s.At.Z < edge : s.At.Z > edge)) continue;
            else next = Nearer(next, mine);
            whole += s.Area;
        }
        return (held, whole, next);
    }

    /// <summary>Whether one of the others is right behind an upright side. The nearest that is not quite there is told too.</summary>
    bool Abuts(IEnumerable<(XYZ At, XYZ Way)> edges, List<Barrier> others, ref Gap? next)
    {
        foreach (var (p, way) in edges)
            foreach (var o in others)
                if (o.Body!.Holds(p + way * (1.01 * touch))) return true;
                else if (o.Meet(new(p, way), look) is var far && far < look) next = Nearer(next, new(far, o, p));
        return false;
    }

    /// <summary>How deep the body lies on the thing, measured this way through the place. Null when its edge is not there: it goes on over the support.</summary>
    double? Width(Surface body, Barrier o, XYZ at, XYZ way)
    {
        (bool Over, bool Under) There(XYZ p) => (Apart(body, p, true) == 0, Apart(o.Body!, p) == 0);
        var (wide, edge) = (0.0, false);
        foreach (var side in new[] { way, -way })
        {
            double near = 0, far = Rim;
            while (far < 2 * Lintel && There(at + side * far) is (true, true)) (near, far) = (far, far + Rim);
            for (int i = 0; i < 8; i++)
                if ((near + far) / 2 is var middle && There(at + side * middle) is (true, true)) near = middle;
                else far = middle;
            edge |= There(at + side * far) is (false, true);
            wide += near;
        }
        return edge ? wide : null;
    }

    // ---- what is wrong

    /// <summary>Nothing near holds it: tells what it does not reach, or what lies far under it, or that there is nothing at all.</summary>
    void Hangs(Barrier b, Gap? near, List<Spot> foot, string how)
    {
        if (near is not null && near.Feet <= look)
        {
            Flaws.Add(new(b, "gap", $"{how} does not reach a support", near.To, near.Feet.Mm(), near.At));
            return;
        }
        var far = Rest(foot, Near(b, 0, 1e6, 0), false).Next;
        // Slabs and stairs lie on the ground also where the rest has foundations.
        if (far is null && b.Body!.Min.Z <= Ground && (!footed || Is(b, BuiltInCategory.OST_Floors, BuiltInCategory.OST_Stairs))) OnGround.Add(b);
        else Flaws.Add(new(b, "hangs", far is null ? "no support: there is nothing under it in the model" : "no support: the nearest thing under it is far", far?.To, far?.Feet.Mm(), far?.At ?? foot.FirstOrDefault().At));
    }

    /// <summary>A column or a wall: by its foot, and by its head where it has to carry something.</summary>
    void Stands(Barrier b, Surface body)
    {
        var column = !Is(b, BuiltInCategory.OST_Walls);
        var foot = Outer(body, false, Step).Where(s => !column || s.At.Z < body.Min.Z + Foot).ToList();
        var near = Near(b, 0, look, 0);
        var (held, whole, next) = Rest(foot, near, false, column ? null : body.Min.Z + Lintel);
        // The foot of a steel post is wider than the flange of the beam that it stands on.
        bool Centred() => (foot.Aggregate(XYZ.Zero, (sum, s) => sum + s.At * s.Area) / foot.Sum(s => s.Area)) is var middle && near.Any(o => Apart(o.Body!, new(middle.X, middle.Y, body.Min.Z)) == 0);
        // What is under a corner only by chance carries nothing.
        var bare = held < Crumb * whole || whole == 0;
        // A partition over a doorway or round a duct hangs on what is over it, though it may touch something under it too. One that ends a little over a floor was meant to stand on it.
        if (Partition(b) && (bare ? !(next?.Feet <= look) : held < share * whole) && Rest(Top(b), Near(b, 0, 0, touch), true).Held > 0) return;
        if (bare) Hangs(b, next, foot, "its bottom");
        else if (held < share * whole && !(column && Centred())) Flaws.Add(new(b, "partly", "only part of the base stands on a support", null, 100 * held / whole, next?.At));
        else if (Bears(b) && near.Where(Partition).ToList() is { Count: > 0 } soft && Rest(foot, near.Except(soft).ToList(), false) is var sure && sure.Held < Crumb * whole)
        {
            // A wall round a column fills the gap under it.
            if (sure.Next?.Feet <= look) Hangs(b, sure.Next, foot, "its bottom");
            else Soft(b, soft.MaxBy(o => Rest(foot, [o], false).Held)!, foot[0].At);
        }
        // A partition may stop under a ceiling, and a column that carries beams need not reach the slab that lies on them.
        if (column ? Near(b, touch, 0, look).Any(o => Is(o, BuiltInCategory.OST_StructuralFraming)) : Partition(b)) return;
        var (reached, _, over) = Rest(Top(b).Where(s => !column || s.At.Z > body.Max.Z - Foot), Near(b, 0, 0, look), true, column ? null : body.Max.Z - Lintel);
        if (reached == 0 && over is not null && over.Feet <= look) Flaws.Add(new(b, "top_gap", "its top does not reach what is above it", over.To, over.Feet.Mm(), over.At));
    }

    /// <summary>Where along a beam something holds it: right under it, at its end or at its side.</summary>
    readonly record struct Prop(double At, XYZ Place, Barrier By, bool Under);

    /// <summary>A beam: its line, how the body goes by it, and what holds it.</summary>
    sealed class Span
    {
        public readonly List<Barrier> Near;
        public readonly Curve Line;
        public readonly XYZ Start, Way, Side, Up, Middle;
        public readonly double Length, Tall;
        public readonly List<Prop> On = [];
        /// <summary>Beams that go on where it ends, each with the end it is at.</summary>
        public readonly List<Prop> Chain = [];
        /// <summary>What each of its ends does not reach.</summary>
        public readonly Gap?[] Next = [null, null];

        public Span(Curve line, Surface body, List<Barrier> near)
        {
            (Near, Line, Start, Length) = (near, line, line.GetEndPoint(0), line.GetEndPoint(0).DistanceTo(line.GetEndPoint(1)));
            Way = (line.GetEndPoint(1) - Start).Normalize();
            Side = Way.CrossProduct(XYZ.BasisZ).Normalize();
            Up = Side.CrossProduct(Way);
            double Off(XYZ d) => body.Along(d) is var (from, to) ? (from + to) / 2 - Start.DotProduct(d) : 0;
            // The body may stand beside its line. That of a bent beam goes round: there only the height is known.
            Middle = Up * Off(Up) + (line is Line ? Side * Off(Side) : XYZ.Zero);
            Tall = body.Along(Up) is var (low, high) ? high - low : 0;
        }

        public double At(XYZ p) => (p - Start).DotProduct(Way);
        /// <summary>An end of its line, in the middle of the body.</summary>
        public XYZ Tip(int k) => Line.GetEndPoint(k) + Middle;
    }
    readonly Dictionary<Barrier, Span?> spans = [];

    /// <summary>A framing member that lies or leans; null for a post and for all the rest.</summary>
    Span? Beam(Barrier b)
    {
        if (spans.TryGetValue(b, out var known)) return known;
        if (!Is(b, BuiltInCategory.OST_StructuralFraming) || b.Body is not { } body || Axis(b) is not { IsBound: true } line
            || Math.Abs((line.GetEndPoint(1) - line.GetEndPoint(0)).Normalize().Z) >= 0.98) return spans[b] = null;
        var its = new Span(line, body, Near(b, look, look, touch));
        foreach (var p in Sparse(Outer(body, false, Step / 2).Concat(Brim(body)).Select(s => (s.At, XYZ.Zero))).Select(s => s.At))
            foreach (var o in its.Near)
                if (Apart(o.Body!, p) is not { } far) continue;
                else if (far == 0) its.On.Add(new(its.At(p), p, o, true));
                else if (far <= look && (its.At(p) < its.Length / 2 ? 0 : 1) is var half) its.Next[half] = Nearer(its.Next[half], new(far, o, p));

        // A slab holds only what is steep: a brace that stands on it.
        var beside = its.Near.Where(o => (!Slab(o) || Math.Abs(its.Way.Z) > 0.3) && !Is(o, BuiltInCategory.OST_Stairs)).ToList();
        var solid = beside.Where(o => !Is(o, BuiltInCategory.OST_StructuralFraming)).ToList();
        // What goes the same way end to end with it does not hold it: it is another link of a chain.
        var links = beside.Where(o => Is(o, BuiltInCategory.OST_StructuralFraming) && Axis(o) is Line other && its.Way.CrossProduct(other.Direction).GetLength() < 0.2).ToHashSet();
        // It may be fixed to the face of a wall with its side too. But a beam that comes to the side of this one is held by it, and not the other way round.
        foreach (var (p, off) in Sparse(Edges(body)))
            foreach (var o in Math.Abs(off.DotProduct(its.Way)) > 0.7 ? beside : solid)
                if (o.Body!.Holds(p + off * (1.01 * touch))) (links.Contains(o) ? its.Chain : its.On).Add(new(its.At(p), p, o, false));
        for (int k = 0; k < 2; k++) Reach(its, k, body, beside, links);
        return spans[b] = its;
    }

    /// <summary>
    /// What an end of a beam comes to. Rays go from inside of it out along it: to the end of its line, which a steel one stops short of,
    /// to its own end, and on to what it does not reach.
    /// </summary>
    void Reach(Span its, int k, Surface body, List<Barrier> beside, HashSet<Barrier> links)
    {
        var way = (its.Line is Line ? its.Way : its.Line.ComputeDerivatives(k, true).BasisX.Normalize()) * (2 * k - 1);
        var end = its.Tip(k);
        // So much longer than its line the body is, or shorter.
        var over = its.Line is Line ? body.Along(way).To - end.DotProduct(way) : 0;
        var (inside, tip) = (Math.Min(its.Length / 4, 500.0.Ft()) + Math.Max(-over, 0), end + way * Math.Max(over, 0));
        var reach = inside + Math.Max(over, 0);
        // A steel beam does not touch the web between the flanges of a column, nor the back of a pocket in a wall. A lintel is in the outline of its wall from end to end.
        var pocket = new Lazy<bool>(() => beside.Any(o => Embraces(o, tip) && !Embraces(o, (its.Tip(0) + its.Tip(1)) / 2)));
        foreach (var o in beside)
        {
            var chained = links.Contains(o);
            // One that comes at a sharp angle is cut long before the end of its line, so what is left is measured straight across.
            var across = Axis(o) is Line line && way.CrossProduct(line.Direction).GetLength() is > 0.2 and var sine ? sine : 1;
            foreach (var h in new[] { 0.013, -0.33, 0.33 })
            {
                var from = end - way * inside + its.Up * (h * its.Tall) + its.Side * (0.007 * its.Tall);
                var far = !chained && o.Body!.Holds(from) ? 0 : o.Meet(new(from, way), reach + look);
                var gap = far - inside - over;
                if (far >= reach + look || gap * across >= look) continue;
                if (far <= reach + touch || pocket.Value) (chained ? its.Chain : its.On).Add(new(k * its.Length, tip, o, false));
                else if (!chained) its.Next[k] = Nearer(its.Next[k], new(gap, o, end + way * over));
            }
        }
    }

    /// <summary>One place of those that are next to each other: a truss of round bars has thousands of tiny faces.</summary>
    static IEnumerable<(XYZ At, XYZ Way)> Sparse(IEnumerable<(XYZ At, XYZ Way)> all)
    {
        static int Cell(double x) => (int)Math.Floor(x / (4 * Rim));
        return all.DistinctBy(s => (Cell(s.At.X), Cell(s.At.Y), Cell(s.At.Z), Math.Round(s.Way.X), Math.Round(s.Way.Y)));
    }

    /// <summary>The place is inside of the outline of a straight thing, though maybe not of its body: its corners are seen from there on all sides.</summary>
    static bool Embraces(Barrier o, XYZ p)
    {
        if (o.Body is not { } body || p.Z < body.Min.Z || p.Z > body.Max.Z || p.X < body.Min.X || p.X > body.Max.X || p.Y < body.Min.Y || p.Y > body.Max.Y) return false;
        if (o.Element.Location is LocationCurve { Curve: not Line }) return false;
        var (all, turns) = (body.Points, new List<double>());
        for (int i = 0; i < all.Length; i += 3) turns.Add(Math.Atan2(all[i + 1] - p.Y, all[i] - p.X));
        turns.Sort();
        return turns.Zip(turns.Skip(1), (a, b) => b - a).Append(turns[0] + 2 * Math.PI - turns[^1]).Max() < Math.PI;
    }

    /// <summary>Which of its ends are held. One that goes on far beyond its second support has both of them in one half.</summary>
    static (bool First, bool Last) Held(IEnumerable<double> at, double length)
    {
        var all = at.ToList();
        var (first, last) = (all.Any(x => x <= length / 2), all.Any(x => x >= length / 2));
        return first != last && all.Max() - all.Min() > length / 3 ? (true, true) : (first, last);
    }

    /// <summary>The wall goes on over the beam there: the beam is inside of it.</summary>
    bool Inside(Barrier b, Span its, Prop p) => p.By.Element is Wall && its.Start + its.Way * Math.Clamp(p.At, Rim, its.Length - Rim) + its.Middle is var at
        && p.By.Body!.Heights(at.X, at.Y).Any(h => h > b.Body!.Max.Z + touch);

    /// <summary>Nothing holds it but walls that go on over it, whatever walls these are.</summary>
    bool Walled(Barrier b, Span its) => its.On.Count > 0 && its.On.All(p => Inside(b, its, p));

    /// <summary>Whether the thing holds up a node of beams. A beam does when it goes on past the node, stands without it or comes to it steeply, like the bar of a truss.</summary>
    bool Firm(Barrier o, XYZ node)
    {
        if (Beam(o) is not { } s) return !Partition(o);
        var at = s.At(node);
        return Math.Abs(s.Way.Z) > 0.3 || at > Node && at < s.Length - Node || Held(s.On.Where(p => !Partition(p.By) && Math.Abs(p.At - at) >= Node).Select(p => p.At), s.Length) is (true, true);
    }

    /// <summary>
    /// The end of a level beam comes only to a wall that bears nothing, or to ends of others that have nothing there either, so that each seems to be held by the next one:
    /// a column has been forgotten. Tells that, once for a node, and gives false when the end is held or touches nothing at all.
    /// </summary>
    bool Loose(Barrier b, Span its, int k)
    {
        var place = its.Tip(k);
        List<Prop> Here(Span s) => s.On.Concat(s.Chain).Where(p => Math.Abs(p.At - s.At(place)) < Node && !(Beam(p.By) is { } o && Walled(p.By, o))).ToList();
        var mine = Here(its);
        var around = mine.Concat(mine.Select(p => Beam(p.By)).OfType<Span>().Distinct().SelectMany(Here)).Select(p => p.By).Where(o => o != b).Distinct().ToList();
        if (Math.Abs(its.Way.Z) > 0.3 || mine.Count == 0 || around.Any(o => Firm(o, place))) return false;
        if (its.Next[k] is { } gap && Firm(gap.To, place)) Flaws.Add(new(b, "gap", "one end does not reach a support", gap.To, gap.Feet.Mm(), gap.At));
        // A lintel may have one of its ends at a column.
        else if (!mine.All(p => Inside(b, its, p)) && !nodes.Any(n => n.DistanceTo(place) < Node))
        {
            nodes.Add(place);
            if (around.FirstOrDefault(Partition) is { } wall) Soft(b, wall, place);
            else Flaws.Add(new(b, "leans", "there is nothing under the node: the beam ends here are held only by each other", around[0], At: place));
        }
        return true;
    }

    /// <summary>A beam that seems to be held: whether that is a wall that bears nothing, or beams that hang on each other.</summary>
    void Doubt(Barrier b, Span its, Func<List<double>, (bool First, bool Last)> ends)
    {
        if (Walled(b, its) || Loose(b, its, 0) | Loose(b, its, 1)) return;
        var soft = its.On.Where(p => Partition(p.By) && !Inside(b, its, p)).ToList();
        if (soft.Count > 0 && ends(its.On.Except(soft).Select(p => p.At).ToList()) is var (first, last) && !(first && last)
            && soft.Cast<Prop?>().FirstOrDefault(p => p!.Value.At < its.Length / 2 ? !first : !last) is { } prop) Soft(b, prop.By, prop.Place);
    }

    /// <summary>A beam: something has to hold it in each half, from below, at its side or at the end.</summary>
    void Spans(Barrier b, Span its)
    {
        var leans = new List<(double At, Barrier To)>();
        (bool First, bool Last) Ends(List<double> at)
        {
            if (Held(at, its.Length) is (true, true)) return (true, true);
            // An edge beam hangs on the ends of those that come to its side, and a beam may go on where another ends: each of them has to have enough to stand on without it.
            var others = its.Chain.Select(p => (p.At, p.By)).Concat(from o in its.Near let here = Beam(o)?.On.Where(p => p.By == b).ToList()
                                                                    where here?.Any(p => p.Under) == false from p in here select (its.At(p.Place), o));
            foreach (var (place, o) in others.DistinctBy(x => (x.Item2, x.Item1 < its.Length / 2)).ToList())
                if (Beam(o) is { } other && other.On.Where(p => p.By != b).Select(p => p.At).ToList() is { Count: > 0 } rest)
                    if (Held(rest, other.Length) is (true, true)) at.Add(place);
                    else leans.Add((place, o));
            return Held(at, its.Length);
        }
        var (first, last) = Ends(its.On.Select(p => p.At).ToList());
        var free = first ? 1 : 0;
        if (first && last) Doubt(b, its, Ends);
        else if (!first && !last)
            Flaws.Add(Nearer(its.Next[0], its.Next[1]) is { } gap ? new(b, "gap", "neither end reaches a support", gap.To, gap.Feet.Mm(), gap.At)
                : leans.Count > 0 ? new(b, "leans", "has no support of its own, held only by beams that are themselves held at one end", leans[0].To, At: its.Tip(0))
                : new(b, "hangs", "rests on nothing", At: (its.Tip(0) + its.Tip(1)) / 2));
        else if (!Loose(b, its, free))
        {
            var to = leans.Where(l => l.At < its.Length / 2 == !first).Select(l => l.To).FirstOrDefault();
            Flaws.Add(its.Next[free] is { } gap && (to is null || gap.Feet < Step) ? new(b, "gap", "one end does not reach a support", gap.To, gap.Feet.Mm(), gap.At)
                : to is not null ? new(b, "leans", "one end is held only by a beam that is itself held at one end", to, At: its.Tip(free))
                : new(b, "one_end", "held at one end, the other is free: a cantilever or a missing support", At: its.Tip(free)));
        }
        if (bearing is not { } wide) return;
        for (int k = 0; k < 2; k++)
            if (its.On.Where(p => p.Under && (k == 0 ? p.At < its.Length / 2 : p.At > its.Length / 2)).OrderBy(p => k == 0 ? p.At : -p.At).FirstOrDefault() is { By: { } by } on
                && Width(b.Body!, by, on.Place, its.Way) is { } got && got < wide - 0.1 * Rim)
                Flaws.Add(new(b, "bearing", "the bearing depth of the end is less than named", by, got.Mm(), on.Place));
    }

    /// <summary>A slab: it lies on something, or its edge is set against something.</summary>
    void Lies(Barrier b, Surface body)
    {
        var near = Near(b, look, look, touch);
        var (others, brim, on, next, sure) = (near.Where(o => !Slab(o)).ToList(), Brim(body).ToList(), new Dictionary<Barrier, List<XYZ>>(), (Gap?)null, (Gap?)null);
        foreach (var o in others)
            foreach (var (p, far) in Top(o).Select(s => (s.At, Apart(body, s.At, true))).Concat(brim.Select(s => (s.At, Apart(o.Body!, s.At)))))
                if (far is null) continue;
                else if (far > 0) (next, sure) = (Nearer(next, new(far.Value, o, p)), Partition(o) ? sure : Nearer(sure, new(far.Value, o, p)));
                else if (on.TryGetValue(o, out var known)) known.Add(p);
                else on[o] = [p];
        if (on.Count == 0)
        {
            var foot = Outer(body, false, Math.Max(Step, Math.Sqrt((body.Max.X - body.Min.X) * (body.Max.Y - body.Min.Y) / 1500)));
            var (held, _, below) = Rest(foot, near, false);
            next = Nearer(next, below);
            if (held == 0 && !Abuts(Edges(body), others, ref next)) Hangs(b, next, foot, "floor");
        }
        else if (Bears(b) && on.Keys.All(Partition) && near.Where(o => !Partition(o)).ToList() is var firm && Rest(Outer(body, false, 5 * Step), firm, false).Held == 0
            && !Abuts(Edges(body), firm.Where(o => !Slab(o)).ToList(), ref sure))
        {
            if (sure?.Feet <= look) Hangs(b, sure, [], "floor");
            else Soft(b, on.MaxBy(o => o.Value.Count).Key, on.MaxBy(o => o.Value.Count).Value[0]);
        }
        if (bearing is not { } wide) return;
        foreach (var (o, found) in on)
        {
            if (Axis(o) is not Line axis || Math.Abs(axis.Direction.Z) > 0.1)
            {
                if (o.Element.Location is LocationCurve) Bent.Add(o);
                continue;
            }
            var across = axis.Direction.CrossProduct(XYZ.BasisZ).Normalize();
            var least = found.OrderBy(p => p.DotProduct(axis.Direction)).Where((_, i) => i % Math.Max(found.Count / 8, 1) == 0)
                .Select(p => (At: p, Wide: Width(body, o, p, across))).Where(x => x.Wide is not null).OrderBy(x => x.Wide).FirstOrDefault();
            if (least.Wide < wide - 0.1 * Rim) Flaws.Add(new(b, "bearing", "the bearing depth of the edge is less than named", o, least.Wide.Value.Mm(), least.At));
        }
    }

    /// <summary>A stair: its foot stands on something, its head is set against something or lies on it.</summary>
    void Climbs(Barrier b, Surface body)
    {
        var (near, p) = (Near(b, look, look, touch), body.Points);
        // The foot of a sloping run may be a mere line: its lowest corners and the middles between them.
        var low = Enumerable.Range(0, p.Length / 3).Select(i => new XYZ(p[3 * i], p[3 * i + 1], p[3 * i + 2])).Where(c => c.Z < body.Min.Z + 0.003)
            .DistinctBy(c => (Math.Round(c.X, 2), Math.Round(c.Y, 2))).Take(40).ToList();
        var foot = low.Concat(low.Zip(low.Skip(1), (c, d) => c * 0.483 + d * 0.517)).Select(c => new Spot(c, 1)).Concat(Outer(body, false, Step).Where(s => s.At.Z < body.Min.Z + Foot)).ToList();
        var (held, _, next) = Rest(foot, near, false);
        if (held == 0) Hangs(b, next, foot, "its bottom");
        // The finish of a floor, with its insulation, is not what a flight of concrete stands on.
        else if (Cast(b) && near.Where(o => o.Element is Floor && !Bears(o)).ToList() is { Count: > 0 } finish && Rest(foot, near.Except(finish).ToList(), false) is var firm && firm.Held == 0
            && firm.Next is { } slab && (Bears(slab.To) || Is(slab.To, BuiltInCategory.OST_StructuralFoundation)))
            Flaws.Add(new(b, "on_finish", "stands on the floor finish and does not reach the structural slab: below_mm lowers the first run down to it", slab.To, slab.Feet.Mm(), slab.At));

        if (b.Element is not Stairs stair || stair.GetStairsRuns().Count == 0) return;
        var shape = new StairShape(stair);
        var (last, top) = (shape.Runs[^1], shape.Low + shape.Runs[^1].Run.TopElevation);
        if (Rest(Outer(body, false, Step).Where(s => s.At.Z > body.Max.Z - look), near, false).Held > 0) return;
        // The body of a run ends one riser lower than the run: the last riser is the edge of the slab.
        var head = shape.Top is not null ? Edges(body).Where(e => e.At.Z > body.Max.Z - look)
            : from k in Enumerable.Range(-2, 5) from h in Enumerable.Range(0, 12)
              let end = last.End.Off(0, k * 0.21 * last.Width) select (new XYZ(end.X, end.Y, top - Rim - h * 5 * Rim), last.End.Along);
        Gap? over = null;
        if (Abuts(head, near, ref over)) return;
        Flaws.Add(over is not null ? new(b, "top_gap", "its top does not reach a support", over.To, over.Feet.Mm(), over.At)
            : new(b, "top_gap", "its top rests on nothing", At: last.End.At + XYZ.BasisZ * top));
    }

    /// <summary>Two of a sort that fill most of the same place, whatever their types are.</summary>
    void Twice(Barrier b, HashSet<Barrier> among)
    {
        double Common(int j, int k) => Enumerable.Range(0, 3).Aggregate(1.0, (v, x) => v * Math.Max(Math.Min(boxes[j + 3 + x], boxes[k + 3 + x]) - Math.Max(boxes[j + x], boxes[k + x]), 0));
        var i = 6 * places[b];
        foreach (var o in Near(b, 0, 0, 0).Where(o => o.Link is null && Is(o, b.Element.Category.BuiltInCategory) && !(among.Contains(o) && o.Element.Id.Value < b.Element.Id.Value)))
        {
            var j = 6 * places[o];
            if (Common(i, j) < 0.4 * Math.Min(Common(i, i), Common(j, j))) continue;
            var (mine, its) = (Bodies.Of(b.Element), Bodies.Of(o.Element));
            double common = 0, least = Math.Min(mine.Sum(s => s.Volume), its.Sum(s => s.Volume));
            foreach (var one in mine)
                foreach (var other in its)
                    try { common += Bodies.Common(one, other)?.Volume ?? 0; }
                    catch (Autodesk.Revit.Exceptions.ApplicationException) { }
            if (common > 0.5 * least) Flaws.Add(new(b, "twice", "stands in the place of another one like it", o, 100 * common / least, (b.Body!.Min + b.Body.Max) / 2));
        }
    }
}
