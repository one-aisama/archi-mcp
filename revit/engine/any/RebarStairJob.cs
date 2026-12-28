using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>A cast stair as one slab bent at the landings: nets at both faces of the flights and the landings, and bars of the steps.</summary>
sealed class RebarStairJob : RebarWholeJob
{
    public override string Name => "job.rebar_stair";
    public override string Title => "Stair reinforcement of cast-in-place runs and landings: main bars along with bends, top ones at supports, distribution bars, step bars";
    public override string Synonyms => "stair rebar, stair reinforcement, flight reinforcement, reinforce a stair run, landing reinforcement, cast-in-place stair reinforcement, step reinforcement, "
        + "ramp reinforcement, inclined slab reinforcement";

    static Field[] Net => [Bar(), Field.Mm("step_mm", "Spacing", 10)];
    static Field Face(string name, string title) => new(name, Kind.Group, title + ". If not named, as in the runs, null: none")
        { Optional = true, None = true, Item = [new("along", Kind.Group, "Along the run, nearer the face") { Item = Net }, new("across", Kind.Group, "Across the run") { Item = Net }] };

    public override Field[] Fields =>
    [
        new("elements", Kind.Texts, "Cast-in-place stairs (stair), ramps and runs made as a sloped floor: numbers in the project or uid. Cover is taken from the faces (rebar.cover)"),
        Covers.Field,
        new("runs", Kind.Texts, "Only these runs and their landings: numbers from bottom to top, starting at 1. If not named, all") { Optional = true },
        new("bottom", Kind.Group, "Mesh at the bottom face of runs and landings")
            { Item = [new("along", Kind.Group, "Main bars along the run, nearer the face") { Item = Net }, new("across", Kind.Group, "Distribution bars across, on the main ones") { Item = Net }] },
        new("top", Kind.Group, "Mesh at the top face: in landings and under the steps. null: none")
        {
            Optional = true, None = true,
            Item =
            [
                new("along", Kind.Group, "Along the run, nearer the face") { Item = [.. Net,
                    Field.Mm("out_mm", "Only at supports: how far they go into the run from the edge of the landing or from its end. If not named, along the whole run", 1) with { Optional = true }] },
                new("across", Kind.Group, "Across, under them. null: without them") { None = true, Item = Net },
            ],
        },
        new("landing", Kind.Group, "Separate meshes of the landings, if they are not the same as those of the runs. The run bars go into the landing anyway, along them these lie where those are not")
            { Optional = true, Item = [Face("bottom", "At the bottom face"), Face("top", "At the top face")] },
        Field.Mm("leg_mm", "At a re-entrant corner the bars of the run and the landing go straight to the far face of each other and bend along it by this much; "
            + "they go into the supports by the same amount, and if they meet the far face earlier, they bend along it. null: they end at the far face", 1) with { Optional = true, None = true },
        new("supports", Kind.Texts, "What the stair rests on with its ends: floors, beams, walls, foundations. Longitudinal bars go into them by leg_mm. null: the bars end at the end face")
            { Optional = true, None = true },
        new("steps", Kind.Group, "Step reinforcement. null: none")
        {
            Optional = true, None = true,
            Item =
            [
                new("nose", Kind.Group, "A bar along each step, at its nosing edge") { Optional = true, Item = [Bar()] },
                new("bent", Kind.Group, "L-shaped along the riser and tread") { Optional = true, Item = [.. Net, Field.Mm("into_mm", "How far the ends go into the run slab", 1)] },
            ],
        },
        OverHand,
    ];

    protected override void Compose(Work work, Args a, Planned plan, List<string> also)
    {
        var supports = Elements(work, a, "supports");
        foreach (var (host, at) in Elements(work, a))
        {
            if (host is Stairs s && s.Document.GetElement(s.GetTypeId()) is StairsType { ConstructionMethod: not StairsConstructionMethod.CastInPlace } type)
                throw new Refusal("bad_args", $"'{work.Words(host)}' is assembled from precast parts (type '{type.Name}'), bars are not placed in them. Another stair type will make it cast-in-place", at);
            var all = Incline.Of(host, supports.Select(x => x.Host));
            var named = a.Texts("runs").Select((t, i) => int.TryParse(t, out var n) && n >= 1 && n <= all.Count ? n - 1
                : throw new Refusal("bad_args", $"Straight runs with a flat underside in '{work.Words(host)}': {all.Count}, run '{t}' is not among them", $"{a.Where("runs")}[{i}]")).ToHashSet();
            var many = host is Stairs its ? its.GetStairsRuns().Count : Math.Max(1, all.Count);
            if (named.Count == 0 && many > all.Count) throw new Refusal("not_supported", $"'{work.Words(host)}' has {all.Count} of {many} runs straight with a flat underside. "
                + "A run with winders, a spiral one or one stepped underneath is reinforced with rebar bars" + (all.Count > 0 ? "; name the straight ones in runs" : ""), at);
            var flights = all.Where((_, i) => named.Count == 0 || named.Contains(i)).ToList();
            var covers = supports.Append((Host: host, At: at)).DistinctBy(x => x.Host.Id).ToDictionary(x => x.Host.Id, x => Covers.Of(a, x.Host, x.At));
            if (!a.Names("leg_mm") && flights.Any(f => f.Plates(0).Any(p => p.Kind is Incline.Sort.Landing or Incline.Sort.Support))) throw new Refusal("bad_args",
                "leg_mm is not given: by how much the bars of the run and the landing bend into each other at the re-entrant corner and go into the supports. Without a bend: null", a.At);
            new Stair(work, a, host, all, flights, covers, plan, also).Lay();
        }
    }

    /// <param name="all">All its flights from the lowest up, and flights are those asked for.</param>
    sealed class Stair(Work work, Args a, Element host, List<Incline> all, List<Incline> flights, Dictionary<ElementId, Covers> covers, Planned plan, List<string> also)
    {
        readonly double? leg = a.Has("leg_mm") ? a.Number("leg_mm") : null;
        /// <summary>How far aside a bar goes to find room: past those of both nets that may lie beside each other, and past one of its own kind.</summary>
        double Far(double d) => 2 * (Main(true) + Main(false)) + d;
        int tight;
        /// <summary>What the stair rests on and has no room for the whole leg, with how far bars of each name go in there.</summary>
        readonly Dictionary<(string In, string Name), double> shallow = [];

        public void Lay()
        {
            var (bottom, top, steps) = (a.Group("bottom")!, a.Group("top"), a.Group("steps"));
            foreach (var f in flights) Along(f, true, bottom.Group("along")!);
            if (top is not null) foreach (var f in flights) Along(f, false, top.Group("along")!);
            if (steps?.Group("bent") is { } bent) foreach (var f in flights) Bent(f, bent);
            var landings = flights.SelectMany(f => Beside(f, -1).Concat(Beside(f, 1)).Where(p => p.Kind == Incline.Sort.Landing).Select(p => (F: f, P: p))).GroupBy(x => x.P.Under).Select(g => g.ToList()).ToList();
            foreach (var l in landings)
                foreach (var low in new[] { true, false })
                    if ((HasOwn(low) ? a.Group("landing")!.Group(Name(low)) : a.Group(Name(low))) is { } net) Landing(l, low, net);
            foreach (var f in flights)
            {
                Across(f, true, bottom);
                if (top is not null) Across(f, false, top);
            }
            if (steps?.Group("nose") is { } nose) foreach (var f in flights) Noses(f, nose, steps.Group("bent"));
            Tell(landings.Count);
        }

        void Tell(int landings)
        {
            also.Add($"{work.Words(host)}: runs: {flights.Count}, landings: {landings}");
            var why = a.Has("supports") ? "and none of the supports (supports) touches it" : "and no support is named (supports)";
            foreach (var f in flights)
                foreach (var (way, end) in new[] { (-1, "lower"), (1, "upper") })
                    if (Beside(f, way).All(p => p.Kind == Incline.Sort.Foot))
                        also.Add($"There is no landing at the {end} end of run {Number(f)}, {why}: the bars end at its end face");
            foreach (var s in shallow.GroupBy(s => s.Key.In))
                also.Add($"There is no room in '{s.Key}' for leg_mm ({leg:0}). They go in by: " + string.Join(", ", s.Select(x => $"{x.Key.Name} — {x.Value:0}")));
            if (tight > 0) also.Add($"Bars for which no free place was found: {tight}: they go into others");
        }

        int Number(Incline f) => all.IndexOf(f) + 1;

        /// <summary>Which part of its cut the flight itself is. Flights that go straight on one from another are all in one cut.</summary>
        int Own(Incline f, double y) => f.Plates(y).FindIndex(p => f.Shows(p, f)) is >= 0 and var at ? at
            : throw new Refusal("bad_args", $"Under run {Number(f)} a support lies along its whole length. Supports (supports) are what it rests on with its ends", a.Where("supports"));

        /// <summary>Of what two flights share, the lower one takes care.</summary>
        bool Mine(Incline f, List<Incline.Plate> shown) => flights.FirstOrDefault(o => shown.Any(p => f.Shows(p, o))) == f;

        /// <summary>What a flight goes on into at this end, as far as the next flight.</summary>
        List<Incline.Plate> Beside(Incline f, int way) => (way > 0 ? f.Plates(0).Skip(Own(f, 0) + 1) : f.Plates(0).Take(Own(f, 0)).Reverse()).TakeWhile(p => p.Kind != Incline.Sort.Flight).ToList();

        List<(double From, double To, double Z)> Treads(Incline f, double y)
        {
            var (from, to) = StairBars.Free(f.Plates(y), Own(f, y));
            return f.Treads(y).Where(t => t.From + t.To > 2 * from && t.From + t.To < 2 * to).ToList();
        }

        double Cover(Incline f, Incline.Plate p, double x, double y, double z) => covers[f.Of(p).Id].Over(f.Axes.OfVector(new(x, y, z)));
        double Below(Incline f, Incline.Plate p) => covers[f.Of(p).Id].Over(f.Axes.OfVector(new XYZ(p.Low.K, p.Low.L, -1).Normalize()));
        /// <summary>Steps look straight up, a ramp the way it goes.</summary>
        double Above(Incline f, Incline.Plate p) => covers[f.Of(p).Id] is var c && c.Shows(XYZ.BasisZ) ? c.Over(XYZ.BasisZ) : c.Over(f.Axes.OfVector(new XYZ(-p.High.K, -p.High.L, 1).Normalize()));

        /// <summary>How the last bar under each name has stepped aside: when the next one does the same, they are one row.</summary>
        readonly Dictionary<string, double[]> usual = [];
        /// <summary>Flights under whose first step the concrete runs out.</summary>
        readonly HashSet<Incline> narrow = [];

        List<double[]> Usual(string name, IEnumerable<double[]> shifts) => usual.TryGetValue(name, out var last) ? shifts.OrderBy(o => o.SequenceEqual(last) ? 0 : 1).ToList() : shifts.ToList();

        void Settle(string name, RebarBarType type, XYZ to, IEnumerable<double[]> shifts, Func<double[], (XYZ[] Axis, bool Beyond)> way)
        {
            var all = Usual(name, shifts);
            if (plan.Settle(host, all.Select(way).Select(w => new Row(name, type, w.Axis) { To = to, Beyond = w.Beyond }), out var taken)) usual[name] = all[taken]; else tight++;
        }

        /// <summary>Bars at these places across a flight, all of them stepping aside alike, or each by itself where that cannot be.</summary>
        /// <param name="lifts">Besides, how much farther from the face they may lie.</param>
        /// <param name="way">The bar at a place, by the lift and the step aside; null when there is none.</param>
        void Settle(string name, RebarBarType type, Incline f, double[] ys, double[] places, IEnumerable<double> lifts, Func<double, double[], (XYZ[] Axis, bool Beyond)?> way, double less = 0)
        {
            var d = Thick(type);
            Row Of((XYZ[] Axis, bool Beyond) w) => new(name, type, w.Axis) { To = f.Axes.BasisY, Beyond = w.Beyond, Less = less };
            // The outer ones go only inwards, away from the sides.
            double Moved(double y, double o) => ys.Length == 1 ? o : y == ys[0] ? Math.Abs(o) : y == ys[^1] ? -Math.Abs(o) : o;
            // Mostly the first way will do, so the others are not worked out before it is tried.
            var alike = Usual(name, Least(lifts, Aside(0, [], d, Far(d))))
                .Select(o => (Aside: o, Ways: places.Select(y => way(y, [o[0], Moved(y, o[1])])).ToList())).Where(x => x.Ways.All(w => w is not null));
            if (plan.Settle(host, alike.Select(x => x.Ways.Select(w => Of(w!.Value)).ToArray()), out var taken)) { usual[name] = alike.ElementAt(taken).Aside; return; }
            foreach (var y in places)
                if (!plan.Settle(host, Least(lifts, Aside(y, ys, d, Far(d))).Select(o => way(y, o)).Where(w => w is not null).Select(w => Of(w!.Value)))) tight++;
        }

        /// <summary>Where bars stand across the flight.</summary>
        double[] Spread(Incline f, double thick, double step)
        {
            var p = f.Plates(0)[Own(f, 0)];
            var (right, left) = (Cover(f, p, 0, -1, 0) + thick / 2 - f.Half, f.Half - Cover(f, p, 0, 1, 0) - thick / 2);
            return left < right ? [0] : Places.Along(left - right, [(step, null)], 2 * thick)!.Select(y => right + y).ToArray();
        }

        void Along(Incline f, bool low, Args net)
        {
            var (type, d) = (work.Get<RebarBarType>(net, "type"), Thick(work.Get<RebarBarType>(net, "type")));
            var ys = Spread(f, d, net.Number("step_mm"));
            // Where flights come to a landing across each other, the bars of one lie on those of the other.
            double[] lifts = flights.Any(o => Math.Abs(o.Axes.BasisX.DotProduct(f.Axes.BasisX)) < 0.999) ? Enumerable.Range(0, 7).Select(n => n * d / 2).ToArray() : [0];
            var (name, cuts) = (low ? "bottom along" : "top along", new Dictionary<(double, double), (StairBars Cut, List<StairBars.Bar> All)>());
            // A bar that steps aside is worked out anew: under a landing that another flight comes to, the concrete is higher or lower there.
            (StairBars Cut, List<StairBars.Bar> All) Bars(double y, double lift)
            {
                if (cuts.TryGetValue((y, lift), out var known)) return known;
                var cut = new StairBars(f.Plates(y), low, d, type.StandardBendDiameter.Mm(), leg, lift, new(p => Below(f, p), p => Above(f, p), (p, way) => Cover(f, p, way, 0, 0)));
                return cuts[(y, lift)] = (cut, cut.Bars(low || !net.Has("out_mm") ? null : net.Number("out_mm"), shown => Mine(f, shown)));
            }
            foreach (var (cut, all) in ys.Select(y => Bars(y, 0)))
                foreach (var b in all)
                {
                    if (cut.Wrong(b) is { } why) throw new Refusal("bad_args", $"'{work.Words(host)}', run {Number(f)}, {name}: {why}. "
                        + "Other leg_mm and out_mm or a thinner type will help, and if not, these bars are placed by rebar.create", net.At);
                    foreach (var (part, on) in b.Held.Where(h => h.Long < leg - 1))
                        if (work.Words(f.Of(part)) is var words && on < shallow.GetValueOrDefault((words, name), double.MaxValue)) shallow[(words, name)] = on;
                }
            for (int i = 0; i < ys.Max(y => Bars(y, 0).All.Count); i++)
            {
                var n = i;
                var less = ys.Where(y => n < Bars(y, 0).All.Count).Max(y => Bars(y, 0).All[n].Less);
                if (less > 0 && narrow.Add(f)) also.Add($"Run {Number(f)}: under the first step the concrete tapers to a wedge, at the support there is {Math.Ceiling(less):0} mm less of it above the bars than the cover. "
                    + "The drawings show solid concrete up to the support there: floor.create places it, then it is named in supports, and below_mm of the run is 0");
                usual.Clear();
                Settle(name, type, f, ys, ys.Where(y => n < Bars(y, 0).All.Count).ToArray(), lifts, (y, o) => Bars(y + o[1], o[0]) is var its && its.All.Count == Bars(y, 0).All.Count
                    && its.Cut.Wrong(its.All[n]) is null ? (Order(its.All[n].P.Select(q => f.At(q.X, y + o[1], q.Z)).ToArray()), its.All[n].Beyond) : null, less);
            }
        }

        /// <summary>Some bars lose their shape in Revit when they begin with a leaning leg and keep the cover. A level one, if there is any, goes first.</summary>
        static XYZ[] Order(XYZ[] p)
        {
            static bool Level(XYZ a, XYZ b) => Math.Abs((b - a).Normalize().Z) < 0.005;
            return p.Length > 2 && Level(p[^2], p[^1]) && !Level(p[0], p[1]) ? p.Reverse().ToArray() : p;
        }

        /// <summary>A bar at this place, from side to side of the concrete that is there.</summary>
        /// <param name="wide">Across a flight: no farther than it is wide. Null for a landing, where also what is behind a gap is meant.</param>
        void Cross(Incline f, Incline.Plate p, string name, RebarBarType type, XYZ way, XYZ to, double? wide, IEnumerable<double[]> shifts, Func<double[], XYZ> place)
        {
            var (at, r) = (place([0, 0]), Thick(type) / 2);
            // A face that leans much is beside the end of the bar and not before it: there the whole of its thickness counts.
            double Side(int sign, double lean) => (Cover(f, p, sign * way.DotProduct(f.Axes.BasisX), sign * way.DotProduct(f.Axes.BasisY), 0)
                + (lean < 0.7 ? r : r * Math.Sqrt(Math.Max(0, 1 - lean * lean)))) / lean;
            foreach (var s in f.Through(at, way).Where(s => wide is null || s.From < 0 && s.To > 0))
            {
                var (from, end) = (s.From + Side(-1, s.LeanFrom), s.To - Side(1, s.LeanTo));
                if (wide is { } half) (from, end) = (Math.Max(from, Side(-1, 1) - half), Math.Min(end, half - Side(1, 1)));
                if (end - from > 6 * Thick(type)) Settle(name, type, to, shifts, o => ([place(o) + way * from.Ft(), place(o) + way * end.Ft()], false));
            }
        }

        static string Name(bool low) => low ? "bottom" : "top";
        /// <summary>Whether landings have a net at this face that is not that of the flights.</summary>
        bool HasOwn(bool low) => a.Group("landing")?.Names(Name(low)) == true;

        /// <summary>How deep the bars along lie at a face. Those of the other face come there too, where they turn round a bend.</summary>
        double Inner(bool low) => Math.Max(Main(low), leg is null ? 0 : Main(!low));
        double Main(bool low) => a.Group(Name(low)) is { } net ? Thick(work.Get<RebarBarType>(net.Group("along")!, "type")) : 0;

        /// <summary>The way a flight rises.</summary>
        static XYZ Up(Incline f, Incline.Plate p) => f.Axes.OfVector(new(p.Low.Cos, 0, p.Low.K * p.Low.Cos));

        void Across(Incline f, bool low, Args net)
        {
            if (net.Group("across") is not { } across) return;
            var (inner, type) = (Inner(low), work.Get<RebarBarType>(across, "type"));
            var (d, step, all, main) = (Thick(type), across.Number("step_mm"), f.Plates(0), net.Group("along")!);
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i] is var p && !f.Shows(p, f)) continue;
                var line = low ? p.Low.Above(Below(f, p) + inner + d / 2) : p.High.Above(-Above(f, p) - inner - d / 2);
                var (start, stop) = low ? (p.From, p.To) : StairBars.Free(all, i);
                // At a bend the next bar is on the other side of it, at an end there is a cover to keep.
                var (from, to) = (start + (i > 0 ? step / 2 * p.Low.Cos : Cover(f, p, -1, 0, 0) + d), stop - (i + 1 < all.Count ? step / 2 * p.Low.Cos : Cover(f, p, 1, 0, 0) + d));
                // Where a flight stands on its foot, the slab thins out to nothing.
                var inside = p.High.At(from) - 1;
                if (!low && f.Through(f.At(from, 0, inside), XYZ.BasisZ).FirstOrDefault(s => s.From < 0 && s.To > 0).From is < 0 and var down)
                    from += Math.Max(0, (Cover(f, p, 0, 0, -1) + d / 2 - (line.At(from) - inside - down)) / p.Low.K);
                var zones = new List<(double From, double To)> { (from, to) };
                if (!low && main.Has("out_mm") && main.Number("out_mm") * p.Low.Cos is var on && 2 * on < stop - start) zones = [(from, start + on - d), (stop - on + d, to)];
                foreach (var (a, b) in zones.Where(z => z.To > z.From))
                {
                    var places = Places.Along((b - a) / p.Low.Cos, [(step, null)], 2 * d)!.Select(s => a + s * p.Low.Cos).ToArray();
                    foreach (var x in places)
                        Cross(f, p, low ? "bottom across" : "top across", type, f.Axes.BasisY, Up(f, p), f.Half, Aside(x, places, d, step / 3).Select(o => new[] { o, 0 }),
                            o => f.At(x + o[0] * p.Low.Cos, 0, line.At(x + o[0] * p.Low.Cos)));
                }
            }
        }

        /// <summary>Bars of a landing that no flight brings: those across, and those along where no flight comes to it.</summary>
        void Landing(List<(Incline F, Incline.Plate P)> its, bool low, Args net)
        {
            var (f, p) = its[0];
            var (along, across, flights) = (net.Group("along")!, net.Group("across"), a.Group(Name(low))?.Group("along"));
            var type = work.Get<RebarBarType>(along, "type");
            var outline = f.Outline(p.Under);
            var (x0, x1, y0, y1) = (outline.Min(q => q.X), outline.Max(q => q.X), outline.Min(q => q.Y), outline.Max(q => q.Y));
            double Level(double off) => low ? p.Low.B + Below(f, p) + off : p.High.B - Above(f, p) - off;
            // Where the bars of the flights are, seen from the first of them.
            var beside = its.Where(o => Math.Abs(o.F.Axes.BasisX.DotProduct(f.Axes.BasisX)) > 0.999).ToList();
            var crossing = its.Where(o => Math.Abs(o.F.Axes.BasisX.DotProduct(f.Axes.BasisX)) < 0.001).ToList();
            List<double> There(List<(Incline F, Incline.Plate P)> of, Func<(double X, double Y), double> by) => flights is null ? []
                : of.SelectMany(o => Spread(o.F, Main(low), flights.Number("step_mm")).Select(y => by(f.Seen(o.F.At(0, y, 0))))).Order().ToList();
            var name = low ? "landing bottom" : "landing top";
            var (r, step) = (Thick(type) / 2, along.Number("step_mm"));
            // The first and the last keep the cover: they step aside only inwards.
            double[] sides = [y0 + Cover(f, p, 0, -1, 0) + r, y1 - Cover(f, p, 0, 1, 0) - r];
            foreach (var y in Gaps(sides[0], sides[1], There(beside, q => q.Y), step))
                Cross(f, p, name + " along", type, f.Axes.BasisX, f.Axes.BasisY, null, Aside(y, sides, 2 * r, step / 3).Select(o => new[] { o, 0 }), o => f.At((x0 + x1) / 2, y + o[0], Level(r)));
            // What goes across for one flight goes along for another.
            if (crossing.Count > 0 && !HasOwn(low)) across = along;
            if (across is null) return;
            var (bar, pace, deep) = (work.Get<RebarBarType>(across, "type"), across.Number("step_mm"), Math.Max(Inner(low), Thick(type)));
            // It begins where the last of the flights ends: before that the underside still rises, and above there are steps.
            var ends = beside.SelectMany(o =>
            {
                var (all, i) = (o.F.Plates(0), o.F.Plates(0).IndexOf(o.P));
                var (from, to) = low ? (o.P.From, o.P.To) : o.P.Over;
                return new[] { (X: f.Seen(o.F.At(from, 0, 0)).X, Bend: i > 0), (X: f.Seen(o.F.At(to, 0, 0)).X, Bend: i + 1 < all.Count) };
            }).ToList();
            var middle = (x0 + x1) / 2;
            double Limit(int way)
            {
                var bends = ends.Where(e => e.Bend && way * (e.X - middle) > 0).Select(e => e.X - way * pace / 2).ToList();
                return bends.Count == 0 ? (way > 0 ? x1 : x0) - way * (Cover(f, p, way, 0, 0) + Thick(bar) / 2) : way > 0 ? bends.Min() : bends.Max();
            }
            double[] limits = [Limit(-1), Limit(1)];
            foreach (var x in Gaps(limits[0], limits[1], There(crossing, q => q.X), pace))
                Cross(f, p, name + " across", bar, f.Axes.BasisY, f.Axes.BasisX, null, Aside(x, limits, Thick(bar), pace / 3).Select(o => new[] { o, 0 }),
                    o => f.At(x + o[0], (y0 + y1) / 2, Level(deep + Thick(bar) / 2)));
        }

        /// <summary>Places by the step where there are no bars yet.</summary>
        static List<double> Gaps(double from, double to, List<double> there, double step)
        {
            if (to < from) return [];
            var near = there.Where(x => x > from - step / 2 && x < to + step / 2).ToList();
            if (near.Count == 0) return Places.Along(to - from, [(step, null)], step / 10)!.Select(x => from + x).ToList();
            var more = new List<double>();
            if (near[0] - from > step / 2) { more.Add(from); near.Insert(0, from); }
            if (to - near[^1] > step / 2) { more.Add(to); near.Add(to); }
            for (int i = 1; i < near.Count; i++)
            {
                var parts = (int)Math.Ceiling((near[i] - near[i - 1]) / step - 0.01);
                more.AddRange(Enumerable.Range(1, Math.Max(0, parts - 1)).Select(k => near[i - 1] + (near[i] - near[i - 1]) * k / parts));
            }
            return more;
        }

        /// <summary>Bars along the riser and the tread of every step.</summary>
        void Bent(Incline f, Args bent)
        {
            var (type, into) = (work.Get<RebarBarType>(bent, "type"), bent.Number("into_mm"));
            var (d, r) = (Thick(type), Thick(type) / 2);
            var ys = Spread(f, d, bent.Number("step_mm"));
            var steps = ys.ToDictionary(y => y, y =>
            {
                var p = f.Plates(y)[Own(f, y)];
                var (floor, keep) = (p.Low.Above(Below(f, p) + r), Above(f, p));
                return Treads(f, y).Select(t =>
                {
                    var (x, top) = (t.From + Cover(f, p, -1, 0, 0) + r, t.Z - keep - r);
                    (double From, double To) Concrete(XYZ way) => f.Through(f.At(x, y, top), way).FirstOrDefault(s => s.From < 0 && s.To > 0) is var s ? (s.From, s.To) : default;
                    // The first one may stand over a flat foot, or right on what holds the flight. Behind the last one there may be nothing of the stair.
                    var here = f.Plates(y).FirstOrDefault(q => q.From <= x && q.To >= x) ?? p;
                    var under = here.Kind != Incline.Sort.Support ? here.Low.Above(Below(f, here) + r).At(x) : top + Concrete(XYZ.BasisZ).From + Cover(f, p, 0, 0, -1) + r;
                    // Right behind the last one the underside of the next flight may lie higher than the bar.
                    var stop = f.Plates(y).Where(q => q.From > x && q.Low.Above(Below(f, q) + r).At(q.From) > top).Select(q => q.From - Cover(f, q, -1, 0, 0) - r)
                        .Append(x + Concrete(f.Axes.BasisX).To - Cover(f, p, 1, 0, 0) - r).Min();
                    return (X: x, Top: top, Deep: Math.Max(under, p.High.At(x) - into), End: Math.Min((top - floor.B) / floor.K, Math.Min(t.To + into, stop)));
                }).ToList();
            });
            for (int i = 0; i < steps.Values.Max(s => s.Count); i++)
            {
                var n = i;
                Settle("bent step bars", type, f, ys, ys.Where(y => n < steps[y].Count).ToArray(), [0], (y, o) => steps[y][n] is var s
                    ? ([f.At(s.X, y + o[1], s.Deep), f.At(s.X, y + o[1], s.Top), f.At(s.End, y + o[1], s.Top)], false) : null);
            }
        }

        void Noses(Incline f, Args nose, Args? bent)
        {
            var type = work.Get<RebarBarType>(nose, "type");
            var p = f.Plates(0)[Own(f, 0)];
            // Inside of the bend of the bent ones.
            var off = bent is null ? Thick(type) / 2 : work.Get<RebarBarType>(bent, "type") is var b ? Thick(b) + Places.Corner(b.StandardBendDiameter.Mm() / 2, Thick(type) / 2) : 0;
            foreach (var (from, _, z) in Treads(f, 0))
                Cross(f, p, "steps along", type, f.Axes.BasisY, Up(f, p), f.Half, Least(Aside(0, [0], Thick(type), 40), Aside(0, [0], Thick(type), 40)),
                    o => f.At(from + Cover(f, p, -1, 0, 0) + off + o[0], 0, z - Above(f, p) - off - o[1]));
        }
    }
}
