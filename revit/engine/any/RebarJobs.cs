using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>
/// The reinforcement of whole elements out of rows of bars. A job works out where they stand; each row is then made and proved as if it
/// had been asked for by itself. There are no numbers of codes here: diameters, steps and lengths come with the request, covers are
/// those of the faces. Asked again, a job finds its rows by their numbers, brings them to what is asked and takes away what is left over.
/// </summary>
abstract class RebarJob : Job
{
    /// <summary>What the numbers of its rows have after the number of the element: two jobs on one element do not take each other's rows for leftovers.</summary>
    protected virtual string Own => "/rebar/";
    /// <summary>Which of the rows it has made earlier this request is about: what of them it does not name any more goes away.</summary>
    protected virtual IEnumerable<Rebar> Meant(Work work, Args a, Element host, string at, List<Rebar> old) => old;

    protected static Field Hosts(string title) => new("elements", Kind.Texts, title + ": numbers in the project or uid. Cover is taken from their faces (rebar.cover)");
    protected static Field Bar(string title = "Bar type", string name = "type") => Field.Ref<RebarBarType>(name, title);
    protected static Field TieHook => Field.Ref<RebarHookType>("hook", "Hook at the ends", h => ((RebarHookType)h).Style == RebarStyle.StirrupTie);
    protected static double Thick(RebarBarType type) => type.BarModelDiameter.Mm();

    /// <summary>One row to stand in the element, or one bar.</summary>
    protected sealed record Row(string Name, RebarBarType Type, params XYZ[] Axis)
    {
        public bool Tie { get; init; }
        /// <summary>A point of the arc that a bar with two points is.</summary>
        public XYZ? Middle { get; init; }
        public (RebarHookType Type, XYZ? To)? Start { get; init; }
        public (RebarHookType Type, XYZ? To)? End { get; init; }
        public XYZ To { get; init; } = XYZ.Zero;
        public int Count { get; init; } = 1;
        public double Step { get; init; }
        /// <summary>It is meant to go out of the concrete.</summary>
        public bool Beyond { get; init; }
        /// <summary>How much less concrete than its face is given there is over it, where the element has no more.</summary>
        public double Less { get; init; }

        static JsonArray Told(XYZ p, double scale) => new(Wire.Tidy(p.X * scale), Wire.Tidy(p.Y * scale), Wire.Tidy(p.Z * scale));
        static JsonArray Way(XYZ v) => new(Math.Round(v.X, 9), Math.Round(v.Y, 9), Math.Round(v.Z, 9));

        /// <summary>
        /// A hook that is not told where to go goes into the bend next to it. That is said all the same: a change keeps what it is not told, and in an element that has been
        /// mirrored the old tie begins from another corner, so that its hook would go out through the side.
        /// </summary>
        JsonObject? Hook((RebarHookType Type, XYZ? To)? hook, int end) => hook is { } h ? new() { ["type"] = h.Type.UniqueId, ["to"] = Way(h.To ?? Inside(end)) } : null;
        XYZ Inside(int end)
        {
            var p = end == 0 ? Axis : Axis.Reverse().ToArray();
            if (Middle is not null) return (((Arc)Lines().First().First()).Center - p[0]).Normalize();
            var (along, on) = ((p[1] - p[0]).Normalize(), p[2] - p[1]);
            return (on - along * on.DotProduct(along)).Normalize();
        }

        /// <summary>Its bars as lines, without bends and hooks.</summary>
        public IEnumerable<IEnumerable<Curve>> Lines() => Enumerable.Range(0, Count).Select(i => To * (i * Step).Ft()).Select(by => Middle is not null
            ? new Curve[] { Arc.Create(Axis[0] + by, Axis[^1] + by, Middle + by) }
            : Axis.Zip(Axis.Skip(1)).Where(p => p.First.DistanceTo(p.Second).Mm() > 1).Select(p => (Curve)Line.CreateBound(p.First + by, p.Second + by)));

        public JsonObject Values(Element host)
        {
            var values = Told(host);
            if (Less > 0) values["less_cover_mm"] = Less;
            return values;
        }

        JsonObject Told(Element host) => new()
        {
            ["host"] = host.UniqueId, ["type"] = Type.UniqueId, ["as"] = Tie ? "tie" : "bar", ["points_mm"] = new JsonArray(Axis.Select(p => (JsonNode)Told(p, 304.8)).ToArray()),
                ["arc_mm"] = Middle is null ? null : Told(Middle, 304.8), ["start_hook"] = Hook(Start, 0), ["end_hook"] = Hook(End, 1),
            ["row"] = Count < 2 ? null : new JsonObject { ["to"] = Way(To), ["rule"] = "count_step", ["count"] = Count, ["step_mm"] = Wire.Tidy(Step) }, ["beyond"] = Beyond,
        };
    }

    protected abstract IEnumerable<Row> Rows(Work work, Args a, Element host, string at, List<string> also);

    public sealed override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        var told = new JsonArray();
        var over = a.Flag("over_hand_changes");
        var all = a.Texts("elements").Select((name, i) =>
        {
            var at = $"{a.Where("elements")}[{i}]";
            var host = work.Find(name, typeof(Element), RebarHostData.IsValidHost, at)
                ?? throw new Refusal("not_found", $"There is no concrete element '{name}' in the model. A wall and a floor must be structural", at);
            return (Host: host, At: at, Rows: Rows(work, a, host, at, also).ToList());
        }).ToList();
        var away = all.Where(x => x.Host is not Floor).Select(x => (x.At, Where: Away(x.Host, x.Rows))).Where(x => x.Where is not null).ToList();
        if (away.Count > 0) throw Elsewhere.Refusal(work, away.Select(x => x.Where!).ToList(), away[0].At);
        // Between a hole and the edge there may be no more of a slab than the beam under it. Revit warns of such rows as if they were lost.
        foreach (var slab in all.Where(x => x.Host is Floor))
            if (Inside(slab.Host, slab.Rows) is { Count: > 0 } inside)
                also.Add($"Rebar sets of '{work.Words(slab.Host)}' that lie entirely in {Joints.Names(work, inside.SelectMany(x => x.In))}: {inside.Count}. The mesh goes through what cuts the slab too; Revit's warning 'completely outside of its host' is about these sets");
        foreach (var (host, at, rows) in all)
        {
            var first = work.NameOf(host) + Own;
            var ids = rows.GroupBy(r => r.Name).SelectMany(g => g.Select((r, n) => (Row: r, Id: $"{first}{r.Name} {n + 1}"))).ToDictionary(r => r.Row, r => r.Id,
                ReferenceEqualityComparer.Instance as IEqualityComparer<Row>);
            var earlier = Cage.Of(host).OfType<Rebar>().Where(r => work.IdOf(r)?.StartsWith(first) == true).ToList();
            foreach (var old in Meant(work, a, host, at, earlier).Select(r => work.IdOf(r)!).Where(id => !ids.ContainsValue(id)).ToList())
                yield return new("element.delete", over ? new() { ["id"] = old, ["over_hand_changes"] = true } : new() { ["id"] = old });
            foreach (var (row, n) in rows.Select((r, n) => (r, n)))
            {
                var values = row.Values(host);
                values["id"] = ids[row];
                var there = work.ById(ids[row]) is Rebar;
                if (there && over) values["over_hand_changes"] = true;
                yield return new(there ? "rebar.change" : "rebar.create", values) { Loose = n + 1 < rows.Count };
            }
        }
        // Bars of neighbours count too, and those that are too many go away only when the turn of their own element comes: looked at when all of them are done.
        foreach (var (host, _, _) in all) told.Add((JsonNode)Sum(work, host, work.NameOf(host) + Own));
        yield return new(new JsonObject { ["elements"] = told });
    }

    /// <summary>Who has cut out of this element the places of whole rows.</summary>
    static Elsewhere? Away(Element host, List<Row> rows)
    {
        var by = Inside(host, rows).SelectMany(x => x.In).DistinctBy(e => e.Id).ToList();
        return by.Count > 0 ? new(host, by, true) : null;
    }

    /// <summary>For every row that has nothing in the body of its element, who has cut its place out.</summary>
    static List<Elsewhere> Inside(Element host, List<Row> rows)
    {
        var concrete = new Concrete(host);
        return rows.Select(r => concrete.Away(r.Lines())).OfType<Elsewhere>().Where(x => x.Cut).ToList();
    }

    /// <summary>All the reinforcement of the element now, whoever made it.</summary>
    static JsonObject Sum(Work work, Element host, string first)
    {
        var cage = new Cage(host);
        var faults = cage.Bare().Concat(cage.Tight()).ToList();
        var o = new JsonObject
        {
            ["element"] = work.NameOf(host), ["rows"] = cage.Rows.Count, ["not_of_this_job"] = cage.Rows.Count(r => work.IdOf(r.Of)?.StartsWith(first) != true),
                ["bars"] = cage.Rows.Sum(r => r.Rods.Count), ["kg"] = cage.Kilogrammes is { } kg ? Math.Round(kg, 2) : null,
            ["concrete_m3"] = Math.Round(cage.Volume, 3), ["kg_m3"] = cage.Kilogrammes is { } mass && cage.Volume > 0 ? Math.Round(mass / cage.Volume, 1) : null, ["faults"] = faults.Count,
        };
        if (faults.Count > 0) o["some_faults"] = new JsonArray(faults.Take(10).Select(f => (JsonNode)Cage.Told(work, f)).ToArray());
        return o;
    }

    /// <summary>
    /// How far bars go out is told from the top of their own element. A slab or a beam that lies on this top hides a part of them, and the numbers of the request do not show it.
    /// </summary>
    /// <param name="tops">Where bars go out through the top.</param>
    protected static void Under(Work work, Element host, IReadOnlyCollection<XYZ> tops, double above, List<string> also)
    {
        if (tops.Count == 0) return;
        XYZ Corner(Func<IEnumerable<double>, double> of, double by, double up) => new(of(tops.Select(p => p.X)) + by, of(tops.Select(p => p.Y)) + by, of(tops.Select(p => p.Z)) + up);
        using var beside = new BoundingBoxIntersectsFilter(new Outline(Corner(Enumerable.Min, -0.01, 0), Corner(Enumerable.Max, 0.01, 0.1)));
        // Into a column or a wall above bars are to go.
        var over = new FilteredElementCollector(host.Document).WhereElementIsNotElementType().WherePasses(beside).Where(e =>
            e.Id != host.Id && Joints.Rank(e) is 0 or 2 && RebarHostData.IsValidHost(e));
        var hidden = over.Select(e =>
        {
            var bodies = Plan.Bodies(e).ToList();
            // An odd number of its faces above a point: the point is inside.
            return (Of: e, Deep: tops.Select(p => Plan.Heights(bodies, p, p.Z).Where(z => (z - p.Z).Mm() > 1).Order().ToList() is var up && up.Count % 2 == 1 ? (up[0] - p.Z).Mm() : 0).Max());
        }).Where(x => x.Deep > 0).ToList();
        if (hidden.Count == 0) return;
        var (on, deep) = hidden.MaxBy(x => x.Deep);
        also.Add($"'{work.Words(host)}': starter bars are measured from the top of the element itself, and '{work.Words(on)}' lies on it, {deep:0.#} mm: "
            + (above > deep ? $"{above - deep:0.#} mm remain above it" : "they do not stick out above it") + ". If more is needed, add this to above_mm");
    }

    protected static Field Ties(string from, string to) => new("ties", Kind.Group, "Stirrups")
    {
        Item =
        [
            Bar(), TieHook, Field.Mm("first_mm", $"From {from} to the first stirrup"), Field.Mm("last_mm", $"From the last stirrup to {to}"),
            new("zones", Kind.List, "Zones with their own spacing, in order; one may have no length, it takes the rest") { Filled = true,
                Item = [Field.Mm("step_mm", "Spacing", 10), Field.Mm("length_mm", "Zone length", 1) with { Optional = true }] },
            new("turned", Kind.Bool, "Hooks of neighboring stirrups are in opposite corners") { Optional = true, Otherwise = false },
        ],
    };

    /// <summary>Rows of ties, each with the corner its hooks are in: 1 is the opposite one.</summary>
    protected static IEnumerable<(double From, double Step, int Count, int Corner)> Turned(IEnumerable<double> places, bool turned) =>
        !turned ? Places.Rows(places).Select(r => (r.From, r.Step, r.Count, 0))
        : new[] { 0, 1 }.SelectMany(corner => Places.Rows(places.Order().Where((_, i) => i % 2 == corner)).Select(r => (r.From, r.Step, r.Count, corner)));

    /// <summary>Where ties stand along a block of this length.</summary>
    protected static List<double> Placed(Args ties, double length, double thick)
    {
        var (first, last) = (ties.Number("first_mm"), ties.Number("last_mm"));
        var zones = ties.List("zones").Select(z => (Step: z.Number("step_mm"), Length: z.Has("length_mm") ? z.Number("length_mm") : (double?)null)).ToList();
        var free = length - first - last;
        return (free < 0 ? null : Places.Along(free, zones, 2 * thick))?.Select(p => first + p).ToList()
            ?? throw new Refusal("bad_args", $"The stirrup zones do not add up to the length: there are {free:0.#} mm for them, and {zones.Sum(z => z.Length ?? 0):0.#} mm are named. Leave one zone without length_mm", ties.Where("zones"));
    }

    /// <summary>
    /// How far beside a bar the axis of a pin goes, so that the bar lies inside of its hook. Hooks reach out as far as the cover lets
    /// them, into the layer of the bars or ties that lie outside.
    /// </summary>
    /// <param name="outer">How thick that layer is.</param>
    protected static double Beside(RebarBarType pin, RebarBarType bar, double outer, Args pins)
    {
        double inner = pin.StirrupTieBendDiameter.Mm() / 2, free = inner - Thick(bar) / 2;
        if (free < 0) throw new Refusal("bad_args", $"A crosstie is bent on a {2 * inner:0.#} mm mandrel and will not wrap a {Thick(bar):0.#} mm bar: its type needs tie_bend_mm not less than the bar",
            pins.Where("type"));
        var off = free + Thick(pin) - outer;
        return inner + Thick(pin) / 2 - (off <= 0 ? free : Math.Sqrt(Math.Max(0, free * free - off * off)));
    }

    /// <summary>Bars at points of a section, those that stand in one line with one step put into rows.</summary>
    protected static IEnumerable<(double U, double V, double Step, int Count)> Lines(IEnumerable<(double U, double V)> points) =>
        points.GroupBy(p => Math.Round(p.V, 2)).SelectMany(g => Places.Rows(g.Select(p => p.U)).Select(r => (r.From, g.First().V, r.Step, r.Count)));
}

/// <summary>What columns and beams have in common: a block with closed ties, whose inner faces the bars lie against.</summary>
abstract class RebarFrameJob : RebarJob
{
    /// <summary>The rectangle inside of the ties.</summary>
    protected sealed class Tied
    {
        public readonly Block Block;
        public readonly RebarBarType Type;
        public readonly RebarHookType Hook;
        public readonly double Leg, Bend, Left, Right, Top, Bottom;
        readonly bool turned;
        public readonly List<double> Places;

        public Tied(Work work, Args ties, Block block)
        {
            (Block, Type, Hook) = (block, work.Get<RebarBarType>(ties, "type"), work.Get<RebarHookType>(ties, "hook"));
            (Leg, Bend) = (Thick(Type), Type.StirrupTieBendDiameter.Mm() / 2);
            (Left, Right) = (block.Width / 2 - block.Cover(Block.Side.Left) - Leg, -block.Width / 2 + block.Cover(Block.Side.Right) + Leg);
            (Top, Bottom) = (block.Height / 2 - block.Cover(Block.Side.Top) - Leg, -block.Height / 2 + block.Cover(Block.Side.Bottom) + Leg);
            if (Left - Right < 4 * Bend || Top - Bottom < 4 * Bend) throw new Refusal("bad_args", $"A stirrup with such bends does not fit into a {block.Width:0.#} × {block.Height:0.#} mm section",
                ties.Where("type"));
            (Places, turned) = (Placed(ties, block.Length, Leg), ties.Flag("turned"));
        }

        public double Corner(RebarBarType bar) => Archi.Revit.Engine.Places.Corner(Bend, Thick(bar) / 2);

        /// <summary>Ties around a part of the section, both hooks in its first corner.</summary>
        public IEnumerable<Row> Around(string name, IEnumerable<double> places, double right, double left)
        {
            var half = Leg / 2;
            foreach (var (from, step, count, corner) in Turned(places, turned))
            {
                XYZ At(double y, double z) => Block.At(from, y, z);
                XYZ[] round = [At(right - half, Top + half), At(right - half, Bottom - half), At(left + half, Bottom - half), At(left + half, Top + half)];
                yield return new(name, Type, Enumerable.Range(2 * corner, 5).Select(i => round[i % 4]).ToArray())
                    { Tie = true, Start = (Hook, null), End = (Hook, null), To = Block.Way(1, 0, 0), Count = count, Step = step };
            }
        }

        /// <summary>
        /// Pins that hold two bars on opposite sides: they hook round both, beside the ties, in the depth where the ties lie too. So there is
        /// as much concrete over them as over the ties when they are no thicker.
        /// </summary>
        /// <param name="at">The height of the bars, or their place across.</param>
        public IEnumerable<Row> Pins(string name, Work work, Args pins, IEnumerable<double> places, bool acrossY, double at, RebarBarType bar)
        {
            var (pin, hook) = (work.Get<RebarBarType>(pins, "type"), work.Get<RebarHookType>(pins, "hook"));
            var (half, over) = (Thick(pin) / 2, at + Beside(pin, bar, Leg, pins));
            foreach (var (from, step, count) in Archi.Revit.Engine.Places.Rows(places))
            {
                XYZ At(double along) => acrossY ? Block.At(from, along, over) : Block.At(from, over, along);
                var (a, b) = acrossY ? (Right - Leg + half, Left + Leg - half) : (Bottom - Leg + half, Top + Leg - half);
                var to = acrossY ? Block.Way(0, 0, -1) : Block.Way(0, -1, 0);
                yield return new(name, pin, At(a), At(b)) { Tie = true, Start = (hook, to), End = (hook, to), To = Block.Way(1, 0, 0), Count = count, Step = step };
            }
        }
    }
}

sealed class RebarColumnJob : RebarFrameJob
{
    public override string Name => "job.rebar_column";
    public override string Title => "Cage of a rectangular or round column: longitudinal bars, stirrups with varying spacing, crossties, starter bars";
    public override string Synonyms => "reinforce a column, column rebar, column ties, column cage, column stirrups, longitudinal column bars, starter bars from column, "
        + "column reinforcement";

    static Field Between(string name, string side) => new(name, Kind.Group,
        $"Bars between the corner ones at each {side} side; in a square column, at the pair of sides that run along its {(side == "long" ? "depth" : "width")}")
        { Optional = true, None = true, Item = [Bar(), new("count", Kind.Number, "How many on one side") { Whole = true, Min = 1, Max = 100 }] };

    public override Field[] Fields =>
    [
        Hosts("Columns"), Covers.Field, Bar("Type of the corner bars of a rectangular column", "corner") with { Optional = true },
        new("around", Kind.Group, "Round column: longitudinal bars in a circle") { Optional = true, Item = [Bar(), new("count", Kind.Number, "How many") { Whole = true, Min = 3, Max = 200 }] },
            Between("between_long", "long"), Between("between_short", "short"), Ties("the column bottom", "its top"),
        new("pins", Kind.Group, "Crossties between opposite intermediate bars, at every stirrup") { Optional = true, None = true,
            Item = [Bar(), TieHook, new("every", Kind.Number, "1: at every intermediate bar, 2: at every other one") { Whole = true, Min = 1, Max = 10, Optional = true, Otherwise = 1 }] },
        Field.Mm("start_mm", "From the column bottom to the start of the longitudinal bars; less than zero: they start below. If not named, by the cover of the bottom face", -10_000) with { Optional = true },
        new("out", Kind.Group, "Starter bars: how far the longitudinal bars stick out above the top of the column, its own, even when a slab or beam has cut it. null: none")
        {
            Optional = true, None = true,
            Item =
            [
                Field.Mm("above_mm", "Above the column top", 1), Field.Mm("stagger_mm", "Corner bars and every second intermediate one go higher still by") with { Optional = true, Otherwise = 0 },
                new("crank", Kind.Group, "Crank inward so that the bars of the next floor can stand alongside. null: straight") { Optional = true, None = true,
                    Item = [Field.Mm("shift_mm", "How far inward", 1), Field.Mm("length_mm", "Over what height: the inclined segment ends at the column top", 1)] },
            ],
        },
        OverHand,
    ];

    protected override IEnumerable<Row> Rows(Work work, Args a, Element host, string at, List<string> also)
    {
        if (host is not FamilyInstance f || host.Category?.BuiltInCategory != BuiltInCategory.OST_StructuralColumns) throw new Refusal("bad_args", $"'{work.Words(host)}' is not a structural column", at);
        var covers = Covers.Of(a, host, at);
        if (Pillar.Of(f, covers) is { } pillar)
        {
            foreach (var row in Round(work, a, pillar, host, also)) yield return row;
            yield break;
        }
        if (a.Has("around") || !a.Has("corner")) throw new Refusal("bad_args", $"'{work.Words(host)}' is rectangular: its longitudinal bars are named corner, between_long, between_short",
            a.Where(a.Has("around") ? "around" : "corner"));
        var own = f.GetTransform();
        var block = Block.Of(host, new Transform(Transform.Identity) { Origin = own.Origin, BasisX = own.BasisZ, BasisY = own.BasisX, BasisZ = own.BasisZ.CrossProduct(own.BasisX) }, covers, at);
        var ties = new Tied(work, a.Group("ties")!, block);
        var corner = work.Get<RebarBarType>(a, "corner");
        var q = ties.Corner(corner);
        var (left, right, top, bottom) = (ties.Left - q, ties.Right + q, ties.Top - q, ties.Bottom + q);
        var tall = block.Height >= block.Width - 0.1;
        // Bars beside faces that look along Y stand in lines along Z, and the other way round.
        var (besideY, besideZ) = tall ? (a.Group("between_long"), a.Group("between_short")) : (a.Group("between_short"), a.Group("between_long"));

        var spots = new List<(double Y, double Z, RebarBarType Type, bool High, double InY, double InZ)>();
        foreach (var y in new[] { right, left }) foreach (var z in new[] { bottom, top }) spots.Add((y, z, corner, true, -Math.Sign(y), 0));
        List<double> Between(Args? group, double from, double to) =>
            group is null ? [] : Enumerable.Range(1, group.Whole("count", 0)).Select(k => from + (to - from) * k / (group.Whole("count", 0) + 1)).ToList();
        var (alongZ, alongY) = (Between(besideY, bottom, top), Between(besideZ, right, left));
        if (besideY is not null)
        {
            var (type, r) = (work.Get<RebarBarType>(besideY, "type"), Thick(work.Get<RebarBarType>(besideY, "type")) / 2);
            foreach (var y in new[] { ties.Right + r, ties.Left - r }) spots.AddRange(alongZ.Select((z, k) => (y, z, type, k % 2 == 1, (double)-Math.Sign(y), 0.0)));
        }
        if (besideZ is not null)
        {
            var (type, r) = (work.Get<RebarBarType>(besideZ, "type"), Thick(work.Get<RebarBarType>(besideZ, "type")) / 2);
            foreach (var z in new[] { ties.Bottom + r, ties.Top - r }) spots.AddRange(alongY.Select((y, k) => (y, z, type, k % 2 == 1, 0.0, (double)-Math.Sign(z))));
        }

        var high = a.Group("out");
        var stagger = high?.Number("stagger_mm") ?? 0;
        var start = a.Has("start_mm") ? a.Number("start_mm") : block.End(Block.Side.Start);
        var peak = block.Length + block.Lost;
        if (high is not null) Under(work, host, spots.Select(s => block.At(peak, s.Y, s.Z)).ToList(), high.Number("above_mm"), also);
        foreach (var group in spots.GroupBy(s => (s.Type.Id, High: s.High && stagger > 0, s.InY, s.InZ)))
        {
            var end = high is null ? block.Length - block.End(Block.Side.End) : peak + high.Number("above_mm") + (group.Key.High ? stagger : 0);
            var beyond = start < 0 || high is not null;
            // Corner bars and those beside the same face make lines along that face.
            var byZ = group.Key.InY != 0;
            foreach (var (u, v, step, count) in Lines(group.Select(s => byZ ? (s.Z, s.Y) : (s.Y, s.Z))))
            {
                var (y, z) = byZ ? (v, u) : (u, v);
                XYZ[] axis = [block.At(start, y, z), block.At(end, y, z)];
                if (high?.Group("crank") is { } crank)
                {
                    var (dy, dz) = (group.Key.InY * crank.Number("shift_mm"), group.Key.InZ * crank.Number("shift_mm"));
                    axis = [axis[0], block.At(peak - crank.Number("length_mm"), y, z), block.At(peak, y + dy, z + dz), block.At(end, y + dy, z + dz)];
                }
                yield return new("longitudinal", group.First().Type, axis) { To = byZ ? block.Way(0, 0, 1) : block.Way(0, 1, 0), Count = count, Step = step, Beyond = beyond };
            }
        }
        foreach (var row in ties.Around("stirrups", ties.Places, ties.Right, ties.Left)) yield return row;

        if (a.Group("pins") is not { } pins) yield break;
        if (alongY.Count + alongZ.Count == 0) throw new Refusal("bad_args", "Crossties hold intermediate bars, and there are none: between_long, between_short", a.Where("pins"));
        var every = pins.Whole("every", 1);
        var beside = (ties.Leg + Thick(work.Get<RebarBarType>(pins, "type"))) / 2;
        // Those across one another go on different sides of a tie, or they would meet in the middle of the column.
        foreach (var z in alongZ.Where((_, k) => k % every == 0))
            foreach (var row in ties.Pins("crossties", work, pins, ties.Places.Select(p => p + beside), true, z, work.Get<RebarBarType>(besideY!, "type"))) yield return row;
        foreach (var y in alongY.Where((_, k) => k % every == 0))
            foreach (var row in ties.Pins("crossties across", work, pins, ties.Places.Select(p => p - beside), false, y, work.Get<RebarBarType>(besideZ!, "type"))) yield return row;
    }

    static IEnumerable<Row> Round(Work work, Args a, Pillar pillar, Element host, List<string> also)
    {
        if (a.Group("around") is not { } around) throw new Refusal("bad_args", "The column is round: its longitudinal bars are named around", a.Where("around"));
        if (new[] { "corner", "between_long", "between_short", "pins" }.FirstOrDefault(a.Has) is { } odd) throw new Refusal("bad_args",
            "The column is round: it has no corner or intermediate bars and no crossties", a.Where(odd));
        var ties = a.Group("ties")!;
        var (type, tie, hook) = (work.Get<RebarBarType>(around, "type"), work.Get<RebarBarType>(ties, "type"), work.Get<RebarHookType>(ties, "hook"));
        var (count, radius, ring) = (around.Whole("count", 0), pillar.Radius - pillar.Cover - Thick(tie) - Thick(type) / 2, pillar.Radius - pillar.Cover - Thick(tie) / 2);
        var (high, start, peak) = (a.Group("out"), a.Has("start_mm") ? a.Number("start_mm") : pillar.Start, pillar.Length + pillar.Lost);
        if (high is not null) Under(work, host, Enumerable.Range(0, count).Select(k => pillar.At(peak, radius, 2 * Math.PI * k / count)).ToList(), high.Number("above_mm"), also);
        for (int k = 0; k < count; k++)
        {
            var angle = 2 * Math.PI * k / count;
            var end = high is null ? pillar.Length - pillar.End : peak + high.Number("above_mm") + (k % 2 == 0 ? high.Number("stagger_mm") : 0);
            XYZ[] axis = [pillar.At(start, radius, angle), pillar.At(end, radius, angle)];
            if (high?.Group("crank") is { } crank)
                axis = [axis[0], pillar.At(peak - crank.Number("length_mm"), radius, angle), pillar.At(peak, radius - crank.Number("shift_mm"), angle),
                    pillar.At(end, radius - crank.Number("shift_mm"), angle)];
            yield return new("longitudinal", type, axis) { Beyond = start < 0 || high is not null };
        }
        // Hooks that go round one bar would need more than a whole turn, and an arc has no more than that: both stand between two bars.
        var (gap, first) = (0.75 * Thick(tie) / ring, Math.PI / count);
        foreach (var (from, step, many, side) in Turned(Placed(ties, pillar.Length, Thick(tie)), ties.Flag("turned")))
            yield return new("stirrups", tie, pillar.At(from, ring, first + side * Math.PI + gap), pillar.At(from, ring, first + side * Math.PI + 2 * Math.PI - gap)) { Tie = true,
                Middle = pillar.At(from, ring, first + side * Math.PI + Math.PI), Start = (hook, null), End = (hook, null), To = pillar.Axes.BasisX, Count = many, Step = step };
    }
}

sealed class RebarBeamJob : RebarFrameJob
{
    public override string Name => "job.rebar_beam";
    public override string Title => "Cage of a rectangular beam: bottom and top main reinforcement in layers, side bars on the sides, stirrups with varying spacing";
    public override string Synonyms => "reinforce a beam, beam rebar, beam stirrups, beam cage, girder reinforcement, top and bottom beam bars, "
        + "beam reinforcement";

    static Field Layers(string name, string title) => new(name, Kind.List, title + ": layers from the face inward")
    {
        Filled = true,
        Item =
        [
            Bar(), new("count", Kind.Number, "How many bars in the layer, evenly across the width") { Whole = true, Min = 1, Max = 100 },
                Field.Mm("gap_mm", "Clear distance to the layer before it that runs in the same place along the length; the first has none", 1) with { Optional = true },
            Field.Mm("from_mm", "Does not stand along the whole length: starts this far from the beam start") with { Optional = true }, Field.Mm("to_mm", "and ends this far from the beam start") with { Optional = true },
        ],
    };

    public override Field[] Fields =>
    [
        Hosts("Beams"), Covers.Field, Layers("bottom", "Bottom reinforcement"), Layers("top", "Top reinforcement"),
        new("side", Kind.Group, "Side bars at the side faces. null: none") { Optional = true, None = true,
            Item = [Bar(), new("count", Kind.Number, "How many at each face, evenly over the height") { Whole = true, Min = 1, Max = 50 }] },
        Ties("the beam start", "its end"),
        new("inner", Kind.Group, "A second stirrup around the middle bars of the bottom layer, at every main one. null: none")
            { Optional = true, None = true, Item = [new("from", Kind.Number, "From which bar of the first bottom layer") { Whole = true, Min = 2, Max = 99 },
                new("to", Kind.Number, "Up to which") { Whole = true, Min = 2, Max = 99 }] },
        new("pins", Kind.Group, "Crossties between the side bars. null: none") { Optional = true, None = true,
            Item = [Bar(), TieHook, Field.Mm("step_mm", "Spacing along the length: a crosstie goes by the nearest stirrup", 10)] },
        Field.Ref<RebarHookType>("hook", "Hooks at the ends of the bars that run the whole length: bottom ones bent up, top ones down. null: none",
            h => ((RebarHookType)h).Style == RebarStyle.Standard) with { Optional = true, None = true },
        Field.Mm("start_mm", "From the beam start to the start of the bars; less than zero: they go into the support. If not named, by the cover of the end face", -10_000) with { Optional = true },
        Field.Mm("end_mm", "The same at the beam end", -10_000) with { Optional = true }, OverHand,
    ];

    protected override IEnumerable<Row> Rows(Work work, Args a, Element host, string at, List<string> also)
    {
        if (host is not FamilyInstance f || host.Category?.BuiltInCategory != BuiltInCategory.OST_StructuralFraming) throw new Refusal("bad_args", $"'{work.Words(host)}' is not a beam", at);
        var own = f.GetTransform();
        var block = Block.Of(host, new Transform(Transform.Identity) { Origin = own.Origin, BasisX = own.BasisX, BasisY = own.BasisZ.CrossProduct(own.BasisX), BasisZ = own.BasisZ }, Covers.Of(a, host, at), at);
        var ties = new Tied(work, a.Group("ties")!, block);
        var (start, end) = (a.Has("start_mm") ? a.Number("start_mm") : block.End(Block.Side.Start), block.Length - (a.Has("end_mm") ? a.Number("end_mm") : block.End(Block.Side.End)));
        var hook = a.Has("hook") ? work.Get<RebarHookType>(a, "hook") : null;
        var beyond = start < 0 || end > block.Length;
        var layers = new[] { "bottom", "top" }.SelectMany(a.List).ToList();
        var stops = new[] { (Name: "start_mm", Own: "from_mm", Side: Block.Side.Start, Words: "start"), (Name: "end_mm", Own: "to_mm", Side: Block.Side.End, Words: "end") }
            .Where(e => !a.Has(e.Name) && !block.Shows(e.Side) && layers.Any(l => !l.Has(e.Own))).ToList();
        if (stops.Count > 0) also.Add($"'{work.Words(host)}': at the {string.Join(" and ", stops.Select(e => e.Words))} of the beam the longitudinal bars stop at the support face and do not go into it. "
            + $"To make them go in, set {string.Join(" and ", stops.Select(e => e.Name))} less than zero");
        // The middle of the first layer below and above, and where its bars stand across.
        var (ends, first) = (new double[2], new List<double>());
        // Hooks of two layers would meet in one place, so those of each next layer stand behind those before them.
        var behind = 0.0;
        for (int side = 0; side < 2; side++)
        {
            var up = side == 0 ? 1 : -1;
            var laid = new List<(double At, double Half, double From, double To)>();
            foreach (var (layer, n) in a.List(side == 0 ? "bottom" : "top").Select((l, n) => (l, n)))
            {
                var (type, count) = (work.Get<RebarBarType>(layer, "type"), layer.Whole("count", 0));
                var r = Thick(type) / 2;
                var part = layer.Has("from_mm") || layer.Has("to_mm");
                var (from, to) = (layer.Has("from_mm") ? layer.Number("from_mm") : start, layer.Has("to_mm") ? layer.Number("to_mm") : end);
                if (to - from < 1) throw new Refusal("bad_args", "The bar ends before it starts", layer.Where("to_mm"));
                // Bars over one support do not lie on those over another: only what goes along the same length is before this layer.
                var before = laid.Where(l => Math.Min(to, l.To) - Math.Max(from, l.From) > 0).OrderBy(l => up * l.At + l.Half).ToList();
                if (n == 0 && layer.Has("gap_mm")) throw new Refusal("bad_args", "The first layer lies on the stirrups: there is no clear distance to it", layer.Where("gap_mm"));
                if (before.Count > 0 && !layer.Has("gap_mm")) throw new Refusal("bad_args", "The clear distance to the layer before this one is not named", layer.Where("gap_mm"));
                // In the corners of the ties bars stand off as the bend lets them; a layer above lies between straight legs.
                var q = before.Count == 0 ? ties.Corner(type) : r;
                var at0 = before.Count == 0 ? side == 0 ? ties.Bottom + q : ties.Top - q : before[^1].At + up * (before[^1].Half + layer.Number("gap_mm") + r);
                if (n == 0) ends[side] = at0;
                laid.Add((at0, r, from, to));
                var (right, left) = (ties.Right + q, ties.Left - q);
                var step = count > 1 ? (left - right) / (count - 1) : 0;
                if (count > 1 && step < 2 * r) throw new Refusal("bad_args", $"{count} bars {type.Name} do not fit into the beam width", layer.Where("count"));
                if (side == 0 && n == 0) first = Enumerable.Range(0, count).Select(k => count > 1 ? right + k * step : 0).ToList();
                var bent = part ? null : hook;
                // The outside of a hook goes as far as a straight bar would, and a bar without one begins behind the hooks of the others, clear of them.
                if (bent is not null) (from, to, behind) = (from + behind + r, to - behind - r, behind + 2 * r);
                else if (behind > 0) (from, to) = (layer.Has("from_mm") ? from : from + behind + r, layer.Has("to_mm") ? to : to - behind - r);
                var bend = bent is null ? ((RebarHookType, XYZ?)?)null : (bent, block.Way(0, 0, up));
                yield return new(side == 0 ? "bottom" : "top", type, block.At(from, count > 1 ? right : 0, at0), block.At(to, count > 1 ? right : 0, at0)) { Start = bend, End = bend,
                    To = block.Way(0, 1, 0), Count = count, Step = step, Beyond = beyond && !part };
            }
        }
        foreach (var row in ties.Around("stirrups", ties.Places, ties.Right, ties.Left)) yield return row;

        if (a.Group("inner") is { } inner)
        {
            var (i, j) = (inner.Whole("from", 0), inner.Whole("to", 0));
            if (i >= j || j >= first.Count) throw new Refusal("bad_args", $"The second stirrup encloses the middle bars: from is less than to, and to is less than {first.Count}", inner.Where("to"));
            var q = ties.Corner(work.Get<RebarBarType>(a.List("bottom")[0], "type"));
            foreach (var row in ties.Around("inner stirrups", ties.Places.Select(p => p + ties.Leg), first[i - 1] - q, first[j - 1] + q)) yield return row;
        }
        if (a.Group("side") is not { } sides)
        {
            if (a.Has("pins")) throw new Refusal("bad_args", "Crossties hold side bars, and there are none: side", a.Where("pins"));
            yield break;
        }
        var (bar, many) = (work.Get<RebarBarType>(sides, "type"), sides.Whole("count", 0));
        var rise = (ends[1] - ends[0]) / (many + 1);
        foreach (var y in new[] { ties.Right + Thick(bar) / 2, ties.Left - Thick(bar) / 2 })
            yield return new("side", bar, block.At(start + behind, y, ends[0] + rise), block.At(end - behind, y, ends[0] + rise)) { To = block.Way(0, 0, 1), Count = many,
                Step = many > 1 ? rise : 0, Beyond = beyond };
        if (a.Group("pins") is not { } pins) yield break;
        var pin = work.Get<RebarBarType>(pins, "type");
        var span = (From: ties.Places[0], To: ties.Places[^1]);
        // Beside a tie, on the side where the second tie is not, and clear of the hooks at the ends of the beam.
        var near = Enumerable.Range(0, (int)((span.To - span.From) / pins.Number("step_mm") + 1e-6) + 1).Select(k => span.From + k * pins.Number("step_mm")).Select(x =>
            ties.Places.MinBy(p => Math.Abs(p - x))).Distinct()
            .Select(p => p - (ties.Leg + Thick(pin)) / 2).Where(p => p - Thick(pin) / 2 >= start + behind && p + Thick(pin) / 2 <= end - behind).ToList();
        for (int k = 1; k <= many; k++)
            foreach (var row in ties.Pins("crossties", work, pins, near, true, ends[0] + k * rise, bar)) yield return row;
    }
}
