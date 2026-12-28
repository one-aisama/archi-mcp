using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>How much concrete has to be over the bars, face by face. Bars that already lie there may turn out too near, and that is told.</summary>
sealed class RebarCoverOfFaces : EditCommand
{
    public override string Name => "rebar.cover";
    public override string Title => "Cover for faces of columns, beams, walls, slabs, foundations";
    public override string Synonyms => "set rebar cover, concrete cover, foundation cover, slab cover, concrete layer over reinforcement";
    public override Field[] Fields =>
    [
        Many,
        new("faces", Kind.Texts, $"Which faces, several allowed; a column and a beam have top, bottom, sides. If not named, all: {string.Join("; ", Surfaces.Names.Select(n => $"{n.Key} — {n.Title}"))}") { Optional = true },
        Field.Numbers("at_mm", 3, "Or one face of one element: any point on it [x, y, z], mm") with { Optional = true },
        Field.Ref<RebarCoverType>("cover", "Cover"),
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work) = (edit.Args, edit.Work);
        if (a.Has("faces") && a.Has("at_mm")) throw new Refusal("bad_args", "Name just one: faces (faces by name) or at_mm (a point on a face)", a.At);
        var (names, point, cover) = (a.Texts("faces"), a.Has("at_mm") ? a.Point3("at_mm") : null, work.Get<RebarCoverType>(a, "cover"));
        if (names.FirstOrDefault(n => Surfaces.Names.All(k => k.Key != n)) is { } odd) throw new Refusal("bad_args",
            $"There are no '{odd}' faces. There are: {string.Join(", ", Surfaces.Names.Select(n => n.Key))}", a.Where("faces"));
        var all = Editables(edit);
        if (point is not null && all.Count != 1) throw new Refusal("bad_args", "A point names a face of one element, and here there are several", a.Where("at_mm"));
        foreach (var e in all)
        {
            var words = work.Words(e);
            if (!RebarHostData.IsValidHost(e)) throw new Refusal("bad_args",
                $"'{words}' has no cover: concrete elements have it, and walls and floors have it when they are structural", a.Where("elements"));
            List<(string Name, Skin Side)> Chosen(Element of) => Skin.Named(of).Where(s => point is not null ? s.Side.Holds(point) : names.Length == 0 || names.Contains(s.Name)).ToList();
            var was = Chosen(e);
            if (was.Count == 0) throw new Refusal("bad_args", $"'{words}' has no such faces. There are: {string.Join(", ", Skin.Named(e).Select(s => s.Name).Distinct())}. A face pressed against other concrete needs no cover", a.Where(point is null ? "faces" : "at_mm"));
            if (point is not null && was.Count > 1) throw new Refusal("ambiguous", "The point is on the edge between two faces: take one farther from the edge", a.Where("at_mm"));
            var already = was.All(s => s.Side.Cover?.Id == cover.Id);
            if (!already) edit.Do(Title, () =>
            {
                using var data = RebarHostData.GetRebarHostData(e);
                foreach (var (_, side) in was) data.SetCoverType(side.At, cover);
            });
            edit.Prove(e.Id, $"cover {string.Join(", ", names.DefaultIfEmpty(a.Json["at_mm"]?.ToJsonString() ?? "of all faces"))}", now =>
            {
                if (now is not null && Chosen(now).FirstOrDefault(s => s.Side.Cover?.Id != cover.Id) is { Side: { } other }) throw Mismatch($"Cover of '{words}'", a.At, cover.Name,
                    other.Cover?.Name);
            });
            var row = new JsonObject
            {
                ["element"] = work.NameOf(e), ["cover"] = cover.Name, ["already"] = already,
                ["faces"] = new JsonArray(was.GroupBy(s => (s.Name, s.Side.Cover?.Name)).Select(g =>
                    (JsonNode)new JsonObject { ["faces"] = g.Key.Item1, ["count"] = g.Count(), ["was"] = g.Key.Item2 }).ToArray()),
            };
            if (!already && new Cage(e).Bare().ToList() is { Count: > 0 } faults) row["faults"] = new JsonArray(faults.Select(f => (JsonNode)Cage.Told(work, f)).ToArray());
            edit.Row(row);
        }
    }
}

/// <summary>Cuts bars that are too long and lets the pieces overlap. Revit keeps the pieces together: the second one follows the first.</summary>
sealed class RebarSpliceBars : EditCommand
{
    static readonly (string, RebarSplicePosition)[] Sides = [("both", RebarSplicePosition.Middle), ("start", RebarSplicePosition.End1), ("end", RebarSplicePosition.End2)];

    public override string Name => "rebar.splice";
    public override string Title => "Lap splices: cut bars or sets at the named places, or so that none is longer than the named length";
    public override string Synonyms => "lap splice, split rebar, rebar lap, cut bar, splice bars, bars longer than 11.7 m";
    public override Field[] Fields =>
    [
        Many with { Title = "Bars and sets" }, Field.Ref<ElementType>("lap", "Lap type: its length and the stagger of neighboring splices", RebarLapKind.IsLap),
        new("at", Kind.List, "Where the splices are: points at the bar") { Optional = true, Item = [Field.Numbers("point_mm", 3, "Point [x, y, z], mm")] },
        Field.Mm("longest_mm", "Or: how long a bar may be", 100, 100_000) with { Optional = true },
            Field.Mm("shortest_mm", "Do not leave offcuts shorter than this", 0, 100_000) with { Optional = true },
        new("side", Kind.Choice, "Which way the lap goes from point at: both: equally both ways, start: toward the bar start, end: toward the end") { Options = Sides.Keys(), Optional = true,
            Otherwise = "both" },
        OverHand,
    ];

    static readonly Dictionary<RebarSpliceError, string> Why = new()
    {
        [RebarSpliceError.SpliceGeometryOnHookOrFillet] = "the point is on a bend or a hook", [RebarSpliceError.TooSmallSegments] = "the distance to a bend or the bar end is less than the lap needs",
            [RebarSpliceError.SpliceGeometryDoesNotIntersectAllTheBarsInTheSet] = "not all bars of the set are cut this way",
        [RebarSpliceError.InvalidRebar] = "Revit does not splice such bars: free form, made of an arc, bent in different planes or in a group",
            [RebarSpliceError.SpliceGeometryAlmostParallelToBarSegment] = "the point is not at a bar",
    };
    static readonly Dictionary<RebarSpliceByRulesError, string> WhyNot = new()
    {
        [RebarSpliceByRulesError.InvalidCombinationOfMaximumMinimumBarLengthAndLapLength] = "with this maximum and minimum length and lap the bar cannot be divided",
            [RebarSpliceByRulesError.LapLengthBiggerThanMaximumBarLength] = "the lap is longer than the bar itself",
        [RebarSpliceByRulesError.CantSpliceAllTheBarsInSet] = "not all bars of the set are cut this way",
            [RebarSpliceByRulesError.TooSmallRunOut] = "the last piece comes out shorter than shortest_mm or shorter than the lap", [RebarSpliceByRulesError.TooBigArc] = "the arc is longer than the maximum bar",
        [RebarSpliceByRulesError.TooBigHook] = "the hook is longer than the maximum bar",
            [RebarSpliceByRulesError.InvalidRebar] = "Revit does not splice such bars: free form, made of an arc, bent in different planes or in a group",
    };

    protected override void Apply(Edit edit)
    {
        var (a, doc, work) = (edit.Args, edit.Doc, edit.Work);
        if (a.Names("at") == a.Has("longest_mm")) throw new Refusal("bad_args", "Name one thing: at: where the splices are, or longest_mm: how long a bar may be", a.At);
        var lap = work.Get<ElementType>(a, "lap").Id;
        foreach (var e in Editables(edit))
        {
            var words = work.Words(e);
            if (e is not Rebar r) throw new Refusal("bad_args", $"'{words}' is not a bar or a bar set", a.Where("elements"));
            var side = a.Names("at") ? Sides.Of(a.Text("side")) : RebarSplicePosition.Middle;
            if (side != RebarSplicePosition.Middle && RebarKind.EndOf(r, 0) == 1) side = side == RebarSplicePosition.End1 ? RebarSplicePosition.End2 : RebarSplicePosition.End1;
            using var options = new RebarSpliceOptions(doc, lap, side);
            var cuts = a.Names("at") ? Named(r, options, a, words) : ByLength(r, options, a, words);
            var (id, gone, pieces) = (work.IdOf(r), r.Id, new List<ElementId> { r.Id });
            var (note, ours, host) = (Note.Read(r), work.IsOurs(r), doc.GetElement(r.GetHostId()));
            var crowded = new List<Cage.Fault>();
            if (cuts.Count > 0)
            {
                var (uid, whole, before) = (r.UniqueId, Rod.In(r).ToDictionary(b => b.Number), Wrong(host, gone).Select(f => f.Bar).ToHashSet());
                var hanging = Hangs(work, r, a);
                var parts = new HashSet<ElementId> { gone };
                // Revit cuts a bar by copying it and gives the pieces the phase of the view in front, be it of another file: such a piece it cannot copy
                // any more, and nothing comes of several places at once, without a word. So they go one after another, each piece in the phase of
                // the bar; from its end, for the pieces to lie as when cut at once.
                var steps = cuts.OrderByDescending(c => Along(r, c.SpliceOrigin)).Select(cut => work.Stage.As(r, () =>
                {
                    var piece = parts.Select(doc.GetElement).Cast<Rebar>().MinBy(p => Line(p).Min(c => c.Distance(cut.SpliceOrigin)))!;
                    var made = RebarSpliceUtils.SpliceRebar(doc, piece.Id, options, [cut]);
                    if (made.Count == 0) throw new Refusal("revit_refused", $"Revit did not cut '{words}' and does not say why", a.At);
                    foreach (var i in made) work.Stage.Put(doc.GetElement(i));
                    doc.Regenerate();
                    parts.UnionWith(made);
                    parts.RemoveWhere(i => doc.GetElement(i) is null);
                    return made;
                })).ToList();
                edit.Do(Title, () =>
                {
                    foreach (var step in steps) step();
                    // The chain also has the pieces that were cut before.
                    pieces = RebarSpliceUtils.GetSpliceChain((Rebar)doc.GetElement(parts.First())).Where(parts.Contains).ToList();
                    if (note is not null) foreach (var piece in pieces) Note.Write(doc.GetElement(piece), note);
                    foreach (var piece in pieces) Inward(doc, host, piece, whole, before);
                });
                if (doc.GetElement(gone) is null)
                {
                    edit.Outcome.Gone.Add(gone);
                    edit.Outcome.Replaced[gone] = pieces[0];
                }
                for (int i = 0; i < pieces.Count; i++) if (ours || pieces[i] != gone) edit.Adopt(doc.GetElement(pieces[i]), i == 0 ? id : id is null ? null : $"{id}/{i + 1}");
                Hang(edit, uid, hanging, pieces);
                // Two pieces that are wrong with each other are met from both sides.
                crowded = pieces.SelectMany(p => Wrong(host, p)).Where(f => !before.Contains(f.Bar)).Select(f => f.Fault)
                    .DistinctBy(f => (f.What, string.Join(' ', new[] { f.Row.Of.Id.Value, f.With?.Of.Id.Value ?? 0 }.Order()))).ToList();
            }
            if (a.Has("longest_mm")) foreach (var piece in pieces) edit.Prove(piece, "no longer than longest_mm", now =>
            {
                if (now is Rebar bar && Longest(bar) is var got && got > a.Number("longest_mm") + 0.5) throw Mismatch($"Length of bar '{words}' after cutting", a.Where("longest_mm"),
                    a.Number("longest_mm"), Math.Round(got, 1));
            });
            var row = new JsonObject
            {
                ["element"] = id ?? doc.GetElement(pieces[0]).UniqueId, ["already"] = cuts.Count == 0,
                ["pieces"] = new JsonArray(pieces.Select(doc.GetElement).Cast<Rebar>().Select(p =>
                    (JsonNode)new JsonObject { ["element"] = work.NameOf(p), ["length_mm"] = Math.Round(Longest(p), 1), ["bars"] = p.Quantity,
                    ["lap_mm"] = p.GetRebarSplice(1) is null ? null : Math.Round(p.GetLapLength(1).Mm(), 1) }).ToArray()),
                ["faults"] = crowded.Count,
            };
            if (crowded.Count > 0) row["some_faults"] = new JsonArray(crowded.Take(10).Select(f => (JsonNode)Cage.Told(work, f)).ToArray());
            edit.Row(row);
        }
    }

    /// <summary>What is wrong with the bars of a row where they lie now, with the number of the bar.</summary>
    static List<(Cage.Fault Fault, int Bar)> Wrong(Element host, ElementId row)
    {
        var cage = new Cage(host);
        return cage.Bare().Concat(cage.Tight()).SelectMany(f => new[] { (f, Of: f.Row.Of.Id, f.Bar), (f, Of: f.With?.Of.Id ?? ElementId.InvalidElementId, Bar: f.Other ?? 0) }).Where(x => x.Of == row)
            .Select(x => (x.f, x.Bar)).ToList();
    }

    /// <summary>
    /// Revit lays one of two lapped rows beside the other, all its bars to the same side by the thickness of a bar, and the last of them comes out into the tie and into the cover.
    /// Such a bar goes to the other side of the one that it laps with, as it is laid on site. In a corner where the tie is hooked there is no room beside it:
    /// the two tails go into the element past both sides of the bar, so there it lies between them, farther in.
    /// </summary>
    /// <param name="whole">The bars before the cut.</param>
    /// <param name="before">Those of them that were wrong before: it is not for this command to mend them.</param>
    static void Inward(Document doc, Element host, ElementId piece, Dictionary<int, Rod> whole, HashSet<int> before)
    {
        var (r, tried) = ((Rebar)doc.GetElement(piece), new HashSet<int>(before));
        while (Wrong(host, piece).Select(f => f.Bar).FirstOrDefault(b => !tried.Contains(b) && whole.ContainsKey(b)) is > 0 and var bar)
        {
            tried.Add(bar);
            var now = Rod.In(r).First(b => b.Number == bar);
            var aside = Aside(now, whole[bar]);
            if (aside.Length.Mm() < 0.5) continue;
            var (from, to) = LongSide(now);
            var (up, at) = ((to - from).Unit.Cross(aside), aside);
            void Move(Spot place)
            {
                var by = place - at;
                r.MoveBarInSet(bar - 1, Transform.CreateTranslation(new(by.X, by.Y, by.Z)));
                doc.Regenerate();
                at = place;
            }
            var slant = Math.Sqrt(0.5);
            var free = new[] { aside * -1, (up - aside) * slant, (up + aside) * -slant, up, up * -1 }.Any(place =>
            {
                Move(place);
                return Wrong(host, piece).All(f => f.Bar != bar);
            });
            if (!free) Move(aside);
        }
    }

    static (Spot From, Spot To) LongSide(Rod bar) => bar.Axis.Zip(bar.Axis.Skip(1)).MaxBy(s => (s.Second - s.First).Length);

    /// <summary>How far aside a bar lies from the one that it was cut out of.</summary>
    static Spot Aside(Rod now, Rod whole)
    {
        var (from, to) = LongSide(now);
        var middle = (from + to) * 0.5;
        return whole.Axis.Zip(whole.Axis.Skip(1)).Select(s =>
        {
            var (start, way) = (s.First, s.Second - s.First);
            return middle - (start + way * (way.Dot(way) > 0 ? Math.Clamp((middle - start).Dot(way) / way.Dot(way), 0, 1) : 0));
        }).MinBy(o => o.Length);
    }

    /// <summary>A tag, a dimension or a sketch that stands on a row and goes away with it, ready to be made again.</summary>
    /// <param name="On">The view that it is drawn on, and where.</param>
    sealed record Hanging(Known Was, Args Asked, Extras Extras, Func<Element> Make, View? On, XYZ? At);

    /// <summary>What a person has put on the row is given up only with permission.</summary>
    static List<Hanging> Hangs(Work work, Rebar r, Args a)
    {
        if (r.GetDependentElements(new ElementMulticlassFilter([typeof(IndependentTag), typeof(MultiReferenceAnnotation), typeof(Dimension)])).Count == 0) return [];
        return Together(work, r, a, work.Transact).With.Select(k =>
        {
            var (e, told) = (work.Doc.GetElement(k.Element), k.Ours && k.Kind is { } kind && k.State is { } state && !kind.Fields.Any(f => f.IsWords(state[f.Name])));
            var asked = told ? Args.Of(k.Kind!.Fields, k.Kind.Again(k.State!), a.At) : a;
            var view = work.Doc.GetElement(e.OwnerViewId) as View;
            var place = told && view is not null ? k.State!["line_mm"] ?? k.State["position_mm"] : null;
            return new Hanging(k, asked, new(e, k.Kind), told ? work.Stage.As(e, () => k.Kind!.Create(work, asked)) : () => throw new Refusal("not_supported", "it cannot be described with command fields", a.At), view,
                place is JsonArray { Count: >= 2 } p ? Flat.At(view!, (p[0]!.GetValue<double>(), p[1]!.GetValue<double>())) : null);
        }).ToList();
    }

    /// <summary>Puts them on the piece that the view shows where they were. What cannot be put is told: the bars are spliced all the same.</summary>
    static void Hang(Edit edit, string uid, List<Hanging> all, List<ElementId> pieces)
    {
        var (work, doc, outcome) = (edit.Work, edit.Doc, edit.Outcome);
        work.Remember(uid, doc.GetElement(pieces[0]));
        // They went away together with the row: that is told here, one by one.
        outcome.Gone.UnionWith(work.Foretold.SelectMany(f => f.Value.Gone).Where(i => doc.GetElement(i) is null));
        foreach (var h in all)
        {
            var (kind, lost) = (h.Was.Kind, new List<string>());
            if (!h.Was.Ours || kind is null) { outcome.Also.Add($"Deleted along with the set: {h.Was.Words}"); continue; }
            work.Remember(uid, Shown(doc, h, pieces.Select(doc.GetElement).Cast<Rebar>().ToList()));
            try
            {
                work.Begun = kind.Begin(work, null, h.Asked, work.Transact);
                var made = work.Transact.Do("Archi: place again", edit.Args.At, () =>
                {
                    var e = h.Make();
                    lost = h.Extras.Put(e, kind, outcome.Replaced);
                    kind.Reseat(work, e, h.Asked);
                    h.Extras.Pin(e);
                    return e;
                });
                outcome.Replaced[h.Was.Element] = made.Id;
                edit.Adopt(made, h.Was.Id);
                // A tag of a row has a dimension and a tag of its own: they are no news.
                outcome.Own.UnionWith(made.GetDependentElements(null));
                outcome.Also.Add($"Placed again on a piece of the set: {h.Was.Words}{(lost.Count > 0 ? $". Not carried over from the old one: {string.Join(", ", lost)}" : "")}");
            }
            catch (Refusal why) { outcome.Also.Add($"Lost along with the set and is not placed again: {h.Was.Words}. {why.Message}"); }
        }
        work.Remember(uid, doc.GetElement(pieces[0]));
    }

    /// <summary>Of the pieces, the one that is seen where the old row was tagged: cut by the plane of the view first of all, and then the nearest to the tag.</summary>
    static Rebar Shown(Document doc, Hanging h, List<Rebar> pieces)
    {
        if (h.On is not { } view) return pieces[0];
        var seen = new FilteredElementCollector(doc, view.Id).OfClass(typeof(Rebar)).ToElementIds();
        Spot eye = view.ViewDirection;
        var plane = view is ViewSection ? eye.Dot(view.Origin) : double.NaN;
        (bool, bool, double) Rank(Rebar r)
        {
            var axes = Rod.In(r).Select(b => b.Axis).ToList();
            var depths = axes.SelectMany(p => p.Select(eye.Dot)).ToList();
            Spot Flat(Spot p) => p - eye * eye.Dot(p);
            var off = h.At is { } at ? axes.Min(p => p.Zip(p.Skip(1)).Min(s => Spot.Between(Flat(s.First), Flat(s.Second), Flat(at), Flat(at)))) : 0;
            return (!seen.Contains(r.Id), !(depths.Min() <= plane && plane <= depths.Max()), Math.Round(off, 3));
        }
        return pieces.MinBy(Rank)!;
    }

    static double Longest(Rebar r) => Rod.In(r).Max(b => b.Length).Mm();
    static IList<Curve> Line(Rebar r) => r.GetCenterlineCurves(false, true, true, MultiplanarOption.IncludeOnlyPlanarCurves, 0);
    /// <summary>How far along the bar the place is.</summary>
    static double Along(Rebar r, XYZ place)
    {
        var line = Line(r);
        var near = Enumerable.Range(0, line.Count).MinBy(i => line[i].Distance(place));
        return line.Take(near).Sum(c => c.Length) + line[near].Project(place).XYZPoint.DistanceTo(line[near].GetEndPoint(0));
    }

    static List<RebarSpliceGeometry> Named(Rebar r, RebarSpliceOptions options, Args a, string words)
    {
        var cuts = new List<RebarSpliceGeometry>();
        foreach (var at in a.List("at"))
        {
            var point = at.Point3("point_mm");
            var near = Line(r).MinBy(c => c.Distance(point))!;
            var geometry = new RebarSpliceGeometry(near.Project(point).XYZPoint, near.ComputeDerivatives(0.5, true).BasisX.Normalize());
            // Where there is a lap already the bar ends, and there is nothing left to cut.
            if (new[] { 0, 1 }.Any(end => r.GetRebarSplice(end) is { } splice && splice.GetRebarSpliceGeometry().SpliceOrigin.DistanceTo(geometry.SpliceOrigin) < 0.05)) continue;
            var can = RebarSpliceUtils.CanRebarBeSpliced(r, options, geometry);
            if (can != RebarSpliceError.Success) throw new Refusal("bad_args", $"'{words}' cannot be spliced here: {Why.GetValueOrDefault(can, can.ToString())}", at.Where("point_mm"));
            cuts.Add(geometry);
        }
        return cuts;
    }

    static List<RebarSpliceGeometry> ByLength(Rebar r, RebarSpliceOptions options, Args a, string words)
    {
        if (Longest(r) <= a.Number("longest_mm") + 0.5) return [];
        using var rules = RebarSpliceRules.Create(r.Document);
        rules.SetMaximumAndMinimumBarLength(a.Number("longest_mm").Ft(), (a.Has("shortest_mm") ? a.Number("shortest_mm") : 0).Ft());
        using var result = RebarSpliceUtils.GetSpliceGeometries(r.Document, r.Id, options, rules);
        return result.Error == RebarSpliceByRulesError.Success ? result.GetSpliceGeometries().ToList()
            : throw new Refusal("revit_refused", $"'{words}' cannot be cut this way: {WhyNot.GetValueOrDefault(result.Error, result.Error.ToString())}", a.Where("longest_mm"));
    }
}

/// <summary>What spreading the bars of an element is asked by.</summary>
/// <param name="Bars">Those of its bars that are to be repeated.</param>
sealed record Spreading(Element From, List<Rebar> Bars, List<Element> To)
{
    public static Field[] Fields =>
    [
        new("from", Kind.Text, "The element whose reinforcement to repeat: number in the project or uid"), new("only", Kind.Texts, "Not all, only these of its bars and sets: numbers or uid") { Optional = true },
        new("to", Kind.Texts, "In which elements: numbers or uid. In a longer or taller one the sets are extended with the same spacing, bars run to its ends; only corner bars and stirrups are fitted to another cross section, "
            + "the rest is placed with a ready job (job.rebar_column, job.rebar_beam and others)"),
        new("faces", Kind.Group, "Put face to face rather than element to element: a point on the from face and a point on the to face; then to is one element, and the bars are not fitted to the sizes")
            { Optional = true, Item = [Field.Numbers("from_mm", 3, "Point [x, y, z] on the from face, mm"), Field.Numbers("to_mm", 3, "Point [x, y, z] on the to face, mm")] },
    ];

    public static Spreading Of(Work work, Args a)
    {
        Element Concrete(string name, string at) => work.Find(name, typeof(Element), RebarHostData.IsValidHost, at) ?? throw new Refusal("not_found", $"There is no concrete element '{name}' in the model", at);
        var from = Concrete(a.Text("from"), a.Where("from"));
        var own = Cage.Of(from).OfType<Rebar>().ToList();
        var bars = !a.Has("only") ? own : a.Texts("only").Select((name, i) => work.Find(name, typeof(Element)) is Rebar r && own.Any(o => o.Id == r.Id) ? r
            : throw new Refusal("not_found", $"There is no bar '{name}' in '{work.Words(from)}'", $"{a.Where("only")}[{i}]")).ToList();
        if (bars.Count == 0) throw new Refusal("bad_args", $"There is not a single bar in '{work.Words(from)}'. Area reinforcement and fabric sheets are not repeated this way: they are placed anew (rebar_area.create, fabric_area.create)", a.Where("from"));
        var to = a.Texts("to").Select((name, i) => Concrete(name, $"{a.Where("to")}[{i}]")).DistinctBy(e => e.Id).ToList();
        if (to.FirstOrDefault(t => t.Id == from.Id) is not null && !a.Has("faces")) throw new Refusal("bad_args", "The element is named both in from and in to", a.Where("to"));
        if (a.Has("faces") && to.Count != 1) throw new Refusal("bad_args", "Face to face is into one element at a time", a.Where("to"));
        return new(from, bars, to);
    }

    /// <summary>The number of the same row in another element: C1/stirrups becomes C2/stirrups. By it the next run knows that it is there.</summary>
    public static string Called(Work work, Rebar bar, Element from, Element to)
    {
        var (own, first) = (work.IdOf(bar) ?? bar.UniqueId[^8..], work.IdOf(from));
        return $"{work.NameOf(to)}/{(first is not null && own.StartsWith(first + "/") ? own[(first.Length + 1)..] : own)}";
    }
}

/// <summary>Bars put into another element by Revit itself, with no regard to sizes: the first step of <see cref="RebarSpread"/>, and the only way for bars that no points can tell.</summary>
sealed class RebarSpreadAsIs : EditCommand
{
    public override string Name => "rebar.spread_as_is";
    public override string Title => "Repeat the bars in an element of the same sizes by Revit's own means: spirals, free form and sets of bars of different length too. Ordinary reinforcement is repeated by rebar.spread";
    public override string Synonyms => "repeat spiral in another column, repeat free form bars, propagate free form rebar, align rebar by face, propagate rebar";
    public override Field[] Fields => [.. Spreading.Fields, OverHand];

    protected override void Apply(Edit edit)
    {
        var (a, doc, work) = (edit.Args, edit.Doc, edit.Work);
        var (from, bars, to) = Spreading.Of(work, a);
        foreach (var host in to)
        {
            Guard(work, host, a, a.Where("to"));
            var there = bars.ToDictionary(b => b.Id, b => Spreading.Called(work, b, from, host));
            var missing = bars.Where(b => work.ById(there[b.Id]) is not Rebar).ToList();
            var made = new List<Rebar>();
            if (missing.Count > 0)
            {
                ICollection<ElementId> spread;
                // Revit does this in a transaction of its own.
                try { spread = a.Group("faces") is { } faces ? RebarPropagation.AlignByFace(doc, missing, Under(from, faces, "from_mm"), Under(host, faces, "to_mm"))
                    : RebarPropagation.AlignByHost(doc, missing, host); }
                catch (Autodesk.Revit.Exceptions.ArgumentException x) { throw new Refusal("revit_refused", $"It cannot be repeated this way in '{work.Words(host)}'. Revit: {x.Message}", a.Where("to")); }
                if (spread.Count != missing.Count) throw new Refusal("revit_refused",
                    $"Of {missing.Count} sets Revit repeated only {spread.Count} in '{work.Words(host)}': the rest do not fit there", a.Where("to"));
                made = Matched(missing, spread.Select(doc.GetElement).Cast<Rebar>().ToList());
                edit.Do(Title, () =>
                {
                    Bring(work, from, host, missing, made, a.Where("to"));
                    foreach (var (bar, source) in made.Zip(missing))
                    {
                        work.Stage.Put(bar, host);
                        if (Note.Read(source) is { } note) Note.Write(bar, note);
                    }
                });
                foreach (var (bar, source) in made.Zip(missing)) edit.Adopt(bar, there[source.Id]);
            }
            var row = new JsonObject { ["to"] = work.NameOf(host), ["already"] = missing.Count == 0, ["rows"] = new JsonArray(there.Values.Select(n => (JsonNode)n).ToArray()) };
            var faults = made.Count > 0 ? new Cage(host, made).Bare().ToList() : [];
            if (faults.Select(f => f.Away).OfType<Elsewhere>().ToList() is { Count: > 0 } away) throw away.Find(x => x.Cut) is { } cut ? Elsewhere.Refusal(work, [cut], a.Where("to"))
                : new("revit_refused", $"Revit repeated the bars so that they are not inside the body of '{work.Words(host)}': sets: {away.Count}. Reinforce it with its own command (job.rebar_*)", a.Where("to"));
            if (faults.Count > 0) row["faults"] = new JsonArray(faults.Select(f => (JsonNode)Cage.Told(work, f)).ToArray());
            edit.Row(row);
        }
    }

    /// <summary>
    /// Revit places a new row by the faces that hold the first one, and beside a round side nothing holds upright bars: they change their element and stay where they were.
    /// In an element of the same shape the right place is known, and a row that stands elsewhere is brought there.
    /// </summary>
    static void Bring(Work work, Element from, Element to, List<Rebar> sources, List<Rebar> made, string at)
    {
        static double Volume(FamilyInstance f) => Block.Whole(f).Sum(s => s.Volume);
        if (from is not FamilyInstance one || to is not FamilyInstance other || one.GetTypeId() != other.GetTypeId() || Math.Abs(Volume(one) / Volume(other) - 1) > 1e-6) return;
        var (doc, over) = (to.Document, other.GetTransform().Multiply(one.GetTransform().Inverse));
        static XYZ[] Points(Rod rod) => rod.Axis.Select(p => new XYZ(p.X, p.Y, p.Z)).ToArray();
        static bool Same(XYZ a, XYZ b) => a.DistanceTo(b).Mm() < 1;
        foreach (var (bar, source) in made.Zip(sources))
        {
            var asked = Rod.In(source).Select(r => Points(r).Select(over.OfPoint).ToArray()).ToList();
            bool Stands() => Rod.In(bar).Select(Points).ToList() is var now && now.Count == asked.Count
                && asked.All(p => now.Any(q => Same(p[0], q[0]) && Same(p[^1], q[^1]) || Same(p[0], q[^1]) && Same(p[^1], q[0])));
            if (asked.Count == 0 || Stands()) continue;
            var (first, goal) = (Points(Rod.In(bar).First()), asked[0]);
            // Upright bars look the same from every side; what has a foot or goes round is turned first.
            var far = Enumerable.Range(0, Math.Min(first.Length, goal.Length)).MaxBy(i => Flat(first[i] - first[0]).GetLength());
            var (now, then) = (Flat(first[far] - first[0]), Flat(goal[far] - goal[0]));
            if (now.GetLength().Mm() > 1 && then.GetLength().Mm() > 1 && now.AngleOnPlaneTo(then, XYZ.BasisZ) is var angle && Math.Abs(Math.Sin(angle / 2)) > 1e-6)
                ElementTransformUtils.RotateElement(doc, bar.Id, Line.CreateUnbound(first[0], XYZ.BasisZ), angle);
            if (!Same(first[0], goal[0])) ElementTransformUtils.MoveElement(doc, bar.Id, goal[0] - first[0]);
            doc.Regenerate();
            if (!Stands()) throw new Refusal("revit_refused", $"Revit repeated '{work.Words(source)}' in '{work.Words(to)}' at the wrong place, and placing the set as in the first one did not work. "
                + "Reinforce this element with its own command (job.rebar_*)", at);
        }
        static XYZ Flat(XYZ v) => new(v.X, v.Y, 0);
    }

    /// <summary>Revit gives the new rows back in no order: each source gets the one of its type that lies in its element most like it.</summary>
    static List<Rebar> Matched(List<Rebar> sources, List<Rebar> made)
    {
        static XYZ Within(Rebar r) => (RebarKind.Frame(r.Document.GetElement(r.GetHostId()))
            ?? Transform.Identity).Inverse.OfPoint(r.GetCenterlineCurves(false, true, true, MultiplanarOption.IncludeOnlyPlanarCurves, 0)[0].GetEndPoint(0));
        var (free, found) = (made.ToList(), new List<Rebar>());
        foreach (var source in sources)
        {
            var at = Within(source);
            var twin = free.OrderBy(m => m.GetTypeId() != source.GetTypeId()).ThenBy(m => m.GetShapeId() != source.GetShapeId()).ThenBy(m => Within(m).DistanceTo(at)).First();
            free.Remove(twin);
            found.Add(twin);
        }
        return found;
    }

    static Reference Under(Element host, Args faces, string name) =>
        Skin.Of(host).FirstOrDefault(s => s.Holds(faces.Point3(name)))?.At ?? throw new Refusal("bad_args", "This point is not on an exposed face of the element", faces.Where(name));
}

/// <summary>The numbers of positions. Revit gives them itself, the same one to all equal bars of a partition.</summary>
sealed class RebarNumber : EditCommand
{
    public override string Name => "rebar.number";
    public override string Title => "Position numbers of rebar, fabric sheets and couplers: numbering partition, another number, no gaps";
    public override string Synonyms => "rebar numbering, bar marks, rebar position numbers, number the reinforcement, renumber bars";
    public override Field[] Fields =>
    [
        Many with { Title = "Bars, sets, fabric sheets, couplers, area reinforcement. If not named, the whole partition", Optional = true },
        new("partition", Kind.Text, "Numbering partition: in each the numbers start over. Named together with elements, they move into it; null: the common partition") { Optional = true, None = true },
        new("number", Kind.Number, "New position number: all identical bars of the partition get it") { Optional = true, Whole = true, Min = 1, Max = 1_000_000 },
        new("first", Kind.Number, "Which number the partition starts with") { Optional = true, Whole = true, Min = 1, Max = 1_000_000 },
            new("no_gaps", Kind.Bool, "Remove the gaps in the partition's numbers") { Optional = true },
        OverHand,
    ];

    static NumberingSchema SchemaOf(Element e) => NumberingSchema.GetNumberingSchema(e.Document, e switch
    {
        FabricSheet => NumberingSchemaTypes.StructuralNumberingSchemas.ReinforcementFabric, RebarCoupler => NumberingSchemaTypes.StructuralNumberingSchemas.RebarCoupler,
            _ => NumberingSchemaTypes.StructuralNumberingSchemas.Rebar,
    });
    static int? NumberOf(Element e) => e.get_Parameter(SchemaOf(e).NumberingParameterId.Value is var p ? (BuiltInParameter)p : default) is { HasValue: true } n
        && int.TryParse(n.AsValueString() ?? n.AsString(), out var number) ? number : null;
    static string PartitionOf(Element e) => e.get_Parameter(BuiltInParameter.NUMBER_PARTITION_PARAM)?.AsString() ?? "";
    /// <summary>The partition belongs to an area or a path as a whole, and the numbers to its bars.</summary>
    static IEnumerable<Element> Numbered(Element e) => e switch
    {
        AreaReinforcement a => a.GetRebarInSystemIds().Select(e.Document.GetElement), PathReinforcement p => p.GetRebarInSystemIds().Select(e.Document.GetElement), _ => [e],
    };

    protected override void Apply(Edit edit)
    {
        var (a, doc, work) = (edit.Args, edit.Doc, edit.Work);
        if (!a.Names("partition") && !a.Has("number") && !a.Has("first") && !a.Flag("no_gaps")) throw new Refusal("bad_args",
            "It is not said what to do with the numbers: partition, number, first or no_gaps", a.At);
        var all = a.Names("elements") ? Editables(edit) : [];
        if (all.FirstOrDefault(e => e is not (Rebar or RebarInSystem or AreaReinforcement or PathReinforcement or FabricSheet or RebarCoupler)) is { } odd) throw new Refusal("bad_args",
            $"'{work.Words(odd)}' has no position number: bars, fabric sheets and couplers have it", a.Where("elements"));
        if (a.Has("number") && all.Count == 0) throw new Refusal("bad_args", "It is not said whose number: name elements", a.Where("elements"));
        string? Numbers(Element e) => Numbered(e).Select(NumberOf).Distinct().Order().ToList() is { Count: > 0 } them && them[0] is not null ? string.Join(", ", them) : null;
        var was = all.ToDictionary(e => e.Id, e => (Number: NumberOf(e), Numbers: Numbers(e), Partition: PartitionOf(e)));
        var named = a.Names("partition") ? a.TextOr("partition") ?? "" : null;
        if (named is not null && all.Count > 0)
        {
            if (named.Length > 0 && !NumberingSchema.IsValidPartitionName(named, out var why)) throw new Refusal("bad_args", $"The partition cannot be named '{named}': {why}", a.Where("partition"));
            var moving = all.Where(e => PartitionOf(e) != named).ToList();
            if (moving.OfType<RebarInSystem>().FirstOrDefault() is { } part) throw new Refusal("bad_args",
                $"All bars of area reinforcement have one partition: name the area reinforcement itself '{work.NameOf(doc.GetElement(part.SystemId))}'", a.Where("elements"));
            if (moving.Count > 0) edit.Do(Title, () => { foreach (var e in moving) e.Set(BuiltInParameter.NUMBER_PARTITION_PARAM, named, a.Where("partition")); });
            foreach (var e in all) edit.Prove(e.Id, "numbering partition",
                now => { if (now is not null && PartitionOf(now) != named) throw Mismatch($"Numbering partition of '{work.Words(now)}'", a.Where("partition"), named, PartitionOf(now)); });
        }
        // Revit counts the numbers when a transaction ends, so from here on they are those of the new partition.
        var parts = all.Count > 0 ? all.Select(e => (Schema: SchemaOf(e), Part: PartitionOf(e))).DistinctBy(p => (p.Schema.Id, p.Part)).ToList()
            : [(Schema: NumberingSchema.GetNumberingSchema(doc, NumberingSchemaTypes.StructuralNumberingSchemas.Rebar), Part: named ?? "")];
        if (all.Count == 0 && !parts[0].Schema.GetNumberingSequences().Contains(parts[0].Part)) throw new Refusal("not_found",
            $"There is no numbering partition '{parts[0].Part}'. There are: {string.Join(", ", parts[0].Schema.GetNumberingSequences().Select(s => $"'{s}'").DefaultIfEmpty("none"))}", a.Where("partition"));
        if (a.Has("number"))
        {
            var numbers = all.SelectMany(Numbered).Select(NumberOf).Distinct().ToList();
            if (parts.Count > 1 || numbers.Count > 1) throw new Refusal("bad_args", $"One number is for one position, and these bars have numbers {string.Join(", ", numbers)}", a.Where("elements"));
            var (now, to) = (numbers[0] ?? throw new Refusal("revit_refused", "This element has no number yet: Revit has not counted it", a.Where("elements")), a.Whole("number", 0));
            if (now != to)
            {
                if (parts[0].Schema.GetNumbers(parts[0].Part).Any(r => r.Low <= to && to <= r.High)) throw new Refusal("bad_args",
                    $"Number {to} in this partition is taken by another position: give that one another number first", a.Where("number"));
                edit.Do(Title, () => parts[0].Schema.ChangeNumber(parts[0].Part, now, to));
            }
            foreach (var e in all.SelectMany(Numbered)) edit.Prove(e.Id, "position number", got =>
                { if (got is not null && NumberOf(got) != to) throw Mismatch($"Position number of '{work.Words(got)}'", a.Where("number"), to, NumberOf(got)); });
        }
        foreach (var (schema, part) in parts)
        {
            if (a.Flag("no_gaps") && schema.GetNumbers(part).Count > 1) edit.Do(Title, () => schema.RemoveGaps(part));
            if (a.Has("first") && schema.GetNumbers(part).Min(r => r.Low) != a.Whole("first", 1)) edit.Do(Title, () => schema.ShiftNumbers(part, a.Whole("first", 1)));
            edit.Row(new JsonObject { ["partition"] = part, ["numbers"] = string.Join(", ", schema.GetNumbers(part).Select(r => r.Low == r.High ? $"{r.Low}" : $"{r.Low}–{r.High}")) });
        }
        foreach (var e in all)
        {
            var whole = e is AreaReinforcement or PathReinforcement;
            edit.Row(new JsonObject { ["element"] = work.NameOf(e), [whole ? "numbers" : "number"] = whole ? Numbers(e) : NumberOf(e), ["was"] = whole ? was[e.Id].Numbers : was[e.Id].Number,
                ["partition"] = PartitionOf(e), ["was_partition"] = was[e.Id].Partition });
        }
    }
}

/// <summary>Which bars of a row are drawn on a view, and whether concrete hides them.</summary>
sealed class RebarOnView : EditCommand
{
    static readonly (string, RebarPresentationMode)[] Modes = [("all", RebarPresentationMode.All), ("ends", RebarPresentationMode.FirstLast), ("middle", RebarPresentationMode.Middle),
        ("chosen", RebarPresentationMode.Select)];

    public override string Name => "rebar.view";
    public override string Title => "Display of rebar in a view: which bars of a set to draw, whether they are visible through concrete";
    public override string Synonyms => "show rebar in view, rebar visibility, rebar not visible in concrete, show one bar of a set, hide some bars";
    public override Field[] Fields =>
    [
        Many with { Title = "Bars, sets, area reinforcement, fabric sheets or a concrete element (then all its reinforcement)" }, Field.Ref<View>("view", "View", v => v is View { IsTemplate: false }),
        new("show", Kind.Choice, "Which bars of a set: all: every one, ends: the first and the last, middle: the middle one, chosen: those named in bars") { Options = Modes.Keys(), Optional = true },
        new("bars", Kind.List, "Numbers of places in the set, the first is 1") { Optional = true, Item = [new("number", Kind.Number, "Number") { Whole = true, Min = 1, Max = 1002 }] },
        new("over_concrete", Kind.Bool, "Draw over the concrete rather than behind it") { Optional = true }, OverHand,
    ];

    /// <summary>A row and a layer of a system do the same, but Revit has no common name for them.</summary>
    sealed record Row(Element Of, Func<View, bool> Can, Func<View, RebarPresentationMode> Mode, Action<View, RebarPresentationMode> Set, Func<View, int, bool> Hidden, Action<View, int,
        bool> Hide, int Places)
    {
        public static Row? From(Element e) => e switch
        {
            Rebar r => new(r, r.CanApplyPresentationMode, r.GetPresentationMode, r.SetPresentationMode, r.IsBarHidden, r.SetBarHiddenStatus, r.NumberOfBarPositions),
            RebarInSystem s => new(s, s.CanApplyPresentationMode, s.GetPresentationMode, s.SetPresentationMode, s.IsBarHidden, s.SetBarHiddenStatus, s.NumberOfBarPositions),
            _ => null,
        };
    }

    static bool? Over(Element e, View v) => e switch { Rebar r => r.IsUnobscuredInView(v), RebarInSystem s => s.IsUnobscuredInView(v), AreaReinforcement a => a.IsUnobscuredInView(v),
        PathReinforcement p => p.IsUnobscuredInView(v), FabricSheet f => f.IsUnobscuredInView(v), _ => null };
    static void Over(Element e, View v, bool on)
    {
        switch (e)
        {
            case Rebar r: r.SetUnobscuredInView(v, on); break;
            case RebarInSystem s: s.SetUnobscuredInView(v, on); break;
            case AreaReinforcement a: a.SetUnobscuredInView(v, on); break;
            case PathReinforcement p: p.SetUnobscuredInView(v, on); break;
            case FabricSheet f: f.SetUnobscuredInView(v, on); break;
        }
    }

    /// <summary>How a row is shown on every view, for the one that is made instead of it.</summary>
    public static Action<Element> Kept(Rebar row)
    {
        var views = new FilteredElementCollector(row.Document).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate && v is ViewPlan or ViewSection or View3D).ToList();
        var over = views.Where(row.IsUnobscuredInView).Select(v => v.Id).ToHashSet();
        var modes = views.Where(v => row.CanApplyPresentationMode(v) && row.HasPresentationOverrides(v))
            .Select(v => (View: v, Mode: row.GetPresentationMode(v), Hidden: Enumerable.Range(0, row.NumberOfBarPositions).Where(i => row.IsBarHidden(v, i)).ToList())).ToList();
        return made =>
        {
            var bar = (Rebar)made;
            foreach (var v in views) if (bar.IsUnobscuredInView(v) != over.Contains(v.Id)) bar.SetUnobscuredInView(v, over.Contains(v.Id));
            foreach (var (view, mode, hidden) in modes)
            {
                if (!bar.CanApplyPresentationMode(view)) continue;
                bar.SetPresentationMode(view, mode);
                if (mode == RebarPresentationMode.Select) for (int i = 0; i < bar.NumberOfBarPositions; i++) bar.SetBarHiddenStatus(view, i, hidden.Contains(i));
            }
        };
    }

    static IEnumerable<Element> Inside(Element e) => e switch
    {
        Rebar or RebarInSystem or FabricSheet => [e],
        AreaReinforcement a => a.GetRebarInSystemIds().Select(e.Document.GetElement), PathReinforcement p => p.GetRebarInSystemIds().Select(e.Document.GetElement),
            FabricArea f => f.GetFabricSheetElementIds().Select(e.Document.GetElement),
        _ => Cage.Of(e),
    };

    protected override void Apply(Edit edit)
    {
        var (a, work) = (edit.Args, edit.Work);
        var view = work.Get<View>(a, "view");
        if (!a.Has("show") && !a.Has("over_concrete")) throw new Refusal("bad_args", "It is not said what to show: show or over_concrete", a.At);
        if ((a.TextOr("show") == "chosen") != a.Names("bars")) throw new Refusal("bad_args", "bars are named together with show: chosen, and only with it", a.Where("bars"));
        var chosen = a.List("bars").Select(b => (int)b.Number("number") - 1).ToHashSet();
        foreach (var named in a.List("elements"))
        {
            var e = Any(edit, named);
            var bars = Inside(e).ToList();
            if (bars.Count == 0) throw new Refusal("bad_args", $"'{work.Words(e)}' has no reinforcement", named.Where("element"));
            var (turned, seen, blind) = (0, 0, 0);
            foreach (var bar in bars)
            {
                if (a.Has("show") && Row.From(bar) is { } row)
                {
                    if (!row.Can(view)) blind++;
                    else
                    {
                        var mode = Modes.Of(a.Text("show"));
                        if (chosen.Any(i => i >= row.Places)) throw new Refusal("bad_args", $"Set '{work.Words(bar)}' has only {row.Places} places", a.Where("bars"));
                        // Any other mode says itself which bars are hidden.
                        bool Right(Row r) => r.Mode(view) == mode && (mode != RebarPresentationMode.Select || Enumerable.Range(0, r.Places).All(i => r.Hidden(view, i) != chosen.Contains(i)));
                        if (!Right(row))
                        {
                            edit.Do(Title, () =>
                            {
                                row.Set(view, mode);
                                if (mode == RebarPresentationMode.Select) for (int i = 0; i < row.Places; i++) row.Hide(view, i, !chosen.Contains(i));
                            });
                            turned++;
                        }
                        edit.Prove(bar.Id, $"display in '{view.Name}'", now => { if (now is not null && Row.From(now) is { } r && r.Can(view)
                            && !Right(r)) throw Mismatch($"Display of '{work.Words(now)}' in view '{view.Name}'", a.Where("show"), a.Text("show"), r.Mode(view).ToString()); });
                    }
                }
                if (a.Has("over_concrete") && Over(bar, view) is { } over)
                {
                    var on = a.Flag("over_concrete");
                    if (over != on) { edit.Do(Title, () => Over(bar, view, on)); seen++; }
                    edit.Prove(bar.Id, $"over concrete in '{view.Name}'", now =>
                        { if (now is not null && Over(now, view) != on) throw Mismatch($"Display of '{work.Words(now)}' over concrete in view '{view.Name}'", a.Where("over_concrete"), on,
                        Over(now, view)); });
                }
            }
            // One row named by itself has to be shown as asked; of a whole element, those that look along the view cannot be.
            if (blind == bars.Count) throw new Refusal("revit_refused",
                $"Bars cannot be chosen in view '{view.Name}': it looks along the bars of the set, or across the run of the set so that they lie one behind another, or it is a 3D view", a.Where("view"));
            edit.Row(new JsonObject { ["element"] = work.NameOf(e), ["rows"] = bars.Count, ["shown_anew"] = turned, ["over_concrete_anew"] = seen, ["not_choosable"] = blind,
                ["already"] = turned + seen == 0 });
        }
    }
}

/// <summary>What Revit asks about reinforcement once for the whole project.</summary>
sealed class RebarSettings : EditCommand
{
    static readonly (string, RebarPresentationMode)[] Modes = [("all", RebarPresentationMode.All), ("ends", RebarPresentationMode.FirstLast), ("middle", RebarPresentationMode.Middle)];

    public override string Name => "rebar.settings";
    public override string Title => "Project reinforcement settings: hooks as part of shapes, display of sets in views, rounding of lengths, digits in position numbers. With no fields, only read";
    public override string Synonyms => "reinforcement settings, rebar rounding, bar length rounding";
    public override Field[] Fields =>
    [
        new("hooks_in_shapes", Kind.Bool, "Hooks are part of the bar shape: with other hooks it is another shape. Can be changed while there is no reinforcement in the file") { Optional = true },
            new("ends_in_shapes", Kind.Bool, "The same with end treatments for couplers") { Optional = true },
        new("across", Kind.Choice, "Which bars of a set to draw in views where it is not cut, unless said otherwise for the view (rebar.view): all: every one, ends: the outer ones, middle: the middle one") { Options = Modes.Keys(), Optional = true },
        new("cut", Kind.Choice, "The same in views that cut the set") { Options = Modes.Keys(), Optional = true },
        Field.Mm("bar_round_mm", "What to round the bar length to", 0.01, 1000) with { Optional = true },
            Field.Mm("side_round_mm", "What to round the lengths of its segments to", 0.01, 1000) with { Optional = true },
        new("digits", Kind.Number, "The minimum number of digits in a position number: 2 gives 01, 02") { Optional = true, Whole = true, Min = 1, Max = 10 },
    ];

    /// <summary>Unlike all other lengths Revit keeps these not in feet but in the unit that it names here.</summary>
    static double InMm(RebarRoundingManager r, double value) => Math.Round(UnitUtils.Convert(value, r.GetLengthUnitTypeId(), UnitTypeId.Millimeters), 6);
    static double FromMm(RebarRoundingManager r, double mm) => UnitUtils.Convert(mm, UnitTypeId.Millimeters, r.GetLengthUnitTypeId());

    static JsonObject Read(Document doc)
    {
        var s = ReinforcementSettings.GetReinforcementSettings(doc);
        using var rounding = s.GetRebarRoundingManager();
        double? Rounded(Func<double> to) => rounding.IsActiveOnElement ? InMm(rounding, to()) : null;
        return new()
        {
            ["hooks_in_shapes"] = s.RebarShapeDefinesHooks, ["ends_in_shapes"] = s.RebarShapeDefinesEndTreatments, ["across"] = Modes.Key(s.RebarPresentationInView),
                ["cut"] = Modes.Key(s.RebarPresentationInSection),
            ["bar_round_mm"] = Rounded(() => rounding.ApplicableTotalLengthRounding), ["side_round_mm"] = Rounded(() => rounding.ApplicableSegmentLengthRounding),
                ["digits"] = (double)NumberingSchema.GetMinimumNumberOfDigits(doc),
        };
    }

    protected override void Apply(Edit edit)
    {
        var (a, doc) = (edit.Args, edit.Doc);
        var was = Read(doc);
        var asked = Fields.Where(f => a.Has(f.Name)).ToList();
        bool Same(JsonObject now) => Sheet.Compare(edit.Work, asked.ToArray(), a.Json, now).Ok;
        var settings = ReinforcementSettings.GetReinforcementSettings(doc);
        if (!Same(was)) edit.Do(Title.Split(':')[0], () =>
        {
            try
            {
                if (a.Has("hooks_in_shapes")) settings.RebarShapeDefinesHooks = a.Flag("hooks_in_shapes");
                if (a.Has("ends_in_shapes")) settings.RebarShapeDefinesEndTreatments = a.Flag("ends_in_shapes");
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException) { throw new Refusal("revit_refused",
                "Revit lets you decide whether hooks are part of the shape only while there is not a single bar in the file", a.At); }
            if (a.Has("across")) settings.RebarPresentationInView = Modes.Of(a.Text("across"));
            if (a.Has("cut")) settings.RebarPresentationInSection = Modes.Of(a.Text("cut"));
            using var rounding = settings.GetRebarRoundingManager();
            if (a.Has("bar_round_mm") || a.Has("side_round_mm")) rounding.IsActiveOnElement = true;
            if (a.Has("bar_round_mm")) rounding.TotalLengthRounding = FromMm(rounding, a.Number("bar_round_mm"));
            if (a.Has("side_round_mm")) rounding.SegmentLengthRounding = FromMm(rounding, a.Number("side_round_mm"));
            if (a.Has("digits")) NumberingSchema.SetMinimumNumberOfDigits(doc, a.Whole("digits", 1));
        });
        edit.Prove(settings.Id, Name, _ => { if (Read(doc) is var now && !Same(now)) throw Mismatch("Reinforcement settings", a.At, a.Json, now); });
        edit.Row(new JsonObject { ["settings"] = Read(doc), ["was"] = was, ["already"] = Same(was) });
    }
}
