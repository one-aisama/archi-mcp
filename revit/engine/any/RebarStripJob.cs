using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>
/// Strip footings, ring beams and grade beams as one net. Where strips meet, the bars of one go through and those of the other end at
/// its face; bars bent round the corner, or straight ones, join them. They lie on the long bars, each where it goes into no other.
/// </summary>
sealed class RebarStripJob : RebarWholeJob
{
    public override string Name => "job.rebar_strip";
    public override string Title => "Reinforcement of strips (foundation, belt, grade beam): sole mesh, longitudinal bars, stirrups, L- and U-bars at joints, starter bars";
    public override string Synonyms => "strip footing rebar, ring beam rebar, grade beam rebar, strip foundation reinforcement, reinforcing belt, "
        + "sole mesh, corner bars, L-bars at corners, starter bars for walls, starter bars for tie columns, "
        + "grillage reinforcement";

    static Field Layers(string name, string title) => new(name, Kind.List, title + ": layers from the face inward. null: none")
    {
        Optional = true, None = true, Filled = true,
        Item = [Bar(), new("count", Kind.Number, "How many bars in the layer, evenly across the width") { Whole = true, Min = 1, Max = 100 },
            Field.Mm("gap_mm", "Clear distance to the layer before it; the first has none", 1) with { Optional = true }],
    };

    static Field Joint(string name, string where) => new(name, Kind.Group, $"Bent bars {where} at the first layers of the bottom and top. null: without them")
    {
        Optional = true, None = true,
        Item =
        [
            Bar(), new("as", Kind.Choice, "angle: L-shaped: each continues a longitudinal bar and turns along the other strip; loop: U-shaped: they wrap the longitudinal bars in pairs")
                { Options = ["angle", "loop"] },
            Leg, new("to", Kind.Choice, "To which longitudinal bars: edge: the outer ones, all: all of them") { Options = ["edge", "all"], Optional = true, Otherwise = "all" },
            new("sides", Kind.Bool, "To the side bars too") { Optional = true, Otherwise = false },
        ],
    };
    static Field Leg => Field.Mm("leg_mm", "How far they go into each strip, from the face of the other", 1);

    public override Field[] Fields =>
    [
        new("elements", Kind.Texts, "Strips of one network: wall foundations, beams, structural walls: numbers in the project or uid. Joints are looked for between the named ones; "
            + "at a corner the bars of the one named earlier go straight through. Cover is taken from the faces (rebar.cover)"),
        Covers.Field,
        new("sole", Kind.Group, "Sole mesh at the bottom face. null: none")
        {
            Optional = true, None = true,
            Item =
            [
                new("across", Kind.Group, "Main bars across the strip, nearer the face")
                {
                    Item = [Bar(), Field.Mm("step_mm", "Spacing", 10),
                        Field.Mm("into_mm", "On a strip that ends at a joint they also go on past the face of the other one by. If not named, up to the face", 1) with { Optional = true }],
                },
                new("along", Kind.Group, "Distribution bars along, on the main ones")
                {
                    Item = [Bar(), Field.Mm("step_mm", "Spacing", 10), Leg with { Optional = true, None = true,
                        Title = "At joints they are continued by straight bars up to the far face of the other strip; how far those go back, mm. null: without them" }],
                },
            ],
        },
        Layers("bottom", "Bottom longitudinal"), Layers("top", "Top longitudinal"),
        new("side", Kind.Group, "Side bars at the side faces. null: none") { Optional = true, None = true,
            Item = [Bar(), new("count", Kind.Number, "How many at each face, evenly over the height") { Whole = true, Min = 1, Max = 50 }] },
        Ties("the strip end or the face of another strip", "the other end of the segment") with { Optional = true, None = true, Title = "Stirrups. null: none" },
        new("inner", Kind.Group, "A second stirrup around the middle bars of the bottom layer, at every main one. null: none")
            { Optional = true, None = true, Item = [new("from", Kind.Number, "From which bar of the first bottom layer") { Whole = true, Min = 2, Max = 99 },
                new("to", Kind.Number, "Up to which") { Whole = true, Min = 2, Max = 99 }] },
        Field.Mm("down_mm", "The rib cage is lowered below its bottom, into the sole, by: that far to the bottom of the stirrups", 0) with { Optional = true, Otherwise = 0 },
        Joint("corner", "at corners"), Joint("tee", "at tees"),
        new("cross", Kind.Group, "Straight bars at crossings: they pass through the other strip and join the longitudinal bars of the interrupted one. null: without them")
            { Optional = true, None = true, Item = [Bar(), Leg] },
        .. Pieces,
        new("dowels", Kind.List, "Starter bars for walls and columns (tie columns) that stand on the strip: each of their vertical bars gets its own. null: none")
        {
            Optional = true, None = true,
            Item = [new("for", Kind.Texts, "Reinforced walls and columns: numbers in the project or uid"), Bar(), Field.Mm("leg_mm", "Length of the leg at the bottom. If not named, straight", 1) with { Optional = true },
                Field.Mm("above_mm", "Above the top of the strip", 1), Field.Mm("stagger_mm", "Every second one higher still by") with { Optional = true, Otherwise = 0 }],
        },
        OverHand,
    ];

    /// <summary>Equal bars at one height, and where they stand across the strip.</summary>
    sealed record Layer(string Name, RebarBarType Type, double Z, double[] Y)
    {
        public double R => Thick(Type) / 2;
    }

    /// <summary>What the section of a strip is made of, the same all along it.</summary>
    sealed class Section
    {
        public readonly Strip Strip;
        /// <summary>The rectangle inside of the ties.</summary>
        public readonly double Left, Right, Top, Bottom;
        public readonly double Leg, Bend;
        /// <summary>Where bars at the lower face begin.</summary>
        public readonly double Deep;
        public readonly List<Layer> Low = [], High = [], Sides = [];

        public Section(Work work, Args a, Strip strip)
        {
            Strip = strip;
            double Keep(double y, double z) => strip.Cover(strip.Axes.OfVector(new(0, y, z)));
            if (a.Group("ties") is { } ties) (Leg, Bend) = work.Get<RebarBarType>(ties, "type") is var t ? (Thick(t), t.StirrupTieBendDiameter.Mm() / 2) : default;
            Deep = strip.Bottom + Keep(0, -1);
            var net = a.Group("sole") is not { } sole ? 0 : Thick(work.Get<RebarBarType>(sole.Group("across")!, "type")) + Thick(work.Get<RebarBarType>(sole.Group("along")!, "type"));
            var down = a.Number("down_mm");
            if (down > 0 && net > 0) throw new Refusal("bad_args", "The rib stands on a sole that has its own strips and its own mesh: reinforce them with two commands", a.Where("down_mm"));
            (Left, Right) = (strip.Width / 2 - Keep(1, 0) - Leg, -strip.Width / 2 + Keep(-1, 0) + Leg);
            (Top, Bottom) = (strip.Top - Keep(0, 1) - Leg, (down > 0 ? strip.Bottom - down : Deep + net) + Leg);
            if (Leg > 0 && (Left - Right < 4 * Bend || Top - Bottom < 4 * Bend)) throw new Refusal("bad_args",
                $"A stirrup with such bends does not fit into a {strip.Width:0.#} × {strip.Top - strip.Bottom:0.#} mm section", a.Group("ties")!.Where("type"));
            foreach (var (name, words, up, into) in new[] { ("bottom", "bottom", 1, Low), ("top", "top", -1, High) })
                foreach (var (layer, n) in a.List(name).Select((l, n) => (l, n)))
                {
                    var (type, count) = (work.Get<RebarBarType>(layer, "type"), layer.Whole("count", 0));
                    if (n == 0 == layer.Has("gap_mm")) throw new Refusal("bad_args", n == 0 ? "The first layer lies on the stirrups: there is no clear distance to it" : "The clear distance to the layer before this one is not named",
                        layer.Where("gap_mm"));
                    var r = Thick(type) / 2;
                    var q = n == 0 ? Places.Corner(Bend, r) : r;
                    var z = n == 0 ? up > 0 ? Bottom + q : Top - q : into[^1].Z + up * (into[^1].R + layer.Number("gap_mm") + r);
                    var (right, step) = (Right + q, count > 1 ? (Left - Right - 2 * q) / (count - 1) : 0);
                    if (count > 1 && step < 2 * r) throw new Refusal("bad_args", $"{count} bars {type.Name} do not fit into the strip width", layer.Where("count"));
                    into.Add(new(words, type, z, count > 1 ? Enumerable.Range(0, count).Select(k => right + k * step).ToArray() : [(Left + Right) / 2]));
                }
            if (Low.Count > 0 && High.Count > 0 && High[^1].Z - Low[^1].Z < High[^1].R + Low[^1].R) throw new Refusal("bad_args",
                $"The bottom and top layers do not fit into the strip height of {strip.Top - strip.Bottom:0.#} mm", a.Where("bottom"));
            if (a.Group("side") is not { } side) return;
            if (Low.Count == 0 || High.Count == 0) throw new Refusal("bad_args", "Side bars stand between the bottom and top ones, and there are none: bottom, top", a.Where("side"));
            var (bar, many) = (work.Get<RebarBarType>(side, "type"), side.Whole("count", 0));
            for (int k = 1; k <= many; k++)
                Sides.Add(new("side", bar, Low[0].Z + k * (High[0].Z - Low[0].Z) / (many + 1), [Right + Thick(bar) / 2, Left - Thick(bar) / 2]));
        }
    }

    /// <summary>A stretch of a strip whose bars go from one end of it to the other.</summary>
    /// <param name="Start">What they keep from its ends: nothing where a face of another strip is.</param>
    sealed record Span(double From, double To, double Start, double End);

    protected override void Compose(Work work, Args a, Planned plan, List<string> also)
    {
        if (!new[] { "sole", "bottom", "top" }.Any(a.Has)) throw new Refusal("bad_args", "Not a single bar is named: sole, bottom, top", a.At);
        if (a.Has("ties") && !a.Has("bottom") && !a.Has("top")) throw new Refusal("bad_args", "Stirrups hold longitudinal bars, and there are none: bottom, top", a.Where("ties"));
        if (a.Has("inner") && (!a.Has("ties") || !a.Has("bottom"))) throw new Refusal("bad_args", "The second stirrup stands at the main ones around the bottom bars: ties and bottom are needed", a.Where("inner"));
        var (strips, knots) = Strip.Net(work, a, Elements(work, a));
        Lacking(work, a, knots);
        var sections = strips.ToDictionary(s => s, s => new Section(work, a, s));
        var spans = strips.ToDictionary(s => s, s => Spans(s, knots));
        foreach (var s in strips)
            foreach (var span in spans[s])
            {
                if (a.Group("sole") is { } sole) Sole(work, a, sole, sections[s], span, plan);
                foreach (var layer in sections[s].Low.Concat(sections[s].High).Concat(sections[s].Sides)) Lay(a, s, layer, span, plan);
                if (a.Group("ties") is { } ties) Hoops(work, a, ties, sections[s], span, plan, also);
            }
        foreach (var k in knots) new Meeting(work, a, k, sections, spans, plan, also).Join();
        foreach (var dowels in a.List("dowels")) Dowels(work, dowels, sections, knots, plan, also);
        foreach (var (one, other) in strips.SelectMany((s, i) => strips.Skip(i + 1).Where(s.Steps).Select(o => (s, o))))
            also.Add($"{one.Words(work)} and {other.Words(work)} follow one another, but their cross sections differ: the bars of one do not go into the other, tie them with rebar.create");
        if (strips.Count > 1) also.Add($"Joints between strips: corners: {knots.Count(k => k.Kind == Knot.Sort.Corner)}, tees: {knots.Count(k => k.Kind == Knot.Sort.Tee)}, "
            + $"crossings: {knots.Count(k => k.Kind == Knot.Sort.Cross)}");
    }

    /// <summary>A knot that nothing was said about is no choice of the designer: all that has to be told is asked for at once.</summary>
    static void Lacking(Work work, Args a, List<Knot> knots)
    {
        var lacking = new List<string>();
        void Ask(string name, string words, IEnumerable<Knot> at) { if (at.Any()) lacking.Add($"{name} — {words}: {string.Join("; ", at.Take(5).Select(k => k.Words(work)))}"); }
        if (a.Has("bottom") || a.Has("top"))
            foreach (var (name, words, kind) in new[] { ("corner", "corners", Knot.Sort.Corner), ("tee", "tees", Knot.Sort.Tee), ("cross", "crossings", Knot.Sort.Cross) })
                if (!a.Names(name)) Ask(name, words, knots.Where(k => k.Kind == kind));
        if (a.Group("sole")?.Group("along")?.Names("leg_mm") == false) Ask("sole.along.leg_mm", "sole joints", knots);
        if (lacking.Count > 0) throw new Refusal("bad_args", $"It is not said what to tie the bars with at the joints. {string.Join(". ", lacking)}. Without a tie: null", a.At);
    }

    static List<Span> Spans(Strip s, List<Knot> knots)
    {
        var (way, spans) = (s.Axes.BasisX, new List<Span>());
        double from = 0, to = s.Length, start = s.End(-way), end = s.End(way), least = 0;
        foreach (var k in knots.Where(k => k.Through == s && k.Kind == Knot.Sort.Corner))
        {
            // Bars that go through a corner end at the outer face of the other strip, whichever of the two has the concrete there.
            var (a, b) = k.Around(s)!.Value;
            if (k.AtThrough < s.Length / 2 && a < 1) (from, start) = (a, Math.Max(start, k.Cut.Cover(-way)));
            if (k.AtThrough > s.Length / 2 && b > s.Length - 1) (to, end) = (b, Math.Max(end, k.Cut.Cover(way)));
        }
        foreach (var (a, b, half) in knots.Where(k => k.Cut == s).Select(k => (k.Around(s)!.Value.From, k.Around(s)!.Value.To, k.Through.Width / 2)).OrderBy(k => k.From))
        {
            if (a - from >= Math.Max(half, least) - 1) spans.Add(new(from, a, start, 0));
            (from, start, least) = (b, 0, half);
        }
        if (to - from > Math.Max(1, least - 1)) spans.Add(new(from, to, start, end));
        return spans;
    }

    /// <summary>Whether a bar that belongs to this element goes on where Revit knows no concrete of its.</summary>
    static bool IsBeyond(Element host, IEnumerable<Strip.Part> parts)
    {
        var around = RebarHostData.GetRebarHostDirectNeighbors(host);
        return parts.Any(p => p.Host.Id != host.Id && !around.Contains(p.Host.Id));
    }

    static void Lay(Args a, Strip s, Layer layer, Span span, Planned plan)
    {
        // A piece that lies beside another one is the nearer of both to the middle of the strip.
        var pieces = layer.Y.SelectMany((y, bar) => Cut(a, span.From + span.Start, span.To - span.End, bar).Select(p => (p.From, p.To, Y: p.Beside ? y - (y > 0 ? 2 : -2) * layer.R : y)));
        foreach (var g in pieces.GroupBy(p => (Math.Round(p.From, 2), Math.Round(p.To, 2))))
        {
            var (from, to, _) = g.First();
            var host = s.Host((from + to) / 2);
            foreach (var (y, step, count) in Places.Rows(g.Select(p => p.Y)))
                plan.Put(host, new(layer.Name, layer.Type, s.At(from, y, layer.Z), s.At(to, y, layer.Z)) { To = s.Axes.BasisY, Count = count, Step = step, Beyond = IsBeyond(host, s.Near(from, to)) });
        }
    }

    static void Sole(Work work, Args a, Args sole, Section i, Span span, Planned plan)
    {
        var (s, across, along) = (i.Strip, sole.Group("across")!, sole.Group("along")!);
        var (type, bar, step) = (work.Get<RebarBarType>(across, "type"), work.Get<RebarBarType>(along, "type"), across.Number("step_mm"));
        var (r, z, right, left) = (Thick(type) / 2, i.Deep + Thick(type) / 2, i.Right - i.Leg, i.Left + i.Leg);
        // Right behind the face of another strip lies a bar of that one.
        var (from, to) = (span.From + (span.Start > 0 ? span.Start + r : step / 2), span.To - (span.End > 0 ? span.End + r : step / 2));
        foreach (var g in (to > from ? Places.Along(to - from, [(step, null)], 4 * r)!.Select(x => from + x) : [(span.From + span.To) / 2]).GroupBy(x => s.Host(x).Id))
            foreach (var (x, pace, count) in Places.Rows(g))
                plan.Put(s.Host(x), new("sole across", type, s.At(x, right, z), s.At(x, left, z)) { To = s.Axes.BasisX, Count = count, Step = pace });
        Lay(a, s, new("sole along", bar, i.Deep + 2 * r + Thick(bar) / 2, Spread(right, left, bar, along.Number("step_mm"))), span, plan);
    }

    static double[] Spread(double right, double left, RebarBarType bar, double step) =>
        Places.Along(left - right - Thick(bar), [(step, null)], 2 * Thick(bar))!.Select(y => right + Thick(bar) / 2 + y).ToArray();

    static void Hoops(Work work, Args a, Args ties, Section i, Span span, Planned plan, List<string> also)
    {
        var (s, type, hook, length) = (i.Strip, work.Get<RebarBarType>(ties, "type"), work.Get<RebarHookType>(ties, "hook"), span.To - span.From);
        var zones = ties.List("zones").Select(z => (Step: z.Number("step_mm"), Length: z.Has("length_mm") ? z.Number("length_mm") : (double?)null)).ToList();
        var (first, free) = (ties.Number("first_mm"), length - ties.Number("first_mm") - ties.Number("last_mm"));
        var places = free < 0 ? null : Places.Along(free, zones, 2 * i.Leg);
        if (places is null)
        {
            // In a net there are short strips too, and the smallest step is on the safe side.
            places = free < 0 ? [length / 2 - first] : Places.Along(free, [(zones.Min(z => z.Step), null)], 2 * i.Leg)!;
            also.Add($"{s.Words(work)}: the segment of {length:0} mm is shorter than the named stirrup zones, on it they stand with the smallest spacing {zones.Min(z => z.Step):0.#} mm");
        }
        var hoops = new List<(string Name, double Right, double Left, double Off)> { ("stirrups", i.Right, i.Left, 0) };
        if (a.Group("inner") is { } inner)
        {
            var (y, from, to, q) = (i.Low[0].Y, inner.Whole("from", 0), inner.Whole("to", 0), Places.Corner(i.Bend, i.Low[0].R));
            if (from >= to || to >= y.Length) throw new Refusal("bad_args", $"The second stirrup encloses the middle bars: from is less than to, and to is less than {y.Length}", inner.Where("to"));
            hoops.Add(("inner stirrups", y[from - 1] - q, y[to - 1] + q, i.Leg));
        }
        var half = i.Leg / 2;
        foreach (var (name, right, left, off) in hoops)
            foreach (var g in places.Select(p => span.From + first + p).Select(x => x + off > span.To - span.End - i.Leg ? x - off : x + off).GroupBy(x => s.Host(x).Id))
                foreach (var (x, step, count, corner) in Turned(g, ties.Flag("turned")))
                {
                    XYZ[] round = [s.At(x, right - half, i.Top + half), s.At(x, right - half, i.Bottom - half), s.At(x, left + half, i.Bottom - half), s.At(x, left + half, i.Top + half)];
                    plan.Put(s.Host(x), new(name, type, Enumerable.Range(2 * corner, 5).Select(n => round[n % 4]).ToArray())
                        { Tie = true, Start = (hook, null), End = (hook, null), To = s.Axes.BasisX, Count = count, Step = step });
                }
    }

    /// <summary>
    /// A knot seen from above, in millimetres from where the axes cross. P goes along the strip whose bars pass through, S along the one
    /// that is cut; where a strip is on one side only, its axis looks there.
    /// </summary>
    sealed class Meeting
    {
        readonly (Work Work, Args Asked, Planned Plan, List<string> Also) by;
        readonly Knot knot;
        readonly Section through, cut;
        readonly XYZ centre, p, s;
        /// <summary>Half of the strip that passes, and of the one that is cut: their faces are there.</summary>
        readonly double halfP, halfS;
        /// <summary>How far bars may go from the middle: along P, back along it, and the same along S.</summary>
        readonly double onP, backP, onS, backS;
        readonly HashSet<string> cramped = [];

        public Meeting(Work work, Args a, Knot k, Dictionary<Strip, Section> sections, Dictionary<Strip, List<Span>> spans, Planned plan, List<string> also)
        {
            (by, knot, through, cut) = ((work, a, plan, also), k, sections[k.Through], sections[k.Cut]);
            (centre, halfP, halfS) = (k.Through.At(k.AtThrough, 0, 0), k.Through.Width / 2, k.Cut.Width / 2);
            (XYZ, double, double) Seen(Strip of, double at)
            {
                if (spans[of] is not { Count: > 0 } all) return (of.Axes.BasisX, 0, 0);
                var (on, back) = (all[^1].To - all[^1].End - at, at - all[0].From - all[0].Start);
                return at < of.Length / 2 ? (of.Axes.BasisX, on, back) : (-of.Axes.BasisX, back, on);
            }
            ((p, onP, backP), (s, onS, backS)) = (Seen(k.Through, k.AtThrough), Seen(k.Cut, k.AtCut));
        }

        string Words => knot.Words(by.Work);
        XYZ At(double x, double y, double z) => centre + p * x.Ft() + s * y.Ft() + XYZ.BasisZ * z.Ft();
        /// <summary>The element whose bars end here, on the side of S that this one looks to.</summary>
        Element Host(double way) => knot.Cut.Host(knot.AtCut + Math.Sign(s.DotProduct(knot.Cut.Axes.BasisX)) * way * (halfP + 2));

        /// <summary>Where a leg ends that goes this far past the face; a strip may be shorter than that.</summary>
        double Leg(double half, double leg, double reach)
        {
            if (half + leg <= reach + 0.5) return half + leg;
            cramped.Add($"{Words}: the strip is shorter than the {leg:0.#} mm extension, the bar ends at its end face, by {Math.Max(0, reach - half):0} mm");
            return reach;
        }

        public void Join()
        {
            var a = by.Asked;
            if (onS < halfP + 1 || onP < halfS + 1)
            {
                by.Also.Add($"{Words}: one of them has no straight segment from joint to joint, nothing is placed at the joint");
                return;
            }
            var level = (Low: Math.Abs(knot.Through.Bottom - knot.Cut.Bottom) < 1, High: Math.Abs(knot.Through.Top - knot.Cut.Top) < 1);
            if (a.Group("sole") is { } sole)
                if (level.Low) Net(sole); else by.Also.Add($"{Words}: the soles are at different heights, their bars are not tied at the joint");
            var joint = a.Group(knot.Kind switch { Knot.Sort.Corner => "corner", Knot.Sort.Tee => "tee", _ => "cross" });
            if (joint is not null && (through.Low.Count > 0 || through.High.Count > 0))
            {
                if (through.Low.Count > 0 && level.Low) Bend(joint, through.Low[0], cut.Low[0], [1]);
                if (through.High.Count > 0 && level.High) Bend(joint, through.High[0], cut.High[0], [-1]);
                if (!level.Low && through.Low.Count > 0 || !level.High && through.High.Count > 0)
                    by.Also.Add($"{Words}: the {(level.Low ? "top" : level.High ? "bottom" : "top and bottom")} of the strips is at different heights, these longitudinal bars are not tied at the joint");
                if (knot.Kind == Knot.Sort.Cross || joint.Flag("sides"))
                    foreach (var (one, other) in through.Sides.SelectMany(x => cut.Sides.Where(y => Math.Abs(x.Z - y.Z) < 1).Select(y => (x, y)))) Bend(joint, one, other, [1, -1]);
            }
            by.Also.AddRange(cramped);
        }

        /// <summary>Puts a bar where it goes into no other. Of all the ways the first ones are the nearest to where it belongs.</summary>
        void Settle(double way, IEnumerable<Row> ways)
        {
            var (host, near) = (Host(way), ways.First());
            double[] x = near.Axis.Select(knot.Through.X).ToArray(), y = near.Axis.Select(knot.Cut.X).ToArray();
            var beyond = IsBeyond(host, knot.Through.Near(x.Min(), x.Max()).Concat(knot.Cut.Near(y.Min(), y.Max())));
            if (!by.Plan.Settle(host, beyond ? ways.Select(w => w with { Beyond = true }) : ways))
                cramped.Add($"{Words}: it is crowded at the joint, no free place was found for some bars, and they go into others");
        }

        /// <summary>Bars at one level that go on from the long ones of the strip that is cut, and round a corner from those of the other too.</summary>
        /// <param name="ups">To which side of the long bars they may lie.</param>
        void Bend(Args joint, Layer long1, Layer long2, int[] ups)
        {
            var type = by.Work.Get<RebarBarType>(joint, "type");
            var (d, leg, loop) = (Thick(type), joint.Number("leg_mm"), knot.Kind != Knot.Sort.Cross && joint.Text("as") == "loop");
            // Across the strips, the outer ones first: those of the first strip by S, of the other one by P.
            double[] ss = long1.Y.Select(y => y * knot.Through.Axes.BasisY.DotProduct(s)).Order().ToArray(), ps = long2.Y.Select(y => y * knot.Cut.Axes.BasisY.DotProduct(p)).Order().ToArray();
            if (knot.Kind != Knot.Sort.Cross && joint.Text("to") == "edge") (ss, ps) = (Edges(ss), Edges(ps));
            // They lie right on the long bars, or as much farther off as others take the place.
            double Z(double off) => off < 0 ? Math.Min(long1.Z - long1.R, long2.Z - long2.R) + off + d / 2 : Math.Max(long1.Z + long1.R, long2.Z + long2.R) + off + d / 2;
            var levels = ups.SelectMany(up => Enumerable.Range(0, 5).Select(n => up > 0 ? n * d : -(n + 1) * d))
                .Where(off => Z(off) - d / 2 >= Math.Max(through.Bottom, cut.Bottom) && Z(off) + d / 2 <= Math.Min(through.Top, cut.Top)).DefaultIfEmpty(ups[0] > 0 ? 0 : -d).ToList();
            // A leg passes the ties of the other strip, the hooks and the legs beside it, but does not go nearer to a face than the long bars do.
            IEnumerable<double> Off(double at, double[] of, int nested = 0) => Aside(at, of, d, 2 * (through.Leg + d) + nested * d);
            double endS = Leg(halfP, leg, onS), endP = knot.Kind == Knot.Sort.Cross ? 0 : Leg(halfS, leg, onP);
            var name = knot.Kind switch { Knot.Sort.Corner => "corner", Knot.Sort.Tee => "at tees", _ => "at crossings" };
            void Put(IEnumerable<double[]> shifts, Func<double[], (double, double)[]> shape) =>
                Settle(1, shifts.Select(o => new Row(name, type, shape(o).Select(q => At(q.Item1, q.Item2, Z(o[0]))).ToArray()) { To = XYZ.BasisZ }));
            // Bars that turn to the same side lie one inside of another at one level, and those that turn across them at the next one.
            var (level, next) = (levels[0], levels[Math.Min(1, levels.Count - 1)]);
            void Straight(double x, double from) => Put(Nearest([level, 0], levels, Off(x, ps)), o => [(x + o[1], from), (x + o[1], endS)]);
            void Angle(double x, double y, double end, params double[] wish) =>
                Put(Nearest(wish, levels, Off(x, ps, x == ps[0] ? ss.Length : 0), Off(y, ss, y == ss[0] ? ps.Length : 0)), o => [(x + o[1], endS), (x + o[1], y + o[2]), (end, y + o[2])]);
            void Loop(double[] of, int k, double at, Func<double, double, double, (double, double)[]> shape)
            {
                var (one, two) = (of[k], of[^(k + 1)]);
                if (two - one < type.StandardBendDiameter.Mm() + d + 1) throw new Refusal("bad_args",
                    $"{Words}: {two - one:0.#} mm between the longitudinal bars, a U-bar with a {type.StandardBendDiameter.Mm():0.#} mm bend cannot be bent there. Name to: edge or as: angle", joint.Where("as"));
                Put(Nearest([at, 0, 0, k * d], levels, Off(one, of), Off(one, of), Off(0, [0])), o => shape(one + o[1], two - o[2], o[3]));
            }

            if (knot.Kind == Knot.Sort.Cross)
            {
                var back = -Leg(halfP, leg, backS);
                foreach (var x in ps) Straight(x, back);
            }
            else if (loop)
            {
                for (int k = 0; k < ps.Length / 2; k++) Loop(ps, k, level, (one, two, off) => [(one, endS), (one, ss[0] + off), (two, ss[0] + off), (two, endS)]);
                if (ps.Length % 2 == 1) Straight(ps[ps.Length / 2], ss[0]);
                if (knot.Kind == Knot.Sort.Corner) for (int k = 0; k < ss.Length / 2; k++) Loop(ss, k, next, (one, two, off) => [(endP, one), (ps[0] + off, one), (ps[0] + off, two), (endP, two)]);
            }
            else if (knot.Kind == Knot.Sort.Corner)
            {
                // The outer ones go round the corner together, the others each to the outer bar of the other strip.
                foreach (var (x, k) in ps.Select((x, k) => (x, k))) Angle(x, ss[0], endP, level, 0, k * d);
                foreach (var (y, k) in ss.Skip(1).Select((y, k) => (y, k))) Angle(ps[0], y, endP, next, k * d, 0);
            }
            else
                // Those nearer to the middle turn first: the legs of the outer ones pass before them.
                foreach (var (x, k) in ps.GroupBy(x => x >= 0).SelectMany(g => g.OrderBy(Math.Abs).Select((x, k) => (X: x, K: k))).OrderBy(b => Math.Abs(b.X)))
                {
                    // Close to the end of the other strip there is no room for a leg on that side.
                    bool Turns(double to) => Math.Abs(to) - Math.Abs(x) > type.StandardBendDiameter.Mm() / 2 + 1.5 * d;
                    double[] ends = x >= 0 ? [endP, -Leg(halfS, leg, backP)] : [-Leg(halfS, leg, backP), endP];
                    if (ends.Any(Turns)) Angle(x, ss[0], ends.First(Turns), level, 0, k * d); else Straight(x, ss[0]);
                }
        }

        static double[] Edges(double[] all) => all.Length < 3 ? all : [all[0], all[^1]];

        /// <summary>The net of the sole of the strip that is cut goes on over that of the other one.</summary>
        void Net(Args sole)
        {
            var (across, along) = (sole.Group("across")!, sole.Group("along")!);
            var (type, bar) = (by.Work.Get<RebarBarType>(across, "type"), by.Work.Get<RebarBarType>(along, "type"));
            double d1 = Thick(type), d2 = Thick(bar), far = halfP - knot.Through.Cover(-s);
            var (right, left) = (cut.Right - cut.Leg, cut.Left + cut.Leg);
            if (along.Has("leg_mm"))
            {
                var leg = along.Number("leg_mm");
                var (back, end) = (knot.Kind == Knot.Sort.Cross ? -Leg(halfP, leg, backS) : -far, Leg(halfP, leg, onS));
                var places = Spread(right, left, bar, along.Number("step_mm")).Select(y => y * knot.Cut.Axes.BasisY.DotProduct(p)).Order().ToArray();
                XYZ On(double x, double y, double up) => At(x, y, cut.Deep + d1 + 1.5 * d2 + up);
                foreach (var x in places)
                    Settle(1, Least(Enumerable.Range(0, 4).Select(n => n * d2), Aside(x, places, d2, 3 * d2)).Select(o =>
                        new Row("sole at joints", bar, On(x + o[1], back, o[0]), On(x + o[1], end, o[0])) { To = p }));
            }
            if (!across.Has("into_mm")) return;
            var (step, into) = (across.Number("step_mm"), Math.Min(across.Number("into_mm"), halfP + far));
            var its = Enumerable.Range(0, (int)Math.Max(0, (into - d1 / 2 - step / 2) / step + 1)).Select(n => step / 2 + n * step).ToList();
            foreach (var way in knot.Kind == Knot.Sort.Cross ? new[] { 1, -1 } : [1])
                foreach (var y in its)
                    Settle(way, Least(Enumerable.Range(0, 4).Select(n => n * d1), Aside(y, [0], d1, 3 * d1).Where(o => y + o > d1 / 2 && y + o <= halfP + far - d1 / 2)).Select(o =>
                    {
                        XYZ On(double x) => At(x * knot.Cut.Axes.BasisY.DotProduct(p), way * (halfP - y - o[1]), cut.Deep + 1.5 * d1 + o[0]);
                        return new Row("sole at joints across", type, On(right), On(left)) { To = s };
                    }));
        }
    }

    /// <summary>Bars that come out of the strip beside the upright ones of what stands on it.</summary>
    static void Dowels(Work work, Args dowels, Dictionary<Strip, Section> sections, List<Knot> knots, Planned plan, List<string> also)
    {
        var (type, leg, above, stagger) = (work.Get<RebarBarType>(dowels, "type"), dowels.Has("leg_mm") ? dowels.Number("leg_mm") : 0, dowels.Number("above_mm"), dowels.Number("stagger_mm"));
        var (r, tight) = (Thick(type) / 2, 0);
        foreach (var (name, n) in dowels.Texts("for").Select((t, n) => (t, n)))
        {
            var at = $"{dowels.Where("for")}[{n}]";
            var upper = work.Find(name, typeof(Element), e => e is Wall || e.Category?.BuiltInCategory == BuiltInCategory.OST_StructuralColumns, at)
                ?? throw new Refusal("not_found", $"There is no wall or structural column '{name}' in the model", at);
            var rods = Cage.Of(upper).SelectMany(Rod.In).ToList();
            plan.Take(rods);
            var feet = rods.Where(o => o.Axis[^1] - o.Axis[0] is var way && way.Length > 1 && Math.Abs(way.Unit.Z) > 0.999)
                .Select(o => (P: o.Axis[0].Z < o.Axis[^1].Z ? o.Axis[0] : o.Axis[^1], R: o.Radius.Mm())).Select(o => (P: new XYZ(o.P.X, o.P.Y, o.P.Z), o.R)).ToList();
            if (feet.Count == 0) throw new Refusal("bad_args",
                $"'{work.Words(upper)}' has no vertical bars: reinforce it first ({(upper is Wall ? "job.rebar_wall" : "job.rebar_column")})", at);
            var stands = false;
            foreach (var (s, i) in sections)
            {
                // What stands in a knot belongs to the strip that passes; bars that begin over an opening or a floor higher have nothing to do with either.
                var others = knots.Where(k => k.Cut == s).Select(k => k.Around(s)!.Value).ToList();
                var here = feet.Select(f => (X: s.X(f.P), Y: s.Y(f.P), Z: f.P.Z.Mm(), f.R)).Where(f => f.X > 0 && f.X < s.Length && Math.Abs(f.Y) < s.Width / 2 && f.Z > s.Bottom && f.Z < s.Top + above
                    && !others.Any(o => f.X > o.From && f.X < o.To)).ToList();
                if (here.Count == 0) continue;
                stands = true;
                var (mx, my) = ((here.Min(f => f.X) + here.Max(f => f.X)) / 2, (here.Min(f => f.Y) + here.Max(f => f.Y)) / 2);
                var foot = (i.Low.Count > 0 ? i.Low[0].Z + i.Low[0].R : i.Bottom - i.Leg) + r;
                foreach (var (x, y, thick, high) in here.GroupBy(f => (Math.Round(f.Y, 1), f.R)).SelectMany(g => g.OrderBy(f => f.X).Select((f, k) => (f.X, f.Y, f.R, stagger > 0 && k % 2 == 1))))
                {
                    var top = s.Top + above + (high ? stagger : 0);
                    int inX = x > mx + 1 ? -1 : 1, inY = y > my ? -1 : 1;
                    // Beside the bar on the side of the middle, then farther off by as little as it takes. A wall has another bar behind this one, a column a tie.
                    var places = Enumerable.Range(0, 7).Select(k => thick + r + k * r / 2)
                        .SelectMany(off => new[] { (X: inX * off, Y: 0.0), (0, inY * off), (-inX * off, 0) }.Take(upper is Wall ? 3 : 2));
                    // Feet go out across the strip, or in; along it when it is too narrow for them.
                    var feetTo = leg == 0 ? [(X: 0.0, Y: 0.0)] : new[] { (X: 0.0, Y: -inY * leg), (0, inY * leg), (-inX * leg, 0), (inX * leg, 0) }.Where(to =>
                        y + to.Y < i.Left - r && y + to.Y > i.Right + r && x + to.X > r && x + to.X < s.Length - r).ToList();
                    if (feetTo.Count == 0) throw new Refusal("bad_args",
                        $"A {leg:0.#} mm leg does not fit into strip '{s.Words(work)}' either across or along: the width inside is {i.Left - i.Right:0} mm", dowels.Where("leg_mm"));
                    var ways = from up in Enumerable.Range(0, 4) from p in places from to in feetTo let z = foot + 2 * up * r
                        select new Row("starter bars", type, [.. leg == 0 ? Array.Empty<XYZ>() : [s.At(x + p.X + to.X, y + p.Y + to.Y, z)], s.At(x + p.X, y + p.Y, z), s.At(x + p.X, y + p.Y, top)])
                            { To = s.Axes.BasisX, Beyond = true };
                    if (!plan.Settle(s.Host(x), ways)) tight++;
                }
            }
            if (!stands) throw new Refusal("bad_args", $"'{work.Words(upper)}' does not stand on these strips", at);
        }
        if (tight > 0) also.Add($"Starter bars for which no free place was found: {tight}: they go into other bars");
    }
}
