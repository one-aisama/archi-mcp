using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>What slabs and walls have in common: nets of bars that keep off the edges and go round the holes, and U-bars along the edges.</summary>
abstract class RebarPlateJob : RebarJob
{
    protected static Field Net(string name, string title) => new(name, Kind.Group, title + ". null: none") { Optional = true, None = true, Item = [Bar(), Field.Mm("step_mm", "Spacing", 10)] };

    protected static readonly Field[] Pieces =
    [
        Field.Mm("longest_mm", "How long a bar may be: what is longer is lap spliced. If not named, the bars are whole", 500, 100_000) with { Optional = true },
        Field.Mm("lap_mm", "Lap length", 1) with { Optional = true },
            Field.Mm("apart_mm", "How far the splices of neighboring bars are staggered. If not named, all in one place") with { Optional = true, Otherwise = 0 },
        Field.Mm("shortest_mm", "Do not place bars shorter than this") with { Optional = true, Otherwise = 100 },
    ];

    protected static readonly Field Hoops = new("edges", Kind.Group, "U-bars at the edges: they wrap both meshes. null: none")
    {
        Optional = true, None = true,
        Item = [Bar(), Field.Mm("step_mm", "Spacing", 10), Field.Mm("leg_mm", "Length of the legs from the edge", 1),
            new("at", Kind.Choice, "outline: along the outer outline, holes: at openings, all: everywhere") { Options = ["outline", "holes", "all"], Optional = true, Otherwise = "all" }],
    };

    protected sealed record Lay(double Side, double End, double Shortest, double Longest, double Lap, double Apart);

    protected static Lay How(Args a, Board board)
    {
        if (a.Has("longest_mm") != a.Has("lap_mm")) throw new Refusal("bad_args", "longest_mm and lap_mm are named together: a splice cannot be made without a lap",
            a.Where(a.Has("lap_mm") ? "longest_mm" : "lap_mm"));
        if (a.Has("longest_mm") && a.Number("longest_mm") < 2 * a.Number("lap_mm") + a.Number("apart_mm")) throw new Refusal("bad_args", "A bar is shorter than its two laps", a.Where("longest_mm"));
        return new(board.Edge, board.Edge, a.Number("shortest_mm"), a.Has("longest_mm") ? a.Number("longest_mm") : double.MaxValue, a.Has("lap_mm") ? a.Number("lap_mm") : 0, a.Number("apart_mm"));
    }

    /// <summary>Runs of bars made rows of the model.</summary>
    /// <param name="across">The bars go along V.</param>
    protected static IEnumerable<Row> Made(string name, Board board, RebarBarType type, IEnumerable<Plate.Run> runs, bool across, double depth, Lay how)
    {
        var plate = across ? board.Plate.Turned() : board.Plate;
        foreach (var run in runs.SelectMany(r => plate.Cut(r, how.Longest, how.Lap, how.Apart, Thick(type), how.Side + Thick(type) / 2)))
        {
            XYZ At(double along) => across ? board.At(run.V, along, depth) : board.At(along, run.V, depth);
            yield return new(name, type, At(run.A), At(run.B)) { To = across ? board.Way(1, 0) : board.Way(0, 1), Count = run.Count, Step = run.Step };
        }
    }

    protected static List<Plate.Run> Fill(Board board, RebarBarType type, double step, bool across, Lay how) =>
        (across ? board.Plate.Turned() : board.Plate).Fill(step, how.Side + Thick(type) / 2, Thick(type) / 2, how.End, how.Shortest);

    /// <summary>Bars bent round an edge, from one net to the other, inside of both.</summary>
    /// <param name="beside">How thick the bars are that end at the edges: U-bars stand beside them.</param>
    /// <param name="around">Not the edges of the board but those of this one: a hole, when its plate has two loops.</param>
    protected static IEnumerable<Row> Bent(Board board, Args hoops, RebarBarType type, double near, double far, double beside, string called, List<string> also, Plate? around = null)
    {
        var cramped = 0;
        // Along which lines U-bars stand already, by the way their edge goes.
        var stand = new Dictionary<double, List<double>>();
        var (r, leg, step) = (Thick(type) / 2, hoops.Number("leg_mm"), hoops.Number("step_mm"));
        // Round a corner those of both edges cross one another, so they lie in two layers.
        var room = board.Thick - far - near - 4 * r;
        if (room < type.StandardBendDiameter.Mm() + 4 * r) throw new Refusal("bad_args",
            $"A U-bar does not fit between the meshes: there is {room:0.#} mm for it, and with the bends {type.StandardBendDiameter.Mm() + 4 * r:0.#} mm is needed", hoops.Where("type"));
        var which = around is null ? hoops.Text("at") : "holes";
        var loops = (around ?? board.Plate).Loops;
        var outline = (around ?? board.Plate).Outline;
        foreach (var loop in loops.Where(l => which == "all" || which == "outline" == ReferenceEquals(l, outline)))
        {
            // To which side of an edge the concrete lies: to the left of the way round the outline counted against the clock, to the right round a hole.
            var turn = Math.Sign(loop.Select((p, i) => p.U * loop[(i + 1) % loop.Length].V - loop[(i + 1) % loop.Length].U * p.V).Sum()) * (ReferenceEquals(loop, outline) ? 1 : -1);
            for (int i = 0; i < loop.Length; i++)
            {
                var (p, q) = (loop[i], loop[(i + 1) % loop.Length]);
                if (board.Stands && ReferenceEquals(loop, outline) && Math.Abs(p.V - q.V) < 0.1 && Math.Abs(p.V - board.Plate.Low) < 0.1) continue;
                var length = Math.Sqrt(Math.Pow(q.U - p.U, 2) + Math.Pow(q.V - p.V, 2));
                var (du, dv) = ((q.U - p.U) / length, (q.V - p.V) / length);
                var (nu, nv) = (-dv * turn, du * turn);
                // Past a corner legs of both edges cross where they are straight already, not in their bends.
                var (off, layer) = (board.Edge + Math.Max(beside, type.StandardBendDiameter.Mm() / 2 + r) + r, Math.Abs(du) < Math.Abs(dv) ? 2 * r : 0);
                var (top, bottom) = (near + r + layer, board.Thick - far - r - layer);
                if (length - 2 * off < 0) continue;
                (double U, double V) Point(double along, double into) => (p.U + du * (off + along) + nu * into, p.V + dv * (off + along) + nv * into);
                // Where the slab is narrow, a leg would come out of its other side or into another hole.
                var places = Places.Along(length - 2 * off, [(step, null)], 4 * r)!;
                // Legs from two sides of a narrow part lie in one layer: where they would meet, these go between those.
                var key = Math.Round(Math.Atan2(Math.Abs(du) < 1e-6 ? Math.Abs(dv) : dv * Math.Sign(du), Math.Abs(du)), 3);
                double Line(double along) => Point(along, 0) is var p0 ? p0.U * Math.Cos(key) + p0.V * Math.Sin(key) : 0;
                if (!stand.TryGetValue(key, out var others)) stand[key] = others = [];
                double Nearest(IEnumerable<double> some) => others.Count == 0 ? double.MaxValue : some.Min(x => others.Min(o => Math.Abs(o - Line(x))));
                List<double> From(double shift) => Enumerable.Range(0, (int)Math.Floor((length - 2 * off - shift) / step + 1e-6) + 1).Select(k => shift + k * step).ToList();
                if (Nearest(places) < 3 * r) places = Enumerable.Range(0, 20).Select(k => step * k / 20).Where(x => x <= length - 2 * off).Select(From).MaxBy(Nearest)!;
                var fits = places.Where(x => Inside(board.Plate, Point(x, leg), board.Edge)).ToList();
                cramped += places.Count - fits.Count;
                others.AddRange(fits.Select(Line));
                foreach (var (from, pace, count) in Places.Rows(fits))
                {
                    XYZ At(double into, double depth) => Point(from, into) is var at ? board.At(at.U, at.V, depth) : XYZ.Zero;
                    yield return new("U-bars", type, At(leg, top), At(board.Edge + r, top), At(board.Edge + r, bottom), At(leg, bottom)) { To = board.Way(du, dv), Count = count, Step = pace };
                }
            }
        }
        if (cramped > 0) also.Add($"{called}: U-bars not placed: {cramped}: there, legs of this length go out of the concrete or into an opening");
    }

    protected static bool Inside(Plate plate, (double U, double V) p, double edge) => plate.At(p.V, 0, 0, edge).Any(f => p.U >= f.A && p.U <= f.B);
}

sealed class RebarSlabJob : RebarPlateJob
{
    public override string Name => "job.rebar_slab";
    public override string Title => "Slab reinforcement: bottom and top meshes in two directions going around holes, additional bars in zones, U-bars at the edges";
    public override string Synonyms => "reinforce a slab, floor slab reinforcement, mesh in slab, top and bottom slab bars, background reinforcement, "
        + "slab strengthening at columns, additional slab reinforcement, slab rebar";

    static Field Face(string name, string title) => new(name, Kind.Group, title + ". null: none") { Optional = true, None = true,
        Item = [Net("along", "Along the along direction, nearer the face"), Net("across", "Across, inner")] };

    public override Field[] Fields =>
    [
        Hosts("Slabs and structural floors"), Covers.Field, Field.Way("along", "Which way the bars of the first layer go. If not named, along the X axis") with { Optional = true },
        Face("bottom", "Bottom mesh"), Face("top", "Top mesh"),
        new("extra", Kind.List, "Additional in zones: over supports, in the span. Its bars go between the main ones")
        {
            Optional = true,
            Item = [new("face", Kind.Choice, "At which face: top, bottom") { Options = ["top", "bottom"] }, new("contour_mm", Kind.Contour, "Zone: corners [x, y]"), Net("along", "Along the along direction"),
                Net("across", "Across")],
        },
        Hoops, .. Pieces, OverHand,
    ];

    protected override IEnumerable<Row> Rows(Work work, Args a, Element host, string at, List<string> also)
    {
        if (host is not Floor) throw new Refusal("bad_args", $"'{work.Words(host)}' is not a slab or a floor", at);
        var p = a.Has("along") ? a.Numbers("along") : null;
        var board = Board.Of(host, p is null ? null : new XYZ(p[0], p[1], p[2]), Covers.Of(a, host, at), at);
        var how = How(a, board);
        var deep = new Dictionary<string, double>();
        foreach (var (face, words) in new[] { ("bottom", "bottom"), ("top", "top") })
        {
            var net = a.Group(face);
            var extras = a.List("extra").Where(e => e.Text("face") == face).ToList();
            var level = face == "top" ? board.Near : board.Far;
            foreach (var (name, across, way) in new[] { ("along", false, "along"), ("across", true, "across") })
            {
                var main = net?.Group(name);
                var type = main is null ? null : work.Get<RebarBarType>(main, "type");
                // Extra bars lie in the layer of the main ones, whichever of them are thicker.
                var layer = extras.Select(e => e.Group(name)).OfType<Args>().Select(e => work.Get<RebarBarType>(e, "type")).Append(type).OfType<RebarBarType>().Select(Thick).DefaultIfEmpty(0).Max();
                double Depth(RebarBarType bar) => level + Thick(bar) / 2 is var d && face == "top" ? d : board.Thick - (level + Thick(bar) / 2);
                if (type is not null) foreach (var row in Made($"{words} {way}", board, type, Fill(board, type, main!.Number("step_mm"), across, how), across, Depth(type), how)) yield return row;
                foreach (var extra in extras)
                {
                    if (extra.Group(name) is not { } more) continue;
                    var bar = work.Get<RebarBarType>(more, "type");
                    var region = new Plate([Plan.Outline(extra).Select(board.On).ToArray()]);
                    var (plate, only) = across ? (board.Plate.Turned(), region.Turned()) : (board.Plate, region);
                    var (step, half) = (more.Number("step_mm"), Thick(bar) / 2);
                    var low = Math.Max(only.Low, plate.Low + how.Side + half);
                    var high = Math.Min(only.High, plate.High - how.Side - half);
                    if (high < low) throw new Refusal("bad_args", "This zone does not fall on the slab", extra.Where("contour_mm"));
                    var first = main is null ? low : Places.Between(low, step, plate.Low + how.Side + Thick(type!) / 2, main.Number("step_mm"), (int)((high - low) / step) + 1);
                    if (first >= low + step - 1e-6) first = low;
                    var runs = plate.Lay(first, step, (int)Math.Floor((high - first) / step + 1e-6) + 1, how.Side + half, half, how.End, how.Shortest, only);
                    if (runs.Count == 0) also.Add($"{work.NameOf(host)}: bars do not fit in the additional reinforcement zone ({words} {way})");
                    foreach (var row in Made($"{words} {way} extra", board, bar, runs, across, Depth(bar), how)) yield return row;
                }
                level += layer;
            }
            deep[face] = level;
        }
        var beside = new[] { "bottom", "top" }.Select(a.Group).OfType<Args>().SelectMany(n => new[] { n.Group("along"), n.Group("across") }).OfType<Args>().Select(n =>
            Thick(work.Get<RebarBarType>(n, "type"))).DefaultIfEmpty(0).Max();
        if (deep["top"] == board.Near && deep["bottom"] == board.Far) throw new Refusal("bad_args", "Not a single mesh is named: bottom, top, extra", a.At);
        if (a.Group("edges") is { } hoops) foreach (var row in Bent(board, hoops, work.Get<RebarBarType>(hoops, "type"), deep["top"], deep["bottom"], beside, work.NameOf(host),
            also)) yield return row;
    }
}

sealed class RebarWallJob : RebarPlateJob
{
    public override string Name => "job.rebar_wall";
    public override string Title => "Wall reinforcement: meshes at both sides going around openings, crossties, starter bars, U-bars at ends and openings";
    public override string Synonyms => "reinforce a wall, wall rebar, shear wall reinforcement, mesh in wall, wall reinforcement";
    public override Field[] Fields =>
    [
        Hosts("Structural walls"), Covers.Field, Net("vertical", "Vertical bars at both sides") with { Optional = false, None = false },
            Net("horizontal", "Horizontal ones at both sides") with { Optional = false, None = false },
        new("outer", Kind.Choice, "Which are nearer the faces: horizontal, vertical") { Options = ["horizontal", "vertical"] },
        new("pins", Kind.Group, "Crossties between the meshes at bar intersections. null: none")
        {
            Optional = true, None = true,
            Item = [Bar(), TieHook, new("every_vertical", Kind.Number, "At every which vertical bar") { Whole = true, Min = 1, Max = 50 },
                new("every_horizontal", Kind.Number, "At every which horizontal one") { Whole = true, Min = 1, Max = 50 }],
        },
        new("out", Kind.Group, "Starter bars of the verticals above the top of the wall. null: none") { Optional = true, None = true,
            Item = [Field.Mm("above_mm", "Above the top of the wall, its own, even when a slab has cut it", 1), Field.Mm("stagger_mm", "Every second one higher still by") with { Optional = true, Otherwise = 0 }] },
        Field.Mm("start_mm", "From the wall bottom to the start of the vertical bars; less than zero: they start below. If not named, by the cover of the bottom face, and on other concrete from the very bottom",
            -10_000) with { Optional = true },
        Hoops, .. Pieces, OverHand,
    ];

    protected override IEnumerable<Row> Rows(Work work, Args a, Element host, string at, List<string> also)
    {
        if (host is not Wall) throw new Refusal("bad_args", $"'{work.Words(host)}' is not a wall", at);
        var board = Board.Of(host, null, Covers.Of(a, host, at), at);
        var how = How(a, board);
        var (vertical, horizontal) = (a.Group("vertical")!, a.Group("horizontal")!);
        var (v, h) = (work.Get<RebarBarType>(vertical, "type"), work.Get<RebarBarType>(horizontal, "type"));
        var outside = a.Text("outer") == "horizontal";
        var (offV, offH) = outside ? (Thick(h) + Thick(v) / 2, Thick(h) / 2) : (Thick(v) / 2, Thick(v) + Thick(h) / 2);
        var low = board.Plate.Low;
        var start = a.Has("start_mm") ? a.Number("start_mm") : board.Stands ? 0 : board.Edge;
        var above = a.Group("out");
        var stagger = above?.Number("stagger_mm") ?? 0;
        var uprights = Fill(board, v, vertical.Number("step_mm"), true, how);
        var beyond = above is not null || start < 0;
        // Bars that reach the lower and the upper edge of the wall begin and end as the request says. Where a slab has cut the upper one off, it is still the edge.
        var whole = above is null ? board.Plate : board.Uncut;
        var (peak, tall) = (whole.High, whole.Turned());
        bool Goes(double at, double to) => tall.At(at, how.Side + Thick(v) / 2, Thick(v) / 2, how.End).Any(f => f.A < to && f.B > to - 1 && Math.Abs(f.B - peak + how.End) < 1);
        IEnumerable<(Plate.Run Run, bool Out)> Parted(Plate.Run r) => above is null ? [(r, false)] : Enumerable.Range(0, r.Count).Select(i => r.V + i * r.Step)
            .GroupBy(at => Goes(at, r.B)).SelectMany(g => Places.Rows(g).Select(p => (r with { V = p.From, Step = p.Step, Count = p.Count }, g.Key)));
        Plate.Run Reach((Plate.Run Run, bool Out) r, double more) => r.Run with { A = Math.Abs(r.Run.A - low - board.Edge) < 1 ? low + start : r.Run.A,
            B = r.Out ? peak + above!.Number("above_mm") + more : r.Run.B };
        var parts = uprights.SelectMany(Parted).ToList();
        var runs = stagger == 0 ? parts.Select(r => Reach(r, 0)).ToList()
            : parts.SelectMany(p => new[] { p.Run with { Count = (p.Run.Count + 1) / 2, Step = p.Run.Count > 2 ? 2 * p.Run.Step : p.Run.Step },
                p.Run with { V = p.Run.V + p.Run.Step, Count = p.Run.Count / 2, Step = p.Run.Count > 3 ? 2 * p.Run.Step : p.Run.Step } }.Where(x => x.Count > 0)
                .Select((x, n) => Reach((x, p.Out), n * stagger))).ToList();
        if (above is not null) Under(work, host, parts.Where(p => p.Out).SelectMany(p => new[] { p.Run.V, p.Run.V + (p.Run.Count - 1) * p.Run.Step }).Select(at =>
            board.At(at, peak, board.Thick / 2)).ToList(), above.Number("above_mm"), also);
        foreach (var (side, words) in new[] { (0, "outside"), (1, "inside") })
        {
            double Depth(double off) => side == 0 ? board.Near + off : board.Thick - board.Far - off;
            foreach (var row in Made($"vertical {words}", board, v, runs, true, Depth(offV), how)) yield return row with { Beyond = beyond };
            foreach (var row in Made($"horizontal {words}", board, h, Fill(board, h, horizontal.Number("step_mm"), false, how), false, Depth(offH), how)) yield return row;
        }

        if (a.Group("pins") is { } pins)
        {
            var (pin, hook) = (work.Get<RebarBarType>(pins, "type"), work.Get<RebarHookType>(pins, "hook"));
            var half = Thick(pin) / 2;
            // A pin hooks round the bars of the inner layer and goes close beside those of the outer one, whose depth its hooks need.
            var (inner, outer) = outside ? (v, h) : (h, v);
            var (round, close) = (Beside(pin, inner, Thick(outer), pins), Thick(outer) / 2 + half);
            var (du, dv) = outside ? (round, close) : (close, round);
            List<(double At, double A, double B)> Each(List<Plate.Run> all) => all.SelectMany(r => Enumerable.Range(0, r.Count).Select(i => (r.V + i * r.Step, r.A, r.B))).ToList();
            HashSet<double> Chosen(List<(double At, double A, double B)> bars, string every) => bars.Select(b => b.At).Distinct().Order().Where((_, i) => i % pins.Whole(every, 1) == 0).ToHashSet();
            var (standing, lying) = (Each(uprights), Each(Fill(board, h, horizontal.Number("step_mm"), false, how)));
            var (columns, levels) = (Chosen(standing, "every_vertical"), Chosen(lying, "every_horizontal"));
            // Near the edges U-bars hold both nets together, where there are any.
            var reach = Math.Max(Thick(inner) / 2 + pin.StirrupTieBendDiameter.Mm() + 2 * half, a.Group("edges")?.Number("leg_mm") ?? 0);
            foreach (var level in levels)
            {
                // Only where both bars go on past the pin.
                var here = standing.Where(b => columns.Contains(b.At) && b.A < level - reach && b.B > level + reach
                    && lying.Any(l => l.At == level && l.A < b.At - reach && l.B > b.At + reach)).Select(b => b.At);
                foreach (var (from, pace, count) in Places.Rows(here))
                {
                    XYZ At(double depth) => board.At(from + du, level + dv, depth);
                    var to = outside ? board.Way(-1, 0) : board.Way(0, -1);
                    yield return new("crossties", pin, At(board.Near + half), At(board.Thick - board.Far - half)) { Tie = true, Start = (hook, to), End = (hook, to), To = board.Way(1, 0),
                        Count = count, Step = pace };
                }
            }
        }
        if (a.Group("edges") is { } hoops) foreach (var row in Bent(board, hoops, work.Get<RebarBarType>(hoops, "type"), board.Near + Thick(h) + Thick(v), board.Far + Thick(h) + Thick(v),
            Math.Max(Thick(h), Thick(v)), work.NameOf(host), also)) yield return row;
    }
}

/// <summary>Bars along the sides of holes, longer than the sides, in both nets.</summary>
sealed class RebarOpeningJob : RebarPlateJob
{
    /// <summary>A rectangular hole, on a board that is turned along its sides.</summary>
    sealed record Gap(Board Board, double Left, double Low, double Right, double High)
    {
        /// <summary>A hole has no number of its own: it is known by the place of its corner.</summary>
        public string Called { get { var p = Board.At(Left, Low, 0); return $"{p.X.Mm():0} {p.Y.Mm():0} {p.Z.Mm():0}"; } }
        public bool Holds((double U, double V) p) => p.U > Left && p.U < Right && p.V > Low && p.V < High;
        public (double U, double V) Middle => ((Left + Right) / 2, (Low + High) / 2);
    }

    public override string Name => "job.rebar_opening";
    public override string Title => "Trimming of openings of a slab or wall: bars along the sides extending past the edges, diagonal ones at the corners, U-bars";
    public override string Synonyms => "trim bars, rebar around an opening, opening trimming, strengthen opening, diagonal bars at opening corners";
    protected override string Own => "/openings/";

    public override Field[] Fields =>
    [
        Hosts("Slabs and walls with openings"), Covers.Field, new("at", Kind.List, "Only these openings: any point inside each. If not named, all rectangular ones") { Optional = true,
            Item = [Field.Numbers("point_mm", 3, "Point [x, y, z], mm")] },
        new("bars", Kind.Group, "Bars along each side, at both faces")
        {
            Item = [Bar(), new("count", Kind.Number, "How many at one side and one face") { Whole = true, Min = 1, Max = 20 },
                Field.Mm("gap_mm", "Clear distance between them", 1) with { Optional = true }, Field.Mm("over_mm", "How far they extend past the edge of the opening")],
        },
        new("slanted", Kind.Group, "Diagonal bars at 45° at the corners, at both faces. null: none") { Optional = true, None = true, Item = [Bar(), Field.Mm("length_mm", "Length", 1)] },
        Hoops with { Title = "U-bars along the sides of the opening, the other bars lie inside them. If the slab or wall reinforcement has already placed them, do not name",
            Item = Hoops.Item.Where(f => f.Name != "at").ToArray() }, OverHand,
    ];

    /// <summary>
    /// Asked about some of the holes, it leaves alone what stands round the others: long bars of one go round the middle of its neighbour too, so the rows go by their number
    /// first. A hole may have moved since then and go by another corner: rows of no hole that stand round the middle of one without rows are those of it.
    /// </summary>
    protected override IEnumerable<Rebar> Meant(Work work, Args a, Element host, string at, List<Rebar> old)
    {
        if (!a.Names("at")) return old;
        static double[] Corner(string called) => called.Split(' ').Select(double.Parse).ToArray();
        static bool Same(string one, string other) => Corner(one).Zip(Corner(other)).All(p => Math.Abs(p.First - p.Second) <= 2);
        var (all, asked) = (Gaps(host, Covers.Of(a, host, at), at), Chosen(work, a, host, at));
        var groups = old.GroupBy(r => work.IdOf(r)!.Split(Own)[1].Split('/')[0]).ToList();
        var bare = asked.Where(gap => !groups.Any(g => Same(g.Key, gap.Called))).ToList();
        return groups.Where(g => asked.Any(gap => Same(g.Key, gap.Called)) || !all.Any(gap => Same(g.Key, gap.Called)) && bare.Any(gap =>
        {
            var points = g.SelectMany(Rod.In).SelectMany(r => r.Axis).Select(p => gap.Board.On(new(p.X, p.Y, p.Z))).ToList();
            return new Gap(gap.Board, points.Min(p => p.U), points.Min(p => p.V), points.Max(p => p.U), points.Max(p => p.V)).Holds(gap.Middle);
        })).SelectMany(g => g).ToList();
    }

    static List<Gap> Chosen(Work work, Args a, Element host, string at)
    {
        var gaps = Gaps(host, Covers.Of(a, host, at), at);
        if (a.Names("at"))
            gaps = a.List("at").Select(point => gaps.Where(g => g.Holds(g.Board.On(point.Point3("point_mm")))).ToList() is [var one] ? one
                : throw new Refusal("not_found", $"'{work.Words(host)}' has no rectangular opening at this point", point.Where("point_mm"))).Distinct().ToList();
        return gaps.Count > 0 ? gaps : throw new Refusal("not_found", $"'{work.Words(host)}' has not a single rectangular opening", at);
    }

    /// <summary>Rectangular holes. A door cuts into the outline of its wall, so there they are looked for by what makes them.</summary>
    static List<Gap> Gaps(Element host, Covers covers, string at)
    {
        var board = Board.Of(host, null, covers, at);
        if (host is Wall wall && Holes.In(wall) is { } found)
        {
            // Both measure along the wall, but not from the same end and not in the same direction.
            var (zero, one) = (found.Shape.Along(board.At(0, 0, 0)), found.Shape.Along(board.At(1000, 0, 0)));
            var (way, low) = (Math.Sign(one.Left - zero.Left), board.At(0, 0, 0).Z.Mm());
            return wall.FindInserts(true, false, true, true).Select(wall.Document.GetElement).Select(found.Of).OfType<Hole>()
                .Select(h => (A: (h.Left - zero.Left) * way, B: (h.Right - zero.Left) * way, h)).Select(x =>
                    new Gap(board, Math.Min(x.A, x.B), x.h.Bottom - low, Math.Max(x.A, x.B), x.h.Top - low)).ToList();
        }
        var outline = board.Plate.Outline;
        return board.Plate.Loops.Where(l => l.Length == 4 && !ReferenceEquals(l, outline)).Select(l =>
        {
            var turned = Board.Of(host, board.Way(l[1].U - l[0].U, l[1].V - l[0].V), covers, at);
            var corners = l.Select(p => turned.On(board.At(p.U, p.V, 0))).ToList();
            var gap = new Gap(turned, corners.Min(p => p.U), corners.Min(p => p.V), corners.Max(p => p.U), corners.Max(p => p.V));
            return corners.All(p => Math.Min(p.U - gap.Left, gap.Right - p.U) < 0.1 && Math.Min(p.V - gap.Low, gap.High - p.V) < 0.1) ? gap : null;
        }).OfType<Gap>().ToList();
    }

    protected override IEnumerable<Row> Rows(Work work, Args a, Element host, string at, List<string> also)
    {
        if (host is not (Floor or Wall)) throw new Refusal("bad_args", $"'{work.Words(host)}' is not a slab or a wall", at);
        var bars = a.Group("bars")!;
        var (type, count, over) = (work.Get<RebarBarType>(bars, "type"), bars.Whole("count", 0), bars.Number("over_mm"));
        if (count > 1 && !bars.Has("gap_mm")) throw new Refusal("bad_args", "There are several bars, and the clear distance between them is not named", bars.Where("gap_mm"));
        var (d, pace) = (Thick(type), count > 1 ? Thick(type) + bars.Number("gap_mm") : 0);
        var there = new Cage(host).Rows.Where(r => work.IdOf(r.Of)?.Contains(Own) != true).SelectMany(r => r.Rods).ToList();
        foreach (var g in Chosen(work, a, host, at))
        {
            var (board, name) = (g.Board, $"{work.NameOf(host)}, opening {g.Called}");
            // They lie inside of the nets and U-bars that are there already.
            var (near, far) = Taken(there, g, over);
            var sides = new (bool Across, int Way, double Line)[] { (false, -1, g.Low), (false, 1, g.High), (true, -1, g.Left), (true, 1, g.Right) }
                .Select(s => (s.Across, s.Way, s.Line, Hoops: Behind(there, g, s.Across, s.Way, s.Line))).ToList();
            if (a.Group("edges") is { } hoops)
            {
                if (sides.Any(s => s.Hoops.Edge > board.Edge)) throw new Refusal("bad_args",
                    $"{name}: U-bars along its sides are already in place. Remove edges here or place them there along the outline only: edges.at: outline", hoops.At);
                var bend = work.Get<RebarBarType>(hoops, "type");
                var ring = new Plate([[(g.Left - 1e6, g.Low - 1e6), (g.Right + 1e6, g.Low - 1e6), (g.Right + 1e6, g.High + 1e6), (g.Left - 1e6, g.High + 1e6)],
                    [(g.Left, g.Low), (g.Right, g.Low), (g.Right, g.High), (g.Left, g.High)]]);
                foreach (var row in Bent(board, hoops, bend, near, far, 0, name, also, ring)) yield return row with { Name = $"{g.Called}/{row.Name}" };
                // Their legs lie in two layers, and the other bars inside of them.
                var (b0, n0, f0) = (Thick(bend), near, far);
                sides = sides.Select(s => s with { Hoops = new(board.Edge + b0, bend.StandardBendDiameter.Mm() / 2, n0 + (s.Across ? 2 : 1) * b0, f0 + (s.Across ? 2 : 1) * b0) }).ToList();
                (near, far) = (near + 2 * b0, far + 2 * b0);
            }
            var needed = 2 * (2 * d + (a.Group("slanted") is { } more ? Thick(work.Get<RebarBarType>(more, "type")) : 0));
            if (board.Thick - near - far < needed) throw new Refusal("bad_args",
                $"{name}: {board.Thick - near - far:0.#} mm remain between the meshes, and the bars around the opening at both faces need {needed:0.#} mm", bars.Where("type"));
            foreach (var (side, words) in new[] { (0, host is Wall ? "outside" : "top"), (1, host is Wall ? "inside" : "bottom") })
            {
                double Depth(double off) => side == 0 ? near + off : board.Thick - far - off;
                foreach (var (across, way, line, inside) in sides)
                {
                    var under = across ? 1.5 * d : d / 2;
                    var plate = across ? board.Plate.Turned() : board.Plate;
                    // Below a door there is no concrete to put bars into.
                    if (!Inside(plate, (across ? g.Middle.V : g.Middle.U, line + way), 0)) continue;
                    var first = line + way * inside.Axis((side == 0 ? near - inside.Near : far - inside.Far) + under, d / 2) - (way < 0 ? (count - 1) * pace : 0);
                    var (from, to) = across ? (g.Low - over, g.High + over) : (g.Left - over, g.Right + over);
                    // Where the slab or the wall ends sooner, the bars end with it.
                    var only = new Plate([[(from, plate.Low - 1), (to, plate.Low - 1), (to, plate.High + 1), (from, plate.High + 1)]]);
                    var runs = plate.Lay(first, Math.Max(pace, 1), count, board.Edge + d / 2, d / 2, board.Edge, Math.Min(100, to - from), only);
                    if (runs.Sum(r => r.Count) < count) also.Add($"{name}: not all bars fit along one of the sides, an edge or another opening is nearby");
                    foreach (var row in Made($"{g.Called}/along sides {words}", board, type, runs, across, Depth(under), new(0, 0, 0, double.MaxValue, 0, 0))) yield return row;
                }
                if (a.Group("slanted") is not { } slanted) continue;
                var (bar, length) = (work.Get<RebarBarType>(slanted, "type"), slanted.Number("length_mm"));
                var (b, half) = (Thick(bar), length / 2 / Math.Sqrt(2));
                foreach (var (u, v, su, sv) in new[] { (g.Left, g.Low, -1, -1), (g.Right, g.Low, 1, -1), (g.Right, g.High, 1, 1), (g.Left, g.High, -1, 1) })
                {
                    // The corner of the hole has its cover over the bar.
                    var keep = (board.Edge + b / 2) / Math.Sqrt(2);
                    var (mu, mv) = (u + su * keep, v + sv * keep);
                    XYZ At(double way) => board.At(mu + way * half * su, mv - way * half * sv, Depth(2 * d + b / 2));
                    if (new[] { (mu + half * su, mv - half * sv), (mu - half * su, mv + half * sv) }.All(e => Inside(board.Plate, e, board.Edge))) yield return new($"{g.Called}/diagonal {words}",
                        bar, At(-1), At(1));
                    else also.Add($"{name}: a diagonal bar at one of the corners does not fit, an edge is nearby");
                }
            }
        }
    }

    /// <summary>U-bars along one side of a hole: how far from it their backs reach, how round they are inside, how deep their legs reach under each face.</summary>
    readonly record struct Hoop(double Edge, double Bend, double Near, double Far)
    {
        /// <summary>How far from the side the axis of a bar is that lies inside of them so deep under a leg. In the bend it touches them.</summary>
        public double Axis(double deep, double radius) => Edge + (deep >= Bend || radius >= Bend ? radius
            : Bend - Math.Sqrt(Math.Max(0, (Bend - radius) * (Bend - radius) - (Bend - deep) * (Bend - deep))));
    }

    /// <summary>The U-bars that stand along this side of the hole already: between the two faces they go along its edge.</summary>
    /// <param name="across">The side goes along V.</param>
    /// <param name="way">On which side of the line the concrete is.</param>
    static Hoop Behind(List<Rod> rods, Gap g, bool across, int way, double line)
    {
        var board = g.Board;
        var found = new Hoop(board.Edge, 0, 0, 0);
        foreach (var rod in rods)
            for (int i = 1; i < rod.Axis.Length; i++)
            {
                XYZ a = new(rod.Axis[i - 1].X, rod.Axis[i - 1].Y, rod.Axis[i - 1].Z), b = new(rod.Axis[i].X, rod.Axis[i].Y, rod.Axis[i].Z);
                if (Math.Abs(board.Depth(a) - board.Depth(b)) < 10) continue;
                var p = board.On(a);
                var (away, along) = across ? ((p.U - line) * way, p.V) : ((p.V - line) * way, p.U);
                var (from, to) = across ? (g.Low, g.High) : (g.Left, g.Right);
                var half = rod.Radius.Mm();
                if (away <= 0 || away - half > board.Edge + 1 || along < from || along > to || away + half <= found.Edge) continue;
                var depths = rod.Axis.Select(q => board.Depth(new(q.X, q.Y, q.Z))).ToList();
                found = new(away + half, rod.Curves.OfType<Arc>().Select(c => c.Radius.Mm() - half).DefaultIfEmpty(0).Max(), depths.Min() + half, board.Thick - depths.Max() + half);
            }
        return found;
    }

    /// <summary>How deep under each face the bars go that lie flat round this hole.</summary>
    static (double Near, double Far) Taken(List<Rod> rods, Gap g, double over)
    {
        var (board, near, far) = (g.Board, g.Board.Near, g.Board.Far);
        foreach (var rod in rods)
            for (int i = 1; i < rod.Axis.Length; i++)
            {
                XYZ a = new(rod.Axis[i - 1].X, rod.Axis[i - 1].Y, rod.Axis[i - 1].Z), b = new(rod.Axis[i].X, rod.Axis[i].Y, rod.Axis[i].Z);
                var (depth, p, q) = (board.Depth(a), board.On(a), board.On(b));
                if (Math.Abs(depth - board.Depth(b)) > 0.5 || Math.Max(p.U, q.U) < g.Left - over || Math.Min(p.U, q.U) > g.Right + over || Math.Max(p.V, q.V) < g.Low - over
                    || Math.Min(p.V, q.V) > g.High + over) continue;
                if (depth < board.Thick / 2) near = Math.Max(near, depth + rod.Radius.Mm()); else far = Math.Max(far, board.Thick - depth + rod.Radius.Mm());
            }
        return (near, far);
    }
}

/// <summary>A net at the bottom of a pad, one at its top, and dowels for the column on it.</summary>
sealed class RebarFootingJob : RebarJob
{
    public override string Name => "job.rebar_footing";
    public override string Title => "Reinforcement of an isolated rectangular footing: bottom and top meshes, starter bars for a column";
    public override string Synonyms => "reinforce a footing, footing rebar, foundation reinforcement, footing mesh, starter bars for column, dowels, "
        + "starter bars";

    static Field Net(string name, string title, bool needed) => new(name, Kind.Group, title)
    {
        Optional = !needed, None = !needed,
        Item = [Bar("Bars along the long side: they are nearer the face", "along"), Field.Mm("along_step_mm", "Their spacing", 10), Bar("Across", "across"), Field.Mm("across_step_mm", "Their spacing", 10),
            Field.Mm("legs_mm", "Ends bent into the footing by. If not named, straight", 1) with { Optional = true }],
    };

    public override Field[] Fields =>
    [
        Hosts("Isolated footings"), Covers.Field, Net("bottom", "Bottom mesh", true), Net("top", "Top mesh. null: none", false),
        new("dowels", Kind.Group, "Starter bars: each vertical bar of the column gets its own. null: none")
        {
            Optional = true, None = true,
            Item = [new("column", Kind.Text, "The reinforced column that stands on the footing: number or uid"), Bar(), Field.Mm("leg_mm", "Length of the leg on the bottom mesh", 1),
                Field.Mm("above_mm", "Above the top of the footing; when the column starts above it, on a pedestal, above the column bottom", 1),
                Field.Mm("stagger_mm", "Every second one around the circle higher still by") with { Optional = true, Otherwise = 0 }],
        },
        OverHand,
    ];

    protected override IEnumerable<Row> Rows(Work work, Args a, Element host, string at, List<string> also)
    {
        if (host is not FamilyInstance f || host.Category?.BuiltInCategory != BuiltInCategory.OST_StructuralFoundation) throw new Refusal("bad_args",
            $"'{work.Words(host)}' is not an isolated footing. A foundation slab is reinforced by job.rebar_slab", at);
        var own = f.GetTransform();
        var covers = Covers.Of(a, host, at);
        Block Seen(XYZ along) => Block.Of(host, new Transform(Transform.Identity) { Origin = own.Origin, BasisX = along, BasisY = XYZ.BasisZ.CrossProduct(along), BasisZ = XYZ.BasisZ }, covers, at);
        var block = Seen(own.BasisX);
        if (block.Width > block.Length + 0.1) block = Seen(own.BasisY);
        var inside = -block.Height / 2 + block.Cover(Block.Side.Bottom);
        foreach (var (name, words, up) in new[] { ("bottom", "bottom", 1), ("top", "top", -1) })
        {
            if (a.Group(name) is not { } net) continue;
            var (along, across) = (work.Get<RebarBarType>(net, "along"), work.Get<RebarBarType>(net, "across"));
            var (d1, d2, legs) = (Thick(along), Thick(across), net.Has("legs_mm") ? net.Number("legs_mm") : 0);
            var face = up * (-block.Height / 2 + block.Cover(up > 0 ? Block.Side.Bottom : Block.Side.Top));
            var (z1, z2) = (face + up * d1 / 2, face + up * (d1 + d2 / 2));
            var (x0, x1, y0, y1) = (block.Cover(Block.Side.Start), block.Length - block.Cover(Block.Side.End), -block.Width / 2 + block.Cover(Block.Side.Right),
                block.Width / 2 - block.Cover(Block.Side.Left));
            // Where the bars of one way are bent up, the first of the others lies past their bend.
            var room = legs > 0 ? d1 + (along.StandardBendDiameter.Mm() - d2) / 2 : 0;
            foreach (var (from, step, count) in Places.Rows(Places.Along(y1 - y0 - d1, [(net.Number("along_step_mm"), null)], 2 * d1)!))
            {
                XYZ At(double x, double z) => block.At(x, y0 + d1 / 2 + from, z);
                yield return new($"{words} along", along, legs > 0 ? [At(x0 + d1 / 2, z1 + up * legs), At(x0 + d1 / 2, z1), At(x1 - d1 / 2, z1), At(x1 - d1 / 2, z1 + up * legs)]
                    : [At(x0, z1), At(x1, z1)]) { To = block.Way(0, 1, 0), Count = count, Step = step };
            }
            foreach (var (from, step, count) in Places.Rows(Places.Along(x1 - x0 - d2 - 2 * room, [(net.Number("across_step_mm"), null)], 2 * d2)!))
            {
                XYZ At(double y, double z) => block.At(x0 + room + d2 / 2 + from, y, z);
                yield return new($"{words} across", across, legs > 0 ? [At(y0 + d2 / 2, z2 + up * legs), At(y0 + d2 / 2, z2), At(y1 - d2 / 2, z2), At(y1 - d2 / 2, z2 + up * legs)]
                    : [At(y0, z2), At(y1, z2)]) { To = block.Way(1, 0, 0), Count = count, Step = step };
            }
            if (up > 0) inside = face + d1 + d2;
        }

        if (a.Group("dowels") is not { } dowels) yield break;
        var column = work.Find(dowels.Text("column"), typeof(Element), e => e.Category?.BuiltInCategory == BuiltInCategory.OST_StructuralColumns, dowels.Where("column"))
            ?? throw new Refusal("not_found", $"There is no column '{dowels.Text("column")}' in the model", dowels.Where("column"));
        var type = work.Get<RebarBarType>(dowels, "type");
        var back = block.Axes.Inverse;
        // Upright bars of the column by the place where they start, and what they stand round.
        var bars = Cage.Of(column).SelectMany(Rod.In).Where(r => { var s = r.Axis[1] - r.Axis[0]; return Math.Abs(s.Unit.Z) > 0.999 && s.Length > 1; }).Select(r =>
            (P: r.Axis[0].Z < r.Axis[^1].Z ? r.Axis[0] : r.Axis[^1], r.Radius)).ToList();
        if (bars.Count == 0) throw new Refusal("bad_args", $"'{work.Words(column)}' has no longitudinal bars: reinforce it first (job.rebar_column)", dowels.Where("column"));
        var spots = bars.Select(b => (At: back.OfPoint(new(b.P.X, b.P.Y, b.P.Z)), b.Radius)).Select(b => (X: b.At.X.Mm(), Y: b.At.Y.Mm(), Z: b.At.Z.Mm(), R: b.Radius.Mm())).ToList();
        if (spots.Any(s => s.X < 0 || s.X > block.Length || Math.Abs(s.Y) > block.Width / 2)) throw new Refusal("bad_args", $"'{work.Words(column)}' does not stand on this footing",
            dowels.Where("column"));
        var (mx, my, half) = ((spots.Min(s => s.X) + spots.Max(s => s.X)) / 2, (spots.Min(s => s.Y) + spots.Max(s => s.Y)) / 2, Thick(type) / 2);
        var (wide, deep) = (Math.Max(1, spots.Max(s => s.X) - mx), Math.Max(1, spots.Max(s => s.Y) - my));
        var (stagger, above, leg, z0) = (dowels.Number("stagger_mm"), dowels.Number("above_mm"), dowels.Number("leg_mm"), inside + half);
        // A column on a pedestal begins higher than the pad ends, and the laps are where its bars are.
        var foot = Math.Max(block.Height / 2, Block.Points(Plan.Bodies(column)).Min(p => back.OfPoint(p).Z).Mm());
        if (foot > block.Height / 2 + 1) also.Add($"'{work.Words(column)}' starts {foot - block.Height / 2:0.#} mm above the footing: starter bars are measured from its bottom");
        if (spots.Max(s => s.Z) is var begin && foot + above <= begin) throw new Refusal("bad_args",
            $"The starter bars end below the start of the column bars, there is no lap: above_mm must be more than {begin - foot:0.#} mm", dowels.Where("above_mm"));
        // Each stands against its bar on the side of the middle of the column, and its foot goes the other way: out through the nearest face.
        var stands = spots.OrderBy(s => Math.Atan2(s.Y - my, s.X - mx)).Select((s, i) =>
        {
            var byX = Math.Abs(s.X - mx) / wide >= Math.Abs(s.Y - my) / deep - 0.05;
            var out1 = byX ? Math.Sign(s.X - mx) : Math.Sign(s.Y - my);
            return (X: byX ? s.X - out1 * (s.R + half) : s.X, Y: byX ? s.Y : s.Y - out1 * (s.R + half), ByX: byX, Out: out1 == 0 ? 1 : out1, High: stagger > 0 && i % 2 == 1);
        }).ToList();
        var fits = stands.Min(s => s.ByX ? s.Out > 0 ? block.Length - block.Cover(Block.Side.End) - s.X : s.X - block.Cover(Block.Side.Start)
            : s.Out > 0 ? block.Width / 2 - block.Cover(Block.Side.Left) - s.Y : s.Y + block.Width / 2 - block.Cover(Block.Side.Right));
        if (leg > fits) throw new Refusal("bad_args", $"A {leg:0.#} mm leg goes out of the footing: {Math.Max(0, Math.Floor(fits)):0} mm fit up to the cover of its side face", dowels.Where("leg_mm"));
        foreach (var group in stands.GroupBy(s => (Line: Math.Round(s.ByX ? s.X : s.Y, 2), s.ByX, s.Out, s.High)))
            foreach (var (from, step, count) in Places.Rows(group.Select(s => group.Key.ByX ? s.Y : s.X)))
            {
                XYZ At(double way, double z) => group.Key.ByX ? block.At(way, from, z) : block.At(from, way, z);
                yield return new("starter bars", type, At(group.Key.Line + group.Key.Out * leg, z0), At(group.Key.Line, z0),
                    At(group.Key.Line, foot + above + (group.Key.High ? stagger : 0))) { To = group.Key.ByX ? block.Way(0, 1, 0) : block.Way(1, 0, 0), Count = count, Step = step, Beyond = true };
            }
    }
}
