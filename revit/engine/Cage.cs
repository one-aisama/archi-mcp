using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>All the reinforcement of one concrete element, whoever made it: how its bars lie and what they weigh.</summary>
/// <param name="only">Not all of it but these elements.</param>
/// <param name="read">Rows read before, for whoever looks at many elements: each of them needs the bars of its neighbours too.</param>
/// <param name="cast">The same of the concrete: to read a slab with many holes takes longer than to prove a row in it.</param>
sealed class Cage(Element host, IEnumerable<Element>? only = null, Dictionary<ElementId, Cage.Row>? read = null, Dictionary<ElementId, Concrete>? cast = null)
{
    /// <summary>One element of Revit with its bars: a row, a layer of an area or path system, a sheet of fabric.</summary>
    /// <param name="Metres">The length of all its bars; of fabric, of all its wires.</param>
    /// <param name="Mass">Null when the type does not tell what the steel weighs.</param>
    public sealed record Row(Element Of, List<Rod> Rods, double Metres, double? Mass)
    {
        /// <summary>The corners of the box that all its bars lie in.</summary>
        public Spot Low { get; } = Corner(Rods, -1);
        public Spot High { get; } = Corner(Rods, 1);

        static Spot Corner(List<Rod> rods, int side)
        {
            double Far(Func<Spot, double> along) => side * rods.SelectMany(r => r.Axis.Select(p => side * along(p) + r.Radius)).DefaultIfEmpty(0).Max();
            return new(Far(p => p.X), Far(p => p.Y), Far(p => p.Z));
        }

        public bool Near(Row other, double within) =>
            Low.X - within <= other.High.X && other.Low.X - within <= High.X && Low.Y - within <= other.High.Y && other.Low.Y - within <= High.Y && Low.Z - within <= other.High.Z
                && other.Low.Z - within <= High.Z;
    }

    public static Row Read(Element e, Dictionary<ElementId, Row>? read)
    {
        if (read is not null && read.TryGetValue(e.Id, out var known)) return known;
        var row = new Row(e, Rod.In(e).ToList(), Metres(e), Mass(e));
        if (read is not null) read[e.Id] = row;
        return row;
    }

    public Element Host => host;
    public List<Row> Rows { get; } = (only ?? Of(host)).Select(e => Read(e, read)).ToList();
    Concrete? concrete;
    public Concrete Concrete => concrete ??= cast is null ? new(host) : cast.TryGetValue(host.Id, out var known) ? known : cast[host.Id] = new(host);

    /// <summary>Of the concrete alone: Revit counts plaster and insulation in.</summary>
    public double Volume => (CoreLayer.Of(host)?.Share ?? 1) * UnitUtils.ConvertFromInternalUnits(host.get_Parameter(BuiltInParameter.HOST_VOLUME_COMPUTED)?.AsDouble() is > 0 and var told ? told
        : Plan.Bodies(host).Sum(s => s.Volume), UnitTypeId.CubicMeters);
    public double? Kilogrammes => Rows.Any(r => r.Mass is null) ? null : Rows.Sum(r => r.Mass);

    /// <summary>Everything in it that has bars of its own; a system is told by its layers.</summary>
    public static List<Element> Of(Element host)
    {
        if (RebarHostData.GetRebarHostData(host) is not { } data) return [];
        IEnumerable<Element> all = [.. data.GetRebarsInHost(), .. data.GetFabricSheetsInHost()];
        IEnumerable<ElementId> parts = [.. data.GetAreaReinforcementsInHost().SelectMany(a => a.GetRebarInSystemIds()), .. data.GetPathReinforcementsInHost().SelectMany(p => p.GetRebarInSystemIds()),
            .. data.GetFabricAreasInHost().SelectMany(f => f.GetFabricSheetElementIds())];
        return all.Concat(parts.Select(host.Document.GetElement)).Where(e => e is not null).DistinctBy(e => e.Id).ToList();
    }

    /// <summary>Everything that has bars of its own, in a whole model.</summary>
    public static ElementFilter Bars => new LogicalOrFilter([new ElementClassFilter(typeof(Rebar)), new ElementClassFilter(typeof(RebarInSystem)), new ElementClassFilter(typeof(FabricSheet))]);

    /// <summary>The concrete element that such a thing belongs to.</summary>
    public static ElementId HostOf(Element bars) => bars switch { Rebar r => r.GetHostId(), RebarInSystem s => s.GetHostId(), FabricSheet f => f.HostId, _ => ElementId.InvalidElementId };

    static double Metres(Element e) => e switch
    {
        Rebar r => r.TotalLength.Mm() / 1000,
        RebarInSystem s => s.TotalLength.Mm() / 1000,
        FabricSheet f => f.GetWireCenterlines().Sum(c => c.Length).Mm() / 1000,
        _ => 0,
    };

    public static double? Mass(Element e) => e switch
    {
        // The mass of a type of fabric is entered by hand, and a new one weighs nothing.
        FabricSheet f => f.CutSheetMass > 0 ? UnitUtils.ConvertFromInternalUnits(f.CutSheetMass, UnitTypeId.Kilograms) : null,
        _ => e.Document.GetElement(e.GetTypeId()) is RebarBarType type && Weight.PerMetre(type) is { } kg ? kg * Metres(e) : null,
    };

    /// <summary>What is wrong with one of its bars.</summary>
    /// <param name="Away">Where the row lies when it has nothing in its own element.</param>
    /// <param name="Corners">In how many corners of a tie it is so.</param>
    public sealed record Fault(string What, Row Row, int Bar, double Millimetres, string? Face = null, double? Asked = null, Row? With = null, int? Other = null, Elsewhere? Away = null, int Corners = 0);

    /// <summary>Bars that whoever made them has told to go out of the concrete.</summary>
    public static bool IsBeyond(Element e) => e is Rebar && Note.Read(e)?["beyond"]?.GetValue<bool>() == true;

    /// <summary>
    /// Rows that lie wholly outside of their element, bars with less concrete over them than their face is given, bars out of the concrete. Of a row only the worst
    /// bar is told.
    /// </summary>
    public IEnumerable<Fault> Bare()
    {
        foreach (var row in Rows.Where(r => r.Rods.Count > 0))
        {
            var beyond = IsBeyond(row.Of);
            // A net of a slab goes on through beams and columns that cut it: rows that fit into one of them are in their place there. Bars in no concrete at all are told below.
            if (Concrete.Away(row.Rods.Select(r => r.Curves)) is { } away && !(away.Cut && host is Floor) && (away.In.Count > 0 || beyond)) yield return new("not_in_host", row, row.Rods[0].Number, 0, Away: away);
            var allowed = row.Of is Rebar ? Note.Read(row.Of)?["less_cover_mm"]?.GetValue<double>() ?? 0 : 0;
            if (row.Rods.Select(r => (Rod: r, Cover: Concrete.Of(r, beyond))).MaxBy(c => c.Cover.Lacks) is var worst && worst.Cover.Lacks.Mm() > allowed + Sheet.LengthTolerance)
                yield return new("cover", row, worst.Rod.Number, (worst.Cover.Asked - worst.Cover.Lacks).Mm(), worst.Cover.Face, worst.Cover.Asked.Mm());
            if (!beyond && row.Rods.Select(r => (Rod: r, Out: Concrete.Out(r).Mm())).MaxBy(r => r.Out) is { Out: > Sheet.LengthTolerance } far) yield return new("out", row, far.Rod.Number, far.Out, Away: Concrete.Gone(far.Rod));
        }
    }

    /// <summary>A tie bent tightly round a bar goes a little into it on the drawing, as real ones never lie exactly.</summary>
    static double Touching(Rod a, Rod b) => -0.1 * Math.Min(a.Radius, b.Radius);

    /// <summary>
    /// Bars nearer to each other than this, in one row or in two; those that only touch are not told: tied crosswise, all of them do.
    /// Of two rows only the nearest pair is told. In the whole element the bars of its neighbours count too, where they run along its own ones.
    /// </summary>
    public IEnumerable<Fault> Tight(double clear = 0)
    {
        for (int i = 0; i < Rows.Count; i++)
            for (int j = i; j < Rows.Count; j++)
            {
                (double Clear, Rod? A, Rod? B) least = (double.MaxValue, null, null);
                for (int m = 0; m < Rows[i].Rods.Count; m++)
                    for (int n = i == j ? m + 1 : 0; n < Rows[j].Rods.Count; n++)
                    {
                        var (a, b) = (Rows[i].Rods[m], Rows[j].Rods[n]);
                        if (!a.Near(b, Math.Min(clear, least.Clear))) continue;
                        var way = a.Clear(b);
                        if (way < least.Clear && way < clear && (way > 0.5.Ft() || way < Touching(a, b))) least = (way, a, b);
                    }
                if (least.A is not null) yield return new(least.Clear < 0 ? "same_place" : "near", Rows[i], least.A.Number, least.Clear.Mm(), With: Rows[j], Other: least.B!.Number);
            }
        foreach (var fault in Outer(clear).Where(f => f.What != Crosswise)) yield return fault;
    }

    const string Crosswise = "crosswise";
    /// <summary>
    /// Bars of other elements that go across a bar of this one and through it. At a joint of a beam and a column they nearly always do, and on site one is led past the
    /// other: this is told, but it is no fault of the kind that two bars in one place are.
    /// </summary>
    public IEnumerable<Fault> Crossing() => (outer?.Faults ?? Outer(0)).Where(f => f.What == Crosswise);

    (double Clear, List<Fault> Faults)? outer;
    /// <summary>Of a row of this element and a row of another one, the nearest bars.</summary>
    List<Fault> Outer(double clear)
    {
        if (outer is { } known && known.Clear == clear) return known.Faults;
        var faults = new List<Fault>();
        if (only is null)
            foreach (var theirs in Around(clear))
                foreach (var mine in Rows.Where(r => r.Rods.Count > 0 && r.Near(theirs, clear)))
                {
                    (double Clear, Rod? A, Rod? B) beside = (double.MaxValue, null, null), across = beside;
                    foreach (var a in mine.Rods)
                        foreach (var b in theirs.Rods)
                        {
                            if (!a.Near(b, clear)) continue;
                            var (along, over) = Meet(a, b, clear);
                            if (along < beside.Clear && (along > 0.5.Ft() || along < Touching(a, b))) beside = (along, a, b);
                            // The bends of ties are counted by the bars themselves, and that takes longer.
                            if (over < Touching(a, b) && over < across.Clear && a.Clear(b) is var way && way < Touching(a, b) && way < across.Clear) across = (way, a, b);
                        }
                    if (beside.A is not null) faults.Add(new(beside.Clear < 0 ? "same_place" : "near", mine, beside.A.Number, beside.Clear.Mm(), With: theirs, Other: beside.B!.Number));
                    if (across.A is not null && beside.Clear >= 0) faults.Add(new(Crosswise, mine, across.A.Number, across.Clear.Mm(), With: theirs, Other: across.B!.Number));
                }
        outer = (clear, faults);
        return faults;
    }

    /// <summary>Rows of other elements that come where the bars of this one are, of those that stand together with it.</summary>
    IEnumerable<Row> Around(double within)
    {
        var full = Rows.Where(r => r.Rods.Count > 0).ToList();
        if (full.Count == 0) return [];
        var (doc, own) = (host.Document, Rows.Select(r => r.Of.Id).ToHashSet());
        using var box = new Outline(new(full.Min(r => r.Low.X) - within, full.Min(r => r.Low.Y) - within, full.Min(r => r.Low.Z) - within),
            new(full.Max(r => r.High.X) + within, full.Max(r => r.High.Y) + within, full.Max(r => r.High.Z) + within));
        var phases = doc.Phases.Cast<Phase>().Where(p => Stage.Stands(host, p)).ToList();
        return new FilteredElementCollector(doc).WherePasses(Bars).WherePasses(new BoundingBoxIntersectsFilter(box)).Where(e => !own.Contains(e.Id) && phases.Any(p => Stage.Stands(e, p))).ToList()
            .Select(e => Read(e, read)).Where(r => r.Rods.Count > 0);
    }

    /// <summary>How near two bars come: where they run side by side, and where one goes across the other. Bars that only meet end to end do not run side by side.</summary>
    static (double Along, double Across) Meet(Rod a, Rod b, double within)
    {
        var (along, across) = (double.MaxValue, double.MaxValue);
        for (int i = 1; i < a.Axis.Length; i++)
            for (int j = 1; j < b.Axis.Length; j++)
            {
                Spot from = a.Axis[i - 1], to = a.Axis[i], start = b.Axis[j - 1], end = b.Axis[j];
                var way = Spot.Between(from, to, start, end) - a.Radius - b.Radius;
                if (way >= within) continue;
                var line = (to - from).Unit;
                double p = (start - from).Dot(line), q = (end - from).Dot(line);
                var common = Math.Min((to - from).Length, Math.Max(p, q)) - Math.Max(0, Math.Min(p, q));
                if (Math.Abs(line.Dot((end - start).Unit)) > 0.9 && common > 2 * Math.Min(a.Radius, b.Radius)) along = Math.Min(along, way);
                else across = Math.Min(across, way);
            }
        return (along, across);
    }

    /// <summary>A bar this near to its place in the corner of a tie is held by it; in a lap bars are off it by a diameter.</summary>
    const double Held = 25;
    /// <summary>Rows of ties may be this much farther from each other than the ties in them.</summary>
    const double Between = 150;

    /// <summary>
    /// What tells that a column or a beam has got other sizes and its bars have not: closed ties with no bar in a corner, and stretches of the element with no ties.
    /// </summary>
    public IEnumerable<Fault> Loose()
    {
        if (host is not FamilyInstance { StructuralType: StructuralType.Column or StructuralType.Beam or StructuralType.Brace } f) yield break;
        Spot along = f.StructuralType == StructuralType.Column ? f.GetTransform().BasisZ : f.GetTransform().BasisX;
        // Bars end and lap near the ends of an element, so of a row of ties the middle one is looked at.
        var ties = Rows.Where(r => r.Rods.Count > 0).Select(r => (Row: r, Middle: r.Rods[r.Rods.Count / 2])).Select(t => (t.Row, t.Middle, Corners: Corners(t.Row.Of, t.Middle))).Where(t => t.Corners.Count > 0).ToList();
        if (ties.Count == 0) yield break;
        var bars = Rows.Where(r => ties.All(t => t.Row != r)).SelectMany(r => r.Rods.Select(rod => (Row: r, Rod: rod))).ToList();
        foreach (var (tie, middle, corners) in ties)
        {
            var empty = new List<(double Off, Row? Row, int Bar)>();
            foreach (var corner in corners)
            {
                (double Off, Row? Row, int Bar) least = (double.PositiveInfinity, null, 0);
                var held = false;
                foreach (var (row, rod) in bars)
                {
                    var off = Through(rod, corner, along) - (rod.Radius + middle.Radius) * Math.Sqrt(2);
                    held |= off < Math.Max(Held.Ft(), 2.5 * rod.Radius);
                    if (off < least.Off) least = (off, row, rod.Number);
                }
                if (!held) empty.Add(least);
            }
            if (empty.Count > 0 && empty.MaxBy(e => e.Off) is var worst) yield return new("empty_corner", tie, middle.Number, worst.Row is null ? 0 : worst.Off.Mm(), With: worst.Row,
                Other: worst.Row is null ? null : worst.Bar, Corners: empty.Count);
        }
        var ends = Plan.Bodies(host).SelectMany(s => s.Edges.Cast<Edge>()).SelectMany(e => e.Tessellate()).Select(p => along.Dot(p)).ToList();
        if (ends.Count == 0) yield break;
        var places = ties.SelectMany(t => t.Row.Rods.Select(r => (At: along.Dot(r.Axis[0]), t.Row, r.Number))).OrderBy(p => p.At).ToList();
        var step = ties.SelectMany(t => t.Row.Rods.Zip(t.Row.Rods.Skip(1)).Select(p => Math.Abs(along.Dot(p.Second.Axis[0] - p.First.Axis[0])))).DefaultIfEmpty(0).Max();
        // A beam may lie on what holds it, and has its first tie beyond that.
        var side = ties.Max(t => t.Corners.Max(c => (c - t.Corners[0]).Length));
        var gaps = new List<(double Long, double Allowed, Row Row, int Bar)> { (places[0].At - ends.Min(), side, places[0].Row, places[0].Number), (ends.Max() - places[^1].At, side, places[^1].Row, places[^1].Number) };
        gaps.AddRange(places.Zip(places.Skip(1)).Select(p => (p.Second.At - p.First.At, Between.Ft(), p.First.Row, p.First.Number)));
        if (gaps.MaxBy(g => g.Long - g.Allowed) is var gap && gap.Long > step + gap.Allowed) yield return new("no_ties", gap.Row, gap.Bar, gap.Long.Mm());
    }

    /// <summary>The corners of a closed tie with straight sides; none for any other bar.</summary>
    static List<Spot> Corners(Element of, Rod bar)
    {
        if (of is not Rebar r || !r.IsRebarShapeDriven() || r.GetAllRebarShapeIds().FirstOrDefault() is not { } shape || (r.Document.GetElement(shape) as RebarShape)?.RebarStyle != RebarStyle.StirrupTie) return [];
        var sides = r.GetTransformedCenterlineCurves(false, true, true, MultiplanarOption.IncludeOnlyPlanarCurves, bar.Number - 1);
        return sides.Count < 3 || sides.Any(s => s is not Line) || sides[0].GetEndPoint(0).DistanceTo(sides[^1].GetEndPoint(1)) > 4 * bar.Radius ? [] : sides.Select(s => (Spot)s.GetEndPoint(0)).ToList();
    }

    /// <summary>How far from this point a bar goes through the plane across the element; it may begin a little past it.</summary>
    static double Through(Rod bar, Spot point, Spot along)
    {
        var (least, slack) = (double.PositiveInfinity, 50.0.Ft());
        for (int i = 1; i < bar.Axis.Length; i++)
        {
            var (from, way) = (bar.Axis[i - 1], bar.Axis[i] - bar.Axis[i - 1]);
            var run = along.Dot(way);
            if (Math.Abs(run) < 0.9 * way.Length || run == 0) continue;
            var t = along.Dot(point - from) / run;
            if (t * way.Length < -slack || (t - 1) * way.Length > slack) continue;
            least = Math.Min(least, (from + way * t - point).Length);
        }
        return least;
    }

    /// <summary>The same for a command that has just made these bars.</summary>
    public static string Words(Work work, Fault f)
    {
        var bar = f.Row.Rods.Count == 1 ? "Bar" : $"Bar {f.Bar} of the row";
        return f.What switch
        {
            "not_in_host" => f.Away!.Words(work, f.Row.Rods.Count == 1 ? "The bar lies entirely" : "The whole row lies"),
            "cover" => $"{bar}: {f.Millimetres:0.#} mm of concrete to the face ({f.Face}), but the cover of this face is {f.Asked:0.#} mm. Move the bar or give the face another cover with the rebar.cover command" + (f.Row.Of is Rebar ? "; and if it is meant to be so, name less_cover_mm" : ""),
            "out" when f.Away is { } gone => $"{bar} sticks out of the concrete: {f.Millimetres:0.#} mm of its axis is outside. This place of '{work.Words(gone.Host)}' was cut off at joining, and nobody is left with a solid there: the join order "
                + "is closed into a ring. The commands that open it are in details",
            "out" => $"{bar} sticks out of the concrete: {f.Millimetres:0.#} mm of its axis is outside" + (f.Row.Of is Rebar ? ". If it should be so, this is a starter bar: name beyond: true" : ""),
            _ => $"Bars {f.Bar} and {f.Other} of the row run into each other by {-f.Millimetres:0.#} mm: the spacing is less than the diameter",
        };
    }

    public static JsonObject Told(Work work, Fault f)
    {
        var o = new JsonObject { ["what"] = f.What, ["element"] = work.NameOf(f.Row.Of), ["bar"] = f.Bar };
        if (f.With is not null) (o["with"], o["with_bar"]) = (work.NameOf(f.With.Of), f.Other);
        if (f.With is { Of: var other } && HostOf(other) is var its && its != HostOf(f.Row.Of) && other.Document.GetElement(its) is { } neighbour) o["with_in"] = work.NameOf(neighbour);
        if (f.Face is not null) (o["face"], o["asked_mm"]) = (f.Face, f.Asked);
        if (f.Away is { } away) o["cut_off"] = away.Cut;
        if (f.What == "not_in_host")
        {
            o["lies_in"] = new JsonArray(f.Away!.In.Select(e => (JsonNode)work.NameOf(e)).ToArray());
            return o;
        }
        if (f.What == "empty_corner")
        {
            (o["corners"], o["nearest_mm"]) = (f.Corners, f.With is null ? null : Math.Round(f.Millimetres, 1));
            return o;
        }
        o[f.What switch { "cover" => "cover_mm", "out" => "out_mm", "same_place" or Crosswise => "overlap_mm", "no_ties" => "length_mm", _ => "clear_mm" }] = Math.Round(Math.Abs(f.Millimetres), 1);
        return o;
    }

    public JsonArray Listed(Work work) => new(Rows.Select(r => (JsonNode)new JsonObject
    {
        ["element"] = work.NameOf(r.Of), ["type"] = r.Of.Document.GetElement(r.Of.GetTypeId())?.Name, ["bars"] = r.Rods.Count,
            ["length_mm"] = r.Rods.Count == 0 ? null : Math.Round(r.Rods.Max(b => b.Length).Mm(), 1),
        ["total_m"] = Math.Round(r.Metres, 2), ["kg"] = r.Mass is { } kg ? Math.Round(kg, 2) : null,
    }).ToArray());
}
