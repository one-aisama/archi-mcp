using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>
/// The bars of one element once more in others. In one of the same shape every row stands as in the first; in a longer or shorter one rows keep their step and bars their distances
/// from the ends; in one of another section, their distances from the sides. What cannot be told so is refused. Asked again, it carries over what has changed in the first element.
/// </summary>
sealed class RebarSpread : Job
{
    public override string Name => "rebar.spread";
    public override string Title => "Repeat the reinforcement of an element in others: identical, of another length or height, of another cross section (corner bars and stirrups). A repeat carries over the edits of the first element";
    public override string Synonyms => "copy reinforcement, copy rebar to other columns, multiply reinforcement, same reinforcement in other columns, repeat the cage, carry over rebar edits, "
        + "propagate rebar";
    public override Field[] Fields => [.. Spreading.Fields, OverHand];

    /// <summary>With a row: the element it was taken from.</summary>
    const string Key = "spread_from";

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        var (from, bars, to) = Spreading.Of(work, a);
        JobStep Step(string command, JsonObject values)
        {
            if (a.Flag("over_hand_changes")) values["over_hand_changes"] = true;
            return new(command, values);
        }
        JsonArray Texts(IEnumerable<Element> all) => new(all.Select(e => (JsonNode)e.UniqueId).ToArray());
        if (a.Has("faces"))
        {
            var asked = new JsonObject { ["from"] = from.UniqueId, ["to"] = Texts(to), ["faces"] = a.Json["faces"]!.DeepClone() };
            if (a.Has("only")) asked["only"] = Texts(bars);
            yield return Step("rebar.spread_as_is", asked);
            yield break;
        }
        if (!a.Has("only") && Cage.Of(from).Any(e => e is not Rebar)) also.Add($"Area reinforcement and fabric sheets of '{work.Words(from)}' are not repeated this way: they are placed anew (rebar_area.create, fabric_area.create)");
        var (model, call) = (new Box(from), Note.Call(work, from));
        var all = to.Select((host, i) => (Host: host, Fit: new Fit(work, model, new(host), bars, $"{a.Where("to")}[{i}]"), Names: bars.ToDictionary(b => b.Id, b => Spreading.Called(work, b, from, host)))).ToList();
        Rebar? Twin(Dictionary<ElementId, string> names, Rebar bar) => work.ById(names[bar.Id]) as Rebar;

        // Rows that the first element has no more: those of the same job, and those that were taken from it before.
        if (!a.Has("only"))
            foreach (var (host, _, names) in all)
            {
                var first = work.NameOf(host) + "/";
                var groups = names.Values.Select(n => n[first.Length..]).Where(n => n.Contains('/')).Select(n => first + n[..(n.IndexOf('/') + 1)]).ToHashSet();
                var left = Cage.Of(host).OfType<Rebar>().Where(r => Note.Read(r)?[Key]?.ToString() == call || work.IdOf(r) is { } id && groups.Any(g => id.StartsWith(g, StringComparison.Ordinal)))
                    .Where(r => work.IdOf(r) is not { } id || !names.ContainsValue(id)).Select(r => work.NameOf(r)).ToList();
                foreach (var old in left) yield return Step("element.delete", new() { ["id"] = old });
            }
        // What no points can tell cannot be changed, only repeated anew.
        var odd = bars.Where(b => Fit.Told(work, b) is null).ToList();
        foreach (var twin in all.Where(t => t.Fit.Exact).SelectMany(t => odd.Select(b => (Of: b, Twin: Twin(t.Names, b), t.Fit))).Where(p => p.Twin is not null && !p.Fit.Stands(p.Of, p.Twin)).Select(p => work.NameOf(p.Twin!)).ToList())
            yield return Step("element.delete", new() { ["id"] = twin });
        // Into elements of the same sizes Revit puts them all at once.
        foreach (var alike in all.Where(t => t.Fit.Exact).GroupBy(t => string.Join(' ', bars.Where(b => Twin(t.Names, b) is null).Select(b => b.Id))).Where(g => g.Key.Length > 0).Select(g => g.ToList()).ToList())
            yield return Step("rebar.spread_as_is", new() { ["from"] = from.UniqueId, ["only"] = Texts(bars.Where(b => Twin(alike[0].Names, b) is null)), ["to"] = Texts(alike.Select(t => t.Host)) });

        foreach (var (host, fit, names) in all)
            foreach (var bar in bars)
            {
                var twin = Twin(names, bar);
                if (fit.Exact && twin is not null && fit.Stands(bar, twin)) continue;
                var values = fit.Put(bar);
                (values["id"], values["host"]) = (names[bar.Id], host.UniqueId);
                // For a new row nothing is the same as not named; in one that is there it takes away.
                if (twin is null) foreach (var none in values.Where(v => v.Value is null).Select(v => v.Key).ToList()) values.Remove(none);
                yield return twin is null ? new("rebar.create", values) : Step("rebar.change", values);
            }
        if (all.SelectMany(t => bars.Select(b => Twin(t.Names, b))).OfType<Rebar>().Where(r => Note.Read(r)?[Key]?.ToString() != call).ToList() is { Count: > 0 } fresh)
            work.Transact.Do<object?>("Archi: where the reinforcement was repeated from", a.At, () =>
            {
                foreach (var r in fresh)
                {
                    var note = Note.Read(r) ?? [];
                    note[Key] = call;
                    Note.Write(r, note);
                }
                return null;
            });

        var read = new Dictionary<ElementId, Cage.Row>();
        yield return new(new JsonObject
        {
            ["elements"] = new JsonArray(all.Select(t =>
            {
                var (made, cage) = (bars.Select(b => Twin(t.Names, b)).OfType<Rebar>().ToList(), new Cage(t.Host, read: read));
                var faults = cage.Bare().Concat(cage.Tight()).Concat(cage.Loose()).ToList();
                var row = new JsonObject { ["to"] = work.NameOf(t.Host), ["rows"] = made.Count, ["bars"] = made.Sum(r => r.Quantity), ["fitted"] = t.Fit.Sizes, ["faults"] = faults.Count };
                if (faults.Count > 0) row["some_faults"] = new JsonArray(faults.Take(10).Select(f => (JsonNode)Cage.Told(work, f)).ToArray());
                return (JsonNode)row;
            }).ToArray()),
        });
    }

    /// <summary>A concrete element as a box in its own axes, feet.</summary>
    sealed class Box
    {
        public Element Of { get; }
        public Transform Axes { get; }
        /// <summary>Its corners. Along a column or a beam they are where it really ends: a slab cuts the head of a column off.</summary>
        public double[] Low { get; }
        public double[] High { get; }
        /// <summary>The size of the whole shape, before anything cuts it, and how much concrete there is in it.</summary>
        public double[] Whole { get; }
        public double Volume { get; }
        /// <summary>The axis that a column or a beam goes along: its bars keep their number across it, its ties their step along it.</summary>
        public int? Main { get; }
        /// <summary>The axis across a wall, a slab or a pad: its bars lie at one of the two faces.</summary>
        public int? Thin { get; }

        public Box(Element e)
        {
            (Of, Axes) = (e, RebarKind.Frame(e) ?? Transform.Identity);
            var whole = e is FamilyInstance f ? Block.Whole(f) : Plan.Bodies(e).ToList();
            if (whole.Count == 0) throw new Refusal("not_supported", $"'{e.Name}' has no solid to lay the bars out by");
            Main = e is not FamilyInstance { StructuralType: var type } ? null : type switch { StructuralType.Column => 2, StructuralType.Beam or StructuralType.Brace => 0, _ => null };
            Thin = Main is not null ? null : e is Wall ? 1 : 2;
            var (low, high) = Reach(whole);
            (Whole, Volume) = (Enumerable.Range(0, 3).Select(k => high[k] - low[k]).ToArray(), whole.Sum(s => s.Volume));
            if (Main is { } main && Plan.Bodies(e).ToList() is { Count: > 0 } left && Reach(left) is var real) (low[main], high[main]) = (real.Low[main], real.High[main]);
            (Low, High) = (low, high);
        }

        (double[] Low, double[] High) Reach(List<Solid> solids)
        {
            var back = Axes.Inverse;
            var points = solids.SelectMany(s => s.Edges.Cast<Edge>()).SelectMany(e => e.Tessellate()).Select(p => back.OfPoint(p)).ToList();
            return (Enumerable.Range(0, 3).Select(k => points.Min(p => p[k])).ToArray(), Enumerable.Range(0, 3).Select(k => points.Max(p => p[k])).ToArray());
        }

        public double Size(int k) => High[k] - Low[k];
        public bool IsBox => Math.Abs(Volume / (Whole[0] * Whole[1] * Whole[2]) - 1) < 1e-3;
        /// <summary>A point of the model from its low corner, in its own axes, and back.</summary>
        public double[] In(XYZ p)
        {
            var q = Axes.Inverse.OfPoint(p);
            return [q.X - Low[0], q.Y - Low[1], q.Z - Low[2]];
        }
        public XYZ Out(double[] p) => Axes.OfPoint(new(p[0] + Low[0], p[1] + Low[1], p[2] + Low[2]));
        public string Words => string.Join("×", Enumerable.Range(0, 3).OrderBy(k => k == Main || k == Thin).Select(k => $"{Size(k).Mm():0.#}"));
    }

    /// <summary>How a place in one element goes over to another.</summary>
    sealed class Fit
    {
        const double Mm = 1 / 304.8;

        /// <summary>A row in the axes of its element, from its low corner.</summary>
        /// <param name="To">The axis it goes along, and which way.</param>
        /// <param name="Step">Between bars, as they stand.</param>
        sealed record Laid(Rebar Of, JsonObject Values, List<double[]> Points, bool Arc, (int Axis, int Sign)? To, double Length, double Step)
        {
            public double From(int k) => To is { Sign: < 0 } ? Points[0][k] - Length : Points[0][k];
            public double Till(int k) => From(k) + Length;
        }

        readonly Work work;
        readonly Box one, other;
        readonly string at;
        /// <summary>By how much the other one is larger, by its axes; what is less than a millimetre is nothing.</summary>
        readonly double[] grows;
        readonly Dictionary<ElementId, Laid> rows = [];
        /// <summary>For axes that rows keep their step along: where the element is drawn longer, or a piece is taken out of it.</summary>
        readonly double[] cuts = new double[3];
        /// <summary>For the axes across a column or a beam: how far from a side its outer bars are. What is nearer goes with that side.</summary>
        readonly (double Low, double High)[] edges = new (double, double)[3];

        public Fit(Work work, Box one, Box other, List<Rebar> bars, string at)
        {
            (this.work, this.one, this.other, this.at) = (work, one, other, at);
            grows = Enumerable.Range(0, 3).Select(k => other.Size(k) - one.Size(k)).Select(d => Math.Abs(d) < Mm ? 0 : d).ToArray();
            var differ = Enumerable.Range(0, 3).Where(k => grows[k] != 0).ToList();
            var alike = one.Main == other.Main && one.Thin == other.Thin;
            if (Exact)
            {
                if (!alike || Math.Abs(one.Volume / other.Volume - 1) > 0.05) throw No("it is of another shape");
                return;
            }
            // Another length alone: the section is the same all along, whatever it is. Otherwise only boxes can be told by their sizes.
            var section = differ.Count == 1 && differ[0] != one.Thin && (one.Main is null || differ[0] == one.Main) && Math.Abs(one.Volume / one.Whole[differ[0]] / (other.Volume / other.Whole[differ[0]]) - 1) < 1e-3;
            if (!alike || !section && !(one.IsBox && other.IsBox)) throw No("it is of another shape");
            foreach (var bar in bars) rows[bar.Id] = Lay(bar) ?? throw No($"set '{work.Words(bar)}' cannot be described by points: it is free form or made of bars of different lengths");
            foreach (var k in differ)
                if (k == one.Main || one.Main is null && k != one.Thin) cuts[k] = Cut(k);
                else if (one.Main is { } main)
                {
                    if (rows.Values.Any(r => r.Arc)) throw No("the bars in it are bent along an arc");
                    var along = rows.Values.Where(r => r.To?.Axis != main && r.Points.Zip(r.Points.Skip(1)).Any(p => Runs(p.First, p.Second, main))).ToList();
                    var (low, high) = along.Count > 0 ? (along.Min(r => r.Points.Min(p => Math.Min(p[k], r.To?.Axis == k ? r.From(k) : p[k]))), along.Max(r => r.Points.Max(p => Math.Max(p[k], r.To?.Axis == k ? r.Till(k) : p[k]))))
                        : (one.Size(k) / 4, one.Size(k) * 3 / 4);
                    edges[k] = (low + Mm, high - Mm);
                }
        }

        /// <summary>The element has the same sizes, so every bar has its place there.</summary>
        public bool Exact => grows.All(d => d == 0);
        public JsonNode? Sizes => Exact ? null : $"{one.Words} → {other.Words}";

        Refusal No(string why) => new("not_supported", $"'{work.Words(one.Of)}' ({one.Words} mm) and '{work.Words(other.Of)}' ({other.Words} mm) are different, and the reinforcement of the first cannot be fitted to the second: {why}. "
            + $"Reinforce it with the ready job {Job}: it lays out bars by the sizes of each element", at);
        string Job => one.Main switch { 2 => "job.rebar_column", 0 => "job.rebar_beam", _ => one.Of is Wall ? "job.rebar_wall" : one.Of is Floor ? "job.rebar_slab" : one.Of is FamilyInstance ? "job.rebar_footing" : "job.rebar_*" };

        static XYZ Vector(JsonNode p) => new(p[0]!.GetValue<double>(), p[1]!.GetValue<double>(), p[2]!.GetValue<double>());
        static JsonArray Place(XYZ p) => new(Wire.Tidy(p.X.Mm()), Wire.Tidy(p.Y.Mm()), Wire.Tidy(p.Z.Mm()));
        static bool Runs(double[] p, double[] q, int k) => Enumerable.Range(0, 3).All(i => i == k ? Math.Abs(p[i] - q[i]) > Mm : Math.Abs(p[i] - q[i]) < 0.1 * Mm);

        /// <summary>What a row is asked by, or null when points cannot tell it.</summary>
        public static JsonObject? Told(Work work, Rebar r)
        {
            var read = JsonNode.Parse(ElementKind.Of("rebar").Read(work, r).ToJsonString())!.AsObject();
            if (read["points_mm"] is not JsonArray || read["row"] is JsonValue) return null;
            var o = new JsonObject(new[] { "type", "as", "shape", "points_mm", "arc_mm", "start_hook", "end_hook", "start_end", "end_end", "row" }.Select(n => KeyValuePair.Create(n, read[n]?.DeepClone())));
            foreach (var hook in new[] { "start_hook", "end_hook" }) if (o[hook] is JsonObject h && h["to"] is null) h.Remove("to");
            (o["beyond"], o["less_cover_mm"]) = (read["beyond"]?.DeepClone() ?? false, read["less_cover_mm"]?.DeepClone() ?? 0);
            return o;
        }

        Laid? Lay(Rebar r)
        {
            if (Told(work, r) is not { } values) return null;
            var points = values["points_mm"]!.AsArray().Concat(values["arc_mm"] is { } arc ? [arc] : []).Select(p => one.In(Vector(p!) * Mm)).ToList();
            (int, int)? to = null;
            double length = 0, step = 0;
            if (values["row"] is JsonObject row)
            {
                var way = one.Axes.Inverse.OfVector(Vector(row["to"]!));
                var axis = Enumerable.Range(0, 3).MaxBy(k => Math.Abs(way[k]));
                if (Math.Abs(way[axis]) < 0.9999) throw No($"set '{work.Words(r)}' runs at a slant");
                to = (axis, Math.Sign(way[axis]));
                length = row["length_mm"] is { } told ? told.GetValue<double>().Ft() : (row["count"]!.GetValue<double>() - 1) * row["step_mm"]!.GetValue<double>().Ft();
                step = length / Math.Max(1, r.NumberOfBarPositions - 1);
            }
            return new(r, values, points, values["arc_mm"] is not null, to, length, step);
        }

        /// <summary>
        /// Where along this axis a piece is put in or taken out: in the middle of a row that goes along it, best of all of the sparsest one. No bar may bend or end
        /// inside of it, and where rows of a kind have an even step there has to be one of them to go on.
        /// </summary>
        double Cut(int k)
        {
            var (grow, taken) = (grows[k], Math.Max(0, -grows[k]));
            var ways = rows.Values.Where(r => r.To?.Axis == k).ToList();
            var tried = ways.Where(r => r.Length > taken + 2 * Mm).OrderByDescending(r => Math.Round(r.Step / Mm)).ThenBy(r => Math.Abs(r.From(k) + r.Length / 2 - one.Size(k) / 2)).Select(r => r.From(k) + (r.Length - taken) / 2)
                .Append((one.Size(k) - taken) / 2).ToList();
            foreach (var cut in tried)
            {
                bool Inside(double u) => u > cut - 0.1 * Mm && u < cut + taken + 0.1 * Mm;
                bool Crossed(double p, double q) => Math.Min(p, q) < cut + taken && Math.Max(p, q) > cut;
                var whole = rows.Values.All(r => r.To?.Axis == k ? !Inside(r.From(k)) && !Inside(r.Till(k))
                    : !r.Points.Any(p => Inside(p[k])) && !(r.Arc && Crossed(r.Points.Min(p => p[k]), r.Points.Max(p => p[k]))) && r.Points.Zip(r.Points.Skip(1)).All(p => !Crossed(p.First[k], p.Second[k]) || Runs(p.First, p.Second, k)));
                if (!whole) continue;
                // Rows that differ only in where they stand along the axis are one kind: without one of them across the cut a hole would be left between them.
                string Kind(Laid r) => string.Join(' ', r.Points.SelectMany(p => p.Where((_, i) => i != k)).Select(u => Math.Round(u / Mm)).Prepend(r.Of.GetTypeId().Value));
                var hole = ways.GroupBy(Kind).Any(g => !g.Any(r => Crossed(r.From(k), r.Till(k))) && g.Select(r => r.Till(k)).Where(u => u <= cut).DefaultIfEmpty(double.NaN).Max() is var before
                    && g.Select(r => r.From(k)).Where(u => u >= cut + taken).DefaultIfEmpty(double.NaN).Min() is var after && after - before <= g.Max(r => r.Step) + Mm);
                if (!hole) return cut;
            }
            throw No(grow > 0 ? "there is no set that can be extended with the same spacing" : "there is no set that can be shortened: bends and bar ends are where the element is shorter");
        }

        double Over(int k, double u, Laid row)
        {
            if (grows[k] == 0) return u;
            if (k == one.Main || one.Main is null && k != one.Thin) return u > cuts[k] ? u + grows[k] : u;
            if (Math.Abs(u - one.Size(k) / 2) < Mm) return other.Size(k) / 2;
            if (k == one.Thin) return u < one.Size(k) / 2 ? u : u + grows[k];
            return u <= edges[k].Low ? u : u >= edges[k].High ? u + grows[k]
                : throw No($"the bars of set '{work.Words(row.Of)}' are not in the corners, and where they should be with other sides cannot be told from the first one");
        }

        XYZ Turned(XYZ way) => other.Axes.OfVector(one.Axes.Inverse.OfVector(way));

        /// <summary>The values of a row for the other element.</summary>
        public JsonObject Put(Rebar bar)
        {
            var row = Exact ? Lay(bar) ?? throw new Refusal("revit_refused", $"Revit repeated '{work.Words(bar)}' in '{work.Words(other.Of)}' at the wrong place, and such a set cannot be described by points", at) : rows[bar.Id];
            var values = row.Values.DeepClone().AsObject();
            var points = row.Points.Select(p => p.Select((u, k) => Over(k, u, row)).ToArray()).ToList();
            var many = values["points_mm"]!.AsArray().Count;
            values["points_mm"] = new JsonArray(points.Take(many).Select(p => (JsonNode)Place(other.Out(p))).ToArray());
            if (row.Arc) values["arc_mm"] = Place(other.Out(points[many]));
            JsonArray Way(JsonNode to)
            {
                var way = Turned(Vector(to));
                return new(Math.Round(way.X, 9) + 0.0, Math.Round(way.Y, 9) + 0.0, Math.Round(way.Z, 9) + 0.0);
            }
            foreach (var hook in new[] { "start_hook", "end_hook" }) if (values[hook] is JsonObject h && h["to"] is { } to) h["to"] = Way(to);
            if (values["row"] is not JsonObject laid || row.To is not var (axis, sign)) return values;
            laid["to"] = Way(laid["to"]!);
            var length = sign * (Over(axis, row.Points[0][axis] + sign * row.Length, row) - points[0][axis]);
            if (Math.Abs(length - row.Length) < 0.1 * Mm) return values;
            if (laid["without"] is JsonArray { Count: > 0 }) throw No($"set '{work.Words(row.Of)}' lacks some of its bars");
            if (length < 2 * Mm) throw No($"no room is left for set '{work.Words(row.Of)}'");
            var length_mm = Wire.Tidy(length.Mm());
            if (axis == one.Main || one.Main is null && axis != one.Thin)
            {
                // Along the element the step matters, not the number.
                if (laid["rule"]!.ToString() != "clear_length") (laid["rule"], laid["step_mm"]) = ("step_length", laid["rule"]!.ToString() == "count_length" ? Wire.Tidy(row.Step.Mm()) : laid["step_mm"]!.DeepClone());
                laid["length_mm"] = length_mm;
                laid.Remove("count");
            }
            else if (laid["rule"]!.ToString() == "count_step") laid["step_mm"] = Wire.Tidy(length_mm / (laid["count"]!.GetValue<double>() - 1));
            else laid["length_mm"] = length_mm;
            return values;
        }

        /// <summary>The bars of a row in an element of the same shape stand as those of the first one.</summary>
        public bool Stands(Rebar source, Rebar twin)
        {
            if (source.GetTypeId() != twin.GetTypeId() || source.Quantity != twin.Quantity || Beyond(source) != Beyond(twin)) return false;
            var (asked, now) = (Rod.In(source).Select(r => r.Axis.Select(p => other.Out(one.In(new(p.X, p.Y, p.Z)))).ToArray()).ToList(), Rod.In(twin).Select(r => r.Axis.Select(p => new XYZ(p.X, p.Y, p.Z)).ToArray()).ToList());
            static bool Same(XYZ[] p, IEnumerable<XYZ> q) => p.Zip(q).All(x => x.First.DistanceTo(x.Second) < Mm);
            return asked.Count == now.Count && asked.All(p => now.Any(q => p.Length == q.Length && (Same(p, q) || Same(p, q.Reverse()))));
        }
        static string? Beyond(Rebar r) => Note.Read(r) is { } note ? $"{note["beyond"]?.ToJsonString() ?? "false"} {note["less_cover_mm"]?.ToJsonString() ?? "0"}" : "false 0";
    }
}
